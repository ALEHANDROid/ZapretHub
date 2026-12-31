package io.github.alehandroid.zaprethub.core

import java.net.HttpURLConnection
import java.net.URL

/**
 * Safe HTTPS-only subscription fetcher for sing-box node lists (plain or Base64).
 * Zero telemetry, strict 1 MB cap, 10s timeout.
 */
object SubscriptionFetcher {

    data class FetchResult(
        val ok: Boolean,
        val nodes: List<String> = emptyList(),
        val message: String = ""
    )

    private const val MAX_BYTES = 1024 * 1024

    fun fetch(urlString: String): FetchResult {
        val trimmed = urlString.trim()
        if (!trimmed.startsWith("https://", ignoreCase = true)) {
            return FetchResult(ok = false, message = "URL подписки должен начинаться с https://")
        }
        var conn: HttpURLConnection? = null
        return try {
            val url = URL(trimmed)
            conn = (url.openConnection() as HttpURLConnection).apply {
                instanceFollowRedirects = true
                connectTimeout = 6000
                readTimeout = 10000
                setRequestProperty("User-Agent", "ZapretHub-Android/1.2.0")
            }
            if (conn.responseCode !in 200..299) {
                return FetchResult(ok = false, message = "Сервер подписки вернул HTTP ${conn.responseCode}")
            }
            val bytes = conn.inputStream.use { input ->
                val out = java.io.ByteArrayOutputStream()
                val buf = ByteArray(4096)
                while (out.size() < MAX_BYTES) {
                    val n = input.read(buf, 0, minOf(buf.size, MAX_BYTES - out.size()))
                    if (n <= 0) break
                    out.write(buf, 0, n)
                }
                out.toByteArray()
            }
            val text = String(bytes, Charsets.UTF_8)
            val uris = SingBoxConfigBuilder.extractUris(text)
            if (uris.isEmpty()) {
                FetchResult(ok = false, message = "В ответе подписки не найдено ссылок vless/hy2/tuic/trojan/ss")
            } else {
                FetchResult(ok = true, nodes = uris, message = "Загружено узлов: ${uris.size}")
            }
        } catch (e: Exception) {
            FetchResult(ok = false, message = "Ошибка загрузки подписки: ${e.message ?: "недоступна"}")
        } finally {
            conn?.disconnect()
        }
    }
}
