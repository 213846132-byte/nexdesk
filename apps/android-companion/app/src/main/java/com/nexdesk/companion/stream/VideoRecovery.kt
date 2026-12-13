package com.nexdesk.companion.stream

internal object VideoRecovery {
    const val ROUTE_GRACE_MS = 120L
    const val RETRY_DELAY_MS = 80L

    // Decoder startup can be slow. Once rendering, use actual texture updates as the clock,
    // even if the network continues delivering undecodable packets.
    fun shouldRestart(idleMs: Long, rendered: Boolean, relay: Boolean): Boolean =
        idleMs >= when {
            !rendered -> 5000L
            relay -> 1800L
            else -> 1250L
        }

    fun requestKey(idleMs: Long, lostReference: Boolean, sinceRequestMs: Long, relay: Boolean): Boolean {
        val interval = if (relay) 550L else 350L
        return sinceRequestMs >= interval && (lostReference || idleMs >= interval)
    }
}
