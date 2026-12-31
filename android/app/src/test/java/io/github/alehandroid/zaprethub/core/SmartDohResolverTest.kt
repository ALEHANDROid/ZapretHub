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
        assertEquals(0x01, query[2].toInt() and 0x01)
        assertEquals(0x00, query[3].toInt() and 0x0F)
        assertEquals(0x00, query[4].toInt() and 0xFF)
        assertEquals(0x01, query[5].toInt() and 0xFF)

        var pos = 12
        val len1 = query[pos].toInt() and 0xFF
        assertEquals(7, len1)
        pos += 1 + len1
        val len2 = query[pos].toInt() and 0xFF
        assertEquals(3, len2)
        pos += 1 + len2
        assertEquals(0, query[pos].toInt())
        assertEquals(0x00, query[pos + 1].toInt() and 0xFF)
        assertEquals(0x01, query[pos + 2].toInt() and 0xFF)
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
        val answers = resolver.parseIpv4Answers(response, expectedTxId = 9999)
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

    private fun buildDnsResponseWithAnswer(ip: String): ByteArray {
        return buildDnsResponse(listOf(ip))
    }

    private fun buildDnsResponseWithMultipleAnswers(ips: List<String>): ByteArray {
        return buildDnsResponse(ips)
    }

    private fun buildDnsResponse(ips: List<String>): ByteArray {
        val ba = java.io.ByteArrayOutputStream()
        ba.write(0x12); ba.write(0x34)
        ba.write(0x80); ba.write(0x00)
        ba.write(0x00); ba.write(0x01)
        ba.write(0x00); ba.write(ips.size)
        ba.write(0x00); ba.write(0x00)
        ba.write(0x00); ba.write(0x00)

        ba.write(7); ba.write("example".toByteArray(Charsets.US_ASCII))
        ba.write(3); ba.write("com".toByteArray(Charsets.US_ASCII))
        ba.write(0x00)
        ba.write(0x00); ba.write(0x01)
        ba.write(0x00); ba.write(0x01)

        for (ip in ips) {
            ba.write(0xC0); ba.write(0x0C)
            ba.write(0x00); ba.write(0x01)
            ba.write(0x00); ba.write(0x01)
            ba.write(0x00); ba.write(0x00); ba.write(0x00); ba.write(0x3C)
            ba.write(0x00); ba.write(0x04)
            val octets = ip.split(".").map { it.toInt() }
            ba.write(octets[0]); ba.write(octets[1]); ba.write(octets[2]); ba.write(octets[3])
        }

        return ba.toByteArray()
    }
}
