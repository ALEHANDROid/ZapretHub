package io.github.alehandroid.zaprethub.core

import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.net.InetSocketAddress
import java.net.Socket

/** Connect a diagnostic or DNS socket through a local engine. The caller owns the socket. */
internal fun Socket.connectViaLocalSocks(
    socksPort: Int,
    target: String,
    port: Int,
    timeoutMs: Int = 2000
): Boolean {
    connect(InetSocketAddress("127.0.0.1", socksPort), timeoutMs)
    val input = DataInputStream(getInputStream())
    val output = getOutputStream()
    output.write(byteArrayOf(5, 1, 0))
    if (input.readUnsignedShort() != 0x0500) return false

    val request = ByteArrayOutputStream()
    request.write(byteArrayOf(5, 1, 0))
    val ipv4 = target.split('.')
    if (ipv4.size == 4 && ipv4.all { it.toIntOrNull() in 0..255 }) {
        request.write(1)
        ipv4.forEach { request.write(it.toInt()) }
    } else {
        val name = target.toByteArray(Charsets.US_ASCII)
        if (name.size !in 1..255) return false
        request.write(3)
        request.write(name.size)
        request.write(name)
    }
    request.write(port ushr 8)
    request.write(port)
    output.write(request.toByteArray())
    if (input.readUnsignedShort() != 0x0500 || input.readUnsignedByte() != 0) return false
    val size = when (input.readUnsignedByte()) {
        1 -> 4
        3 -> input.readUnsignedByte()
        4 -> 16
        else -> return false
    }
    input.readFully(ByteArray(size + 2))
    return true
}
