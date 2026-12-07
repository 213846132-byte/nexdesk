package com.nexdesk.companion.stream

import android.app.AlertDialog
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import org.json.JSONObject
import java.net.URLEncoder
import java.nio.charset.StandardCharsets

object ArtemisLauncher {
    private val preferredPackages = listOf("com.limelight.noir", "com.limelight")
    data class LaunchResult(val launched: Boolean, val ipv6: String, val message: String)

    fun launch(context: Context, response: JSONObject): LaunchResult {
        val profile = response.optJSONObject("artemisProfile") ?: response
        val host = profile.optString("host").trim().trim('[', ']')
        val port = profile.optInt("port", 47989)
        val ipv6 = if (host.contains(':')) "[$host]:$port" else "$host:$port"
        val raw = profile.optString("deepLink").trim()
        val deepLink = if (raw.startsWith("artemis://") || raw.startsWith("art://")) raw else buildLink(profile, host, port)
        val uri = runCatching { Uri.parse(deepLink) }.getOrNull()
        if (uri != null) {
            for (pkg in preferredPackages) {
                if (!isInstalled(context, pkg)) continue
                val intent = Intent(Intent.ACTION_VIEW, uri).setPackage(pkg).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                if (runCatching { context.startActivity(intent); true }.getOrDefault(false)) {
                    val clientName = if (pkg == preferredPackages[0]) "Artemis" else "Moonlight"
                    return LaunchResult(true, ipv6, "已交给 $clientName 打开")
                }
            }
        }
        val help = "请安装 Artemis（com.limelight.noir）或 Moonlight（com.limelight），并使用 IPv6 主机地址 $ipv6。"
        AlertDialog.Builder(context)
            .setTitle("未找到串流客户端")
            .setMessage("$help\n\nArtemis 下载：github.com/ClassicOldSong/moonlight-android/releases\nMoonlight 下载：github.com/moonlight-stream/moonlight-android/releases")
            .setPositiveButton("复制 IPv6") { _, _ -> copy(context, ipv6) }
            .setNeutralButton("打开 Moonlight 下载页") { _, _ ->
                context.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("https://github.com/moonlight-stream/moonlight-android/releases")))
            }
            .setNegativeButton("关闭", null)
            .show()
        return LaunchResult(false, ipv6, help)
    }

    private fun buildLink(profile: JSONObject, host: String, port: Int): String {
        val query = listOf(
            "host" to host, "port" to port.toString(),
            "width" to profile.optInt("width", 1920).toString(),
            "height" to profile.optInt("height", 1080).toString(),
            "fps" to profile.optInt("fps", 60).toString(),
            "bitrateKbps" to profile.optInt("bitrateKbps", 25000).toString(),
            "chroma444" to profile.optBoolean("chroma444", false).toString(),
            "hdr" to profile.optBoolean("hdr", false).toString()
        ).joinToString("&") { pair -> enc(pair.first) + "=" + enc(pair.second) }
        return "artemis://connect?$query"
    }

    private fun enc(value: String) = URLEncoder.encode(value, StandardCharsets.UTF_8.name())

    @Suppress("DEPRECATION")
    private fun isInstalled(context: Context, packageName: String): Boolean = try {
        context.packageManager.getPackageInfo(packageName, PackageManager.GET_ACTIVITIES)
        true
    } catch (_: PackageManager.NameNotFoundException) { false }

    private fun copy(context: Context, value: String) {
        val clipboard = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
        clipboard.setPrimaryClip(ClipData.newPlainText("NexDesk IPv6 host", value))
    }
}

