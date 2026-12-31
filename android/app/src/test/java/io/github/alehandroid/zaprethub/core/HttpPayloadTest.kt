package io.github.alehandroid.zaprethub.core

import java.io.ByteArrayInputStream
import java.net.ServerSocket
import java.net.InetAddress
import java.net.Socket
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import kotlin.test.assertEquals
import kotlin.test.assertNull
import kotlin.test.assertTrue
import org.junit.jupiter.api.Test

class HttpPayloadTest {
    private fun read(response: String, prefix: Boolean = false) =
        HttpPayload.read(ByteArrayInputStream(response.toByteArray()), 6, prefix)?.toString(Charsets.US_ASCII)

    @Test fun `range and chunked responses count only the body`() {
        assertEquals("abcdef", read("HTTP/1.1 206 Partial Content\r\nContent-Length: 6\r\n\r\nabcdef", true))
        assertEquals("abcdef", read("HTTP/1.0 200 OK\r\n\r\nabcdef"))
        assertEquals("abc", read("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\nabc"))
        val chunks = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n"
        assertEquals("abcdef", read(chunks + "2\r\nab\r\n4;x=1\r\ncdef\r\n0\r\n\r\n"))
        assertEquals("abcdef", read(chunks + "2\r\nab\r\n6\r\ncdefgh\r\n0\r\n\r\n", true))
        assertNull(read(chunks + "2\r\nabXX4\r\ncdef\r\n0\r\n\r\n"))
    }

    @Test fun `errors and incomplete data are not successful downloads`() {
        assertNull(read("HTTP/1.1 403 Forbidden\r\nContent-Length: 6\r\n\r\nabcdef", true))
        assertNull(read("HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nabc", true))
        assertNull(read("HTTP/1.1 200 OK\r\nContent-Length: 9999999999\r\n\r\nabcdef"))
        assertNull(read("HTTP/1.1 200 OK\r\nContent-Length: -1\r\n\r\nabcdef", true))
        assertNull(read("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n6\r\nabc"))
        assertNull(read("HTTP/1.1 200 OK\r\n\r\nabcdefg"))
        assertEquals(MediaProbe.Result.TRANSFER, MediaProbe.validate(ByteArray(32000)))
        assertEquals(MediaProbe.Result.CONTENT, MediaProbe.validate(ByteArray(65536)))
    }

    @Test fun `fragmented SOCKS response cannot shift the first media bytes`() {
        val loopback = InetAddress.getByName("127.0.0.1")
        val worker = Executors.newSingleThreadExecutor()
        try {
            ServerSocket(0, 1, loopback).use { server ->
                val mock = worker.submit {
                    server.accept().use { conn ->
                        conn.soTimeout = 2000
                        val input = conn.getInputStream()
                        val output = conn.getOutputStream()
                        assertEquals(3, input.readNBytes(3).size)
                        output.write(byteArrayOf(5, 0))
                        assertEquals(10, input.readNBytes(10).size)
                        output.write(byteArrayOf(5, 0, 0, 4))
                        repeat(18) { output.write(it) }
                        output.write(123)
                    }
                }
                Socket().use { client ->
                    client.soTimeout = 2000
                    assertTrue(client.connectViaLocalSocks(server.localPort, "192.0.2.1", 443))
                    assertEquals(123, client.getInputStream().read())
                }
                mock.get(3, TimeUnit.SECONDS)
            }
        } finally { worker.shutdownNow() }
    }
}
