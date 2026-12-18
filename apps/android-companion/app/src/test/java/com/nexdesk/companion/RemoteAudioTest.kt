package com.nexdesk.companion

import com.nexdesk.companion.audio.*
import java.util.Base64
import kotlinx.coroutines.*
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class RemoteAudioTest {
    @Test fun pcmBounds() {
        for (rate in listOf(24000, 48000)) {
            val limit = rate * 120 / 500
            fun decode(size: Int) = decodePcm(Base64.getEncoder().encodeToString(ByteArray(size)), rate)
            assertEquals(limit, decode(limit).size)
            assertThrows(IllegalArgumentException::class.java) { decode(limit + 2) }
            assertThrows(IllegalArgumentException::class.java) { decode(3) }
            assertThrows(IllegalArgumentException::class.java) { decodePcm("!!!!", rate) }
        }
        assertArrayEquals(byteArrayOf(0, -128, -1, 127), decodePcm("AID/fw==", 48000))
    }

    @Test fun pendingPlayingAndEnded() = runBlocking {
        for (rate in listOf(24000, 48000)) {
            var reads = 0
            val calls = mutableListOf<String>()
            val player = RemoteAudioPlayer(Any(), this, { _, method, _ ->
                when (method) {
                    "audio.status" -> JSONObject().put("available", true)
                    "audio.start" -> JSONObject().put("streamId", "stream").apply {
                        if (rate == 48000) put("sampleRate", rate)
                    }
                    "audio.read" -> when (reads++) {
                        0 -> JSONObject().put("state", "pending")
                        1 -> JSONObject().put("state", "playing").put("pcmBase64", "AAE=")
                        else -> JSONObject().put("state", "ended").put("reason", "denied")
                    }
                    else -> error(method)
                }
            }, { _, stream -> calls.add(stream) }, { actual ->
                assertEquals(rate, actual)
                object : PcmOutput {
                    override fun write(bytes: ByteArray) { calls.add(bytes.joinToString()) }
                    override fun close() { calls.add("close") }
                }
            })
            player.start("s", false)
            assertEquals("等待确认", player.state.value.label)
            coroutineContext.job.children.toList().joinAll()
            assertEquals(listOf("0, 1", "close", "stream"), calls)
            assertTrue(player.state.value.notice!!.contains("拒绝"))
        }
    }

    @Test fun pauseDuringStartStopsLateStreamExactlyOnce() = runBlocking {
        val pending = CompletableDeferred<JSONObject>()
        val stopped = mutableListOf<String>()
        val player = RemoteAudioPlayer(Any(), this, { _, method, _ ->
            when (method) {
                "audio.status" -> JSONObject().put("available", true)
                "audio.start" -> pending.await()
                else -> error(method)
            }
        }, { _, stream -> stopped.add(stream) })
        player.start("s", true)
        yield()
        player.stop("s")
        pending.complete(JSONObject().put("streamId", "late"))
        coroutineContext.job.children.toList().joinAll()
        player.stop("s")
        assertEquals(listOf("late"), stopped)
    }
}
