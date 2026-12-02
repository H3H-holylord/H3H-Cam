package com.h3h.s8cam

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class CameraDiagnosticsDumpTest {

    @Test
    fun `filterVendorKeyNames strips standard android keys and sorts deduplicated vendor tags`() {
        val input = listOf(
            "android.control.aeTargetFpsRange",
            "org.codeaurora.qcamera3.sessionParameters.videoHFR",
            "com.asus.camera.hdrMode",
            "android.lens.focusDistance",
            "org.codeaurora.qcamera3.sessionParameters.videoHFR",
            "  ",
            "org.quic.camera.recording.endOfStream"
        )
        assertEquals(
            listOf(
                "com.asus.camera.hdrMode",
                "org.codeaurora.qcamera3.sessionParameters.videoHFR",
                "org.quic.camera.recording.endOfStream"
            ),
            CameraDiagnosticsDump.filterVendorKeyNames(input)
        )
    }

    @Test
    fun `filterSessionKeyNames keeps both standard and vendor session keys sorted`() {
        val input = listOf(
            "org.codeaurora.qcamera3.sessionParameters.hfr",
            "android.control.aeTargetFpsRange",
            "android.control.aeTargetFpsRange"
        )
        assertEquals(
            listOf(
                "android.control.aeTargetFpsRange",
                "org.codeaurora.qcamera3.sessionParameters.hfr"
            ),
            CameraDiagnosticsDump.filterSessionKeyNames(input)
        )
    }

    @Test
    fun `fpsFromMinDurationNs calculates rounded fps and rejects non-positive durations`() {
        assertNull(CameraDiagnosticsDump.fpsFromMinDurationNs(0L))
        assertNull(CameraDiagnosticsDump.fpsFromMinDurationNs(-10L))
        assertEquals(60.0, CameraDiagnosticsDump.fpsFromMinDurationNs(16_666_666L)!!, 0.05)
        assertEquals(30.0, CameraDiagnosticsDump.fpsFromMinDurationNs(33_333_333L)!!, 0.05)
        assertEquals(120.0, CameraDiagnosticsDump.fpsFromMinDurationNs(8_333_333L)!!, 0.05)
    }

    @Test
    fun `capabilityName maps known high-speed and logical multi-camera constants`() {
        assertEquals("CONSTRAINED_HIGH_SPEED_VIDEO", CameraDiagnosticsDump.capabilityName(9))
        assertEquals("LOGICAL_MULTI_CAMERA", CameraDiagnosticsDump.capabilityName(11))
        assertEquals("STREAM_USE_CASE", CameraDiagnosticsDump.capabilityName(19))
        assertEquals("CAP_99", CameraDiagnosticsDump.capabilityName(99))
    }
}
