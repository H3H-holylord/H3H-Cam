package com.h3h.s8cam

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class OtaUpdaterTest {

    @Test
    fun `isNewerVersion compares semantic versions numerically`() {
        assertTrue(OtaUpdater.isNewerVersion("5.0.4", "v5.0.5"))
        assertTrue(OtaUpdater.isNewerVersion("5.0.4", "5.0.10"))
        assertTrue(OtaUpdater.isNewerVersion("5.0.9", "5.1.0"))
        assertTrue(OtaUpdater.isNewerVersion("5.9.9", "6.0.0"))
        assertFalse(OtaUpdater.isNewerVersion("5.0.4", "v5.0.4"))
        assertFalse(OtaUpdater.isNewerVersion("5.0.10", "5.0.4"))
        assertFalse(OtaUpdater.isNewerVersion("5.0.4", "invalid"))
    }

    @Test
    fun `parseSha256Sums extracts matching hash case-insensitively and ignores other entries`() {
        val sums = """
            # H3H Cam checksums
            5ba806cad9caac0ce1b5f4e13a9bb38a78677e989623dc402da1f01410447ac1  H3H-Cam-5.0.4-Portable.zip
            736E18BA2509C5F5E1B7DAC735A88A3284FB718D0F31DA1924574DF29E4D9201 *H3H-Cam-5.0.4.apk
        """.trimIndent()
        assertEquals(
            "736e18ba2509c5f5e1b7dac735a88a3284fb718d0f31da1924574df29e4d9201",
            OtaUpdater.parseSha256Sums(sums, "H3H-Cam-5.0.4.apk")
        )
        assertNull(OtaUpdater.parseSha256Sums(sums, "H3H-Cam-5.0.5.apk"))
    }

    @Test
    fun `isTrustedDownloadUrl allows only official GitHub repo and asset hosts`() {
        assertTrue(OtaUpdater.isTrustedDownloadUrl("https://github.com/H3H-holylord/H3H-Cam/releases/download/v5.0.5/H3H-Cam-5.0.5.apk"))
        assertTrue(OtaUpdater.isTrustedDownloadUrl("https://objects.githubusercontent.com/github-production-release-asset-123/test.apk"))
        assertTrue(OtaUpdater.isTrustedDownloadUrl("https://release-assets.githubusercontent.com/github-production-release-asset-123/test.apk"))
        assertFalse(OtaUpdater.isTrustedDownloadUrl("https://evil.example.com/H3H-Cam-5.0.5.apk"))
        assertFalse(OtaUpdater.isTrustedDownloadUrl("https://github.com/other-user/H3H-Cam/releases/download/v5.0.5/H3H-Cam-5.0.5.apk"))
    }
}
