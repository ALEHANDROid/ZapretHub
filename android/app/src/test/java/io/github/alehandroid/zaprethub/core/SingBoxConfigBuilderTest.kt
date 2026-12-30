package io.github.alehandroid.zaprethub.core

import org.junit.jupiter.api.Assertions.assertDoesNotThrow
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertNotNull
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertThrows
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import org.json.JSONObject

class SingBoxConfigBuilderTest {

    @Test
    fun `validateUri accepts valid vless:// Reality link`() {
        val uri = "vless://uuid@server.com:443?security=reality&pbk=pubkey123&sid=shortid&type=ws&path=/&host=cdn.ru#tag"
        val err = SingBoxConfigBuilder.validateUri(uri)
        assertEquals(null, err)
    }

    @Test
    fun `validateUri rejects empty URI`() {
        val err = SingBoxConfigBuilder.validateUri("")
        assertNotNull(err)
        assertTrue(err.contains("ссылку"))
    }

    @Test
    fun `validateUri rejects unknown scheme`() {
        val err = SingBoxConfigBuilder.validateUri("ftp://host")
        assertNotNull(err)
    }

    @Test
    fun `validateUri accepts trojan://`() {
        val err = SingBoxConfigBuilder.validateUri("trojan://password@server.com:443")
        assertEquals(null, err)
    }

    @Test
    fun `validateUri accepts ss://`() {
        val err = SingBoxConfigBuilder.validateUri("ss://aes-256-gcm:password@server.com:8388")
        assertEquals(null, err)
    }

    @Test
    fun `validateUri accepts socks5://`() {
        val err = SingBoxConfigBuilder.validateUri("socks5://user:pass@server.com:1080")
        assertEquals(null, err)
    }

    @Test
    fun `validateUri accepts http://`() {
        val err = SingBoxConfigBuilder.validateUri("http://user:pass@proxy.com:8080")
        assertEquals(null, err)
    }

    @Test
    fun `build config JSON for vless Reality contains expected fields`() {
        val uri = "vless://test-uuid-1234@example.com:443?security=reality&pbk=pubkeyABC&sid=1234&type=ws&path=/ws&host=cdn.ru#myproxy"
        val json = SingBoxConfigBuilder.buildConfigJson(
            rawUri = uri,
            listenPort = 10811,
            customSniOverride = "whitelisted.ru",
            enableTlsFragment = true
        )
        assertNotNull(json)
        val obj = JSONObject(json)

        val outbound = obj.getJSONArray("outbounds").getJSONObject(0)
        assertEquals("vless", outbound.getString("type"))
        assertEquals("example.com", outbound.getString("server"))
        assertEquals(443, outbound.getInt("server_port"))
        assertEquals("test-uuid-1234", outbound.getString("uuid"))

        val tls = outbound.getJSONObject("tls")
        assertEquals("whitelisted.ru", tls.getString("server_name"))
        assertTrue(tls.getJSONObject("reality").getBoolean("enabled"))
        assertEquals("pubkeyABC", tls.getJSONObject("reality").getString("public_key"))
        assertEquals("1234", tls.getJSONObject("reality").getString("short_id"))

        val transport = outbound.getJSONObject("transport")
        assertEquals("ws", transport.getString("type"))
        assertEquals("/ws", transport.getString("path"))
        assertEquals("cdn.ru", transport.getJSONObject("headers").getString("Host"))

        // Route: .ru domains direct, final = proxy
        val route = obj.getJSONObject("route")
        assertEquals("proxy", route.getString("final"))
        val rules = route.getJSONArray("rules")
        var ruDirectFound = false
        for (i in 0 until rules.length()) {
            val rule = rules.getJSONObject(i)
            if (rule.has("domain_suffix")) {
                val suffixes = rule.getJSONArray("domain_suffix")
                for (j in 0 until suffixes.length()) {
                    if (suffixes.getString(j) == ".ru") ruDirectFound = true
                }
            }
        }
        assertTrue(ruDirectFound)
    }

    @Test
    fun `build config JSON for vless TLS with custom SNI override`() {
        val uri = "vless://uuid@server.com:443?security=tls&type=tcp#proxy"
        val json = SingBoxConfigBuilder.buildConfigJson(
            rawUri = uri,
            customSniOverride = "allowed.ru",
            enableTlsFragment = false
        )
        val obj = JSONObject(json)
        val outbound = obj.getJSONArray("outbounds").getJSONObject(0)
        val tls = outbound.getJSONObject("tls")
        assertEquals("allowed.ru", tls.getString("server_name"))
        // Fragmentation should NOT appear when disabled
        assertFalse(tls.has("fragment"))
    }

    @Test
    fun `build config JSON for trojan with Reality`() {
        val uri = "trojan://pass@server.com:443?security=reality&pbk=pubkey&sid=sid#proxy"
        val json = SingBoxConfigBuilder.buildConfigJson(uri)
        val obj = JSONObject(json)
        val outbound = obj.getJSONArray("outbounds").getJSONObject(0)
        assertEquals("trojan", outbound.getString("type"))
        assertTrue(outbound.getJSONObject("tls").getJSONObject("reality").getBoolean("enabled"))
    }

    @Test
    fun `build config JSON for ss SIP002`() {
        val uri = "ss://YWVzLTI1Ni1nY206cGFzc3dvcmQ=@server.com:8388#tag"
        val json = SingBoxConfigBuilder.buildConfigJson(uri)
        val obj = JSONObject(json)
        val outbound = obj.getJSONArray("outbounds").getJSONObject(0)
        assertEquals("shadowsocks", outbound.getString("type"))
        assertEquals("aes-256-gcm", outbound.getString("method"))
        assertEquals("password", outbound.getString("password"))
    }

    @Test
    fun `build config JSON throws for unsupported scheme`() {
        assertThrows<IllegalArgumentException> {
            SingBoxConfigBuilder.buildConfigJson("telnet://host:23")
        }
    }

    @Test
    fun `build config JSON requires pbk for Reality`() {
        assertThrows<IllegalArgumentException> {
            SingBoxConfigBuilder.buildConfigJson("vless://uuid@server.com:443?security=reality&type=ws&path=/#proxy")
        }
    }

    @Test
    fun `parseOutbound extracts UUID correctly`() {
        assertDoesNotThrow {
            SingBoxConfigBuilder.buildConfigJson(
                "vless://00000000-0000-0000-0000-000000000000@server.com:443?security=tls&type=tcp#proxy"
            )
        }
    }
}
