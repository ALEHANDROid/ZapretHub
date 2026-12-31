package io.github.alehandroid.zaprethub.ui

import android.Manifest
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.ColorStateList
import android.graphics.drawable.GradientDrawable
import android.net.Uri
import android.net.VpnService
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.View
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import io.github.alehandroid.zaprethub.BuildConfig
import io.github.alehandroid.zaprethub.core.AppPreferences
import io.github.alehandroid.zaprethub.core.AppUpdateChecker
import io.github.alehandroid.zaprethub.core.BypassConfig
import io.github.alehandroid.zaprethub.core.BypassMode
import io.github.alehandroid.zaprethub.core.DohProvider
import io.github.alehandroid.zaprethub.core.MediaProbe
import io.github.alehandroid.zaprethub.core.SmartDnsScope
import io.github.alehandroid.zaprethub.core.SmartDohResolver
import io.github.alehandroid.zaprethub.databinding.ActivityMainBinding
import io.github.alehandroid.zaprethub.vpn.VpnRunState
import io.github.alehandroid.zaprethub.vpn.VpnStatusSnapshot
import io.github.alehandroid.zaprethub.vpn.ZapretVpnService
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

class MainActivity : AppCompatActivity() {

    private lateinit var binding: ActivityMainBinding
    private lateinit var prefs: AppPreferences
    private var latestReleaseUrl: String = ""

    private val vpnPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { result ->
        if (result.resultCode == RESULT_OK) {
            startVpnService()
        } else {
            io.github.alehandroid.zaprethub.vpn.StartupReport(this).record("permission denied")
            binding.txtFooter.text = "Разрешение VPN отклонено."
        }
    }

    private val notificationPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { /* optional — VPN works even if notifications denied */ }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityMainBinding.inflate(layoutInflater)
        setContentView(binding.root)

        prefs = AppPreferences(this)
        binding.txtVersionBadge.text = "Android v${BuildConfig.VERSION_NAME}"
        syncDnsSwitch()

        binding.btnPower.setOnClickListener { onPowerClicked() }
        binding.btnOpenSettings.setOnClickListener {
            startActivity(Intent(this, SettingsActivity::class.java))
        }
        binding.btnConfigureAntiWl.setOnClickListener {
            startActivity(Intent(this, SettingsActivity::class.java))
        }
        binding.btnSelectApps.setOnClickListener {
            startActivity(Intent(this, AppSelectorActivity::class.java))
        }
        binding.switchSmartDns.setOnCheckedChangeListener { _, checked ->
            if (!prefs.bypassMode.canToggleSmartDns || prefs.smartDnsEnabled == checked) return@setOnCheckedChangeListener
            prefs.smartDnsEnabled = checked
            updateDnsSubtitle()
            refreshInstalledGames()
            if (ZapretVpnService.status.value.state == VpnRunState.RUNNING) {
                val restart = Intent(this, ZapretVpnService::class.java).apply {
                    action = ZapretVpnService.ACTION_RESTART
                }
                ContextCompat.startForegroundService(this, restart)
            }
            binding.txtFooter.text = if (checked) {
                "Универсальный обход региона (SmartDNS) включён"
            } else {
                "Обход региона через SmartDNS выключен"
            }
        }
        binding.btnShareReport.setOnClickListener {
            val report = io.github.alehandroid.zaprethub.vpn.StartupReport(this).export()
            val send = Intent(Intent.ACTION_SEND).setType("text/plain").putExtra(Intent.EXTRA_TEXT, report)
            startActivity(Intent.createChooser(send, "Отчёт VPN"))
        }
        binding.btnProbeAll.setOnClickListener { runMultiLayerNetworkProbe() }
        binding.btnPrivateDns.setOnClickListener { copyPrivateDnsAndOpenSettings() }
        binding.btnOpenRelease.setOnClickListener {
            if (latestReleaseUrl.isNotBlank()) openUrl(latestReleaseUrl)
        }
        binding.linkIssue.setOnClickListener {
            openUrl("https://github.com/ALEHANDROid/ZapretHub/issues/new/choose")
        }
        binding.linkGitHub.setOnClickListener {
            openUrl("https://github.com/ALEHANDROid/ZapretHub")
        }

        requestNotificationsIfNeeded()
        observeVpnStatus()
        checkUpdatesInBackground()
    }

    override fun onResume() {
        super.onResume()
        syncDnsSwitch()
        refreshInstalledGames()
        updateDnsSubtitle()
    }

    private fun observeVpnStatus() {
        lifecycleScope.launch {
            repeatOnLifecycle(Lifecycle.State.STARTED) {
                ZapretVpnService.status.collectLatest { snap ->
                    renderStatus(snap)
                    binding.txtMetrics.visibility = if (snap.connectedAt > 0) View.VISIBLE else View.GONE
                    if (snap.connectedAt == 0L) return@collectLatest
                    var bytes = ZapretVpnService.transferredBytes()
                    var time = android.os.SystemClock.elapsedRealtime()
                    var rate = "—"
                    while (true) {
                        val elapsed = android.text.format.DateUtils.formatElapsedTime((time - snap.connectedAt) / 1000)
                        binding.txtMetrics.text = "$elapsed   •   $rate\n" +
                            snap.health.ifEmpty { "Проверка DNS и HTTPS…" }
                        kotlinx.coroutines.delay(1000)
                        val now = android.os.SystemClock.elapsedRealtime()
                        val total = ZapretVpnService.transferredBytes()
                        rate = formatRate(total - bytes, now - time)
                        bytes = total
                        time = now
                    }
                }
            }
        }
    }

    private fun renderStatus(snap: VpnStatusSnapshot) {
        binding.btnPower.isEnabled = snap.state != VpnRunState.STOPPING
        syncDnsSwitch(snap.state)
        val ringBg = (binding.powerRing.background?.mutate() as? GradientDrawable)
        binding.whitelistBanner.visibility = if (snap.whitelistWarning) View.VISIBLE else View.GONE

        when (snap.state) {
            VpnRunState.RUNNING -> {
                ringBg?.setColor(0xFF0D3326.toInt())
                ringBg?.setStroke(dp(3), 0xFF10B981.toInt())
                binding.powerRing.background = ringBg
                binding.btnPower.text = "⏻\nОтключить"
                binding.btnPower.backgroundTintList = ColorStateList.valueOf(0xFF0F2E24.toInt())
                binding.btnPower.strokeColor = ColorStateList.valueOf(0xFF10B981.toInt())
                binding.txtHeadline.text = if (snap.dnsOk == false || snap.httpsOk == false)
                    "VPN включён · проверьте сеть" else "VPN подключён"
                binding.txtSubline.text = snap.detail.ifBlank { "Обход активен" }

                val engineLabel = snap.activeEngine.ifBlank { "Активен" }
                setDot(binding.dotMedia, binding.txtMediaStatus, snap.httpsOk,
                    when (snap.httpsOk) {
                        true -> engineLabel
                        false -> "Сбой HTTPS"
                        null -> "Проверка"
                    })
                setDot(
                    binding.dotGames,
                    binding.txtGamesStatus,
                    snap.smartDnsActive,
                    if (snap.smartDnsActive) {
                        if (prefs.smartDnsScope == SmartDnsScope.ALL_NON_RU) "Все не-.ru" else "Каталог"
                    } else {
                        "Выкл."
                    }
                )
                setDot(binding.dotDns, binding.txtDnsStatus, snap.dnsOk, when (snap.dnsOk) {
                    true -> "DoH"
                    false -> "Сбой"
                    null -> "Проверка"
                })
                binding.txtFooter.text = snap.health.ifEmpty { "Проверяю подключение…" }
            }
            VpnRunState.STARTING, VpnRunState.STOPPING -> {
                ringBg?.setColor(0xFF33260F.toInt())
                ringBg?.setStroke(dp(3), 0xFFF59E0B.toInt())
                binding.powerRing.background = ringBg
                binding.btnPower.text = if (snap.state == VpnRunState.STARTING) "Отменить" else "Остановка…"
                binding.btnPower.backgroundTintList = ColorStateList.valueOf(0xFF282012.toInt())
                binding.btnPower.strokeColor = ColorStateList.valueOf(0xFFF59E0B.toInt())
                binding.txtHeadline.text = if (snap.state == VpnRunState.STARTING) "Подключение..." else "Остановка..."
                binding.txtSubline.text = snap.detail
                binding.txtFooter.text = snap.detail
            }
            VpnRunState.ERROR -> {
                ringBg?.setColor(0xFF2B141B.toInt())
                ringBg?.setStroke(dp(3), 0xFFF43F5E.toInt())
                binding.powerRing.background = ringBg
                binding.btnPower.text = "Повторить"
                binding.btnPower.backgroundTintList = ColorStateList.valueOf(0xFF1B2538.toInt())
                binding.btnPower.strokeColor = ColorStateList.valueOf(0xFFF43F5E.toInt())
                binding.txtHeadline.text = if (snap.whitelistWarning) "Жёсткий белый список" else "Ошибка запуска"
                binding.txtSubline.text = snap.detail
                if (snap.whitelistWarning) binding.txtWhitelistBanner.text = snap.detail
                setDot(binding.dotMedia, binding.txtMediaStatus, false, "Ошибка")
                setDot(binding.dotGames, binding.txtGamesStatus, false, "Ошибка")
                setDot(binding.dotDns, binding.txtDnsStatus, false, "Ошибка")
                binding.txtFooter.text = snap.detail
            }
            VpnRunState.IDLE -> {
                ringBg?.setColor(0xFF162033.toInt())
                ringBg?.setStroke(dp(3), 0xFF334155.toInt())
                binding.powerRing.background = ringBg
                binding.btnPower.text = "⏻\nВключить"
                binding.btnPower.backgroundTintList = ColorStateList.valueOf(0xFF1B2538.toInt())
                binding.btnPower.strokeColor = ColorStateList.valueOf(0xFF475569.toInt())
                binding.txtHeadline.text = "Не подключено"
                binding.txtSubline.text = modeHint(prefs.bypassMode)
                binding.txtFooter.text = "Готово к подключению"
                setDot(binding.dotMedia, binding.txtMediaStatus, null, "Выкл.")
                setDot(binding.dotGames, binding.txtGamesStatus, null, "Готово")
                setDot(binding.dotDns, binding.txtDnsStatus, null, "Не пров.")
            }
        }
    }

    private fun modeHint(mode: BypassMode): String = when (mode) {
        BypassMode.AUTO_WHITELIST_CASCADE -> "Автоматический выбор подключения"
        BypassMode.DPI_AND_ALL_SMARTDNS -> "DPI и SmartDNS"
        BypassMode.SMARTDNS_ONLY -> "Только SmartDNS (минимальный расход батареи)"
        BypassMode.WARP_MASQUE_H2 -> "Встроенный WARP MASQUE h2 (полный TCP+UDP)"
        BypassMode.CUSTOM_SINGBOX -> "Анти-БС: пользовательский профиль sing-box"
        BypassMode.DPI_ONLY -> "Только DPI-обход (YouTube / Discord / Twitch)"
    }

    private fun setDot(dot: View, label: android.widget.TextView, state: Boolean?, text: String) {
        val bg = dot.background?.mutate() as? GradientDrawable
        val color = when (state) {
            true -> 0xFF10B981.toInt()
            false -> 0xFFF43F5E.toInt()
            null -> 0xFF64748B.toInt()
        }
        val textColor = when (state) {
            true -> 0xFF6EE7B7.toInt()
            false -> 0xFFFDA4AF.toInt()
            null -> 0xFF94A3B8.toInt()
        }
        bg?.setColor(color)
        dot.background = bg
        label.text = text
        label.setTextColor(textColor)
    }

    private fun onPowerClicked() {
        val st = ZapretVpnService.status.value.state
        if (st == VpnRunState.RUNNING || st == VpnRunState.STARTING) {
            val stopIntent = Intent(this, ZapretVpnService::class.java).apply {
                action = ZapretVpnService.ACTION_STOP
            }
            startService(stopIntent)
            return
        }

        try {
            val prepare = VpnService.prepare(this)
            if (prepare != null) vpnPermissionLauncher.launch(prepare) else startVpnService()
        } catch (e: RuntimeException) {
            io.github.alehandroid.zaprethub.vpn.StartupReport(this).record("VPN permission unavailable", e)
            binding.txtFooter.text = "Не удалось запросить доступ к VPN. Проверьте настройки Android."
        }
    }

    private fun startVpnService() {
        val intent = Intent(this, ZapretVpnService::class.java).apply {
            action = ZapretVpnService.ACTION_START
        }
        val report = io.github.alehandroid.zaprethub.vpn.StartupReport(this)
        report.record("start requested")
        try {
            ContextCompat.startForegroundService(this, intent)
        } catch (e: RuntimeException) {
            report.record("service rejected", e)
            binding.txtHeadline.text = "Не удалось запустить VPN"
            binding.txtSubline.text = "Android отклонил запуск. Поделитесь отчётом для диагностики."
        }
    }

    private fun refreshInstalledGames() {
        val pm = packageManager
        val installed = mutableListOf<String>()
        for (game in BypassConfig.KNOWN_GEO_GAMES) {
            val exists = try {
                pm.getPackageInfo(game.packageName, 0)
                true
            } catch (_: PackageManager.NameNotFoundException) {
                false
            }
            if (exists) installed.add(game.title)
        }

        val scopeText = when {
            !prefs.bypassMode.usesSmartDns(prefs.smartDnsEnabled) -> "SmartDNS выключен."
            prefs.smartDnsScope == SmartDnsScope.ALL_NON_RU -> "SmartDNS для доменов вне зон .ru, .su и .рф."
            else -> "SmartDNS для каталога игр и сервисов (${BypassConfig.SMART_DNS_DOMAINS.size} доменов)."
        }

        if (installed.isNotEmpty()) {
            binding.txtGamesSubtitle.text = "Найдено игр: ${installed.size} из ${BypassConfig.KNOWN_GEO_GAMES.size}"
            binding.txtGamesList.text = "На устройстве: ${installed.joinToString(", ")}\n$scopeText"
        } else {
            binding.txtGamesSubtitle.text = "Игр в каталоге — ${BypassConfig.KNOWN_GEO_GAMES.size}"
            binding.txtGamesList.text = scopeText
        }
    }

    private fun syncDnsSwitch(state: VpnRunState = ZapretVpnService.status.value.state) {
        val mode = prefs.bypassMode
        binding.switchSmartDns.isEnabled = mode.canToggleSmartDns &&
            state != VpnRunState.STARTING && state != VpnRunState.STOPPING
        binding.switchSmartDns.isChecked = mode.usesSmartDns(prefs.smartDnsEnabled)
    }

    private fun updateDnsSubtitle() {
        if (!prefs.bypassMode.usesSmartDns(prefs.smartDnsEnabled)) {
            binding.txtDnsSubtitle.text = "Обычный DNS через HTTPS • .ru через Яндекс"
            return
        }
        val customNote = if (prefs.customDohUrl.isNotBlank()) "Свой DoH → " else ""
        binding.txtDnsSubtitle.text = "${customNote}${prefs.defaultDoh.displayName} → резерв • .ru через Яндекс"
    }

    private fun runMultiLayerNetworkProbe() {
        binding.btnProbeAll.isEnabled = false
        val session = ZapretVpnService.status.value.connectedAt
        binding.txtProbeResult.text = if (session > 0) "Проверяю DNS и загрузку 64 КБ через VPN…" else "Проверяю DNS-серверы…"
        lifecycleScope.launch {
            try {
                val resolver = SmartDohResolver(
                    protectSocket = { true },
                    smartDnsEnabled = { true },
                    smartDnsScope = { prefs.smartDnsScope },
                    defaultProvider = { prefs.defaultDoh }
                )
                val download = if (session > 0) async(Dispatchers.IO) { MediaProbe.run(resolver) } else null
                val checks = listOf("Xbox-DNS" to DohProvider.XBOX_DNS, "Comss" to DohProvider.COMSS_DNS,
                    "Cloudflare" to DohProvider.CLOUDFLARE).map { (label, provider) ->
                    async(Dispatchers.IO) {
                        val ok = runCatching { resolver.isReachable(provider) }.getOrDefault(false)
                        label to ok
                    }
                }.awaitAll()
                val summary = checks.joinToString("   •   ") { (name, ok) ->
                    "$name " + if (ok) "✓" else "—"
                }
                val result = download?.await()
                val report = io.github.alehandroid.zaprethub.vpn.StartupReport(this@MainActivity)
                val network = getSystemService(android.net.ConnectivityManager::class.java)
                val caps = network?.getNetworkCapabilities(network.activeNetwork)
                val link = when {
                    caps?.hasTransport(android.net.NetworkCapabilities.TRANSPORT_WIFI) == true -> "Wi-Fi"
                    caps?.hasTransport(android.net.NetworkCapabilities.TRANSPORT_CELLULAR) == true -> "Mobile"
                    else -> "Network"
                }
                report.record("$link / DNS $summary")
                binding.txtProbeResult.text = when {
                    session != ZapretVpnService.status.value.connectedAt ->
                        "Подключение изменилось. Повторите проверку."
                    result != null -> {
                        report.record("Media 64 KiB / ${result.name}")
                        "$summary\nGitHub • ${result.label}"
                    }
                    else -> "$summary\nВключите VPN для проверки загрузки 64 КБ."
                }
            } finally {
                binding.btnProbeAll.isEnabled = true
            }
        }
    }

    private fun copyPrivateDnsAndOpenSettings() {
        val cm = getSystemService(ClipboardManager::class.java)
        cm?.setPrimaryClip(ClipData.newPlainText("Xbox-DNS", "xbox-dns.ru"))
        Toast.makeText(
            this,
            "Скопировано: xbox-dns.ru — вставьте в «Персональный DNS-сервер»",
            Toast.LENGTH_LONG
        ).show()
        try {
            startActivity(Intent(Settings.ACTION_WIRELESS_SETTINGS))
        } catch (_: Exception) {
            try {
                startActivity(Intent(Settings.ACTION_SETTINGS))
            } catch (_: Exception) {}
        }
    }

    private fun checkUpdatesInBackground() {
        lifecycleScope.launch {
            val res = withContext(Dispatchers.IO) {
                AppUpdateChecker.check(BuildConfig.VERSION_NAME)
            }
            if (res.hasUpdate && res.htmlUrl.isNotBlank()) {
                latestReleaseUrl = res.htmlUrl
                binding.txtUpdateBanner.text = "Доступна новая версия ${res.latestTag}"
                binding.updateBanner.visibility = View.VISIBLE
            }
        }
    }

    private fun requestNotificationsIfNeeded() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            val granted = ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) ==
                PackageManager.PERMISSION_GRANTED
            if (!granted) {
                notificationPermissionLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
            }
        }
    }

    private fun openUrl(url: String) {
        try {
            startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url)))
        } catch (_: Exception) {
            Toast.makeText(this, "Не удалось открыть ссылку", Toast.LENGTH_SHORT).show()
        }
    }

    private fun dp(value: Int): Int = (value * resources.displayMetrics.density).toInt()
}
