package io.github.alehandroid.zaprethub.core

import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.InputStream
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.security.SecureRandom
import java.util.Base64
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.TimeUnit
import javax.net.ssl.HttpsURLConnection
import javax.net.ssl.SNIHostName
import javax.net.ssl.SSLSocket
import javax.net.ssl.SSLSocketFactory

/** Per-VPN DNS-over-HTTPS resolver. Identical concurrent queries share one upstream request. */
class SmartDohResolver(
    private val protectSocket: (Socket) -> Boolean,
    private val smartDnsEnabled: () -> Boolean,
    private val smartDnsScope: () -> SmartDnsScope,
    private val defaultProvider: () -> DohProvider,
    private val customDoh: () -> CustomDohEndpoint? = { null },
    private val upstreamSocksPort: () -> Int = { 0 },
    private val suppressIpv6Aaaa: () -> Boolean = { true },
    transport: ((String, String, String, ByteArray, Int) -> ByteArray?)? = null
) {
    private data class CacheEntry(val response: ByteArray, val expiresAtMs: Long)

    private val sslFactory = SSLSocketFactory.getDefault() as SSLSocketFactory
    private val random = SecureRandom()
    private val post = transport ?: ::tryHttpsDohPost
    private val inFlight = ConcurrentHashMap<String, CompletableFuture<ByteArray>>()
    private val retryAfter = ConcurrentHashMap<String, Long>()
    private fun nowMs() = TimeUnit.NANOSECONDS.toMillis(System.nanoTime())
    private val cacheLock = Any()
    private val cache = object : LinkedHashMap<String, CacheEntry>(256, 0.75f, true) {
        override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, CacheEntry>?): Boolean =
            size > MAX_CACHE_ENTRIES
    }

    fun clearCache() {
        synchronized(cacheLock) { cache.clear() }
        retryAfter.clear()
    }

    fun resolveRawQuery(query: ByteArray): ByteArray {
        if (query.size < 12) return buildErrorResponse(query, rcode = 1)
        val qInfo = parseQuestion(query) ?: return buildErrorResponse(query, rcode = 1)

        if (qInfo.qtype == 28 && suppressIpv6Aaaa()) return buildEmptyNoErrorResponse(query)

        // Keep flags, question case and EDNS options distinct. Only the transaction ID may vary.
        val key = Base64.getEncoder().encodeToString(query.copyOfRange(2, query.size))
        val pending = CompletableFuture<ByteArray>()
        val existing = synchronized(cacheLock) {
            val hit = cache[key]
            if (hit != null && hit.expiresAtMs > nowMs()) return withId(hit.response, query)
            inFlight.putIfAbsent(key, pending)
        }
        if (existing != null) {
            return try {
                withId(existing.get(6, TimeUnit.SECONDS), query)
            } catch (_: InterruptedException) {
                Thread.currentThread().interrupt()
                buildErrorResponse(query, rcode = 2)
            } catch (_: Exception) {
                buildErrorResponse(query, rcode = 2)
            }
        }

        try {
            val response = resolveAcrossFailover(qInfo.name, query) ?: buildErrorResponse(query, rcode = 2)
            val ttl = extractMinTtl(response).coerceAtMost(300L)
            if ((response[3].toInt() and 15) == 0 && ttl > 0) {
                synchronized(cacheLock) {
                    cache[key] = CacheEntry(response, nowMs() + ttl * 1000L)
                }
            }
            pending.complete(response)
            return withId(response, query)
        } finally {
            if (!pending.isDone) pending.complete(buildErrorResponse(query, rcode = 2))
            inFlight.remove(key, pending)
        }
    }

    private fun withId(response: ByteArray, query: ByteArray) = response.copyOf().apply {
        this[0] = query[0]
        this[1] = query[1]
    }

    fun probeIpv4(domain: String, provider: DohProvider, viaSocksPort: Int = 0): List<String> {
        val pkt = buildIpv4Query(domain)
        val resp = queryProvider(provider, pkt, viaSocksPort) ?: return emptyList()
        val tx = ((pkt[0].toInt() and 0xFF) shl 8) or (pkt[1].toInt() and 0xFF)
        return parseIpv4Answers(resp, expectedTxId = tx)
    }

    fun isReachable(provider: DohProvider, viaSocksPort: Int = 0): Boolean =
        probeIpv4("supercell.com", provider, viaSocksPort).isNotEmpty()

    private fun providers() = listOf(
        defaultProvider(), DohProvider.XBOX_DNS, DohProvider.COMSS_DNS, DohProvider.CLOUDFLARE
    ).distinct()

    internal fun firstReachable(keepChecking: () -> Boolean): DohProvider? {
        for (provider in providers()) {
            if (!keepChecking()) return null
            if (isReachable(provider)) return provider
        }
        return null
    }

    private fun resolveAcrossFailover(domain: String, query: ByteArray): ByteArray? {
        val tunnelPort = upstreamSocksPort()

        // 1. Russian domains stay local/fast on Yandex DoH (fallback to default/tunnel if blocked)
        if (BypassConfig.isRussianDomain(domain)) {
            queryProvider(DohProvider.YANDEX, query, 0)?.let { return it }
            if (tunnelPort > 0) queryProvider(DohProvider.CLOUDFLARE, query, tunnelPort)?.let { return it }
            return queryProvider(DohProvider.CLOUDFLARE, query, 0)
        }

        // 2. If SmartDNS applies (ALL_NON_RU or curated gaming list), walk full failover chain
        if (smartDnsEnabled() && BypassConfig.isSmartDnsDomain(domain, smartDnsScope())) {
            val custom = customDoh()
            if (custom != null) {
                queryCustomEndpoint(custom, query, tunnelPort)?.let { return it }
                if (tunnelPort > 0) queryCustomEndpoint(custom, query, 0)?.let { return it }
            }

            val order = providers()

            // When an anti-whitelist upstream tunnel (usque/sing-box) is active, prefer tunneling DoH through it
            if (tunnelPort > 0) {
                for (p in order) {
                    queryProvider(p, query, tunnelPort)?.let { return it }
                }
            }
            for (p in order) {
                queryProvider(p, query, 0)?.let { return it }
            }
            return null
        }

        // A disabled SmartDNS switch or a domain outside the selected catalog must
        // not silently use the same SmartDNS provider as the enabled mode.
        val standard = defaultProvider().takeIf { it == DohProvider.YANDEX } ?: DohProvider.CLOUDFLARE
        if (tunnelPort > 0) queryProvider(standard, query, tunnelPort)?.let { return it }
        return queryProvider(standard, query, 0)
    }

    private fun queryCustomEndpoint(ep: CustomDohEndpoint, dnsPayload: ByteArray, socksPort: Int): ByteArray? {
        for (ip in ep.bootstrapIps + ep.host) {
            exchange(ip, ep.host, ep.path, dnsPayload, socksPort)?.let { return it }
        }
        return null
    }

    private fun queryProvider(provider: DohProvider, dnsPayload: ByteArray, socksPort: Int): ByteArray? {
        for (ip in provider.bootstrapIps) {
            exchange(ip, provider.host, provider.path, dnsPayload, socksPort)?.let { return it }
        }
        return null
    }

    private fun exchange(ip: String, host: String, path: String, query: ByteArray, port: Int): ByteArray? {
        if (Thread.currentThread().isInterrupted) return null
        val route = "$host/$ip/$port"
        if ((retryAfter[route] ?: Long.MIN_VALUE) > nowMs()) return null
        val response = post(ip, host, path, query, port)
        if (response == null) {
            // A grid of thumbnails should not pay the same network timeout for every hostname.
            retryAfter[route] = nowMs() + 30_000L
            return null
        }
        retryAfter.remove(route)
        if (response.size < 12 || response[0] != query[0] || response[1] != query[1]) return null
        val flags = response[2].toInt() and 0xff
        val rcode = response[3].toInt() and 15
        if (flags and 0x82 != 0x80 || (rcode != 0 && rcode != 3)) return null
        val q = parseQuestion(query) ?: return null
        val answer = parseQuestion(response) ?: return null
        if (!answer.name.equals(q.name, ignoreCase = true) || answer.qtype != q.qtype || answer.qclass != q.qclass)
            return null
        return response
    }

    private fun tryHttpsDohPost(
        connectTarget: String,
        hostHeader: String,
        path: String,
        dnsPayload: ByteArray,
        socksPort: Int
    ): ByteArray? {
        val rawSocket = Socket()
        var sslSocket: SSLSocket? = null
        return try {
            rawSocket.soTimeout = READ_TIMEOUT_MS
            if (socksPort > 0) {
                rawSocket.connect(InetSocketAddress("127.0.0.1", socksPort), CONNECT_TIMEOUT_MS)
                if (!performSocks5Connect(rawSocket, connectTarget, 443)) return null
            } else {
                if (!protectSocket(rawSocket)) return null
                rawSocket.connect(InetSocketAddress(connectTarget, 443), CONNECT_TIMEOUT_MS)
            }

            sslSocket = sslFactory.createSocket(rawSocket, hostHeader, 443, true) as SSLSocket
            val params = sslSocket.sslParameters
            params.serverNames = listOf(SNIHostName(hostHeader))
            sslSocket.sslParameters = params
            sslSocket.soTimeout = READ_TIMEOUT_MS
            sslSocket.startHandshake()

            val verifier = HttpsURLConnection.getDefaultHostnameVerifier()
            if (!verifier.verify(hostHeader, sslSocket.session)) return null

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

    private fun performSocks5Connect(socket: Socket, host: String, port: Int): Boolean {
        return try {
            val out = socket.outputStream
            val input = DataInputStream(socket.inputStream)
            out.write(byteArrayOf(0x05, 0x01, 0x00))
            out.flush()
            if (input.readUnsignedByte() != 0x05 || input.readUnsignedByte() != 0x00) return false

            val req = ByteArrayOutputStream()
            req.write(0x05); req.write(0x01); req.write(0x00)
            val ipv4 = host.split('.')
            if (ipv4.size == 4 && ipv4.all { it.toIntOrNull() in 0..255 }) {
                req.write(0x01)
                ipv4.forEach { req.write(it.toInt()) }
            } else {
                val hb = host.toByteArray(Charsets.US_ASCII)
                req.write(0x03); req.write(hb.size); req.write(hb)
            }
            req.write((port ushr 8) and 0xFF)
            req.write(port and 0xFF)
            out.write(req.toByteArray())
            out.flush()

            val ver = input.readUnsignedByte()
            val rep = input.readUnsignedByte()
            input.readUnsignedByte() // RSV
            val atyp = input.readUnsignedByte()
            when (atyp) {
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

    private fun readHttpDnsBody(input: InputStream): ByteArray? {
        val headerBytes = readUntilHeaderEnd(input, MAX_HEADER_BYTES) ?: return null
        val lines = String(headerBytes, Charsets.US_ASCII).split("\r\n")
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
            if (name == "content-length") contentLength = value.toIntOrNull() ?: -1
            else if (name == "transfer-encoding" && value.contains("chunked", ignoreCase = true)) chunked = true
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
                if (sb.isNotEmpty() && sb[sb.length - 1] == '\r') sb.setLength(sb.length - 1)
                return sb.toString()
            }
            sb.append(b.toChar())
        }
        return null
    }

    private data class DnsQuestion(val name: String, val qtype: Int, val qclass: Int)

    private fun parseQuestion(packet: ByteArray): DnsQuestion? {
        val qdCount = ((packet[4].toInt() and 0xFF) shl 8) or (packet[5].toInt() and 0xFF)
        if (qdCount != 1) return null
        var pos = 12
        val labels = mutableListOf<String>()
        var guard = 0
        while (pos < packet.size && guard++ < 64) {
            val len = packet[pos].toInt() and 0xFF
            if (len == 0) { pos++; break }
            if ((len and 0xC0) != 0) return null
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
            minTtl = minOf(minTtl, ttl)
        }
        return if (minTtl == Long.MAX_VALUE) 0L else minTtl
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
        val end = if (query.size >= 12 && parseQuestion(query) != null) skipName(query, 12) + 4 else 12
        val out = query.copyOf(end)
        if (end == 12) { out[4] = 0; out[5] = 0 }
        val rd = if (query.size >= 3) query[2].toInt() and 0x01 else 0
        out[2] = (0x80 or rd).toByte()
        out[3] = (0x80 or (rcode and 0x0F)).toByte()
        out[6] = 0; out[7] = 0; out[8] = 0; out[9] = 0; out[10] = 0; out[11] = 0
        return out
    }

    private fun buildEmptyNoErrorResponse(query: ByteArray): ByteArray =
        buildErrorResponse(query, rcode = 0)

    internal fun buildIpv4Query(domain: String): ByteArray {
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
        out.write(byteArrayOf(0x00, 0x00, 0x01, 0x00, 0x01))
        return out.toByteArray()
    }

    internal fun parseIpv4Answers(buf: ByteArray, expectedTxId: Int): List<String> {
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
        private const val CONNECT_TIMEOUT_MS = 2000
        private const val READ_TIMEOUT_MS = 2500
    }
}
