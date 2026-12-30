package io.github.alehandroid.zaprethub.core

import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertNotNull
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import org.junit.jupiter.api.condition.DisabledOnOs
import org.junit.jupiter.api.condition.OS

class BypassConfigTest {

    @Test
    fun `known geo games catalog is non-empty and contains Supercell`() {
        assertTrue(BypassConfig.KNOWN_GEO_GAMES.isNotEmpty())
        val supercellGames = BypassConfig.KNOWN_GEO_GAMES.filter { it.publisher == "Supercell" }
        assertEquals(7, supercellGames.size)
        assertTrue(supercellGames.any { it.packageName == "com.supercell.brawlstars" })
    }

    @Test
    fun `known game packages set matches catalog`() {
        assertEquals(BypassConfig.KNOWN_GEO_GAMES.map { it.packageName }.toSet(), BypassConfig.KNOWN_GAME_PACKAGES)
    }

    @Test
    fun `ru domains are detected`() {
        assertTrue(BypassConfig.isRussianDomain("example.ru"))
        assertTrue(BypassConfig.isRussianDomain("example.su"))
        assertTrue(BypassConfig.isRussianDomain("пример.рф"))
        assertTrue(BypassConfig.isRussianDomain("example.xn--p1ai"))
        assertTrue(BypassConfig.isRussianDomain("Example.RU"))
        assertFalse(BypassConfig.isRussianDomain("example.com"))
    }

    @Test
    fun `internal resolver hosts are not treated as Russian even if .ru`() {
        // xbox-dns.ru ends with .ru so isRussianDomain returns true,
        // but isSmartDnsDomain excludes it via isInternalOrResolverHost
        assertTrue(BypassConfig.isRussianDomain("xbox-dns.ru"))
        assertFalse(BypassConfig.isSmartDnsDomain("xbox-dns.ru", SmartDnsScope.ALL_NON_RU))
        assertFalse(BypassConfig.isSmartDnsDomain("dns.comss.one", SmartDnsScope.ALL_NON_RU))
        assertFalse(BypassConfig.isSmartDnsDomain("cloudflare-dns.com", SmartDnsScope.ALL_NON_RU))
        assertFalse(BypassConfig.isSmartDnsDomain("common.dot.dns.yandex.net", SmartDnsScope.ALL_NON_RU))
    }

    @Test
    fun `all non-ru domains go through SmartDNS in ALL_NON_RU scope`() {
        assertTrue(BypassConfig.isSmartDnsDomain("fortnite.com", SmartDnsScope.ALL_NON_RU))
        assertTrue(BypassConfig.isSmartDnsDomain("api.epicgames.dev", SmartDnsScope.ALL_NON_RU))
        assertTrue(BypassConfig.isSmartDnsDomain("login.live.com", SmartDnsScope.ALL_NON_RU))
        assertTrue(BypassConfig.isSmartDnsDomain("unknown-game-12345.com", SmartDnsScope.ALL_NON_RU))
        assertFalse(BypassConfig.isSmartDnsDomain("sberbank.ru", SmartDnsScope.ALL_NON_RU))
    }

    @Test
    fun `games-only scope matches only curated domains`() {
        assertTrue(BypassConfig.isSmartDnsDomain("steampowered.com", SmartDnsScope.GAMES_ONLY))
        assertTrue(BypassConfig.isSmartDnsDomain("store.steampowered.com", SmartDnsScope.GAMES_ONLY))
        assertTrue(BypassConfig.isSmartDnsDomain("brawlstarsgame.com", SmartDnsScope.GAMES_ONLY))
        assertFalse(BypassConfig.isSmartDnsDomain("netflix.com", SmartDnsScope.GAMES_ONLY)) // not in games-only list
        assertFalse(BypassConfig.isSmartDnsDomain("some-random-site.com", SmartDnsScope.GAMES_ONLY))
        assertFalse(BypassConfig.isSmartDnsDomain("example.ru", SmartDnsScope.GAMES_ONLY))
    }

    @Test
    fun `default excluded RU packages contains major banks and services`() {
        assertTrue(BypassConfig.DEFAULT_EXCLUDED_RU_PACKAGES.contains("ru.sberbankmobile"))
        assertTrue(BypassConfig.DEFAULT_EXCLUDED_RU_PACKAGES.contains("com.idamob.tinkoff.android"))
        assertTrue(BypassConfig.DEFAULT_EXCLUDED_RU_PACKAGES.contains("ru.rostel"))
        assertTrue(BypassConfig.DEFAULT_EXCLUDED_RU_PACKAGES.contains("com.wildberries.ru"))
        assertTrue(BypassConfig.DEFAULT_EXCLUDED_RU_PACKAGES.contains("com.avito.android"))
    }

    @Test
    fun `custom DoH parsing accepts valid https URLs`() {
        val ep = BypassConfig.parseCustomDoh("https://dns.example.com/dns-query", "1.2.3.4")
        assertNotNull(ep)
        assertEquals("dns.example.com", ep!!.host)
        assertEquals("/dns-query", ep.path)
        assertEquals(listOf("1.2.3.4"), ep.bootstrapIps)
    }

    @Test
    fun `custom DoH parsing rejects non-https URLs`() {
        assertEquals(null, BypassConfig.parseCustomDoh("http://dns.example.com/dns-query", ""))
        assertEquals(null, BypassConfig.parseCustomDoh("not-a-url", ""))
    }

    @Test
    fun `doh providers have correct bootstrap IPs`() {
        assertEquals(listOf("111.88.96.54", "111.88.96.55"), DohProvider.XBOX_DNS.bootstrapIps)
        assertEquals(listOf("195.133.25.16", "212.109.221.20"), DohProvider.COMSS_DNS.bootstrapIps)
        assertEquals(listOf("1.1.1.1", "1.0.0.1"), DohProvider.CLOUDFLARE.bootstrapIps)
        assertEquals(listOf("77.88.8.8", "77.88.8.1"), DohProvider.YANDEX.bootstrapIps)
    }

    @Test
    fun `dpi presets have non-empty args`() {
        assertFalse(BypassConfig.DpiPreset.AUTO_BALANCED.args.isEmpty())
        assertFalse(BypassConfig.DpiPreset.DISORDER_TLSREC.args.isEmpty())
        assertFalse(BypassConfig.DpiPreset.OOB_SPLIT.args.isEmpty())
    }

    @Test
    fun `bypass mode enum covers all documented modes`() {
        assertEquals(6, BypassMode.values().size)
        assertEquals("auto_cascade", BypassMode.AUTO_WHITELIST_CASCADE.id)
        assertEquals("custom_singbox", BypassMode.CUSTOM_SINGBOX.id)
    }
}
