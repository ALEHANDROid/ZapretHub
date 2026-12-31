package io.github.alehandroid.zaprethub.core

import android.content.Context
import android.content.SharedPreferences

class AppPreferences(context: Context) {
    private val prefs: SharedPreferences =
        context.applicationContext.getSharedPreferences("zaprethub_prefs", Context.MODE_PRIVATE)

    // Only tuning parameters may roll back. Never change routing policy or reuse old credentials.
    data class Tuning(val preset: DpiPreset, val provider: DohProvider)
    fun tuning() = Tuning(dpiPreset, defaultDoh)

    fun rememberWorking(mode: BypassMode, value: Tuning) {
        prefs.edit().putString("verified_${mode.id}", "${value.preset.id}|${value.provider.id}").apply()
    }

    fun restoreWorking(mode: BypassMode, attempted: Tuning): Boolean {
        if (mode != bypassMode || attempted != tuning()) return false
        val parts = prefs.getString("verified_${mode.id}", null)?.split('|') ?: return false
        if (parts.size != 2) return false
        val previous = Tuning(DpiPreset.fromId(parts[0]), DohProvider.fromId(parts[1]))
        if (previous == attempted) return false
        prefs.edit().putString(KEY_DPI_PRESET, previous.preset.id)
            .putString(KEY_DEFAULT_DOH, previous.provider.id).apply()
        return true
    }

    var bypassMode: BypassMode
        get() = BypassMode.fromId(prefs.getString(KEY_BYPASS_MODE, BypassMode.AUTO_WHITELIST_CASCADE.id))
        set(value) = prefs.edit().putString(KEY_BYPASS_MODE, value.id).apply()

    var preferFullGameTunnel: Boolean
        get() = prefs.getBoolean(KEY_PREFER_FULL_TUNNEL, false)
        set(value) = prefs.edit().putBoolean(KEY_PREFER_FULL_TUNNEL, value).apply()

    var smartDnsEnabled: Boolean
        get() = prefs.getBoolean(KEY_SMART_DNS_ENABLED, true)
        set(value) = prefs.edit().putBoolean(KEY_SMART_DNS_ENABLED, value).apply()

    var smartDnsScope: SmartDnsScope
        get() = SmartDnsScope.fromId(prefs.getString(KEY_SMART_DNS_SCOPE, SmartDnsScope.ALL_NON_RU.id))
        set(value) = prefs.edit().putString(KEY_SMART_DNS_SCOPE, value.id).apply()

    var dpiPreset: DpiPreset
        get() = DpiPreset.fromId(prefs.getString(KEY_DPI_PRESET, DpiPreset.AUTO_TUNE.id))
        set(value) = prefs.edit().putString(KEY_DPI_PRESET, value.id).apply()

    var lastBestDpiPreset: String
        get() = prefs.getString(KEY_LAST_BEST_DPI, DpiPreset.AUTO_BALANCED.id) ?: DpiPreset.AUTO_BALANCED.id
        set(value) = prefs.edit().putString(KEY_LAST_BEST_DPI, value).apply()

    var blockIpv6Leak: Boolean
        get() = prefs.getBoolean(KEY_BLOCK_IPV6_LEAK, true)
        set(value) = prefs.edit().putBoolean(KEY_BLOCK_IPV6_LEAK, value).apply()

    var dropQuicInDpiMode: Boolean
        get() = prefs.getBoolean(KEY_DROP_QUIC_DPI, true)
        set(value) = prefs.edit().putBoolean(KEY_DROP_QUIC_DPI, value).apply()

    var interceptPrivateDns: Boolean
        get() = prefs.getBoolean(KEY_INTERCEPT_DOT, true)
        set(value) = prefs.edit().putBoolean(KEY_INTERCEPT_DOT, value).apply()

    var defaultDoh: DohProvider
        get() = DohProvider.fromId(prefs.getString(KEY_DEFAULT_DOH, DohProvider.XBOX_DNS.id))
        set(value) = prefs.edit().putString(KEY_DEFAULT_DOH, value.id).apply()

    var customDohUrl: String
        get() = prefs.getString(KEY_CUSTOM_DOH_URL, "") ?: ""
        set(value) = prefs.edit().putString(KEY_CUSTOM_DOH_URL, value.trim()).apply()

    var customDohIp: String
        get() = prefs.getString(KEY_CUSTOM_DOH_IP, "") ?: ""
        set(value) = prefs.edit().putString(KEY_CUSTOM_DOH_IP, value.trim()).apply()

    /** Single proxy URI, newline-separated URIs, or decoded subscription node list. */
    var customProxyUri: String
        get() = prefs.getString(KEY_CUSTOM_PROXY_URI, "") ?: ""
        set(value) = prefs.edit().putString(KEY_CUSTOM_PROXY_URI, value.trim()).apply()

    var customSubscriptionUrl: String
        get() = prefs.getString(KEY_CUSTOM_SUB_URL, "") ?: ""
        set(value) = prefs.edit().putString(KEY_CUSTOM_SUB_URL, value.trim()).apply()

    var customProxySniOverride: String
        get() = prefs.getString(KEY_CUSTOM_PROXY_SNI, "") ?: ""
        set(value) = prefs.edit().putString(KEY_CUSTOM_PROXY_SNI, value.trim()).apply()

    var singBoxTlsFragment: Boolean
        get() = prefs.getBoolean(KEY_SINGBOX_TLS_FRAG, true)
        set(value) = prefs.edit().putBoolean(KEY_SINGBOX_TLS_FRAG, value).apply()

    var usqueCustomSni: String
        get() = prefs.getString(KEY_USQUE_SNI, "") ?: ""
        set(value) = prefs.edit().putString(KEY_USQUE_SNI, value.trim()).apply()

    var usqueCustomPort: Int
        get() = prefs.getInt(KEY_USQUE_PORT, 443)
        set(value) = prefs.edit().putInt(KEY_USQUE_PORT, value.coerceIn(1, 65535)).apply()

    var usqueTransport: UsqueTransport
        get() = UsqueTransport.fromId(prefs.getString(KEY_USQUE_TRANSPORT, UsqueTransport.AUTO_H2_THEN_H3.id))
        set(value) = prefs.edit().putString(KEY_USQUE_TRANSPORT, value.id).apply()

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
        private const val KEY_PREFER_FULL_TUNNEL = "prefer_full_game_tunnel"
        private const val KEY_SMART_DNS_ENABLED = "supercell_smart_dns"
        private const val KEY_SMART_DNS_SCOPE = "smart_dns_scope"
        private const val KEY_DPI_PRESET = "dpi_preset"
        private const val KEY_LAST_BEST_DPI = "last_best_dpi_preset"
        private const val KEY_BLOCK_IPV6_LEAK = "block_ipv6_leak"
        private const val KEY_DROP_QUIC_DPI = "drop_quic_in_dpi_mode"
        private const val KEY_INTERCEPT_DOT = "intercept_private_dns_dot"
        private const val KEY_DEFAULT_DOH = "default_doh"
        private const val KEY_CUSTOM_DOH_URL = "custom_doh_url"
        private const val KEY_CUSTOM_DOH_IP = "custom_doh_ip"
        private const val KEY_CUSTOM_PROXY_URI = "custom_proxy_uri"
        private const val KEY_CUSTOM_SUB_URL = "custom_subscription_url"
        private const val KEY_CUSTOM_PROXY_SNI = "custom_proxy_sni"
        private const val KEY_SINGBOX_TLS_FRAG = "singbox_tls_fragment"
        private const val KEY_USQUE_SNI = "usque_sni"
        private const val KEY_USQUE_PORT = "usque_port"
        private const val KEY_USQUE_TRANSPORT = "usque_transport"
        private const val KEY_ROUTING_MODE = "routing_mode"
        private const val KEY_EXCLUDE_RU_DEFAULT = "exclude_ru_default"
        private const val KEY_EXCLUDED_PACKAGES = "excluded_packages"
        private const val KEY_SELECTED_PACKAGES = "selected_packages"
    }
}
