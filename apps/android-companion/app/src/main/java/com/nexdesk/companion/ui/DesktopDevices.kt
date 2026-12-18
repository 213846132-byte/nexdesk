package com.nexdesk.companion.ui

import android.content.Context
import android.view.InputDevice
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.View
import androidx.compose.runtime.*
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Rect
import com.nexdesk.companion.input.GameInput
import com.nexdesk.companion.input.scans
import kotlin.math.roundToInt

internal class DesktopDevices(context: Context, val input: GameInput) : View(context) {
    var game = false
    var locked by mutableStateOf(false)
        private set
    var map: (Offset) -> Pair<Int, Int>? = { null }
    var scroll: (Int, Pair<Int, Int>?) -> Unit = { _, _ -> }
    var toolbar = Rect.Zero
    var dock = Rect.Zero
    var origin = Offset.Zero
    private var buttons = 0
    private var escape = false
    private var pending = false

    init {
        isFocusableInTouchMode = true
        setOnCapturedPointerListener { _, event -> mouse(event, true) }
    }

    fun lock() {
        if (game && !locked && hasWindowFocus() && requestFocus()) {
            pending = true
            requestPointerCapture()
        }
    }

    override fun onPointerCaptureChange(hasCapture: Boolean) {
        super.onPointerCaptureChange(hasCapture)
        if (hasCapture && !pending) {
            releasePointerCapture()
            return
        }
        pending = false
        locked = hasCapture
        if (!hasCapture) reset()
    }

    fun reset() {
        pending = false
        if (hasPointerCapture()) releasePointerCapture()
        locked = false
        buttons = 0
        input.release()
    }

    fun keyboard(e: KeyEvent): Boolean {
        val down = e.action == KeyEvent.ACTION_DOWN
        if (!down && e.action != KeyEvent.ACTION_UP) return false
        if (e.keyCode == KeyEvent.KEYCODE_BACK || e.keyCode == KeyEvent.KEYCODE_FORWARD) {
            if (!e.isFromSource(InputDevice.SOURCE_MOUSE) && !e.isFromSource(InputDevice.SOURCE_MOUSE_RELATIVE))
                return false
            input.button(if (e.keyCode == KeyEvent.KEYCODE_BACK) "x1" else "x2", down, this)
            return true
        }
        if (e.deviceId < 0 || !e.isFromSource(InputDevice.SOURCE_KEYBOARD)) return false
        if (e.keyCode == KeyEvent.KEYCODE_ESCAPE && (locked || pending || escape)) {
            if (down && !escape) reset()
            escape = down
            return true
        }
        val scan = scans[e.keyCode] ?: return false
        input.key(scan, down, e.deviceId, down && e.repeatCount > 0)
        return true
    }

    fun mouse(e: MotionEvent, captured: Boolean = false): Boolean {
        if (!captured && !e.isFromSource(InputDevice.SOURCE_MOUSE)) return false
        val pos = Offset(e.x, e.y)
        val action = e.actionMasked
        if (!captured && buttons == 0 && (pos in toolbar || pos in dock) &&
            e.buttonState and (MotionEvent.BUTTON_BACK or MotionEvent.BUTTON_FORWARD) == 0) return false
        if (action == MotionEvent.ACTION_CANCEL) {
            reset()
            return true
        }
        val p = if (captured) null else map(pos - origin) ?: return false
        when (action) {
            MotionEvent.ACTION_SCROLL -> {
                input.flush()
                scroll((120 * e.getAxisValue(MotionEvent.AXIS_VSCROLL)).roundToInt(), p)
            }
            MotionEvent.ACTION_MOVE, MotionEvent.ACTION_HOVER_MOVE -> {
                if (captured) {
                    for (i in 0 until e.historySize)
                        input.relative(e.getHistoricalX(i), e.getHistoricalY(i))
                    input.relative(e.x, e.y)
                } else if (p != null) input.move(p)
            }
            MotionEvent.ACTION_DOWN, MotionEvent.ACTION_BUTTON_PRESS -> if (!captured && !pending) lock()
            MotionEvent.ACTION_UP, MotionEvent.ACTION_BUTTON_RELEASE -> Unit
            else -> return false
        }
        val next = e.buttonState
        val changed = buttons xor next
        for ((mask, name) in names) {
            if (changed and mask != 0) input.button(name, next and mask != 0, this, p)
        }
        buttons = next
        return true
    }

    companion object {
        private val names = mapOf(
            MotionEvent.BUTTON_PRIMARY to "left", MotionEvent.BUTTON_SECONDARY to "right",
            MotionEvent.BUTTON_TERTIARY to "middle", MotionEvent.BUTTON_BACK to "x1",
            MotionEvent.BUTTON_FORWARD to "x2"
        )
    }
}
