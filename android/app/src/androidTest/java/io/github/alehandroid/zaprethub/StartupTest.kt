package io.github.alehandroid.zaprethub

import android.content.Intent
import android.net.VpnService
import android.os.Build
import android.os.ParcelFileDescriptor
import androidx.test.platform.app.InstrumentationRegistry
import androidx.test.core.app.ActivityScenario
import io.github.alehandroid.zaprethub.core.AppPreferences
import io.github.alehandroid.zaprethub.core.BypassMode
import io.github.alehandroid.zaprethub.core.DpiPreset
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
    private val testMedia get() = InstrumentationRegistry.getArguments().getString("testMedia") == "true"

    // The VPN app itself is excluded. Make the request from the emulator's shell UID
    // and require a matching increase in native TUN counters as well as a byte-exact body.
    private fun checkMediaTransfer() {
        val before = ZapretVpnService.transferredBytes()
        val shell = InstrumentationRegistry.getInstrumentation().uiAutomation
        if (Build.VERSION.SDK_INT < 34) error("The host fixture requires an API 34+ emulator")
        val pipes = shell.executeShellCommandRwe("toybox timeout 20 toybox nc -w 6 10.0.2.2 18888")
        val bytes = ParcelFileDescriptor.AutoCloseInputStream(pipes[2]).use { errors ->
            ParcelFileDescriptor.AutoCloseInputStream(pipes[0]).use { input ->
                ParcelFileDescriptor.AutoCloseOutputStream(pipes[1]).use { output ->
                    output.write("GET /segment.bin HTTP/1.0\r\nHost: localhost\r\n\r\n".toByteArray())
                    output.flush()
                    input.readBytes()
                }
            }.also {
                val detail = errors.bufferedReader().readText().trim()
                check(detail.isEmpty()) { "Emulator HTTP client failed. $detail" }
            }
        }
        val size = 1024 * 1024
        val offset = bytes.size - size
        check(offset in 16..4096) { "Unexpected media response length ${bytes.size}" }
        val header = String(bytes, 0, offset, Charsets.US_ASCII)
        check(header.contains(" 200 ") && header.endsWith("\r\n\r\n")) { "Bad HTTP response" }
        for (i in 0 until size) check(bytes[offset + i] == i.toByte()) { "Incorrect byte at $i" }
        val delta = ZapretVpnService.transferredBytes() - before
        check(delta >= size) { "Received the response outside TUN (counter change $delta)" }
    }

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
                val oldSmartDns = prefs.smartDnsEnabled
                val oldPreset = prefs.dpiPreset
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
                        if (testMedia) checkMediaTransfer()
                        scenario.recreate()
                        scenario.onActivity { activity ->
                            assertTrue(activity.findViewById<android.view.View>(R.id.txtMetrics).isShown)
                        }
                        if (testMedia) {
                            // Exercise the real packaged native TCP engine without relying on third-party DNS.
                            prefs.bypassMode = BypassMode.AUTO_WHITELIST_CASCADE
                            prefs.smartDnsEnabled = false
                            prefs.dpiPreset = DpiPreset.AUTO_BALANCED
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
                        if (testMedia) {
                            assertFalse(restarted.smartDnsActive)
                            checkMediaTransfer()
                        }
                    }
                } finally {
                    context.startService(command.setAction(ZapretVpnService.ACTION_STOP))
                    prefs.bypassMode = previous
                    prefs.smartDnsEnabled = oldSmartDns
                    prefs.dpiPreset = oldPreset
                }
                runBlocking {
                    withTimeout(10000) { ZapretVpnService.status.first { it.state == VpnRunState.IDLE } }
                }
                assertFalse(TProxyService.TProxyIsRunning())
            }
        }
    }
}
