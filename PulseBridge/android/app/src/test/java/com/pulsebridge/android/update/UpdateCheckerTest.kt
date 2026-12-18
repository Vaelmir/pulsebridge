package com.pulsebridge.android.update

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class UpdateCheckerTest {
    @Test
    fun parsesSemverWithOptionalV() {
        assertEquals(Triple(1, 2, 3), UpdateChecker.parseSemver("v1.2.3"))
        assertEquals(Triple(1, 2, 3), UpdateChecker.parseSemver("1.2.3"))
    }

    @Test
    fun rejectsIncompleteSemver() {
        assertNull(UpdateChecker.parseSemver("1.2"))
        assertNull(UpdateChecker.parseSemver(""))
        assertNull(UpdateChecker.parseSemver(null))
    }

    @Test
    fun detectsNewerVersions() {
        assertTrue(UpdateChecker.isNewer(Triple(1, 1, 1), Triple(1, 1, 0)))
        assertTrue(UpdateChecker.isNewer(Triple(1, 2, 0), Triple(1, 1, 9)))
        assertFalse(UpdateChecker.isNewer(Triple(1, 1, 0), Triple(1, 1, 0)))
        assertFalse(UpdateChecker.isNewer(Triple(1, 0, 9), Triple(1, 1, 0)))
    }

    @Test
    fun parsesSha256SumsLines() {
        val hash = "a".repeat(64)
        val text = "$hash  PulseBridge.apk\n" +
            "1111111111111111111111111111111111111111111111111111111111111111  PulseBridge.exe\n"
        assertEquals(hash, UpdateChecker.parseSha256(text, "PulseBridge.apk"))
    }

    @Test
    fun parsesStarredBinaryLine() {
        val hash = "b".repeat(64)
        val text = "$hash *PulseBridge.apk"
        assertEquals(hash, UpdateChecker.parseSha256(text, "PulseBridge.apk"))
    }

    @Test
    fun ignoresOtherFilesAndInvalidHashes() {
        val text = "${"c".repeat(64)}  PulseBridge.exe\n"
        assertNull(UpdateChecker.parseSha256(text, "PulseBridge.apk"))
        assertNull(UpdateChecker.parseSha256("short  PulseBridge.apk", "PulseBridge.apk"))
    }
}