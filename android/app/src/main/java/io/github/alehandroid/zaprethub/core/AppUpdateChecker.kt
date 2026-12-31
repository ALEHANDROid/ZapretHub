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
                val ver = releaseVersion(obj) ?: continue
                if (isNewer(currentVersion, ver)) {
                    return AndroidReleaseCheck(
                        latestTag = tag,
                        htmlUrl = obj.optString("html_url", ""),
                        hasUpdate = true
                    )
                }
            }
            AndroidReleaseCheck(latestTag = "v$currentVersion", hasUpdate = false)
        } catch (e: Exception) {
            AndroidReleaseCheck(error = e.message ?: "Ошибка проверки")
        } finally {
            conn?.disconnect()
        }
    }

    internal fun releaseVersion(release: JSONObject): String? {
        val tag = release.optString("tag_name").lowercase()
        val match = Regex("""(?:android-)?v(\d+\.\d+\.\d+)""").matchEntire(tag) ?: return null
        val assets = release.optJSONArray("assets") ?: return null
        if ((0 until assets.length()).none {
                assets.optJSONObject(it)?.optString("name") == "ZapretHub-Android.apk"
            }) return null
        return match.groupValues[1]
    }

    private fun isNewer(localVer: String, remoteVer: String): Boolean {
        val l = localVer.split(".").map { it.toIntOrNull() ?: 0 }
        val r = remoteVer.split(".").map { it.toIntOrNull() ?: 0 }
        val max = maxOf(l.size, r.size)
        for (i in 0 until max) {
            val lv = l.getOrElse(i) { 0 }
            val rv = r.getOrElse(i) { 0 }
            if (rv != lv) return rv > lv
        }
        return false
    }
}
