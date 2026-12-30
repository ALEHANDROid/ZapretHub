package io.github.alehandroid.zaprethub.core

import java.io.ByteArrayOutputStream
import java.io.InputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.security.SecureRandom
import javax.net.ssl.HttpsURLConnection
import javax.net.ssl.SNIHostName
import javax.net.ssl.SSLSocket
import javax.net.ssl.SSLSocketFactory

/**
 * Pure-Kotlin RFC 8484 DNS-over-HTTPS resolver with direct bootstrap IPs, full TLS SNI +
 * certificate verification, VpnService.protect() anti-loop support, and smart Supercell routing:
 * - Supercell / Bungie / WB Games -> Xbox-DNS DoH (xbox-dns.ru)
 * - .ru / .su / .рф -> Yandex DoH (fast local CDN)
 * - Everything else -> user-selected DoH provider (Xbox-DNS or Cloudflare)
 */
class SmartDohResolver(
    private val protectSocket: (Socket) -> Boolean,
    private val supercellSmartDnsEnabled: () -> Boolean,
    private val defaultProvider: () -> DohProvider
) {
    private data class CacheEntry(val response: ByteArray, val expiresAtMs: Long)

    private val sslFactory = SSLSocketFactory.getDefault() as SSLSocketFactory
    private val random = SecureRandom()
    private val cacheLock = Any()
    private val cache = object : LinkedHashMap<String, CacheEntry>(256, 0.75f, true) {
        override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, CacheEntry>?): Boolean =
            size > MAX_CACHE_ENTRIES
    }

    fun clearCache() {
        synchronized(cacheLock) { cache.clear() }
    }

    fun resolveRawQuery(query: ByteArray): ByteArray {
        if (query.size < 12) return buildErrorResponse(query, rcode = 1)
        val qInfo = parseQuestion(query) ?: return buildErrorResponse(query, rcode = 1)

        val cacheKey = "${qInfo.name.lowercase()}:${qInfo.qtype}:${qInfo.qclass}"
        val now = System.currentTimeMillis()
        synchronized(cacheLock) {
            val hit = cache[cacheKey]
            if (hit != null && hit.expiresAtMs > now && hit.response.size >= 2) {
                val copy = hit.response.copyOf()
                copy[0] = query[0]
                copy[1] = query[1]
                return copy
            }
        }

        val provider = pickProvider(qInfo.name)
        val primaryResp = queryProvider(provider, query)
        val resp = primaryResp ?: run {
            val fallback = if (provider == DohProvider.XBOX_DNS) DohProvider.CLOUDFLARE else DohProvider.XBOX_DNS
            queryProvider(fallback, query)
        }

        if (resp == null || resp.size < 12) {
            return buildErrorResponse(query, rcode = 2) // SERVFAIL
        }

        val ttlSec = extractMinTtl(resp).coerceIn(30L, 300L)
        val rcode = resp[3].toInt() and 0x0F
        if (rcode == 0) {
            synchronized(cacheLock) {
                cache[cacheKey] = CacheEntry(resp.copyOf(), now + ttlSec * 1000L)
            }
        }

        val patched = resp.copyOf()
        patched[0] = query[0]
        patched[1] = query[1]
        return patched
    }

    fun probeIpv4(domain: String, provider: DohProvider): List<String> {
        val pkt = buildIpv4Query(domain)
        val resp = queryProvider(provider, pkt) ?: return emptyList()
        return parseIpv4Answers(resp, expectedTxId = ((pkt[0].toInt() and 0xFF) shl 8) or (pkt[1].toInt() and 0xFF))
    }

    private fun pickProvider(domain: String): DohProvider {
        if (supercellSmartDnsEnabled() && BypassConfig.isSmartDnsDomain(domain)) {
            return DohProvider.XBOX_DNS
        }
        if (BypassConfig.isRussianDomain(domain)) {
            return DohProvider.YANDEX
        }
        return defaultProvider()
    }

    private fun queryProvider(provider: DohProvider, dnsPayload: ByteArray): ByteArray? {
        for (ip in provider.bootstrapIps) {
            val result = tryHttpsDohPost(ip, provider.host, provider.path, dnsPayload)
            if (result != null && result.size >= 12) return result
        }
        return null
    }

    private fun tryHttpsDohPost(ip: String, hostHeader: String, path: String, dnsPayload: ByteArray): ByteArray? {
        val rawSocket = Socket()
        var sslSocket: SSLSocket? = null
        return try {
            protectSocket(rawSocket)
            rawSocket.soTimeout = READ_TIMEOUT_MS
            rawSocket.connect(InetSocketAddress(ip, 443), CONNECT_TIMEOUT_MS)

            sslSocket = sslFactory.createSocket(rawSocket, hostHeader, 443, true) as SSLSocket
            val params = sslSocket.sslParameters
            params.serverNames = listOf(SNIHostName(hostHeader))
            sslSocket.sslParameters = params
            sslSocket.soTimeout = READ_TIMEOUT_MS
            sslSocket.startHandshake()

            val verifier = HttpsURLConnection.getDefaultHostnameVerifier()
            if (!verifier.verify(hostHeader, sslSocket.session)) {
                return null
            }

            val reqHeaders = buildString {
                append("POST ").append(path).append(" HTTP/1.1\r\n")
                append("Host: ").append(hostHeader).append("\r\n")
                append("Accept: application/dns-message\r\n")
                append("Content-Type: application/dns-message\r\n")
                append("Content-Length: ").append(dnsPayload.size).append("\r\n")
                append("Connection: close\r\n\r\n")
            }

            val out = sslSocket.outputStream
            out.write(reqHeaders.toByteArray(Charsets.US_ASCII))
            out.write(dnsPayload)
            out.flush()

            readHttpDnsBody(sslSocket.inputStream)
        } catch (_: Exception) {
            null
        } finally {
            try { sslSocket?.close() } catch (_: Exception) {}
            try { rawSocket.close() } catch (_: Exception) {}
        }
    }

    private fun readHttpDnsBody(input: InputStream): ByteArray? {
        val headerBytes = readUntilHeaderEnd(input, MAX_HEADER_BYTES) ?: return null
        val headerStr = String(headerBytes, Charsets.US_ASCII)
        val lines = headerStr.split("\r\n")
        if (lines.isEmpty()) return null
        val statusParts = lines[0].split(' ')
        if (statusParts.size < 2 || statusParts[1] != "200") return null

        var contentLength = -1
        var chunked = false
        for (i in 1 until lines.size) {
            val line = lines[i]
            val colon = line.indexOf(':')
            if (colon <= 0) continue
            val name = line.substring(0, colon).trim().lowercase()
            val value = line.substring(colon + 1).trim()
            if (name == "content-length") {
                contentLength = value.toIntOrNull() ?: -1
            } else if (name == "transfer-encoding" && value.contains("chunked", ignoreCase = true)) {
                chunked = true
            }
        }

        if (chunked) return readChunkedBody(input, MAX_DNS_BODY_BYTES)
        if (contentLength in 12..MAX_DNS_BODY_BYTES) {
            val buf = ByteArray(contentLength)
            var read = 0
            while (read < contentLength) {
                val n = input.read(buf, read, contentLength - read)
                if (n <= 0) break
                read += n
            }
            return if (read == contentLength) buf else null
        }

        val baos = ByteArrayOutputStream()
        val tmp = ByteArray(2048)
        while (baos.size() < MAX_DNS_BODY_BYTES) {
            val n = input.read(tmp, 0, minOf(tmp.size, MAX_DNS_BODY_BYTES - baos.size()))
            if (n <= 0) break
            baos.write(tmp, 0, n)
        }
        val body = baos.toByteArray()
        return if (body.size >= 12) body else null
    }

    private fun readUntilHeaderEnd(input: InputStream, maxBytes: Int): ByteArray? {
        val baos = ByteArrayOutputStream(512)
        var state = 0
        while (baos.size() < maxBytes) {
            val b = input.read()
            if (b < 0) return null
            baos.write(b)
            state = when {
                state == 0 && b == '\r'.code -> 1
                state == 1 && b == '\n'.code -> 2
                state == 2 && b == '\r'.code -> 3
                state == 3 && b == '\n'.code -> return baos.toByteArray()
                b == '\r'.code -> 1
                else -> 0
            }
        }
        return null
    }

    private fun readChunkedBody(input: InputStream, maxBytes: Int): ByteArray? {
        val out = ByteArrayOutputStream()
        while (out.size() < maxBytes) {
            val sizeLine = readAsciiLine(input, 64)?.trim() ?: return null
            val semi = sizeLine.indexOf(';')
            val hex = if (semi >= 0) sizeLine.substring(0, semi).trim() else sizeLine
            val chunkSize = hex.toIntOrNull(16) ?: return null
            if (chunkSize == 0) break
            if (out.size() + chunkSize > maxBytes) return null

            var remaining = chunkSize
            val buf = ByteArray(minOf(chunkSize, 4096))
            while (remaining > 0) {
                val n = input.read(buf, 0, minOf(buf.size, remaining))
                if (n <= 0) return null
                out.write(buf, 0, n)
                remaining -= n
            }
            // Consume trailing CRLF
            if (input.read() < 0 || input.read() < 0) return null
        }
        return out.toByteArray()
    }

    private fun readAsciiLine(input: InputStream, maxLen: Int): String? {
        val sb = StringBuilder()
        while (sb.length < maxLen) {
            val b = input.read()
            if (b < 0) return null
            if (b == '\n'.code) {
                if (sb.isNotEmpty() && sb[sb.length - 1] == '\r') {
                    sb.setLength(sb.length - 1)
                }
                return sb.toString()
            }
            sb.append(b.toChar())
        }
        return null
    }

    private data class DnsQuestion(val name: String, val qtype: Int, val qclass: Int)

    private fun parseQuestion(packet: ByteArray): DnsQuestion? {
        val qdCount = ((packet[4].toInt() and 0xFF) shl 8) or (packet[5].toInt() and 0xFF)
        if (qdCount < 1) return null
        var pos = 12
        val labels = mutableListOf<String>()
        var guard = 0
        while (pos < packet.size && guard++ < 64) {
            val len = packet[pos].toInt() and 0xFF
            if (len == 0) {
                pos++
                break
            }
            if ((len and 0xC0) != 0) return null // Unexpected pointer in question
            if (pos + 1 + len > packet.size) return null
            labels.add(String(packet, pos + 1, len, Charsets.US_ASCII))
            pos += 1 + len
        }
        if (pos + 4 > packet.size) return null
        val qtype = ((packet[pos].toInt() and 0xFF) shl 8) or (packet[pos + 1].toInt() and 0xFF)
        val qclass = ((packet[pos + 2].toInt() and 0xFF) shl 8) or (packet[pos + 3].toInt() and 0xFF)
        return DnsQuestion(labels.joinToString("."), qtype, qclass)
    }

    private fun extractMinTtl(buf: ByteArray): Long {
        if (buf.size < 12) return 60L
        val qdCount = ((buf[4].toInt() and 0xFF) shl 8) or (buf[5].toInt() and 0xFF)
        val anCount = ((buf[6].toInt() and 0xFF) shl 8) or (buf[7].toInt() and 0xFF)
        var pos = 12
        for (i in 0 until qdCount) {
            pos = skipName(buf, pos) + 4
            if (pos > buf.size) return 60L
        }
        var minTtl = Long.MAX_VALUE
        for (i in 0 until anCount) {
            pos = skipName(buf, pos)
            if (pos + 10 > buf.size) break
            val ttl = ((buf[pos + 4].toLong() and 0xFF) shl 24) or
                ((buf[pos + 5].toLong() and 0xFF) shl 16) or
                ((buf[pos + 6].toLong() and 0xFF) shl 8) or
                (buf[pos + 7].toLong() and 0xFF)
            val rdlen = ((buf[pos + 8].toInt() and 0xFF) shl 8) or (buf[pos + 9].toInt() and 0xFF)
            pos += 10 + rdlen
            if (pos > buf.size) break
            if (ttl in 1 until minTtl) minTtl = ttl
        }
        return if (minTtl == Long.MAX_VALUE) 60L else minTtl
    }

    private fun skipName(buf: ByteArray, start: Int): Int {
        var pos = start
        var guard = 0
        while (pos < buf.size && guard++ < 64) {
            val len = buf[pos].toInt() and 0xFF
            if (len == 0) return pos + 1
            if ((len and 0xC0) == 0xC0) return if (pos + 2 <= buf.size) pos + 2 else buf.size
            if ((len and 0xC0) != 0) return buf.size
            pos += 1 + len
        }
        return buf.size
    }

    private fun buildErrorResponse(query: ByteArray, rcode: Int): ByteArray {
        val out = ByteArray(maxOf(12, query.size))
        if (query.size >= 12) {
            System.arraycopy(query, 0, out, 0, query.size)
        }
        val rd = if (query.size >= 3) query[2].toInt() and 0x01 else 0
        out[2] = (0x80 or rd).toByte() // QR=1
        out[3] = (0x80 or (rcode and 0x0F)).toByte() // RA=1, RCODE
        out[6] = 0; out[7] = 0
        out[8] = 0; out[9] = 0
        out[10] = 0; out[11] = 0
        return out
    }

    private fun buildIpv4Query(domain: String): ByteArray {
        val out = ByteArrayOutputStream()
        val tx = ByteArray(2)
        random.nextBytes(tx)
        out.write(tx)
        out.write(byteArrayOf(0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00))
        for (label in domain.trim('.').split('.')) {
            val bytes = label.toByteArray(Charsets.US_ASCII)
            out.write(bytes.size)
            out.write(bytes)
        }
        out.write(byteArrayOf(0x00, 0x00, 0x01, 0x00, 0x01)) // A IN
        return out.toByteArray()
    }

    private fun parseIpv4Answers(buf: ByteArray, expectedTxId: Int): List<String> {
        val res = mutableListOf<String>()
        if (buf.size < 12) return res
        val tx = ((buf[0].toInt() and 0xFF) shl 8) or (buf[1].toInt() and 0xFF)
        if (tx != expectedTxId) return res
        val qd = ((buf[4].toInt() and 0xFF) shl 8) or (buf[5].toInt() and 0xFF)
        val an = ((buf[6].toInt() and 0xFF) shl 8) or (buf[7].toInt() and 0xFF)
        var pos = 12
        for (i in 0 until qd) {
            pos = skipName(buf, pos) + 4
            if (pos > buf.size) return res
        }
        for (i in 0 until an) {
            pos = skipName(buf, pos)
            if (pos + 10 > buf.size) break
            val rtype = ((buf[pos].toInt() and 0xFF) shl 8) or (buf[pos + 1].toInt() and 0xFF)
            val rdlen = ((buf[pos + 8].toInt() and 0xFF) shl 8) or (buf[pos + 9].toInt() and 0xFF)
            pos += 10
            if (pos + rdlen > buf.size) break
            if (rtype == 1 && rdlen == 4) {
                res.add(
                    "${buf[pos].toInt() and 0xFF}.${buf[pos + 1].toInt() and 0xFF}." +
                        "${buf[pos + 2].toInt() and 0xFF}.${buf[pos + 3].toInt() and 0xFF}"
                )
            }
            pos += rdlen
        }
        return res
    }

    companion object {
        private const val MAX_CACHE_ENTRIES = 1000
        private const val MAX_HEADER_BYTES = 8192
        private const val MAX_DNS_BODY_BYTES = 8192
        private const val CONNECT_TIMEOUT_MS = 4000
        private const val READ_TIMEOUT_MS = 5000
    }
}
