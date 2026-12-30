package io.github.alehandroid.zaprethub.core

import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketAddress
import java.util.Collections
import java.util.concurrent.Executors
import java.util.concurrent.Semaphore
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

/**
 * Local loopback SOCKS5 frontend sitting between hev-socks5-tunnel (127.0.0.1:10808) and
 * the active upstream engine:
 * - tcpUpstreamPort == 0   -> direct VpnService.protect() TCP (SmartDNS-only mode)
 * - tcpUpstreamPort == 10809 -> ciadpi (ByeDPI DPI desync)
 * - tcpUpstreamPort == 10810 -> usque (Cloudflare WARP MASQUE HTTP/2)
 * - tcpUpstreamPort == 10811 -> sing-box (VLESS/Reality/WS/gRPC/Trojan/SS/SOCKS5/HTTP)
 *
 * - udpUpstreamPort == 0   -> direct VpnService.protect() UDP (lowest gaming ping)
 * - udpUpstreamPort > 0    -> SOCKS5 UDP ASSOCIATE relayed through usque or sing-box
 *                             (falls back cleanly to direct protected UDP if upstream rejects UDP)
 *
 * UDP port 53 DNS packets are ALWAYS intercepted and resolved via SmartDohResolver.
 */
class LocalSocksDnsMux(
    private val listenPort: Int,
    private val tcpUpstreamPort: Int,
    private val udpUpstreamPort: Int,
    private val dohResolver: SmartDohResolver,
    private val protectTcp: (Socket) -> Boolean,
    private val protectUdp: (DatagramSocket) -> Boolean
) {
    private val running = AtomicBoolean(false)
    private val executor = Executors.newCachedThreadPool()
    private val dnsExecutor = Executors.newFixedThreadPool(8)
    private val connPermits = Semaphore(MAX_CONCURRENT_CLIENTS)
    private val activeSockets: MutableSet<Socket> = Collections.synchronizedSet(HashSet())
    private val activeUdpSockets: MutableSet<DatagramSocket> = Collections.synchronizedSet(HashSet())
    private var serverSocket: ServerSocket? = null

    @Volatile
    var lastDnsQueries: Long = 0
        private set

    fun start() {
        if (!running.compareAndSet(false, true)) return
        val ss = ServerSocket()
        ss.reuseAddress = true
        ss.bind(InetSocketAddress(InetAddress.getLoopbackAddress(), listenPort), 128)
        serverSocket = ss

        executor.execute {
            while (running.get()) {
                val client = try {
                    ss.accept()
                } catch (_: IOException) {
                    break
                }
                if (!connPermits.tryAcquire()) {
                    try { client.close() } catch (_: Exception) {}
                    continue
                }
                activeSockets.add(client)
                executor.execute {
                    try {
                        handleClient(client)
                    } catch (_: Exception) {
                    } finally {
                        activeSockets.remove(client)
                        try { client.close() } catch (_: Exception) {}
                        connPermits.release()
                    }
                }
            }
        }
    }

    fun stop() {
        if (!running.compareAndSet(true, false)) return
        try { serverSocket?.close() } catch (_: Exception) {}
        serverSocket = null
        synchronized(activeSockets) {
            for (s in activeSockets.toList()) {
                try { s.close() } catch (_: Exception) {}
            }
            activeSockets.clear()
        }
        synchronized(activeUdpSockets) {
            for (ds in activeUdpSockets.toList()) {
                try { ds.close() } catch (_: Exception) {}
            }
            activeUdpSockets.clear()
        }
        executor.shutdownNow()
        dnsExecutor.shutdownNow()
    }

    private fun handleClient(client: Socket) {
        client.tcpNoDelay = true
        client.soTimeout = 15000
        val input = DataInputStream(client.getInputStream())
        val output = client.getOutputStream()

        // 1. SOCKS5 greeting
        val ver = input.readUnsignedByte()
        if (ver != 0x05) return
        val nMethods = input.readUnsignedByte()
        val methods = ByteArray(nMethods)
        input.readFully(methods)
        if (!methods.contains(0x00)) {
            output.write(byteArrayOf(0x05, 0xFF.toByte()))
            output.flush()
            return
        }
        output.write(byteArrayOf(0x05, 0x00))
        output.flush()

        // 2. Request
        val rVer = input.readUnsignedByte()
        val cmd = input.readUnsignedByte()
        input.readUnsignedByte() // RSV
        val atyp = input.readUnsignedByte()
        if (rVer != 0x05) return

        val addr = readSocksAddr(input, atyp) ?: return
        val port = input.readUnsignedShort()

        when (cmd) {
            0x01 -> handleTcpConnect(client, input, output, addr, port)
            0x03 -> handleUdpAssociate(client, input, output)
            else -> {
                output.write(byteArrayOf(0x05, 0x07, 0x00, 0x01, 0, 0, 0, 0, 0, 0))
                output.flush()
            }
        }
    }

    private fun handleTcpConnect(
        client: Socket,
        clientIn: InputStream,
        clientOut: OutputStream,
        target: SocksAddr,
        port: Int
    ) {
        val upstream = Socket()
        activeSockets.add(upstream)
        try {
            upstream.tcpNoDelay = true
            upstream.soTimeout = 15000
            if (tcpUpstreamPort > 0) {
                // Route TCP through local SOCKS5 upstream (ciadpi / usque / sing-box)
                upstream.connect(InetSocketAddress(InetAddress.getLoopbackAddress(), tcpUpstreamPort), 6000)
                val upIn = DataInputStream(upstream.getInputStream())
                val upOut = upstream.getOutputStream()

                upOut.write(byteArrayOf(0x05, 0x01, 0x00))
                upOut.flush()
                val gVer = upIn.readUnsignedByte()
                val gMethod = upIn.readUnsignedByte()
                if (gVer != 0x05 || gMethod != 0x00) {
                    sendConnectError(clientOut)
                    return
                }

                val req = ByteArrayOutputStream(6 + target.rawBytes.size)
                req.write(0x05)
                req.write(0x01)
                req.write(0x00)
                req.write(target.atyp)
                req.write(target.rawBytes)
                req.write((port ushr 8) and 0xFF)
                req.write(port and 0xFF)
                upOut.write(req.toByteArray())
                upOut.flush()

                val rVer = upIn.readUnsignedByte()
                val rep = upIn.readUnsignedByte()
                upIn.readUnsignedByte() // RSV
                val bAtyp = upIn.readUnsignedByte()
                val bAddr = readSocksAddr(upIn, bAtyp)
                val bPort = upIn.readUnsignedShort()
                if (rVer != 0x05 || bAddr == null) {
                    sendConnectError(clientOut)
                    return
                }

                val reply = ByteArrayOutputStream(6 + bAddr.rawBytes.size)
                reply.write(0x05)
                reply.write(rep)
                reply.write(0x00)
                reply.write(bAddr.atyp)
                reply.write(bAddr.rawBytes)
                reply.write((bPort ushr 8) and 0xFF)
                reply.write(bPort and 0xFF)
                clientOut.write(reply.toByteArray())
                clientOut.flush()
                if (rep != 0x00) return
            } else {
                // Direct protected TCP socket (SmartDNS-only mode — zero DPI/tunnel overhead)
                protectTcp(upstream)
                val dst = InetAddress.getByName(target.hostString)
                upstream.connect(InetSocketAddress(dst, port), 8000)
                clientOut.write(byteArrayOf(0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0))
                clientOut.flush()
            }

            client.soTimeout = 0
            upstream.soTimeout = 0

            val upToClient = executor.submit {
                relayStream(upstream.getInputStream(), clientOut)
                try { client.shutdownOutput() } catch (_: Exception) {}
            }
            relayStream(clientIn, upstream.getOutputStream())
            try { upstream.shutdownOutput() } catch (_: Exception) {}
            try { upToClient.get() } catch (_: Exception) {}
        } catch (_: Exception) {
            try { sendConnectError(clientOut) } catch (_: Exception) {}
        } finally {
            activeSockets.remove(upstream)
            try { upstream.close() } catch (_: Exception) {}
        }
    }

    private fun openUpstreamUdpAssociate(port: Int): Pair<Socket, InetSocketAddress>? {
        val ctrl = Socket()
        return try {
            ctrl.tcpNoDelay = true
            ctrl.soTimeout = 6000
            ctrl.connect(InetSocketAddress(InetAddress.getLoopbackAddress(), port), 5000)
            val input = DataInputStream(ctrl.getInputStream())
            val output = ctrl.getOutputStream()

            output.write(byteArrayOf(0x05, 0x01, 0x00))
            output.flush()
            if (input.readUnsignedByte() != 0x05 || input.readUnsignedByte() != 0x00) {
                ctrl.close()
                return null
            }

            output.write(byteArrayOf(0x05, 0x03, 0x00, 0x01, 0, 0, 0, 0, 0, 0))
            output.flush()
            val ver = input.readUnsignedByte()
            val rep = input.readUnsignedByte()
            input.readUnsignedByte() // RSV
            val atyp = input.readUnsignedByte()
            val bAddr = readSocksAddr(input, atyp)
            val bPort = input.readUnsignedShort()
            if (ver != 0x05 || rep != 0x00 || bAddr == null || bPort <= 0) {
                ctrl.close()
                return null
            }

            ctrl.soTimeout = 0
            val relayHost = when (bAddr.hostString) {
                "0.0.0.0", "::", "0:0:0:0:0:0:0:0" -> "127.0.0.1"
                else -> bAddr.hostString
            }
            ctrl to InetSocketAddress(InetAddress.getByName(relayHost), bPort)
        } catch (_: Exception) {
            try { ctrl.close() } catch (_: Exception) {}
            null
        }
    }

    private fun handleUdpAssociate(client: Socket, clientIn: InputStream, clientOut: OutputStream) {
        val relaySocket = DatagramSocket(0, InetAddress.getLoopbackAddress())
        var upCtrl: Socket? = null
        var upstreamUdpTarget: InetSocketAddress? = null

        val outboundSocket = if (udpUpstreamPort > 0) {
            val assoc = openUpstreamUdpAssociate(udpUpstreamPort)
            if (assoc != null) {
                upCtrl = assoc.first
                upstreamUdpTarget = assoc.second
                activeSockets.add(upCtrl)
                DatagramSocket()
            } else {
                // Upstream rejected UDP Associate (e.g. HTTP proxy outbound) -> direct protected fallback
                DatagramSocket().also { protectUdp(it) }
            }
        } else {
            DatagramSocket().also { protectUdp(it) }
        }

        activeUdpSockets.add(relaySocket)
        activeUdpSockets.add(outboundSocket)

        val relayPort = relaySocket.localPort
        val reply = byteArrayOf(
            0x05, 0x00, 0x00, 0x01,
            127, 0, 0, 1,
            ((relayPort ushr 8) and 0xFF).toByte(),
            (relayPort and 0xFF).toByte()
        )
        clientOut.write(reply)
        clientOut.flush()

        val alive = AtomicBoolean(true)
        val lastClientAddr = AtomicReference<SocketAddress?>(null)
        val upTarget = upstreamUdpTarget

        val inboundTask = executor.submit {
            val buf = ByteArray(65535)
            while (running.get() && alive.get()) {
                val pkt = DatagramPacket(buf, buf.size)
                try {
                    relaySocket.receive(pkt)
                } catch (_: IOException) {
                    break
                }
                lastClientAddr.set(pkt.socketAddress)
                val parsed = parseUdpHeader(pkt.data, pkt.offset, pkt.length) ?: continue
                if (parsed.frag != 0) continue

                if (parsed.dstPort == 53) {
                    // Intercept DNS -> SmartDohResolver (tunneled over SOCKS5 when anti-whitelist tunnel active!)
                    lastDnsQueries++
                    val clientSockAddr = pkt.socketAddress
                    val headerPrefix = parsed.headerCopy
                    val payload = parsed.payload
                    dnsExecutor.execute {
                        try {
                            val dnsResp = dohResolver.resolveRawQuery(payload)
                            val outBytes = ByteArray(headerPrefix.size + dnsResp.size)
                            System.arraycopy(headerPrefix, 0, outBytes, 0, headerPrefix.size)
                            System.arraycopy(dnsResp, 0, outBytes, headerPrefix.size, dnsResp.size)
                            synchronized(relaySocket) {
                                if (!relaySocket.isClosed) {
                                    relaySocket.send(DatagramPacket(outBytes, outBytes.size, clientSockAddr))
                                }
                            }
                        } catch (_: Exception) {}
                    }
                } else if (upTarget != null) {
                    // Full-tunnel UDP relay through usque / sing-box SOCKS5 UDP Associate (keeps SOCKS5 UDP header)
                    try {
                        val copy = pkt.data.copyOfRange(pkt.offset, pkt.offset + pkt.length)
                        outboundSocket.send(DatagramPacket(copy, copy.size, upTarget))
                    } catch (_: Exception) {}
                } else {
                    // Direct protected UDP relay (low-latency gaming, Voice, QUIC)
                    try {
                        val dst = InetAddress.getByName(parsed.addr.hostString)
                        outboundSocket.send(DatagramPacket(parsed.payload, parsed.payload.size, dst, parsed.dstPort))
                    } catch (_: Exception) {}
                }
            }
        }

        val outboundTask = executor.submit {
            val buf = ByteArray(65535)
            while (running.get() && alive.get()) {
                val pkt = DatagramPacket(buf, buf.size)
                try {
                    outboundSocket.receive(pkt)
                } catch (_: IOException) {
                    break
                }
                val clientSockAddr = lastClientAddr.get() ?: continue
                val outBytes = if (upTarget != null) {
                    // Already framed with SOCKS5 UDP header by upstream usque / sing-box
                    pkt.data.copyOfRange(pkt.offset, pkt.offset + pkt.length)
                } else {
                    val srcBytes = pkt.address.address
                    val atyp = if (srcBytes.size == 16) 0x04 else 0x01
                    val header = ByteArray(6 + srcBytes.size)
                    header[3] = atyp.toByte()
                    System.arraycopy(srcBytes, 0, header, 4, srcBytes.size)
                    header[4 + srcBytes.size] = ((pkt.port ushr 8) and 0xFF).toByte()
                    header[5 + srcBytes.size] = (pkt.port and 0xFF).toByte()
                    ByteArray(header.size + pkt.length).also { merged ->
                        System.arraycopy(header, 0, merged, 0, header.size)
                        System.arraycopy(pkt.data, pkt.offset, merged, header.size, pkt.length)
                    }
                }
                try {
                    synchronized(relaySocket) {
                        if (!relaySocket.isClosed) {
                            relaySocket.send(DatagramPacket(outBytes, outBytes.size, clientSockAddr))
                        }
                    }
                } catch (_: Exception) {}
            }
        }

        try {
            client.soTimeout = 0
            val tmp = ByteArray(16)
            while (running.get() && clientIn.read(tmp) >= 0) {
                // Keep association alive until TCP control socket closes
            }
        } catch (_: Exception) {
        } finally {
            alive.set(false)
            activeUdpSockets.remove(relaySocket)
            activeUdpSockets.remove(outboundSocket)
            if (upCtrl != null) {
                activeSockets.remove(upCtrl)
                try { upCtrl.close() } catch (_: Exception) {}
            }
            try { relaySocket.close() } catch (_: Exception) {}
            try { outboundSocket.close() } catch (_: Exception) {}
            inboundTask.cancel(true)
            outboundTask.cancel(true)
        }
    }

    private fun relayStream(input: InputStream, output: OutputStream) {
        val buf = ByteArray(16384)
        try {
            while (running.get()) {
                val n = input.read(buf)
                if (n <= 0) break
                output.write(buf, 0, n)
                output.flush()
            }
        } catch (_: Exception) {}
    }

    private fun sendConnectError(output: OutputStream) {
        output.write(byteArrayOf(0x05, 0x05, 0x00, 0x01, 0, 0, 0, 0, 0, 0))
        output.flush()
    }

    private data class SocksAddr(val atyp: Int, val rawBytes: ByteArray, val hostString: String)

    private data class UdpPacketParts(
        val frag: Int,
        val addr: SocksAddr,
        val dstPort: Int,
        val headerCopy: ByteArray,
        val payload: ByteArray
    )

    private fun readSocksAddr(input: DataInputStream, atyp: Int): SocksAddr? {
        return when (atyp) {
            0x01 -> {
                val b = ByteArray(4)
                input.readFully(b)
                val host = InetAddress.getByAddress(b).hostAddress ?: return null
                SocksAddr(0x01, b, host)
            }
            0x03 -> {
                val len = input.readUnsignedByte()
                val domainBytes = ByteArray(len)
                input.readFully(domainBytes)
                val raw = ByteArray(1 + len)
                raw[0] = len.toByte()
                System.arraycopy(domainBytes, 0, raw, 1, len)
                SocksAddr(0x03, raw, String(domainBytes, Charsets.US_ASCII))
            }
            0x04 -> {
                val b = ByteArray(16)
                input.readFully(b)
                val host = InetAddress.getByAddress(b).hostAddress ?: return null
                SocksAddr(0x04, b, host)
            }
            else -> null
        }
    }

    private fun parseUdpHeader(data: ByteArray, offset: Int, length: Int): UdpPacketParts? {
        if (length < 10) return null
        val frag = data[offset + 2].toInt() and 0xFF
        val atyp = data[offset + 3].toInt() and 0xFF
        var pos = offset + 4
        val end = offset + length

        val addr = when (atyp) {
            0x01 -> {
                if (pos + 4 + 2 > end) return null
                val b = data.copyOfRange(pos, pos + 4)
                pos += 4
                SocksAddr(0x01, b, InetAddress.getByAddress(b).hostAddress ?: return null)
            }
            0x03 -> {
                if (pos + 1 > end) return null
                val dLen = data[pos].toInt() and 0xFF
                if (pos + 1 + dLen + 2 > end) return null
                val raw = data.copyOfRange(pos, pos + 1 + dLen)
                val domain = String(data, pos + 1, dLen, Charsets.US_ASCII)
                pos += 1 + dLen
                SocksAddr(0x03, raw, domain)
            }
            0x04 -> {
                if (pos + 16 + 2 > end) return null
                val b = data.copyOfRange(pos, pos + 16)
                pos += 16
                SocksAddr(0x04, b, InetAddress.getByAddress(b).hostAddress ?: return null)
            }
            else -> return null
        }

        val dstPort = ((data[pos].toInt() and 0xFF) shl 8) or (data[pos + 1].toInt() and 0xFF)
        pos += 2
        val headerCopy = data.copyOfRange(offset, pos)
        val payload = data.copyOfRange(pos, end)
        return UdpPacketParts(frag, addr, dstPort, headerCopy, payload)
    }

    companion object {
        private const val MAX_CONCURRENT_CLIENTS = 256
    }
}
