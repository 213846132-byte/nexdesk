package com.nexdesk.companion

import com.nexdesk.companion.stream.VideoPacket
import com.nexdesk.companion.stream.VideoContinuity
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.Base64

class VideoPacketTest {
    private val idr = byteArrayOf(0,0,0,1,0x67,66,0,30, 0,0,1,0x68,5, 0,0,0,1,0x65,42)

    private fun nxv1() = ByteBuffer.allocate(17 + idr.size).apply {
        putInt(0x4e585631)
        order(ByteOrder.LITTLE_ENDIAN)
        put(1)
        putShort(1280)
        putShort(720)
        putInt(-2)
        putInt(idr.size)
        put(idr)
    }.array()

    private fun relay() = JSONObject().put("width", 1280).put("height", 720)
        .put("timestampMs", 4294967294L).put("seq", 27).put("keyFrame", true)
        .put("dataBase64", Base64.getEncoder().encodeToString(idr))

    @Test fun directAndRelayYieldTheSameAvcAccessUnit() {
        for (packet in listOf(VideoPacket.direct(nxv1(), 27)!!, VideoPacket.relay(relay())!!)) {
            assertTrue(packet.key)
            assertEquals(1280, packet.width)
            assertEquals(720, packet.height)
            assertEquals(4294967294L, packet.timestampMs)
            assertEquals(27L, packet.sequence)
            assertArrayEquals(idr, packet.bytes.copyOfRange(packet.offset, packet.bytes.size))
            val sets = packet.parameterSets()!!
            assertArrayEquals(byteArrayOf(0,0,0,1,0x67,66,0,30), sets.first)
            assertArrayEquals(byteArrayOf(0,0,0,1,0x68,5), sets.second)
        }
    }

    @Test fun rejectsDamagedHeadersAndBase64() {
        assertNull(VideoPacket.direct(nxv1().copyOf(17), 0))
        assertNull(VideoPacket.direct(nxv1().apply { this[0] = 0 }, 0))
        assertNull(VideoPacket.direct(nxv1().apply { this[13] = 0 }, 0))
        assertNull(VideoPacket.direct(nxv1().apply { this[5] = 0; this[6] = 0 }, 0))
        assertNull(VideoPacket.relay(relay().put("seq", -1)))
        assertNull(VideoPacket.relay(relay().put("width", 65536)))
        assertNull(VideoPacket.relay(relay().put("dataBase64", "%%%")))
    }

    @Test fun refusesToConfigureFromDeltaOrIncompleteParameterSets() {
        val base = VideoPacket.relay(relay())!!
        assertNull(base.copy(bytes = byteArrayOf(0,0,1,0x61,42)).parameterSets())
        assertNull(base.copy(bytes = byteArrayOf(0,0,1,0x67,42,0,0,1)).parameterSets())
    }

    @Test fun waitsForKeyAfterGapResizeAndDecoderBackpressure() {
        val gate = VideoContinuity()
        val packet = VideoPacket.relay(relay())!!
        fun accept(seq: Long, key: Boolean = false, sameSize: Boolean = true, valid: Boolean = true) =
            gate.accept(packet.copy(sequence = seq, key = key), sameSize) { valid }
        assertFalse(accept(0))
        assertTrue(accept(1, key = true))
        assertTrue(accept(2))
        assertFalse(accept(1, key = true))
        assertFalse(accept(2, key = true))
        assertTrue(accept(3))
        assertFalse(accept(5))
        assertFalse(accept(6, key = true, valid = false))
        assertTrue(accept(7, key = true))
        assertFalse(accept(8, sameSize = false))
        assertTrue(accept(9, key = true, sameSize = false))
        gate.inputDropped()
        assertFalse(accept(10))
        assertTrue(accept(12, key = true))
    }
}
