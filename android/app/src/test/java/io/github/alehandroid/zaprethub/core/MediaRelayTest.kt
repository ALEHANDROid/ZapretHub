package io.github.alehandroid.zaprethub.core

import java.io.DataInputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketTimeoutException
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import kotlin.test.assertContentEquals
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith
import kotlin.test.assertTrue
import org.junit.jupiter.api.Test

class MediaRelayTest {
    private val loopback = InetAddress.getByName("127.0.0.1")
    private val dns = SmartDohResolver({ false }, { false }, { SmartDnsScope.GAMES_ONLY }, { DohProvider.CLOUDFLARE })

    private fun mux(upstream: Int = 0, allowDirect: Boolean = true) = LocalSocksDnsMux(
        0, upstream, upstream, dns, { allowDirect }, { allowDirect }
    ).apply { start() }

    private fun request(socket: Socket, cmd: Int, port: Int, expected: Int = 0): Int {
        socket.soTimeout = 5000
        val input = DataInputStream(socket.getInputStream())
        val output = socket.getOutputStream()
        output.write(byteArrayOf(5, 1, 0))
        assertEquals(0x0500, input.readUnsignedShort())
        output.write(byteArrayOf(5, cmd.toByte(), 0, 1, 127, 0, 0, 1, (port ushr 8).toByte(), port.toByte()))
        assertEquals(5, input.readUnsignedByte())
        assertEquals(expected, input.readUnsignedByte())
        assertEquals(1, input.readUnsignedShort())
        input.readInt()
        return input.readUnsignedShort()
    }

    @Test fun `parallel range requests return every byte after the client half closes`() {
        val origin = mux()
        val tunnel = mux(origin.boundPort, allowDirect = false)
        val workers = Executors.newFixedThreadPool(12)
        val media = ByteArray(4 * 1024 * 1024 + 37) { ((it / 1024) xor it).toByte() }
        val ranges = listOf(0..4095, 4096..65535, 65536..1048575, 1048576..2097151,
            2097152..3145727, 3145728..media.lastIndex)
        try {
            ServerSocket(0, 16, loopback).use { server ->
                server.soTimeout = 5000
                val replies = ranges.map {
                    workers.submit {
                        server.accept().use { socket ->
                            socket.soTimeout = 5000
                            val query = socket.getInputStream().readBytes().toString(Charsets.US_ASCII)
                            val range = query.substringAfter("Range: bytes=").substringBefore("\r\n")
                            val (from, to) = range.split("-").map { it.toInt() }
                            val out = socket.getOutputStream()
                            out.write(("HTTP/1.1 206 Partial Content\r\nContent-Range: bytes $range/${media.size}\r\n" +
                                "Content-Length: ${to - from + 1}\r\n\r\n").toByteArray())
                            for (i in from..to step 12289) out.write(media, i, minOf(12289, to - i + 1))
                        }
                    }
                }
                val downloads = ranges.mapIndexed { i, range ->
                    workers.submit<ByteArray> {
                        val via = if (i % 2 == 0) tunnel else origin
                        Socket(loopback, via.boundPort).use { client ->
                            request(client, 1, server.localPort)
                            client.getOutputStream().write(("GET /media HTTP/1.1\r\nHost: localhost\r\n" +
                                "Range: bytes=${range.first}-${range.last}\r\n\r\n").toByteArray())
                            client.shutdownOutput()
                            val input = client.getInputStream()
                            val expected = "HTTP/1.1 206 Partial Content\r\n" +
                                "Content-Range: bytes ${range.first}-${range.last}/${media.size}\r\n" +
                                "Content-Length: ${range.last - range.first + 1}\r\n\r\n"
                            assertContentEquals(expected.toByteArray(), input.readNBytes(expected.length))
                            input.readBytes()
                        }
                    }
                }
                downloads.forEachIndexed { index, future ->
                    assertContentEquals(media.sliceArray(ranges[index]), future.get(10, TimeUnit.SECONDS))
                }
                replies.forEach { it.get(3, TimeUnit.SECONDS) }
            }
        } finally {
            tunnel.stop()
            origin.stop()
            workers.shutdownNow()
        }
    }

    @Test fun `client FIN does not discard a delayed response from an engine that closes both directions`() {
        val payload = ByteArray(256 * 1024) { (it * 17).toByte() }
        val worker = Executors.newSingleThreadExecutor()
        try {
            ServerSocket(0, 1, loopback).use { engine ->
                val relay = LocalSocksDnsMux(0, engine.localPort, 0, dns, { false }, { false },
                    upstreamClosesOnFin = true)
                try {
                    relay.start()
                    val mock = worker.submit {
                        engine.accept().use { socket ->
                            val input = DataInputStream(socket.getInputStream())
                            val output = socket.getOutputStream()
                            socket.soTimeout = 3000
                            input.readFully(ByteArray(3))
                            output.write(byteArrayOf(5, 0))
                            input.readFully(ByteArray(10))
                            output.write(byteArrayOf(5, 0, 0, 1, 0, 0, 0, 0, 0, 0))
                            assertEquals(42, input.readUnsignedByte())
                            socket.soTimeout = 200
                            // Receiving FIN here would make the native engine drop the response.
                            assertFailsWith<SocketTimeoutException> { input.read() }
                            output.write(payload)
                        }
                    }
                    Socket(loopback, relay.boundPort).use { client ->
                        request(client, 1, 443)
                        client.getOutputStream().write(42)
                        client.shutdownOutput()
                        assertContentEquals(payload, client.getInputStream().readBytes())
                    }
                    mock.get(3, TimeUnit.SECONDS)
                } finally { relay.stop() }
            }
        } finally { worker.shutdownNow() }
    }

    @Test fun `UDP carries complete datagrams through direct and upstream routes`() {
        val origin = mux()
        val tunnel = mux(origin.boundPort, allowDirect = false)
        try {
            for (via in listOf(origin, tunnel)) {
                DatagramSocket(0, loopback).use { echo ->
                    echo.soTimeout = 3500
                    Socket(loopback, via.boundPort).use { control ->
                        val port = request(control, 3, 0)
                        DatagramSocket(0, loopback).use { app ->
                            app.soTimeout = 3500
                            val header = byteArrayOf(0, 0, 0, 1, 127, 0, 0, 1,
                                (echo.localPort ushr 8).toByte(), echo.localPort.toByte())
                            for (size in listOf(1280, 1, 1400, 8192, 128)) {
                                val payload = ByteArray(size) { it.toByte() }
                                val frame = header + payload
                                app.send(DatagramPacket(frame, frame.size, loopback, port))
                                val pkt = DatagramPacket(ByteArray(9000), 9000)
                                echo.receive(pkt)
                                assertContentEquals(payload, pkt.data.copyOf(pkt.length))
                                echo.send(pkt)
                                val result = DatagramPacket(ByteArray(9000), 9000)
                                app.receive(result)
                                assertContentEquals(frame, result.data.copyOf(result.length))
                            }
                        }
                    }
                }
            }
        } finally {
            tunnel.stop()
            origin.stop()
        }
    }

    @Test fun `DNS works without an upstream UDP association or direct UDP access`() {
        val direct = AtomicInteger()
        ServerSocket(0, 2, loopback).use { unavailable ->
            unavailable.soTimeout = 300
            val mux = LocalSocksDnsMux(0, 0, unavailable.localPort, dns, { false }, { direct.incrementAndGet(); false })
            try {
                mux.start()
                Socket(loopback, mux.boundPort).use { control ->
                    val port = request(control, 3, 0)
                    DatagramSocket(0, loopback).use { app ->
                        app.soTimeout = 2000
                        val header = byteArrayOf(0, 0, 0, 1, 127, 0, 0, 1, 0, 53)
                        val query = dns.buildIpv4Query("cdn.example.org").apply { this[size - 3] = 28 }
                        val frame = header + query
                        app.send(DatagramPacket(frame, frame.size, loopback, port))
                        val response = DatagramPacket(ByteArray(512), 512)
                        app.receive(response)
                        assertTrue(response.length == frame.size)
                        assertContentEquals(header + dns.resolveRawQuery(query), response.data.copyOf(response.length))
                        assertFailsWith<SocketTimeoutException> { unavailable.accept().close() }
                        assertEquals(0, direct.get())
                    }
                }
            } finally { mux.stop() }
        }
    }

    @Test fun `failed socket protection rejects direct TCP`() {
        val mux = mux(allowDirect = false)
        try {
            ServerSocket(0, 1, loopback).use { origin ->
                origin.soTimeout = 250
                Socket(loopback, mux.boundPort).use { request(it, 1, origin.localPort, expected = 5) }
                assertFailsWith<SocketTimeoutException> { origin.accept().close() }
            }
        } finally { mux.stop() }
    }
}
