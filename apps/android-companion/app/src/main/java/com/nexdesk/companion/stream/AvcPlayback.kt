package com.nexdesk.companion.stream

import android.graphics.SurfaceTexture
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaCodecList
import android.media.MediaFormat
import android.os.Build
import android.os.SystemClock
import android.view.Surface
import com.nexdesk.companion.data.NexDeskSignalingClient
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.io.IOException
import java.nio.ByteBuffer
import java.util.concurrent.atomic.AtomicLong

/** TextureView and the decoder can finish on different threads during a route or lifecycle change. */
internal class VideoTexture(private val texture: SurfaceTexture) {
    private var detached = false
    private var users = 0
    val lastDrawMs = AtomicLong()
    // These two fields are only used by the view on Main.
    var acceptDraws = false
    var firstDrawMs: Long? = null

    @Synchronized fun acquire(): Surface {
        check(!detached)
        return Surface(texture).also { users++ }
    }

    @Synchronized fun release(surface: Surface) {
        surface.release()
        if (--users == 0 && detached) texture.release()
    }

    @Synchronized fun detach() {
        detached = true
        if (users == 0) texture.release()
    }
}

private class AvcDecoder(private val surface: Surface) {
    private val info = MediaCodec.BufferInfo()
    private var codec: MediaCodec? = null
    private var config: Pair<ByteArray, ByteArray>? = null
    var width = 0
        private set
    var height = 0
        private set

    fun close() {
        codec?.release()
        codec = null
    }

    fun configure(packet: VideoPacket): Boolean {
        val sets = packet.parameterSets() ?: return false
        if (codec != null && width == packet.width && height == packet.height &&
            sets.first.contentEquals(config?.first) && sets.second.contentEquals(config?.second)) return true
        close()
        val mime = MediaFormat.MIMETYPE_VIDEO_AVC
        val format = MediaFormat.createVideoFormat(mime, packet.width, packet.height).apply {
            setByteBuffer("csd-0", ByteBuffer.wrap(sets.first))
            setByteBuffer("csd-1", ByteBuffer.wrap(sets.second))
            setInteger(MediaFormat.KEY_PRIORITY, 0)
        }
        val candidates = MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos.filter {
            !it.isEncoder && it.supportedTypes.contains(mime) && hardware(it) &&
                it.getCapabilitiesForType(mime).videoCapabilities.isSizeSupported(packet.width, packet.height)
        }
        for (candidate in candidates) {
            try {
                val decoder = MediaCodec.createByCodecName(candidate.name)
                codec = decoder
                decoder.configure(format, surface, null, 0)
                decoder.start()
                width = packet.width
                height = packet.height
                config = sets
                return true
            } catch (_: Exception) {
                close()
            }
        }
        throw IOException("设备没有可用的 H.264 硬件解码器")
    }

    private fun hardware(info: MediaCodecInfo): Boolean {
        if (Build.VERSION.SDK_INT >= 29) return info.isHardwareAccelerated
        val name = info.name.lowercase()
        return (name.startsWith("omx.") || name.startsWith("c2.")) &&
            !name.startsWith("omx.google.") && !name.startsWith("c2.android.") &&
            !name.startsWith("c2.google.") && !name.startsWith("omx.ffmpeg.") &&
            !name.startsWith("omx.pv.") && !name.contains(".sw.")
    }

    fun submit(packet: VideoPacket): Boolean {
        val decoder = codec ?: return false
        val index = decoder.dequeueInputBuffer(4_000)
        if (index < 0) return false
        val buffer = checkNotNull(decoder.getInputBuffer(index))
        buffer.clear()
        val length = packet.bytes.size - packet.offset
        check(length <= buffer.remaining()) { "H.264 帧超过解码缓冲区" }
        buffer.put(packet.bytes, packet.offset, length)
        decoder.queueInputBuffer(index, 0, length, packet.timestampMs * 1000L, 0)
        return true
    }

    fun drain() {
        val decoder = codec ?: return
        while (true) {
            val index = decoder.dequeueOutputBuffer(info, 0)
            if (index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) continue
            if (index < 0) return
            // Surface-backed output can be opaque. The codec flags identify control buffers.
            val controlFlags = MediaCodec.BUFFER_FLAG_CODEC_CONFIG or MediaCodec.BUFFER_FLAG_END_OF_STREAM
            decoder.releaseOutputBuffer(index, info.flags and controlFlags == 0)
        }
    }
}

internal suspend fun playAvc(
    client: NexDeskSignalingClient, feed: NexDeskSignalingClient.VideoFeed, texture: VideoTexture,
    onSize: (Int, Int) -> Unit
) = withContext(Dispatchers.Default) {
    val surface = texture.acquire()
    val decoder = AvcDecoder(surface)
    val started = SystemClock.elapsedRealtime()
    var lastKeyRequest = started
    var lastPacket = started
    val continuity = VideoContinuity()
    var reportedWidth = 0
    var reportedHeight = 0
    try {
        while (true) {
            currentCoroutineContext().ensureActive()
            decoder.drain()
            val time = SystemClock.elapsedRealtime()
            val lastDraw = texture.lastDrawMs.get()
            val idle = time - maxOf(started, lastDraw)
            val relay = feed.transport == "relay"
            if (VideoRecovery.shouldRestart(idle, lastDraw > 0L, relay)) throw IOException("H.264 未恢复出画")
            if (VideoRecovery.requestKey(idle, continuity.needsKey, time - lastKeyRequest, relay)) {
                client.requestVideoKey(feed)
                lastKeyRequest = time
            }
            // Drain the last output even if the desktop stops changing after this access unit.
            val packet = withTimeoutOrNull(if (time - lastPacket < 100L) 8L else 80L) {
                feed.frames.receive()
            } ?: continue
            lastPacket = time
            val sameSize = decoder.width == packet.width && decoder.height == packet.height
            if (!continuity.accept(packet, sameSize, decoder::configure)) continue
            if (reportedWidth != decoder.width || reportedHeight != decoder.height) {
                reportedWidth = decoder.width
                reportedHeight = decoder.height
                withContext(Dispatchers.Main.immediate) { onSize(reportedWidth, reportedHeight) }
            }
            if (!decoder.submit(packet)) continuity.inputDropped()
        }
    } finally {
        try { decoder.close() } finally { texture.release(surface) }
    }
}
