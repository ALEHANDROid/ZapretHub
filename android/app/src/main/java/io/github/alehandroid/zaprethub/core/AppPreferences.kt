package io.github.alehandroid.zaprethub.core

import android.content.Context
import android.content.SharedPreferences

class AppPreferences(context: Context) {
    private val prefs: SharedPreferences =
        context.applicationContext.getSharedPreferences("zaprethub_prefs", Context.MODE_PRIVATE)

    var bypassMode: BypassMode
        get() = BypassMode.fromId(prefs.getString(KEY_BYPASS_MODE, BypassMode.FULL_AUTO.id))
        set(value) = prefs.edit().putString(KEY_BYPASS_MODE, value.id).apply()

    var supercellSmartDnsEnabled: Boolean
        get() = prefs.getBoolean(KEY_SUPERCELL_SMART_DNS, true)
        set(value) = prefs.edit().putBoolean(KEY_SUPERCELL_SMART_DNS, value).apply()

    var dpiPreset: DpiPreset
        get() = DpiPreset.fromId(prefs.getString(KEY_DPI_PRESET, DpiPreset.AUTO_BALANCED.id))
        set(value) = prefs.edit().putString(KEY_DPI_PRESET, value.id).apply()

    var defaultDoh: DohProvider
        get() = DohProvider.fromId(prefs.getString(KEY_DEFAULT_DOH, DohProvider.XBOX_DNS.id))
        set(value) = prefs.edit().putString(KEY_DEFAULT_DOH, value.id).apply()

    var routingMode: RoutingMode
        get() = RoutingMode.fromId(prefs.getString(KEY_ROUTING_MODE, RoutingMode.ALL_EXCEPT_EXCLUDED.id))
        set(value) = prefs.edit().putString(KEY_ROUTING_MODE, value.id).apply()

    var excludeRuAppsByDefault: Boolean
        get() = prefs.getBoolean(KEY_EXCLUDE_RU_DEFAULT, true)
        set(value) = prefs.edit().putBoolean(KEY_EXCLUDE_RU_DEFAULT, value).apply()

    var excludedPackages: Set<String>
        get() = prefs.getStringSet(KEY_EXCLUDED_PACKAGES, emptySet())?.toSet() ?: emptySet()
        set(value) = prefs.edit().putStringSet(KEY_EXCLUDED_PACKAGES, value).apply()

    var selectedPackages: Set<String>
        get() = prefs.getStringSet(KEY_SELECTED_PACKAGES, BypassConfig.SUPERCELL_PACKAGES)?.toSet()
            ?: BypassConfig.SUPERCELL_PACKAGES
        set(value) = prefs.edit().putStringSet(KEY_SELECTED_PACKAGES, value).apply()

    companion object {
        private const val KEY_BYPASS_MODE = "bypass_mode"
        private const val KEY_SUPERCELL_SMART_DNS = "supercell_smart_dns"
        private const val KEY_DPI_PRESET = "dpi_preset"
        private const val KEY_DEFAULT_DOH = "default_doh"
        private const val KEY_ROUTING_MODE = "routing_mode"
        private const val KEY_EXCLUDE_RU_DEFAULT = "exclude_ru_default"
        private const val KEY_EXCLUDED_PACKAGES = "excluded_packages"
        private const val KEY_SELECTED_PACKAGES = "selected_packages"
    }
}
