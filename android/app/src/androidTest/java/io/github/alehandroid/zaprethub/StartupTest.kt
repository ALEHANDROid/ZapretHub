package io.github.alehandroid.zaprethub

import android.content.Intent
import android.net.VpnService
import androidx.test.platform.app.InstrumentationRegistry
import androidx.test.core.app.ActivityScenario
import io.github.alehandroid.zaprethub.core.AppPreferences
import io.github.alehandroid.zaprethub.core.BypassMode
import io.github.alehandroid.zaprethub.vpn.VpnRunState
import io.github.alehandroid.zaprethub.vpn.ZapretVpnService
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import androidx.test.ext.junit.runners.AndroidJUnit4
import hev.htproxy.TProxyService
import io.github.alehandroid.zaprethub.ui.MainActivity
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File

@RunWith(AndroidJUnit4::class)
class StartupTest {
    @Test fun launchAndLoadNativeBridge() {
        ActivityScenario.launch(MainActivity::class.java).use { scenario ->
            scenario.onActivity { activity ->
                assertTrue(activity.findViewById<android.view.View>(R.id.btnPower).isEnabled)
                val dir = activity.applicationInfo.nativeLibraryDir
                assertTrue(File(dir, "libciadpi.so").canExecute())
                assertFalse(TProxyService.TProxyIsRunning())
            }
            if (InstrumentationRegistry.getArguments().getString("testVpn") == "true") {
                val context = InstrumentationRegistry.getInstrumentation().targetContext
                check(VpnService.prepare(context) == null) { "Emulator needs VPN consent" }
                val prefs = AppPreferences(context)
                val previous = prefs.bypassMode
                val command = Intent(context, ZapretVpnService::class.java)
                try {
                    // This mode creates a real TUN without requiring external relays.
                    prefs.bypassMode = BypassMode.SMARTDNS_ONLY
                    scenario.onActivity { it.findViewById<android.view.View>(R.id.btnPower).performClick() }
                    runBlocking {
                        val status = withTimeout(15000) {
                            ZapretVpnService.status.first {
                                it.state == VpnRunState.RUNNING || it.state == VpnRunState.ERROR
                            }
                        }
                        assertTrue(status.detail, status.state == VpnRunState.RUNNING)
                        delay(1700)
                        assertTrue(TProxyService.TProxyIsRunning())
                        scenario.recreate()
                        scenario.onActivity { activity ->
                            assertTrue(activity.findViewById<android.view.View>(R.id.txtMetrics).isShown)
                        }
                        context.startService(command.setAction(ZapretVpnService.ACTION_RESTART))
                        val restarted = withTimeout(15000) {
                            ZapretVpnService.status.first {
                                (it.state == VpnRunState.RUNNING && it.connectedAt > status.connectedAt) ||
                                    it.state == VpnRunState.ERROR
                            }
                        }
                        assertTrue(restarted.detail, restarted.state == VpnRunState.RUNNING)
                        assertTrue(TProxyService.TProxyIsRunning())
                    }
                } finally {
                    context.startService(command.setAction(ZapretVpnService.ACTION_STOP))
                    prefs.bypassMode = previous
                }
                runBlocking {
                    withTimeout(10000) { ZapretVpnService.status.first { it.state == VpnRunState.IDLE } }
                }
                assertFalse(TProxyService.TProxyIsRunning())
            }
        }
    }
}
