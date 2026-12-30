package io.github.alehandroid.zaprethub.core

import android.util.Base64
import org.json.JSONArray
import org.json.JSONObject

/**
 * Pure-Kotlin builder generating sing-box v1.14+ JSON configs from user proxy URIs:
 * supports vless:// (Reality, TLS, WS, gRPC, HTTPUpgrade, HTTP/2), trojan://,
 * ss:// (SIP002 & legacy base64), socks5://, socks://, http://, https://.
 *
 * Includes anti-whitelist helpers:
 * - customSniOverride: overrides TLS server_name (e.g. a carrier-whitelisted RU SNI)
 *   without breaking WS/HTTPUpgrade Host routing headers.
 * - enableTlsFragment: turns on tls.fragment + tls.record_fragment for standard TLS
 *   (never applied to Reality, which requires unmodified ClientHello framing).
 */
object SingBoxConfigBuilder {

    fun validateUri(rawUri: String): String? {
        val trimmed = rawUri.trim()
        if (trimmed.isEmpty()) return "Введите ссылку прокси (vless://, trojan://, ss://, socks5:// или http://)"
        return try {
            parseOutbound(trimmed, customSniOverride = "", enableTlsFragment = false)
            null
        } catch (e: Exception) {
            e.message ?: "Некорректная ссылка прокси"
        }
    }

    fun buildConfigJson(
        rawUri: String,
        listenPort: Int = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT,
        customSniOverride: String = "",
        enableTlsFragment: Boolean = true
    ): String {
        val outbound = parseOutbound(rawUri.trim(), customSniOverride.trim(), enableTlsFragment)
        val root = JSONObject()

        // Log
        root.put(
            "log",
            JSONObject()
                .put("level", "warn")
                .put("timestamp", false)
        )

        // DNS (sing-box 1.12+ typed format; Yandex UDP/53 stays local inside RU for bootstrapping hostnames)
        val dnsServers = JSONArray().put(
            JSONObject()
                .put("tag", "bootstrap-dns")
                .put("type", "udp")
                .put("server", "77.88.8.8")
                .put("server_port", 53)
        )
        root.put(
            "dns",
            JSONObject()
                .put("servers", dnsServers)
                .put("strategy", "prefer_ipv4")
        )

        // Inbound: local SOCKS5 (no deprecated sniff fields on inbound in sing-box 1.12+)
        val inbound = JSONObject()
            .put("type", "socks")
            .put("tag", "socks-in")
            .put("listen", "127.0.0.1")
            .put("listen_port", listenPort)
        root.put("inbounds", JSONArray().put(inbound))

        // Outbounds
        val outbounds = JSONArray()
            .put(outbound)
            .put(
                JSONObject()
                    .put("type", "direct")
                    .put("tag", "direct")
            )
        root.put("outbounds", outbounds)

        // Route: sniff via rule action + keep private & Russian domains direct
        val rules = JSONArray()
            .put(
                JSONObject()
                    .put("action", "sniff")
                    .put("timeout", "300ms")
            )
            .put(
                JSONObject()
                    .put("ip_is_private", true)
                    .put("outbound", "direct")
            )
            .put(
                JSONObject()
                    .put("domain_suffix", JSONArray(listOf(".ru", ".su", ".рф", ".xn--p1ai")))
                    .put("outbound", "direct")
            )
        root.put(
            "route",
            JSONObject()
                .put("rules", rules)
                .put("final", "proxy")
                .put("default_domain_resolver", "bootstrap-dns")
        )

        return root.toString(2)
    }

    private fun parseOutbound(raw: String, customSniOverride: String, enableTlsFragment: Boolean): JSONObject {
        val schemeEnd = raw.indexOf("://")
        require(schemeEnd > 0) { "Ссылка должна начинаться со схемы (vless://, trojan://, ss://, socks5://, http://)" }
        val scheme = raw.substring(0, schemeEnd).lowercase()
        return when (scheme) {
            "vless" -> parseVless(raw, customSniOverride, enableTlsFragment)
            "trojan" -> parseTrojan(raw, customSniOverride, enableTlsFragment)
            "ss" -> parseShadowsocks(raw)
            "socks5", "socks" -> parseSocks(raw)
            "http", "https" -> parseHttp(raw, isHttps = scheme == "https", customSniOverride, enableTlsFragment)
            else -> throw IllegalArgumentException("Неподдерживаемый протокол: $scheme:// (поддерживаются vless, trojan, ss, socks5, http)")
        }
    }

    private fun parseVless(raw: String, sniOverride: String, enableTlsFragment: Boolean): JSONObject {
        val parsed = splitUri(raw)
        val uuid = percentDecode(parsed.userInfo)
        require(uuid.isNotBlank()) { "В ссылке vless:// отсутствует UUID" }
        val port = parsed.port ?: 443
        val q = parseQuery(parsed.query)

        val out = JSONObject()
            .put("type", "vless")
            .put("tag", "proxy")
            .put("server", parsed.host)
            .put("server_port", port)
            .put("uuid", uuid)
            .put("packet_encoding", q["packetEncoding"] ?: q["packet_encoding"] ?: "xudp")

        val flow = q["flow"]?.trim().orEmpty()
        if (flow.isNotEmpty()) out.put("flow", flow)

        val security = (q["security"] ?: "none").lowercase()
        if (security == "tls" || security == "reality") {
            out.put("tls", buildTlsObject(parsed.host, q, isReality = security == "reality", sniOverride, enableTlsFragment))
        }

        buildTransportObject(q)?.let { out.put("transport", it) }
        return out
    }

    private fun parseTrojan(raw: String, sniOverride: String, enableTlsFragment: Boolean): JSONObject {
        val parsed = splitUri(raw)
        val password = percentDecode(parsed.userInfo)
        require(password.isNotBlank()) { "В ссылке trojan:// отсутствует пароль" }
        val port = parsed.port ?: 443
        val q = parseQuery(parsed.query)

        val out = JSONObject()
            .put("type", "trojan")
            .put("tag", "proxy")
            .put("server", parsed.host)
            .put("server_port", port)
            .put("password", password)

        val security = (q["security"] ?: "tls").lowercase()
        if (security != "none") {
            out.put("tls", buildTlsObject(parsed.host, q, isReality = security == "reality", sniOverride, enableTlsFragment))
        }

        buildTransportObject(q)?.let { out.put("transport", it) }
        return out
    }

    private fun parseShadowsocks(raw: String): JSONObject {
        // Supports SIP002 (ss://base64(method:pass)@host:port#tag) and legacy (ss://base64(method:pass@host:port)#tag)
        val noScheme = raw.substringAfter("://").substringBefore('#')
        val withoutQuery = noScheme.substringBefore('?')
        val working = if (withoutQuery.contains('@')) {
            withoutQuery
        } else {
            decodeBase64Flexible(withoutQuery)
        }
        val atIdx = working.lastIndexOf('@')
        require(atIdx > 0) { "Некорректный формат ss:// ссылки" }
        val userPartRaw = working.substring(0, atIdx)
        val hostPartRaw = working.substring(atIdx + 1)

        val creds = if (userPartRaw.contains(':')) {
            percentDecode(userPartRaw)
        } else {
            decodeBase64Flexible(percentDecode(userPartRaw))
        }
        val colon = creds.indexOf(':')
        require(colon > 0 && colon < creds.lastIndex) { "В ss:// отсутствует method:password" }
        val method = creds.substring(0, colon)
        val password = creds.substring(colon + 1)

        val (host, port) = splitHostPort(hostPartRaw, defaultPort = 8388)
        return JSONObject()
            .put("type", "shadowsocks")
            .put("tag", "proxy")
            .put("server", host)
            .put("server_port", port)
            .put("method", method)
            .put("password", password)
    }

    private fun parseSocks(raw: String): JSONObject {
        val parsed = splitUri(raw)
        val port = parsed.port ?: 1080
        val out = JSONObject()
            .put("type", "socks")
            .put("tag", "proxy")
            .put("server", parsed.host)
            .put("server_port", port)
            .put("version", "5")
        if (parsed.userInfo.isNotEmpty()) {
            val c = parsed.userInfo.indexOf(':')
            if (c >= 0) {
                out.put("username", percentDecode(parsed.userInfo.substring(0, c)))
                out.put("password", percentDecode(parsed.userInfo.substring(c + 1)))
            } else {
                out.put("username", percentDecode(parsed.userInfo))
            }
        }
        return out
    }

    private fun parseHttp(raw: String, isHttps: Boolean, sniOverride: String, enableTlsFragment: Boolean): JSONObject {
        val parsed = splitUri(raw)
        val port = parsed.port ?: if (isHttps) 443 else 8080
        val q = parseQuery(parsed.query)
        val out = JSONObject()
            .put("type", "http")
            .put("tag", "proxy")
            .put("server", parsed.host)
            .put("server_port", port)
        if (parsed.userInfo.isNotEmpty()) {
            val c = parsed.userInfo.indexOf(':')
            if (c >= 0) {
                out.put("username", percentDecode(parsed.userInfo.substring(0, c)))
                out.put("password", percentDecode(parsed.userInfo.substring(c + 1)))
            } else {
                out.put("username", percentDecode(parsed.userInfo))
            }
        }
        if (isHttps) {
            out.put("tls", buildTlsObject(parsed.host, q, isReality = false, sniOverride, enableTlsFragment))
        }
        return out
    }

    private fun buildTlsObject(
        defaultHost: String,
        q: Map<String, String>,
        isReality: Boolean,
        sniOverride: String,
        enableTlsFragment: Boolean
    ): JSONObject {
        val sni = sniOverride.ifBlank { q["sni"] ?: q["peer"] ?: defaultHost }
        val tls = JSONObject()
            .put("enabled", true)
            .put("server_name", sni)

        val insecure = q["allowInsecure"] ?: q["insecure"]
        if (insecure == "1" || insecure.equals("true", ignoreCase = true)) {
            tls.put("insecure", true)
        }

        val alpn = q["alpn"]?.split(',')?.map { it.trim() }?.filter { it.isNotEmpty() }
        if (!alpn.isNullOrEmpty() && !isReality) {
            tls.put("alpn", JSONArray(alpn))
        }

        val fp = q["fp"]?.trim().orEmpty().ifBlank { "chrome" }
        tls.put(
            "utls",
            JSONObject()
                .put("enabled", true)
                .put("fingerprint", fp)
        )

        if (isReality) {
            val pbk = q["pbk"]?.trim().orEmpty()
            require(pbk.isNotEmpty()) { "Для VLESS Reality не указан параметр pbk (public key)" }
            val reality = JSONObject()
                .put("enabled", true)
                .put("public_key", pbk)
            val sid = q["sid"]?.trim().orEmpty()
            if (sid.isNotEmpty()) reality.put("short_id", sid)
            tls.put("reality", reality)
        } else if (enableTlsFragment) {
            // Fragmentation for standard TLS/WS/gRPC/HTTPS (do NOT apply inside Reality)
            tls.put("fragment", true)
            tls.put("fragment_fallback_delay", "500ms")
            tls.put("record_fragment", true)
        }

        return tls
    }

    private fun buildTransportObject(q: Map<String, String>): JSONObject? {
        val netType = (q["type"] ?: q["net"] ?: "tcp").lowercase()
        return when (netType) {
            "tcp", "raw", "" -> null
            "ws" -> {
                val path = (q["path"] ?: "/").ifBlank { "/" }
                val ws = JSONObject()
                    .put("type", "ws")
                    .put("path", path)
                val host = q["host"]?.trim().orEmpty()
                if (host.isNotEmpty()) {
                    ws.put("headers", JSONObject().put("Host", host))
                }
                ws
            }
            "httpupgrade" -> {
                val path = (q["path"] ?: "/").ifBlank { "/" }
                val hu = JSONObject()
                    .put("type", "httpupgrade")
                    .put("path", path)
                val host = q["host"]?.trim().orEmpty()
                if (host.isNotEmpty()) hu.put("host", host)
                hu
            }
            "grpc" -> {
                val svc = q["serviceName"] ?: q["service"] ?: ""
                JSONObject()
                    .put("type", "grpc")
                    .put("service_name", svc)
            }
            "http", "h2" -> {
                val path = (q["path"] ?: "/").ifBlank { "/" }
                val http = JSONObject()
                    .put("type", "http")
                    .put("path", path)
                val host = q["host"]?.split(',')?.map { it.trim() }?.filter { it.isNotEmpty() }
                if (!host.isNullOrEmpty()) http.put("host", JSONArray(host))
                http
            }
            else -> throw IllegalArgumentException("Неподдерживаемый транспорт: $netType")
        }
    }

    private data class UriParts(
        val userInfo: String,
        val host: String,
        val port: Int?,
        val query: String
    )

    private fun splitUri(raw: String): UriParts {
        val withoutFragment = raw.substringBefore('#')
        val afterScheme = withoutFragment.substringAfter("://")
        val qIdx = afterScheme.indexOf('?')
        val query = if (qIdx >= 0) afterScheme.substring(qIdx + 1) else ""
        val authorityAndPath = if (qIdx >= 0) afterScheme.substring(0, qIdx) else afterScheme
        val authority = authorityAndPath.substringBefore('/')
        val atIdx = authority.lastIndexOf('@')
        val userInfo = if (atIdx >= 0) authority.substring(0, atIdx) else ""
        val hostPort = if (atIdx >= 0) authority.substring(atIdx + 1) else authority
        val (host, port) = splitHostPortOptional(hostPort)
        require(host.isNotBlank()) { "В ссылке отсутствует адрес сервера" }
        return UriParts(userInfo, host, port, query)
    }

    private fun splitHostPort(hostPort: String, defaultPort: Int): Pair<String, Int> {
        val (h, p) = splitHostPortOptional(hostPort)
        require(h.isNotBlank()) { "Отсутствует адрес сервера" }
        return h to (p ?: defaultPort)
    }

    private fun splitHostPortOptional(hostPort: String): Pair<String, Int?> {
        val hp = hostPort.trim()
        if (hp.startsWith("[")) {
            val close = hp.indexOf(']')
            require(close > 1) { "Некорректный IPv6-адрес" }
            val host = hp.substring(1, close)
            val rest = hp.substring(close + 1)
            val port = if (rest.startsWith(":")) rest.substring(1).toIntOrNull() else null
            return host to port
        }
        val colon = hp.lastIndexOf(':')
        if (colon > 0 && hp.indexOf(':') == colon) {
            val host = hp.substring(0, colon)
            val portStr = hp.substring(colon + 1)
            val port = portStr.toIntOrNull()
                ?: throw IllegalArgumentException("Некорректный порт: $portStr")
            return host to port
        }
        return hp to null
    }

    private fun parseQuery(query: String): Map<String, String> {
        if (query.isEmpty()) return emptyMap()
        val map = LinkedHashMap<String, String>()
        for (pair in query.split('&')) {
            if (pair.isEmpty()) continue
            val eq = pair.indexOf('=')
            val k = if (eq >= 0) percentDecode(pair.substring(0, eq)) else percentDecode(pair)
            val v = if (eq >= 0) percentDecode(pair.substring(eq + 1)) else ""
            if (k.isNotEmpty()) map[k] = v
        }
        return map
    }

    /** RFC-3986 percent-decoding that preserves literal '+' characters (unlike URLDecoder). */
    private fun percentDecode(input: String): String {
        if (!input.contains('%')) return input
        val out = java.io.ByteArrayOutputStream(input.length)
        var i = 0
        while (i < input.length) {
            val ch = input[i]
            if (ch == '%' && i + 2 < input.length) {
                val hi = Character.digit(input[i + 1], 16)
                val lo = Character.digit(input[i + 2], 16)
                if (hi >= 0 && lo >= 0) {
                    out.write((hi shl 4) or lo)
                    i += 3
                    continue
                }
            }
            val bytes = ch.toString().toByteArray(Charsets.UTF_8)
            out.write(bytes)
            i++
        }
        return String(out.toByteArray(), Charsets.UTF_8)
    }

    private fun decodeBase64Flexible(input: String): String {
        val cleaned = input.trim().replace('-', '+').replace('_', '/')
        val pad = (4 - (cleaned.length % 4)) % 4
        val padded = cleaned + "=".repeat(pad)
        return String(Base64.decode(padded, Base64.DEFAULT), Charsets.UTF_8)
    }
}
