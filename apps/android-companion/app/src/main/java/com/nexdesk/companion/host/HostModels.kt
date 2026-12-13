package com.nexdesk.companion.host

import org.json.JSONArray
import org.json.JSONObject
import java.security.MessageDigest
import java.security.SecureRandom

data class PendingAssistRequest(
    val requestId: String,
    val sessionId: String,
    val controllerId: String,
    val controllerLabel: String,
    val requestedScopes: List<String>,
)

data class IncomingSession(
    val sessionId: String,
    val controllerId: String,
    val controllerLabel: String,
    val grantedScopes: List<String>,
    val startedAt: Long,
    val isAssist: Boolean = false,
)

data class TrustedController(
    val trustId: String,
    val controllerId: String,
    val controllerLabel: String,
    val trustToken: String,
    val scopes: List<String>,
    val createdAt: Long,
)

data class HostState(
    val running: Boolean = false,
    val connected: Boolean = false,
    val projectionReady: Boolean = false,
    val accessibilityReady: Boolean = false,
    val statusText: String = "未启动",
    val deviceId: String = "",
    val assistCode: String = "",
    val assistPin: String = "",
    val assistExpiresAt: Long = 0L,
    val pendingRequest: PendingAssistRequest? = null,
    val hostMode: String = "assist",
    val activeSessions: List<IncomingSession> = emptyList(),
    val trustedControllers: List<TrustedController> = emptyList(),
    val lastEvent: String? = null,
) {
    val activeSession: IncomingSession? get() = activeSessions.firstOrNull()
}

internal data class HostDevice(
    val id: String,
    val name: String,
    val hostname: String,
    val arch: String,
    val osVersion: String,
)

internal data class HostAssistInvite(val code: String, val pin: String, val expiresAt: Long)

internal class HostRpcError(val code: String, message: String) : Exception(message)

internal object HostProtocol {
    private val random = SecureRandom()
    private val pinPattern = Regex("[0-9]{6}")
    private val codePattern = Regex("[0-9]{3}-[0-9]{3}-[0-9]{3}")
    private val tokenPattern = Regex("[a-f0-9]{64}")
    private val supportedScopes = setOf("view_screen", "input_control", "ai_automation")

    fun authorize(method: String, actor: String, scopes: List<String>): String {
        val required = when (method) {
            "net.ping", "sys.info", "screen.displays", "screen.capture", "ui.windows", "ui.tree", "ui.summary", "ui.wait" -> "view_screen"
            "input.click", "input.scroll", "input.type", "input.hotkey", "input.tap_target", "input.type_target",
            "app.launch", "act.and_observe", "clipboard.get", "clipboard.set" -> "input_control"
            else -> throw HostRpcError("method_not_allowed", "Android 被控端不支持该方法")
        }
        val aiInput = required == "input_control" && actor.startsWith("ai:", ignoreCase = true)
        if (required !in scopes || (aiInput && "ai_automation" !in scopes)) {
            throw HostRpcError("forbidden", "当前会话没有请求的权限")
        }
        return required
    }

    fun ping() = JSONObject().put("ok", true)

    fun frame(type: String) = JSONObject().put("type", type)

    fun stream() = JSONObject()
        .put("maxFps", 30)
        .put("supports444", false)
        .put("virtualDisplay", false)
        .put("apolloRunning", false)
        .put("easyTierRunning", false)
        .put("apolloInstalled", false)
        .put("apolloPort", 47989)
        .put("virtualDisplayAvailable", false)
        .put("supportsHdr", false)
        .put("codecs", JSONArray())

    fun device(device: HostDevice, mode: String = "assist") = JSONObject()
        .put("deviceId", device.id)
        .put("name", device.name)
        .put("hostname", device.hostname)
        .put("platform", "android")
        .put("arch", device.arch)
        .put("osVersion", device.osVersion)
        .put("mode", mode)
        .put("endpoints", JSONArray())
        .put("stream", stream())

    fun registration(
        device: HostDevice,
        ownerToken: String?,
        trustIdentity: String,
        trustedIds: List<String>,
        pin: String,
        ownedMode: Boolean = false,
    ): JSONObject {
        val useOwnedMode = ownedMode && !ownerToken.isNullOrBlank()
        return device(device, if (useOwnedMode) "owned" else "assist")
            .put("type", "agent.register")
            .put("allowAssistCode", true)
            .put("assistPin", pin)
            .put("trustIdentity", trustIdentity)
            .put("trustedIds", JSONArray(trustedIds))
            .apply { if (useOwnedMode) put("ownerToken", ownerToken) }
    }

    fun newPin(): String = (100_000 + random.nextInt(899_999)).toString()

    fun newToken(): String = ByteArray(32).also(random::nextBytes)
        .joinToString("") { "%02x".format(it.toInt() and 0xff) }

    fun readInvite(json: JSONObject?, deviceId: String): HostAssistInvite? {
        if (json == null || json.opt("deviceId") != deviceId) return null
        val code = json.opt("assistCode") as? String ?: return null
        val pin = json.opt("pin") as? String ?: return null
        val expiresAt = json.optLong("expiresAt")
        if (!codePattern.matches(code) || !pinPattern.matches(pin) || expiresAt <= 0L) return null
        return HostAssistInvite(code, pin, expiresAt)
    }

    fun scopes(requested: List<String>): List<String> = requested.filter(supportedScopes::contains).distinct()

    fun verifyTrust(
        entries: List<TrustedController>,
        controllerId: String,
        token: String,
        requested: List<String>,
    ): List<String>? {
        if (controllerId.isBlank() || !tokenPattern.matches(token)) return null
        val match = entries.firstOrNull {
            it.controllerId == controllerId &&
                MessageDigest.isEqual(it.trustToken.toByteArray(Charsets.US_ASCII), token.toByteArray(Charsets.US_ASCII))
        } ?: return null
        return scopes(requested).filter(match.scopes::contains)
    }

    fun trustGrant(device: HostDevice, record: TrustedController) = JSONObject()
        .put("trustId", record.trustId)
        .put("trustToken", record.trustToken)
        .put("deviceId", device.id)
        .put("deviceName", device.name)
        .put("hostname", device.hostname)
        .put("scopes", JSONArray(record.scopes))
        .put("grantedAt", record.createdAt)
}

internal fun JSONArray.strings(): List<String> = (0 until length()).mapNotNull { opt(it) as? String }

internal fun scaleDisplayCoordinate(value: Double, size: Int, referenceSize: Int? = null): Float {
    val scaled = if (referenceSize == null) value else value * size / referenceSize
    return scaled.coerceIn(0.0, size - 1.0).toFloat()
}
