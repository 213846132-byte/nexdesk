package com.nexdesk.companion.audio

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack
import java.util.Base64
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import org.json.JSONObject

internal interface PcmOutput : AutoCloseable {
    fun write(bytes: ByteArray)
}

internal fun decodePcm(encoded: String, rate: Int): ByteArray {
    require(rate == 24000 || rate == 48000)
    val limit = rate * 120 / 500
    require(encoded.length <= limit / 3 * 4)
    return Base64.getDecoder().decode(encoded).also {
        require(it.size <= limit && it.size % 2 == 0)
    }
}

private class TrackOutput(rate: Int) : PcmOutput {
    private val mono = AudioFormat.CHANNEL_OUT_MONO
    private val pcm = AudioFormat.ENCODING_PCM_16BIT
    private val track = AudioTrack.Builder()
        .setAudioAttributes(AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA)
            .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).build())
        .setAudioFormat(AudioFormat.Builder().setSampleRate(rate).setChannelMask(mono).setEncoding(pcm).build())
        .setTransferMode(AudioTrack.MODE_STREAM)
        .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
        .setBufferSizeInBytes(maxOf(AudioTrack.getMinBufferSize(rate, mono, pcm), rate * 120 / 500))
        .build()

    override fun write(bytes: ByteArray) {
        if (track.playState != AudioTrack.PLAYSTATE_PLAYING) track.play()
        val written = track.write(bytes, 0, bytes.size, AudioTrack.WRITE_NON_BLOCKING)
        check(written >= 0)
        if (written < bytes.size) {
            // Drop stale queued frames instead of growing latency behind the live edge.
            track.pause()
            track.flush()
            track.play()
            check(track.write(bytes, 0, bytes.size, AudioTrack.WRITE_NON_BLOCKING) == bytes.size)
        }
    }

    override fun close() {
        try {
            track.pause()
            track.flush()
        } finally {
            track.release()
        }
    }
}

internal data class AudioState(val session: String? = null, val label: String = "声音关", val notice: String? = null)

// The same lock as session transitions ensures stop is queued before session.close.
internal class RemoteAudioPlayer(
    private val lock: Any,
    private val scope: CoroutineScope,
    private val rpc: suspend (String, String, JSONObject) -> JSONObject,
    private val stopRemote: (String, String) -> Unit,
    private val output: (Int) -> PcmOutput = ::TrackOutput
) {
    private class Playback(val id: String) {
        var stream: String? = null
        var sink: PcmOutput? = null
    }

    private var current: Playback? = null
    private val status = MutableStateFlow(AudioState())
    val state = status.asStateFlow()

    fun stop(id: String? = null) = synchronized(lock) {
        val p = current ?: return@synchronized
        if (id == null || p.id == id) finish(p)
    }

    private fun finish(p: Playback, notice: String? = null) {
        if (current !== p) return
        current = null
        status.value = AudioState(notice = notice)
        runCatching { p.sink?.close() }
        p.stream?.let { stopRemote(p.id, it) }
    }

    fun start(id: String, owned: Boolean) = synchronized(lock) {
        stop()
        val p = Playback(id)
        current = p
        val waiting = AudioState(id, if (owned) "连接声音" else "等待确认")
        status.value = waiting
        // Let a late start reply settle so a stop during negotiation cannot orphan its stream.
        scope.launch {
            try {
                check(rpc(id, "audio.status", JSONObject()).optBoolean("available")) { "被控端不支持系统声音" }
                if (synchronized(lock) { current !== p }) return@launch
                val start = rpc(id, "audio.start", JSONObject().put("sampleRate", 48000))
                val stream = start.getString("streamId").also { require(it.isNotBlank()) }
                synchronized(lock) {
                    if (current !== p) {
                        stopRemote(id, stream)
                        return@launch
                    }
                    p.stream = stream
                }
                val rate = if (start.has("sampleRate")) start.getInt("sampleRate") else 24000
                require(rate == 24000 || rate == 48000)
                while (synchronized(lock) { current === p }) {
                    val reply = rpc(id, "audio.read", JSONObject().put("streamId", stream))
                    val wait = synchronized(lock) {
                        if (current !== p) return@launch
                        when (reply.getString("state")) {
                            "pending" -> {
                                status.value = waiting
                                160L
                            }
                            "playing" -> {
                                val bytes = decodePcm(reply.getString("pcmBase64"), rate)
                                if (bytes.isNotEmpty()) {
                                    val sink = p.sink ?: output(rate).also { p.sink = it }
                                    sink.write(bytes)
                                }
                                status.value = AudioState(id, "声音开")
                                12L
                            }
                            "ended" -> {
                                finish(p, when (reply.optString("reason")) {
                                    "denied" -> "被控端拒绝共享系统声音"
                                    "expired" -> "系统声音共享已到期"
                                    "stopped" -> "被控端已停止共享系统声音"
                                    else -> "被控端无法采集系统声音"
                                })
                                return@launch
                            }
                            else -> error("声音协议异常")
                        }
                    }
                    delay(wait)
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                synchronized(lock) { finish(p, "声音播放失败：${e.message.orEmpty().take(80)}") }
            } finally {
                synchronized(lock) { finish(p) }
            }
        }
        Unit
    }
}
