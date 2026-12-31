package io.github.alehandroid.zaprethub.vpn

import org.junit.Assert.assertEquals
import org.junit.Test

class SelectedApplicationsTest {
    @Test(expected = IllegalStateException::class)
    fun emptySelectionStopsSetup() {
        selectedApplications(emptySet(), "self") { true }
    }

    @Test(expected = IllegalStateException::class)
    fun missingPackagesDoNotExpandScope() {
        selectedApplications(setOf("self", "removed"), "self") { it == "self" }
    }

    @Test fun onlyInstalledSelectionSurvives() {
        val selected = selectedApplications(setOf("self", "removed", "game"), "self") { it != "removed" }
        assertEquals(listOf("game"), selected)
    }
}
