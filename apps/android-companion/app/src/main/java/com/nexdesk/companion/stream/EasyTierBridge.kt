package com.nexdesk.companion.stream

import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import com.nexdesk.companion.data.MeshInvite

object EasyTierBridge {
    const val OFFICIAL_RELEASE_URL = "https://github.com/EasyTier/EasyTier/releases/latest"
    private val packages = listOf("com.easytier.easytier", "com.kkrainbow.easytier")

    @Suppress("DEPRECATION")
    fun isInstalled(context: Context): Boolean = packages.any { packageName ->
        try {
            context.packageManager.getPackageInfo(packageName, 0)
            true
        } catch (_: PackageManager.NameNotFoundException) {
            false
        }
    }

    fun openEasyTierApp(context: Context): Boolean {
        for (packageName in packages) {
            val intent = context.packageManager.getLaunchIntentForPackage(packageName) ?: continue
            try {
                context.startActivity(intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
                return true
            } catch (_: ActivityNotFoundException) {
                continue
            } catch (_: SecurityException) {
                continue
            }
        }
        return false
    }

    fun openDownloadPage(context: Context) {
        val intent = Intent(Intent.ACTION_VIEW, Uri.parse(OFFICIAL_RELEASE_URL))
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        try {
            context.startActivity(intent)
        } catch (_: ActivityNotFoundException) {
            // No app on this device can open HTTPS links.
        }
    }

    fun formatConfigSummary(invite: MeshInvite): String = buildString {
        appendLine("网络名称：${invite.networkName}")
        append("网络密钥：${invite.networkSecret}")
        if (invite.peers.isNotEmpty()) {
            appendLine()
            appendLine("引导节点：")
            append(invite.peers.joinToString("\n"))
        }
    }
}
