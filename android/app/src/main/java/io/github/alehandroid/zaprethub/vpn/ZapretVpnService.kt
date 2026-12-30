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
import io.github.alehandroid.zaprethub.core.DohProvider
import io.github.alehandroid.zaprethub.core.LocalSocksDnsMux
import io.github.alehandroid.zaprethub.core.RoutingMode
import io.github.alehandroid.zaprethub.core.SingBoxConfigBuilder
import io.github.alehandroid.zaprethub.core.SmartDohResolver
import io.github.alehandroid.zaprethub.core.SmartDnsScope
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
import java.net.InetSocketAddress
import java.net.Socket
import java.util.ArrayDeque
import java.util.concurrent.TimeUnit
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
    val mode: BypassMode = BypassMode.AUTO_WHITELIST_CASCADE,
    val smartDnsActive: Boolean = false,
    val activeEngine: String = "",
    val whitelistWarning: Boolean = false
)

class ZapretVpnService : VpnService() {
    private val serviceScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val busy = AtomicBoolean(false)

    private var tunInterface: ParcelFileDescriptor? = null
    private var ciadpiProcess: Process? = null
    private var usqueProcess: Process? = null
    private var singBoxProcess: Process? = null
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
        val scope = prefs.smartDnsScope
        val scopeLabel = if (scope == SmartDnsScope.ALL_NON_RU) "все игры" else "список игр"
        val customDoh = { BypassConfig.parseCustomDoh(prefs.customDohUrl, prefs.customDohIp) }

        try {
            updateStatus(VpnRunState.STARTING, "Подготовка локального туннеля...", mode, false, "")

            // Helper resolver used strictly for pre-flight connectivity probing (no TUN yet)
            val probeResolver = SmartDohResolver(
                protectSocket = { sock -> protect(sock) },
                smartDnsEnabled = { true },
                smartDnsScope = { scope },
                defaultProvider = { prefs.defaultDoh },
                customDoh = customDoh,
                upstreamSocksPort = { 0 }
            )

            var tcpUpstreamPort = 0
            var udpUpstreamPort = 0
            var dohTunnelPort = 0
            var smartDnsOn = prefs.smartDnsEnabled && mode != BypassMode.DPI_ONLY
            var activeEngine: String
            var detail: String

            when (mode) {
                BypassMode.AUTO_WHITELIST_CASCADE -> {
                    updateStatus(VpnRunState.STARTING, "Проверяю доступность SmartDNS...", mode, false, "")
                    val primary = prefs.defaultDoh
                    val smartOk = probeResolver.isReachable(primary) ||
                        (primary != DohProvider.XBOX_DNS && probeResolver.isReachable(DohProvider.XBOX_DNS)) ||
                        (primary != DohProvider.COMSS_DNS && probeResolver.isReachable(DohProvider.COMSS_DNS))

                    if (smartOk) {
                        startCiadpi()
                        tcpUpstreamPort = BypassConfig.LOCAL_CIADPI_PORT
                        udpUpstreamPort = 0
                        dohTunnelPort = 0
                        smartDnsOn = true
                        activeEngine = "DPI + SmartDNS"
                        detail = "ciadpi + SmartDNS ($scopeLabel)"
                    } else if (hasUsqueBinary() && tryStartUsqueVerified(probeResolver, prefs.usqueCustomSni, mode)) {
                        tcpUpstreamPort = BypassConfig.LOCAL_USQUE_SOCKS_PORT
                        udpUpstreamPort = BypassConfig.LOCAL_USQUE_SOCKS_PORT
                        dohTunnelPort = BypassConfig.LOCAL_USQUE_SOCKS_PORT
                        smartDnsOn = true
                        activeEngine = "WARP MASQUE h2"
                        detail = "SmartDNS заблокирован → активен WARP MASQUE h2 (TCP+UDP)"
                    } else if (prefs.customProxyUri.isNotBlank()) {
                        updateStatus(VpnRunState.STARTING, "WARP недоступен → запускаю sing-box (Анти-БС)...", mode, false, "")
                        startSingBox(
                            uri = prefs.customProxyUri,
                            sniOverride = prefs.customProxySniOverride,
                            tlsFragment = prefs.singBoxTlsFragment
                        )
                        if (!probeResolver.isReachable(DohProvider.CLOUDFLARE, viaSocksPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT)) {
                            stopProcess(singBoxProcess)
                            singBoxProcess = null
                            throw IllegalStateException(
                                "Оператор блокирует SmartDNS и WARP, а профиль sing-box не отвечает. Проверьте ссылку VLESS/Reality (RU-SNI/CDN)."
                            )
                        }
                        tcpUpstreamPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT
                        udpUpstreamPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT
                        dohTunnelPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT
                        smartDnsOn = true
                        activeEngine = "sing-box (Анти-БС)"
                        detail = "Анти-БС: sing-box TCP+UDP + туннелированный DoH"
                    } else {
                        throw IllegalStateException(
                            "Обнаружен жёсткий белый список оператора: SmartDNS и WARP недоступны. " +
                                "Добавьте свой VLESS/Reality (RU-SNI/CDN) в Настройках → «Анти-БС / Прокси»."
                        )
                    }
                }

                BypassMode.DPI_AND_ALL_SMARTDNS -> {
                    startCiadpi()
                    tcpUpstreamPort = BypassConfig.LOCAL_CIADPI_PORT
                    udpUpstreamPort = 0
                    dohTunnelPort = 0
                    activeEngine = if (smartDnsOn) "DPI + SmartDNS" else "DPI"
                    detail = if (smartDnsOn) "ciadpi + SmartDNS ($scopeLabel)" else "Только ciadpi DPI-обход"
                }

                BypassMode.SMARTDNS_ONLY -> {
                    tcpUpstreamPort = 0
                    udpUpstreamPort = 0
                    dohTunnelPort = 0
                    smartDnsOn = true
                    activeEngine = "SmartDNS"
                    detail = "SmartDNS ($scopeLabel) • мин. расход батареи"
                }

                BypassMode.WARP_MASQUE_H2 -> {
                    if (!hasUsqueBinary()) {
                        throw IllegalStateException(
                            "Встроенный модуль libusque.so доступен только для arm64-v8a. Используйте sing-box или SmartDNS."
                        )
                    }
                    updateStatus(VpnRunState.STARTING, "Подключаю Cloudflare WARP MASQUE h2...", mode, false, "")
                    if (!tryStartUsqueVerified(probeResolver, prefs.usqueCustomSni, mode)) {
                        throw IllegalStateException(
                            "Cloudflare WARP MASQUE h2 не смог подключиться (возможно, оператор режет IP Cloudflare — используйте VLESS/Reality в sing-box)."
                        )
                    }
                    tcpUpstreamPort = BypassConfig.LOCAL_USQUE_SOCKS_PORT
                    udpUpstreamPort = BypassConfig.LOCAL_USQUE_SOCKS_PORT
                    dohTunnelPort = BypassConfig.LOCAL_USQUE_SOCKS_PORT
                    smartDnsOn = true
                    activeEngine = "WARP MASQUE h2"
                    detail = "WARP MASQUE h2 • полный TCP+UDP не-RU туннель"
                }

                BypassMode.CUSTOM_SINGBOX -> {
                    val uri = prefs.customProxyUri
                    val err = SingBoxConfigBuilder.validateUri(uri)
                    if (err != null) throw IllegalStateException(err)
                    updateStatus(VpnRunState.STARTING, "Запускаю sing-box (Анти-БС)...", mode, false, "")
                    startSingBox(uri, prefs.customProxySniOverride, prefs.singBoxTlsFragment)
                    tcpUpstreamPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT
                    udpUpstreamPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT
                    dohTunnelPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT
                    smartDnsOn = true
                    activeEngine = "sing-box (Анти-БС)"
                    detail = "sing-box • TCP+UDP + DoH через прокси"
                }

                BypassMode.DPI_ONLY -> {
                    startCiadpi()
                    tcpUpstreamPort = BypassConfig.LOCAL_CIADPI_PORT
                    udpUpstreamPort = 0
                    dohTunnelPort = 0
                    smartDnsOn = false
                    activeEngine = "DPI"
                    detail = "Только DPI-обход (ciadpi)"
                }
            }

            // Start live SmartDohResolver (tunneling DoH through SOCKS5 when WARP / sing-box is active)
            val liveResolver = SmartDohResolver(
                protectSocket = { sock -> protect(sock) },
                smartDnsEnabled = { smartDnsOn },
                smartDnsScope = { prefs.smartDnsScope },
                defaultProvider = { prefs.defaultDoh },
                customDoh = customDoh,
                upstreamSocksPort = { dohTunnelPort }
            )
            dohResolver = liveResolver

            val mux = LocalSocksDnsMux(
                listenPort = BypassConfig.LOCAL_SOCKS_MUX_PORT,
                tcpUpstreamPort = tcpUpstreamPort,
                udpUpstreamPort = udpUpstreamPort,
                dohResolver = liveResolver,
                protectTcp = { sock -> protect(sock) },
                protectUdp = { ds -> protect(ds) }
            )
            mux.start()
            socksMux = mux

            // Build Android VPN TUN interface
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

            val yamlFile = File(cacheDir, "hev-tunnel.yml")
            yamlFile.writeText(buildHevYaml(), Charsets.UTF_8)

            val started = TProxyService.TProxyStartService(yamlFile.absolutePath, tun.fd)
            if (!started) {
                throw IllegalStateException("Не удалось запустить hev-socks5-tunnel.")
            }

            updateStatus(VpnRunState.RUNNING, detail, mode, smartDnsOn, activeEngine)
            updateNotification(detail)
            requestTileRefresh()
        } catch (e: Exception) {
            val msg = e.message ?: "Не удалось запустить VPN"
            val isWhitelist = msg.contains("белый список", ignoreCase = true) ||
                msg.contains("блокирует SmartDNS", ignoreCase = true)
            cleanupSync()
            updateStatus(VpnRunState.ERROR, msg, mode, false, "", whitelistWarning = isWhitelist)
            stopForeground(STOP_FOREGROUND_REMOVE)
            stopSelf()
            requestTileRefresh()
        } finally {
            busy.set(false)
        }
    }

    private fun startCiadpi() {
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
        val tail = ArrayDeque<String>()
        val proc = ProcessBuilder(cmd)
            .redirectErrorStream(true)
            .directory(cacheDir)
            .start()
        ciadpiProcess = proc
        drainProcessOutput(proc, tail)
        Thread.sleep(250)
        if (!proc.isAlive) {
            throw IllegalStateException("ciadpi завершился сразу: ${tailText(tail)}")
        }
    }

    private fun hasUsqueBinary(): Boolean =
        File(applicationInfo.nativeLibraryDir, "libusque.so").exists()

    private fun tryStartUsqueVerified(
        probeResolver: SmartDohResolver,
        customSni: String,
        mode: BypassMode
    ): Boolean {
        return try {
            val usqueBin = File(applicationInfo.nativeLibraryDir, "libusque.so")
            if (!usqueBin.exists()) return false
            val configFile = File(filesDir, "usque-config.json")

            if (!configFile.exists() || configFile.length() < 50L) {
                updateStatus(VpnRunState.STARTING, "Регистрирую встроенный WARP MASQUE...", mode, false, "")
                val regTail = ArrayDeque<String>()
                val regProc = ProcessBuilder(
                    usqueBin.absolutePath,
                    "-c", configFile.absolutePath,
                    "register", "-a"
                )
                    .redirectErrorStream(true)
                    .directory(filesDir)
                    .start()
                drainProcessOutput(regProc, regTail)
                val finished = regProc.waitFor(25, TimeUnit.SECONDS)
                if (!finished || regProc.exitValue() != 0 || !configFile.exists() || configFile.length() < 50L) {
                    try { regProc.destroyForcibly() } catch (_: Exception) {}
                    try { if (configFile.exists() && configFile.length() < 50L) configFile.delete() } catch (_: Exception) {}
                    return false
                }
            }

            updateStatus(VpnRunState.STARTING, "Поднимаю туннель WARP MASQUE h2...", mode, false, "")
            val cmd = mutableListOf(
                usqueBin.absolutePath,
                "-c", configFile.absolutePath,
                "socks",
                "-b", "127.0.0.1",
                "-p", BypassConfig.LOCAL_USQUE_SOCKS_PORT.toString(),
                "--http2",
                "-S",
                "-m", "1280",
                "--always-reconnect",
                "-d", "111.88.96.54",
                "-d", "1.1.1.1"
            )
            if (customSni.isNotBlank()) {
                cmd.add("-s")
                cmd.add(customSni.trim())
            }
            val tail = ArrayDeque<String>()
            val proc = ProcessBuilder(cmd)
                .redirectErrorStream(true)
                .directory(filesDir)
                .start()
            usqueProcess = proc
            drainProcessOutput(proc, tail)

            if (!waitForLocalPort(BypassConfig.LOCAL_USQUE_SOCKS_PORT, proc, timeoutMs = 8000L)) {
                stopProcess(proc)
                usqueProcess = null
                return false
            }

            val ok = probeResolver.isReachable(DohProvider.CLOUDFLARE, viaSocksPort = BypassConfig.LOCAL_USQUE_SOCKS_PORT)
            if (!ok) {
                stopProcess(proc)
                usqueProcess = null
                return false
            }
            true
        } catch (_: Exception) {
            stopProcess(usqueProcess)
            usqueProcess = null
            false
        }
    }

    private fun startSingBox(uri: String, sniOverride: String, tlsFragment: Boolean) {
        val bin = File(applicationInfo.nativeLibraryDir, "libsingbox.so")
        if (!bin.exists()) {
            throw IllegalStateException("Не найден встроенный модуль libsingbox.so для этого процессора.")
        }
        val json = SingBoxConfigBuilder.buildConfigJson(
            rawUri = uri,
            listenPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT,
            customSniOverride = sniOverride,
            enableTlsFragment = tlsFragment
        )
        val cfgFile = File(cacheDir, "sing-box.json")
        cfgFile.writeText(json, Charsets.UTF_8)
        try {
            cfgFile.setReadable(false, false)
            cfgFile.setReadable(true, true)
        } catch (_: Exception) {}

        val tail = ArrayDeque<String>()
        val proc = ProcessBuilder(bin.absolutePath, "run", "-c", cfgFile.absolutePath)
            .redirectErrorStream(true)
            .directory(cacheDir)
            .start()
        singBoxProcess = proc
        drainProcessOutput(proc, tail)

        if (!waitForLocalPort(BypassConfig.LOCAL_SINGBOX_SOCKS_PORT, proc, timeoutMs = 6000L)) {
            stopProcess(proc)
            singBoxProcess = null
            throw IllegalStateException("sing-box не запустился: ${tailText(tail)}")
        }
    }

    private fun waitForLocalPort(port: Int, proc: Process, timeoutMs: Long): Boolean {
        val deadline = System.currentTimeMillis() + timeoutMs
        while (System.currentTimeMillis() < deadline) {
            if (!proc.isAlive) return false
            try {
                Socket().use { s ->
                    s.connect(InetSocketAddress("127.0.0.1", port), 350)
                    return true
                }
            } catch (_: Exception) {
                Thread.sleep(200)
            }
        }
        return false
    }

    private fun drainProcessOutput(proc: Process, tail: ArrayDeque<String>) {
        serviceScope.launch {
            try {
                proc.inputStream.bufferedReader().useLines { lines ->
                    lines.forEach { line ->
                        if (line.isNotBlank()) {
                            synchronized(tail) {
                                if (tail.size >= 6) tail.removeFirst()
                                tail.addLast(line.take(180))
                            }
                        }
                    }
                }
            } catch (_: Exception) {}
        }
    }

    private fun tailText(tail: ArrayDeque<String>): String =
        synchronized(tail) { tail.joinToString(" | ").ifBlank { "проверьте параметры" } }

    private fun applyExclusions(builder: Builder, pm: PackageManager) {
        // Always exclude ZapretHub itself so ciadpi, usque, sing-box & SmartDohResolver never loop through TUN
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
            updateStatus(VpnRunState.STOPPING, "Остановка...", prefs.bypassMode, false, "")
            cleanupSync()
            updateStatus(VpnRunState.IDLE, "Защита выключена", prefs.bypassMode, false, "")
            if (!keepService) {
                stopForeground(STOP_FOREGROUND_REMOVE)
                stopSelf()
            }
            requestTileRefresh()
        } finally {
            busy.set(false)
        }
    }

    private fun stopProcess(proc: Process?) {
        if (proc == null) return
        try { proc.destroy() } catch (_: Exception) {}
        try {
            if (!proc.waitFor(1000, TimeUnit.MILLISECONDS)) {
                proc.destroyForcibly()
            }
        } catch (_: Exception) {}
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

        stopProcess(ciadpiProcess); ciadpiProcess = null
        stopProcess(usqueProcess); usqueProcess = null
        stopProcess(singBoxProcess); singBoxProcess = null

        // Remove ephemeral configs (proxy URI / tunnel yaml) from cache immediately on stop
        try { File(cacheDir, "sing-box.json").delete() } catch (_: Exception) {}
        try { File(cacheDir, "hev-tunnel.yml").delete() } catch (_: Exception) {}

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
        if (mgr.getNotificationChannel(CHANNEL_ID) == null) {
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

        private fun updateStatus(
            state: VpnRunState,
            detail: String,
            mode: BypassMode,
            smartDnsActive: Boolean,
            activeEngine: String,
            whitelistWarning: Boolean = false
        ) {
            _status.value = VpnStatusSnapshot(state, detail, mode, smartDnsActive, activeEngine, whitelistWarning)
        }
    }
}
