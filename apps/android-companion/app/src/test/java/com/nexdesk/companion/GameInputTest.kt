package com.nexdesk.companion

import android.view.KeyEvent.*
import com.nexdesk.companion.input.*
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class GameInputTest {
    @Test fun scanCodes() {
        val cases = mapOf(
            KEYCODE_W to 17, KEYCODE_A to 30, KEYCODE_S to 31, KEYCODE_D to 32,
            KEYCODE_0 to 11, KEYCODE_6 to 7, KEYCODE_F1 to 59, KEYCODE_F12 to 88,
            KEYCODE_CTRL_LEFT to 29, KEYCODE_CTRL_RIGHT to 0x11d, KEYCODE_ALT_RIGHT to 0x138,
            KEYCODE_SHIFT_RIGHT to 54, KEYCODE_META_LEFT to 0x15b, KEYCODE_DPAD_UP to 0x148,
            KEYCODE_FORWARD_DEL to 0x153, KEYCODE_NUMPAD_ENTER to 0x11c, KEYCODE_NUMPAD_1 to 79
        )
        for ((code, scan) in cases) assertEquals(scan, scans[code])
        assertNull(scans[KEYCODE_BACK])
        assertTrue(scans.values.all { it in 1..0x17f && (it and 255) in 1..127 })
    }

    @Test fun directionsAreIncremental() {
        val edges = mutableListOf<Int>()
        val stick = Stick { scan, down -> edges.add(if (down) scan else -scan) }
        for ((x, y) in listOf(0 to -1, 1 to -1, 1 to 0, 1 to 1, 0 to 1, -1 to 1, -1 to 0, -1 to -1)) {
            repeat(2) { stick.update(x.toFloat(), y.toFloat()) }
        }
        assertEquals(listOf(17, 32, -17, 31, -32, 30, -31, 17), edges)
        stick.update(.01f, .01f)
        assertEquals(setOf(-17, -30), edges.takeLast(2).toSet())
    }

    private val sent = mutableListOf<JSONObject>()
    private val input = GameInput(InputCaps(true, true)) {
        assertTrue(it.size in 1..128)
        sent.addAll(it)
    }

    @Test fun relativeMotionPreservesTotalsAndOrder() {
        input.move(1 to 2)
        input.move(-100 to 30)
        input.relative(.25f, -.25f)
        input.flush()
        input.relative(.75f, -.75f)
        input.relative(10f, -12f)
        input.button("right", true, "touch")
        input.relative(600000f, -5000f)
        input.button("right", false, "touch")
        assertEquals(-100, sent.first().getInt("x"))
        assertEquals(11, sent[1].getInt("dx"))
        assertTrue(sent[2].getBoolean("down"))
        val motion = sent.filter { it.getString("kind") == "move_rel" }
        assertEquals(600011, motion.sumOf { it.getInt("dx") })
        assertEquals(-5013, motion.sumOf { it.getInt("dy") })
        assertTrue(motion.all { it.getInt("dx") in -4096..4096 && it.getInt("dy") in -4096..4096 })
        assertFalse(sent.last().getBoolean("down"))
    }

    @Test fun heldOwnersRepeatAndRelease() {
        input.key(17, true, "stick")
        input.key(17, true, "usb")
        input.key(17, false, "stick")
        input.key(17, true, "usb", true)
        input.keepAlive()
        input.button("x1", true, "usb")
        input.release()
        input.keepAlive()
        input.key(17, true, "usb", true)
        input.button("x1", false, "usb")
        assertEquals(listOf("key", "key", "keepalive", "button", "release"), sent.map { it.getString("kind") })
        assertTrue(sent[1].getBoolean("repeat"))
        input.key(17, true, "usb")
        assertEquals(6, sent.size)
    }

    @Test fun releaseDiscardsPendingMotion() {
        input.relative(12f, 8f)
        input.release()
        input.flush()
        assertEquals(listOf("release"), sent.map { it.getString("kind") })
    }

    @Test fun probeAndPartialSupport() {
        assertNull(InputCaps.parse(null))
        assertNull(InputCaps.parse(JSONObject().put("ok", false)))
        val result = JSONObject().put("ok", true)
        val old = GameInput(InputCaps.parse(result)!!) { fail() }
        old.relative(1f, 2f)
        old.button("x2", true, "mouse")
        old.keepAlive()
        old.flush()
        assertEquals(InputCaps(true, false), InputCaps.parse(result.put("capabilities",
            JSONObject().put("relativeMove", true).put("xButtons", false))))
    }
}
