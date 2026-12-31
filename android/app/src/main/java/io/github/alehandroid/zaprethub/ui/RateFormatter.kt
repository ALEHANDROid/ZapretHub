package io.github.alehandroid.zaprethub.ui

import java.util.Locale

internal fun formatRate(delta: Long, elapsedMs: Long): String {
    if (delta < 0 || elapsedMs <= 0) return "—"
    val kib = delta.toDouble() * 1000 / elapsedMs / 1024
    return when {
        kib >= 1024 -> String.format(Locale.forLanguageTag("ru"), "%.1f МБ/с", kib / 1024)
        kib < 1 && delta > 0 -> "< 1 КБ/с"
        else -> "${kib.toLong()} КБ/с"
    }
}
