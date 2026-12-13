package com.nexdesk.companion.ui

import android.graphics.BitmapFactory
import android.graphics.SurfaceTexture
import android.os.SystemClock
import android.view.TextureView
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.viewinterop.AndroidView
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.findViewTreeLifecycleOwner
import com.nexdesk.companion.data.ActiveSession
import com.nexdesk.companion.data.NexDeskSignalingClient
import com.nexdesk.companion.stream.VideoTexture
import com.nexdesk.companion.stream.VideoRecovery
import com.nexdesk.companion.stream.playAvc
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import kotlin.math.roundToInt

internal class VideoStats {
    var width by mutableIntStateOf(0)
    var height by mutableIntStateOf(0)
    var fps by mutableIntStateOf(0)
    var mode by mutableStateOf("")
    var captureMs by mutableLongStateOf(0)
    var fallbackReason by mutableStateOf<String?>(null)
    var hasPicture by mutableStateOf(false)
    var draws = 0L

    fun clearPicture() {
        hasPicture = false
        width = 0
        height = 0
        fps = 0
        captureMs = 0
    }
}

@Composable
internal fun viewerStarted(): Boolean {
    val lifecycle = LocalView.current.findViewTreeLifecycleOwner()?.lifecycle
    fun started() = lifecycle?.currentState?.isAtLeast(Lifecycle.State.STARTED) == true
    var active by remember(lifecycle) { mutableStateOf(started()) }
    DisposableEffect(lifecycle) {
        val observer = LifecycleEventObserver { _, _ -> active = started() }
        lifecycle?.addObserver(observer)
        onDispose { lifecycle?.removeObserver(observer) }
    }
    return active
}

@Composable
internal fun RemoteVideo(
    client: NexDeskSignalingClient, session: ActiveSession, display: Int,
    preset: QualityPreset, stats: VideoStats, modifier: Modifier
) {
    var jpeg by remember { mutableStateOf(session.device.platform != "win32") }
    var attempt by remember { mutableIntStateOf(0) }
    var failures by remember { mutableIntStateOf(0) }
    var texture by remember { mutableStateOf<VideoTexture?>(null) }
    var notice by remember { mutableStateOf<String?>("正在连接桌面画面…") }
    LaunchedEffect(stats) {
        var lastCount = stats.draws
        var lastTime = SystemClock.elapsedRealtime()
        while (isActive) {
            delay(1000)
            val now = SystemClock.elapsedRealtime()
            stats.fps = ((stats.draws - lastCount) * 1000.0 / (now - lastTime).coerceAtLeast(1)).roundToInt()
            lastTime = now
            lastCount = stats.draws
        }
    }
    Box(modifier, contentAlignment = Alignment.Center) {
        if (jpeg) {
            var bitmap by remember { mutableStateOf<androidx.compose.ui.graphics.ImageBitmap?>(null) }
            LaunchedEffect(Unit) {
                stats.mode = "JPEG"
                var errors = 0
                while (isActive) {
                    val start = SystemClock.elapsedRealtime()
                    val result = withTimeoutOrNull(4000L) {
                        client.captureScreen(display, preset.quality, preset.maxWidth, session.sessionId, session.transport)
                    }
                    val frame = result?.getOrNull()
                    val image = frame?.takeIf { it.displayIndex == display }?.let {
                        withContext(Dispatchers.Default) {
                            BitmapFactory.decodeByteArray(it.jpegBytes, 0, it.jpegBytes.size)?.asImageBitmap()
                        }
                    }
                    if (frame != null && image != null) {
                        bitmap = image
                        stats.hasPicture = true
                        stats.width = image.width
                        stats.height = image.height
                        stats.captureMs = frame.elapsedMs
                        notice = null
                        errors = 0
                        delay((preset.minIntervalMs - (SystemClock.elapsedRealtime() - start)).coerceAtLeast(1))
                    } else {
                        bitmap = null
                        stats.clearPicture()
                        notice = when {
                            result == null -> "截图超时，正在恢复…"
                            frame != null && frame.displayIndex != display -> "显示器已变更，正在查找…"
                            else -> result.exceptionOrNull()?.message ?: "截图解码失败"
                        }
                        errors = (errors + 1).coerceAtMost(7)
                        delay(280L * errors)
                    }
                }
            }
            bitmap?.let { image ->
                val drawn = remember(image) { booleanArrayOf(false) }
                Image(image, session.device.name, Modifier.fillMaxSize().drawWithContent {
                    drawContent()
                    if (!drawn[0]) { drawn[0] = true; stats.draws++ }
                }, contentScale = ContentScale.Fit)
            }
        } else {
            val aspect = if (stats.height > 0) stats.width.toFloat() / stats.height else 16f / 9
            val surfaceAttempt = attempt
            key(surfaceAttempt) {
                AndroidView(modifier = Modifier.aspectRatio(aspect), factory = { context ->
                    TextureView(context).apply {
                        surfaceTextureListener = object : TextureView.SurfaceTextureListener {
                            private var target: VideoTexture? = null
                            private var lastTimestamp = Long.MIN_VALUE

                            override fun onSurfaceTextureAvailable(s: SurfaceTexture, w: Int, h: Int) {
                                target = VideoTexture(s)
                                if (attempt == surfaceAttempt) texture = target
                                lastTimestamp = Long.MIN_VALUE
                            }

                            override fun onSurfaceTextureSizeChanged(s: SurfaceTexture, w: Int, h: Int) = Unit

                            override fun onSurfaceTextureUpdated(s: SurfaceTexture) {
                                val current = target ?: return
                                if (texture !== current || !current.acceptDraws || stats.width == 0 ||
                                    lastTimestamp == s.timestamp) return
                                lastTimestamp = s.timestamp
                                val drawnAt = SystemClock.elapsedRealtime()
                                if (current.firstDrawMs == null) current.firstDrawMs = drawnAt
                                current.lastDrawMs.set(drawnAt)
                                stats.hasPicture = true
                                stats.draws++
                                notice = null
                            }

                            override fun onSurfaceTextureDestroyed(s: SurfaceTexture): Boolean {
                                val destroyed = target ?: return true
                                if (texture === destroyed) {
                                    texture = null
                                    stats.clearPicture()
                                }
                                destroyed.detach()
                                target = null
                                return false
                            }
                        }
                    }
                })
            }
            if (!stats.hasPicture) Box(Modifier.fillMaxSize().background(Color.Black))
            // Capture the key now. An effect scheduled for null must never start a later surface.
            val target = texture
            LaunchedEffect(surfaceAttempt, target) {
                if (target == null) {
                    notice = "正在等待视频显示表面…"
                    delay(3500)
                    stats.fallbackReason = "视频显示表面未就绪"
                    jpeg = true
                    return@LaunchedEffect
                }
                stats.mode = "H.264"
                val relay = session.transport == "relay"
                // Let an immediately available LAN route supersede the provisional relay.
                if (relay && surfaceAttempt == 0) delay(VideoRecovery.ROUTE_GRACE_MS)
                if (texture !== target || attempt != surfaceAttempt) return@LaunchedEffect
                val feed = NexDeskSignalingClient.VideoFeed(session.sessionId, session.transport)
                try {
                    val ready = withTimeoutOrNull(6000) {
                        client.startVideo(feed, display, if (relay) minOf(1280, preset.maxWidth) else preset.maxWidth,
                            if (relay) 30 else 60, if (relay) 3500 else preset.bitrateKbps)
                        true
                    } ?: false
                    check(ready) { "H.264 启动超时" }
                    target.acceptDraws = true
                    playAvc(client, feed, target) { w, h ->
                        if (texture === target) {
                            stats.hasPicture = false
                            stats.width = w
                            stats.height = h
                        }
                    }
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (e: Exception) {
                    stats.fallbackReason = e.message ?: "视频流中断"
                } finally {
                    target.acceptDraws = false
                    if (texture === target) stats.clearPicture()
                    client.stopVideo(feed)
                }

                // A later interruption after sustained rendering gets its own recovery attempt.
                val firstDraw = target.firstDrawMs
                if (firstDraw != null && target.lastDrawMs.get() - firstDraw > 5000L) failures = 0
                failures++
                if (failures < 2) {
                    notice = "正在恢复 H.264…"
                    delay(VideoRecovery.RETRY_DELAY_MS)
                    texture = null
                    attempt++
                } else {
                    notice = "正在切换 JPEG…"
                    jpeg = true
                }
            }
        }
        notice?.let { Text(it, color = NexColors.TextSecondary) }
    }
}
