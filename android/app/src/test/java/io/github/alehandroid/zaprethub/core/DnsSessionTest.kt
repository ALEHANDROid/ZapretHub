package io.github.alehandroid.zaprethub.core

import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import kotlin.test.assertContentEquals
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue
import org.junit.jupiter.api.Test

class DnsSessionTest {
    private fun resolver(
        enabled: Boolean = true,
        scope: SmartDnsScope = SmartDnsScope.ALL_NON_RU,
        send: (String, ByteArray) -> ByteArray?
    ) = SmartDohResolver(
        protectSocket = { true },
        smartDnsEnabled = { enabled },
        smartDnsScope = { scope },
        defaultProvider = { DohProvider.XBOX_DNS },
        transport = { _, host, _, query, _ -> send(host, query) }
    )

    private fun answer(query: ByteArray, ttl: Int = 60) = query.copyOf().apply {
        this[2] = 0x81.toByte()
        this[3] = 0x80.toByte()
        this[7] = 1
    } + byteArrayOf(0xc0.toByte(), 12, 0, 1, 0, 1, 0, 0, 0, ttl.toByte(), 0, 4, 192.toByte(), 0, 2, 1)

    @Test fun `automatic and fixed modes respect the DNS switch`() {
        for (mode in BypassMode.entries) {
            assertEquals(mode == BypassMode.SMARTDNS_ONLY, mode.usesSmartDns(false))
            assertEquals(mode != BypassMode.DPI_ONLY, mode.usesSmartDns(true))
        }
        for (enabled in listOf(false, true)) {
            val hosts = mutableListOf<String>()
            val dns = resolver(enabled, SmartDnsScope.GAMES_ONLY) { host, q -> hosts.add(host); answer(q) }
            dns.resolveRawQuery(dns.buildIpv4Query("cdn.example.com"))
            dns.resolveRawQuery(dns.buildIpv4Query("supercell.com"))
            assertEquals(DohProvider.CLOUDFLARE.host, hosts.first())
            assertEquals(if (enabled) DohProvider.XBOX_DNS.host else DohProvider.CLOUDFLARE.host, hosts.last())
        }
    }

    @Test fun `unreachable provider is not retried on every thumbnail`() {
        var attempts = 0
        val dns = resolver { host, q ->
            if (host == DohProvider.XBOX_DNS.host) { attempts++; null } else answer(q)
        }
        assertEquals(DohProvider.COMSS_DNS, dns.firstReachable { true })
        repeat(20) {
            val q = dns.buildIpv4Query("img$it.example.com")
            assertContentEquals(answer(q), dns.resolveRawQuery(q))
        }
        assertEquals(DohProvider.XBOX_DNS.bootstrapIps.size, attempts)
        assertEquals(null, dns.firstReachable { false })
    }

    @Test fun `bad responses do not suppress a healthy fallback`() {
        for (bad in listOf("short", "servfail", "query", "truncated", "wrong tx", "wrong domain")) {
            val dns = resolver { host, q ->
                if (host != DohProvider.XBOX_DNS.host) answer(q)
                else when (bad) {
                    "short" -> byteArrayOf(1, 2)
                    "servfail" -> answer(q).apply { this[3] = 2 }
                    "query" -> q
                    "truncated" -> answer(q).apply { this[2] = 0x83.toByte() }
                    "wrong tx" -> answer(q).apply { this[0]++ }
                    else -> answer(q).apply { this[13]++ }
                }
            }
            val q = dns.buildIpv4Query("cdn.example.org")
            assertContentEquals(answer(q), dns.resolveRawQuery(q), bad)
        }
    }

    @Test fun `identical simultaneous queries share the response and keep their own IDs`() {
        val sent = AtomicInteger()
        val entered = CountDownLatch(1)
        val proceed = CountDownLatch(1)
        val dns = resolver { _, q ->
            sent.incrementAndGet()
            entered.countDown()
            check(proceed.await(3, TimeUnit.SECONDS))
            answer(q)
        }
        val pool = Executors.newFixedThreadPool(12)
        try {
            val requests = List(12) { i -> dns.buildIpv4Query("img.example.org").apply { this[1] = i.toByte() } }
            val replies = requests.map { q -> pool.submit<ByteArray> { dns.resolveRawQuery(q) } }
            assertTrue(entered.await(2, TimeUnit.SECONDS))
            proceed.countDown()
            replies.forEachIndexed { i, reply ->
                assertContentEquals(answer(requests[i]), reply.get(3, TimeUnit.SECONDS))
            }
            assertEquals(1, sent.get())
        } finally {
            proceed.countDown()
            pool.shutdownNow()
        }
    }

    @Test fun `zero TTL and EDNS settings do not reuse cached media addresses`() {
        var sent = 0
        val dns = resolver { _, q -> sent++; answer(q, if (sent == 1) 0 else 10) }
        val q = dns.buildIpv4Query("img.example.org")
        repeat(3) { dns.resolveRawQuery(q) }
        assertEquals(2, sent)
        val otherFlags = q.copyOf().apply { this[2] = 0 }
        dns.resolveRawQuery(otherFlags)
        assertEquals(3, sent)
        val ipv6 = q.copyOf().apply { this[size - 3] = 28; this[11] = 1 } +
            byteArrayOf(0, 0, 41, 4, -48, 0, 0, 0, 0, 0, 0)
        val empty = dns.resolveRawQuery(ipv6)
        assertEquals(q.size, empty.size)
        assertEquals(0, empty[11].toInt())
        assertFalse(empty.contentEquals(q))
        assertEquals(3, sent)
    }
}
