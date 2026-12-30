package io.github.alehandroid.zaprethub.core

import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test

class SmartDohResolverTest {

    private fun newResolver(): SmartDohResolver {
        return SmartDohResolver(
            protectSocket = { false },
            smartDnsEnabled = { false },
            smartDnsScope = { SmartDnsScope.ALL_NON_RU },
            defaultProvider = { DohProvider.XBOX_DNS }
        )
    }

    @Test
    fun `build IPv4 DNS query has correct header and question`() {
        val resolver = newResolver()
        val query = resolver.buildIpv4Query("example.com")

        assertTrue(query.size >= 12)
        // DNS header: RD (recursion desired) flag set
        assertEquals(0x01, query[2].toInt() and 0x01)
        assertEquals(0x00, query[3].toInt() and 0x0F) // rcode = 0
        // QDCOUNT = 1
        assertEquals(0x00, query[4].toInt() and 0xFF)
        assertEquals(0x01, query[5].toInt() and 0xFF)

        // Question section: "example.com" -> length-prefixed labels
        var pos = 12
        val len1 = query[pos].toInt() and 0xFF
        assertEquals(7, len1) // "example"
        pos += 1 + len1
        val len2 = query[pos].toInt() and 0xFF
        assertEquals(3, len2) // "com"
        pos += 1 + len2
        assertEquals(0x00, query[pos]) // null terminator
        // QTYPE = A (1), QCLASS = IN (1)
        assertEquals(0x00, query[pos + 2].toInt() and 0xFF)
        assertEquals(0x01, query[pos + 3].toInt() and 0xFF)
    }

    @Test
    fun `parse IPv4 answers extracts correct addresses`() {
        val resolver = newResolver()
        val response = buildDnsResponseWithAnswer("93.184.216.34")
        val txId = ((response[0].toInt() and 0xFF) shl 8) or (response[1].toInt() and 0xFF)
        val answers = resolver.parseIpv4Answers(response, txId)
        assertEquals(1, answers.size)
        assertEquals("93.184.216.34", answers.first())
    }

    @Test
    fun `parse answers with mismatched transaction ID returns empty`() {
        val resolver = newResolver()
        val response = buildDnsResponseWithAnswer("1.2.3.4")
        val answers = resolver.parseIpv4Answers(response, txId = 9999)
        assertTrue(answers.isEmpty())
    }

    @Test
    fun `parse answers with multiple records returns all`() {
        val resolver = newResolver()
        val response = buildDnsResponseWithMultipleAnswers(listOf("1.2.3.4", "5.6.7.8"))
        val txId = ((response[0].toInt() and 0xFF) shl 8) or (response[1].toInt() and 0xFF)
        val answers = resolver.parseIpv4Answers(response, txId)
        assertEquals(2, answers.size)
        assertTrue(answers.contains("1.2.3.4"))
        assertTrue(answers.contains("5.6.7.8"))
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private fun buildDnsResponseWithAnswer(ip: String): ByteArray {
        return buildDnsResponse(listOf(ip))
    }

    private fun buildDnsResponseWithMultipleAnswers(ips: List<String>): ByteArray {
        return buildDnsResponse(ips)
    }

    private fun buildDnsResponse(ips: List<String>): ByteArray {
        val ba = java.io.ByteArrayOutputStream()
        ba.write(0x12); ba.write(0x34) // Transaction ID
        ba.write(0x80); ba.write(0x00) // Flags: standard response
        ba.write(0x00); ba.write(0x01) // QDCOUNT = 1
        ba.write(ips.size.toByte()); ba.write(0x00) // ANCOUNT
        ba.write(0x00); ba.write(0x00) // NSCOUNT = 0
        ba.write(0x00); ba.write(0x00) // ARCOUNT = 0

        // Question: example.com, type A, class IN
        ba.write(7); ba.write("example".toByteArray(Charsets.US_ASCII))
        ba.write(3); ba.write("com".toByteArray(Charsets.US_ASCII))
        ba.write(0x00)
        ba.write(0x00); ba.write(0x01) // TYPE A
        ba.write(0x00); ba.write(0x01) // CLASS IN

        for (ip in ips) {
            // Answer: name pointer to question offset (12)
            ba.write(0xC0); ba.write(0x0C)
            ba.write(0x00); ba.write(0x01) // TYPE A
            ba.write(0x00); ba.write(0x01) // CLASS IN
            ba.write(0x00); ba.write(0x00); ba.write(0x00); ba.write(0x3C) // TTL = 60
            ba.write(0x00); ba.write(0x04) // RDLENGTH = 4
            val octets = ip.split(".").map { it.toInt() }
            ba.write(octets[0]); ba.write(octets[1]); ba.write(octets[2]); ba.write(octets[3])
        }

        return ba.toByteArray()
    }
}
