package com.nexdesk.companion

import android.content.SharedPreferences
import com.nexdesk.companion.data.LocalStore
import com.nexdesk.companion.data.NexDeskSignalingClient
import com.nexdesk.companion.data.SavedHost
import java.io.IOException
import java.lang.reflect.Proxy
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.ConcurrentHashMap
import kotlin.coroutines.CoroutineContext
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.async
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.withTimeoutOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString
import okio.ByteString.Companion.toByteString
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class CompanionRecoveryTest {
    private suspend fun Harness.gameSocket(): TestSocket {
        val socket = connect()
        socket.authenticate()
        client.connectOwned("desktop")
        socket.ready(socket.sent("session.connect_owned"), "game", control = true)
        return socket
    }

    private fun Harness.sendEdge(kind: String, epoch: Long = client.inputEpoch.value) {
        val event = JSONObject().put("kind", kind)
        if (kind == "key") event.put("scan", 17).put("down", true)
        if (kind == "move_rel") event.put("dx", 1).put("dy", 0)
        client.sendInput("game", "relay", listOf(event), epoch)
    }

    private fun kindOf(frame: JSONObject) = frame.getJSONObject("params").getJSONArray("events")
        .getJSONObject(0).getString("kind")

    @Test fun fullWindowDropsMotionAndFencesOldProducer() = scenario {
        val socket = gameSocket()
        val epoch = client.inputEpoch.value
        sendEdge("key")
        repeat(30) { sendEdge("move_rel") }
        assertEquals("key", kindOf(socket.nextMessage()))
        repeat(23) { assertEquals("move_rel", kindOf(socket.nextMessage())) }
        val cleanup = socket.nextMessage()
        assertEquals("release", kindOf(cleanup))
        socket.reply(cleanup, JSONObject().put("ok", true))
        sendEdge("key", epoch)
        client.closeSession("game")
        assertEquals("session.close", socket.nextMessage().getString("type"))
    }

    @Test fun rejectedWriteRetriesOnlyCleanup() = scenario {
        val socket = gameSocket()
        socket.rejectWrites = true
        sendEdge("key")
        socket.rejectWrites = false
        assertEquals("release", kindOf(socket.nextMessage()))
    }

    @Test fun failedDirectPressIsNeverReplayedOnRelay() = scenario {
        val signal = connect()
        signal.authenticate()
        client.connectOwned("desktop")
        signal.ready(signal.sent("session.connect_owned"), "game", direct = true, control = true)
        val direct = sockets.opened.receive()
        direct.message(JSONObject().put("type", "direct.authed").put("sessionId", "game").put("ok", true))
        client.session.first { it?.transport == "direct-lan" }
        direct.rejectWrites = true
        client.sendInput("game", "direct-lan", listOf(JSONObject().put("kind", "key").put("down", true).put("scan", 17)))
        assertEquals("release", kindOf(signal.sentRpc("input.state")))
        assertEquals("relay", client.session.value?.transport)
    }

    @Test fun rejectedRpcTriggersCleanup() = scenario {
        val socket = gameSocket()
        sendEdge("key")
        socket.reply(socket.nextMessage(), JSONObject().put("ok", false))
        assertEquals("release", kindOf(socket.nextMessage()))
    }

    @Test fun lostReleaseTimesOutAndLateSuccessCannotClearNewPress() = scenario {
        val socket = gameSocket()
        val ok = JSONObject().put("ok", true)
        sendEdge("key")
        socket.reply(socket.nextMessage(), ok)
        sendEdge("release")
        val lost = socket.nextMessage()
        val retry = socket.nextMessage()
        assertEquals("release", kindOf(retry))
        socket.reply(retry, ok)
        sendEdge("key")
        socket.reply(socket.nextMessage(), ok)
        socket.reply(lost, ok)
        client.closeSession("game")
        assertEquals("release", kindOf(socket.nextMessage()))
    }

    @Test fun audioStopsBeforeSessionClose() = scenario {
        val socket = gameSocket()
        client.audio.start("game", true)
        socket.reply(socket.sentRpc("audio.status"), JSONObject().put("available", true))
        val start = socket.sentRpc("audio.start")
        assertEquals(48000, start.getJSONObject("params").getInt("sampleRate"))
        socket.reply(start, JSONObject().put("streamId", "music"))
        socket.sentRpc("audio.read")
        client.closeSession("game")
        val stop = socket.nextMessage()
        assertEquals("audio.stop", stop.getString("method"))
        assertEquals("music", stop.getJSONObject("params").getString("streamId"))
        assertEquals("session.close", socket.nextMessage().getString("type"))
    }

    @Test
    fun stateProbeIsSessionBoundAndReleasePrecedesClose() = scenario {
        val socket = connect()
        socket.authenticate()
        client.connectOwned("desktop")
        socket.ready(socket.sent("session.connect_owned"), "game", control = true)
        val probe = async { client.probeInput("game") }
        val request = socket.sentRpc("input.state")
        fun kind(frame: JSONObject) = frame.getJSONObject("params").getJSONArray("events")
            .getJSONObject(0).getString("kind")
        assertEquals("probe", kind(request))
        socket.reply(request, JSONObject().put("ok", true).put("capabilities",
            JSONObject().put("relativeMove", true).put("xButtons", true)))
        assertTrue(probe.await()?.sides == true)
        val down = listOf(JSONObject().put("kind", "key").put("scan", 17).put("down", true))
        client.sendInput("old", "relay", down)
        client.sendInput("game", "direct-lan", down)
        client.sendInput("game", "relay", down)
        assertEquals("key", kind(socket.sentRpc("input.state")))
        client.closeSession("game")
        assertEquals("release", kind(socket.nextMessage()))
        assertEquals("session.close", socket.nextMessage().getString("type"))
    }

    @Test
    fun networkLossClearsSessionAndFailsPendingRpcBeforeNewAuthentication() = scenario {
        val old = connect()
        old.authenticate()
        client.connectOwned("desktop")
        old.ready(old.sent("session.connect_owned"), "old")
        val pending = async { client.rpcSuspend("sys.info", expectedSessionId = "old") }
        old.sentRpc("sys.info")

        client.networkChanged(false)

        assertFalse(client.connected.value)
        assertNull(client.session.value)
        assertTrue(old.cancelled)
        assertTrue(pending.await().isFailure)
        assertNull(withTimeoutOrNull(60) { sockets.opened.receive() })

        client.networkChanged(true)
        val fresh = sockets.opened.receive()
        old.authenticate()
        assertFalse(client.connected.value)
        fresh.authenticate()
        val resume = fresh.sent("session.connect_owned")
        assertEquals("desktop", resume.getString("deviceId"))
        assertEquals("view_screen", resume.getJSONArray("requestedScopes").getString(0))
        assertEquals(1, resume.getJSONArray("requestedScopes").length())
        fresh.ready(resume, "new")

        assertEquals("new", client.session.value?.sessionId)
        assertTrue(client.sendHotkey(listOf("enter"), "old").isFailure)
        assertTrue(client.sendHotkey(listOf("enter"), "new").isFailure)
        client.closeSession("old")
        assertEquals("new", client.session.value?.sessionId)
    }

    @Test
    fun sleepAndRepeatedCallbacksDoNotReplayAssistOrResurrectAfterDisconnect() = scenario {
        val old = connect()
        old.authenticate()
        client.connectAssist("123456789", "000000")
        old.ready(old.sent("session.connect_assist"), "assist")
        client.resumedAfterSleep()
        old.fail()
        val fresh = sockets.opened.receive()
        fresh.authenticate()
        assertNull(withTimeoutOrNull(60) { fresh.sent("session.connect_assist") })
        assertNull(client.session.value)

        fresh.fail()
        client.disconnect()
        client.networkChanged(true)
        fresh.authenticate()
        assertNull(withTimeoutOrNull(100) { sockets.opened.receive() })
        assertFalse(client.connected.value)
    }

    @Test
    fun scheduledRetryCannotReplaceExplicitConnectionAndLateReadyIsRejected() = scenario {
        val old = connect()
        old.authenticate()
        client.connectOwned("desktop")
        val firstRequest = old.sent("session.connect_owned")
        client.connectOwned("desktop")
        val newRequest = old.sent("session.connect_owned")
        old.ready(firstRequest, "obsolete")
        assertEquals("obsolete", old.sent("session.close").getString("sessionId"))
        assertNull(client.session.value)
        old.ready(newRequest, "current")

        old.fail()
        val fresh = connect("wss://other.example/ws")
        old.fail()
        fresh.authenticate()
        assertNull(withTimeoutOrNull(100) { sockets.opened.receive() })
        assertNull(withTimeoutOrNull(60) { fresh.sent("session.connect_owned") })
        assertTrue(client.connected.value)
        assertNull(client.session.value)
    }

    @Test
    fun trustedRecoveryRequiresCurrentServerAndSameTrustGrant() = scenario {
        val old = connect()
        old.authenticate()
        val server = old.request().url.toString()
        client.store.upsertSavedHost(SavedHost(
            "desktop", "Desktop", "desktop", "trust", "test-trust-token",
            listOf("view_screen", "input_control"), 0, signalingServer = server
        ))
        client.store.upsertSavedHost(SavedHost(
            "legacy", "Legacy", "legacy", "old-trust", "test-legacy-token", listOf("view_screen"), 0
        ))
        client.refreshAll()
        assertEquals(1, old.sent("devices.query_trusted").getJSONArray("credentials").length())
        client.connectTrusted("desktop")
        old.ready(old.sent("session.connect_trusted"), "trusted")

        old.fail()
        val fresh = sockets.opened.receive()
        fresh.authenticate(owner = false)
        val resume = fresh.sent("session.connect_trusted")
        assertEquals("test-trust-token", resume.getString("trustToken"))
        assertEquals(1, resume.getJSONArray("requestedScopes").length())
        fresh.ready(resume, "trusted-new")
        assertEquals("trusted-new", client.session.value?.sessionId)

        client.removeSavedHost("desktop")
        fresh.fail()
        val afterRemoval = sockets.opened.receive()
        afterRemoval.authenticate(owner = false)
        assertNull(withTimeoutOrNull(60) { afterRemoval.sent("session.connect_trusted") })
        assertNull(client.session.value)

        client.store.upsertSavedHost(SavedHost(
            "desktop", "Desktop", "desktop", "other-grant", "test-bound-token",
            listOf("view_screen"), 0, signalingServer = server
        ))
        val other = connect("wss://other.example/ws")
        other.authenticate(owner = false)
        client.connectTrusted("desktop")
        client.connectTrusted("legacy")
        assertNull(withTimeoutOrNull(60) { other.nextMessage() })
    }

    @Test
    fun relayRetryDropsOldFramesAndLateStartReplyCannotActivateAnOldFeed() = scenario {
        val socket = connect()
        socket.authenticate()
        client.connectOwned("desktop")
        socket.ready(socket.sent("session.connect_owned"), "session")
        val oldFeed = NexDeskSignalingClient.VideoFeed("session", "relay")
        val old = async { runCatching { client.startVideo(oldFeed, 0, 1280, 30, 3500) } }
        val firstRequest = socket.sentRpc("video.start")
        val newFeed = NexDeskSignalingClient.VideoFeed("session", "relay")
        val fresh = async { client.startVideo(newFeed, 1, 1280, 30, 3500) }
        val secondRequest = socket.sentRpc("video.start")

        socket.videoReply(firstRequest)
        socket.relayFrame("session", 3)
        assertTrue(old.await().isFailure)
        assertTrue(oldFeed.frames.tryReceive().isClosed)
        assertTrue(newFeed.frames.tryReceive().isFailure)
        assertEquals(1, secondRequest.getJSONObject("params").getInt("displayIndex"))
        client.stopVideo(oldFeed)
        assertEquals(oldFeed.streamId, socket.sentRpc("video.stop").getJSONObject("params").getString("streamId"))

        socket.videoReply(secondRequest)
        socket.relayFrame("other-session", 4)
        socket.relayFrame("session", 5)
        fresh.await()
        assertEquals(5L, newFeed.frames.receive().sequence)
        socket.relayFrame("session", 6)
        socket.fail()
        assertTrue(newFeed.frames.tryReceive().isClosed)
    }

    @Test
    fun directFramesWaitForMediaSocketFenceAndDirectDropFallsBackToRelay() = scenario {
        val signal = connect()
        signal.authenticate()
        client.connectOwned("desktop")
        signal.ready(signal.sent("session.connect_owned"), "session", direct = true)
        val direct = sockets.opened.receive()
        direct.message(JSONObject().put("type", "direct.authed").put("sessionId", "session").put("ok", true))
        client.session.first { it?.transport == "direct-lan" }
        val feed = NexDeskSignalingClient.VideoFeed("session", "direct-lan")
        val start = async { client.startVideo(feed, 0, 1280, 60, 8000) }
        val request = signal.sentRpc("video.start")
        direct.binary(directPacket(1))
        assertTrue(feed.frames.tryReceive().isFailure)
        signal.videoReply(request)
        val barrier = direct.sentRpc("video.keyframe")
        direct.binary(directPacket(2))
        assertTrue(feed.frames.tryReceive().isFailure)
        direct.reply(barrier, JSONObject().put("ok", true))
        direct.binary(directPacket(3))
        start.await()
        assertEquals(3L, feed.frames.receive().timestampMs)

        direct.fail()
        assertTrue(client.connected.value)
        assertEquals("relay", client.session.value?.transport)
        assertTrue(feed.frames.tryReceive().isClosed)
        val relay = NexDeskSignalingClient.VideoFeed("session", "relay")
        val retry = async { client.startVideo(relay, 0, 1280, 30, 3500) }
        val next = signal.sentRpc("video.start")
        signal.relayFrame("session", 4)
        assertTrue(relay.frames.tryReceive().isFailure)
        signal.videoReply(next)
        signal.relayFrame("session", 5)
        retry.await()
        assertEquals(5L, relay.frames.receive().timestampMs)
    }

    @Test
    fun failedCloseSendDoesNotReopenClosedDesktop() = scenario {
        val socket = connect()
        socket.authenticate()
        client.connectOwned("desktop")
        socket.ready(socket.sent("session.connect_owned"), "desktop-session")
        socket.rejectWrites = true

        client.closeSession("desktop-session")

        assertNull(client.session.value)
        val fresh = sockets.opened.receive()
        fresh.authenticate()
        assertNull(withTimeoutOrNull(60) { fresh.sent("session.connect_owned") })
    }

    @Test
    fun lateDisplayQueryDoesNotRestoreRemovedMonitor() = scenario {
        val socket = connect()
        socket.authenticate()
        client.connectOwned("desktop")
        socket.ready(socket.sent("session.connect_owned"), "desktop-session")
        val prior = async { client.queryDisplays("desktop-session") }
        val priorRequest = socket.sentRpc("screen.displays")
        val latest = async { client.queryDisplays("desktop-session") }
        val latestRequest = socket.sentRpc("screen.displays")
        socket.displays(latestRequest, 0)
        latest.await().getOrThrow()
        socket.displays(priorRequest, 1)
        prior.await().getOrThrow()

        assertEquals(listOf(0), client.displays.value.map { it.index })
    }

    private class Harness(override val coroutineContext: CoroutineContext) : CoroutineScope {
        val sockets = TestSockets()
        val client = NexDeskSignalingClient(
            LocalStore(memoryPreferences()), OkHttpClient(), sockets, retryDelayMs = 45, elapsedMs = { 100L }
        )

        suspend fun connect(url: String = "wss://test.example/ws"): TestSocket {
            assertTrue(client.connect(url, "owner", "Test Android"))
            return sockets.opened.receive()
        }
    }

    private fun scenario(block: suspend Harness.() -> Unit) {
        runBlocking {
            withTimeout(5000) {
                val harness = Harness(coroutineContext)
                try {
                    harness.block()
                } finally {
                    harness.client.disconnect()
                }
            }
        }
    }

    private class TestSockets : WebSocket.Factory {
        val opened = Channel<TestSocket>(Channel.UNLIMITED)

        override fun newWebSocket(request: Request, listener: WebSocketListener): WebSocket =
            TestSocket(request, listener).also { check(opened.trySend(it).isSuccess) }
    }

    private class TestSocket(private val request: Request, private val listener: WebSocketListener) : WebSocket {
        private val outbound = Channel<JSONObject>(Channel.UNLIMITED)
        var rejectWrites = false
        var cancelled = false
            private set

        override fun request(): Request = request
        override fun queueSize(): Long = 0
        override fun send(text: String): Boolean = !rejectWrites && outbound.trySend(JSONObject(text)).isSuccess
        override fun send(bytes: ByteString): Boolean = error("Unexpected outbound binary data")
        override fun close(code: Int, reason: String?): Boolean = true
        override fun cancel() { cancelled = true }

        fun fail() = listener.onFailure(this, IOException("simulated disconnect"), null)
        fun message(value: JSONObject) = listener.onMessage(this, value.toString())
        fun binary(bytes: ByteString) = listener.onMessage(this, bytes)

        suspend fun nextMessage(): JSONObject = outbound.receive()

        suspend fun sent(type: String): JSONObject {
            for (value in outbound) if (value.optString("type") == type) return value
            error("Socket output closed")
        }

        suspend fun sentRpc(method: String): JSONObject {
            while (true) {
                val value = sent("rpc.request")
                if (value.optString("method") == method) return value
            }
        }

        fun authenticate(owner: Boolean = true) =
            message(JSONObject().put("type", "controller.authed").put("hasOwnerAccess", owner))

        fun ready(request: JSONObject, sessionId: String, direct: Boolean = false, control: Boolean = false) {
            val response = JSONObject().put("type", "session.ready")
                .put("requestId", request.getString("requestId")).put("sessionId", sessionId)
                .put("device", JSONObject().put("deviceId", "desktop").put("name", "Desktop"))
                .put("grantedScopes", JSONArray(listOf("view_screen")))
            if (control) {
                response.getJSONObject("device").put("platform", "win32")
                response.getJSONArray("grantedScopes").put("input_control")
            }
            if (direct) {
                val endpoint = JSONObject().put("kind", "ipv4_lan").put("host", "192.0.2.10").put("port", 9999)
                response.put("directToken", "test-direct-token").put("directEndpoints", JSONArray().put(endpoint))
            }
            message(response)
        }

        fun reply(request: JSONObject, result: JSONObject) =
            message(JSONObject().put("type", "rpc.response").put("requestId", request.getString("requestId"))
                .put("sessionId", request.getString("sessionId")).put("ok", true).put("result", result))

        fun displays(request: JSONObject, index: Int) {
            val display = JSONObject().put("index", index).put("primary", true).put("x", 0).put("y", 0)
                .put("width", 1280).put("height", 720)
            reply(request, JSONObject().put("displays", JSONArray().put(display)))
        }

        fun videoReply(request: JSONObject) = reply(request,
            JSONObject().put("ok", true).put("codec", "h264")
                .put("streamId", request.getJSONObject("params").getString("streamId")))

        fun relayFrame(sessionId: String, sequence: Long) =
            message(JSONObject().put("type", "video.frame").put("sessionId", sessionId).put("seq", sequence)
                .put("width", 640).put("height", 360).put("keyFrame", true).put("timestampMs", sequence)
                .put("dataBase64", "AQ=="))
    }

    private companion object {
        fun directPacket(timestamp: Int): ByteString = ByteBuffer.allocate(18).putInt(0x4e585631)
            .order(ByteOrder.LITTLE_ENDIAN).put(1).putShort(640).putShort(360)
            .putInt(timestamp).putInt(1).put(1).array().toByteString()

        // Only the SharedPreferences calls made by LocalStore are needed in the JVM test.
        fun memoryPreferences(): SharedPreferences {
            val values = ConcurrentHashMap<String, String>()
            val editor = Proxy.newProxyInstance(SharedPreferences.Editor::class.java.classLoader,
                arrayOf(SharedPreferences.Editor::class.java)) { proxy, method, args ->
                when (method.name) {
                    "putString" -> proxy.also { values[args[0] as String] = args[1] as String }
                    "apply" -> null
                    else -> error("Unexpected write ${method.name}")
                }
            } as SharedPreferences.Editor
            return Proxy.newProxyInstance(SharedPreferences::class.java.classLoader,
                arrayOf(SharedPreferences::class.java)) { _, method, args ->
                when (method.name) {
                    "getString" -> values[args[0] as String] ?: args[1]
                    "edit" -> editor
                    else -> error("Unexpected read ${method.name}")
                }
            } as SharedPreferences
        }
    }
}
