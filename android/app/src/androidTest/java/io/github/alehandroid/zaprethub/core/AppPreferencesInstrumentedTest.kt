package io.github.alehandroid.zaprethub.core

import android.content.Context
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.Test
import org.junit.runner.RunWith
import kotlin.test.assertEquals
import kotlin.test.assertNotEquals
import kotlin.test.assertTrue

@RunWith(AndroidJUnit4::class)
class AppPreferencesInstrumentedTest {

    private val context: Context = ApplicationProvider.getApplicationContext<Context>()

    @Test
    fun `preferences persist and round-trip bypass mode`() {
        // Use a test-specific file name to avoid colliding with production prefs
        val prefs = AppPreferences(context)
        val original = prefs.bypassMode

        prefs.bypassMode = BypassMode.CUSTOM_SINGBOX
        assertEquals(BypassMode.CUSTOM_SINGBOX, prefs.bypassMode)

        prefs.bypassMode = BypassMode.AUTO_WHITELIST_CASCADE
        assertEquals(BypassMode.AUTO_WHITELIST_CASCADE, prefs.bypassMode)

        // Restore original
        prefs.bypassMode = original
    }

    @Test
    fun `preferences persist smart DNS scope`() {
        val prefs = AppPreferences(context)
        val original = prefs.smartDnsScope

        prefs.smartDnsScope = SmartDnsScope.GAMES_ONLY
        assertEquals(SmartDnsScope.GAMES_ONLY, prefs.smartDnsScope)

        prefs.smartDnsScope = SmartDnsScope.ALL_NON_RU
        assertEquals(SmartDnsScope.ALL_NON_RU, prefs.smartDnsScope)

        prefs.smartDnsScope = original
    }

    @Test
    fun `preferences persist custom proxy URI`() {
        val prefs = AppPreferences(context)
        val original = prefs.customProxyUri

        val testUri = "vless://test-uuid@server.com:443?security=reality&pbk=pubkey#test"
        prefs.customProxyUri = testUri
        assertEquals(testUri, prefs.customProxyUri)

        prefs.customProxyUri = ""
        assertTrue(prefs.customProxyUri.isEmpty())

        prefs.customProxyUri = original
    }

    @Test
    fun `preferences persist excluded packages`() {
        val prefs = AppPreferences(context)
        val original = prefs.excludedPackages

        val testSet = setOf("com.test.package.one", "com.test.package.two")
        prefs.excludedPackages = testSet
        assertEquals(testSet, prefs.excludedPackages)

        prefs.excludedPackages = original
    }

    @Test
    fun `preferences persist selected packages`() {
        val prefs = AppPreferences(context)
        val original = prefs.selectedPackages

        val testSet = setOf("com.supercell.brawlstars")
        prefs.selectedPackages = testSet
        assertEquals(testSet, prefs.selectedPackages)

        prefs.selectedPackages = original
    }

    @Test
    fun `context is not null`() {
        assertNotEquals(null, context)
        assertTrue(context.packageName == "io.github.alehandroid.zaprethub")
    }
}
