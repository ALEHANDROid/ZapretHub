package io.github.alehandroid.zaprethub.vpn

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.ComponentName
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.net.ConnectivityManager
import android.net.Network
import kotlinx.coroutines.delay
import kotlinx.coroutines.Job
import android.os.SystemClock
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
import io.github.alehandroid.zaprethub.core.CiadpiAutoTuner
import io.github.alehandroid.zaprethub.core.DohProvider
import io.github.alehandroid.zaprethub.core.DpiPreset
import io.github.alehandroid.zaprethub.core.LocalSocksDnsMux
import io.github.alehandroid.zaprethub.core.RoutingMode
import io.github.alehandroid.zaprethub.core.SingBoxConfigBuilder
import io.github.alehandroid.zaprethub.core.SmartDnsScope
import io.github.alehandroid.zaprethub.core.SmartDohResolver
import io.github.alehandroid.zaprethub.core.UsqueTransport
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
import java.util.concurrent.Executors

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
    val activeSocksPort: Int = 0,
    val connectedAt: Long = 0,
    val health: String = "",
    val dnsOk: Boolean? = null,
    val httpsOk: Boolean? = null,
    val whitelistWarning: Boolean = false
)

class ZapretVpnService : VpnService() {
    private val serviceScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val commands = Executors.newSingleThreadExecutor()
    @Synchronized private fun enqueue(command: () -> Unit) {
        if (!destroyed) commands.execute(command)
    }
    private val report by lazy { StartupReport(this) }
    private var healthJob: Job? = null
    private var handoffJob: Job? = null
    @Volatile private var destroyed = false
    @Volatile private var stopRequested = false

    private var tunInterface: ParcelFileDescriptor? = null
    private var ciadpiProcess: Process? = null
    private var usqueProcess: Process? = null
    private var singBoxProcess: Process? = null
    private var socksMux: LocalSocksDnsMux? = null
    private var dohResolver: SmartDohResolver? = null
    @Volatile private var networkCallback: ConnectivityManager.NetworkCallback? = null
    private lateinit var prefs: AppPreferences

    override fun onCreate() {
        super.onCreate()
        prefs = AppPreferences(this)
        ensureNotificationChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val action = intent?.action
        if (action == ACTION_STOP) {
            requestStop()
            return START_NOT_STICKY
        }
        try {
            startForegroundCompat(buildNotification("Запуск VPN…"))
        } catch (e: RuntimeException) {
            report.record("foreground", e)
            updateStatus(VpnRunState.ERROR, "Android отклонил запуск службы VPN", prefs.bypassMode, false, "")
            stopSelf(startId)
            return START_NOT_STICKY
        }
        commands.execute {
            if (destroyed || stopRequested) return@execute
            if (tunInterface != null) {
                if (action != ACTION_RESTART) return@execute
                stopVpnInternal(keepService = true)
            }
            startVpnInternal()
        }
        return START_STICKY
    }

    override fun onRevoke() = requestStop()

    private fun requestStop() {
        stopRequested = true
        updateStatus(VpnRunState.STOPPING, "Завершаю подключение…", prefs.bypassMode, false, "")
        enqueue { stopVpnInternal() }
    }

    @Synchronized override fun onDestroy() {
        destroyed = true
        serviceScope.cancel()
        commands.execute { cleanupSync() }
        commands.shutdown()
        super.onDestroy()
    }

    private fun startVpnInternal(allowRollback: Boolean = true) {
        if (destroyed || stopRequested) return
        val mode = prefs.bypassMode
        val tuning = prefs.tuning()
        report.record("start ${mode.id}")
        val scope = prefs.smartDnsScope
        val scopeLabel = if (scope == SmartDnsScope.ALL_NON_RU) "все игры" else "список игр"
        val customDoh = { BypassConfig.parseCustomDoh(prefs.customDohUrl, prefs.customDohIp) }

        try {
            updateStatus(VpnRunState.STARTING, "Подготовка локального туннеля...", mode, false, "")

            val probeResolver = SmartDohResolver(
                protectSocket = { sock -> protect(sock) },
                smartDnsEnabled = { true },
                smartDnsScope = { scope },
                defaultProvider = { prefs.defaultDoh },
                customDoh = customDoh,
                upstreamSocksPort = { 0 },
                suppressIpv6Aaaa = { prefs.blockIpv6Leak }
            )

            var tcpUpstreamPort = 0
            var udpUpstreamPort = 0
            var dohTunnelPort = 0
            var smartDnsOn = prefs.smartDnsEnabled && mode != BypassMode.DPI_ONLY
            var isIpv4OnlyEngine = true
            var activeEngine: String
            var detail: String

            when (mode) {
                BypassMode.AUTO_WHITELIST_CASCADE -> {
                    if (prefs.preferFullGameTunnel) {
                        // Full-tunnel priority for IP-geo-blocked & UDP-throttled games (non-RU egress IP!)
                        val nodeCount = SingBoxConfigBuilder.countValidNodes(prefs.customProxyUri)
                        if (nodeCount > 0 && tryStartSingBoxVerified(probeResolver, mode, nodeCount)) {
                            tcpUpstreamPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT
                            udpUpstreamPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT
                            dohTunnelPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT
                            smartDnsOn = true
                            isIpv4OnlyEngine = false
                            activeEngine = "sing-box ($nodeCount)"
                            detail = if (nodeCount >= 2) {
                                "Полный туннель: sing-box urltest ($nodeCount узла, TCP+UDP)"
                            } else {
                                "Полный туннель: sing-box (TCP+UDP + DoH)"
                            }
                        } else if (hasUsqueBinary()) {
                            val transport = tryStartUsqueWithFallback(probeResolver, mode)
                            if (transport != null) {
                                tcpUpstreamPort = BypassConfig.LOCAL_USQUE_SOCKS_PORT
                                udpUpstreamPort = BypassConfig.LOCAL_USQUE_SOCKS_PORT
                                dohTunnelPort = BypassConfig.LOCAL_USQUE_SOCKS_PORT
                                smartDnsOn = true
                                isIpv4OnlyEngine = true
                                activeEngine = "WARP $transport"
                                detail = "Полный игровой туннель: WARP MASQUE $transport (не-RU IP, TCP+UDP)"
                            } else {
                                throw IllegalStateException(
                                    "Не удалось поднять полный туннель (WARP и sing-box недоступны). Добавьте рабочий VLESS/Reality/Hysteria2 узел в Настройках → «Анти-БС / Прокси»."
                                )
                            }
                        } else {
                            throw IllegalStateException(
                                "Для полного игрового туннеля нужен arm64-v8a (WARP) либо ссылка VLESS/Hysteria2/TUIC в Настройках."
                            )
                        }
                    } else {
                        updateStatus(VpnRunState.STARTING, "Проверяю доступность SmartDNS...", mode, false, "")
                        val primary = prefs.defaultDoh
                        report.record("DNS probe")
                        val smartOk = probeResolver.isReachable(primary) ||
                            (primary != DohProvider.XBOX_DNS && probeResolver.isReachable(DohProvider.XBOX_DNS)) ||
                            (primary != DohProvider.COMSS_DNS && probeResolver.isReachable(DohProvider.COMSS_DNS)) ||
                            (primary != DohProvider.CLOUDFLARE && probeResolver.isReachable(DohProvider.CLOUDFLARE))

                        if (smartOk) {
                            val chosen = resolveAndStartCiadpi(mode)
                            tcpUpstreamPort = BypassConfig.LOCAL_CIADPI_PORT
                            udpUpstreamPort = 0
                            dohTunnelPort = 0
                            smartDnsOn = true
                            isIpv4OnlyEngine = true
                            activeEngine = "DPI + SmartDNS"
                            detail = "ciadpi (${chosen.id}) + SmartDNS ($scopeLabel)"
                        } else {
                            val transport = if (hasUsqueBinary()) {
                                tryStartUsqueWithFallback(probeResolver, mode)
                            } else null

                            if (transport != null) {
                                tcpUpstreamPort = BypassConfig.LOCAL_USQUE_SOCKS_PORT
                                udpUpstreamPort = BypassConfig.LOCAL_USQUE_SOCKS_PORT
                                dohTunnelPort = BypassConfig.LOCAL_USQUE_SOCKS_PORT
                                smartDnsOn = true
                                isIpv4OnlyEngine = true
                                activeEngine = "WARP $transport"
                                detail = "SmartDNS заблокирован → активен WARP MASQUE $transport (TCP+UDP)"
                            } else {
                                val nodeCount = SingBoxConfigBuilder.countValidNodes(prefs.customProxyUri)
                                if (nodeCount > 0 && tryStartSingBoxVerified(probeResolver, mode, nodeCount)) {
                                    tcpUpstreamPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT
                                    udpUpstreamPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT
                                    dohTunnelPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT
                                    smartDnsOn = true
                                    isIpv4OnlyEngine = false
                                    activeEngine = "sing-box ($nodeCount)"
                                    detail = "Анти-БС: sing-box ($nodeCount узел/узла, TCP+UDP + DoH)"
                                } else {
                                    throw IllegalStateException(
                                        "Не удалось подключиться к DNS и WARP. Проверьте сеть. " +
                                            "Добавьте доступный релей (RU VPS → EU, VLESS/Reality, Hysteria2, TUIC или подписку) в Настройках → «Анти-БС / Прокси»."
                                    )
                                }
                            }
                        }
                    }
                }

                BypassMode.DPI_AND_ALL_SMARTDNS -> {
                    val chosen = resolveAndStartCiadpi(mode)
                    tcpUpstreamPort = BypassConfig.LOCAL_CIADPI_PORT
                    udpUpstreamPort = 0
                    dohTunnelPort = 0
                    isIpv4OnlyEngine = true
                    activeEngine = if (smartDnsOn) "DPI + SmartDNS" else "DPI"
                    detail = if (smartDnsOn) {
                        "ciadpi (${chosen.id}) + SmartDNS ($scopeLabel)"
                    } else {
                        "Только ciadpi (${chosen.id})"
                    }
                }

                BypassMode.SMARTDNS_ONLY -> {
                    tcpUpstreamPort = 0
                    udpUpstreamPort = 0
                    dohTunnelPort = 0
                    smartDnsOn = true
                    isIpv4OnlyEngine = true
                    activeEngine = "SmartDNS"
                    detail = "SmartDNS ($scopeLabel) • мин. расход батареи"
                }

                BypassMode.WARP_MASQUE_H2 -> {
                    if (!hasUsqueBinary()) {
                        throw IllegalStateException(
                            "Встроенный модуль libusque.so доступен только для arm64-v8a. Используйте sing-box или SmartDNS."
                        )
                    }
                    val transport = tryStartUsqueWithFallback(probeResolver, mode)
                        ?: throw IllegalStateException(
                            "Cloudflare WARP MASQUE не подключился (возможно, оператор режет подсети Cloudflare — используйте релей в sing-box)."
                        )
                    tcpUpstreamPort = BypassConfig.LOCAL_USQUE_SOCKS_PORT
                    udpUpstreamPort = BypassConfig.LOCAL_USQUE_SOCKS_PORT
                    dohTunnelPort = BypassConfig.LOCAL_USQUE_SOCKS_PORT
                    smartDnsOn = true
                    isIpv4OnlyEngine = true
                    activeEngine = "WARP $transport"
                    detail = "WARP MASQUE $transport • полный TCP+UDP не-RU туннель"
                }

                BypassMode.CUSTOM_SINGBOX -> {
                    val uri = prefs.customProxyUri
                    val err = SingBoxConfigBuilder.validateUri(uri)
                    if (err != null) throw IllegalStateException(err)
                    val nodeCount = SingBoxConfigBuilder.countValidNodes(uri)
                    updateStatus(VpnRunState.STARTING, "Запускаю sing-box ($nodeCount узл.)...", mode, false, "")
                    startSingBox(uri, prefs.customProxySniOverride, prefs.singBoxTlsFragment)
                    tcpUpstreamPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT
                    udpUpstreamPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT
                    dohTunnelPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT
                    smartDnsOn = true
                    isIpv4OnlyEngine = false
                    activeEngine = "sing-box ($nodeCount)"
                    detail = if (nodeCount >= 2) {
                        "sing-box urltest ($nodeCount узла) • TCP+UDP + DoH"
                    } else {
                        "sing-box • TCP+UDP + DoH через прокси"
                    }
                }

                BypassMode.DPI_ONLY -> {
                    val chosen = resolveAndStartCiadpi(mode)
                    tcpUpstreamPort = BypassConfig.LOCAL_CIADPI_PORT
                    udpUpstreamPort = 0
                    dohTunnelPort = 0
                    smartDnsOn = false
                    isIpv4OnlyEngine = true
                    activeEngine = "DPI"
                    detail = "Только DPI-обход (${chosen.id})"
                }
            }

            val suppressIpv6 = prefs.blockIpv6Leak && isIpv4OnlyEngine
            val liveResolver = SmartDohResolver(
                protectSocket = { sock -> protect(sock) },
                smartDnsEnabled = { smartDnsOn },
                smartDnsScope = { prefs.smartDnsScope },
                defaultProvider = { prefs.defaultDoh },
                customDoh = customDoh,
                upstreamSocksPort = { dohTunnelPort },
                suppressIpv6Aaaa = { suppressIpv6 }
            )
            dohResolver = liveResolver

            if (destroyed || stopRequested) return
            report.record("local SOCKS5")
            val mux = LocalSocksDnsMux(
                listenPort = BypassConfig.LOCAL_SOCKS_MUX_PORT,
                tcpUpstreamPort = tcpUpstreamPort,
                udpUpstreamPort = udpUpstreamPort,
                dohResolver = liveResolver,
                protectTcp = { sock -> protect(sock) },
                protectUdp = { ds -> protect(ds) },
                blockIpv6Connect = suppressIpv6,
                interceptPrivateDns = prefs.interceptPrivateDns && smartDnsOn,
                dropQuicInDpiMode = prefs.dropQuicInDpiMode
            )
            mux.start()
            socksMux = mux
            mux.verifyLocalHandshake()

            // Build Android VPN TUN interface (capture IPv6 too when blockIpv6Leak enabled!)
            val builder = Builder()
                .setSession("ZapretHub")
                .setMtu(BypassConfig.TUN_MTU)
                .addAddress(BypassConfig.TUN_IPV4, 30)
                .addRoute("0.0.0.0", 0)
                .addDnsServer(BypassConfig.TUN_DNS_IPV4)
                .setBlocking(false)

            if (prefs.blockIpv6Leak) {
                try {
                    builder.addAddress(BypassConfig.TUN_IPV6, 126)
                    builder.addRoute("::", 0)
                } catch (_: Exception) {}
            }

            val pm = packageManager
            if (prefs.routingMode == RoutingMode.SELECTED_ONLY) {
                val allowed = selectedApplications(prefs.selectedPackages, packageName) { isInstalled(pm, it) }
                for (pkg in allowed) builder.addAllowedApplication(pkg)
            } else {
                applyExclusions(builder, pm)
            }

            if (destroyed || stopRequested) return
            report.record("VPN permission / TUN")
            val tun = builder.establish()
                ?: throw IllegalStateException("Система отклонила создание VPN-интерфейса (выдайте разрешение VPN).")
            tunInterface = tun

            val yamlFile = File(cacheDir, "hev-tunnel.yml")
            yamlFile.writeText(buildHevYaml(includeIpv6 = prefs.blockIpv6Leak), Charsets.UTF_8)

            report.record("native bridge")
            val started = try {
                val accepted = TProxyService.TProxyStartService(yamlFile.absolutePath, tun.fd)
                if (accepted) {
                    // Verify the worker survived initialization before reporting a connected VPN.
                    Thread.sleep(500)
                    check(TProxyService.TProxyIsRunning()) { "Модуль VPN завершился при запуске" }
                }
                accepted
            } catch (e: LinkageError) {
                report.record("JNI", e)
                throw IllegalStateException("Не удалось загрузить VPN-модуль для ${Build.SUPPORTED_ABIS.firstOrNull()}", e)
            }
            if (!started) {
                throw IllegalStateException("Не удалось запустить hev-socks5-tunnel.")
            }

            if (stopRequested || destroyed) return
            registerNetworkHandoffCallback()
            val liveSocks = if (udpUpstreamPort > 0) udpUpstreamPort else tcpUpstreamPort
            updateStatus(VpnRunState.RUNNING, detail, mode, smartDnsOn, activeEngine, liveSocks)
            updateNotification(detail)
            requestTileRefresh()
            report.record("TUN started")
            val session = _status.value
            healthJob = serviceScope.launch {
                delay(1500)
                if (!TProxyService.TProxyIsRunning()) {
                    enqueue {
                        if (_status.value === session) {
                            report.record("native bridge exited")
                            cleanupSync()
                            updateStatus(VpnRunState.ERROR, "Модуль VPN завершился после запуска", mode, false, "")
                            stopForeground(STOP_FOREGROUND_REMOVE)
                            requestTileRefresh()
                            stopSelf()
                        }
                    }
                    return@launch
                }
                val result = ConnectionHealth.check(liveResolver)
                if (_status.compareAndSet(session, session.copy(health = result.summary, dnsOk = result.dns, httpsOk = result.https))) {
                    report.record(result.summary)
                    if (result.verified) prefs.rememberWorking(mode, tuning)
                }
            }
        } catch (e: Exception) {
            if (stopRequested || destroyed) return
            report.record("startup failed", e)
            val msg = e.message ?: "Не удалось запустить VPN"
            val isWhitelist = msg.contains("белый список", ignoreCase = true) ||
                msg.contains("блокирует SmartDNS", ignoreCase = true)
            cleanupSync()
            if (allowRollback && prefs.restoreWorking(mode, tuning)) {
                report.record("restoring verified preset and DNS")
                startVpnInternal(allowRollback = false)
                return
            }
            updateStatus(VpnRunState.ERROR, msg, mode, false, "", 0, whitelistWarning = isWhitelist)
            stopForeground(STOP_FOREGROUND_REMOVE)
            stopSelf()
            requestTileRefresh()
        }
    }

    private fun resolveAndStartCiadpi(mode: BypassMode): DpiPreset {
        report.record("local engine")
        val ciadpiBin = File(applicationInfo.nativeLibraryDir, "libciadpi.so")
        if (!ciadpiBin.exists()) {
            throw IllegalStateException("Не найден встроенный модуль libciadpi.so для этого процессора.")
        }
        val selected = prefs.dpiPreset
        val effective = if (selected == DpiPreset.AUTO_TUNE) {
            updateStatus(VpnRunState.STARTING, "Автоподбор стратегии ciadpi (16+ КБ)...", mode, false, "")
            val res = CiadpiAutoTuner.findBestPreset(ciadpiBin, cacheDir) { step ->
                if (stopRequested || destroyed) throw java.util.concurrent.CancellationException()
                updateStatus(VpnRunState.STARTING, step, mode, false, "")
            }
            if (res.passedAll) {
                prefs.lastBestDpiPreset = res.bestPreset.id
                res.bestPreset
            } else {
                DpiPreset.fromId(prefs.lastBestDpiPreset).takeIf { it != DpiPreset.AUTO_TUNE }
                    ?: DpiPreset.AUTO_BALANCED
            }
        } else {
            selected
        }

        val cmd = mutableListOf(
            ciadpiBin.absolutePath,
            "-i", "127.0.0.1",
            "-p", BypassConfig.LOCAL_CIADPI_PORT.toString()
        )
        cmd.addAll(effective.args)
        val tail = ArrayDeque<String>()
        val proc = ProcessBuilder(cmd)
            .redirectErrorStream(true)
            .directory(cacheDir)
            .start()
        ciadpiProcess = proc
        drainProcessOutput(proc, tail)
        if (!waitForLocalPort(BypassConfig.LOCAL_CIADPI_PORT, proc, 4000)) {
            throw IllegalStateException("ciadpi не открыл локальный порт: ${tailText(tail)}")
        }
        return effective
    }

    private fun hasUsqueBinary(): Boolean =
        File(applicationInfo.nativeLibraryDir, "libusque.so").exists()

    private fun tryStartUsqueWithFallback(probeResolver: SmartDohResolver, mode: BypassMode): String? {
        val attempts = when (prefs.usqueTransport) {
            UsqueTransport.AUTO_H2_THEN_H3 -> listOf(true to "h2", false to "h3")
            UsqueTransport.HTTP2_ONLY -> listOf(true to "h2")
            UsqueTransport.HTTP3_ONLY -> listOf(false to "h3")
        }
        for ((useHttp2, label) in attempts) {
            updateStatus(VpnRunState.STARTING, "Подключаю WARP MASQUE $label...", mode, false, "")
            if (tryStartUsqueSingle(probeResolver, useHttp2, mode)) {
                return label
            }
        }
        return null
    }

    private fun tryStartUsqueSingle(
        probeResolver: SmartDohResolver,
        useHttp2: Boolean,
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

            val cmd = mutableListOf(
                usqueBin.absolutePath,
                "-c", configFile.absolutePath,
                "socks",
                "-b", "127.0.0.1",
                "-p", BypassConfig.LOCAL_USQUE_SOCKS_PORT.toString(),
                "-S",
                "-m", "1280",
                "--always-reconnect",
                "--udp-timeout", "0",
                "-d", "111.88.96.54",
                "-d", "1.1.1.1"
            )
            if (useHttp2) cmd.add("--http2")
            val port = prefs.usqueCustomPort
            if (port in 1..65535 && port != 443) {
                cmd.add("-P")
                cmd.add(port.toString())
            }
            val customSni = prefs.usqueCustomSni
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

    private fun tryStartSingBoxVerified(
        probeResolver: SmartDohResolver,
        mode: BypassMode,
        nodeCount: Int
    ): Boolean {
        return try {
            updateStatus(VpnRunState.STARTING, "Проверяю sing-box ($nodeCount узл.)...", mode, false, "")
            startSingBox(prefs.customProxyUri, prefs.customProxySniOverride, prefs.singBoxTlsFragment)
            if (!probeResolver.isReachable(DohProvider.CLOUDFLARE, viaSocksPort = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT)) {
                stopProcess(singBoxProcess)
                singBoxProcess = null
                false
            } else {
                true
            }
        } catch (_: Exception) {
            stopProcess(singBoxProcess)
            singBoxProcess = null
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

    private fun registerNetworkHandoffCallback() {
        unregisterNetworkHandoffCallback()
        val cm = getSystemService(ConnectivityManager::class.java) ?: return
        val cb = object : ConnectivityManager.NetworkCallback() {
            private var last = cm.activeNetwork
            override fun onAvailable(network: Network) {
                if (networkCallback !== this || network == last) return
                last = network
                val owner = this
                handoffJob?.cancel()
                handoffJob = serviceScope.launch {
                    delay(1500)
                    if (destroyed || cm.activeNetwork != network) return@launch
                    enqueue {
                        if (networkCallback === owner && !destroyed && tunInterface != null) {
                            report.record("network changed")
                            stopVpnInternal(keepService = true)
                            startVpnInternal()
                        }
                    }
                }
            }
        }
        try {
            networkCallback = cb
            cm.registerDefaultNetworkCallback(cb)
        } catch (_: Exception) {}
    }

    private fun unregisterNetworkHandoffCallback() {
        val cb = networkCallback ?: return
        networkCallback = null
        try {
            getSystemService(ConnectivityManager::class.java)?.unregisterNetworkCallback(cb)
        } catch (_: Exception) {}
    }

    private fun waitForLocalPort(port: Int, proc: Process, timeoutMs: Long): Boolean {
        val deadline = System.currentTimeMillis() + timeoutMs
        while (!stopRequested && !destroyed && System.currentTimeMillis() < deadline) {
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
        builder.addDisallowedApplication(packageName)
        val excluded = buildSet {
            addAll(prefs.excludedPackages)
            if (prefs.excludeRuAppsByDefault) addAll(BypassConfig.DEFAULT_EXCLUDED_RU_PACKAGES)
        }
        for (pkg in excluded) {
            if (pkg == packageName) continue
            if (isInstalled(pm, pkg)) {
                builder.addDisallowedApplication(pkg)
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

    private fun stopVpnInternal(keepService: Boolean = false) {
        updateStatus(VpnRunState.STOPPING, "Остановка...", prefs.bypassMode, false, "")
        cleanupSync()
        updateStatus(VpnRunState.IDLE, "Защита выключена", prefs.bypassMode, false, "")
        if (!keepService) {
            report.record("VPN stopped")
            stopRequested = false
            stopForeground(STOP_FOREGROUND_REMOVE)
            stopSelf()
        }
        requestTileRefresh()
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
        healthJob?.cancel()
        handoffJob?.cancel()
        unregisterNetworkHandoffCallback()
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

        fun transferredBytes(): Long {
            if (_status.value.state != VpnRunState.RUNNING) return 0
            val stats = try { TProxyService.TProxyGetStats() } catch (_: LinkageError) { null } ?: return 0
            return if (stats.size >= 4) stats[1] + stats[3] else 0
        }

        private val _status = MutableStateFlow(VpnStatusSnapshot())
        val status: StateFlow<VpnStatusSnapshot> = _status.asStateFlow()

        private fun updateStatus(
            state: VpnRunState,
            detail: String,
            mode: BypassMode,
            smartDnsActive: Boolean,
            activeEngine: String,
            activeSocksPort: Int = 0,
            whitelistWarning: Boolean = false
        ) {
            _status.value = VpnStatusSnapshot(
                state, detail, mode, smartDnsActive, activeEngine, activeSocksPort,
                connectedAt = if (state == VpnRunState.RUNNING) SystemClock.elapsedRealtime() else 0,
                whitelistWarning = whitelistWarning
            )
        }
    }
}
