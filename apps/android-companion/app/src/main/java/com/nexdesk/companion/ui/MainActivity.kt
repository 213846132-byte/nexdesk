package com.nexdesk.companion.ui

import android.os.Bundle
import android.os.SystemClock
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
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
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material.icons.rounded.Delete
import androidx.compose.material.icons.rounded.Home
import androidx.compose.material.icons.rounded.PlayArrow
import androidx.compose.material.icons.rounded.Refresh
import androidx.compose.material.icons.rounded.Settings
import androidx.compose.material.icons.rounded.Share
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.NavigationBarItemDefaults
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.input.VisualTransformation
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import com.nexdesk.companion.data.AppUpdater
import com.nexdesk.companion.data.DefaultNetworkObserver
import com.nexdesk.companion.data.Device
import com.nexdesk.companion.data.InstallOutcome
import com.nexdesk.companion.data.NexDeskSignalingClient
import com.nexdesk.companion.data.QuickParsers
import com.nexdesk.companion.data.SavedHost
import com.nexdesk.companion.data.UpdateState
import com.nexdesk.companion.host.NexDeskHostManager
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

private enum class MainTab(val label: String) {
    REMOTE("远程控制"),
    HOST("被控共享"),
    MESH("异地联机"),
    SETTINGS("设置"),
}

class MainActivity : ComponentActivity() {
    internal var desktopDevices: DesktopDevices? = null

    override fun dispatchKeyEvent(event: android.view.KeyEvent) =
        desktopDevices?.keyboard(event) == true || super.dispatchKeyEvent(event)

    override fun dispatchTouchEvent(event: android.view.MotionEvent) =
        desktopDevices?.mouse(event) == true || super.dispatchTouchEvent(event)

    override fun dispatchGenericMotionEvent(event: android.view.MotionEvent) =
        desktopDevices?.mouse(event) == true || super.dispatchGenericMotionEvent(event)

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (!hasFocus) desktopDevices?.reset()
    }

    override fun onPause() {
        desktopDevices?.reset()
        super.onPause()
    }

    private val openHostTabRequests = MutableStateFlow(0)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (intent.getBooleanExtra(EXTRA_OPEN_HOST_TAB, false)) openHostTabRequests.value++
        setContent {
            NexDeskTheme {
                NexDeskApp(openHostTabRequests.asStateFlow(), lifecycle)
            }
        }
    }

    override fun onNewIntent(intent: android.content.Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        if (intent.getBooleanExtra(EXTRA_OPEN_HOST_TAB, false)) openHostTabRequests.value++
    }

    companion object {
        private const val EXTRA_OPEN_HOST_TAB = "com.nexdesk.companion.OPEN_HOST_TAB"
    }
}

@Composable
private fun NexDeskApp(openHostTabRequests: kotlinx.coroutines.flow.StateFlow<Int>, lifecycle: Lifecycle) {
    val activityContext = LocalContext.current
    val context = activityContext.applicationContext
    val scope = rememberCoroutineScope()
    val client = remember { NexDeskSignalingClient(context) }
    val updater = remember { AppUpdater(context, client.store) }

    val connected by client.connected.collectAsState()
    val account by client.account.collectAsState()
    val statusText by client.statusText.collectAsState()
    val lastNotice by client.lastNotice.collectAsState()
    val session by client.session.collectAsState()
    val updateState by updater.state.collectAsState()
    val hostState by NexDeskHostManager.state.collectAsState()
    val openHostTabRequest by openHostTabRequests.collectAsState()

    var currentTab by remember { mutableStateOf(MainTab.REMOTE) }
    var localToast by remember { mutableStateOf<String?>(null) }
    var showUpdateDialog by remember { mutableStateOf(false) }

    LaunchedEffect(openHostTabRequest) {
        if (openHostTabRequest > 0) currentTab = MainTab.HOST
    }

    LaunchedEffect(Unit) {
        val url = client.store.serverUrl.trim()
        if (url.isNotEmpty()) {
            client.connect(
                serverUrl = url,
                token = client.store.ownerToken.trim().ifEmpty { null },
                label = client.store.controllerLabel.trim().ifEmpty { null },
            )
        }
        launch { updater.checkForUpdates(silent = true) }
    }

    DisposableEffect(client, lifecycle) {
        val networkObserver = DefaultNetworkObserver.create(context, client::networkChanged)?.also {
            client.networkChanged(it.initiallyAvailable)
            it.register()
        }
        var stoppedAt: Long? = null
        val lifecycleObserver = LifecycleEventObserver { _, event ->
            when (event) {
                Lifecycle.Event.ON_STOP -> stoppedAt = SystemClock.elapsedRealtime()
                Lifecycle.Event.ON_START -> {
                    val stopped = stoppedAt
                    stoppedAt = null
                    if (stopped != null && SystemClock.elapsedRealtime() - stopped >= 10_000L) {
                        client.resumedAfterSleep()
                    }
                }
                else -> Unit
            }
        }
        lifecycle.addObserver(lifecycleObserver)
        onDispose {
            lifecycle.removeObserver(lifecycleObserver)
            networkObserver?.unregister()
            client.disconnect()
        }
    }

    LaunchedEffect(localToast) {
        if (localToast != null) {
            delay(2500L)
            localToast = null
        }
    }

    val activeSession = session
    if (activeSession != null) {
        key(activeSession.sessionId) {
            RemoteDesktopScreen(client = client, session = activeSession)
        }
    } else Scaffold(
        containerColor = NexColors.BgCanvas,
        topBar = {
            Surface(
                color = NexColors.BgCanvas,
                border = BorderStroke(0.dp, Color.Transparent),
            ) {
                Column(modifier = Modifier.statusBarsPadding()) {
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(horizontal = 16.dp, vertical = 12.dp),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(10.dp),
                        ) {
                            Box(
                                modifier = Modifier
                                    .size(32.dp)
                                    .clip(RoundedCornerShape(9.dp))
                                    .background(NexColors.CyanDim),
                                contentAlignment = Alignment.Center,
                            ) {
                                Text(
                                    text = "N",
                                    color = NexColors.Cyan,
                                    fontWeight = FontWeight.Bold,
                                    fontSize = 16.sp,
                                    fontFamily = FontFamily.Monospace,
                                )
                            }
                            Column {
                                Text("NexDesk", style = MaterialTheme.typography.titleMedium)
                                Text(
                                    text = account?.let { "${it.displayName} · $statusText" } ?: statusText,
                                    style = MaterialTheme.typography.labelSmall,
                                    color = NexColors.TextMuted,
                                )
                            }
                        }

                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(6.dp),
                        ) {
                            NexStatusPill(
                                label = if (connected) "在线" else "离线",
                                accent = if (connected) NexColors.Cyan else NexColors.Amber,
                                background = if (connected) NexColors.CyanDim else NexColors.AmberDim,
                                showDot = true,
                            )
                            IconButton(
                                onClick = {
                                    if (connected) {
                                        client.refreshAll()
                                    } else {
                                        val url = client.store.serverUrl.trim()
                                        if (url.isNotEmpty()) {
                                            client.connect(
                                                serverUrl = url,
                                                token = client.store.ownerToken.trim().ifEmpty { null },
                                                label = client.store.controllerLabel.trim().ifEmpty { null },
                                            )
                                        } else {
                                            currentTab = MainTab.SETTINGS
                                        }
                                    }
                                },
                                modifier = Modifier.size(34.dp),
                            ) {
                                Icon(
                                    imageVector = Icons.Rounded.Refresh,
                                    contentDescription = "刷新",
                                    tint = NexColors.TextSecondary,
                                    modifier = Modifier.size(18.dp),
                                )
                            }
                        }
                    }

                    val notice = localToast ?: lastNotice
                    if (!notice.isNullOrBlank()) {
                        Surface(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(horizontal = 16.dp, vertical = 4.dp),
                            shape = RoundedCornerShape(10.dp),
                            color = NexColors.BgElevated,
                            border = BorderStroke(1.dp, NexColors.CyanBorder),
                        ) {
                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .padding(start = 12.dp, end = 6.dp, top = 6.dp, bottom = 6.dp),
                                horizontalArrangement = Arrangement.SpaceBetween,
                                verticalAlignment = Alignment.CenterVertically,
                            ) {
                                Text(
                                    text = notice,
                                    style = MaterialTheme.typography.bodySmall,
                                    color = NexColors.TextPrimary,
                                    modifier = Modifier.weight(1f),
                                )
                                IconButton(
                                    onClick = {
                                        localToast = null
                                        client.clearNotice()
                                    },
                                    modifier = Modifier.size(26.dp),
                                ) {
                                    Icon(
                                        imageVector = Icons.Rounded.Close,
                                        contentDescription = "关闭",
                                        tint = NexColors.TextMuted,
                                        modifier = Modifier.size(14.dp),
                                    )
                                }
                            }
                        }
                    }

                    val availableUpdate = updateState as? UpdateState.Available
                    if (availableUpdate != null && !showUpdateDialog) {
                        Surface(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(horizontal = 16.dp, vertical = 4.dp)
                                .clickable { showUpdateDialog = true },
                            shape = RoundedCornerShape(10.dp),
                            color = NexColors.CyanDim,
                            border = BorderStroke(1.dp, NexColors.CyanBorder),
                        ) {
                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .padding(horizontal = 12.dp, vertical = 7.dp),
                                horizontalArrangement = Arrangement.SpaceBetween,
                                verticalAlignment = Alignment.CenterVertically,
                            ) {
                                Text(
                                    text = "发现新版本 v${availableUpdate.release.versionName}",
                                    style = MaterialTheme.typography.bodySmall,
                                    color = NexColors.Cyan,
                                    fontWeight = FontWeight.Medium,
                                )
                                Text(
                                    text = "立即更新",
                                    style = MaterialTheme.typography.labelMedium,
                                    color = NexColors.TextPrimary,
                                    fontWeight = FontWeight.SemiBold,
                                )
                            }
                        }
                    }

                    Box(
                        modifier = Modifier
                            .fillMaxWidth()
                            .height(1.dp)
                            .background(NexColors.Border),
                    )
                }
            }
        },
        bottomBar = {
            NavigationBar(
                containerColor = NexColors.BgSurface,
                tonalElevation = 0.dp,
                modifier = Modifier.navigationBarsPadding(),
            ) {
                NavigationBarItem(
                    selected = currentTab == MainTab.REMOTE,
                    onClick = { currentTab = MainTab.REMOTE },
                    icon = { Icon(Icons.Rounded.Home, contentDescription = null) },
                    label = { Text(MainTab.REMOTE.label, fontSize = 11.sp) },
                    colors = navBarColors(),
                )
                NavigationBarItem(
                    selected = currentTab == MainTab.HOST,
                    onClick = { currentTab = MainTab.HOST },
                    icon = { Icon(Icons.Rounded.PlayArrow, contentDescription = null) },
                    label = { Text(MainTab.HOST.label, fontSize = 11.sp) },
                    colors = navBarColors(),
                )
                NavigationBarItem(
                    selected = currentTab == MainTab.MESH,
                    onClick = { currentTab = MainTab.MESH },
                    icon = { Icon(Icons.Rounded.Share, contentDescription = null) },
                    label = { Text(MainTab.MESH.label, fontSize = 11.sp) },
                    colors = navBarColors(),
                )
                NavigationBarItem(
                    selected = currentTab == MainTab.SETTINGS,
                    onClick = { currentTab = MainTab.SETTINGS },
                    icon = { Icon(Icons.Rounded.Settings, contentDescription = null) },
                    label = { Text(MainTab.SETTINGS.label, fontSize = 11.sp) },
                    colors = navBarColors(),
                )
            }
        },
    ) { innerPadding ->
        Box(
            modifier = Modifier
                .fillMaxSize()
                .padding(innerPadding),
        ) {
            when (currentTab) {
                MainTab.REMOTE -> RemoteTab(
                    client = client,
                    onOpenSettings = { currentTab = MainTab.SETTINGS },
                )
                MainTab.HOST -> HostTab(
                    client = client,
                    onOpenSettings = { currentTab = MainTab.SETTINGS },
                    onToast = { localToast = it },
                )
                MainTab.MESH -> MeshTab(
                    client = client,
                    onToast = { localToast = it },
                )
                MainTab.SETTINGS -> SettingsTab(
                    client = client,
                    updater = updater,
                    onOpenUpdateDialog = { showUpdateDialog = true },
                    onToast = { localToast = it },
                )
            }
        }
    }

    if (showUpdateDialog) {
        UpdateDialog(
            state = updateState,
            currentVersion = updater.currentVersionName,
            onStartDownload = { release ->
                scope.launch { updater.downloadUpdate(release) }
            },
            onInstall = { apkFile ->
                when (updater.installApk(activityContext, apkFile)) {
                    InstallOutcome.LAUNCHED -> showUpdateDialog = false
                    InstallOutcome.NEEDS_PERMISSION -> localToast = "请允许安装未知应用后再次点击安装"
                    InstallOutcome.FAILED -> localToast = "无法唤起安装器"
                }
            },
            onDismiss = { showUpdateDialog = false },
        )
    }

    val pending = hostState.pendingRequest
    if (pending != null) {
        AssistApprovalDialog(
            request = pending,
            onApprove = { rememberController ->
                NexDeskHostManager.approvePendingIfMatching(pending.requestId, rememberController)
            },
            onReject = { NexDeskHostManager.rejectPendingIfMatching(pending.requestId) },
        )
    }
}

@Composable
private fun navBarColors() = NavigationBarItemDefaults.colors(
    selectedIconColor = NexColors.Cyan,
    selectedTextColor = NexColors.Cyan,
    indicatorColor = NexColors.CyanDim,
    unselectedIconColor = NexColors.TextMuted,
    unselectedTextColor = NexColors.TextMuted,
)

@Composable
private fun RemoteTab(
    client: NexDeskSignalingClient,
    onOpenSettings: () -> Unit,
) {
    val connected by client.connected.collectAsState()
    val savedHosts by client.savedHosts.collectAsState()
    val devices by client.devices.collectAsState()

    var quickInput by remember { mutableStateOf("") }
    val parsedQuick = remember(quickInput) { QuickParsers.parseQuickConnect(quickInput) }

    LazyColumn(
        modifier = Modifier.fillMaxSize(),
        contentPadding = PaddingValues(16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        if (!connected) {
            item {
                NexCard(
                    containerColor = NexColors.AmberDim,
                    borderColor = NexColors.AmberBorder,
                ) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Column(modifier = Modifier.weight(1f)) {
                            Text("未连接信令服务", style = MaterialTheme.typography.titleSmall, color = NexColors.Amber)
                            Text(
                                text = client.store.serverUrl.ifBlank { "请配置信令服务器地址" },
                                style = MaterialTheme.typography.labelSmall,
                                color = NexColors.TextSecondary,
                            )
                        }
                        OutlinedButton(
                            onClick = onOpenSettings,
                            border = BorderStroke(1.dp, NexColors.AmberBorder),
                            shape = RoundedCornerShape(9.dp),
                        ) {
                            Text("配置", color = NexColors.Amber, fontSize = 12.sp)
                        }
                    }
                }
            }
        }

        // Single-box paste quick connect
        item {
            NexCard(borderColor = NexColors.CyanBorder.copy(alpha = 0.7f)) {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Text("极速直连", style = MaterialTheme.typography.titleMedium)
                    if (parsedQuick != null) {
                        NexStatusPill(
                            label = "${parsedQuick.first} / ${parsedQuick.second}",
                            accent = NexColors.Cyan,
                            background = NexColors.CyanDim,
                        )
                    }
                }

                OutlinedTextField(
                    value = quickInput,
                    onValueChange = { quickInput = it },
                    placeholder = { Text("粘贴识别码与 6 位验证码") },
                    colors = nexTextFieldColors(),
                    singleLine = false,
                    maxLines = 3,
                    modifier = Modifier.fillMaxWidth(),
                )

                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.End,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Button(
                        enabled = connected && parsedQuick != null,
                        onClick = {
                            val pair = parsedQuick ?: return@Button
                            client.connectAssist(
                                assistCode = pair.first,
                                pin = pair.second,
                            )
                        },
                        colors = ButtonDefaults.buttonColors(
                            containerColor = NexColors.Cyan,
                            contentColor = Color(0xFF041411),
                        ),
                        shape = RoundedCornerShape(10.dp),
                    ) {
                        Text("连接", fontWeight = FontWeight.SemiBold)
                    }
                }
            }
        }

        // Saved trusted hosts
        item {
            NexSectionHeader(
                title = "固定设备",
                trailing = "${savedHosts.size}",
            )
        }

        if (savedHosts.isEmpty()) {
            item {
                NexCard(containerColor = NexColors.BgInput) {
                    Text(
                        text = "暂无已记住的免码设备",
                        style = MaterialTheme.typography.bodySmall,
                        color = NexColors.TextMuted,
                    )
                }
            }
        } else {
            items(savedHosts, key = { it.deviceId }) { host ->
                SavedHostCard(
                    host = host,
                    connected = connected,
                    onConnect = { client.connectTrusted(host.deviceId) },
                    onRemove = { client.removeSavedHost(host.deviceId) },
                )
            }
        }

        // Owner devices
        if (devices.isNotEmpty()) {
            item {
                NexSectionHeader(
                    title = "自有设备",
                    trailing = "${devices.count { it.online }}/${devices.size}",
                )
            }
            items(devices, key = { it.deviceId }) { device ->
                OwnedDeviceCard(
                    device = device,
                    connected = connected,
                    onConnect = { client.connectOwned(device.deviceId) },
                    onWake = {
                        val mac = device.macAddresses.firstOrNull() ?: return@OwnedDeviceCard
                        client.wakeOnLan(device.deviceId, mac)
                    },
                )
            }
        }

        item { Spacer(modifier = Modifier.height(8.dp)) }
    }
}

@Composable
private fun SavedHostCard(
    host: SavedHost,
    connected: Boolean,
    onConnect: () -> Unit,
    onRemove: () -> Unit,
) {
    NexCard {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Row(
                modifier = Modifier.weight(1f),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(10.dp),
            ) {
                Box(
                    modifier = Modifier
                        .size(9.dp)
                        .clip(CircleShape)
                        .background(if (host.online) NexColors.Cyan else NexColors.TextMuted),
                )
                Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
                    Text(host.name, style = MaterialTheme.typography.titleMedium)
                    Text(
                        text = host.hostname.ifBlank { host.deviceId },
                        style = MaterialTheme.typography.labelSmall,
                        color = NexColors.TextMuted,
                    )
                }
            }

            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(6.dp),
            ) {
                Button(
                    enabled = connected && host.online,
                    onClick = onConnect,
                    colors = ButtonDefaults.buttonColors(
                        containerColor = NexColors.Cyan,
                        contentColor = Color(0xFF041411),
                    ),
                    shape = RoundedCornerShape(9.dp),
                    contentPadding = PaddingValues(horizontal = 14.dp, vertical = 6.dp),
                ) {
                    Text("直连", fontSize = 13.sp, fontWeight = FontWeight.SemiBold)
                }
                IconButton(onClick = onRemove, modifier = Modifier.size(32.dp)) {
                    Icon(
                        imageVector = Icons.Rounded.Delete,
                        contentDescription = "移除",
                        tint = NexColors.TextMuted,
                        modifier = Modifier.size(18.dp),
                    )
                }
            }
        }
    }
}

@Composable
private fun OwnedDeviceCard(
    device: Device,
    connected: Boolean,
    onConnect: () -> Unit,
    onWake: () -> Unit,
) {
    val hasIpv6 = device.endpoints.any { it.kind.contains("ipv6", ignoreCase = true) }

    NexCard {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Column(
                modifier = Modifier.weight(1f),
                verticalArrangement = Arrangement.spacedBy(4.dp),
            ) {
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    Box(
                        modifier = Modifier
                            .size(8.dp)
                            .clip(CircleShape)
                            .background(if (device.online) NexColors.Cyan else NexColors.TextMuted),
                    )
                    Text(device.name, style = MaterialTheme.typography.titleMedium)
                }
                Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    NexStatusPill(
                        label = device.platform,
                        accent = NexColors.TextSecondary,
                        background = NexColors.BgElevated,
                    )
                    if (hasIpv6) {
                        NexStatusPill(
                            label = "IPv6",
                            accent = NexColors.Cyan,
                            background = NexColors.CyanDim,
                        )
                    }
                    if (device.apolloRunning) {
                        NexStatusPill(
                            label = "Apollo",
                            accent = NexColors.Blue,
                            background = NexColors.BlueDim,
                        )
                    }
                }
            }

            if (device.online) {
                Button(
                    enabled = connected,
                    onClick = onConnect,
                    colors = ButtonDefaults.buttonColors(
                        containerColor = NexColors.Cyan,
                        contentColor = Color(0xFF041411),
                    ),
                    shape = RoundedCornerShape(9.dp),
                    contentPadding = PaddingValues(horizontal = 14.dp, vertical = 6.dp),
                ) {
                    Text("连接", fontSize = 13.sp, fontWeight = FontWeight.SemiBold)
                }
            } else if (device.macAddresses.isNotEmpty()) {
                OutlinedButton(
                    enabled = connected,
                    onClick = onWake,
                    border = BorderStroke(1.dp, NexColors.AmberBorder),
                    shape = RoundedCornerShape(9.dp),
                    contentPadding = PaddingValues(horizontal = 12.dp, vertical = 6.dp),
                ) {
                    Text("唤醒", fontSize = 13.sp, color = NexColors.Amber)
                }
            }
        }
    }
}

@Composable
private fun SettingsTab(
    client: NexDeskSignalingClient,
    updater: AppUpdater,
    onOpenUpdateDialog: () -> Unit,
    onToast: (String) -> Unit,
) {
    val activityContext = LocalContext.current
    val scope = rememberCoroutineScope()
    val connected by client.connected.collectAsState()
    val account by client.account.collectAsState()
    val updateState by updater.state.collectAsState()

    var serverUrl by remember { mutableStateOf(client.store.serverUrl) }
    var ownerToken by remember { mutableStateOf(client.store.ownerToken) }
    var controllerLabel by remember { mutableStateOf(client.store.controllerLabel) }
    var updateMirror by remember { mutableStateOf(client.store.updateMirror) }
    var showToken by remember { mutableStateOf(false) }

    var accountUsername by remember { mutableStateOf(client.store.accountUsername) }
    var accountPassword by remember { mutableStateOf("") }
    var accountDisplayName by remember { mutableStateOf("") }
    var registerMode by remember { mutableStateOf(false) }
    var registrationOpen by remember { mutableStateOf(true) }
    var accountBusy by remember { mutableStateOf(false) }

    LaunchedEffect(serverUrl) {
        val clean = serverUrl.trim()
        if (clean.startsWith("ws://", true) || clean.startsWith("wss://", true)) {
            client.fetchAccountStatus(clean).onSuccess { st ->
                registrationOpen = st.registrationOpen
                if (!st.hasAccounts && st.registrationOpen) {
                    registerMode = true
                }
            }
        }
    }

    LazyColumn(
        modifier = Modifier.fillMaxSize(),
        contentPadding = PaddingValues(16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        item {
            NexCard(
                borderColor = if (account != null) NexColors.CyanBorder else NexColors.Border,
            ) {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Text("账号与设备自动绑定", style = MaterialTheme.typography.titleMedium)
                    if (account != null) {
                        NexStatusPill(
                            label = account!!.displayName,
                            accent = NexColors.Cyan,
                            background = NexColors.CyanDim,
                            showDot = true,
                        )
                    }
                }

                if (account != null) {
                    Text(
                        text = "@${account!!.username} · 已绑定到名下设备池",
                        style = MaterialTheme.typography.bodySmall,
                        color = NexColors.TextSecondary,
                    )
                    OutlinedButton(
                        enabled = !accountBusy,
                        onClick = {
                            accountBusy = true
                            scope.launch {
                                client.logoutAccount()
                                    .onSuccess {
                                        ownerToken = ""
                                        onToast("已退出账号")
                                    }
                                    .onFailure { onToast(it.message ?: "退出失败") }
                                accountBusy = false
                            }
                        },
                        border = BorderStroke(1.dp, NexColors.DangerBorder),
                        shape = RoundedCornerShape(10.dp),
                        modifier = Modifier.fillMaxWidth(),
                    ) {
                        Text("退出登录", color = NexColors.Danger)
                    }
                } else {
                    OutlinedTextField(
                        value = accountUsername,
                        onValueChange = { accountUsername = it },
                        label = { Text("账号") },
                        colors = nexTextFieldColors(),
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth(),
                    )
                    if (registerMode) {
                        OutlinedTextField(
                            value = accountDisplayName,
                            onValueChange = { accountDisplayName = it },
                            label = { Text("昵称（可选）") },
                            colors = nexTextFieldColors(),
                            singleLine = true,
                            modifier = Modifier.fillMaxWidth(),
                        )
                    }
                    OutlinedTextField(
                        value = accountPassword,
                        onValueChange = { accountPassword = it },
                        label = { Text("密码") },
                        colors = nexTextFieldColors(),
                        singleLine = true,
                        visualTransformation = PasswordVisualTransformation(),
                        modifier = Modifier.fillMaxWidth(),
                    )

                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        Button(
                            enabled = !accountBusy && serverUrl.isNotBlank() && accountUsername.isNotBlank() && accountPassword.isNotEmpty(),
                            onClick = {
                                val cleanUrl = serverUrl.trim()
                                client.store.serverUrl = cleanUrl
                                client.store.controllerLabel = controllerLabel.trim().ifEmpty { "Android" }
                                accountBusy = true
                                scope.launch {
                                    val res = if (registerMode) {
                                        client.registerAccount(
                                            cleanUrl,
                                            accountUsername.trim(),
                                            accountPassword,
                                            accountDisplayName.trim().ifEmpty { null },
                                        )
                                    } else {
                                        client.loginAccount(cleanUrl, accountUsername.trim(), accountPassword)
                                    }
                                    res.onSuccess {
                                        ownerToken = client.store.ownerToken
                                        accountPassword = ""
                                        onToast("已登录 ${it.displayName}，设备已自动绑定")
                                    }.onFailure {
                                        onToast(it.message ?: "登录失败")
                                    }
                                    accountBusy = false
                                }
                            },
                            colors = ButtonDefaults.buttonColors(
                                containerColor = NexColors.Cyan,
                                contentColor = Color(0xFF041411),
                            ),
                            shape = RoundedCornerShape(10.dp),
                            modifier = Modifier.weight(1f),
                        ) {
                            Text(if (accountBusy) "处理中…" else if (registerMode) "创建并绑定" else "登录并绑定", fontWeight = FontWeight.SemiBold)
                        }

                        if (registrationOpen) {
                            OutlinedButton(
                                onClick = { registerMode = !registerMode },
                                border = BorderStroke(1.dp, NexColors.BorderStrong),
                                shape = RoundedCornerShape(10.dp),
                            ) {
                                Text(if (registerMode) "去登录" else "首次注册", color = NexColors.TextPrimary)
                            }
                        }
                    }
                }
            }
        }

        item {
            NexCard {
                Text("信令连接", style = MaterialTheme.typography.titleMedium)

                OutlinedTextField(
                    value = serverUrl,
                    onValueChange = { serverUrl = it },
                    label = { Text("信令地址") },
                    placeholder = { Text("wss://signaling.example.com/ws") },
                    colors = nexTextFieldColors(),
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth(),
                )

                OutlinedTextField(
                    value = ownerToken,
                    onValueChange = { ownerToken = it },
                    label = { Text("管理员令牌（可选）") },
                    colors = nexTextFieldColors(),
                    singleLine = true,
                    visualTransformation = if (showToken) VisualTransformation.None else PasswordVisualTransformation(),
                    trailingIcon = {
                        Text(
                            text = if (showToken) "隐藏" else "显示",
                            color = NexColors.Cyan,
                            fontSize = 12.sp,
                            modifier = Modifier
                                .clickable { showToken = !showToken }
                                .padding(horizontal = 10.dp),
                        )
                    },
                    modifier = Modifier.fillMaxWidth(),
                )

                OutlinedTextField(
                    value = controllerLabel,
                    onValueChange = { controllerLabel = it },
                    label = { Text("本机名称") },
                    colors = nexTextFieldColors(),
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth(),
                )

                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    Button(
                        enabled = serverUrl.isNotBlank(),
                        onClick = {
                            val cleanUrl = serverUrl.trim()
                            val cleanToken = ownerToken.trim()
                            val cleanLabel = controllerLabel.trim().ifEmpty { "Android" }
                            client.store.serverUrl = cleanUrl
                            client.store.ownerToken = cleanToken
                            client.store.controllerLabel = cleanLabel
                            client.connect(
                                serverUrl = cleanUrl,
                                token = cleanToken.ifEmpty { null },
                                label = cleanLabel,
                            )
                            onToast("正在连接信令")
                        },
                        colors = ButtonDefaults.buttonColors(
                            containerColor = NexColors.Cyan,
                            contentColor = Color(0xFF041411),
                        ),
                        shape = RoundedCornerShape(10.dp),
                        modifier = Modifier.weight(1f),
                    ) {
                        Text("保存并连接", fontWeight = FontWeight.SemiBold)
                    }

                    if (connected) {
                        OutlinedButton(
                            onClick = {
                                client.disconnect()
                                onToast("已断开连接")
                            },
                            border = BorderStroke(1.dp, NexColors.DangerBorder),
                            shape = RoundedCornerShape(10.dp),
                        ) {
                            Text("断开", color = NexColors.Danger)
                        }
                    }
                }
            }
        }

        item {
            NexCard {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Text("应用更新", style = MaterialTheme.typography.titleMedium)
                    NexStatusPill(
                        label = "v${updater.currentVersionName}",
                        accent = NexColors.Cyan,
                        background = NexColors.CyanDim,
                    )
                }

                when (val s = updateState) {
                    is UpdateState.Idle -> {
                        Text(
                            text = "ID: ${client.store.controllerId}",
                            style = MaterialTheme.typography.labelSmall,
                            color = NexColors.TextMuted,
                        )
                    }
                    is UpdateState.Checking -> {
                        LinearProgressIndicator(
                            color = NexColors.Cyan,
                            trackColor = NexColors.BgElevated,
                            modifier = Modifier.fillMaxWidth(),
                        )
                        Text("正在检查新版本…", style = MaterialTheme.typography.labelSmall, color = NexColors.Cyan)
                    }
                    is UpdateState.UpToDate -> {
                        Text(
                            text = "已是最新版本（v${s.currentVersion}）",
                            style = MaterialTheme.typography.bodySmall,
                            color = NexColors.Cyan,
                        )
                    }
                    is UpdateState.Available -> {
                        Text(
                            text = "发现新版本 v${s.release.versionName}",
                            style = MaterialTheme.typography.bodySmall,
                            color = NexColors.Cyan,
                        )
                    }
                    is UpdateState.Downloading -> {
                        val ratio = if (s.totalBytes > 0L) {
                            (s.bytesRead.toFloat() / s.totalBytes.toFloat()).coerceIn(0f, 1f)
                        } else {
                            -1f
                        }
                        if (ratio >= 0f) {
                            LinearProgressIndicator(
                                progress = { ratio },
                                color = NexColors.Cyan,
                                trackColor = NexColors.BgElevated,
                                modifier = Modifier.fillMaxWidth(),
                            )
                            Text(
                                text = "下载中 ${formatBytes(s.bytesRead)} / ${formatBytes(s.totalBytes)} (${(ratio * 100).toInt()}%)",
                                style = MaterialTheme.typography.labelSmall,
                                color = NexColors.Cyan,
                            )
                        } else {
                            LinearProgressIndicator(
                                color = NexColors.Cyan,
                                trackColor = NexColors.BgElevated,
                                modifier = Modifier.fillMaxWidth(),
                            )
                            Text(
                                text = "下载中 ${formatBytes(s.bytesRead)}",
                                style = MaterialTheme.typography.labelSmall,
                                color = NexColors.Cyan,
                            )
                        }
                    }
                    is UpdateState.Verifying -> {
                        LinearProgressIndicator(
                            color = NexColors.Blue,
                            trackColor = NexColors.BgElevated,
                            modifier = Modifier.fillMaxWidth(),
                        )
                        Text("正在校验安装包…", style = MaterialTheme.typography.labelSmall, color = NexColors.Blue)
                    }
                    is UpdateState.ReadyToInstall -> {
                        Text(
                            text = "v${s.release.versionName} 已下载完成",
                            style = MaterialTheme.typography.bodySmall,
                            color = NexColors.Cyan,
                        )
                    }
                    is UpdateState.Error -> {
                        Text(
                            text = s.message,
                            style = MaterialTheme.typography.bodySmall,
                            color = NexColors.Danger,
                        )
                    }
                }

                OutlinedTextField(
                    value = updateMirror,
                    onValueChange = { updateMirror = it },
                    label = { Text("更新源 / 加速前缀（可选）") },
                    placeholder = { Text("留空走 GitHub 官方，或填加速前缀 / 清单 URL") },
                    colors = nexTextFieldColors(),
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth(),
                )

                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    when (val s = updateState) {
                        is UpdateState.Available -> {
                            Button(
                                onClick = {
                                    client.store.updateMirror = updateMirror.trim()
                                    onOpenUpdateDialog()
                                },
                                colors = ButtonDefaults.buttonColors(
                                    containerColor = NexColors.Cyan,
                                    contentColor = Color(0xFF041411),
                                ),
                                shape = RoundedCornerShape(10.dp),
                                modifier = Modifier.weight(1f),
                            ) {
                                Text("查看并下载 v${s.release.versionName}", fontWeight = FontWeight.SemiBold)
                            }
                        }
                        is UpdateState.ReadyToInstall -> {
                            Button(
                                onClick = {
                                    when (updater.installApk(activityContext, s.apkFile)) {
                                        InstallOutcome.LAUNCHED -> Unit
                                        InstallOutcome.NEEDS_PERMISSION -> onToast("请允许安装未知应用后再次点击安装")
                                        InstallOutcome.FAILED -> onToast("无法唤起安装器")
                                    }
                                },
                                colors = ButtonDefaults.buttonColors(
                                    containerColor = NexColors.Cyan,
                                    contentColor = Color(0xFF041411),
                                ),
                                shape = RoundedCornerShape(10.dp),
                                modifier = Modifier.weight(1f),
                            ) {
                                Text("立即安装 v${s.release.versionName}", fontWeight = FontWeight.SemiBold)
                            }
                        }
                        else -> {
                            val busy = s is UpdateState.Checking || s is UpdateState.Downloading || s is UpdateState.Verifying
                            Button(
                                enabled = !busy,
                                onClick = {
                                    client.store.updateMirror = updateMirror.trim()
                                    updater.clearError()
                                    scope.launch { updater.checkForUpdates(silent = false) }
                                },
                                colors = ButtonDefaults.buttonColors(
                                    containerColor = NexColors.Cyan,
                                    contentColor = Color(0xFF041411),
                                ),
                                shape = RoundedCornerShape(10.dp),
                                modifier = Modifier.weight(1f),
                            ) {
                                Text(if (busy) "处理中…" else "检查更新", fontWeight = FontWeight.SemiBold)
                            }
                        }
                    }

                    OutlinedButton(
                        onClick = {
                            client.store.updateMirror = updateMirror.trim()
                            onToast("更新源已保存")
                        },
                        border = BorderStroke(1.dp, NexColors.BorderStrong),
                        shape = RoundedCornerShape(10.dp),
                    ) {
                        Text("保存源", color = NexColors.TextPrimary)
                    }
                }
            }
        }
    }
}
