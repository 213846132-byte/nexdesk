package com.nexdesk.companion.input

import android.view.KeyEvent.*
import org.json.JSONObject
import kotlin.math.abs
import kotlin.math.roundToInt

// Extended E0 is encoded as bit 8 by the Windows bridge.
internal val scans = buildMap<Int, Int> {
    fun row(start: Int, vararg codes: Int) = codes.forEachIndexed { i, code -> put(code, start + i) }
    row(0x01, KEYCODE_ESCAPE, KEYCODE_1, KEYCODE_2, KEYCODE_3, KEYCODE_4,
        KEYCODE_5, KEYCODE_6, KEYCODE_7, KEYCODE_8, KEYCODE_9,
        KEYCODE_0, KEYCODE_MINUS, KEYCODE_EQUALS, KEYCODE_DEL, KEYCODE_TAB)
    row(0x10, KEYCODE_Q, KEYCODE_W, KEYCODE_E, KEYCODE_R, KEYCODE_T,
        KEYCODE_Y, KEYCODE_U, KEYCODE_I, KEYCODE_O, KEYCODE_P,
        KEYCODE_LEFT_BRACKET, KEYCODE_RIGHT_BRACKET, KEYCODE_ENTER, KEYCODE_CTRL_LEFT)
    row(0x1e, KEYCODE_A, KEYCODE_S, KEYCODE_D, KEYCODE_F, KEYCODE_G,
        KEYCODE_H, KEYCODE_J, KEYCODE_K, KEYCODE_L, KEYCODE_SEMICOLON,
        KEYCODE_APOSTROPHE, KEYCODE_GRAVE, KEYCODE_SHIFT_LEFT, KEYCODE_BACKSLASH)
    row(0x2c, KEYCODE_Z, KEYCODE_X, KEYCODE_C, KEYCODE_V, KEYCODE_B,
        KEYCODE_N, KEYCODE_M, KEYCODE_COMMA, KEYCODE_PERIOD, KEYCODE_SLASH,
        KEYCODE_SHIFT_RIGHT, KEYCODE_NUMPAD_MULTIPLY, KEYCODE_ALT_LEFT, KEYCODE_SPACE, KEYCODE_CAPS_LOCK)
    row(0x3b, KEYCODE_F1, KEYCODE_F2, KEYCODE_F3, KEYCODE_F4, KEYCODE_F5,
        KEYCODE_F6, KEYCODE_F7, KEYCODE_F8, KEYCODE_F9, KEYCODE_F10,
        KEYCODE_NUM_LOCK, KEYCODE_SCROLL_LOCK)
    row(0x47, KEYCODE_NUMPAD_7, KEYCODE_NUMPAD_8, KEYCODE_NUMPAD_9, KEYCODE_NUMPAD_SUBTRACT, KEYCODE_NUMPAD_4,
        KEYCODE_NUMPAD_5, KEYCODE_NUMPAD_6, KEYCODE_NUMPAD_ADD, KEYCODE_NUMPAD_1, KEYCODE_NUMPAD_2,
        KEYCODE_NUMPAD_3, KEYCODE_NUMPAD_0, KEYCODE_NUMPAD_DOT)
    row(0x57, KEYCODE_F11, KEYCODE_F12)
    row(0x11c, KEYCODE_NUMPAD_ENTER, KEYCODE_CTRL_RIGHT)
    row(0x135, KEYCODE_NUMPAD_DIVIDE)
    row(0x137, KEYCODE_SYSRQ, KEYCODE_ALT_RIGHT)
    row(0x147, KEYCODE_MOVE_HOME, KEYCODE_DPAD_UP, KEYCODE_PAGE_UP)
    row(0x14b, KEYCODE_DPAD_LEFT)
    row(0x14d, KEYCODE_DPAD_RIGHT)
    row(0x14f, KEYCODE_MOVE_END, KEYCODE_DPAD_DOWN, KEYCODE_PAGE_DOWN, KEYCODE_INSERT, KEYCODE_FORWARD_DEL)
    row(0x15b, KEYCODE_META_LEFT, KEYCODE_META_RIGHT, KEYCODE_MENU)
    row(0x59, KEYCODE_NUMPAD_EQUALS)
    row(0x7e, KEYCODE_NUMPAD_COMMA)
}

internal data class InputCaps(val relative: Boolean, val sides: Boolean) {
    companion object {
        fun parse(reply: JSONObject?): InputCaps? {
            if (reply?.optBoolean("ok") != true) return null
            val caps = reply.optJSONObject("capabilities")
            return InputCaps(caps?.optBoolean("relativeMove") == true, caps?.optBoolean("xButtons") == true)
        }
    }
}

internal class Stick(private val change: (Int, Boolean) -> Unit) {
    private var held = emptySet<Int>()
    fun update(x: Float, y: Float) {
        val next = buildSet {
            if (x*x + y*y < .04f) return@buildSet
            if (abs(x) > abs(y) * .414214f) add(if (x < 0) 0x1e else 0x20)
            if (abs(y) > abs(x) * .414214f) add(if (y < 0) 0x11 else 0x1f)
        }
        (held - next).forEach { change(it, false) }
        (next - held).forEach { change(it, true) }
        held = next
    }
}

// Main-thread confined. Motion is drained on a timer and before every discrete edge.
internal class GameInput(val caps: InputCaps, private val send: (List<JSONObject>) -> Unit) {
    private val owners = mutableMapOf<Any, MutableSet<Any>>()
    private var dx = 0.0
    private var dy = 0.0
    private var point: Pair<Int, Int>? = null
    private fun event(kind: String) = JSONObject().put("kind", kind)
    private fun JSONObject.at(p: Pair<Int, Int>?) = apply {
        if (p != null) put("x", p.first).put("y", p.second)
    }

    fun move(p: Pair<Int, Int>) {
        if (abs(dx) >= .5 || abs(dy) >= .5) flush()
        point = p
    }

    fun relative(x: Float, y: Float) {
        if (!caps.relative || !x.isFinite() || !y.isFinite()) return
        if (point != null) flush()
        dx += x
        dy += y
    }

    fun flush(edge: JSONObject? = null) {
        if (edge == null && point == null && abs(dx) < .5 && abs(dy) < .5) return
        val batch = mutableListOf<JSONObject>()
        point?.let { batch.add(event("move").at(it)) }
        point = null
        var x = dx.roundToInt()
        var y = dy.roundToInt()
        dx -= x
        dy -= y
        while (x != 0 || y != 0) {
            val a = x.coerceIn(-4096, 4096)
            val b = y.coerceIn(-4096, 4096)
            batch.add(event("move_rel").put("dx", a).put("dy", b))
            x -= a
            y -= b
        }
        if (edge != null) batch.add(edge)
        batch.chunked(128).forEach(send)
    }

    private fun changed(id: Any, source: Any, down: Boolean): Boolean {
        if (down) {
            val set = owners.getOrPut(id) { mutableSetOf() }
            return set.add(source) && set.size == 1
        }
        val set = owners[id] ?: return false
        if (!set.remove(source) || set.isNotEmpty()) return false
        owners.remove(id)
        return true
    }

    fun key(scan: Int, down: Boolean, source: Any, repeat: Boolean = false) {
        if (repeat && owners[scan]?.contains(source) != true) return
        if (changed(scan, source, down) || repeat)
            flush(event("key").put("scan", scan).put("down", down).put("repeat", repeat))
    }

    fun button(name: String, down: Boolean, source: Any, p: Pair<Int, Int>? = null) {
        if (!caps.sides && name.startsWith("x")) return
        if (changed(name, source, down))
            flush(event("button").put("button", name).put("down", down).at(p))
    }

    fun keepAlive() {
        if (owners.isNotEmpty()) flush(event("keepalive"))
    }

    fun release() {
        owners.clear()
        point = null
        dx = 0.0
        dy = 0.0
        send(listOf(event("release")))
    }
}
