package io.github.alehandroid.zaprethub.ui

import android.content.Intent
import android.os.Bundle
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import io.github.alehandroid.zaprethub.R
import io.github.alehandroid.zaprethub.core.AppPreferences
import io.github.alehandroid.zaprethub.core.BypassConfig
import io.github.alehandroid.zaprethub.core.BypassMode
import io.github.alehandroid.zaprethub.core.DohProvider
import io.github.alehandroid.zaprethub.core.DpiPreset
import io.github.alehandroid.zaprethub.core.RoutingMode
import io.github.alehandroid.zaprethub.core.SingBoxConfigBuilder
import io.github.alehandroid.zaprethub.core.SmartDnsScope
import io.github.alehandroid.zaprethub.databinding.ActivitySettingsBinding
import io.github.alehandroid.zaprethub.vpn.VpnRunState
import io.github.alehandroid.zaprethub.vpn.ZapretVpnService

class SettingsActivity : AppCompatActivity() {

    private lateinit var binding: ActivitySettingsBinding
    private lateinit var prefs: AppPreferences

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivitySettingsBinding.inflate(layoutInflater)
        setContentView(binding.root)

        prefs = AppPreferences(this)
        loadValues()

        binding.btnBack.setOnClickListener { finish() }
        binding.btnManageApps.setOnClickListener {
            if (!saveValues()) return@setOnClickListener
            startActivity(Intent(this, AppSelectorActivity::class.java))
        }
        binding.btnSaveRestart.setOnClickListener {
            if (!saveValues()) return@setOnClickListener
            if (ZapretVpnService.status.value.state == VpnRunState.RUNNING) {
                val restart = Intent(this, ZapretVpnService::class.java).apply {
                    action = ZapretVpnService.ACTION_RESTART
                }
                ContextCompat.startForegroundService(this, restart)
                Toast.makeText(this, "Настройки применены, туннель перезапускается", Toast.LENGTH_SHORT).show()
            } else {
                Toast.makeText(this, "Настройки сохранены", Toast.LENGTH_SHORT).show()
            }
            finish()
        }
    }

    private fun loadValues() {
        when (prefs.bypassMode) {
            BypassMode.AUTO_WHITELIST_CASCADE -> binding.rbModeCascade.isChecked = true
            BypassMode.DPI_AND_ALL_SMARTDNS -> binding.rbModeFull.isChecked = true
            BypassMode.SMARTDNS_ONLY -> binding.rbModeSmartDnsOnly.isChecked = true
            BypassMode.WARP_MASQUE_H2 -> binding.rbModeWarp.isChecked = true
            BypassMode.CUSTOM_SINGBOX -> binding.rbModeSingBox.isChecked = true
            BypassMode.DPI_ONLY -> binding.rbModeDpiOnly.isChecked = true
        }
        when (prefs.smartDnsScope) {
            SmartDnsScope.ALL_NON_RU -> binding.rbScopeAllNonRu.isChecked = true
            SmartDnsScope.GAMES_ONLY -> binding.rbScopeGamesOnly.isChecked = true
        }
        binding.rbPresetTune.text = DpiPreset.AUTO_TUNE.displayName
        binding.rbPresetTtlThree.text = DpiPreset.FAKE_TTL3_DISORDER.displayName
        binding.rbPresetTtlFive.text = DpiPreset.FAKE_TTL5_SPLIT.displayName
        when (prefs.dpiPreset) {
            DpiPreset.FAKE_TTL5_SPLIT -> binding.rbPresetTtlFive.isChecked = true
            DpiPreset.FAKE_TTL3_DISORDER -> binding.rbPresetTtlThree.isChecked = true
            DpiPreset.AUTO_TUNE -> binding.rbPresetTune.isChecked = true
            DpiPreset.AUTO_BALANCED -> binding.rbPresetAuto.isChecked = true
            DpiPreset.DISORDER_TLSREC -> binding.rbPresetDisorder.isChecked = true
            DpiPreset.OOB_SPLIT -> binding.rbPresetOob.isChecked = true
        }
        when (prefs.defaultDoh) {
            DohProvider.COMSS_DNS -> binding.rbDohComss.isChecked = true
            DohProvider.CLOUDFLARE -> binding.rbDohCloudflare.isChecked = true
            else -> binding.rbDohXbox.isChecked = true
        }
        when (prefs.routingMode) {
            RoutingMode.ALL_EXCEPT_EXCLUDED -> binding.rbRouteAllExcept.isChecked = true
            RoutingMode.SELECTED_ONLY -> binding.rbRouteSelectedOnly.isChecked = true
        }
        binding.switchExcludeRu.isChecked = prefs.excludeRuAppsByDefault
        binding.edtCustomDohUrl.setText(prefs.customDohUrl)
        binding.edtCustomDohIp.setText(prefs.customDohIp)
        binding.edtProxyUri.setText(prefs.customProxyUri)
        binding.edtProxySni.setText(prefs.customProxySniOverride)
        binding.switchTlsFragment.isChecked = prefs.singBoxTlsFragment
        binding.edtUsqueSni.setText(prefs.usqueCustomSni)
    }

    private fun saveValues(): Boolean {
        val chosenMode = when (binding.rgMode.checkedRadioButtonId) {
            R.id.rbModeFull -> BypassMode.DPI_AND_ALL_SMARTDNS
            R.id.rbModeSmartDnsOnly -> BypassMode.SMARTDNS_ONLY
            R.id.rbModeWarp -> BypassMode.WARP_MASQUE_H2
            R.id.rbModeSingBox -> BypassMode.CUSTOM_SINGBOX
            R.id.rbModeDpiOnly -> BypassMode.DPI_ONLY
            else -> BypassMode.AUTO_WHITELIST_CASCADE
        }

        val proxyUri = binding.edtProxyUri.text?.toString()?.trim().orEmpty()
        if (proxyUri.isNotEmpty() || chosenMode == BypassMode.CUSTOM_SINGBOX) {
            val err = SingBoxConfigBuilder.validateUri(proxyUri)
            if (err != null) {
                Toast.makeText(this, err, Toast.LENGTH_LONG).show()
                binding.edtProxyUri.requestFocus()
                return false
            }
        }

        val customDohUrl = binding.edtCustomDohUrl.text?.toString()?.trim().orEmpty()
        val customDohIp = binding.edtCustomDohIp.text?.toString()?.trim().orEmpty()
        if (customDohUrl.isNotEmpty() && BypassConfig.parseCustomDoh(customDohUrl, customDohIp) == null) {
            Toast.makeText(this, "Некорректный URL DoH (нужен https://.../dns-query)", Toast.LENGTH_LONG).show()
            binding.edtCustomDohUrl.requestFocus()
            return false
        }

        prefs.bypassMode = chosenMode
        prefs.smartDnsScope = when (binding.rgSmartDnsScope.checkedRadioButtonId) {
            R.id.rbScopeGamesOnly -> SmartDnsScope.GAMES_ONLY
            else -> SmartDnsScope.ALL_NON_RU
        }
        prefs.dpiPreset = when (binding.rgPreset.checkedRadioButtonId) {
            R.id.rbPresetDisorder -> DpiPreset.DISORDER_TLSREC
            R.id.rbPresetTune -> DpiPreset.AUTO_TUNE
            R.id.rbPresetTtlThree -> DpiPreset.FAKE_TTL3_DISORDER
            R.id.rbPresetTtlFive -> DpiPreset.FAKE_TTL5_SPLIT
            R.id.rbPresetOob -> DpiPreset.OOB_SPLIT
            else -> DpiPreset.AUTO_BALANCED
        }
        prefs.defaultDoh = when (binding.rgDoh.checkedRadioButtonId) {
            R.id.rbDohComss -> DohProvider.COMSS_DNS
            R.id.rbDohCloudflare -> DohProvider.CLOUDFLARE
            else -> DohProvider.XBOX_DNS
        }
        prefs.routingMode = when (binding.rgRouting.checkedRadioButtonId) {
            R.id.rbRouteSelectedOnly -> RoutingMode.SELECTED_ONLY
            else -> RoutingMode.ALL_EXCEPT_EXCLUDED
        }
        prefs.excludeRuAppsByDefault = binding.switchExcludeRu.isChecked
        prefs.customDohUrl = customDohUrl
        prefs.customDohIp = customDohIp
        prefs.customProxyUri = proxyUri
        prefs.customProxySniOverride = binding.edtProxySni.text?.toString()?.trim().orEmpty()
        prefs.singBoxTlsFragment = binding.switchTlsFragment.isChecked
        prefs.usqueCustomSni = binding.edtUsqueSni.text?.toString()?.trim().orEmpty()
        return true
    }
}
