package com.nexdesk.companion.host

import android.app.Activity
import android.app.ActivityManager
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.SharedPreferences
import android.os.Build
import android.os.SystemClock
import android.util.Base64
import android.util.Size
import androidx.core.content.ContextCompat
import com.nexdesk.companion.data.DefaultNetworkObserver
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import java.util.UUID
import java.util.concurrent.TimeUnit

private const val DESKTOP_UI_ACTOR = "human:desktop-ui"

object NexDeskHostManager {
    private val main = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private val mutableState = MutableStateFlow(HostState())
    val state: StateFlow<HostState> = mutableState.asStateFlow()
    private val http = OkHttpClient.Builder().pingInterval(5, TimeUnit.SECONDS)
        .followRedirects(false).followSslRedirects(false).build()

    // The service, UI and WebSocket callbacks update host state on Main.
    private var context: Context? = null
    private var prefs: SharedPreferences? = null
    private var trustIdentity = ""
    private var runToken: String? = null
    private var capture: ScreenCaptureManager? = null
    private var configuration: Connection? = null
    private var socket: WebSocket? = null
    private var networkObserver: DefaultNetworkObserver? = null
    private var networkAvailable = true
    private var reconnectDelay = 1_000L
    private var reconnectJob: Job? = null
    private var registrationJob: Job? = null
    private var heartbeatJob: Job? = null
    private var approvalJob: Job? = null
    private val awaitingSessions = mutableMapOf<String, AuthorizedSession>()
    private val sessionApprovalJobs = mutableMapOf<String, Job>()
    private val rpcJobs = mutableMapOf<String, Job>()
    private var desktopDisplaySize: Size? = null
    private val inputMutex = Mutex()

    private data class Connection(
        val request: Request,
        val device: HostDevice,
        val ownerToken: String?,
        val allowOwnedDirect: Boolean,
    ) {
        val ownedMode: Boolean get() = allowOwnedDirect && !ownerToken.isNullOrBlank()
    }
    private data class AuthorizedSession(val session: IncomingSession, val trust: TrustedController? = null)

    fun refreshPermissions(context: Context) {
        main.launch {
            initialize(context)
            mutableState.update { it.copy(accessibilityReady = NexDeskAccessibilityService.isEnabled(context)) }
        }
    }

    private fun initialize(context: Context) {
        if (prefs != null) return
        val app = context.applicationContext
        this.context = app
        val preferences = app.getSharedPreferences("nexdesk_host_prefs", Context.MODE_PRIVATE)
        prefs = preferences
        val deviceId = preferences.getString("deviceId", null) ?: "android-host:${UUID.randomUUID()}"
        trustIdentity = preferences.getString("trustIdentity", null) ?: HostProtocol.newToken()
        preferences.edit().putString("deviceId", deviceId).putString("trustIdentity", trustIdentity).apply()

        val raw = runCatching { JSONArray(preferences.getString("trustedControllers", "[]")) }
            .getOrDefault(JSONArray())
        val entries = (0 until raw.length()).mapNotNull { index ->
            runCatching {
                val item = raw.getJSONObject(index)
                TrustedController(
                    item.getString("trustId"), item.getString("controllerId"), item.getString("controllerLabel"),
                    item.getString("trustToken"), HostProtocol.scopes(item.getJSONArray("scopes").strings()),
                    item.getLong("createdAt"),
                )
            }.getOrNull()
        }
        mutableState.update { it.copy(deviceId = deviceId, trustedControllers = entries) }
    }

    private fun saveTrustedControllers(entries: List<TrustedController>) {
        val encoded = JSONArray()
        for (entry in entries) {
            encoded.put(JSONObject()
                .put("trustId", entry.trustId).put("controllerId", entry.controllerId)
                .put("controllerLabel", entry.controllerLabel).put("trustToken", entry.trustToken)
                .put("scopes", JSONArray(entry.scopes)).put("createdAt", entry.createdAt))
        }
        prefs?.edit()?.putString("trustedControllers", encoded.toString())?.apply()
        mutableState.update { it.copy(trustedControllers = entries) }
    }

    fun startHost(
        context: Context,
        resultCode: Int,
        projectionData: Intent,
        serverUrl: String,
        ownerToken: String?,
        allowOwnedDirect: Boolean,
        deviceName: String,
    ) {
        main.launch {
            if (runToken != null) return@launch
            initialize(context)
            val app = context.applicationContext
            if (resultCode != Activity.RESULT_OK || signalRequest(serverUrl) == null) {
                event("屏幕共享授权或信令地址无效")
                return@launch
            }
            val token = UUID.randomUUID().toString()
            runToken = token
            mutableState.update { it.copy(running = true, statusText = "正在启动屏幕共享…", lastEvent = null) }
            try {
                ContextCompat.startForegroundService(app, NexDeskHostService.startIntent(
                    app, token, resultCode, projectionData, serverUrl, ownerToken, allowOwnedDirect, deviceName,
                ))
            } catch (_: RuntimeException) {
                failRun(token, "无法启动被控服务，请在 NexDesk 前台重新授权")
            }
        }
    }

    fun stopHost(context: Context) {
        main.launch {
            stop("被控端用户停止共享")
            context.stopService(Intent(context, NexDeskHostService::class.java))
        }
    }

    internal fun ownsRun(token: String): Boolean = runToken == token

    internal fun failRun(token: String, reason: String) {
        if (!ownsRun(token)) return
        stop(reason)
        context?.let { it.stopService(Intent(it, NexDeskHostService::class.java)) }
    }

    internal fun serviceDestroyed(token: String) {
        if (ownsRun(token)) stop("屏幕共享服务已停止")
    }

    internal fun projectionStarted(
        token: String,
        manager: ScreenCaptureManager,
        serverUrl: String,
        ownerToken: String?,
        allowOwnedDirect: Boolean,
        deviceName: String,
    ) {
        if (!ownsRun(token)) {
            manager.close()
            return
        }
        val request = signalRequest(serverUrl) ?: run {
            failRun(token, "信令地址无效")
            return
        }
        val model = Build.MODEL.orEmpty().ifBlank { "Android" }
        val device = HostDevice(state.value.deviceId, deviceName.trim().ifBlank { model }, model,
            Build.SUPPORTED_ABIS.firstOrNull() ?: "unknown", Build.VERSION.RELEASE)
        val cleanOwnerToken = ownerToken?.trim()?.takeIf(String::isNotEmpty)
        val config = Connection(request, device, cleanOwnerToken, allowOwnedDirect)
        configuration = config
        capture = manager
        reconnectDelay = 1_000L
        mutableState.update {
            it.copy(projectionReady = true, hostMode = if (config.ownedMode) "owned" else "assist", statusText = "正在连接信令…")
        }
        networkObserver = context?.let { app ->
            DefaultNetworkObserver.create(app) { available ->
                main.launch {
                    if (!ownsRun(token)) return@launch
                    networkAvailable = available
                    reconnectJob?.cancel()
                    reconnectDelay = 1_000L
                    val previous = socket
                    socket = null
                    clearConnection(if (available) "网络已切换，正在重连…" else "等待网络恢复…")
                    previous?.cancel()
                    connect(token)
                }
            }?.also {
                networkAvailable = it.initiallyAvailable
                it.register()
            }
        }
        connect(token)
    }

    internal fun reconfigureAccount(serverUrl: String, ownerToken: String?) {
        main.launch {
            val token = runToken ?: return@launch
            val current = configuration ?: return@launch
            val request = signalRequest(serverUrl) ?: return@launch
            if (current.request.url == request.url && current.ownerToken == ownerToken) return@launch
            val next = current.copy(request = request, ownerToken = ownerToken)
            configuration = next
            val previous = socket
            socket = null
            previous?.cancel()
            reconnectJob?.cancel()
            clearConnection("正在连接信令…")
            reconnectDelay = 1_000L
            mutableState.update { it.copy(hostMode = if (next.ownedMode) "owned" else "assist") }
            connect(token)
        }
    }

    private fun signalRequest(serverUrl: String): Request? {
        val url = serverUrl.trim()
        if (!url.startsWith("ws://", true) && !url.startsWith("wss://", true)) return null
        return runCatching {
            val request = Request.Builder().url(url).build()
            require(request.url.username.isEmpty() && request.url.password.isEmpty())
            if (request.url.encodedPath == "/") {
                request.newBuilder().url(request.url.newBuilder().encodedPath("/ws").build()).build()
            } else request
        }.getOrNull()
    }

    private fun connect(token: String) {
        val config = configuration ?: return
        if (!ownsRun(token) || socket != null) return
        if (!networkAvailable) {
            mutableState.update { it.copy(statusText = "等待网络恢复…") }
            return
        }
        socket = http.newWebSocket(config.request, object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                main.launch {
                    if (socket !== webSocket) return@launch
                    val pin = HostProtocol.newPin()
                    send(HostProtocol.registration(
                        config.device, config.ownerToken, trustIdentity,
                        state.value.trustedControllers.map { it.trustId }, pin, config.allowOwnedDirect,
                    ))
                }
            }

            override fun onMessage(webSocket: WebSocket, text: String) {
                main.launch {
                    if (socket !== webSocket) return@launch
                    val frame = try { JSONObject(text) } catch (_: JSONException) { return@launch }
                    handleFrame(token, frame)
                }
            }

            override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                webSocket.close(1000, null)
                main.launch { socketLost(webSocket, token) }
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                main.launch { socketLost(webSocket, token) }
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                main.launch { socketLost(webSocket, token) }
            }
        })
        val connecting = socket
        registrationJob = main.launch {
            delay(15_000L)
            if (!state.value.connected && socket === connecting && connecting != null) {
                connecting.cancel()
                socketLost(connecting, token)
            }
        }
    }

    private fun socketLost(webSocket: WebSocket, token: String) {
        if (socket !== webSocket || !ownsRun(token)) return
        socket = null
        clearConnection("信令已断开，正在重连…")
        reconnectJob = main.launch {
            delay(reconnectDelay)
            reconnectDelay = (reconnectDelay * 2).coerceAtMost(30_000L)
            connect(token)
        }
    }

    private fun stop(reason: String) {
        if (runToken == null) return
        runToken = null
        networkObserver?.unregister()
        networkObserver = null
        networkAvailable = true
        (state.value.activeSessions.map { it.sessionId } + awaitingSessions.keys).distinct()
            .forEach { sendRevoke(it, reason) }
        socket?.close(1000, null)
        socket = null
        reconnectJob?.cancel()
        clearConnection("未启动")
        capture?.close()
        capture = null
        configuration = null
        mutableState.update {
            it.copy(running = false, projectionReady = false, hostMode = "assist", lastEvent = reason)
        }
    }

    private fun clearConnection(status: String) {
        registrationJob?.cancel()
        heartbeatJob?.cancel()
        clearSessions()
        mutableState.update { it.copy(connected = false, statusText = status) }
        clearInvite()
    }

    private fun send(frame: JSONObject): Boolean = socket?.send(frame.toString()) == true
    private fun event(message: String) = mutableState.update { it.copy(lastEvent = message) }

    fun clearEvent() {
        main.launch { mutableState.update { it.copy(lastEvent = null) } }
    }

    private fun handleFrame(token: String, frame: JSONObject) {
        val type = frame.optString("type")
        if (type == "error") {
            val code = frame.optString("code")
            val message = frame.optString("message").ifBlank { "信令服务错误" }
            when (code) {
                "UNAUTHORIZED", "DEVICE_REPLACED" -> failRun(token, message)
                else -> {
                    if (code == "ASSIST_CODE_LOCKED") clearInvite()
                    if (code == "SESSION_NOT_FOUND") {
                        frame.optString("sessionId").takeIf(String::isNotBlank)?.let(::removeSession)
                    }
                    event(message)
                }
            }
            return
        }

        if (type == "agent.registered") {
            if (state.value.connected || frame.optString("deviceId") != state.value.deviceId) return
            registrationJob?.cancel()
            reconnectDelay = 1_000L
            mutableState.update { it.copy(connected = true, statusText = "已连接信令，等待协助") }
            setInvite(frame.optJSONObject("assistInvite"))
            heartbeatJob = main.launch {
                while (true) {
                    delay(25_000L)
                    if (!send(HostProtocol.frame("agent.heartbeat").put("deviceId", state.value.deviceId))) break
                }
            }
            return
        }

        if (!state.value.connected) return
        when (type) {
            "assist.invite" -> setInvite(frame.optJSONObject("invite"))
            "assist.request" -> receiveAssist(frame)
            "trust.verify" -> verifyTrust(frame)
            "session.direct_grant", "session.open" -> confirmSession(frame)
            "session.closed" -> sessionClosed(frame)
            "rpc.request" -> receiveRpc(frame)
        }
    }

    private fun setInvite(frame: JSONObject?) {
        val invite = HostProtocol.readInvite(frame, state.value.deviceId) ?: return
        mutableState.update {
            it.copy(assistCode = invite.code, assistPin = invite.pin, assistExpiresAt = invite.expiresAt)
        }
    }

    private fun clearInvite() = mutableState.update {
        it.copy(assistCode = "", assistPin = "", assistExpiresAt = 0L)
    }

    fun refreshAssistCode() {
        main.launch {
            if (!state.value.connected) return@launch
            if (!send(HostProtocol.frame("assist.refresh")
                    .put("deviceId", state.value.deviceId).put("pin", HostProtocol.newPin())
                    .put("requestId", UUID.randomUUID().toString()))
            ) event("无法刷新协助码，信令连接已断开")
        }
    }

    private fun hasExclusiveAssistSession(): Boolean =
        state.value.pendingRequest != null ||
            state.value.activeSessions.any { it.isAssist } ||
            awaitingSessions.values.any { it.session.isAssist }

    private fun receiveAssist(frame: JSONObject) {
        val request = PendingAssistRequest(
            frame.optString("requestId"), frame.optString("sessionId"), frame.optString("controllerId"),
            frame.optString("controllerLabel"), frame.optJSONArray("requestedScopes")?.strings().orEmpty(),
        )
        if (request.requestId.isBlank() || request.sessionId.isBlank() || request.controllerId.isBlank()) return
        if (state.value.pendingRequest != null || state.value.activeSessions.isNotEmpty() || awaitingSessions.isNotEmpty()) {
            sendDecision(request, false, reason = "本机已有进行中的协助会话")
            return
        }
        if (HostProtocol.scopes(request.requestedScopes).isEmpty()) {
            sendDecision(request, false, reason = "Android 被控端不支持请求的权限")
            return
        }
        mutableState.update { it.copy(pendingRequest = request) }
        approvalJob = main.launch {
            // The signaling server expires unapproved assist requests after 60 seconds.
            delay(59_000L)
            if (state.value.pendingRequest == request) {
                mutableState.update { it.copy(pendingRequest = null, lastEvent = "协助请求已超时") }
                sendDecision(request, false, reason = "协助请求已超时")
            }
        }
    }

    private fun sendDecision(
        request: PendingAssistRequest,
        approved: Boolean,
        scopes: List<String> = emptyList(),
        trust: JSONObject? = null,
        reason: String? = null,
    ): Boolean = send(HostProtocol.frame("assist.decision")
        .put("requestId", request.requestId).put("sessionId", request.sessionId)
        .put("approved", approved).put("grantedScopes", JSONArray(scopes))
        .put("trustGrant", trust).put("trustController", if (trust == null) null else true)
        .put("reason", reason))

    fun approvePending(rememberController: Boolean) {
        main.launch {
            val request = state.value.pendingRequest ?: return@launch
            approveRequest(request, rememberController)
        }
    }

    fun approvePendingIfMatching(requestId: String, rememberController: Boolean) {
        main.launch {
            val request = state.value.pendingRequest?.takeIf { it.requestId == requestId } ?: return@launch
            approveRequest(request, rememberController)
        }
    }

    private fun approveRequest(request: PendingAssistRequest, rememberController: Boolean) {
        val config = configuration ?: return
        clearPendingRequest()
        val now = System.currentTimeMillis()
        val scopes = HostProtocol.scopes(request.requestedScopes)
        val trust = if (rememberController) TrustedController(
            "trust_${UUID.randomUUID()}", request.controllerId, request.controllerLabel,
            HostProtocol.newToken(), scopes, now,
        ) else null
        val session = IncomingSession(request.sessionId, request.controllerId, request.controllerLabel, scopes, now, isAssist = true)
        if (sendDecision(request, true, scopes, trust?.let { HostProtocol.trustGrant(config.device, it) })) {
            waitForSession(AuthorizedSession(session, trust))
        } else event("无法发送协助授权，信令连接已断开")
    }

    fun rejectPending() {
        main.launch {
            val request = state.value.pendingRequest ?: return@launch
            rejectRequest(request)
        }
    }

    fun rejectPendingIfMatching(requestId: String) {
        main.launch {
            val request = state.value.pendingRequest?.takeIf { it.requestId == requestId } ?: return@launch
            rejectRequest(request)
        }
    }

    private fun rejectRequest(request: PendingAssistRequest) {
        clearPendingRequest()
        sendDecision(request, false, reason = "被控端用户拒绝协助请求")
    }

    private fun verifyTrust(frame: JSONObject) {
        val id = frame.optString("requestId")
        val controller = frame.optString("controllerId")
        if (id.isBlank()) return
        val busy = hasExclusiveAssistSession()
        val entries = state.value.trustedControllers
        val scopes = if (busy) null else HostProtocol.verifyTrust(
            entries, controller, frame.optString("trustToken"),
            frame.optJSONArray("requestedScopes")?.strings().orEmpty(),
        )?.takeUnless { it.isEmpty() }
        val reason = if (busy) "本机已有进行中的会话" else "长期信任凭据无效、已撤销或权限不足"
        val response = HostProtocol.frame("trust.verified")
            .put("requestId", id).put("approved", scopes != null)
            .put("grantedScopes", JSONArray(scopes.orEmpty()))
        if (scopes == null) response.put("reason", reason)
        if (send(response) && scopes != null) {
            val label = entries.first { it.controllerId == controller }.controllerLabel
            waitForSession(AuthorizedSession(IncomingSession(id, controller, label, scopes, System.currentTimeMillis())))
        }
    }

    private fun waitForSession(authorized: AuthorizedSession) {
        val sessionId = authorized.session.sessionId
        sessionApprovalJobs.remove(sessionId)?.cancel()
        rpcJobs.remove(sessionId)?.cancel()
        awaitingSessions[sessionId] = authorized
        sessionApprovalJobs[sessionId] = main.launch {
            delay(12_000L)
            if (awaitingSessions[sessionId] === authorized) {
                awaitingSessions.remove(sessionId)
                sessionApprovalJobs.remove(sessionId)
                if (authorized.session.isAssist) mutableState.update { it.copy(pendingRequest = null) }
                sendRevoke(sessionId, "被控端等待会话建立超时")
                event("协助会话建立超时")
            }
        }
    }

    private fun confirmSession(frame: JSONObject) {
        val sessionId = frame.optString("sessionId").takeIf(String::isNotBlank) ?: return
        val controllerId = frame.optString("controllerId").takeIf(String::isNotBlank) ?: return
        val authorized = awaitingSessions[sessionId]
        val session = authorized?.session ?: run {
            val ownedScopes = HostProtocol.scopes(frame.optJSONArray("grantedScopes")?.strings().orEmpty())
            val trustedRequestId = frame.opt("trustedRequestId") as? String
            if (state.value.hostMode != "owned" || !trustedRequestId.isNullOrBlank() || ownedScopes.isEmpty()) return
            IncomingSession(
                sessionId = sessionId,
                controllerId = controllerId,
                controllerLabel = frame.optString("controllerLabel").ifBlank { controllerId },
                grantedScopes = ownedScopes,
                startedAt = System.currentTimeMillis(),
                isAssist = false,
            )
        }
        if (session.controllerId != controllerId) return
        val scopes = frame.optJSONArray("grantedScopes")?.strings()?.filter(session.grantedScopes::contains) ?: return
        awaitingSessions.remove(sessionId)
        sessionApprovalJobs.remove(sessionId)?.cancel()
        if (scopes.isEmpty()) {
            sendRevoke(sessionId, "会话没有已批准的权限")
            return
        }
        authorized?.trust?.let { record ->
            saveTrustedControllers(state.value.trustedControllers.filterNot { it.controllerId == record.controllerId } +
                record.copy(scopes = record.scopes.filter(scopes::contains)))
        }
        rpcJobs.remove(sessionId)?.cancel()
        rpcJobs[sessionId] = SupervisorJob(main.coroutineContext[Job])
        val active = session.copy(grantedScopes = scopes)
        mutableState.update { current ->
            current.copy(
                pendingRequest = if (active.isAssist) null else current.pendingRequest,
                activeSessions = current.activeSessions.filterNot { it.sessionId == sessionId } + active,
            )
        }
    }

    private fun clearPendingRequest() {
        approvalJob?.cancel()
        approvalJob = null
        mutableState.update { it.copy(pendingRequest = null) }
    }

    private fun removeSession(sessionId: String): Boolean {
        val awaiting = awaitingSessions.remove(sessionId)
        val active = state.value.activeSessions.firstOrNull { it.sessionId == sessionId }
        sessionApprovalJobs.remove(sessionId)?.cancel()
        rpcJobs.remove(sessionId)?.cancel()
        mutableState.update { current ->
            current.copy(
                pendingRequest = current.pendingRequest?.takeUnless { it.sessionId == sessionId },
                activeSessions = current.activeSessions.filterNot { it.sessionId == sessionId },
            )
        }
        if (state.value.activeSessions.isEmpty()) desktopDisplaySize = null
        return awaiting != null || active != null
    }

    private fun clearSessions() {
        approvalJob?.cancel()
        approvalJob = null
        sessionApprovalJobs.values.forEach(Job::cancel)
        sessionApprovalJobs.clear()
        rpcJobs.values.forEach(Job::cancel)
        rpcJobs.clear()
        awaitingSessions.clear()
        desktopDisplaySize = null
        mutableState.update { it.copy(pendingRequest = null, activeSessions = emptyList()) }
    }

    private fun sessionClosed(frame: JSONObject) {
        val id = frame.optString("sessionId")
        if (id.isBlank()) return
        val assist = state.value.activeSessions.firstOrNull { it.sessionId == id }?.isAssist
            ?: awaitingSessions[id]?.session?.isAssist
            ?: false
        val removed = removeSession(id)
        if (removed && assist) refreshAssistCode()
    }

    private fun sendRevoke(sessionId: String, reason: String) {
        send(HostProtocol.frame("assist.revoke").put("sessionId", sessionId).put("reason", reason))
    }

    fun disconnectActiveSession() {
        main.launch {
            val id = state.value.activeSession?.sessionId ?: awaitingSessions.keys.firstOrNull() ?: return@launch
            disconnectSessionNow(id)
        }
    }

    fun disconnectSession(sessionId: String) {
        main.launch { disconnectSessionNow(sessionId) }
    }

    private fun disconnectSessionNow(sessionId: String) {
        val assist = state.value.activeSessions.firstOrNull { it.sessionId == sessionId }?.isAssist
            ?: awaitingSessions[sessionId]?.session?.isAssist
            ?: false
        if (!removeSession(sessionId)) return
        sendRevoke(sessionId, "被控端用户断开会话")
        if (assist) refreshAssistCode()
    }

    fun disconnectAllSessions() {
        main.launch {
            val ids = (state.value.activeSessions.map { it.sessionId } + awaitingSessions.keys).distinct()
            val hadAssist = state.value.activeSessions.any { it.isAssist } || awaitingSessions.values.any { it.session.isAssist }
            ids.forEach { id ->
                removeSession(id)
                sendRevoke(id, "被控端用户断开全部会话")
            }
            if (hadAssist) refreshAssistCode()
        }
    }

    fun revokeTrustedController(trustId: String) {
        main.launch {
            val entries = state.value.trustedControllers
            val record = entries.firstOrNull { it.trustId == trustId } ?: return@launch
            saveTrustedControllers(entries.filterNot { it.trustId == trustId })
            send(HostProtocol.frame("trust.revoked").put("controllerId", record.controllerId).put("trustId", trustId))
            val ids = (state.value.activeSessions.filter { it.controllerId == record.controllerId }.map { it.sessionId } +
                awaitingSessions.values.filter { it.session.controllerId == record.controllerId }.map { it.session.sessionId })
                .distinct()
            ids.forEach(::disconnectSessionNow)
        }
    }

    private fun receiveRpc(frame: JSONObject) {
        val requestId = frame.optString("requestId")
        val sessionId = frame.optString("sessionId")
        if (requestId.isBlank() || sessionId.isBlank()) return
        val response = HostProtocol.frame("rpc.response").put("requestId", requestId).put("sessionId", sessionId)
        val session = state.value.activeSessions.firstOrNull { it.sessionId == sessionId }
        val job = rpcJobs[sessionId]
        if (session == null || job == null) {
            send(rpcFailure(response, "no_active_session", "当前没有匹配的会话，请重新连接"))
            return
        }

        main.launch(job) {
            val start = SystemClock.elapsedRealtime()
            val method = frame.optString("method")
            val actor = frame.optString("actor")
            val params = frame.optJSONObject("params") ?: JSONObject()
            val reply = try {
                val required = HostProtocol.authorize(method, actor, session.grantedScopes)
                val result = if (required == "input_control") {
                    inputMutex.withLock {
                        requireFullDisplay()
                        val reference = if (actor == DESKTOP_UI_ACTOR) desktopDisplaySize else null
                        executeRpc(method, params, reference)
                    }
                } else executeRpc(method, params)
                if (actor == DESKTOP_UI_ACTOR && (method == "sys.info" || method == "screen.displays")) {
                    // The Windows canvas maps input using the last display dimensions it requested.
                    val display = result.getJSONArray("displays").getJSONObject(0)
                    desktopDisplaySize = Size(display.getInt("width"), display.getInt("height"))
                }
                response.put("ok", true).put("result", result)
            } catch (error: CancellationException) {
                throw error
            } catch (error: HostRpcError) {
                rpcFailure(response, error.code, error.message.orEmpty())
            } catch (_: JSONException) {
                rpcFailure(response, "invalid_params", "远程操作参数无效")
            } catch (_: Exception) {
                rpcFailure(response, "internal_error", "Android 无法执行该远程操作")
            }
            if (state.value.activeSessions.any { it.sessionId == sessionId }) {
                send(reply.put("durationMs", SystemClock.elapsedRealtime() - start))
            }
        }
    }

    private fun rpcFailure(response: JSONObject, code: String, message: String) =
        response.put("ok", false).put("error", JSONObject().put("code", code).put("message", message))

    private suspend fun executeRpc(method: String, params: JSONObject, reference: Size? = null): JSONObject {
        if (method == "net.ping") return HostProtocol.ping()
        val app = requireNotNull(context)
        val screen = requireNotNull(capture)
        return when (method) {
            "sys.info" -> systemInfo(app)
            "screen.displays" -> JSONObject().put("displays", displays(app))
            "screen.capture" -> captureFrame(screen, params)
            "ui.windows" -> JSONObject().put("windows", accessibility().dumpWindows())
            "ui.tree" -> accessibility().dumpUiTree(params.optInt("maxDepth", 8), params.opt("windowHandle") as? String)
            "ui.summary" -> {
                val metrics = physicalDisplayMetrics(app)
                accessibility().dumpCompactSummary(params.optInt("maxNodes", 120), params.opt("windowHandle") as? String)
                    .put("displayWidth", metrics.widthPixels).put("displayHeight", metrics.heightPixels)
            }
            "ui.wait" -> waitForUi(params)
            "input.click" -> {
                val metrics = physicalDisplayMetrics(app)
                val x = coordinate(params.getDouble("x"), metrics.widthPixels, reference?.width)
                val y = coordinate(params.getDouble("y"), metrics.heightPixels, reference?.height)
                inputResult(accessibility().tap(x, y, params.optBoolean("doubleClick"), params.optString("button") == "right"))
            }
            "input.scroll" -> {
                val metrics = physicalDisplayMetrics(app)
                val x = coordinate(params.optDouble("x", (reference?.width ?: metrics.widthPixels) / 2.0), metrics.widthPixels, reference?.width)
                val y = coordinate(params.optDouble("y", (reference?.height ?: metrics.heightPixels) / 2.0), metrics.heightPixels, reference?.height)
                inputResult(accessibility().scroll(x, y, params.getInt("deltaY")))
            }
            "input.type" -> inputResult(accessibility().inputText(params.getString("text"), params.optBoolean("pressEnter")))
            "input.hotkey" -> inputResult(accessibility().performHotkey(params.getJSONArray("keys").strings()))
            "input.tap_target" -> tapTargetRpc(params)
            "input.type_target" -> typeTargetRpc(params)
            "app.launch" -> launchAppRpc(app, params)
            "act.and_observe" -> actAndObserve(params, reference)
            "clipboard.get" -> {
                val clip = clipboard(app).primaryClip
                if (clip == null && Build.VERSION.SDK_INT >= 29 &&
                    NexDeskAccessibilityService.instance?.isHostWindowFocused() != true
                ) throw HostRpcError("clipboard_unavailable", "Android 仅允许前台应用读取剪贴板，请先打开 NexDesk")
                val text = if (clip != null && clip.itemCount > 0) clip.getItemAt(0).text?.toString().orEmpty() else ""
                JSONObject().put("text", text)
            }
            "clipboard.set" -> {
                clipboard(app).setPrimaryClip(ClipData.newPlainText("NexDesk", params.getString("text")))
                inputResult(true)
            }
            else -> throw HostRpcError("method_not_allowed", "Android 被控端不支持该方法")
        }
    }

    private fun clipboard(context: Context) = requireNotNull(context.getSystemService(ClipboardManager::class.java))

    private suspend fun waitForUi(params: JSONObject): JSONObject {
        val interval = params.optLong("intervalMs", 250L).coerceIn(100L, 1_000L)
        val timeout = params.optLong("timeoutMs", 5_000L).coerceIn(200L, 15_000L)
        val start = SystemClock.elapsedRealtime()
        var latest = accessibility().dumpCompactSummary(params.optInt("maxNodes", 120), params.opt("windowHandle") as? String)
        var matched: JSONObject? = findSummaryMatch(latest, params)
        while (matched == null && SystemClock.elapsedRealtime() - start < timeout) {
            delay(minOf(interval, timeout - (SystemClock.elapsedRealtime() - start)))
            latest = accessibility().dumpCompactSummary(params.optInt("maxNodes", 120), params.opt("windowHandle") as? String)
            matched = findSummaryMatch(latest, params)
        }
        return JSONObject().put("matched", matched != null)
            .put("elapsedMs", SystemClock.elapsedRealtime() - start)
            .put("matchedElement", matched ?: JSONObject.NULL).put("summary", latest)
    }

    private fun findSummaryMatch(summary: JSONObject, params: JSONObject): JSONObject? {
        val criteria = params.optString("text").takeIf(String::isNotBlank)
        val description = params.optString("description").takeIf(String::isNotBlank)
        val resourceId = params.optString("resourceId").takeIf(String::isNotBlank)
        val packageName = params.optString("packageName").takeIf(String::isNotBlank)
        val noElementCriteria = criteria == null && description == null && resourceId == null
        if (noElementCriteria && !packageName.isNullOrBlank() &&
            summary.optString("packageName").contains(packageName, ignoreCase = !params.optBoolean("exact"))
        ) {
            return summary.optJSONArray("elements")?.optJSONObject(0)
                ?: JSONObject().put("packageName", summary.optString("packageName"))
        }
        val elements = summary.optJSONArray("elements") ?: JSONArray()
        for (i in 0 until elements.length()) {
            val item = elements.optJSONObject(i) ?: continue
            val element = UiElement(
                index = item.optInt("index"), text = item.optString("text"),
                description = item.optString("description"), resourceId = item.optString("resourceId"),
            )
            if (UiMatcher.matches(element, criteria, description, resourceId, params.optBoolean("exact"), packageName, summary.optString("packageName"))) {
                return item
            }
        }
        return null
    }

    private suspend fun tapTargetRpc(params: JSONObject, defaultObserve: Boolean = true): JSONObject {
        val service = accessibility()
        val result = service.findAndTapTarget(
            params.optString("text").takeIf(String::isNotBlank),
            params.optString("description").takeIf(String::isNotBlank),
            params.optString("resourceId").takeIf(String::isNotBlank),
            params.optBoolean("exact"), params.optInt("index", 0),
            params.optBoolean("doubleClick"), params.optBoolean("longPress"),
        ) ?: throw HostRpcError("target_not_found", "找不到可操作的目标控件")
        val observe = params.optBoolean("observe", defaultObserve)
        if (params.has("waitMs") || observe) delay(params.optLong("waitMs", if (observe) 350L else 0L).coerceIn(0L, 3_000L))
        return JSONObject().put("ok", true).put("matchedElement", result).apply {
            if (observe) put("summary", service.dumpCompactSummary(params.optInt("maxNodes", 120), params.opt("windowHandle") as? String))
        }
    }

    private suspend fun typeTargetRpc(params: JSONObject, defaultObserve: Boolean = true): JSONObject {
        val service = accessibility()
        val result = service.findAndInputTarget(
            params.getString("text"), params.optString("targetText").takeIf(String::isNotBlank),
            params.optString("description").takeIf(String::isNotBlank),
            params.optString("resourceId").takeIf(String::isNotBlank),
            params.optBoolean("clear"), params.optBoolean("pressEnter"),
        ) ?: throw HostRpcError("target_not_found", "找不到可输入的目标控件")
        val observe = params.optBoolean("observe", defaultObserve)
        if (params.has("waitMs") || observe) delay(params.optLong("waitMs", if (observe) 300L else 0L).coerceIn(0L, 3_000L))
        return JSONObject().put("ok", true).put("matchedElement", result).apply {
            if (observe) put("summary", service.dumpCompactSummary(params.optInt("maxNodes", 120), params.opt("windowHandle") as? String))
        }
    }

    private suspend fun launchAppRpc(app: Context, params: JSONObject, defaultObserve: Boolean = true): JSONObject {
        val result = try {
            NexDeskAccessibilityService.launchApp(app, params.optString("packageName").takeIf(String::isNotBlank),
                params.optString("appName").takeIf(String::isNotBlank))
        } catch (error: IllegalArgumentException) {
            throw HostRpcError("app_not_found", error.message.orEmpty())
        }
        val observe = params.optBoolean("observe", defaultObserve)
        if (params.has("waitMs") || observe) delay(params.optLong("waitMs", if (observe) 600L else 0L).coerceIn(0L, 3_000L))
        if (observe) result.put("summary", accessibility().dumpCompactSummary(params.optInt("maxNodes", 120)))
        return result
    }

    private suspend fun actAndObserve(params: JSONObject, reference: Size?): JSONObject {
        val actions = params.getJSONArray("actions")
        if (actions.length() !in 1..20) throw HostRpcError("invalid_params", "actions 必须包含 1 到 20 个步骤")
        val results = JSONArray()
        for (i in 0 until actions.length()) {
            val action = actions.optJSONObject(i) ?: throw HostRpcError("invalid_params", "动作步骤格式无效")
            val type = action.optString("type")
            val result = when (type) {
                "click" -> executeRpc("input.click", action, reference)
                "tap_target" -> tapTargetRpc(action, defaultObserve = false)
                "type" -> executeRpc("input.type", action, reference)
                "type_target" -> typeTargetRpc(action, defaultObserve = false)
                "scroll" -> executeRpc("input.scroll", action, reference)
                "hotkey" -> executeRpc("input.hotkey", action, reference)
                "wait" -> {
                    delay(action.optLong("ms", action.optLong("waitMs", 250L)).coerceIn(0L, 15_000L))
                    JSONObject().put("waited", true)
                }
                "launch_app" -> launchAppRpc(requireNotNull(context), action, defaultObserve = false)
                else -> throw HostRpcError("invalid_params", "不支持的动作类型: $type")
            }
            results.put(JSONObject().put("type", type).put("result", result))
        }
        delay(params.optLong("waitMs", 350L).coerceIn(0L, 3_000L))
        return JSONObject().put("ok", true).put("executed", actions.length()).put("results", results)
            .put("summary", accessibility().dumpCompactSummary(params.optInt("maxNodes", 120), params.opt("windowHandle") as? String))
    }

    private fun requireFullDisplay() {
        val app = requireNotNull(context)
        val metrics = physicalDisplayMetrics(app)
        if (capture?.captureSize != Size(metrics.widthPixels, metrics.heightPixels)) {
            throw HostRpcError("full_display_required", "远程操作需要共享整个屏幕")
        }
    }

    private fun accessibility(): NexDeskAccessibilityService {
        requireFullDisplay()
        return NexDeskAccessibilityService.instance
            ?: throw HostRpcError("accessibility_unavailable", "请启用 NexDesk 远程控制无障碍服务")
    }

    private fun coordinate(value: Double, size: Int, referenceSize: Int?): Float {
        if (!value.isFinite()) throw HostRpcError("invalid_params", "无效的屏幕坐标")
        return scaleDisplayCoordinate(value, size, referenceSize)
    }

    private fun inputResult(ok: Boolean): JSONObject {
        if (!ok) throw HostRpcError("input_failed", "当前 Android 界面不支持此操作")
        return JSONObject().put("ok", true)
    }

    private suspend fun captureFrame(screen: ScreenCaptureManager, params: JSONObject): JSONObject {
        if (params.optInt("displayIndex", 0) != 0) throw HostRpcError("invalid_params", "Android 仅提供主屏幕")
        val maxWidth = params.optInt("maxWidth", Int.MAX_VALUE).coerceAtLeast(1)
        val quality = params.optInt("quality", 80).coerceIn(1, 100)
        val format = params.optString("format", "png")
        val result = when (format) {
            "jpeg" -> screen.capture(maxWidth, quality)?.let {
                imageResult(it.width, it.height, "image/jpeg", it.jpegBytes)
            }
            "png" -> screen.capturePng(maxWidth)?.let {
                imageResult(it.width, it.height, "image/png", it.bytes)
            }
            else -> throw HostRpcError("invalid_params", "不支持请求的截图格式")
        }
        return result ?: throw HostRpcError("screen_not_ready", "屏幕共享画面尚未就绪，请重试")
    }

    private suspend fun imageResult(width: Int, height: Int, mime: String, bytes: ByteArray) =
        withContext(Dispatchers.Default) {
            JSONObject().put("displayIndex", 0).put("width", width).put("height", height)
                .put("mimeType", mime).put("base64", Base64.encodeToString(bytes, Base64.NO_WRAP))
        }

    private fun systemInfo(context: Context): JSONObject {
        val config = requireNotNull(configuration)
        val memory = ActivityManager.MemoryInfo()
        requireNotNull(context.getSystemService(ActivityManager::class.java)).getMemoryInfo(memory)
        val device = HostProtocol.device(config.device, if (config.ownedMode) "owned" else "assist")
            .put("online", state.value.connected).put("lastSeenAt", System.currentTimeMillis())
            .put("grantedScopes", JSONArray(state.value.activeSessions.firstOrNull()?.grantedScopes.orEmpty()))
        return JSONObject()
            .put("device", device).put("uptimeSec", SystemClock.elapsedRealtime() / 1_000)
            .put("cpuModel", if (Build.VERSION.SDK_INT >= 31) Build.SOC_MODEL else Build.HARDWARE)
            .put("cpuCores", Runtime.getRuntime().availableProcessors())
            .put("totalMemMb", memory.totalMem / (1024 * 1024)).put("freeMemMb", memory.availMem / (1024 * 1024))
            .put("displays", displays(context))
    }

    private fun displays(context: Context): JSONArray {
        val metrics = physicalDisplayMetrics(context)
        return JSONArray().put(JSONObject().put("index", 0).put("name", "Android")
            .put("primary", true).put("x", 0).put("y", 0)
            .put("width", metrics.widthPixels).put("height", metrics.heightPixels).put("isVirtual", false))
    }
}
