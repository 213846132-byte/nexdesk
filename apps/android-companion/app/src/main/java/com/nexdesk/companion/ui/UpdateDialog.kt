package com.nexdesk.companion.ui

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.nexdesk.companion.data.UpdateRelease
import com.nexdesk.companion.data.UpdateState
import java.io.File

internal fun formatBytes(bytes: Long): String {
    if (bytes <= 0L) return "0 B"
    val kb = bytes / 1024.0
    if (kb < 1024.0) return "%.0f KB".format(kb)
    val mb = kb / 1024.0
    return "%.1f MB".format(mb)
}

@Composable
fun UpdateDialog(
    state: UpdateState,
    currentVersion: String,
    onStartDownload: (UpdateRelease) -> Unit,
    onInstall: (File) -> Unit,
    onDismiss: () -> Unit,
) {
    val release = when (state) {
        is UpdateState.Available -> state.release
        is UpdateState.Downloading -> state.release
        is UpdateState.Verifying -> state.release
        is UpdateState.ReadyToInstall -> state.release
        else -> null
    } ?: return

    val canDismiss = state !is UpdateState.Downloading && state !is UpdateState.Verifying

    AlertDialog(
        onDismissRequest = { if (canDismiss) onDismiss() },
        containerColor = NexColors.BgSurface,
        title = {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Text("发现新版本", style = MaterialTheme.typography.titleMedium)
                NexStatusPill(
                    label = "v${release.versionName}",
                    accent = NexColors.Cyan,
                    background = NexColors.CyanDim,
                )
            }
        },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Text(
                    text = buildString {
                        append("当前 v$currentVersion → v${release.versionName}")
                        if (release.sizeBytes > 0L) append(" · ${formatBytes(release.sizeBytes)}")
                    },
                    style = MaterialTheme.typography.labelSmall,
                    color = NexColors.TextMuted,
                )

                if (release.notes.isNotBlank()) {
                    Surface(
                        shape = RoundedCornerShape(10.dp),
                        color = NexColors.BgInput,
                        border = BorderStroke(1.dp, NexColors.Border),
                        modifier = Modifier
                            .fillMaxWidth()
                            .heightIn(max = 180.dp),
                    ) {
                        Text(
                            text = release.notes.trim(),
                            modifier = Modifier
                                .verticalScroll(rememberScrollState())
                                .padding(10.dp),
                            style = MaterialTheme.typography.bodySmall,
                            color = NexColors.TextPrimary,
                        )
                    }
                }

                when (state) {
                    is UpdateState.Downloading -> {
                        val progress = if (state.totalBytes > 0L) {
                            (state.bytesRead.toFloat() / state.totalBytes.toFloat()).coerceIn(0f, 1f)
                        } else {
                            -1f
                        }
                        if (progress >= 0f) {
                            LinearProgressIndicator(
                                progress = { progress },
                                color = NexColors.Cyan,
                                trackColor = NexColors.BgElevated,
                                modifier = Modifier.fillMaxWidth(),
                            )
                            Text(
                                text = "下载中 ${formatBytes(state.bytesRead)} / ${formatBytes(state.totalBytes)} (${(progress * 100).toInt()}%)",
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
                                text = "下载中 ${formatBytes(state.bytesRead)}",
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
                        Text(
                            text = "正在校验安装包完整性…",
                            style = MaterialTheme.typography.labelSmall,
                            color = NexColors.Blue,
                        )
                    }

                    is UpdateState.ReadyToInstall -> {
                        Text(
                            text = "安装包已就绪，点击即可覆盖安装。",
                            style = MaterialTheme.typography.bodySmall,
                            color = NexColors.Cyan,
                        )
                    }

                    else -> Unit
                }
            }
        },
        confirmButton = {
            when (state) {
                is UpdateState.Available -> {
                    Button(
                        onClick = { onStartDownload(release) },
                        colors = ButtonDefaults.buttonColors(
                            containerColor = NexColors.Cyan,
                            contentColor = Color(0xFF041411),
                        ),
                    ) {
                        Text("立即下载", fontWeight = FontWeight.SemiBold)
                    }
                }

                is UpdateState.ReadyToInstall -> {
                    Button(
                        onClick = { onInstall(state.apkFile) },
                        colors = ButtonDefaults.buttonColors(
                            containerColor = NexColors.Cyan,
                            contentColor = Color(0xFF041411),
                        ),
                    ) {
                        Text("立即安装", fontWeight = FontWeight.SemiBold)
                    }
                }

                else -> Unit
            }
        },
        dismissButton = {
            if (canDismiss) {
                TextButton(onClick = onDismiss) {
                    Text("稍后", color = NexColors.TextSecondary, fontSize = 13.sp)
                }
            }
        },
    )
}
