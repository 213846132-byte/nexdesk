package com.nexdesk.companion.ui

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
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
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Add
import androidx.compose.material.icons.rounded.Delete
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.nexdesk.companion.data.MeshInvite
import com.nexdesk.companion.data.NexDeskSignalingClient
import com.nexdesk.companion.data.QuickParsers
import com.nexdesk.companion.stream.EasyTierBridge

private val GamePorts = listOf(
    "Minecraft" to "25565",
    "Terraria" to "7777",
    "星露谷物语" to "24642",
    "幻兽帕鲁" to "8211",
    "求生之路 2" to "27015",
)

@OptIn(ExperimentalLayoutApi::class)
@Composable
fun MeshTab(
    client: NexDeskSignalingClient,
    onToast: (String) -> Unit,
) {
    val context = LocalContext.current
    val rooms by client.meshRooms.collectAsState()
    val easyTierInstalled = remember(context) { EasyTierBridge.isInstalled(context) }

    var inviteInput by remember { mutableStateOf("") }
    val parsedPreview = remember(inviteInput) { QuickParsers.decodeMeshInvite(inviteInput) }
    var showCreateDialog by remember { mutableStateOf(false) }

    fun copyText(label: String, text: String) {
        val cm = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
        cm.setPrimaryClip(ClipData.newPlainText(label, text))
        onToast("已复制 $label")
    }

    LazyColumn(
        modifier = Modifier.fillMaxSize(),
        contentPadding = PaddingValues(16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        item {
            NexCard(
                containerColor = NexColors.BgSurface,
                borderColor = if (easyTierInstalled) NexColors.CyanBorder else NexColors.Border,
            ) {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Column(verticalArrangement = Arrangement.spacedBy(3.dp)) {
                        Text("EasyTier 组网桥接", style = MaterialTheme.typography.titleMedium)
                        Text(
                            text = if (easyTierInstalled) "已检测到 EasyTier 客户端" else "需配合 EasyTier Android 客户端",
                            style = MaterialTheme.typography.bodySmall,
                        )
                    }
                    NexStatusPill(
                        label = if (easyTierInstalled) "就绪" else "未安装",
                        accent = if (easyTierInstalled) NexColors.Cyan else NexColors.Amber,
                        background = if (easyTierInstalled) NexColors.CyanDim else NexColors.AmberDim,
                        showDot = true,
                    )
                }

                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    Button(
                        onClick = {
                            if (easyTierInstalled) {
                                if (!EasyTierBridge.openEasyTierApp(context)) {
                                    EasyTierBridge.openDownloadPage(context)
                                }
                            } else {
                                EasyTierBridge.openDownloadPage(context)
                            }
                        },
                        colors = ButtonDefaults.buttonColors(
                            containerColor = NexColors.Cyan,
                            contentColor = Color(0xFF041411),
                        ),
                        shape = RoundedCornerShape(10.dp),
                        modifier = Modifier.weight(1f),
                    ) {
                        Text(if (easyTierInstalled) "打开 EasyTier" else "下载 EasyTier")
                    }

                    OutlinedButton(
                        onClick = { showCreateDialog = true },
                        border = BorderStroke(1.dp, NexColors.BorderStrong),
                        shape = RoundedCornerShape(10.dp),
                    ) {
                        Icon(
                            imageVector = Icons.Rounded.Add,
                            contentDescription = null,
                            tint = NexColors.TextPrimary,
                            modifier = Modifier.size(16.dp),
                        )
                        Spacer(modifier = Modifier.size(4.dp))
                        Text("新建房间", color = NexColors.TextPrimary)
                    }
                }
            }
        }

        item {
            NexCard {
                Text("导入房间邀请码", style = MaterialTheme.typography.titleMedium)
                OutlinedTextField(
                    value = inviteInput,
                    onValueChange = { inviteInput = it },
                    placeholder = { Text("粘贴 NXM1- 邀请码") },
                    colors = nexTextFieldColors(),
                    singleLine = false,
                    maxLines = 3,
                    modifier = Modifier.fillMaxWidth(),
                )
                if (parsedPreview != null) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(6.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        NexStatusPill(
                            label = parsedPreview.title,
                            accent = NexColors.Cyan,
                            background = NexColors.CyanDim,
                        )
                        NexStatusPill(
                            label = "${parsedPreview.peers.size} 节点",
                            accent = NexColors.Blue,
                            background = NexColors.BlueDim,
                        )
                    }
                }
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.End,
                ) {
                    Button(
                        enabled = parsedPreview != null,
                        onClick = {
                            val saved = client.importMeshInvite(inviteInput).getOrNull()
                            if (saved != null) {
                                inviteInput = ""
                                onToast("已保存房间：${saved.title}")
                            }
                        },
                        colors = ButtonDefaults.buttonColors(
                            containerColor = NexColors.Cyan,
                            contentColor = Color(0xFF041411),
                        ),
                        shape = RoundedCornerShape(10.dp),
                    ) {
                        Text("保存房间")
                    }
                }
            }
        }

        item {
            NexSectionHeader(
                title = "已保存房间",
                trailing = "${rooms.size}",
            )
        }

        if (rooms.isEmpty()) {
            item {
                NexCard(containerColor = NexColors.BgInput) {
                    Text(
                        text = "暂无联机房间",
                        style = MaterialTheme.typography.bodySmall,
                        color = NexColors.TextMuted,
                    )
                }
            }
        } else {
            items(rooms, key = { it.id }) { room ->
                MeshRoomCard(
                    room = room,
                    easyTierInstalled = easyTierInstalled,
                    onCopyInvite = { copyText("邀请码", QuickParsers.encodeMeshInvite(room)) },
                    onCopyConfig = { copyText("组网参数", EasyTierBridge.formatConfigSummary(room)) },
                    onCopyField = { label, value -> copyText(label, value) },
                    onLaunch = {
                        if (easyTierInstalled) {
                            EasyTierBridge.openEasyTierApp(context)
                        } else {
                            EasyTierBridge.openDownloadPage(context)
                        }
                    },
                    onDelete = { client.removeMeshRoom(room.id) },
                )
            }
        }

        item {
            NexSectionHeader(title = "常用联机端口")
        }

        item {
            NexCard {
                FlowRow(
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                    verticalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    GamePorts.forEach { (game, port) ->
                        Surface(
                            shape = RoundedCornerShape(9.dp),
                            color = NexColors.BgElevated,
                            border = BorderStroke(1.dp, NexColors.Border),
                        ) {
                            Row(
                                modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp),
                                horizontalArrangement = Arrangement.spacedBy(6.dp),
                                verticalAlignment = Alignment.CenterVertically,
                            ) {
                                Text(game, fontSize = 12.sp, color = NexColors.TextPrimary)
                                Text(
                                    text = port,
                                    fontSize = 11.sp,
                                    fontFamily = FontFamily.Monospace,
                                    color = NexColors.Cyan,
                                )
                            }
                        }
                    }
                }
            }
        }

        item { Spacer(modifier = Modifier.height(8.dp)) }
    }

    if (showCreateDialog) {
        var title by remember { mutableStateOf("") }
        AlertDialog(
            onDismissRequest = { showCreateDialog = false },
            containerColor = NexColors.BgSurface,
            title = { Text("新建联机房间", style = MaterialTheme.typography.titleMedium) },
            text = {
                OutlinedTextField(
                    value = title,
                    onValueChange = { title = it },
                    placeholder = { Text("房间名称") },
                    colors = nexTextFieldColors(),
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth(),
                )
            },
            confirmButton = {
                Button(
                    enabled = title.isNotBlank(),
                    onClick = {
                        val room = client.createMeshRoom(title.trim())
                        showCreateDialog = false
                        copyText("邀请码", QuickParsers.encodeMeshInvite(room))
                    },
                    colors = ButtonDefaults.buttonColors(
                        containerColor = NexColors.Cyan,
                        contentColor = Color(0xFF041411),
                    ),
                ) {
                    Text("创建并复制")
                }
            },
            dismissButton = {
                TextButton(onClick = { showCreateDialog = false }) {
                    Text("取消", color = NexColors.TextSecondary)
                }
            },
        )
    }
}

@Composable
private fun MeshRoomCard(
    room: MeshInvite,
    easyTierInstalled: Boolean,
    onCopyInvite: () -> Unit,
    onCopyConfig: () -> Unit,
    onCopyField: (String, String) -> Unit,
    onLaunch: () -> Unit,
    onDelete: () -> Unit,
) {
    var expanded by remember(room.id) { mutableStateOf(false) }

    NexCard {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .clickable { expanded = !expanded },
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                Text(room.title, style = MaterialTheme.typography.titleMedium)
                Text(
                    text = "${room.networkName} · ${room.peers.size} 中继节点",
                    style = MaterialTheme.typography.labelSmall,
                    color = NexColors.TextMuted,
                )
            }
            IconButton(onClick = onDelete, modifier = Modifier.size(32.dp)) {
                Icon(
                    imageVector = Icons.Rounded.Delete,
                    contentDescription = "删除",
                    tint = NexColors.TextMuted,
                    modifier = Modifier.size(18.dp),
                )
            }
        }

        if (expanded) {
            Surface(
                shape = RoundedCornerShape(10.dp),
                color = NexColors.BgInput,
                border = BorderStroke(1.dp, NexColors.Border),
            ) {
                Column(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(10.dp),
                    verticalArrangement = Arrangement.spacedBy(6.dp),
                ) {
                    CredentialRow("网络名", room.networkName) { onCopyField("网络名", room.networkName) }
                    CredentialRow("密码", room.networkSecret) { onCopyField("密码", room.networkSecret) }
                    if (room.peers.isNotEmpty()) {
                        CredentialRow("节点", room.peers.first()) {
                            onCopyField("节点地址", room.peers.joinToString("\n"))
                        }
                    }
                }
            }
        }

        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            OutlinedButton(
                onClick = onCopyInvite,
                border = BorderStroke(1.dp, NexColors.BorderStrong),
                shape = RoundedCornerShape(9.dp),
                contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp),
                modifier = Modifier.weight(1f),
            ) {
                Text("复制邀请码", fontSize = 12.sp, color = NexColors.TextPrimary)
            }
            OutlinedButton(
                onClick = onCopyConfig,
                border = BorderStroke(1.dp, NexColors.BorderStrong),
                shape = RoundedCornerShape(9.dp),
                contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp),
                modifier = Modifier.weight(1f),
            ) {
                Text("复制参数", fontSize = 12.sp, color = NexColors.TextPrimary)
            }
            Button(
                onClick = onLaunch,
                colors = ButtonDefaults.buttonColors(
                    containerColor = NexColors.CyanDim,
                    contentColor = NexColors.Cyan,
                ),
                border = BorderStroke(1.dp, NexColors.CyanBorder),
                shape = RoundedCornerShape(9.dp),
                contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp),
            ) {
                Text(if (easyTierInstalled) "启动" else "下载", fontSize = 12.sp, fontWeight = FontWeight.SemiBold)
            }
        }
    }
}

@Composable
private fun CredentialRow(
    label: String,
    value: String,
    onCopy: () -> Unit,
) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .clickable(onClick = onCopy),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Text(label, style = MaterialTheme.typography.labelSmall, color = NexColors.TextMuted)
        Text(
            text = value,
            style = MaterialTheme.typography.labelSmall,
            color = NexColors.TextPrimary,
        )
    }
}
