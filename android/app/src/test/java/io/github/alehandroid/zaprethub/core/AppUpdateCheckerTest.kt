package io.github.alehandroid.zaprethub.core

import org.junit.Assert.*
import org.junit.Test

class AppUpdateCheckerTest {
    @Test fun stableSupersedesPreview() {
        assertTrue(AppUpdateChecker.isNewer("2.0.0-preview.1", "2.0.0"))
        assertFalse(AppUpdateChecker.isNewer("2.0.0", "2.0.0"))
    }

    @Test fun stableChannelRejectsOtherBuilds() {
        for (v in listOf("1.9.9", "2.0.1-preview.2", "broken", "2..2"))
            assertFalse(AppUpdateChecker.isNewer("2.0.0-preview.1", v))
    }

    @Test fun numericOrdering() {
        assertTrue(AppUpdateChecker.isNewer("2.9.0", "2.10.0"))
    }
}
