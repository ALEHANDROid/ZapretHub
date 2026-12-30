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
import io.github.alehandroid.zaprethub.R
import io.github.alehandroid.zaprethub.core.AppPreferences
import io.github.alehandroid.zaprethub.core.AppUpdateChecker
import io.github.alehandroid.zaprethub.core.BypassConfig
import io.github.alehandroid.zaprethub.core.BypassMode
import io.github.alehandroid.zaprethub.core.DohProvider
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
        binding.txtVersionBadge.text = "Android v${BuildConfig.VERSION_NAME} • DPI + Supercell"
        binding.switchSupercell.isChecked = prefs.supercellSmartDnsEnabled

        binding.btnPower.setOnClickListener { onPowerClicked() }
        binding.btnOpenSettings.setOnClickListener {
            startActivity(Intent(this, SettingsActivity::class.java))
        }
        binding.btnSelectApps.setOnClickListener {
            startActivity(Intent(this, AppSelectorActivity::class.java))
        }
        binding.switchSupercell.setOnCheckedChangeListener { _, checked ->
            prefs.supercellSmartDnsEnabled = checked
            if (ZapretVpnService.status.value.state == VpnRunState.RUNNING) {
                val restart = Intent(this, ZapretVpnService::class.java).apply {
                    action = ZapretVpnService.ACTION_RESTART
                }
                ContextCompat.startForegroundService(this, restart)
            }
            binding.txtFooter.text = if (checked) {
                "Обход региона Supercell (Xbox-DNS DoH) включён"
            } else {
                "Обход региона Supercell выключен"
            }
        }
        binding.btnProbeSupercell.setOnClickListener { runSupercellDnsProbe() }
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
        refreshInstalledSupercellGames()
        observeVpnStatus()
        checkUpdatesInBackground()
    }

    override fun onResume() {
        super.onResume()
        binding.switchSupercell.isChecked = prefs.supercellSmartDnsEnabled
        refreshInstalledSupercellGames()
        updateDnsSubtitle()
    }

    private fun observeVpnStatus() {
        lifecycleScope.launch {
            repeatOnLifecycle(Lifecycle.State.STARTED) {
                ZapretVpnService.status.collect { snap ->
                    renderStatus(snap)
                }
            }
        }
    }

    private fun renderStatus(snap: VpnStatusSnapshot) {
        val ringBg = (binding.powerRing.background?.mutate() as? GradientDrawable)
        when (snap.state) {
            VpnRunState.RUNNING -> {
                ringBg?.setColor(0xFF0D3326.toInt())
                ringBg?.setStroke(dp(3), 0xFF10B981.toInt())
                binding.powerRing.background = ringBg
                binding.btnPower.text = "⏻\nРАБОТАЕТ"
                binding.btnPower.backgroundTintList = ColorStateList.valueOf(0xFF0F2E24.toInt())
                binding.btnPower.strokeColor = ColorStateList.valueOf(0xFF10B981.toInt())
                binding.txtHeadline.text = "Свободный интернет"
                binding.txtSubline.text = snap.detail.ifBlank { "Обход активен" }

                val dpiOn = snap.mode != BypassMode.SUPERCELL_DNS_ONLY
                setDot(binding.dotMedia, binding.txtMediaStatus, dpiOn, if (dpiOn) "Активен" else "Пропущен")
                setDot(
                    binding.dotSupercell,
                    binding.txtSupercellStatus,
                    snap.supercellActive,
                    if (snap.supercellActive) "SmartDNS" else "Выкл."
                )
                setDot(binding.dotDns, binding.txtDnsStatus, true, "DoH")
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
                binding.btnPower.text = "⏻\nВКЛЮЧИТЬ"
                binding.btnPower.backgroundTintList = ColorStateList.valueOf(0xFF1B2538.toInt())
                binding.btnPower.strokeColor = ColorStateList.valueOf(0xFFF43F5E.toInt())
                binding.txtHeadline.text = "Ошибка запуска"
                binding.txtSubline.text = snap.detail
                setDot(binding.dotMedia, binding.txtMediaStatus, false, "Ошибка")
                setDot(binding.dotSupercell, binding.txtSupercellStatus, false, "Ошибка")
                setDot(binding.dotDns, binding.txtDnsStatus, false, "Ошибка")
                binding.txtFooter.text = snap.detail
            }
            VpnRunState.IDLE -> {
                ringBg?.setColor(0xFF162033.toInt())
                ringBg?.setStroke(dp(3), 0xFF334155.toInt())
                binding.powerRing.background = ringBg
                binding.btnPower.text = "⏻\nВКЛЮЧИТЬ"
                binding.btnPower.backgroundTintList = ColorStateList.valueOf(0xFF1B2538.toInt())
                binding.btnPower.strokeColor = ColorStateList.valueOf(0xFF475569.toInt())
                binding.txtHeadline.text = "Защита выключена"
                binding.txtSubline.text = "DPI-обход и SmartDNS для всех 7 игр Supercell в 1 клик"
                setDot(binding.dotMedia, binding.txtMediaStatus, null, "Выкл.")
                setDot(binding.dotSupercell, binding.txtSupercellStatus, null, "Готово")
                setDot(binding.dotDns, binding.txtDnsStatus, null, "Не пров.")
            }
        }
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
        ContextCompat.startForegroundService(this, intent)
    }

    private fun refreshInstalledSupercellGames() {
        val pm = packageManager
        val installed = mutableListOf<String>()
        for (game in BypassConfig.SUPERCELL_GAMES) {
            val exists = try {
                pm.getPackageInfo(game.packageName, 0)
                true
            } catch (_: PackageManager.NameNotFoundException) {
                false
            }
            if (exists) installed.add(game.title)
        }

        if (installed.isNotEmpty()) {
            binding.txtSupercellSubtitle.text = "Найдено на устройстве: ${installed.size} из ${BypassConfig.SUPERCELL_GAMES.size}"
            binding.txtSupercellGamesList.text = "Установлены: ${installed.joinToString(", ")}\nПрофили готовы для всех 7 игр (вкл. Squad Busters и mo.co)."
        } else {
            binding.txtSupercellSubtitle.text = "Brawl Stars, Clash, Hay Day, mo.co и др."
            binding.txtSupercellGamesList.text = "Поддерживаются все 7 игр: " +
                BypassConfig.SUPERCELL_GAMES.joinToString(", ") { it.title }
        }
    }

    private fun updateDnsSubtitle() {
        binding.txtDnsSubtitle.text = "Supercell: Xbox-DNS • Основной: ${prefs.defaultDoh.displayName}"
    }

    private fun runSupercellDnsProbe() {
        binding.btnProbeSupercell.isEnabled = false
        binding.txtProbeResult.text = "Проверяю Xbox-DNS DoH для серверов Supercell..."
        lifecycleScope.launch {
            val (xboxOk, detail, smartDiff) = withContext(Dispatchers.IO) {
                val resolver = SmartDohResolver(
                    protectSocket = { true },
                    supercellSmartDnsEnabled = { true },
                    defaultProvider = { DohProvider.XBOX_DNS }
                )
                val bsXbox = resolver.probeIpv4("gamea.brawlstarsgame.com", DohProvider.XBOX_DNS)
                val bsCf = resolver.probeIpv4("gamea.brawlstarsgame.com", DohProvider.CLOUDFLARE)
                val crXbox = resolver.probeIpv4("game.clashroyaleapp.com", DohProvider.XBOX_DNS)
                val ok = bsXbox.isNotEmpty() || crXbox.isNotEmpty()
                val diff = bsXbox.isNotEmpty() && bsCf.isNotEmpty() && bsXbox.first() != bsCf.first()
                val text = if (!ok) {
                    "Xbox-DNS DoH недоступен (проверьте интернет или сеть оператора)."
                } else {
                    val bsIp = bsXbox.firstOrNull() ?: "—"
                    val crIp = crXbox.firstOrNull() ?: "—"
                    if (diff) {
                        "SmartDNS работает: Brawl Stars → $bsIp, Clash Royale → $crIp (вместо прямого ${bsCf.first()})."
                    } else {
                        "Xbox-DNS DoH отвечает: Brawl Stars → $bsIp, Clash Royale → $crIp."
                    }
                }
                Triple(ok, text, diff)
            }
            binding.txtProbeResult.text = detail
            setDot(
                binding.dotDns,
                binding.txtDnsStatus,
                xboxOk,
                if (xboxOk) (if (smartDiff) "SmartDNS OK" else "DoH OK") else "Ошибка"
            )
            binding.btnProbeSupercell.isEnabled = true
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
