package com.nexdesk.companion.ui

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.nexdesk.companion.input.GameInput
import com.nexdesk.companion.input.Stick

internal enum class DragMode(val label: String, val button: String?) {
    Camera("右键转视角", "right"), Drag("左键拖动", "left"), Cursor("自由指针", null)
}

@Composable
internal fun BoxScope.GameOverlay(
    input: GameInput, mode: DragMode, sensitivity: Int, visible: Boolean,
    map: (Offset) -> Pair<Int, Int>?
) {
    val coords by rememberUpdatedState(map)
    Box(Modifier.fillMaxSize().pointerInput(input, mode, sensitivity) {
        val source = Any()
        val gain = listOf(.55f, 1f, 1.75f)[sensitivity]
        awaitEachGesture {
            val start = awaitFirstDown()
            start.consume()
            val p = coords(start.position) ?: return@awaitEachGesture
            var dragging = false
            var last = start.position
            try {
                while (true) {
                    val c = awaitPointerEvent().changes.firstOrNull { it.id == start.id } ?: break
                    if (c.isConsumed) break
                    c.consume()
                    if (!dragging && (c.position - start.position).getDistance() > viewConfiguration.touchSlop * .6f) {
                        dragging = true
                        mode.button?.let { input.button(it, true, source, if (mode == DragMode.Camera) null else p) }
                    }
                    if (dragging) {
                        if (mode == DragMode.Camera) {
                            val delta = (c.position - last) * gain
                            input.relative(delta.x, delta.y)
                        } else coords(c.position)?.let(input::move)
                        last = c.position
                    }
                    if (!c.pressed) {
                        if (!dragging) {
                            input.button("left", true, source, p)
                            input.button("left", false, source)
                        }
                        break
                    }
                }
            } finally {
                if (dragging) mode.button?.let { input.button(it, false, source) }
            }
        }
    })
    if (!visible) return
    BoxWithConstraints(Modifier.align(Alignment.BottomCenter).fillMaxWidth().navigationBarsPadding().padding(10.dp)) {
        val radius = minOf(70.dp, maxWidth * .17f)
        var knob by remember { mutableStateOf(Offset.Zero) }
        Canvas(Modifier.align(Alignment.BottomStart).size(radius * 2).pointerInput(input) {
            val source = Any()
            val stick = Stick { scan, down -> input.key(scan, down, source) }
            awaitEachGesture {
                var c = awaitFirstDown()
                val id = c.id
                try {
                    while (c.pressed && !c.isConsumed) {
                        c.consume()
                        val v = (c.position - Offset(size.width / 2f, size.height / 2f)) / (size.width / 2f)
                        knob = v / maxOf(1f, v.getDistance())
                        stick.update(knob.x, knob.y)
                        c = awaitPointerEvent().changes.firstOrNull { it.id == id } ?: break
                    }
                } finally {
                    knob = Offset.Zero
                    stick.update(0f, 0f)
                }
            }
        }) {
            drawCircle(Color.Black.copy(.28f))
            drawCircle(Color.White.copy(.6f), style = Stroke(2.dp.toPx()))
            drawCircle(Color.Cyan.copy(.55f), size.width * .16f, center + knob * (size.width * .34f))
        }
        val width = minOf(50.dp, (maxWidth - radius * 2 - 8.dp) / 7)
        Column(Modifier.align(Alignment.BottomEnd)) {
            for (row in listOf(
                listOf("Tab", "Esc", "Shift", "Ctrl", "Alt", "跳", "右键"),
                listOf("1", "2", "3", "4", "5", "6", "左键")
            )) Row {
                row.forEachIndexed { i, label ->
                    val scan = if (row.first() == "1") i + 2 else listOf(15, 1, 42, 29, 56, 57, 0)[i]
                    var pressed by remember { mutableStateOf(false) }
                    Box(Modifier.width(width).height(44.dp).padding(1.dp)
                        .background(if (pressed) Color(0x990090A0) else Color(0x77091421), RoundedCornerShape(8.dp))
                        .pointerInput(input, label) {
                            val source = Any()
                            fun hold(down: Boolean) {
                                pressed = down
                                if (i < 6) input.key(scan, down, source)
                                else input.button(if (label == "左键") "left" else "right", down, source)
                            }
                            awaitEachGesture {
                                val c = awaitFirstDown()
                                c.consume()
                                hold(true)
                                try {
                                    while (awaitPointerEvent().changes.any { it.id == c.id && it.pressed }) Unit
                                } finally { hold(false) }
                            }
                        }, contentAlignment = Alignment.Center) {
                        Text(label, color = Color.White, fontSize = if (width < 40.dp) 10.sp else 12.sp, maxLines = 1)
                    }
                }
            }
        }
    }
}
