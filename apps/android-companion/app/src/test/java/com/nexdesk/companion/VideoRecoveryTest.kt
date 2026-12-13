package com.nexdesk.companion

import com.nexdesk.companion.stream.VideoRecovery
import org.junit.Assert.*
import org.junit.Test

class VideoRecoveryTest {
    @Test fun coldDecoderKeepsItsDeadline() {
        for (relay in listOf(true, false)) {
            assertFalse(VideoRecovery.shouldRestart(4999, false, relay))
            assertTrue(VideoRecovery.shouldRestart(5000, false, relay))
        }
    }

    @Test fun recoverDirectBeforeRelayAndResetAfterDrawing() {
        assertFalse(VideoRecovery.shouldRestart(1249, true, false))
        assertTrue(VideoRecovery.shouldRestart(1250, true, false))
        assertFalse(VideoRecovery.shouldRestart(1250, true, true))
        assertTrue(VideoRecovery.shouldRestart(1800, true, true))
        assertFalse(VideoRecovery.shouldRestart(0, true, true))
    }

    @Test fun keyRequestsAreEarlyAndRateLimited() {
        for (relay in listOf(true, false)) {
            val interval = if (relay) 550L else 350L
            assertFalse(VideoRecovery.requestKey(10, false, 3000, relay))
            assertFalse(VideoRecovery.requestKey(3000, true, interval - 1, relay))
            assertTrue(VideoRecovery.requestKey(10, true, interval, relay))
            assertTrue(VideoRecovery.requestKey(interval, false, interval, relay))
            assertFalse(VideoRecovery.shouldRestart(interval * 3, true, relay))
        }
    }
}
