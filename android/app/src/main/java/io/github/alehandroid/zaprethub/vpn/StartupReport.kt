package io.github.alehandroid.zaprethub.vpn

import android.content.Context
import android.os.Build
import io.github.alehandroid.zaprethub.BuildConfig

internal class StartupReport(context: Context) {
    private val store = context.getSharedPreferences("vpn_events", Context.MODE_PRIVATE)

    fun record(stage: String, error: Throwable? = null) = synchronized(store) {
        val entry = stage + (error?.let { " / " + it.javaClass.simpleName } ?: "")
        val events = (store.getString("events", "").orEmpty().lines().filter { it.isNotBlank() } + entry).takeLast(14)
        store.edit().putString("events", events.joinToString("\n")).apply()
    }

    fun export() = "ZapretHub ${BuildConfig.VERSION_NAME} • API ${Build.VERSION.SDK_INT} • " +
        Build.SUPPORTED_ABIS.firstOrNull() + "\n" + store.getString("events", "Нет событий")
}
