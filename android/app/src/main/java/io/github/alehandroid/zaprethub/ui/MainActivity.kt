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
import io.github.alehandroid.zaprethub.core.SmartDnsScope
import io.github.alehandroid.zaprethub.core.SmartDohResolver
import io.github.alehandroid.zaprethub.databinding.ActivityMainBinding
import io.github.alehandroid.zaprethub.vpn.VpnRunState
import io.github.alehandroid.zaprethub.vpn.VpnStatusSnapshot
import io.github.alehandroid.zaprethub.vpn.ZapretVpnService
import kotlinx.coroutines.Dispatchers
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
        binding.switchSmartDns.isChecked = prefs.smartDnsEnabled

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
            prefs.smartDnsEnabled = checked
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
        refreshInstalledGames()
        updateDnsSubtitle()
        observeVpnStatus()
        checkUpdatesInBackground()
    }

    override fun onResume() {
        super.onResume()
        binding.switchSmartDns.isChecked = prefs.smartDnsEnabled
        refreshInstalledGames()
        updateDnsSubtitle()
    }

    private fun observeVpnStatus() {
        lifecycleScope.launch {
            repeatOnLifecycle(Lifecycle.State.STARTED) {
                launch {
                    var previous = 0L
                    var time = 0L
                    var session = 0L
                    while (true) {
                        val snap = ZapretVpnService.status.value
                        binding.txtMetrics.visibility = if (snap.connectedAt > 0) View.VISIBLE else View.GONE
                        if (snap.connectedAt > 0) {
                            val now = android.os.SystemClock.elapsedRealtime()
                            val bytes = ZapretVpnService.transferredBytes()
                            val rate = if (session == snap.connectedAt && now > time)
                                (bytes - previous).coerceAtLeast(0) * 1000 / (now - time) / 1024 else 0
                            val elapsed = android.text.format.DateUtils.formatElapsedTime((now - snap.connectedAt) / 1000)
                            binding.txtMetrics.text = "$elapsed   •   $rate КБ/с\n" +
                                snap.health.ifEmpty { "Проверка DNS и HTTPS…" }
                            session = snap.connectedAt
                            previous = bytes
                            time = now
                        }
                        kotlinx.coroutines.delay(1000)
                    }
                }
                ZapretVpnService.status.collect { snap ->
                    renderStatus(snap)
                }
            }
        }
    }

    private fun renderStatus(snap: VpnStatusSnapshot) {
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
                binding.txtHeadline.text = "VPN подключён"
                binding.txtSubline.text = snap.detail.ifBlank { "Обход активен" }

                val engineLabel = snap.activeEngine.ifBlank { "Активен" }
                setDot(binding.dotMedia, binding.txtMediaStatus, true, engineLabel)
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
                binding.txtFooter.text = "Подключено • ${snap.detail}"
            }
            VpnRunState.STARTING, VpnRunState.STOPPING -> {
                ringBg?.setColor(0xFF33260F.toInt())
                ringBg?.setStroke(dp(3), 0xFFF59E0B.toInt())
                binding.powerRing.background = ringBg
                binding.btnPower.text = if (snap.state == VpnRunState.STARTING) "⏻\nЗАПУСК..." else "⏻\nСТОП..."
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
                binding.btnPower.text = "⏻\nВключить"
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
                setDot(binding.dotMedia, binding.txtMediaStatus, null, "Выкл.")
                setDot(binding.dotGames, binding.txtGamesStatus, null, "Готово")
                setDot(binding.dotDns, binding.txtDnsStatus, null, "Не пров.")
            }
        }
    }

    private fun modeHint(mode: BypassMode): String = when (mode) {
        BypassMode.AUTO_WHITELIST_CASCADE -> "Автокаскад: DPI + все игры SmartDNS → WARP h2 → sing-box"
        BypassMode.DPI_AND_ALL_SMARTDNS -> "DPI (ciadpi) + универсальный SmartDNS для всех игр"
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

        val prepare = VpnService.prepare(this)
        if (prepare != null) {
            vpnPermissionLauncher.launch(prepare)
        } else {
            startVpnService()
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

        val scopeText = if (prefs.smartDnsScope == SmartDnsScope.ALL_NON_RU) {
            "Охват: ВСЕ не-.ru домены (подходит для любой игры с блоком RU)."
        } else {
            "Охват: расширенный каталог игр и сервисов (${BypassConfig.SMART_DNS_DOMAINS.size} доменов)."
        }

        if (installed.isNotEmpty()) {
            binding.txtGamesSubtitle.text = "Найдено игр: ${installed.size} из ${BypassConfig.KNOWN_GEO_GAMES.size}"
            binding.txtGamesList.text = "На устройстве: ${installed.joinToString(", ")}\n$scopeText"
        } else {
            binding.txtGamesSubtitle.text = "Все не-.ru домены + каталог 27 игр"
            binding.txtGamesList.text = "Supercell, Riot, Epic/Fortnite, CoD, Blizzard, EA, Roblox, Xbox, PS, WB и любая другая игра.\n$scopeText"
        }
    }

    private fun updateDnsSubtitle() {
        val customNote = if (prefs.customDohUrl.isNotBlank()) "Свой DoH → " else ""
        binding.txtDnsSubtitle.text = "${customNote}${prefs.defaultDoh.displayName} → резерв • .ru через Яндекс"
    }

    private fun runMultiLayerNetworkProbe() {
        binding.btnProbeAll.isEnabled = false
        binding.txtProbeResult.text = "Проверяю Xbox-DNS, Comss.one, Cloudflare и игровые серверы..."
        lifecycleScope.launch {
            val (anyOk, summary, whitelistLikely) = withContext(Dispatchers.IO) {
                val resolver = SmartDohResolver(
                    protectSocket = { true },
                    smartDnsEnabled = { true },
                    smartDnsScope = { prefs.smartDnsScope },
                    defaultProvider = { prefs.defaultDoh },
                    customDoh = { BypassConfig.parseCustomDoh(prefs.customDohUrl, prefs.customDohIp) }
                )
                val xboxBs = resolver.probeIpv4("gamea.brawlstarsgame.com", DohProvider.XBOX_DNS)
                val comssRiot = resolver.probeIpv4("auth.riotgames.com", DohProvider.COMSS_DNS)
                val cfEpic = resolver.probeIpv4("api.epicgames.dev", DohProvider.CLOUDFLARE)
                val xboxWb = resolver.probeIpv4("prod-network-api.wbagora.com", DohProvider.XBOX_DNS)

                val okXbox = xboxBs.isNotEmpty() || xboxWb.isNotEmpty()
                val okComss = comssRiot.isNotEmpty()
                val okCf = cfEpic.isNotEmpty()
                val any = okXbox || okComss || okCf

                val text = if (!any) {
                    "Ни Xbox-DNS, ни Comss.one, ни Cloudflare DoH недоступны! Похоже на жёсткий белый список оператора — добавьте VLESS/Reality (RU-SNI/CDN) в Настройках."
                } else {
                    buildString {
                        append("Xbox-DNS: ").append(if (okXbox) "OK (${xboxBs.firstOrNull() ?: xboxWb.firstOrNull()})" else "недост.")
                        append(" • Comss: ").append(if (okComss) "OK (${comssRiot.firstOrNull()})" else "недост.")
                        append(" • CF: ").append(if (okCf) "OK (${cfEpic.firstOrNull()})" else "недост.")
                        if (!okXbox && !okComss && okCf) {
                            append("\nSmartDNS ограничен — включите WARP MASQUE h2 или sing-box.")
                        }
                    }
                }
                Triple(any, text, !any)
            }
            binding.txtProbeResult.text = summary
            binding.whitelistBanner.visibility = if (whitelistLikely) View.VISIBLE else View.GONE
            if (whitelistLikely) binding.txtWhitelistBanner.text = summary
            setDot(
                binding.dotDns,
                binding.txtDnsStatus,
                anyOk,
                if (anyOk) "DoH OK" else "Блок/БС"
            )
            binding.btnProbeAll.isEnabled = true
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
