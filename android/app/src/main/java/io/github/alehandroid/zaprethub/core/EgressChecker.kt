package io.github.alehandroid.zaprethub.core

import java.io.ByteArrayOutputStream
import java.io.DataInputStream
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
                raw.connect(InetSocketAddress("127.0.0.1", viaSocksPort), 3500)
                if (!socks5Connect(raw, "1.1.1.1", 443)) {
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

            val body = ssl.inputStream.bufferedReader(Charsets.UTF_8).use { it.readText() }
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

    private fun socks5Connect(socket: Socket, ipv4: String, port: Int): Boolean {
        return try {
            val out = socket.outputStream
            val input = DataInputStream(socket.inputStream)
            out.write(byteArrayOf(0x05, 0x01, 0x00))
            out.flush()
            if (input.readUnsignedByte() != 0x05 || input.readUnsignedByte() != 0x00) return false

            val req = ByteArrayOutputStream()
            req.write(0x05); req.write(0x01); req.write(0x00); req.write(0x01)
            ipv4.split('.').forEach { req.write(it.toInt()) }
            req.write((port ushr 8) and 0xFF); req.write(port and 0xFF)
            out.write(req.toByteArray())
            out.flush()

            val ver = input.readUnsignedByte()
            val rep = input.readUnsignedByte()
            input.readUnsignedByte()
            when (input.readUnsignedByte()) {
                0x01 -> input.skipBytes(4)
                0x03 -> input.skipBytes(input.readUnsignedByte())
                0x04 -> input.skipBytes(16)
            }
            input.skipBytes(2)
            ver == 0x05 && rep == 0x00
        } catch (_: Exception) {
            false
        }
    }
}
