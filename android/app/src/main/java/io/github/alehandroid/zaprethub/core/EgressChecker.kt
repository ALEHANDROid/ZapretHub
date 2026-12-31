package io.github.alehandroid.zaprethub.core

import java.net.InetSocketAddress
import java.net.Socket
import javax.net.ssl.HttpsURLConnection
import javax.net.ssl.SNIHostName
import javax.net.ssl.SSLSocket
import javax.net.ssl.SSLSocketFactory

/**
 * Lightweight zero-telemetry egress checker using Cloudflare's /cdn-cgi/trace:
 * tells the user their effective region (RU vs non-RU), WARP status, and latency.
 */
object EgressChecker {

    data class EgressInfo(
        val ok: Boolean,
        val country: String = "",
        val warp: String = "",
        val latencyMs: Long = -1,
        val error: String = ""
    )

    fun check(
        protectSocket: (Socket) -> Boolean = { true },
        viaSocksPort: Int = 0
    ): EgressInfo {
        val raw = Socket()
        var ssl: SSLSocket? = null
        val t0 = System.currentTimeMillis()
        return try {
            raw.soTimeout = 4500
            if (viaSocksPort > 0) {
                if (!raw.connectViaLocalSocks(viaSocksPort, "1.1.1.1", 443, 3500)) {
                    return EgressInfo(ok = false, error = "SOCKS5 не отвечает")
                }
            } else {
                protectSocket(raw)
                raw.connect(InetSocketAddress("1.1.1.1", 443), 3500)
            }

            val factory = SSLSocketFactory.getDefault() as SSLSocketFactory
            ssl = factory.createSocket(raw, "cloudflare-dns.com", 443, true) as SSLSocket
            val params = ssl.sslParameters
            params.serverNames = listOf(SNIHostName("cloudflare-dns.com"))
            ssl.sslParameters = params
            ssl.soTimeout = 4500
            ssl.startHandshake()

            if (!HttpsURLConnection.getDefaultHostnameVerifier().verify("cloudflare-dns.com", ssl.session)) {
                return EgressInfo(ok = false, error = "TLS verify fail")
            }

            val req = "GET /cdn-cgi/trace HTTP/1.1\r\nHost: 1.1.1.1\r\nConnection: close\r\n\r\n"
            ssl.outputStream.write(req.toByteArray(Charsets.US_ASCII))
            ssl.outputStream.flush()

            val body = HttpPayload.read(ssl.inputStream, 8192)?.toString(Charsets.UTF_8).orEmpty()
            val dt = System.currentTimeMillis() - t0
            var loc = ""
            var warp = ""
            for (line in body.lines()) {
                if (line.startsWith("loc=")) loc = line.substring(4).trim()
                else if (line.startsWith("warp=")) warp = line.substring(5).trim()
            }
            if (loc.isEmpty()) {
                EgressInfo(ok = false, latencyMs = dt, error = "Пустой ответ trace")
            } else {
                EgressInfo(ok = true, country = loc, warp = warp, latencyMs = dt)
            }
        } catch (e: Exception) {
            EgressInfo(ok = false, error = e.message ?: "недоступен")
        } finally {
            try { ssl?.close() } catch (_: Exception) {}
            try { raw.close() } catch (_: Exception) {}
        }
    }
}
