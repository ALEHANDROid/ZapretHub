package io.github.alehandroid.zaprethub.core

import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.Test
import org.junit.runner.RunWith
import kotlin.test.assertEquals
import kotlin.test.assertNotNull
import kotlin.test.assertNull
import kotlin.test.assertTrue
import org.json.JSONObject

@RunWith(AndroidJUnit4::class)
class SingBoxConfigBuilderInstrumentedTest {

    @Test
    fun `validateUri accepts all supported schemes`() {
        val validUris = listOf(
            "vless://uuid@server.com:443?security=tls&type=tcp#tag",
            "trojan://pass@server.com:443#tag",
            "ss://aes-256-gcm:password@server.com:8388#tag",
            "socks5://user:pass@server.com:1080#tag",
            "http://user:pass@proxy.com:8080#tag"
        )
        for (uri in validUris) {
            assertNull(SingBoxConfigBuilder.validateUri(uri), "URI should be valid: $uri")
        }
    }

    @Test
    fun `validateUri rejects invalid input`() {
        assertNotNull(SingBoxConfigBuilder.validateUri(""))
        assertNotNull(SingBoxConfigBuilder.validateUri("not-a-uri"))
        assertNotNull(SingBoxConfigBuilder.validateUri("ftp://host"))
    }

    @Test
    fun `vless Reality config JSON structure`() {
        val uri = "vless://test-uuid@server.com:443?security=reality&pbk=pubkey123&sid=abc&type=ws&path=/ws&host=cdn.ru#proxy"
        val json = SingBoxConfigBuilder.buildConfigJson(uri, listenPort = 10811)
        val obj = JSONObject(json)

        assertNotNull(obj)
        val outbound = obj.getJSONArray("outbounds").getJSONObject(0)
        assertEquals("vless", outbound.getString("type"))
        assertEquals("server.com", outbound.getString("server"))
        assertEquals(443, outbound.getInt("server_port"))
        assertEquals("test-uuid", outbound.getString("uuid"))

        val tls = outbound.getJSONObject("tls")
        assertTrue(tls.getJSONObject("reality").getBoolean("enabled"))
        assertEquals("pubkey123", tls.getJSONObject("reality").getString("public_key"))

        val route = obj.getJSONObject("route")
        assertEquals("proxy", route.getString("final"))
    }

    @Test
    fun `custom SNI override is applied`() {
        val uri = "vless://uuid@server.com:443?security=tls&type=tcp#proxy"
        val json = SingBoxConfigBuilder.buildConfigJson(
            rawUri = uri,
            customSniOverride = "whitelisted.ru",
            enableTlsFragment = false
        )
        val obj = JSONObject(json)
        val outbound = obj.getJSONArray("outbounds").getJSONObject(0)
        val tls = outbound.getJSONObject("tls")
        assertEquals("whitelisted.ru", tls.getString("server_name"))
    }

    @Test
    fun `Reality requires pbk parameter`() {
        // Should throw because pbk is missing for Reality
        var threw = false
        try {
            SingBoxConfigBuilder.buildConfigJson("vless://uuid@server.com:443?security=reality&type=tcp#proxy")
        } catch (e: IllegalArgumentException) {
            threw = true
        }
        assertTrue(threw, "Should throw for Reality without pbk")
    }

    @Test
    fun `unsupported scheme throws`() {
        var threw = false
        try {
            SingBoxConfigBuilder.buildConfigJson("telnet://host:23")
        } catch (e: IllegalArgumentException) {
            threw = true
        }
        assertTrue(threw, "Should throw for unsupported scheme")
    }
}
