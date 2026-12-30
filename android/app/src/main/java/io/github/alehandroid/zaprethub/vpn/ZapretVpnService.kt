package io.github.alehandroid.zaprethub.vpn

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.ComponentName
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.net.VpnService
import android.os.Build
import android.os.ParcelFileDescriptor
import android.service.quicksettings.TileService
import androidx.core.app.NotificationCompat
import hev.htproxy.TProxyService
import io.github.alehandroid.zaprethub.R
import io.github.alehandroid.zaprethub.core.AppPreferences
import io.github.alehandroid.zaprethub.core.BypassConfig
import io.github.alehandroid.zaprethub.core.BypassMode
import io.github.alehandroid.zaprethub.core.LocalSocksDnsMux
import io.github.alehandroid.zaprethub.core.RoutingMode
import io.github.alehandroid.zaprethub.core.SmartDohResolver
import io.github.alehandroid.zaprethub.ui.MainActivity
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import java.io.File
import java.util.concurrent.atomic.AtomicBoolean

enum class VpnRunState {
    IDLE,
    STARTING,
    RUNNING,
    STOPPING,
    ERROR
}

data class VpnStatusSnapshot(
    val state: VpnRunState = VpnRunState.IDLE,
    val detail: String = "",
    val mode: BypassMode = BypassMode.FULL_AUTO,
    val supercellActive: Boolean = false
)

class ZapretVpnService : VpnService() {
    private val serviceScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val busy = AtomicBoolean(false)

    private var tunInterface: ParcelFileDescriptor? = null
    private var ciadpiProcess: Process? = null
    private var socksMux: LocalSocksDnsMux? = null
    private var dohResolver: SmartDohResolver? = null
    private lateinit var prefs: AppPreferences

    override fun onCreate() {
        super.onCreate()
        prefs = AppPreferences(this)
        ensureNotificationChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                serviceScope.launch { stopVpnInternal() }
                return START_NOT_STICKY
            }
            ACTION_RESTART -> {
                serviceScope.launch {
                    stopVpnInternal(keepService = true)
                    startVpnInternal()
                }
                return START_STICKY
            }
            else -> {
                startForegroundCompat(buildNotification("Запуск обхода..."))
                serviceScope.launch { startVpnInternal() }
                return START_STICKY
            }
        }
    }

    override fun onRevoke() {
        serviceScope.launch { stopVpnInternal() }
        super.onRevoke()
    }

    override fun onDestroy() {
        serviceScope.cancel()
        cleanupSync()
        super.onDestroy()
    }

    private fun startVpnInternal() {
        if (!busy.compareAndSet(false, true)) return
        val mode = prefs.bypassMode
        val supercellOn = prefs.supercellSmartDnsEnabled && mode != BypassMode.DPI_ONLY
        val useCiadpi = mode != BypassMode.SUPERCELL_DNS_ONLY

        try {
            updateStatus(VpnRunState.STARTING, "Подключаю локальный туннель...", mode, supercellOn)

            // 1. Start ciadpi (ByeDPI) SOCKS5 DPI desync engine when enabled
            if (useCiadpi) {
                val ciadpiBin = File(applicationInfo.nativeLibraryDir, "libciadpi.so")
                if (!ciadpiBin.exists()) {
                    throw IllegalStateException("Не найден встроенный модуль libciadpi.so для этого процессора.")
                }
                val cmd = mutableListOf(
                    ciadpiBin.absolutePath,
                    "-i", "127.0.0.1",
                    "-p", BypassConfig.LOCAL_CIADPI_PORT.toString()
                )
                cmd.addAll(prefs.dpiPreset.args)
                val proc = ProcessBuilder(cmd)
                    .redirectErrorStream(true)
                    .directory(cacheDir)
                    .start()
                ciadpiProcess = proc
                // Continuously drain ciadpi output so pipe buffer never blocks during long sessions
                serviceScope.launch {
                    try {
                        proc.inputStream.bufferedReader().useLines { lines ->
                            lines.forEach { /* discard */ }
                        }
                    } catch (_: Exception) {}
                }
                Thread.sleep(250)
                if (!proc.isAlive) {
                    throw IllegalStateException("ciadpi завершился сразу после запуска (проверьте пресет).")
                }
            }

            // 2. Start encrypted SmartDNS DoH resolver + SOCKS5 multiplexer
            val resolver = SmartDohResolver(
                protectSocket = { sock -> protect(sock) },
                supercellSmartDnsEnabled = { prefs.supercellSmartDnsEnabled && mode != BypassMode.DPI_ONLY },
                defaultProvider = { prefs.defaultDoh }
            )
            dohResolver = resolver

            val mux = LocalSocksDnsMux(
                listenPort = BypassConfig.LOCAL_SOCKS_MUX_PORT,
                ciadpiPort = BypassConfig.LOCAL_CIADPI_PORT,
                useCiadpi = useCiadpi,
                dohResolver = resolver,
                protectTcp = { sock -> protect(sock) },
                protectUdp = { ds -> protect(ds) }
            )
            mux.start()
            socksMux = mux

            // 3. Build Android VPN TUN interface
            val builder = Builder()
                .setSession("ZapretHub")
                .setMtu(BypassConfig.TUN_MTU)
                .addAddress(BypassConfig.TUN_IPV4, 30)
                .addRoute("0.0.0.0", 0)
                .addDnsServer(BypassConfig.TUN_DNS_IPV4)
                .setBlocking(false)

            val pm = packageManager
            if (prefs.routingMode == RoutingMode.SELECTED_ONLY) {
                val allowed = prefs.selectedPackages.filter { it != packageName && isInstalled(pm, it) }
                if (allowed.isNotEmpty()) {
                    for (pkg in allowed) {
                        try { builder.addAllowedApplication(pkg) } catch (_: Exception) {}
                    }
                } else {
                    applyExclusions(builder, pm)
                }
            } else {
                applyExclusions(builder, pm)
            }

            val tun = builder.establish()
                ?: throw IllegalStateException("Система отклонила создание VPN-интерфейса (выдайте разрешение VPN).")
            tunInterface = tun

            // 4. Write hev-socks5-tunnel YAML config (without mapdns so UDP/53 hits our SmartDohResolver!)
            val yamlFile = File(cacheDir, "hev-tunnel.yml")
            yamlFile.writeText(buildHevYaml(), Charsets.UTF_8)

            val started = TProxyService.TProxyStartService(yamlFile.absolutePath, tun.fd)
            if (!started) {
                throw IllegalStateException("Не удалось запустить hev-socks5-tunnel.")
            }

            val desc = when (mode) {
                BypassMode.FULL_AUTO -> if (supercellOn) "DPI + Supercell SmartDNS активны" else "DPI-обход (ciadpi) активен"
                BypassMode.SUPERCELL_DNS_ONLY -> "Supercell SmartDNS (Xbox-DNS DoH) активен"
                BypassMode.DPI_ONLY -> "Только DPI-обход (ciadpi) активен"
            }
            updateStatus(VpnRunState.RUNNING, desc, mode, supercellOn)
            updateNotification(desc)
            requestTileRefresh()
        } catch (e: Exception) {
            cleanupSync()
            updateStatus(
                VpnRunState.ERROR,
                e.message ?: "Не удалось запустить VPN",
                mode,
                false
            )
            stopForeground(STOP_FOREGROUND_REMOVE)
            stopSelf()
            requestTileRefresh()
        } finally {
            busy.set(false)
        }
    }

    private fun applyExclusions(builder: Builder, pm: PackageManager) {
        // Always exclude ZapretHub itself so ciadpi and SmartDohResolver never loop through TUN
        try { builder.addDisallowedApplication(packageName) } catch (_: Exception) {}
        val excluded = buildSet {
            addAll(prefs.excludedPackages)
            if (prefs.excludeRuAppsByDefault) addAll(BypassConfig.DEFAULT_EXCLUDED_RU_PACKAGES)
        }
        for (pkg in excluded) {
            if (pkg == packageName) continue
            if (isInstalled(pm, pkg)) {
                try { builder.addDisallowedApplication(pkg) } catch (_: Exception) {}
            }
        }
    }

    private fun isInstalled(pm: PackageManager, pkg: String): Boolean {
        return try {
            pm.getPackageInfo(pkg, 0)
            true
        } catch (_: PackageManager.NameNotFoundException) {
            false
        }
    }

    private fun buildHevYaml(): String = """
tunnel:
  name: tun0
  mtu: ${BypassConfig.TUN_MTU}
  multi-queue: false
  ipv4: ${BypassConfig.TUN_IPV4}
  icmp: 'off'

socks5:
  port: ${BypassConfig.LOCAL_SOCKS_MUX_PORT}
  address: 127.0.0.1
  udp: 'udp'

misc:
  task-stack-size: 86016
  tcp-buffer-size: 65536
  udp-recv-buffer-size: 524288
  connect-timeout: 10000
  tcp-read-write-timeout: 300000
  udp-read-write-timeout: 60000
  log-level: warn
""".trimIndent() + "\n"

    private fun stopVpnInternal(keepService: Boolean = false) {
        if (!busy.compareAndSet(false, true)) return
        try {
            updateStatus(VpnRunState.STOPPING, "Остановка...", prefs.bypassMode, false)
            cleanupSync()
            updateStatus(VpnRunState.IDLE, "Защита выключена", prefs.bypassMode, false)
            if (!keepService) {
                stopForeground(STOP_FOREGROUND_REMOVE)
                stopSelf()
            }
            requestTileRefresh()
        } finally {
            busy.set(false)
        }
    }

    private fun cleanupSync() {
        try {
            if (TProxyService.TProxyIsRunning()) {
                TProxyService.TProxyStopService()
            }
        } catch (_: Throwable) {}

        try { tunInterface?.close() } catch (_: Exception) {}
        tunInterface = null

        try { socksMux?.stop() } catch (_: Exception) {}
        socksMux = null

        try { ciadpiProcess?.destroy() } catch (_: Exception) {}
        try {
            val p = ciadpiProcess
            if (p != null && !p.waitFor(1200, java.util.concurrent.TimeUnit.MILLISECONDS)) {
                p.destroyForcibly()
            }
        } catch (_: Exception) {}
        ciadpiProcess = null

        try { dohResolver?.clearCache() } catch (_: Exception) {}
        dohResolver = null
    }

    private fun startForegroundCompat(notification: Notification) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            startForeground(
                NOTIFICATION_ID,
                notification,
                ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE
            )
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }
    }

    private fun ensureNotificationChannel() {
        val mgr = getSystemService(NotificationManager::class.java) ?: return
        val existing = mgr.getNotificationChannel(CHANNEL_ID)
        if (existing == null) {
            val ch = NotificationChannel(
                CHANNEL_ID,
                getString(R.string.notif_channel_name),
                NotificationManager.IMPORTANCE_LOW
            ).apply {
                description = getString(R.string.notif_channel_desc)
                setShowBadge(false)
            }
            mgr.createNotificationChannel(ch)
        }
    }

    private fun buildNotification(text: String): Notification {
        val openIntent = PendingIntent.getActivity(
            this,
            0,
            Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
        val stopIntent = PendingIntent.getService(
            this,
            1,
            Intent(this, ZapretVpnService::class.java).apply { action = ACTION_STOP },
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_shield_tile)
            .setContentTitle("ZapretHub")
            .setContentText(text)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setContentIntent(openIntent)
            .addAction(0, getString(R.string.action_stop), stopIntent)
            .build()
    }

    private fun updateNotification(text: String) {
        val mgr = getSystemService(NotificationManager::class.java) ?: return
        mgr.notify(NOTIFICATION_ID, buildNotification(text))
    }

    private fun requestTileRefresh() {
        try {
            TileService.requestListeningState(this, ComponentName(this, ZapretTileService::class.java))
        } catch (_: Exception) {}
    }

    companion object {
        const val ACTION_START = "io.github.alehandroid.zaprethub.action.START"
        const val ACTION_STOP = "io.github.alehandroid.zaprethub.action.STOP"
        const val ACTION_RESTART = "io.github.alehandroid.zaprethub.action.RESTART"

        private const val CHANNEL_ID = "zaprethub_vpn"
        private const val NOTIFICATION_ID = 1001

        private val _status = MutableStateFlow(VpnStatusSnapshot())
        val status: StateFlow<VpnStatusSnapshot> = _status.asStateFlow()

        private fun updateStatus(state: VpnRunState, detail: String, mode: BypassMode, supercellActive: Boolean) {
            _status.value = VpnStatusSnapshot(state, detail, mode, supercellActive)
        }
    }
}
