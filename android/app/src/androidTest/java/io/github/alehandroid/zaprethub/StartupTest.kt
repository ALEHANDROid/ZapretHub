package io.github.alehandroid.zaprethub

import androidx.test.core.app.ActivityScenario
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
        }
    }
}
