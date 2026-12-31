package io.github.alehandroid.zaprethub.core

import android.util.Base64
import org.json.JSONArray
import org.json.JSONObject

/**
 * Pure-Kotlin builder generating sing-box v1.14+ JSON configs from:
 * - single URI,
 * - multiple newline-separated URIs, or
 * - Base64-encoded subscription payloads.
 *
 * Supported protocols:
 * - vless:// (Reality, TLS, WS, gRPC, HTTPUpgrade, HTTP/2)
 * - trojan://
 * - ss:// (SIP002 & legacy base64)
 * - hysteria2:// / hy2:// (Salamander obfs, port hopping, insecure, SNI)
 * - tuic:// (v5 uuid:password, congestion_control, udp_relay_mode)
 * - socks5:// / socks://
 * - http:// / https://
 *
 * When 2+ valid nodes are present, builds a sing-box `urltest` outbound group tagged "proxy"
 * for automatic latency selection and seamless failover against TSPU node drops!
 */
object SingBoxConfigBuilder {

    private val SUPPORTED_SCHEMES = listOf(
        "vless://", "trojan://", "ss://", "hysteria2://", "hy2://", "tuic://",
        "socks5://", "socks://", "http://", "https://"
    )

    fun extractUris(rawInput: String): List<String> {
        val trimmed = rawInput.trim()
        if (trimmed.isEmpty()) return emptyList()

        val directLines = splitCandidateLines(trimmed)
        if (directLines.isNotEmpty()) return directLines

        // Try Base64 subscription payload
        val decoded = try {
            decodeBase64Flexible(trimmed.replace("\\s+".toRegex(), ""))
        } catch (_: Exception) {
            ""
        }
        return if (decoded.isNotEmpty()) splitCandidateLines(decoded) else emptyList()
    }

    private fun splitCandidateLines(text: String): List<String> =
        text.lines()
            .map { it.trim() }
            .filter { line -> SUPPORTED_SCHEMES.any { line.startsWith(it, ignoreCase = true) } }

    fun countValidNodes(rawInput: String): Int {
        val uris = extractUris(rawInput)
        return uris.count { uri ->
            try {
                parseOutbound(uri, "test", "", false)
                true
            } catch (_: Exception) {
                false
            }
        }
    }

    fun validateUri(rawUri: String): String? {
        val trimmed = rawUri.trim()
        if (trimmed.isEmpty()) {
            return "Введите ссылку(и) прокси (vless://, hysteria2://, tuic://, trojan://, ss://, socks5://, http://)"
        }
        val uris = extractUris(trimmed)
        if (uris.isEmpty()) {
            return "Не найдено ни одной поддерживаемой ссылки (vless://, hy2://, tuic://, trojan://, ss://, socks5://, http://)"
        }
        var lastError: String? = null
        var validCount = 0
        for (u in uris) {
            try {
                parseOutbound(u, "proxy", customSniOverride = "", enableTlsFragment = false)
                validCount++
            } catch (e: Exception) {
                lastError = e.message ?: "Некорректная ссылка прокси"
            }
        }
        return if (validCount > 0) null else (lastError ?: "Некорректная ссылка прокси")
    }

    fun buildConfigJson(
        rawUri: String,
        listenPort: Int = BypassConfig.LOCAL_SINGBOX_SOCKS_PORT,
        customSniOverride: String = "",
        enableTlsFragment: Boolean = true
    ): String {
        val candidates = extractUris(rawUri)
        require(candidates.isNotEmpty()) { "Не задано ни одного рабочего узла прокси" }

        val parsedNodes = mutableListOf<JSONObject>()
        var lastErr: Exception? = null
        for ((idx, uri) in candidates.withIndex()) {
            try {
                val tag = if (candidates.size == 1) "proxy" else "proxy-${idx + 1}"
                parsedNodes.add(parseOutbound(uri, tag, customSniOverride.trim(), enableTlsFragment))
            } catch (e: Exception) {
                lastErr = e
            }
        }
        if (parsedNodes.isEmpty()) {
            throw IllegalArgumentException(lastErr?.message ?: "Ни один узел из списка не прошёл проверку")
        }

        val root = JSONObject()
        root.put(
            "log",
            JSONObject()
                .put("level", "warn")
                .put("timestamp", false)
        )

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

        root.put(
            "inbounds",
            JSONArray().put(
                JSONObject()
                    .put("type", "socks")
                    .put("tag", "socks-in")
                    .put("listen", "127.0.0.1")
                    .put("listen_port", listenPort)
            )
        )

        val outbounds = JSONArray()
        if (parsedNodes.size >= 2) {
            val tags = JSONArray()
            for (node in parsedNodes) {
                tags.put(node.getString("tag"))
            }
            // Automatic failover & lowest-latency relay selection
            outbounds.put(
                JSONObject()
                    .put("type", "urltest")
                    .put("tag", "proxy")
                    .put("outbounds", tags)
                    .put("url", "https://www.gstatic.com/generate_204")
                    .put("interval", "3m")
                    .put("tolerance", 80)
                    .put("idle_timeout", "30m")
                    .put("interrupt_exist_connections", false)
            )
        }
        for (node in parsedNodes) outbounds.put(node)
        outbounds.put(
            JSONObject()
                .put("type", "direct")
                .put("tag", "direct")
        )
        root.put("outbounds", outbounds)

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

    private fun parseOutbound(
        raw: String,
        tag: String,
        customSniOverride: String,
        enableTlsFragment: Boolean
    ): JSONObject {
        val schemeEnd = raw.indexOf("://")
        require(schemeEnd > 0) { "Ссылка должна начинаться со схемы (vless://, hy2://, tuic://, trojan://, ss://, socks5://, http://)" }
        val scheme = raw.substring(0, schemeEnd).lowercase()
        return when (scheme) {
            "vless" -> parseVless(raw, tag, customSniOverride, enableTlsFragment)
            "trojan" -> parseTrojan(raw, tag, customSniOverride, enableTlsFragment)
            "ss" -> parseShadowsocks(raw, tag)
            "hysteria2", "hy2" -> parseHysteria2(raw, tag, customSniOverride)
            "tuic" -> parseTuic(raw, tag, customSniOverride)
            "socks5", "socks" -> parseSocks(raw, tag)
            "http", "https" -> parseHttp(raw, tag, isHttps = scheme == "https", customSniOverride, enableTlsFragment)
            else -> throw IllegalArgumentException("Неподдерживаемый протокол: $scheme://")
        }
    }

    private fun parseVless(raw: String, tag: String, sniOverride: String, enableTlsFragment: Boolean): JSONObject {
        val parsed = splitUri(raw)
        val uuid = percentDecode(parsed.userInfo)
        require(uuid.isNotBlank()) { "В ссылке vless:// отсутствует UUID" }
        val port = parsed.port ?: 443
        val q = parseQuery(parsed.query)

        val out = JSONObject()
            .put("type", "vless")
            .put("tag", tag)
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

    private fun parseTrojan(raw: String, tag: String, sniOverride: String, enableTlsFragment: Boolean): JSONObject {
        val parsed = splitUri(raw)
        val password = percentDecode(parsed.userInfo)
        require(password.isNotBlank()) { "В ссылке trojan:// отсутствует пароль" }
        val port = parsed.port ?: 443
        val q = parseQuery(parsed.query)

        val out = JSONObject()
            .put("type", "trojan")
            .put("tag", tag)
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

    private fun parseHysteria2(raw: String, tag: String, sniOverride: String): JSONObject {
        val parsed = splitUri(raw)
        val password = percentDecode(parsed.userInfo)
        require(password.isNotBlank()) { "В ссылке hysteria2:// отсутствует пароль" }
        val port = parsed.port ?: 443
        val q = parseQuery(parsed.query)

        val out = JSONObject()
            .put("type", "hysteria2")
            .put("tag", tag)
            .put("server", parsed.host)
            .put("server_port", port)
            .put("password", password)

        val mport = q["mport"]?.trim().orEmpty()
        if (mport.isNotEmpty()) {
            val ports = mport.split(',').mapNotNull { seg ->
                val clean = seg.trim().replace('-', ':')
                if (clean.contains(':')) clean else null
            }
            if (ports.isNotEmpty()) out.put("server_ports", JSONArray(ports))
        }

        val obfs = q["obfs"]?.trim().orEmpty()
        val obfsPass = q["obfs-password"]?.trim().orEmpty()
        if (obfs.equals("salamander", ignoreCase = true) && obfsPass.isNotEmpty()) {
            out.put(
                "obfs",
                JSONObject()
                    .put("type", "salamander")
                    .put("password", obfsPass)
            )
        }

        q["up"]?.toIntOrNull()?.takeIf { it > 0 }?.let { out.put("up_mbps", it) }
        q["down"]?.toIntOrNull()?.takeIf { it > 0 }?.let { out.put("down_mbps", it) }

        val sni = sniOverride.ifBlank { q["sni"] ?: q["peer"] ?: parsed.host }
        val tls = JSONObject()
            .put("enabled", true)
            .put("server_name", sni)
            .put("alpn", JSONArray(listOf("h3")))
        val insecure = q["insecure"] ?: q["allowInsecure"]
        if (insecure == "1" || insecure.equals("true", ignoreCase = true)) tls.put("insecure", true)
        out.put("tls", tls)
        return out
    }

    private fun parseTuic(raw: String, tag: String, sniOverride: String): JSONObject {
        val parsed = splitUri(raw)
        val colon = parsed.userInfo.indexOf(':')
        require(colon > 0 && colon < parsed.userInfo.lastIndex) { "В ссылке tuic:// требуется uuid:password" }
        val uuid = percentDecode(parsed.userInfo.substring(0, colon))
        val password = percentDecode(parsed.userInfo.substring(colon + 1))
        val port = parsed.port ?: 443
        val q = parseQuery(parsed.query)

        val out = JSONObject()
            .put("type", "tuic")
            .put("tag", tag)
            .put("server", parsed.host)
            .put("server_port", port)
            .put("uuid", uuid)
            .put("password", password)
            .put("congestion_control", q["congestion_control"] ?: q["cc"] ?: "bbr")
            .put("udp_relay_mode", q["udp_relay_mode"] ?: "native")

        val sni = sniOverride.ifBlank { q["sni"] ?: parsed.host }
        val alpn = q["alpn"]?.split(',')?.map { it.trim() }?.filter { it.isNotEmpty() }
            ?.takeIf { it.isNotEmpty() } ?: listOf("h3")
        val tls = JSONObject()
            .put("enabled", true)
            .put("server_name", sni)
            .put("alpn", JSONArray(alpn))
        val insecure = q["allow_insecure"] ?: q["allowInsecure"] ?: q["insecure"]
        if (insecure == "1" || insecure.equals("true", ignoreCase = true)) tls.put("insecure", true)
        out.put("tls", tls)
        return out
    }

    private fun parseShadowsocks(raw: String, tag: String): JSONObject {
        val noScheme = raw.substringAfter("://").substringBefore('#')
        val withoutQuery = noScheme.substringBefore('?')
        val working = if (withoutQuery.contains('@')) withoutQuery else decodeBase64Flexible(withoutQuery)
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
            .put("tag", tag)
            .put("server", host)
            .put("server_port", port)
            .put("method", method)
            .put("password", password)
    }

    private fun parseSocks(raw: String, tag: String): JSONObject {
        val parsed = splitUri(raw)
        val port = parsed.port ?: 1080
        val out = JSONObject()
            .put("type", "socks")
            .put("tag", tag)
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

    private fun parseHttp(
        raw: String,
        tag: String,
        isHttps: Boolean,
        sniOverride: String,
        enableTlsFragment: Boolean
    ): JSONObject {
        val parsed = splitUri(raw)
        val port = parsed.port ?: if (isHttps) 443 else 8080
        val q = parseQuery(parsed.query)
        val out = JSONObject()
            .put("type", "http")
            .put("tag", tag)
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
            else -> throw IllegalArgumentException("Неподдерживаемый транспорт в sing-box: $netType")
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
            out.write(ch.toString().toByteArray(Charsets.UTF_8))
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
