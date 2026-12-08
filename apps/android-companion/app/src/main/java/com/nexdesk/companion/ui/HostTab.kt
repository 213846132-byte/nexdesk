package com.nexdesk.companion.ui

import android.app.Activity
import android.Manifest
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.pm.PackageManager
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.widget.Toast
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Delete
import androidx.compose.material.icons.rounded.Refresh
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Checkbox
import androidx.compose.material3.CheckboxDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.core.content.ContextCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.LifecycleOwner
import com.nexdesk.companion.data.NexDeskSignalingClient
import com.nexdesk.companion.host.NexDeskAccessibilityService
import com.nexdesk.companion.host.NexDeskHostManager
import com.nexdesk.companion.host.PendingAssistRequest
import com.nexdesk.companion.host.TrustedController

@Composable
fun HostTab(
    client: NexDeskSignalingClient,
    onOpenSettings: () -> Unit,
    onToast: (String) -> Unit,
) {
    val context = LocalContext.current
    val lifecycleOwner = context as LifecycleOwner
    val hostState by NexDeskHostManager.state.collectAsState()
    var allowOwnedDirect by remember { mutableStateOf(client.store.allowOwnedDirect) }
    var notificationPermissionGranted by remember {
        mutableStateOf(
            Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU ||
                ContextCompat.checkSelfPermission(context, Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED,
        )
    }
    var continueToCaptureAfterPermission by remember { mutableStateOf(false) }

    DisposableEffect(lifecycleOwner, context) {
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_RESUME) {
                notificationPermissionGranted = Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU ||
                    ContextCompat.checkSelfPermission(context, Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED
                allowOwnedDirect = client.store.allowOwnedDirect
            }
        }
        lifecycleOwner.lifecycle.addObserver(observer)
        onDispose { lifecycleOwner.lifecycle.removeObserver(observer) }
    }

    LaunchedEffect(Unit) {
        NexDeskHostManager.refreshPermissions(context)
    }

    LaunchedEffect(hostState.lastEvent) {
        val msg = hostState.lastEvent
        if (!msg.isNullOrBlank()) {
            onToast(msg)
            NexDeskHostManager.clearEvent()
        }
    }

    val projectionLauncher = rememberLauncherForActivityResult(
        contract = ActivityResultContracts.StartActivityForResult(),
    ) { result ->
        if (result.resultCode == Activity.RESULT_OK && result.data != null) {
            val serverUrl = client.store.serverUrl.trim()
            if (serverUrl.isEmpty()) {
                onToast("请先配置信令地址")
                onOpenSettings()
                return@rememberLauncherForActivityResult
            }
            NexDeskHostManager.startHost(
                context = context,
                resultCode = result.resultCode,
                projectionData = result.data!!,
                serverUrl = serverUrl,
                ownerToken = client.store.ownerToken.trim().ifEmpty { null },
                allowOwnedDirect = client.store.allowOwnedDirect,
                deviceName = client.store.controllerLabel.trim().ifEmpty { android.os.Build.MODEL ?: "Android" },
            )
        } else {
            onToast("已取消屏幕共享授权")
        }
    }

    fun launchScreenCapture() {
        val mgr = context.getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        projectionLauncher.launch(mgr.createScreenCaptureIntent())
    }

    val notificationPermissionLauncher = rememberLauncherForActivityResult(
        contract = ActivityResultContracts.RequestPermission(),
    ) { granted ->
        notificationPermissionGranted = granted
        if (continueToCaptureAfterPermission) {
            continueToCaptureAfterPermission = false
            if (!granted) Toast.makeText(context, "未允许通知，后台请求提醒可能无法弹出", Toast.LENGTH_SHORT).show()
            launchScreenCapture()
        }
    }

    fun requestNotificationPermissionThenCapture() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            ContextCompat.checkSelfPermission(context, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            continueToCaptureAfterPermission = true
            notificationPermissionLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
        } else {
            notificationPermissionGranted = true
            launchScreenCapture()
        }
    }

    fun copyText(label: String, value: String) {
        val cm = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
        cm.setPrimaryClip(ClipData.newPlainText(label, value))
        onToast("已复制 $label")
    }

    LazyColumn(
        modifier = Modifier.fillMaxSize(),
        contentPadding = PaddingValues(16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        // Active incoming remote control emergency bar
        val activeSessions = hostState.activeSessions
        if (activeSessions.isNotEmpty()) {
            item {
                NexCard(
                    containerColor = NexColors.DangerDim,
                    borderColor = NexColors.DangerBorder,
                ) {
                    Text("正在被远控", style = MaterialTheme.typography.titleMedium, color = NexColors.Danger)
                    activeSessions.forEach { session ->
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Text(
                                text = session.controllerLabel.ifBlank { session.controllerId },
                                style = MaterialTheme.typography.labelSmall,
                                color = NexColors.TextPrimary,
                                modifier = Modifier.weight(1f),
                            )
                            OutlinedButton(
                                onClick = { NexDeskHostManager.disconnectSession(session.sessionId) },
                                border = BorderStroke(1.dp, NexColors.DangerBorder),
                                shape = RoundedCornerShape(9.dp),
                                contentPadding = PaddingValues(horizontal = 12.dp, vertical = 4.dp),
                            ) {
                                Text("断开", color = NexColors.Danger, fontWeight = FontWeight.SemiBold)
                            }
                        }
                    }
                    if (activeSessions.size > 1) {
                        Button(
                            onClick = { NexDeskHostManager.disconnectAllSessions() },
                            colors = ButtonDefaults.buttonColors(containerColor = NexColors.Danger, contentColor = Color.White),
                            shape = RoundedCornerShape(9.dp),
                            modifier = Modifier.fillMaxWidth(),
                        ) { Text("全部断开", fontWeight = FontWeight.SemiBold) }
                    }
                }
            }
        }

        // Main Host status & start/stop card
        item {
            NexCard(
                borderColor = if (hostState.running && hostState.connected) NexColors.CyanBorder else NexColors.Border,
            ) {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Column(verticalArrangement = Arrangement.spacedBy(3.dp)) {
                        Text("本机被控共享", style = MaterialTheme.typography.titleMedium)
                        Text(
                            text = hostState.statusText,
                            style = MaterialTheme.typography.bodySmall,
                        )
                    }
                    NexStatusPill(
                        label = when {
                            hostState.running && hostState.connected -> "待连接"
                            hostState.running -> "连接中"
                            else -> "已停止"
                        },
                        accent = if (hostState.running && hostState.connected) NexColors.Cyan else NexColors.TextMuted,
                        background = if (hostState.running && hostState.connected) NexColors.CyanDim else NexColors.BgElevated,
                        showDot = true,
                    )
                }

                val ownerTokenConfigured = client.store.ownerToken.isNotBlank()
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .clip(RoundedCornerShape(10.dp))
                        .clickable {
                            if (ownerTokenConfigured && !hostState.running) {
                                allowOwnedDirect = !allowOwnedDirect
                                client.store.allowOwnedDirect = allowOwnedDirect
                            } else if (!ownerTokenConfigured) {
                                onOpenSettings()
                            }
                        }
                        .padding(vertical = 4.dp),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                        Text("自有设备免码直连（owned）", style = MaterialTheme.typography.bodyMedium)
                        Text(
                            text = when {
                                !ownerTokenConfigured -> "需先在设置页填写管理员令牌"
                                hostState.running -> "当前会话按 ${hostState.hostMode} 模式运行，停止后修改"
                                else -> "启用后持有管理员令牌的主控可直接连接"
                            },
                            style = MaterialTheme.typography.labelSmall,
                            color = if (ownerTokenConfigured) NexColors.TextMuted else NexColors.Cyan,
                        )
                    }
                    Switch(
                        checked = allowOwnedDirect,
                        enabled = ownerTokenConfigured && !hostState.running,
                        onCheckedChange = { enabled ->
                            allowOwnedDirect = enabled
                            client.store.allowOwnedDirect = enabled
                        },
                    )
                }

                // Permission readiness pills
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    PermissionTile(
                        title = "无障碍操控",
                        ready = hostState.accessibilityReady,
                        actionLabel = if (hostState.accessibilityReady) "已开启" else "去开启",
                        onClick = { NexDeskAccessibilityService.openSettings(context) },
                        modifier = Modifier.weight(1f),
                    )
                    PermissionTile(
                        title = "屏幕画面",
                        ready = hostState.projectionReady,
                        actionLabel = if (hostState.projectionReady) "已授权" else "待授权",
                        onClick = {
                            if (!hostState.running) requestNotificationPermissionThenCapture()
                        },
                        modifier = Modifier.weight(1f),
                    )
                }

                PermissionTile(
                    title = "后台协助横幅通知",
                    ready = notificationPermissionGranted,
                    actionLabel = if (notificationPermissionGranted) "已允许" else "去允许",
                    onClick = {
                        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                            continueToCaptureAfterPermission = false
                            notificationPermissionLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                        }
                    },
                    modifier = Modifier.fillMaxWidth(),
                )

                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    if (!hostState.running) {
                        Button(
                            onClick = {
                                if (client.store.serverUrl.isBlank()) {
                                    onToast("请先配置信令地址")
                                    onOpenSettings()
                                    return@Button
                                }
                                requestNotificationPermissionThenCapture()
                            },
                            colors = ButtonDefaults.buttonColors(
                                containerColor = NexColors.Cyan,
                                contentColor = Color(0xFF041411),
                            ),
                            shape = RoundedCornerShape(10.dp),
                            modifier = Modifier.weight(1f),
                        ) {
                            Text("开启被控共享", fontWeight = FontWeight.SemiBold)
                        }
                    } else {
                        OutlinedButton(
                            onClick = { NexDeskHostManager.stopHost(context) },
                            border = BorderStroke(1.dp, NexColors.DangerBorder),
                            shape = RoundedCornerShape(10.dp),
                            modifier = Modifier.weight(1f),
                        ) {
                            Text("停止共享", color = NexColors.Danger, fontWeight = FontWeight.SemiBold)
                        }
                    }

                    OutlinedButton(
                        onClick = { NexDeskHostManager.refreshPermissions(context) },
                        border = BorderStroke(1.dp, NexColors.BorderStrong),
                        shape = RoundedCornerShape(10.dp),
                    ) {
                        Text("刷新状态", color = NexColors.TextPrimary, fontSize = 13.sp)
                    }
                }
            }
        }

        // Assist code & PIN card
        if (hostState.running && hostState.assistCode.isNotBlank()) {
            item {
                NexCard(
                    containerColor = NexColors.BgSurface,
                    borderColor = NexColors.CyanBorder,
                ) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Text("本机识别码与验证码", style = MaterialTheme.typography.titleSmall, color = NexColors.TextSecondary)
                        IconButton(
                            onClick = { NexDeskHostManager.refreshAssistCode() },
                            modifier = Modifier.size(30.dp),
                        ) {
                            Icon(
                                imageVector = Icons.Rounded.Refresh,
                                contentDescription = "刷新验证码",
                                tint = NexColors.Cyan,
                                modifier = Modifier.size(18.dp),
                            )
                        }
                    }

                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(10.dp),
                    ) {
                        CodeBox(
                            label = "识别码",
                            value = hostState.assistCode,
                            accent = NexColors.Cyan,
                            modifier = Modifier.weight(1.4f),
                            onClick = { copyText("识别码", hostState.assistCode) },
                        )
                        CodeBox(
                            label = "验证码",
                            value = hostState.assistPin,
                            accent = NexColors.Blue,
                            modifier = Modifier.weight(1f),
                            onClick = { copyText("验证码", hostState.assistPin) },
                        )
                    }

                    Button(
                        onClick = {
                            copyText("连接码", "${hostState.assistCode} ${hostState.assistPin}")
                        },
                        colors = ButtonDefaults.buttonColors(
                            containerColor = NexColors.CyanDim,
                            contentColor = NexColors.Cyan,
                        ),
                        border = BorderStroke(1.dp, NexColors.CyanBorder),
                        shape = RoundedCornerShape(10.dp),
                        modifier = Modifier.fillMaxWidth(),
                    ) {
                        Text("一键复制识别码与验证码", fontWeight = FontWeight.SemiBold)
                    }
                }
            }
        }

        // Trusted controllers
        item {
            NexSectionHeader(
                title = "已信任主控端",
                trailing = "${hostState.trustedControllers.size}",
            )
        }

        if (hostState.trustedControllers.isEmpty()) {
            item {
                NexCard(containerColor = NexColors.BgInput) {
                    Text(
                        text = "暂无已记住的免码主控端",
                        style = MaterialTheme.typography.bodySmall,
                        color = NexColors.TextMuted,
                    )
                }
            }
        } else {
            items(hostState.trustedControllers, key = { it.trustId }) { ctrl ->
                TrustedControllerRow(
                    controller = ctrl,
                    onRevoke = { NexDeskHostManager.revokeTrustedController(ctrl.trustId) },
                )
            }
        }

        item { Spacer(modifier = Modifier.height(8.dp)) }
    }

}

@Composable
private fun PermissionTile(
    title: String,
    ready: Boolean,
    actionLabel: String,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
) {
    Surface(
        modifier = modifier.clickable(onClick = onClick),
        shape = RoundedCornerShape(10.dp),
        color = if (ready) NexColors.CyanDim else NexColors.BgInput,
        border = BorderStroke(1.dp, if (ready) NexColors.CyanBorder else NexColors.Border),
    ) {
        Row(
            modifier = Modifier.padding(horizontal = 10.dp, vertical = 9.dp),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(6.dp),
            ) {
                Box(
                    modifier = Modifier
                        .size(7.dp)
                        .clip(CircleShape)
                        .background(if (ready) NexColors.Cyan else NexColors.Amber),
                )
                Text(title, fontSize = 12.sp, color = NexColors.TextPrimary)
            }
            Text(
                text = actionLabel,
                fontSize = 11.sp,
                fontWeight = FontWeight.Medium,
                color = if (ready) NexColors.Cyan else NexColors.Amber,
            )
        }
    }
}

@Composable
private fun CodeBox(
    label: String,
    value: String,
    accent: Color,
    modifier: Modifier = Modifier,
    onClick: () -> Unit,
) {
    Surface(
        modifier = modifier.clickable(onClick = onClick),
        shape = RoundedCornerShape(10.dp),
        color = NexColors.BgInput,
        border = BorderStroke(1.dp, NexColors.Border),
    ) {
        Column(
            modifier = Modifier.padding(horizontal = 12.dp, vertical = 10.dp),
            verticalArrangement = Arrangement.spacedBy(3.dp),
        ) {
            Text(label, style = MaterialTheme.typography.labelSmall, color = NexColors.TextMuted)
            Text(
                text = value,
                fontSize = 19.sp,
                fontWeight = FontWeight.Bold,
                fontFamily = FontFamily.Monospace,
                color = accent,
            )
        }
    }
}

@Composable
private fun TrustedControllerRow(
    controller: TrustedController,
    onRevoke: () -> Unit,
) {
    NexCard {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                Text(
                    text = controller.controllerLabel.ifBlank { controller.controllerId },
                    style = MaterialTheme.typography.titleMedium,
                )
                Text(
                    text = controller.controllerId,
                    style = MaterialTheme.typography.labelSmall,
                    color = NexColors.TextMuted,
                )
            }
            IconButton(onClick = onRevoke, modifier = Modifier.size(32.dp)) {
                Icon(
                    imageVector = Icons.Rounded.Delete,
                    contentDescription = "撤销信任",
                    tint = NexColors.Danger,
                    modifier = Modifier.size(18.dp),
                )
            }
        }
    }
}

@Composable
internal fun AssistApprovalDialog(
    request: PendingAssistRequest,
    onApprove: (Boolean) -> Unit,
    onReject: () -> Unit,
) {
    var rememberController by remember(request.requestId) { mutableStateOf(true) }

    AlertDialog(
        onDismissRequest = onReject,
        containerColor = NexColors.BgSurface,
        title = { Text("远程协助请求", style = MaterialTheme.typography.titleMedium) },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Text(
                    text = "${request.controllerLabel.ifBlank { request.controllerId }} 请求远程查看并操控本机。",
                    style = MaterialTheme.typography.bodySmall,
                    color = NexColors.TextPrimary,
                )
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    modifier = Modifier.clickable { rememberController = !rememberController },
                ) {
                    Checkbox(
                        checked = rememberController,
                        onCheckedChange = { rememberController = it },
                        colors = CheckboxDefaults.colors(checkedColor = NexColors.Cyan),
                    )
                    Text(
                        text = "记住此主控端（下次免码直连）",
                        style = MaterialTheme.typography.bodySmall,
                        color = NexColors.TextPrimary,
                    )
                }
            }
        },
        confirmButton = {
            Button(
                onClick = { onApprove(rememberController) },
                colors = ButtonDefaults.buttonColors(
                    containerColor = NexColors.Cyan,
                    contentColor = Color(0xFF041411),
                ),
            ) {
                Text("允许连接", fontWeight = FontWeight.SemiBold)
            }
        },
        dismissButton = {
            TextButton(onClick = onReject) {
                Text("拒绝", color = NexColors.Danger)
            }
        },
    )
}
