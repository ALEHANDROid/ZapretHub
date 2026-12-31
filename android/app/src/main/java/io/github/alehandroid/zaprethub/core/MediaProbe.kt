package io.github.alehandroid.zaprethub.core

import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.Socket
import java.security.MessageDigest
import javax.net.ssl.SNIHostName
import javax.net.ssl.SSLSocket
import javax.net.ssl.SSLSocketFactory

/** User-initiated test. Fetch only a fixed prefix of a public ZapretHub screenshot via the active mux. */
internal object MediaProbe {
    private const val HOST = "raw.githubusercontent.com"
    private const val PATH = "/ALEHANDROid/ZapretHub/v1.7.2/docs/images/02-overview.png"
    private const val SIZE = 65536
    private const val DIGEST = "8d17e7dd61162f6556f3428f6362ce64663a7e2b03e1be021e7b060132688945"

    enum class Result(val label: String) {
        OK("Фрагмент 64 КБ получен и проверен"),
        DNS("DNS не вернул адрес сервера загрузки"),
        CONNECT("Сервер загрузки недоступен"),
        TLS("Не удалось установить HTTPS-соединение"),
        TRANSFER("Загрузка прервалась или сервер вернул ошибку"),
        CONTENT("Полученные данные не совпадают с образцом")
    }

    fun run(resolver: SmartDohResolver): Result {
        val ip = runCatching { resolveThroughVpn(resolver) }.getOrNull() ?: return Result.DNS
        var stage = Result.CONNECT
        try {
            Socket().use { socket ->
                socket.soTimeout = 6500
                if (!socket.connectViaLocalSocks(BypassConfig.LOCAL_SOCKS_MUX_PORT, ip, 443)) return stage
                stage = Result.TLS
                val factory = SSLSocketFactory.getDefault() as SSLSocketFactory
                (factory.createSocket(socket, HOST, 443, true) as SSLSocket).use { tls ->
                    tls.soTimeout = 6500
                    tls.sslParameters = tls.sslParameters.apply {
                        serverNames = listOf(SNIHostName(HOST))
                        endpointIdentificationAlgorithm = "HTTPS"
                    }
                    tls.startHandshake()
                    stage = Result.TRANSFER
                    val request = "GET $PATH HTTP/1.1\r\nHost: $HOST\r\nRange: bytes=0-${SIZE - 1}\r\n" +
                        "Accept-Encoding: identity\r\nConnection: close\r\n\r\n"
                    tls.outputStream.write(request.toByteArray(Charsets.US_ASCII))
                    tls.outputStream.flush()
                    val data = HttpPayload.read(tls.inputStream, SIZE, prefix = true) ?: return stage
                    return validate(data)
                }
            }
        } catch (_: Exception) {
            return stage
        }
    }

    internal fun validate(data: ByteArray): Result {
        if (data.size != SIZE) return Result.TRANSFER
        val digest = MessageDigest.getInstance("SHA-256").digest(data).joinToString("") { "%02x".format(it) }
        return if (digest == DIGEST) Result.OK else Result.CONTENT
    }

    private fun resolveThroughVpn(resolver: SmartDohResolver): String? {
        val query = resolver.buildIpv4Query(HOST)
        val tx = ((query[0].toInt() and 255) shl 8) or (query[1].toInt() and 255)
        Socket().use { socket ->
            socket.soTimeout = 8000
            if (!socket.connectViaLocalSocks(BypassConfig.LOCAL_SOCKS_MUX_PORT, BypassConfig.TUN_DNS_IPV4, 53))
                return null
            val output = DataOutputStream(socket.getOutputStream())
            output.writeShort(query.size)
            output.write(query)
            val input = DataInputStream(socket.getInputStream())
            val size = input.readUnsignedShort()
            if (size !in 12..8192) return null
            val response = ByteArray(size)
            input.readFully(response)
            return resolver.parseIpv4Answers(response, tx).firstOrNull()
        }
    }
}
