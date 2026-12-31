package io.github.alehandroid.zaprethub.core

import java.io.ByteArrayOutputStream
import java.io.InputStream

/** Bounded HTTP/1.x body reader shared by DNS and download checks. No headers count as payload. */
internal object HttpPayload {
    fun read(source: InputStream, limit: Int, prefix: Boolean = false): ByteArray? {
        val input = source.buffered()
        val status = line(input, 1024)?.split(' ', limit = 3) ?: return null
        if (!status[0].startsWith("HTTP/1.")) return null
        if (status.getOrNull(1) != "200" && !(prefix && status.getOrNull(1) == "206")) return null

        var remaining = 16 * 1024
        var length: Long? = null
        var chunked = false
        while (true) {
            val header = line(input, remaining) ?: return null
            if (header.isEmpty()) break
            remaining -= header.length + 2
            val value = header.substringAfter(':', "").trim()
            when (header.substringBefore(':').lowercase()) {
                "content-length" -> length = value.toLongOrNull()?.takeIf { it >= 0 } ?: return null
                "transfer-encoding" -> chunked = value.equals("chunked", ignoreCase = true)
            }
        }

        val out = ByteArrayOutputStream(minOf(limit, 4096))
        val buffer = ByteArray(4096)
        do {
            val size = if (chunked) {
                val count = line(input, 128)?.substringBefore(';')?.trim()?.toLongOrNull(16) ?: return null
                if (count < 0) return null
                if (count == 0L) break
                count
            } else length
            if (!prefix && size != null && size > limit - out.size()) return null
            var left = size ?: Long.MAX_VALUE
            while (left > 0) {
                val room = limit - out.size()
                if (room == 0) {
                    if (prefix || (size == null && input.read() == -1)) return out.toByteArray()
                    return null
                }
                val n = input.read(buffer, 0, minOf(room, buffer.size, left.coerceAtMost(Int.MAX_VALUE.toLong()).toInt()))
                if (n < 0) return if (size == null) out.toByteArray() else null
                out.write(buffer, 0, n)
                left -= n
            }
            if (prefix && out.size() == limit) break
            if (chunked && (input.read() != '\r'.code || input.read() != '\n'.code)) return null
        } while (chunked)
        return out.toByteArray()
    }

    private fun line(input: InputStream, limit: Int): String? {
        val result = StringBuilder()
        while (result.length < limit) {
            val b = input.read()
            if (b < 0) return null
            if (b == '\n'.code) return result.toString().removeSuffix("\r")
            result.append(b.toChar())
        }
        return null
    }
}
