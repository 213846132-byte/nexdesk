package com.nexdesk.companion.data

data class AccountInfo(val userId: String, val username: String, val displayName: String)

data class AccountServerStatus(val hasAccounts: Boolean, val registrationOpen: Boolean)

data class Endpoint(val kind: String, val host: String, val port: Int, val priority: Int)

data class DisplayInfo(
    val index: Int,
    val name: String,
    val primary: Boolean,
    val x: Int,
    val y: Int,
    val width: Int,
    val height: Int,
    val isVirtual: Boolean = false
)

data class Device(
    val deviceId: String,
    val name: String,
    val hostname: String,
    val platform: String,
    val online: Boolean,
    val endpoints: List<Endpoint>,
    val macAddresses: List<String>,
    val maxFps: Int,
    val apolloRunning: Boolean,
    val virtualDisplayAvailable: Boolean,
    val easyTierRunning: Boolean
)

data class SavedHost(
    val deviceId: String,
    val name: String,
    val hostname: String,
    val trustId: String,
    val trustToken: String,
    val scopes: List<String>,
    val pinnedAt: Long,
    val online: Boolean = false,
    val device: Device? = null,
    val signalingServer: String? = null
)

data class ActiveSession(
    val sessionId: String,
    val device: Device,
    val grantedScopes: List<String>,
    val trusted: Boolean = false,
    val transport: String = "relay",
    val directEndpoint: String? = null,
    val directRttMs: Long? = null,
    val owned: Boolean = false
)

data class ScreenFrame(
    val displayIndex: Int,
    val width: Int,
    val height: Int,
    val jpegBytes: ByteArray,
    val elapsedMs: Long
)

data class ShellResult(
    val exitCode: Int,
    val stdout: String,
    val stderr: String,
    val durationMs: Long
)

data class MeshInvite(
    val id: String,
    val title: String,
    val networkName: String,
    val networkSecret: String,
    val peers: List<String>,
    val savedAt: Long
)
