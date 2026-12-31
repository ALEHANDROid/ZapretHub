package io.github.alehandroid.zaprethub.core

import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL

data class AndroidReleaseCheck(
    val latestTag: String = "",
    val htmlUrl: String = "",
    val hasUpdate: Boolean = false,
    val error: String = ""
)

object AppUpdateChecker {
    private const val API_URL = "https://api.github.com/repos/ALEHANDROid/ZapretHub/releases?per_page=10"

    fun check(currentVersion: String): AndroidReleaseCheck {
        var conn: HttpURLConnection? = null
        return try {
            val url = URL(API_URL)
            conn = (url.openConnection() as HttpURLConnection).apply {
                instanceFollowRedirects = true
                connectTimeout = 5000
                readTimeout = 7000
                setRequestProperty("Accept", "application/vnd.github+json")
                setRequestProperty("User-Agent", "ZapretHub-Android/$currentVersion")
            }
            if (conn.responseCode != 200) {
                return AndroidReleaseCheck(error = "HTTP ${conn.responseCode}")
            }
            val body = conn.inputStream.bufferedReader(Charsets.UTF_8).use { it.readText() }
            val arr = org.json.JSONArray(body)
            for (i in 0 until arr.length()) {
                val obj: JSONObject = arr.getJSONObject(i)
                val tag = obj.optString("tag_name", "")
                if (obj.optBoolean("draft") || obj.optBoolean("prerelease")) continue
                if (tag.startsWith("android-v", ignoreCase = true)) {
                    val ver = tag.drop("android-v".length)
                    return AndroidReleaseCheck(
                        latestTag = tag,
                        htmlUrl = obj.optString("html_url", ""),
                        hasUpdate = isNewer(currentVersion, ver)
                    )
                }
            }
            AndroidReleaseCheck(latestTag = "android-v$currentVersion", hasUpdate = false)
        } catch (e: Exception) {
            AndroidReleaseCheck(error = e.message ?: "Ошибка проверки")
        } finally {
            conn?.disconnect()
        }
    }

    // GitHub stable channel only. A matching stable version supersedes its preview.
    internal fun isNewer(localVer: String, remoteVer: String): Boolean {
        fun components(version: String): List<Int>? {
            val parts = version.split(".")
            if (parts.size != 3) return null
            return parts.map { part ->
                if (part.any { !it.isDigit() }) return null
                part.toIntOrNull() ?: return null
            }
        }
        val local = components(localVer.substringBefore("-")) ?: return false
        val remote = components(remoteVer) ?: return false
        for (i in local.indices) {
            if (remote[i] != local[i]) return remote[i] > local[i]
        }
        return "-" in localVer
    }
}
