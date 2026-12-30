package io.github.alehandroid.zaprethub.core

import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.Test
import org.junit.runner.RunWith
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

@RunWith(AndroidJUnit4::class)
class BypassConfigInstrumentedTest {

    @Test
    fun `known games catalog has expected entries`() {
        assertEquals(7, BypassConfig.KNOWN_GEO_GAMES.count { it.publisher == "Supercell" })
        assertTrue(BypassConfig.KNOWN_GEO_GAMES.any { it.id == "brawlstars" })
        assertTrue(BypassConfig.KNOWN_GEO_GAMES.any { it.id == "clashofclans" })
        assertTrue(BypassConfig.KNOWN_GEO_GAMES.any { it.id == "fortnite" })
        assertTrue(BypassConfig.KNOWN_GEO_GAMES.any { it.id == "steam" })
    }

    @Test
    fun `all known game packages are in the set`() {
        for (game in BypassConfig.KNOWN_GEO_GAMES) {
            assertTrue(game.packageName in BypassConfig.KNOWN_GAME_PACKAGES)
        }
    }

    @Test
    fun `ru domain detection`() {
        assertTrue(BypassConfig.isRussianDomain("sberbank.ru"))
        assertTrue(BypassConfig.isRussianDomain("yandex.ru"))
        assertTrue(BypassConfig.isRussianDomain("example.su"))
        assertTrue(BypassConfig.isRussianDomain("пример.рф"))
        assertFalse(BypassConfig.isRussianDomain("google.com"))
        assertFalse(BypassConfig.isRussianDomain("cloudflare.com"))
    }

    @Test
    fun `smart DNS domain classification`() {
        // ALL_NON_RU: everything non-.ru/.su/.рф goes through SmartDNS
        assertTrue(BypassConfig.isSmartDnsDomain("fortnite.com", SmartDnsScope.ALL_NON_RU))
        assertTrue(BypassConfig.isSmartDnsDomain("steam.com", SmartDnsScope.ALL_NON_RU))
        assertTrue(BypassConfig.isSmartDnsDomain("unknown-site.xyz", SmartDnsScope.ALL_NON_RU))
        assertFalse(BypassConfig.isSmartDnsDomain("sberbank.ru", SmartDnsScope.ALL_NON_RU))

        // GAMES_ONLY: only curated gaming domains
        assertTrue(BypassConfig.isSmartDnsDomain("steampowered.com", SmartDnsScope.GAMES_ONLY))
        assertTrue(BypassConfig.isSmartDnsDomain("brawlstarsgame.com", SmartDnsScope.GAMES_ONLY))
        assertFalse(BypassConfig.isSmartDnsDomain("netflix.com", SmartDnsScope.GAMES_ONLY))
        assertFalse(BypassConfig.isSmartDnsDomain("random-blog.com", SmartDnsScope.GAMES_ONLY))
    }

    @Test
    fun `default excluded RU packages`() {
        assertTrue(BypassConfig.DEFAULT_EXCLUDED_RU_PACKAGES.contains("ru.sberbankmobile"))
        assertTrue(BypassConfig.DEFAULT_EXCLUDED_RU_PACKAGES.contains("com.idamob.tinkoff.android"))
        assertTrue(BypassConfig.DEFAULT_EXCLUDED_RU_PACKAGES.contains("com.wildberries.ru"))
        assertTrue(BypassConfig.DEFAULT_EXCLUDED_RU_PACKAGES.contains("com.avito.android"))
    }

    @Test
    fun `DPI presets are non-empty`() {
        assertFalse(BypassConfig.DpiPreset.AUTO_BALANCED.args.isEmpty())
        assertFalse(BypassConfig.DpiPreset.DISORDER_TLSREC.args.isEmpty())
        assertFalse(BypassConfig.DpiPreset.OOB_SPLIT.args.isEmpty())
    }

    @Test
    fun `bypass mode count`() {
        assertEquals(6, BypassMode.values().size)
    }
}
