package io.github.alehandroid.zaprethub.core

import android.content.Context
import android.content.SharedPreferences

class AppPreferences(context: Context) {
    private val prefs: SharedPreferences =
        context.applicationContext.getSharedPreferences("zaprethub_prefs", Context.MODE_PRIVATE)

    var bypassMode: BypassMode
        get() = BypassMode.fromId(prefs.getString(KEY_BYPASS_MODE, BypassMode.AUTO_WHITELIST_CASCADE.id))
        set(value) = prefs.edit().putString(KEY_BYPASS_MODE, value.id).apply()

    var smartDnsEnabled: Boolean
        get() = prefs.getBoolean(KEY_SMART_DNS_ENABLED, true)
        set(value) = prefs.edit().putBoolean(KEY_SMART_DNS_ENABLED, value).apply()

    var smartDnsScope: SmartDnsScope
        get() = SmartDnsScope.fromId(prefs.getString(KEY_SMART_DNS_SCOPE, SmartDnsScope.ALL_NON_RU.id))
        set(value) = prefs.edit().putString(KEY_SMART_DNS_SCOPE, value.id).apply()

    var dpiPreset: DpiPreset
        get() = DpiPreset.fromId(prefs.getString(KEY_DPI_PRESET, DpiPreset.AUTO_BALANCED.id))
        set(value) = prefs.edit().putString(KEY_DPI_PRESET, value.id).apply()

    var defaultDoh: DohProvider
        get() = DohProvider.fromId(prefs.getString(KEY_DEFAULT_DOH, DohProvider.XBOX_DNS.id))
        set(value) = prefs.edit().putString(KEY_DEFAULT_DOH, value.id).apply()

    var customDohUrl: String
        get() = prefs.getString(KEY_CUSTOM_DOH_URL, "") ?: ""
        set(value) = prefs.edit().putString(KEY_CUSTOM_DOH_URL, value.trim()).apply()

    var customDohIp: String
        get() = prefs.getString(KEY_CUSTOM_DOH_IP, "") ?: ""
        set(value) = prefs.edit().putString(KEY_CUSTOM_DOH_IP, value.trim()).apply()

    var customProxyUri: String
        get() = prefs.getString(KEY_CUSTOM_PROXY_URI, "") ?: ""
        set(value) = prefs.edit().putString(KEY_CUSTOM_PROXY_URI, value.trim()).apply()

    var customProxySniOverride: String
        get() = prefs.getString(KEY_CUSTOM_PROXY_SNI, "") ?: ""
        set(value) = prefs.edit().putString(KEY_CUSTOM_PROXY_SNI, value.trim()).apply()

    var singBoxTlsFragment: Boolean
        get() = prefs.getBoolean(KEY_SINGBOX_TLS_FRAG, true)
        set(value) = prefs.edit().putBoolean(KEY_SINGBOX_TLS_FRAG, value).apply()

    var usqueCustomSni: String
        get() = prefs.getString(KEY_USQUE_SNI, "") ?: ""
        set(value) = prefs.edit().putString(KEY_USQUE_SNI, value.trim()).apply()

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
        get() = prefs.getStringSet(KEY_SELECTED_PACKAGES, BypassConfig.KNOWN_GAME_PACKAGES)?.toSet()
            ?: BypassConfig.KNOWN_GAME_PACKAGES
        set(value) = prefs.edit().putStringSet(KEY_SELECTED_PACKAGES, value).apply()

    companion object {
        private const val KEY_BYPASS_MODE = "bypass_mode"
        private const val KEY_SMART_DNS_ENABLED = "supercell_smart_dns"
        private const val KEY_SMART_DNS_SCOPE = "smart_dns_scope"
        private const val KEY_DPI_PRESET = "dpi_preset"
        private const val KEY_DEFAULT_DOH = "default_doh"
        private const val KEY_CUSTOM_DOH_URL = "custom_doh_url"
        private const val KEY_CUSTOM_DOH_IP = "custom_doh_ip"
        private const val KEY_CUSTOM_PROXY_URI = "custom_proxy_uri"
        private const val KEY_CUSTOM_PROXY_SNI = "custom_proxy_sni"
        private const val KEY_SINGBOX_TLS_FRAG = "singbox_tls_fragment"
        private const val KEY_USQUE_SNI = "usque_sni"
        private const val KEY_ROUTING_MODE = "routing_mode"
        private const val KEY_EXCLUDE_RU_DEFAULT = "exclude_ru_default"
        private const val KEY_EXCLUDED_PACKAGES = "excluded_packages"
        private const val KEY_SELECTED_PACKAGES = "selected_packages"
    }
}
