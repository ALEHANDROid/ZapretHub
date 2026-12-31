package io.github.alehandroid.zaprethub.vpn

import android.os.SystemClock
import io.github.alehandroid.zaprethub.core.*

internal data class ConnectionHealth(val dns: Boolean, val https: Boolean, val latency: Long) {
    val verified get() = dns && https
    val summary get() = "DNS " + (if (dns) "✓" else "—") +
        "   •   HTTPS " + (if (https) "✓   $latency мс" else "нет ответа")

    companion object {
        fun check(resolver: SmartDohResolver): ConnectionHealth {
            val query = resolver.buildIpv4Query("example.com")
            val id = ((query[0].toInt() and 255) shl 8) or (query[1].toInt() and 255)
            val dns = runCatching {
                resolver.parseIpv4Answers(resolver.resolveRawQuery(query), id).isNotEmpty()
            }.getOrDefault(false)
            val start = SystemClock.elapsedRealtime()
            val https = EgressChecker.check(viaSocksPort = BypassConfig.LOCAL_SOCKS_MUX_PORT).ok
            return ConnectionHealth(dns, https, SystemClock.elapsedRealtime() - start)
        }
    }
}
