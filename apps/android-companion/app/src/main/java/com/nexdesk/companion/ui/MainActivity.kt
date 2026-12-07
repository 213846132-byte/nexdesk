package com.nexdesk.companion.ui

import android.os.Bundle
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
import androidx.compose.material.icons.rounded.Refresh
import androidx.compose.material.icons.rounded.Settings
import androidx.compose.material.icons.rounded.Share
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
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
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.input.VisualTransformation
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.nexdesk.companion.data.Device
import com.nexdesk.companion.data.NexDeskSignalingClient
import com.nexdesk.companion.data.QuickParsers
import com.nexdesk.companion.data.SavedHost
import kotlinx.coroutines.delay

private enum class MainTab(val label: String) {
    REMOTE("远程控制"),
    MESH("异地联机"),
    SETTINGS("设置"),
}

class MainActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContent {
            NexDeskTheme {
                NexDeskApp()
            }
        }
    }
}

@Composable
private fun NexDeskApp() {
    val context = LocalContext.current.applicationContext
    val client = remember { NexDeskSignalingClient(context) }

    val connected by client.connected.collectAsState()
    val statusText by client.statusText.collectAsState()
    val lastNotice by client.lastNotice.collectAsState()
    val session by client.session.collectAsState()

    var currentTab by remember { mutableStateOf(MainTab.REMOTE) }
    var localToast by remember { mutableStateOf<String?>(null) }

    LaunchedEffect(Unit) {
        val url = client.store.serverUrl.trim()
        if (url.isNotEmpty()) {
            client.connect(
                serverUrl = url,
                token = client.store.ownerToken.trim().ifEmpty { null },
                label = client.store.controllerLabel.trim().ifEmpty { null },
            )
        }
    }

    DisposableEffect(Unit) {
        onDispose { client.disconnect() }
    }

    LaunchedEffect(localToast) {
        if (localToast != null) {
            delay(2500L)
            localToast = null
        }
    }

    // Active remote session takes over the full screen
    val activeSession = session
    if (activeSession != null) {
        RemoteDesktopScreen(
            client = client,
            session = activeSession,
        )
        return
    }

    Scaffold(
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
                                    text = statusText,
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
                MainTab.MESH -> MeshTab(
                    client = client,
                    onToast = { localToast = it },
                )
                MainTab.SETTINGS -> SettingsTab(
                    client = client,
                    onToast = { localToast = it },
                )
            }
        }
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
    onToast: (String) -> Unit,
) {
    val connected by client.connected.collectAsState()

    var serverUrl by remember { mutableStateOf(client.store.serverUrl) }
    var ownerToken by remember { mutableStateOf(client.store.ownerToken) }
    var controllerLabel by remember { mutableStateOf(client.store.controllerLabel) }
    var showToken by remember { mutableStateOf(false) }

    LazyColumn(
        modifier = Modifier.fillMaxSize(),
        contentPadding = PaddingValues(16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        item {
            NexCard {
                Text("信令连接", style = MaterialTheme.typography.titleMedium)

                OutlinedTextField(
                    value = serverUrl,
                    onValueChange = { serverUrl = it },
                    label = { Text("信令地址") },
                    placeholder = { Text("ws://192.168.1.10:18790/ws") },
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
            NexCard(containerColor = NexColors.BgInput) {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Text("NexDesk Android", style = MaterialTheme.typography.titleSmall)
                    Text(
                        text = "v0.2.1",
                        style = MaterialTheme.typography.labelSmall,
                        color = NexColors.Cyan,
                    )
                }
                Text(
                    text = "ID: ${client.store.controllerId}",
                    style = MaterialTheme.typography.labelSmall,
                    color = NexColors.TextMuted,
                )
            }
        }
    }
}
