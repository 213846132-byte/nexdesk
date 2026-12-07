package com.nexdesk.companion.ui

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Bolt
import androidx.compose.material.icons.filled.Cast
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Send
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.nexdesk.companion.data.NexDeskSignalingClient
import com.nexdesk.companion.stream.ArtemisLauncher
import kotlinx.coroutines.launch
import org.json.JSONObject

private val Ink = Color(0xFF0A0F16)
private val Panel = Color(0xFF121B26)
private val Line = Color(0xFF273647)
private val Mint = Color(0xFF66E0BF)
private val Blue = Color(0xFF82B9FF)
private val Muted = Color(0xFF91A2B5)

class MainActivity : ComponentActivity() {
    private lateinit var signaling: NexDeskSignalingClient
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        signaling = NexDeskSignalingClient(this)
        setContent {
            MaterialTheme(colorScheme = darkColorScheme(background = Ink, surface = Panel, primary = Mint, secondary = Blue)) {
                CompanionScreen(signaling, this)
            }
        }
    }
    override fun onDestroy() { if (::signaling.isInitialized) signaling.disconnect(); super.onDestroy() }
}

@Composable
private fun CompanionScreen(client: NexDeskSignalingClient, context: Context) {
    val devices by client.devices.collectAsState()
    val connected by client.connected.collectAsState()
    val status by client.events.collectAsState()
    val session by client.session.collectAsState()
    var url by remember { mutableStateOf("wss://") }
    var token by remember { mutableStateOf("") }
    var assistCode by remember { mutableStateOf("") }
    var pin by remember { mutableStateOf("") }
    var command by remember { mutableStateOf("Get-ComputerInfo | Select-Object CsName,WindowsVersion") }
    val scope = rememberCoroutineScope()
    LaunchedEffect(client) {
        client.onStreamPrepared = { result ->
            val launch = ArtemisLauncher.launch(context, result)
            if (!launch.launched) client.rpc("stream.status")
        }
    }

    LazyColumn(Modifier.fillMaxSize().background(Ink).padding(horizontal = 18.dp), contentPadding = PaddingValues(top = 24.dp, bottom = 36.dp), verticalArrangement = Arrangement.spacedBy(14.dp)) {
        item {
            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.SpaceBetween) {
                Column {
                    Text("NEXDESK", color = Mint, fontSize = 13.sp, fontWeight = FontWeight.Bold, letterSpacing = 3.sp)
                    Text("Remote Operations", color = Color.White, fontSize = 25.sp, fontWeight = FontWeight.SemiBold)
                }
                Surface(color = if (connected) Color(0xFF14382F) else Color(0xFF30232A), shape = RoundedCornerShape(18.dp)) {
                    Text(if (connected) "● ONLINE" else "● OFFLINE", Modifier.padding(horizontal = 12.dp, vertical = 8.dp), color = if (connected) Mint else Color(0xFFFF8A8A), fontSize = 11.sp, fontWeight = FontWeight.Bold)
                }
            }
        }
        item {
            SectionCard("SIGNALING · OWN DOMAIN") {
                OutlinedField(url, { url = it }, "wss://desk.example.com/ws", Modifier.fillMaxWidth())
                Spacer(Modifier.height(8.dp))
                OutlinedField(token, { token = it }, "Owner token（临时协助可留空）", Modifier.fillMaxWidth())
                Spacer(Modifier.height(10.dp))
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    Button(onClick = { client.connect(url, token) }, modifier = Modifier.weight(1f)) { Text("连接信令") }
                    OutlinedButton(onClick = { client.disconnect() }) { Text("断开") }
                }
                Text(status, color = Muted, fontSize = 12.sp, modifier = Modifier.padding(top = 8.dp))
            }
        }
        item {
            SectionCard("ASSIST CODE · TEMPORARY ACCESS") {
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedField(assistCode, { assistCode = it }, "9 位协助码", Modifier.weight(1f), KeyboardType.Number)
                    OutlinedField(pin, { pin = it }, "PIN", Modifier.width(112.dp), KeyboardType.NumberPassword)
                }
                Button(onClick = { client.connectAssist(assistCode, pin) }, enabled = connected && assistCode.isNotBlank() && pin.isNotBlank(), modifier = Modifier.fillMaxWidth().padding(top = 8.dp)) { Text("请求临时协助会话") }
            }
        }
        item {
            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                Text("DEVICES", color = Muted, fontSize = 12.sp, fontWeight = FontWeight.Bold, letterSpacing = 2.sp, modifier = Modifier.weight(1f))
                TextButton(onClick = { client.refreshDevices() }, enabled = connected) { Icon(Icons.Default.Refresh, null); Text("刷新") }
            }
        }
        if (devices.isEmpty()) item { Text("暂无设备。自有设备列表要求 Owner token；临时协助可使用上方协助码。", color = Muted, fontSize = 13.sp) }
        items(devices, key = { it.deviceId }) { device ->
            SectionCard(device.name.ifBlank { device.hostname }) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Text(if (device.online) "● 在线" else "○ 离线", color = if (device.online) Mint else Muted, fontSize = 12.sp)
                    Spacer(Modifier.width(10.dp)); Text(device.platform.uppercase(), color = Blue, fontSize = 11.sp)
                    Spacer(Modifier.weight(1f)); Text("${device.stream.optInt("maxFps", 0)} FPS", color = Muted, fontSize = 11.sp)
                }
                device.endpoints.sortedBy { it.priority }.forEach { endpoint ->
                    val isV6 = endpoint.kind == "ipv6" || endpoint.host.contains(':')
                    Row(Modifier.fillMaxWidth().padding(top = 7.dp), verticalAlignment = Alignment.CenterVertically) {
                        Surface(color = if (isV6) Color(0xFF173B44) else Color(0xFF243141), shape = RoundedCornerShape(5.dp)) {
                            Text(if (isV6) "IPv6" else endpoint.kind.uppercase(), Modifier.padding(horizontal = 7.dp, vertical = 4.dp), color = if (isV6) Mint else Blue, fontSize = 10.sp)
                        }
                        Text("${endpoint.host}:${endpoint.port}", color = Color(0xFFD7E0EA), fontSize = 12.sp, modifier = Modifier.weight(1f).padding(start = 8.dp))
                        TextButton(onClick = { copyText(context, endpoint.host) }) { Text("复制") }
                    }
                }
                Row(horizontalArrangement = Arrangement.spacedBy(7.dp), modifier = Modifier.padding(top = 6.dp)) {
                    Button(onClick = { client.connectOwned(device.deviceId) }, enabled = connected && device.online, modifier = Modifier.weight(1f)) { Text("连接主控") }
                    OutlinedButton(onClick = {
                        val mac = device.macAddresses.firstOrNull()
                        if (mac != null) client.wakeOnLan(device.deviceId, mac)
                    }, enabled = connected && session?.device?.deviceId == device.deviceId && device.macAddresses.isNotEmpty()) { Icon(Icons.Default.Bolt, null); Text("WOL") }
                }
            }
        }
        if (session != null) item {
            SectionCard("ACTIVE SESSION · ${session?.device?.name}") {
                Text("控制权由目标设备授权；高风险指令仍受 Agent 安全护栏约束。", color = Muted, fontSize = 12.sp)
                Row(Modifier.fillMaxWidth().padding(top = 6.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    Button(onClick = { client.prepareStream() }, modifier = Modifier.weight(1f)) { Icon(Icons.Default.Cast, null); Text("Artemis 串流") }
                    OutlinedButton(onClick = { client.closeSession() }) { Text("结束会话") }
                }
            }
        }
        item {
            SectionCard("QUICK COMMAND · POWERSHELL / AI") {
                OutlinedField(command, { command = it }, "PowerShell 指令或自然语言任务", Modifier.fillMaxWidth())
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.padding(top = 8.dp)) {
                    Button(onClick = { client.rpc("shell.exec", JSONObject().put("command", command).put("shell", "pwsh")) }, enabled = session != null, modifier = Modifier.weight(1f)) { Icon(Icons.Default.Send, null); Text("发送 PowerShell") }
                    OutlinedButton(onClick = { client.rpc("shell.exec", JSONObject().put("command", command).put("shell", "pwsh"), actor = "ai:android") }, enabled = session != null) { Text("AI 指令") }
                    OutlinedButton(onClick = { client.rpc("screen.capture", JSONObject().put("format", "jpeg").put("maxWidth", 1600)) }, enabled = session != null) { Text("截图") }
                }
            }
        }
        item { Text("NEXDESK · IPV6 FIRST · PERMISSIONED CONTROL", color = Color(0xFF586B7E), fontSize = 10.sp, letterSpacing = 1.5.sp, modifier = Modifier.fillMaxWidth().padding(top = 4.dp), textAlign = TextAlign.Center) }
    }
}

@Composable
private fun SectionCard(title: String, content: @Composable ColumnScope.() -> Unit) {
    Surface(color = Panel, shape = RoundedCornerShape(16.dp), border = androidx.compose.foundation.BorderStroke(1.dp, Line)) {
        Column(Modifier.fillMaxWidth().padding(15.dp)) {
            Text(title, color = Color(0xFFC6D4E2), fontSize = 12.sp, fontWeight = FontWeight.Bold, letterSpacing = 1.sp)
            Spacer(Modifier.height(11.dp)); content()
        }
    }
}

@Composable
private fun OutlinedField(value: String, onValueChange: (String) -> Unit, label: String, modifier: Modifier = Modifier, keyboard: KeyboardType = KeyboardType.Text) {
    OutlinedTextField(value, onValueChange, modifier = modifier, label = { Text(label, fontSize = 12.sp) }, singleLine = true,
        keyboardOptions = KeyboardOptions(keyboardType = keyboard), colors = OutlinedTextFieldDefaults.colors(focusedTextColor = Color.White, unfocusedTextColor = Color.White, focusedBorderColor = Mint, unfocusedBorderColor = Line, focusedLabelColor = Mint, unfocusedLabelColor = Muted))
}

private fun copyText(context: Context, value: String) {
    val clipboard = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
    clipboard.setPrimaryClip(ClipData.newPlainText("NexDesk address", value))
}





