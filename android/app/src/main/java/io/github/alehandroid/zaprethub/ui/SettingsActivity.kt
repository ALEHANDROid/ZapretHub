package io.github.alehandroid.zaprethub.ui

import android.content.Intent
import android.os.Bundle
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import io.github.alehandroid.zaprethub.R
import io.github.alehandroid.zaprethub.core.AppPreferences
import io.github.alehandroid.zaprethub.core.BypassMode
import io.github.alehandroid.zaprethub.core.DohProvider
import io.github.alehandroid.zaprethub.core.DpiPreset
import io.github.alehandroid.zaprethub.core.RoutingMode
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
            saveValues()
            startActivity(Intent(this, AppSelectorActivity::class.java))
        }
        binding.btnSaveRestart.setOnClickListener {
            saveValues()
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
            BypassMode.FULL_AUTO -> binding.rbModeFull.isChecked = true
            BypassMode.SUPERCELL_DNS_ONLY -> binding.rbModeSupercellOnly.isChecked = true
            BypassMode.DPI_ONLY -> binding.rbModeDpiOnly.isChecked = true
        }
        when (prefs.dpiPreset) {
            DpiPreset.AUTO_BALANCED -> binding.rbPresetAuto.isChecked = true
            DpiPreset.DISORDER_TLSREC -> binding.rbPresetDisorder.isChecked = true
            DpiPreset.OOB_SPLIT -> binding.rbPresetOob.isChecked = true
        }
        when (prefs.defaultDoh) {
            DohProvider.CLOUDFLARE -> binding.rbDohCloudflare.isChecked = true
            else -> binding.rbDohXbox.isChecked = true
        }
        when (prefs.routingMode) {
            RoutingMode.ALL_EXCEPT_EXCLUDED -> binding.rbRouteAllExcept.isChecked = true
            RoutingMode.SELECTED_ONLY -> binding.rbRouteSelectedOnly.isChecked = true
        }
        binding.switchExcludeRu.isChecked = prefs.excludeRuAppsByDefault
    }

    private fun saveValues() {
        prefs.bypassMode = when (binding.rgMode.checkedRadioButtonId) {
            R.id.rbModeSupercellOnly -> BypassMode.SUPERCELL_DNS_ONLY
            R.id.rbModeDpiOnly -> BypassMode.DPI_ONLY
            else -> BypassMode.FULL_AUTO
        }
        prefs.dpiPreset = when (binding.rgPreset.checkedRadioButtonId) {
            R.id.rbPresetDisorder -> DpiPreset.DISORDER_TLSREC
            R.id.rbPresetOob -> DpiPreset.OOB_SPLIT
            else -> DpiPreset.AUTO_BALANCED
        }
        prefs.defaultDoh = when (binding.rgDoh.checkedRadioButtonId) {
            R.id.rbDohCloudflare -> DohProvider.CLOUDFLARE
            else -> DohProvider.XBOX_DNS
        }
        prefs.routingMode = when (binding.rgRouting.checkedRadioButtonId) {
            R.id.rbRouteSelectedOnly -> RoutingMode.SELECTED_ONLY
            else -> RoutingMode.ALL_EXCEPT_EXCLUDED
        }
        prefs.excludeRuAppsByDefault = binding.switchExcludeRu.isChecked
    }
}
