package io.github.alehandroid.zaprethub.core

import io.github.alehandroid.zaprethub.ui.formatRate
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Test

class RateFormatterTest {
    @Test fun handlesCounterResetAndMissingSamples() {
        assertEquals("—", formatRate(-50, 1000))
        assertEquals("—", formatRate(50, 0))
        assertEquals("0 КБ/с", formatRate(0, 1000))
    }

    @Test fun scalesWithElapsedTime() {
        assertEquals("< 1 КБ/с", formatRate(10, 1000))
        assertEquals("2 КБ/с", formatRate(1024, 500))
        assertEquals("1,5 МБ/с", formatRate(3145728, 2000))
    }
}
