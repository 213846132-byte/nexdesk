package com.nexdesk.companion.ui

import android.app.Activity
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.pm.ActivityInfo
import android.graphics.BitmapFactory
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.gestures.detectTransformGestures
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material.icons.rounded.KeyboardArrowDown
import androidx.compose.material.icons.rounded.KeyboardArrowUp
import androidx.compose.material.icons.rounded.PlayArrow
import androidx.compose.material.icons.rounded.Refresh
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Checkbox
import androidx.compose.material3.CheckboxDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.nexdesk.companion.data.ActiveSession
import com.nexdesk.companion.data.DisplayInfo
import com.nexdesk.companion.data.NexDeskSignalingClient
import com.nexdesk.companion.data.ShellResult
import com.nexdesk.companion.stream.ArtemisLauncher
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

private enum class QualityPreset(val label: String, val maxWidth: Int, val quality: Int, val minIntervalMs: Long) {
    SMOOTH("流畅", 960, 55, 110L),
    HD("高清", 1280, 70, 140L),
    ULTRA("超清", 1600, 82, 200L),
}

private data class HotkeyAction(val label: String, val keys: List<String>)

private val QuickHotkeys = listOf(
    HotkeyAction("Win+D", listOf("meta", "d")),
    HotkeyAction("Alt+Tab", listOf("alt", "tab")),
    HotkeyAction("Esc", listOf("escape")),
    HotkeyAction("Ctrl+C", listOf("ctrl", "c")),
    HotkeyAction("Ctrl+V", listOf("ctrl", "v")),
    HotkeyAction("Ctrl+Z", listOf("ctrl", "z")),
    HotkeyAction("Alt+F4", listOf("alt", "f4")),
    HotkeyAction("任务管理器", listOf("ctrl", "shift", "escape")),
    HotkeyAction("锁屏", listOf("meta", "l")),
)

@OptIn(ExperimentalLayoutApi::class)
@Composable
fun RemoteDesktopScreen(
    client: NexDeskSignalingClient,
    session: ActiveSession,
) {
    val context = LocalContext.current
    val activity = context as? Activity
    val scope = rememberCoroutineScope()

    val displays by client.displays.collectAsState()
    val privacyEnabled by client.privacyEnabled.collectAsState()
    val lastNotice by client.lastNotice.collectAsState()

    var activeDisplayIndex by remember(session.sessionId) { mutableIntStateOf(0) }
    var preset by remember { mutableStateOf(QualityPreset.HD) }
    var paused by remember { mutableStateOf(false) }
    var rightClickMode by remember { mutableStateOf(false) }
    var hudVisible by remember { mutableStateOf(true) }
    var landscape by remember { mutableStateOf(false) }

    var currentFrame by remember(session.sessionId) { mutableStateOf<ImageBitmap?>(null) }
    var frameWidth by remember(session.sessionId) { mutableIntStateOf(0) }
    var frameHeight by remember(session.sessionId) { mutableIntStateOf(0) }
    var frameRttMs by remember(session.sessionId) { mutableLongStateOf(0L) }
    var fps by remember(session.sessionId) { mutableIntStateOf(0) }
    var captureError by remember(session.sessionId) { mutableStateOf<String?>(null) }

    var canvasSize by remember { mutableStateOf(IntSize.Zero) }
    var zoomScale by remember(session.sessionId) { mutableFloatStateOf(1f) }
    var panOffset by remember(session.sessionId) { mutableStateOf(Offset.Zero) }
    var tapMarker by remember { mutableStateOf<Offset?>(null) }
    var tapMarkerColor by remember { mutableStateOf(NexColors.Cyan) }

    var showTextDialog by remember { mutableStateOf(false) }
    var showHotkeyDialog by remember { mutableStateOf(false) }
    var showClipboardDialog by remember { mutableStateOf(false) }
    var showQualityDialog by remember { mutableStateOf(false) }
    var showDisplayDialog by remember { mutableStateOf(false) }
    var showShellDialog by remember { mutableStateOf(false) }

    var localBanner by remember { mutableStateOf<String?>(null) }

    DisposableEffect(activity) {
        onDispose {
            activity?.requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED
        }
    }

    LaunchedEffect(session.sessionId) {
        runCatching { client.queryDisplays() }
    }

    LaunchedEffect(tapMarker) {
        if (tapMarker != null) {
            delay(320L)
            tapMarker = null
        }
    }

    LaunchedEffect(localBanner) {
        if (localBanner != null) {
            delay(2800L)
            localBanner = null
        }
    }

    // Continuous adaptive JPEG screen capture loop
    LaunchedEffect(session.sessionId, activeDisplayIndex, preset, paused) {
        if (paused) return@LaunchedEffect
        var framesInWindow = 0
        var windowStartMs = System.currentTimeMillis()
        var consecutiveErrors = 0

        while (isActive) {
            val tickStart = System.currentTimeMillis()
            val result = client.captureScreen(
                displayIndex = activeDisplayIndex,
                quality = preset.quality,
                maxWidth = preset.maxWidth,
            )
            val frame = result.getOrNull()
            if (frame != null && frame.jpegBytes.isNotEmpty()) {
                val decoded = withContext(Dispatchers.Default) {
                    BitmapFactory.decodeByteArray(frame.jpegBytes, 0, frame.jpegBytes.size)
                        ?.asImageBitmap()
                }
                if (decoded != null) {
                    currentFrame = decoded
                    frameWidth = frame.width
                    frameHeight = frame.height
                    frameRttMs = frame.elapsedMs
                    captureError = null
                    consecutiveErrors = 0

                    framesInWindow += 1
                    val now = System.currentTimeMillis()
                    if (now - windowStartMs >= 1000L) {
                        fps = framesInWindow
                        framesInWindow = 0
                        windowStartMs = now
                    }
                }
            } else {
                consecutiveErrors += 1
                captureError = result.exceptionOrNull()?.message ?: "画面获取超时"
                delay(min(2000L, 280L * consecutiveErrors))
                continue
            }

            val elapsed = System.currentTimeMillis() - tickStart
            val waitMs = preset.minIntervalMs - elapsed
            if (waitMs > 0L) delay(waitMs)
        }
    }

    val activeDisplay: DisplayInfo? = displays.firstOrNull { it.index == activeDisplayIndex }
        ?: displays.firstOrNull { it.primary }
        ?: displays.firstOrNull()

    fun mapTapToRemote(tap: Offset): Pair<Int, Int>? {
        if (canvasSize.width <= 0 || canvasSize.height <= 0) return null
        val imgW = if (frameWidth > 0) frameWidth.toFloat() else (activeDisplay?.width?.toFloat() ?: return null)
        val imgH = if (frameHeight > 0) frameHeight.toFloat() else (activeDisplay?.height?.toFloat() ?: return null)

        val cw = canvasSize.width.toFloat()
        val ch = canvasSize.height.toFloat()

        // Reverse graphicsLayer(scaleX = zoomScale, scaleY = zoomScale, translationX = panOffset.x, translationY = panOffset.y)
        val cx = cw / 2f
        val cy = ch / 2f
        val untransformedX = (tap.x - cx - panOffset.x) / zoomScale + cx
        val untransformedY = (tap.y - cy - panOffset.y) / zoomScale + cy

        // Account for ContentScale.Fit letterboxing
        val fitScale = min(cw / imgW, ch / imgH)
        val drawnW = imgW * fitScale
        val drawnH = imgH * fitScale
        val left = (cw - drawnW) / 2f
        val top = (ch - drawnH) / 2f

        val normX = ((untransformedX - left) / drawnW).coerceIn(0f, 1f)
        val normY = ((untransformedY - top) / drawnH).coerceIn(0f, 1f)

        val targetW = activeDisplay?.width ?: frameWidth
        val targetH = activeDisplay?.height ?: frameHeight
        val originX = activeDisplay?.x ?: 0
        val originY = activeDisplay?.y ?: 0

        val rx = originX + (normX * max(1, targetW - 1)).roundToInt()
        val ry = originY + (normY * max(1, targetH - 1)).roundToInt()
        return rx to ry
    }

    fun clampPan(raw: Offset, scale: Float): Offset {
        if (scale <= 1.01f || canvasSize.width <= 0 || canvasSize.height <= 0) return Offset.Zero
        val maxX = (canvasSize.width * (scale - 1f)) / 2f
        val maxY = (canvasSize.height * (scale - 1f)) / 2f
        return Offset(
            x = raw.x.coerceIn(-maxX, maxX),
            y = raw.y.coerceIn(-maxY, maxY),
        )
    }

    Box(
        modifier = Modifier
            .fillMaxSize()
            .background(Color.Black),
    ) {
        // Interactive remote canvas
        Box(
            modifier = Modifier
                .fillMaxSize()
                .onSizeChanged { canvasSize = it }
                .pointerInput(session.sessionId) {
                    detectTransformGestures { _, pan, zoom, _ ->
                        val nextScale = (zoomScale * zoom).coerceIn(1f, 4f)
                        zoomScale = nextScale
                        panOffset = if (nextScale <= 1.01f) {
                            Offset.Zero
                        } else {
                            clampPan(panOffset + pan, nextScale)
                        }
                    }
                }
                .pointerInput(
                    session.sessionId,
                    rightClickMode,
                    activeDisplayIndex,
                    frameWidth,
                    frameHeight,
                    canvasSize,
                    zoomScale,
                    panOffset,
                ) {
                    detectTapGestures(
                        onTap = { offset ->
                            val coords = mapTapToRemote(offset) ?: return@detectTapGestures
                            val btn = if (rightClickMode) "right" else "left"
                            tapMarker = offset
                            tapMarkerColor = if (rightClickMode) NexColors.Amber else NexColors.Cyan
                            scope.launch {
                                client.sendClick(coords.first, coords.second, button = btn, doubleClick = false)
                                    .onFailure { localBanner = it.message ?: "点击失败" }
                            }
                        },
                        onDoubleTap = { offset ->
                            val coords = mapTapToRemote(offset) ?: return@detectTapGestures
                            tapMarker = offset
                            tapMarkerColor = NexColors.Blue
                            scope.launch {
                                client.sendClick(coords.first, coords.second, button = "left", doubleClick = true)
                                    .onFailure { localBanner = it.message ?: "双击失败" }
                            }
                        },
                        onLongPress = { offset ->
                            val coords = mapTapToRemote(offset) ?: return@detectTapGestures
                            tapMarker = offset
                            tapMarkerColor = NexColors.Amber
                            scope.launch {
                                client.sendClick(coords.first, coords.second, button = "right", doubleClick = false)
                                    .onFailure { localBanner = it.message ?: "右键失败" }
                            }
                        },
                    )
                },
            contentAlignment = Alignment.Center,
        ) {
            val bitmap = currentFrame
            if (bitmap != null) {
                Image(
                    bitmap = bitmap,
                    contentDescription = session.device.name,
                    contentScale = ContentScale.Fit,
                    modifier = Modifier
                        .fillMaxSize()
                        .graphicsLayer(
                            scaleX = zoomScale,
                            scaleY = zoomScale,
                            translationX = panOffset.x,
                            translationY = panOffset.y,
                        ),
                )
            } else {
                Column(
                    horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.spacedBy(12.dp),
                ) {
                    CircularProgressIndicator(
                        color = NexColors.Cyan,
                        strokeWidth = 2.5.dp,
                        modifier = Modifier.size(30.dp),
                    )
                    Text(
                        text = captureError ?: "正在拉取桌面画面",
                        style = MaterialTheme.typography.bodySmall,
                        color = NexColors.TextSecondary,
                    )
                }
            }

            // Visual touch feedback ring
            val marker = tapMarker
            if (marker != null) {
                Canvas(modifier = Modifier.fillMaxSize()) {
                    drawCircle(
                        color = tapMarkerColor.copy(alpha = 0.25f),
                        radius = 24f,
                        center = marker,
                    )
                    drawCircle(
                        color = tapMarkerColor,
                        radius = 18f,
                        center = marker,
                        style = Stroke(width = 2.5f),
                    )
                }
            }
        }

        // Top HUD bar
        if (hudVisible) {
            Surface(
                modifier = Modifier
                    .align(Alignment.TopCenter)
                    .fillMaxWidth()
                    .statusBarsPadding()
                    .padding(horizontal = 10.dp, vertical = 8.dp),
                shape = RoundedCornerShape(14.dp),
                color = NexColors.BgSurface.copy(alpha = 0.90f),
                border = BorderStroke(1.dp, NexColors.Border),
            ) {
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(horizontal = 10.dp, vertical = 7.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    Column(modifier = Modifier.weight(1f)) {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(6.dp),
                        ) {
                            Text(
                                text = session.device.name,
                                style = MaterialTheme.typography.titleSmall,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                            )
                            val isDirect = session.transport == "direct"
                            NexStatusPill(
                                label = if (isDirect) "直连" else "中继",
                                accent = if (isDirect) NexColors.Cyan else NexColors.Blue,
                                background = if (isDirect) NexColors.CyanDim else NexColors.BlueDim,
                            )
                        }
                        Text(
                            text = buildString {
                                append("${fps} FPS · ${frameRttMs}ms")
                                if (zoomScale > 1.05f) append(" · ${"%.1f".format(zoomScale)}x")
                                if (paused) append(" · 已暂停")
                            },
                            style = MaterialTheme.typography.labelSmall,
                            color = NexColors.TextMuted,
                        )
                    }

                    SmallHudButton(
                        text = if (landscape) "竖屏" else "横屏",
                        active = landscape,
                        onClick = {
                            landscape = !landscape
                            activity?.requestedOrientation = if (landscape) {
                                ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
                            } else {
                                ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED
                            }
                        },
                    )
                    SmallHudButton(
                        text = "隐藏",
                        active = false,
                        onClick = { hudVisible = false },
                    )
                    IconButton(
                        onClick = { client.closeSession() },
                        modifier = Modifier
                            .size(32.dp)
                            .clip(CircleShape)
                            .background(NexColors.DangerDim),
                    ) {
                        Icon(
                            imageVector = Icons.Rounded.Close,
                            contentDescription = "断开",
                            tint = NexColors.Danger,
                            modifier = Modifier.size(16.dp),
                        )
                    }
                }
            }
        } else {
            // Minimal floating restore chip when HUD is hidden
            Surface(
                modifier = Modifier
                    .align(Alignment.TopEnd)
                    .statusBarsPadding()
                    .padding(10.dp)
                    .clickable { hudVisible = true },
                shape = RoundedCornerShape(999.dp),
                color = NexColors.BgSurface.copy(alpha = 0.78f),
                border = BorderStroke(1.dp, NexColors.Border),
            ) {
                Text(
                    text = "工具栏",
                    modifier = Modifier.padding(horizontal = 12.dp, vertical = 6.dp),
                    style = MaterialTheme.typography.labelMedium,
                    color = NexColors.Cyan,
                )
            }
        }

        // Transient notice toast
        val bannerText = localBanner ?: lastNotice
        if (!bannerText.isNullOrBlank()) {
            Surface(
                modifier = Modifier
                    .align(Alignment.TopCenter)
                    .statusBarsPadding()
                    .padding(top = if (hudVisible) 70.dp else 14.dp, start = 16.dp, end = 16.dp),
                shape = RoundedCornerShape(10.dp),
                color = NexColors.BgElevated.copy(alpha = 0.95f),
                border = BorderStroke(1.dp, NexColors.CyanBorder),
            ) {
                Text(
                    text = bannerText,
                    modifier = Modifier.padding(horizontal = 12.dp, vertical = 7.dp),
                    style = MaterialTheme.typography.bodySmall,
                    color = NexColors.TextPrimary,
                )
            }
        }

        // Bottom touch control dock
        if (hudVisible) {
            Surface(
                modifier = Modifier
                    .align(Alignment.BottomCenter)
                    .fillMaxWidth()
                    .navigationBarsPadding()
                    .padding(horizontal = 10.dp, vertical = 8.dp),
                shape = RoundedCornerShape(14.dp),
                color = NexColors.BgSurface.copy(alpha = 0.92f),
                border = BorderStroke(1.dp, NexColors.Border),
            ) {
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .horizontalScroll(rememberScrollState())
                        .padding(horizontal = 8.dp, vertical = 7.dp),
                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    SmallHudButton(
                        text = if (rightClickMode) "右键模式" else "左键模式",
                        active = rightClickMode,
                        activeColor = NexColors.Amber,
                        onClick = { rightClickMode = !rightClickMode },
                    )
                    SmallHudButton(
                        text = if (paused) "继续" else "暂停",
                        active = paused,
                        activeColor = NexColors.Amber,
                        onClick = { paused = !paused },
                    )
                    if (zoomScale > 1.05f) {
                        SmallHudButton(
                            text = "重置缩放",
                            active = true,
                            onClick = {
                                zoomScale = 1f
                                panOffset = Offset.Zero
                            },
                        )
                    }
                    SmallHudIconPill(
                        icon = Icons.Rounded.KeyboardArrowUp,
                        label = "上滚",
                        onClick = {
                            scope.launch {
                                val cx = (activeDisplay?.x ?: 0) + (activeDisplay?.width ?: frameWidth) / 2
                                val cy = (activeDisplay?.y ?: 0) + (activeDisplay?.height ?: frameHeight) / 2
                                client.sendScroll(deltaY = 360, x = cx, y = cy)
                            }
                        },
                    )
                    SmallHudIconPill(
                        icon = Icons.Rounded.KeyboardArrowDown,
                        label = "下滚",
                        onClick = {
                            scope.launch {
                                val cx = (activeDisplay?.x ?: 0) + (activeDisplay?.width ?: frameWidth) / 2
                                val cy = (activeDisplay?.y ?: 0) + (activeDisplay?.height ?: frameHeight) / 2
                                client.sendScroll(deltaY = -360, x = cx, y = cy)
                            }
                        },
                    )
                    SmallHudButton(
                        text = "输入",
                        active = false,
                        onClick = { showTextDialog = true },
                    )
                    SmallHudButton(
                        text = "快捷键",
                        active = false,
                        onClick = { showHotkeyDialog = true },
                    )
                    SmallHudButton(
                        text = "剪贴板",
                        active = false,
                        onClick = { showClipboardDialog = true },
                    )
                    SmallHudButton(
                        text = if (privacyEnabled) "防窥开" else "防窥",
                        active = privacyEnabled,
                        activeColor = NexColors.Amber,
                        onClick = {
                            scope.launch {
                                client.togglePrivacy(!privacyEnabled)
                                    .onFailure { localBanner = it.message ?: "切换防窥失败" }
                            }
                        },
                    )
                    if (displays.size > 1) {
                        SmallHudButton(
                            text = "屏 ${activeDisplayIndex + 1}",
                            active = false,
                            onClick = { showDisplayDialog = true },
                        )
                    }
                    SmallHudButton(
                        text = preset.label,
                        active = false,
                        onClick = { showQualityDialog = true },
                    )
                    SmallHudIconPill(
                        icon = Icons.Rounded.PlayArrow,
                        label = "高刷串流",
                        tint = NexColors.Cyan,
                        onClick = {
                            scope.launch {
                                client.prepareStream()
                                    .onSuccess { stream ->
                                        val launched = ArtemisLauncher.launch(context, stream)
                                        localBanner = if (launched.launched) launched.message else "未安装 Artemis"
                                    }
                                    .onFailure {
                                        localBanner = it.message ?: "串流未就绪"
                                    }
                            }
                        },
                    )
                    if (session.grantedScopes.contains("shell_exec")) {
                        SmallHudButton(
                            text = "终端",
                            active = false,
                            onClick = { showShellDialog = true },
                        )
                    }
                    SmallHudIconPill(
                        icon = Icons.Rounded.Refresh,
                        label = "刷新",
                        onClick = {
                            scope.launch { client.queryDisplays() }
                        },
                    )
                }
            }
        }
    }

    if (showTextDialog) {
        TextInputDialog(
            onDismiss = { showTextDialog = false },
            onSend = { text, pressEnter ->
                showTextDialog = false
                scope.launch {
                    val res = if (text.isNotEmpty()) {
                        client.sendType(text, pressEnter = pressEnter)
                    } else if (pressEnter) {
                        client.sendHotkey(listOf("enter"))
                    } else {
                        Result.success(Unit)
                    }
                    res.onFailure { localBanner = it.message ?: "发送文本失败" }
                }
            },
        )
    }

    if (showHotkeyDialog) {
        AlertDialog(
            onDismissRequest = { showHotkeyDialog = false },
            containerColor = NexColors.BgSurface,
            title = { Text("快捷键", style = MaterialTheme.typography.titleMedium) },
            text = {
                FlowRow(
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                    verticalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    QuickHotkeys.forEach { hk ->
                        OutlinedButton(
                            onClick = {
                                showHotkeyDialog = false
                                scope.launch {
                                    client.sendHotkey(hk.keys)
                                        .onFailure { localBanner = it.message ?: "发送失败" }
                                }
                            },
                            border = BorderStroke(1.dp, NexColors.BorderStrong),
                            shape = RoundedCornerShape(10.dp),
                        ) {
                            Text(hk.label, color = NexColors.TextPrimary, fontSize = 13.sp)
                        }
                    }
                }
            },
            confirmButton = {
                TextButton(onClick = { showHotkeyDialog = false }) {
                    Text("关闭", color = NexColors.TextSecondary)
                }
            },
        )
    }

    if (showClipboardDialog) {
        ClipboardDialog(
            client = client,
            context = context,
            onNotice = { localBanner = it },
            onDismiss = { showClipboardDialog = false },
        )
    }

    if (showQualityDialog) {
        AlertDialog(
            onDismissRequest = { showQualityDialog = false },
            containerColor = NexColors.BgSurface,
            title = { Text("画面清晰度", style = MaterialTheme.typography.titleMedium) },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    QualityPreset.entries.forEach { option ->
                        val selected = option == preset
                        Surface(
                            modifier = Modifier
                                .fillMaxWidth()
                                .clickable {
                                    preset = option
                                    showQualityDialog = false
                                },
                            shape = RoundedCornerShape(10.dp),
                            color = if (selected) NexColors.CyanDim else NexColors.BgElevated,
                            border = BorderStroke(
                                1.dp,
                                if (selected) NexColors.CyanBorder else NexColors.Border,
                            ),
                        ) {
                            Row(
                                modifier = Modifier.padding(horizontal = 12.dp, vertical = 10.dp),
                                horizontalArrangement = Arrangement.SpaceBetween,
                                verticalAlignment = Alignment.CenterVertically,
                            ) {
                                Text(
                                    text = option.label,
                                    color = if (selected) NexColors.Cyan else NexColors.TextPrimary,
                                    fontWeight = FontWeight.Medium,
                                )
                                Text(
                                    text = "${option.maxWidth}px · Q${option.quality}",
                                    style = MaterialTheme.typography.labelSmall,
                                    color = NexColors.TextMuted,
                                )
                            }
                        }
                    }
                }
            },
            confirmButton = {
                TextButton(onClick = { showQualityDialog = false }) {
                    Text("关闭", color = NexColors.TextSecondary)
                }
            },
        )
    }

    if (showDisplayDialog) {
        AlertDialog(
            onDismissRequest = { showDisplayDialog = false },
            containerColor = NexColors.BgSurface,
            title = { Text("选择显示器", style = MaterialTheme.typography.titleMedium) },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    displays.forEach { d ->
                        val selected = d.index == activeDisplayIndex
                        Surface(
                            modifier = Modifier
                                .fillMaxWidth()
                                .clickable {
                                    activeDisplayIndex = d.index
                                    zoomScale = 1f
                                    panOffset = Offset.Zero
                                    showDisplayDialog = false
                                },
                            shape = RoundedCornerShape(10.dp),
                            color = if (selected) NexColors.CyanDim else NexColors.BgElevated,
                            border = BorderStroke(1.dp, if (selected) NexColors.CyanBorder else NexColors.Border),
                        ) {
                            Row(
                                modifier = Modifier.padding(horizontal = 12.dp, vertical = 10.dp),
                                horizontalArrangement = Arrangement.SpaceBetween,
                                verticalAlignment = Alignment.CenterVertically,
                            ) {
                                Text(
                                    text = buildString {
                                        append(d.name.ifBlank { "显示器 ${d.index + 1}" })
                                        if (d.primary) append(" · 主屏")
                                    },
                                    color = if (selected) NexColors.Cyan else NexColors.TextPrimary,
                                )
                                Text(
                                    text = "${d.width}×${d.height}",
                                    style = MaterialTheme.typography.labelSmall,
                                )
                            }
                        }
                    }
                }
            },
            confirmButton = {
                TextButton(onClick = { showDisplayDialog = false }) {
                    Text("关闭", color = NexColors.TextSecondary)
                }
            },
        )
    }

    if (showShellDialog) {
        ShellDialog(
            client = client,
            onDismiss = { showShellDialog = false },
        )
    }
}

@Composable
private fun SmallHudButton(
    text: String,
    active: Boolean,
    activeColor: Color = NexColors.Cyan,
    onClick: () -> Unit,
) {
    Surface(
        modifier = Modifier.clickable(onClick = onClick),
        shape = RoundedCornerShape(9.dp),
        color = if (active) activeColor.copy(alpha = 0.18f) else NexColors.BgElevated,
        border = BorderStroke(1.dp, if (active) activeColor.copy(alpha = 0.55f) else NexColors.Border),
    ) {
        Text(
            text = text,
            modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp),
            color = if (active) activeColor else NexColors.TextPrimary,
            fontSize = 12.sp,
            fontWeight = FontWeight.Medium,
        )
    }
}

@Composable
private fun SmallHudIconPill(
    icon: androidx.compose.ui.graphics.vector.ImageVector,
    label: String,
    tint: Color = NexColors.TextPrimary,
    onClick: () -> Unit,
) {
    Surface(
        modifier = Modifier.clickable(onClick = onClick),
        shape = RoundedCornerShape(9.dp),
        color = NexColors.BgElevated,
        border = BorderStroke(1.dp, NexColors.Border),
    ) {
        Row(
            modifier = Modifier.padding(horizontal = 9.dp, vertical = 6.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(4.dp),
        ) {
            Icon(
                imageVector = icon,
                contentDescription = label,
                tint = tint,
                modifier = Modifier.size(14.dp),
            )
            Text(
                text = label,
                color = tint,
                fontSize = 12.sp,
                fontWeight = FontWeight.Medium,
            )
        }
    }
}

@Composable
private fun TextInputDialog(
    onDismiss: () -> Unit,
    onSend: (String, Boolean) -> Unit,
) {
    var input by remember { mutableStateOf("") }
    var sendEnter by remember { mutableStateOf(false) }

    AlertDialog(
        onDismissRequest = onDismiss,
        containerColor = NexColors.BgSurface,
        title = { Text("发送文本", style = MaterialTheme.typography.titleMedium) },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                OutlinedTextField(
                    value = input,
                    onValueChange = { input = it },
                    placeholder = { Text("输入要发送到远端的文字") },
                    colors = nexTextFieldColors(),
                    singleLine = false,
                    maxLines = 4,
                    modifier = Modifier.fillMaxWidth(),
                )
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    modifier = Modifier.clickable { sendEnter = !sendEnter },
                ) {
                    Checkbox(
                        checked = sendEnter,
                        onCheckedChange = { sendEnter = it },
                        colors = CheckboxDefaults.colors(checkedColor = NexColors.Cyan),
                    )
                    Text("发送后按回车", style = MaterialTheme.typography.bodySmall, color = NexColors.TextPrimary)
                }
            }
        },
        confirmButton = {
            Button(
                onClick = { onSend(input, sendEnter) },
                colors = ButtonDefaults.buttonColors(
                    containerColor = NexColors.Cyan,
                    contentColor = Color(0xFF041411),
                ),
            ) {
                Text("发送")
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) {
                Text("取消", color = NexColors.TextSecondary)
            }
        },
    )
}

@Composable
private fun ClipboardDialog(
    client: NexDeskSignalingClient,
    context: Context,
    onNotice: (String) -> Unit,
    onDismiss: () -> Unit,
) {
    val scope = rememberCoroutineScope()
    var remoteText by remember { mutableStateOf("") }
    var loading by remember { mutableStateOf(true) }

    LaunchedEffect(Unit) {
        remoteText = client.getRemoteClipboard().getOrDefault("")
        loading = false
    }

    AlertDialog(
        onDismissRequest = onDismiss,
        containerColor = NexColors.BgSurface,
        title = { Text("远程剪贴板", style = MaterialTheme.typography.titleMedium) },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                if (loading) {
                    Text("读取中...", style = MaterialTheme.typography.bodySmall)
                } else {
                    OutlinedTextField(
                        value = remoteText,
                        onValueChange = { remoteText = it },
                        colors = nexTextFieldColors(),
                        maxLines = 5,
                        modifier = Modifier.fillMaxWidth(),
                    )
                }
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedButton(
                        onClick = {
                            val cm = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
                            cm.setPrimaryClip(ClipData.newPlainText("NexDesk", remoteText))
                            onNotice("已复制到手机")
                            onDismiss()
                        },
                        border = BorderStroke(1.dp, NexColors.BorderStrong),
                        modifier = Modifier.weight(1f),
                    ) {
                        Text("拉取到手机", fontSize = 12.sp, color = NexColors.TextPrimary)
                    }
                    Button(
                        onClick = {
                            val cm = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
                            val localText = cm.primaryClip?.getItemAt(0)?.coerceToText(context)?.toString()
                                ?: remoteText
                            scope.launch {
                                client.setRemoteClipboard(localText)
                                    .onSuccess {
                                        onNotice("已同步到电脑")
                                        onDismiss()
                                    }
                                    .onFailure { onNotice(it.message ?: "同步失败") }
                            }
                        },
                        colors = ButtonDefaults.buttonColors(
                            containerColor = NexColors.Cyan,
                            contentColor = Color(0xFF041411),
                        ),
                        modifier = Modifier.weight(1f),
                    ) {
                        Text("推送到电脑", fontSize = 12.sp)
                    }
                }
            }
        },
        confirmButton = {
            TextButton(onClick = onDismiss) {
                Text("关闭", color = NexColors.TextSecondary)
            }
        },
    )
}

@Composable
private fun ShellDialog(
    client: NexDeskSignalingClient,
    onDismiss: () -> Unit,
) {
    val scope = rememberCoroutineScope()
    var command by remember { mutableStateOf("") }
    var running by remember { mutableStateOf(false) }
    var result by remember { mutableStateOf<ShellResult?>(null) }
    var error by remember { mutableStateOf<String?>(null) }

    AlertDialog(
        onDismissRequest = onDismiss,
        containerColor = NexColors.BgSurface,
        title = { Text("远程终端", style = MaterialTheme.typography.titleMedium) },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                OutlinedTextField(
                    value = command,
                    onValueChange = { command = it },
                    placeholder = { Text("输入 PowerShell 命令") },
                    colors = nexTextFieldColors(),
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth(),
                )
                if (running) {
                    Text("执行中...", style = MaterialTheme.typography.labelSmall, color = NexColors.Cyan)
                }
                if (!error.isNullOrBlank()) {
                    Text(error!!, style = MaterialTheme.typography.labelSmall, color = NexColors.Danger)
                }
                result?.let { res ->
                    Surface(
                        shape = RoundedCornerShape(10.dp),
                        color = NexColors.BgInput,
                        border = BorderStroke(1.dp, NexColors.Border),
                        modifier = Modifier
                            .fillMaxWidth()
                            .heightIn(max = 220.dp),
                    ) {
                        Column(
                            modifier = Modifier
                                .verticalScroll(rememberScrollState())
                                .padding(10.dp),
                            verticalArrangement = Arrangement.spacedBy(4.dp),
                        ) {
                            Text(
                                text = "exit=${res.exitCode} · ${res.durationMs}ms",
                                style = MaterialTheme.typography.labelSmall,
                                color = if (res.exitCode == 0) NexColors.Cyan else NexColors.Danger,
                            )
                            val out = buildString {
                                if (res.stdout.isNotBlank()) append(res.stdout.trim())
                                if (res.stderr.isNotBlank()) {
                                    if (isNotEmpty()) append("\n")
                                    append(res.stderr.trim())
                                }
                            }.ifBlank { "(无输出)" }
                            Text(
                                text = out,
                                fontFamily = FontFamily.Monospace,
                                fontSize = 11.sp,
                                lineHeight = 15.sp,
                                color = NexColors.TextPrimary,
                            )
                        }
                    }
                }
            }
        },
        confirmButton = {
            Button(
                enabled = command.isNotBlank() && !running,
                onClick = {
                    val cmd = command.trim()
                    running = true
                    error = null
                    scope.launch {
                        client.execShell(cmd)
                            .onSuccess { result = it }
                            .onFailure { error = it.message ?: "执行失败" }
                        running = false
                    }
                },
                colors = ButtonDefaults.buttonColors(
                    containerColor = NexColors.Cyan,
                    contentColor = Color(0xFF041411),
                ),
            ) {
                Text("运行")
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) {
                Text("关闭", color = NexColors.TextSecondary)
            }
        },
    )
}
