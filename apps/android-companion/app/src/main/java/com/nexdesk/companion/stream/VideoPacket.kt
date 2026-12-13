package com.nexdesk.companion.stream

import org.json.JSONObject
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.Base64

internal class VideoContinuity {
    private var previous = -1L
    var needsKey = true
        private set

    fun accept(packet: VideoPacket, sameSize: Boolean, configureKey: (VideoPacket) -> Boolean): Boolean {
        if (packet.sequence <= previous) return false
        if (packet.sequence != previous + 1 || !sameSize) needsKey = true
        previous = packet.sequence
        if (packet.key) needsKey = !configureKey(packet)
        return !needsKey
    }

    fun inputDropped() { needsKey = true }
}

internal data class VideoPacket(
    val bytes: ByteArray, val offset: Int, val key: Boolean,
    val width: Int, val height: Int, val timestampMs: Long, val sequence: Long
) {
    companion object {
        private const val HEADER = 17
        private const val LIMIT = 8 * 1024 * 1024

        fun direct(bytes: ByteArray, sequence: Long): VideoPacket? {
            if (bytes.size !in (HEADER + 1)..(HEADER + LIMIT)) return null
            val b = ByteBuffer.wrap(bytes)
            if (b.int != 0x4e585631) return null
            b.order(ByteOrder.LITTLE_ENDIAN)
            val key = b.get().toInt() and 1 != 0
            val width = b.short.toInt() and 0xffff
            val height = b.short.toInt() and 0xffff
            val timestamp = b.int.toLong() and 0xffffffffL
            if (width == 0 || height == 0 || b.int != bytes.size - HEADER) return null
            return VideoPacket(bytes, HEADER, key, width, height, timestamp, sequence)
        }

        fun relay(json: JSONObject): VideoPacket? {
            val width = json.optInt("width")
            val height = json.optInt("height")
            val timestamp = json.optLong("timestampMs", -1L)
            val seq = json.optLong("seq", -1L)
            val key = json.opt("keyFrame") as? Boolean ?: return null
            val encoded = json.opt("dataBase64") as? String ?: return null
            if (width !in 1..65535 || height !in 1..65535 || timestamp !in 0..0xffffffffL ||
                seq < 0 || encoded.length !in 1..(4 * ((LIMIT + 2) / 3))) return null
            val bytes = try { Base64.getDecoder().decode(encoded) } catch (_: IllegalArgumentException) { return null }
            if (bytes.size !in 1..LIMIT) return null
            return VideoPacket(bytes, 0, key, width, height, timestamp, seq)
        }
    }

    // The host includes SPS and PPS in every Annex B IDR access unit.
    fun parameterSets(): Pair<ByteArray, ByteArray>? {
        var start = -1
        var sps: ByteArray? = null
        var pps: ByteArray? = null
        var zeros = 0
        fun finish(end: Int) {
            if (start < 0 || start >= end) return
            val type = bytes[start].toInt() and 31
            if (type == 7 || type == 8) {
                val csd = ByteArray(4 + end - start)
                csd[3] = 1
                bytes.copyInto(csd, 4, start, end)
                if (type == 7) sps = csd else pps = csd
            }
        }
        for (i in offset until bytes.size) {
            val value = bytes[i].toInt()
            if (value == 1 && zeros >= 2) {
                finish(i - zeros)
                start = i + 1
                if (sps != null && pps != null) break
            }
            zeros = if (value == 0) zeros + 1 else 0
        }
        if (sps == null || pps == null) finish(bytes.size - zeros)
        return (sps ?: return null) to (pps ?: return null)
    }
}
