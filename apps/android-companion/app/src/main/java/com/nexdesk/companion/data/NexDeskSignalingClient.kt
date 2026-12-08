package com.nexdesk.companion.data

import android.content.Context
import android.os.SystemClock
import android.util.Base64
import com.nexdesk.companion.host.NexDeskHostManager
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import okhttp3.Call
import okhttp3.Callback
import okhttp3.HttpUrl
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import java.io.IOException
import java.util.UUID
import java.util.concurrent.TimeUnit

/** Controller client for the NexDesk WebSocket protocol. */
class NexDeskSignalingClient(context: Context) {
    val store = LocalStore(context)

    private val http = OkHttpClient.Builder().pingInterval(25, TimeUnit.SECONDS).build()
    private val accountHttp = http.newBuilder()
        .followRedirects(false).followSslRedirects(false).callTimeout(10, TimeUnit.SECONDS).build()
    private val accountMutex = Mutex()
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

    // Socket callbacks, session transitions, and the RPC table share this instance's monitor.
    private var socket: WebSocket? = null
    private var ownerToken: String? = null
    private var sessionRequestId: String? = null
    private var trustedQueryId: String? = null
    private var trustedDevices: Map<String, Device> = emptyMap()
    private var directJob: Job? = null
    private var directAttempt: DirectAttempt? = null
    private var directSocket: WebSocket? = null
    private val pendingRpcs = mutableMapOf<String, PendingRpc>()

    private val _connected = MutableStateFlow(false)
    val connected: StateFlow<Boolean> = _connected.asStateFlow()
    private val _hasOwnerAccess = MutableStateFlow(false)
    val hasOwnerAccess: StateFlow<Boolean> = _hasOwnerAccess.asStateFlow()
    private val _account = MutableStateFlow<AccountInfo?>(null)
    val account: StateFlow<AccountInfo?> = _account.asStateFlow()
    private val _devices = MutableStateFlow<List<Device>>(emptyList())
    val devices: StateFlow<List<Device>> = _devices.asStateFlow()
    private val _savedHosts = MutableStateFlow(store.savedHosts)
    val savedHosts: StateFlow<List<SavedHost>> = _savedHosts.asStateFlow()
    private val _session = MutableStateFlow<ActiveSession?>(null)
    val session: StateFlow<ActiveSession?> = _session.asStateFlow()
    private val _statusText = MutableStateFlow("未连接")
    val statusText: StateFlow<String> = _statusText.asStateFlow()
    private val _lastNotice = MutableStateFlow<String?>(null)
    val lastNotice: StateFlow<String?> = _lastNotice.asStateFlow()
    private val _displays = MutableStateFlow<List<DisplayInfo>>(emptyList())
    val displays: StateFlow<List<DisplayInfo>> = _displays.asStateFlow()
    private val _privacyEnabled = MutableStateFlow(false)
    val privacyEnabled: StateFlow<Boolean> = _privacyEnabled.asStateFlow()
    private val _meshRooms = MutableStateFlow(store.meshRooms)
    val meshRooms: StateFlow<List<MeshInvite>> = _meshRooms.asStateFlow()

    fun clearNotice() {
        _lastNotice.value = null
    }

    @Synchronized
    fun connect(serverUrl: String, token: String?, label: String? = null): Boolean {
        val normalized = serverUrl.trim()
        if (!normalized.startsWith("ws://", true) && !normalized.startsWith("wss://", true)) {
            showNotice("信令地址需以 ws:// 或 wss:// 开头")
            return false
        }
        val request = try {
            signalingRequest(normalized)
        } catch (_: IllegalArgumentException) {
            showNotice("信令地址无效")
            return false
        }

        disconnect()
        clearNotice()
        val authToken = token?.trim()?.takeIf(String::isNotEmpty)
        val authLabel = label?.trim()?.takeIf(String::isNotEmpty) ?: store.controllerLabel
        if (store.serverUrl != normalized || store.ownerToken != authToken.orEmpty()) {
            store.saveAccount(normalized, authToken.orEmpty(), null)
        }
        store.saveConnection(normalized, authToken.orEmpty(), authLabel)
        ownerToken = authToken
        _statusText.value = "正在连接信令…"
        socket = http.newWebSocket(request, signalingListener(authToken, authLabel))
        return true
    }

    @Synchronized
    fun disconnect() {
        val previous = socket
        socket = null
        resetConnection("未连接")
        previous?.close(1000, "user disconnect")
    }

    suspend fun fetchAccountStatus(serverUrl: String): Result<AccountServerStatus> = accountResult {
        val result = requestAccount(serverUrl, "status")
        AccountServerStatus(result.getBoolean("hasAccounts"), result.getBoolean("registrationOpen"))
    }

    suspend fun loginAccount(serverUrl: String, username: String, password: String): Result<AccountInfo> =
        authenticateAccount(serverUrl, "login", username, password, null)

    suspend fun registerAccount(
        serverUrl: String, username: String, password: String, displayName: String? = null
    ): Result<AccountInfo> = authenticateAccount(serverUrl, "register", username, password, displayName)

    suspend fun logoutAccount(): Result<Unit> = accountResult {
        accountMutex.withLock {
            val serverUrl = store.serverUrl
            val token = store.ownerToken
            if (token.startsWith("nxa_")) {
                requestAccount(serverUrl, "logout", token = token, acceptUnauthorized = true)
            }
            synchronized(this) {
                store.saveAccount(serverUrl, "", null)
                if (serverUrl.isBlank()) disconnect() else connect(serverUrl, null)
            }
            if (serverUrl.isNotBlank()) NexDeskHostManager.reconfigureAccount(serverUrl, null)
        }
    }

    private suspend fun authenticateAccount(
        serverUrl: String, action: String, username: String, password: String, displayName: String?
    ): Result<AccountInfo> = accountResult {
        accountMutex.withLock {
            val normalized = serverUrl.trim()
            val body = JSONObject().put("username", username.trim()).put("password", password)
                .put("label", store.controllerLabel)
            if (displayName != null) body.put("displayName", displayName)
            val result = requestAccount(normalized, action, body)
            val account = readAccount(result.optJSONObject("account"))
                ?: throw IOException("账号中心未返回有效账号")
            val token = result.optString("token")
            if (!Regex("nxa_[0-9a-f]{64}").matches(token)) throw IOException("账号中心未返回有效令牌")
            synchronized(this) {
                store.saveAccount(normalized, token, account)
                if (!connect(normalized, token)) throw IOException("信令地址无效")
                _account.value = account
            }
            NexDeskHostManager.reconfigureAccount(normalized, token)
            account
        }
    }

    private suspend fun requestAccount(
        serverUrl: String, action: String, body: JSONObject? = null, token: String? = null,
        acceptUnauthorized: Boolean = false,
    ): JSONObject = withContext(Dispatchers.IO) {
        val signalUrl = signalingRequest(serverUrl.trim()).url
        val basePath = signalUrl.encodedPath.trimEnd('/').removeSuffix("/ws")
        val apiUrl = signalUrl.newBuilder().encodedPath("$basePath/api/accounts/$action")
            .query(null).fragment(null).build()
        val builder = Request.Builder().url(apiUrl)
        if (action != "status") {
            builder.post((body?.toString() ?: "{}").toRequestBody("application/json; charset=utf-8".toMediaType()))
        }
        token?.let { builder.header("Authorization", "Bearer $it") }
        accountHttp.newCall(builder.build()).execute().use { response ->
            if (acceptUnauthorized && response.code == 401) return@use JSONObject()
            val result = runCatching { JSONObject(response.body?.string().orEmpty()) }.getOrNull()
            if (!response.isSuccessful || result?.optBoolean("ok") != true) {
                throw IOException(result?.optString("error")?.takeIf(String::isNotBlank)
                    ?: "账号中心请求失败 (HTTP " + response.code + ")")
            }
            result
        }
    }

    private fun signalingRequest(serverUrl: String): Request {
        require(serverUrl.startsWith("ws://", true) || serverUrl.startsWith("wss://", true)) {
            "信令地址需以 ws:// 或 wss:// 开头"
        }
        val request = Request.Builder().url(serverUrl).build()
        require(request.url.username.isEmpty() && request.url.password.isEmpty()) { "信令地址不能包含凭据" }
        return if (request.url.encodedPath == "/") {
            request.newBuilder().url(request.url.newBuilder().encodedPath("/ws").build()).build()
        } else request
    }

    private fun readAccount(value: JSONObject?): AccountInfo? {
        if (value == null) return null
        val userId = value.optionalString("userId") ?: return null
        val username = value.optionalString("username") ?: return null
        val displayName = value.optionalString("displayName") ?: return null
        return AccountInfo(userId, username, displayName)
    }

    private suspend fun <T> accountResult(block: suspend () -> T): Result<T> = try {
        Result.success(block())
    } catch (error: CancellationException) {
        throw error
    } catch (error: Exception) {
        Result.failure(error)
    }

    @Synchronized
    fun refreshAll() {
        if (!_connected.value) return
        if (_hasOwnerAccess.value) sendSignal(frame("devices.list").put("requestId", newId()))
        queryTrustedDevices()
    }

    @Synchronized
    fun connectOwned(deviceId: String) {
        requestSession("session.connect_owned") { put("deviceId", deviceId) }
    }

    @Synchronized
    fun connectAssist(assistCode: String, pin: String) {
        requestSession("session.connect_assist") {
            put("assistCode", assistCode.trim())
            put("pin", pin.trim())
        }
    }

    fun connectQuick(raw: String): Boolean {
        val (assistCode, pin) = QuickParsers.parseQuickConnect(raw) ?: return false
        connectAssist(assistCode, pin)
        return true
    }

    @Synchronized
    fun connectTrusted(deviceId: String) {
        val host = store.savedHosts.find { it.deviceId == deviceId }
        if (host == null) {
            showNotice("没有此设备的信任凭据")
            return
        }

        requestSession("session.connect_trusted", host.scopes) {
            put("deviceId", host.deviceId)
            put("trustToken", host.trustToken)
        }
    }

    @Synchronized
    fun removeSavedHost(deviceId: String) {
        store.removeSavedHost(deviceId)
        trustedDevices = trustedDevices - deviceId
        publishSavedHosts()
        if (_connected.value) queryTrustedDevices()
    }

    @Synchronized
    fun closeSession() {
        sessionRequestId = null
        val current = _session.value ?: return
        sendClose(current.sessionId)
        resetSession("会话已关闭")
        _statusText.value = "会话已关闭"
    }

    @Synchronized
    fun wakeOnLan(deviceId: String, mac: String) {
        val active = _session.value
        if (active?.device?.deviceId == deviceId) {
            scope.launch {
                val outcome = rpc("power.wol", JSONObject().put("mac", mac), "human:android", active.sessionId)
                synchronized(this@NexDeskSignalingClient) {
                    if (_session.value?.sessionId == active.sessionId) {
                        showNotice(outcome.fold(
                            onSuccess = { if (it.optBoolean("sent")) "WOL 已发送" else "WOL 未发送" },
                            onFailure = { "WOL 失败：${it.message}" }
                        ))
                    }
                }
            }
            return
        }

        val current = socket
        if (current == null || !_connected.value) {
            showNotice("请先连接信令服")
            return
        }
        // OkHttp has already mapped ws/wss to http/https on the Request URL.
        val url = current.request().url
        val basePath = url.encodedPath.trimEnd('/').removeSuffix("/ws")
        val apiUrl = url.newBuilder().encodedPath("$basePath/api/wol").query(null).fragment(null).build()
        val body = JSONObject().put("deviceId", deviceId).put("mac", mac).toString()
            .toRequestBody("application/json; charset=utf-8".toMediaType())
        val builder = Request.Builder().url(apiUrl).post(body)
        ownerToken?.let { builder.header("Authorization", "Bearer $it") }
        http.newCall(builder.build()).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) =
                reportWol(current, "WOL 请求失败：${e.message ?: "网络错误"}")

            override fun onResponse(call: Call, response: Response) {
                response.use {
                    val payload = runCatching { JSONObject(it.body?.string().orEmpty()) }.getOrNull()
                    val message = if (it.isSuccessful && payload?.optBoolean("ok") == true) {
                        "WOL 已通过 ${payload.optString("relayDeviceId")} 中继发送"
                    } else {
                        "WOL 失败：${payload?.optJSONObject("error")?.optionalString("message")
                            ?: payload?.optionalString("message") ?: payload?.optionalString("error")
                            ?: "HTTP ${it.code}"}"
                    }
                    reportWol(current, message)
                }
            }
        })
    }

    suspend fun rpcSuspend(
        method: String,
        params: JSONObject = JSONObject(),
        actor: String = "human:android"
    ): Result<JSONObject> = rpc(method, params, actor)

    suspend fun captureScreen(
        displayIndex: Int = 0,
        quality: Int = 68,
        maxWidth: Int = 1280
    ): Result<ScreenFrame> {
        val startedAt = SystemClock.elapsedRealtime()
        val params = JSONObject().put("format", "jpeg").put("displayIndex", displayIndex)
            .put("quality", quality).put("maxWidth", maxWidth)
        return rpcSuspend("screen.capture", params).mapCatching {
            ScreenFrame(
                displayIndex = it.optInt("displayIndex", displayIndex),
                width = it.getInt("width"),
                height = it.getInt("height"),
                jpegBytes = Base64.decode(it.getString("base64"), Base64.DEFAULT),
                elapsedMs = SystemClock.elapsedRealtime() - startedAt
            )
        }
    }

    suspend fun queryDisplays(): Result<List<DisplayInfo>> {
        val active = session.value ?: return Result.failure(IllegalStateException("请先连接设备"))
        return rpc("sys.info", JSONObject(), "human:android", active.sessionId).mapCatching { result ->
            val displayList = result.getJSONArray("displays").objects().map { display ->
                DisplayInfo(
                    display.getInt("index"), display.optString("name"), display.optBoolean("primary"),
                    display.getInt("x"), display.getInt("y"), display.getInt("width"), display.getInt("height"),
                    display.optBoolean("isVirtual")
                )
            }
            synchronized(this) {
                if (_session.value?.sessionId == active.sessionId) _displays.value = displayList
            }
            displayList
        }
    }

    suspend fun sendClick(x: Int, y: Int, button: String = "left", doubleClick: Boolean = false): Result<Unit> =
        rpcSuspend("input.click", JSONObject().put("x", x).put("y", y)
            .put("button", button).put("doubleClick", doubleClick)).map { Unit }

    suspend fun sendScroll(deltaY: Int, x: Int? = null, y: Int? = null): Result<Unit> {
        val params = JSONObject().put("deltaY", deltaY)
        x?.let { params.put("x", it) }
        y?.let { params.put("y", it) }
        return rpcSuspend("input.scroll", params).map { Unit }
    }

    suspend fun sendType(text: String, pressEnter: Boolean = false): Result<Unit> =
        rpcSuspend("input.type", JSONObject().put("text", text).put("pressEnter", pressEnter)).map { Unit }

    suspend fun sendHotkey(keys: List<String>): Result<Unit> =
        rpcSuspend("input.hotkey", JSONObject().put("keys", JSONArray(keys))).map { Unit }

    suspend fun getRemoteClipboard(): Result<String> =
        rpcSuspend("clipboard.get").mapCatching { it.getString("text") }

    suspend fun setRemoteClipboard(text: String): Result<Unit> =
        rpcSuspend("clipboard.set", JSONObject().put("text", text)).map { Unit }

    suspend fun togglePrivacy(enabled: Boolean): Result<Boolean> {
        val active = session.value ?: return Result.failure(IllegalStateException("请先连接设备"))
        val params = JSONObject().put("enabled", enabled)
        return rpc("stream.privacy", params, "human:android", active.sessionId).mapCatching {
            val actual = it.getBoolean("enabled")
            synchronized(this) {
                if (_session.value?.sessionId == active.sessionId) _privacyEnabled.value = actual
            }
            actual
        }
    }

    suspend fun prepareStream(): Result<JSONObject> {
        val params = JSONObject().put("width", 1920).put("height", 1080).put("fps", 144)
            .put("bitrateKbps", 50000).put("chroma444", true).put("useVirtualDisplay", true)
        return rpcSuspend("stream.prepare", params)
    }

    suspend fun execShell(command: String, shell: String = "pwsh", aiActor: Boolean = false): Result<ShellResult> {
        val params = JSONObject().put("command", command).put("shell", shell)
        val actor = if (aiActor) "ai:android" else "human:android"
        return rpcSuspend("shell.exec", params, actor).mapCatching {
            ShellResult(it.getInt("exitCode"), it.getString("stdout"), it.getString("stderr"), it.getLong("durationMs"))
        }
    }

    @Synchronized
    fun importMeshInvite(raw: String): Result<MeshInvite> {
        val decoded = QuickParsers.decodeMeshInvite(raw)
            ?: return Result.failure(IllegalArgumentException("无法识别 EasyTier 邀请码"))
        val existing = store.meshRooms.find {
            it.networkName == decoded.networkName && it.networkSecret == decoded.networkSecret
        }
        val room = if (existing == null) decoded else decoded.copy(id = existing.id)
        _meshRooms.value = store.upsertMeshRoom(room)
        return Result.success(room)
    }

    @Synchronized
    fun createMeshRoom(title: String): MeshInvite {
        val room = MeshInvite(
            id = newId(),
            title = title.trim().ifEmpty { "联机房间" },
            networkName = "nxm-" + newId().take(8),
            networkSecret = newId().replace("-", ""),
            peers = emptyList(),
            savedAt = System.currentTimeMillis()
        )
        _meshRooms.value = store.upsertMeshRoom(room)
        return room
    }

    @Synchronized
    fun removeMeshRoom(id: String) {
        _meshRooms.value = store.removeMeshRoom(id)
    }

    private fun signalingListener(token: String?, label: String) = object : WebSocketListener() {
        override fun onOpen(webSocket: WebSocket, response: Response) {
            synchronized(this@NexDeskSignalingClient) {
                if (socket !== webSocket) return
                val auth = frame("controller.auth").put("controllerId", store.controllerId).put("label", label)
                token?.let { auth.put("ownerToken", it) }
                _statusText.value = "信令已连接，正在鉴权…"
                sendSignal(auth)
            }
        }

        override fun onMessage(webSocket: WebSocket, text: String) {
            val message = parseFrame(text) ?: return
            synchronized(this@NexDeskSignalingClient) {
                if (socket === webSocket) handleSignal(webSocket, message)
            }
        }

        override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
            webSocket.close(1000, null)
            signalingClosed(webSocket, reason.ifBlank { "信令连接已关闭" })
        }

        override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
            signalingClosed(webSocket, reason.ifBlank { "信令连接已关闭" })
        }

        override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
            signalingClosed(webSocket, "信令连接失败：${t.localizedMessage ?: "网络错误"}")
        }
    }

    @Synchronized
    private fun signalingClosed(webSocket: WebSocket, reason: String) {
        if (socket !== webSocket) return
        socket = null
        resetConnection(reason)
        _lastNotice.value = reason
    }

    private fun handleSignal(webSocket: WebSocket, message: JSONObject) {
        val requestId = message.optString("requestId")
        when (message.optString("type")) {
            "controller.auth.ok", "controller.authed" -> {
                val firstResponse = !_connected.value
                val owner = message.optBoolean("hasOwnerAccess")
                _hasOwnerAccess.value = owner
                _account.value = readAccount(message.optJSONObject("account"))
                _connected.value = true
                _statusText.value = if (owner) "已鉴权 · 自有设备权限" else "已鉴权 · 临时协助权限"
                if (firstResponse) refreshAll()
            }
            "devices.list.result" -> if (_hasOwnerAccess.value) {
                _devices.value = parseDevices(message)
            }
            "devices.trusted_result" -> if (requestId == trustedQueryId) {
                trustedQueryId = null
                trustedDevices = parseDevices(message).associateBy(Device::deviceId)
                publishSavedHosts()
            }
            "session.ready", "session.established" -> establishSession(message)
            "session.rejected" -> if (requestId == sessionRequestId) {
                sessionRequestId = null
                showNotice(message.optString("message", message.optString("code")))
            }
            "trust.granted" -> {
                val active = _session.value
                if (active != null && active.sessionId == message.optString("sessionId")) {
                    message.optJSONObject("trustGrant")?.let { saveTrustGrant(active, it) }
                }
            }
            "session.closed" -> if (_session.value?.sessionId == message.optString("sessionId")) {
                val reason = message.optString("reason", "会话已关闭")
                resetSession(reason)
                showNotice("会话已关闭：$reason")
            }
            "rpc.response" -> settleRpc(webSocket, message)
            "error" -> {
                if (requestId == sessionRequestId) sessionRequestId = null
                if (requestId == trustedQueryId) trustedQueryId = null
                val error = message.optString("message", message.optString("code", "未知错误"))
                val pending = pendingRpcs[requestId]
                if (pending != null && pending.socket === webSocket) {
                    pendingRpcs.remove(requestId)
                    pending.response.completeExceptionally(IOException(error))
                } else {
                    showNotice(error)
                }
            }
        }
    }

    private fun requestSession(type: String, scopes: List<String> = CONTROL_SCOPES, fill: JSONObject.() -> Unit) {
        if (!_connected.value) {
            showNotice("请先连接信令服")
            return
        }
        val requestId = newId()
        val message = frame(type).put("requestId", requestId)
            .put("requestedScopes", JSONArray(scopes)).apply(fill)
        if (sendSignal(message)) {
            sessionRequestId = requestId
            _statusText.value = "正在请求会话…"
        }
    }

    private fun establishSession(message: JSONObject) {
        val sessionId = message.optionalString("sessionId") ?: return
        val current = _session.value
        if (current?.sessionId == sessionId) return
        if (message.optString("requestId") != sessionRequestId) {
            sendClose(sessionId)
            return
        }
        sessionRequestId = null

        val deviceJson = message.optJSONObject("device")
        val device = deviceJson?.let(::parseDevice)
        if (device == null) {
            sendClose(sessionId)
            showNotice("会话缺少设备信息")
            return
        }
        if (current != null) sendClose(current.sessionId)
        resetSession("会话已切换")

        val active = ActiveSession(sessionId, device, message.optJSONArray("grantedScopes").strings(),
            trusted = message.optBoolean("trusted"))
        _session.value = active
        _privacyEnabled.value = deviceJson?.optJSONObject("stream")?.optBoolean("privacyScreenActive") == true
        _statusText.value = "已连接 ${device.name} · 中继"
        message.optJSONObject("trustGrant")?.let { saveTrustGrant(active, it) }
        message.optionalString("directToken")?.let { token ->
            val endpoints = parseEndpoints(message.optJSONArray("directEndpoints"))
            if (endpoints.isNotEmpty()) directJob = scope.launch { tryDirect(sessionId, token, endpoints) }
        }
    }

    private fun saveTrustGrant(active: ActiveSession, grant: JSONObject) {
        if (grant.optString("deviceId") != active.device.deviceId) return
        val trustId = grant.optionalString("trustId") ?: return
        val trustToken = grant.optionalString("trustToken") ?: return
        val device = active.device
        val host = SavedHost(
            device.deviceId,
            grant.optionalString("deviceName") ?: device.name,
            grant.optionalString("hostname") ?: device.hostname,
            trustId, trustToken, grant.optJSONArray("scopes").strings(),
            grant.optLong("grantedAt", System.currentTimeMillis())
        )
        store.upsertSavedHost(host)
        trustedDevices = trustedDevices + (device.deviceId to device)
        publishSavedHosts()
        _session.value = active.copy(trusted = true)
        _lastNotice.value = "已保存 ${host.name} 的信任凭据"
        queryTrustedDevices()
    }

    private fun queryTrustedDevices() {
        val hosts = store.savedHosts
        trustedQueryId = null
        if (hosts.isEmpty()) return
        val requestId = newId()
        val credentials = hosts.map { host ->
            JSONObject().put("deviceId", host.deviceId).put("trustToken", host.trustToken)
        }
        if (sendSignal(frame("devices.query_trusted").put("requestId", requestId)
                .put("credentials", JSONArray(credentials)))) {
            trustedQueryId = requestId
        }
    }

    private fun publishSavedHosts() {
        _savedHosts.value = store.savedHosts.map { host ->
            val live = trustedDevices[host.deviceId]
            host.copy(online = live?.online == true, device = live)
        }
    }

    private fun sendClose(sessionId: String) {
        sendSignal(frame("session.close").put("sessionId", sessionId).put("reason", "controller requested"))
    }

    private fun resetConnection(reason: String) {
        ownerToken = null
        sessionRequestId = null
        trustedQueryId = null
        trustedDevices = emptyMap()
        _connected.value = false
        _hasOwnerAccess.value = false
        _account.value = null
        _devices.value = emptyList()
        _statusText.value = reason
        publishSavedHosts()
        resetSession(reason)
    }

    private fun resetSession(reason: String) {
        directJob?.cancel()
        directJob = null
        val direct = directAttempt
        directAttempt = null
        directSocket = null
        direct?.authenticated?.complete(false)
        direct?.socket?.cancel()
        _session.value = null
        _displays.value = emptyList()
        _privacyEnabled.value = false
        failPendingRpcs(reason)
    }

    private suspend fun rpc(
        method: String,
        params: JSONObject,
        actor: String,
        expectedSessionId: String? = null
    ): Result<JSONObject> {
        currentCoroutineContext().ensureActive()
        val requestId = newId()
        val result = CompletableDeferred<JSONObject>()
        synchronized(this) {
            val active = _session.value
                ?: return Result.failure(IllegalStateException("请先连接设备"))
            if (expectedSessionId != null && active.sessionId != expectedSessionId) {
                return Result.failure(IllegalStateException("会话已切换"))
            }
            val payload = frame("rpc.request").put("requestId", requestId)
                .put("sessionId", active.sessionId).put("method", method).put("params", params)
                .put("actor", actor).toString()
            val destination = sendRpc(payload)
                ?: return Result.failure(IOException("发送远程请求失败"))
            pendingRpcs[requestId] = PendingRpc(active.sessionId, destination, result)
        }

        return try {
            val response = withTimeoutOrNull(RPC_TIMEOUT_MS) { result.await() }
            if (response == null) Result.failure(IOException("远程请求超时：$method"))
            else Result.success(response)
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            Result.failure(failure)
        } finally {
            synchronized(this) { pendingRpcs.remove(requestId) }
        }
    }

    private fun sendRpc(payload: String): WebSocket? {
        val direct = directSocket
        if (direct != null) {
            if (direct.send(payload)) return direct
            directClosed(direct)
            direct.cancel()
        }
        return socket?.takeIf { it.send(payload) }
    }

    private fun settleRpc(webSocket: WebSocket, message: JSONObject) {
        val requestId = message.optString("requestId")
        val pending = pendingRpcs[requestId] ?: return
        if (pending.socket !== webSocket || pending.sessionId != message.optString("sessionId")) return
        pendingRpcs.remove(requestId)
        if (message.optBoolean("ok")) {
            pending.response.complete(message.optJSONObject("result") ?: JSONObject())
        } else {
            val error = message.optJSONObject("error")
            val reason = error?.optionalString("message") ?: error?.optionalString("code") ?: "远程请求失败"
            pending.response.completeExceptionally(IOException(reason))
        }
    }

    private fun failPendingRpcs(reason: String, onSocket: WebSocket? = null) {
        val failed = pendingRpcs.filterValues { onSocket == null || it.socket === onSocket }
        pendingRpcs.keys.removeAll(failed.keys)
        failed.values.forEach { it.response.completeExceptionally(IOException(reason)) }
    }

    private suspend fun tryDirect(sessionId: String, token: String, endpoints: List<Endpoint>) {
        val candidates = endpoints.filter { it.kind in DIRECT_KINDS }
            .sortedWith(compareBy({ DIRECT_KINDS.indexOf(it.kind) }, Endpoint::priority))
        for (endpoint in candidates) {
            currentCoroutineContext().ensureActive()
            val url = directUrl(endpoint) ?: continue
            val startedAt = SystemClock.elapsedRealtime()
            val attempt = synchronized(this) {
                if (_session.value?.sessionId != sessionId) return
                val authenticated = CompletableDeferred<Boolean>()
                val listener = directListener(sessionId, token, authenticated)
                val newSocket = http.newWebSocket(Request.Builder().url(url).build(), listener)
                DirectAttempt(newSocket, authenticated).also { directAttempt = it }
            }
            val accepted = withTimeoutOrNull(DIRECT_TIMEOUT_MS) { attempt.authenticated.await() } == true
            synchronized(this) {
                val active = _session.value
                if (directAttempt === attempt && active?.sessionId == sessionId && accepted) {
                    val transport = when (endpoint.kind) {
                        "ipv6" -> "direct-ipv6"
                        "ipv4_lan" -> "direct-lan"
                        else -> "direct-mesh"
                    }
                    directSocket = attempt.socket
                    _session.value = active.copy(
                        transport = transport,
                        directEndpoint = url.toString().replaceFirst("http://", "ws://"),
                        directRttMs = SystemClock.elapsedRealtime() - startedAt
                    )
                    _statusText.value = "已连接 ${active.device.name} · 直连"
                    return
                }
                if (directAttempt === attempt) directAttempt = null
                attempt.socket.cancel()
            }
        }
    }

    private fun directListener(
        sessionId: String,
        token: String,
        authenticated: CompletableDeferred<Boolean>
    ) = object : WebSocketListener() {
        override fun onOpen(webSocket: WebSocket, response: Response) {
            synchronized(this@NexDeskSignalingClient) {
                if (directAttempt?.socket !== webSocket) return
                val auth = frame("direct.auth").put("sessionId", sessionId)
                    .put("directToken", token).put("controllerId", store.controllerId)
                if (!webSocket.send(auth.toString())) authenticated.complete(false)
            }
        }

        override fun onMessage(webSocket: WebSocket, text: String) {
            val message = parseFrame(text) ?: return
            synchronized(this@NexDeskSignalingClient) {
                if (directAttempt?.socket !== webSocket || message.optString("sessionId") != sessionId) return
                when (message.optString("type")) {
                    "direct.authed" -> authenticated.complete(message.optBoolean("ok"))
                    "rpc.response" -> if (directSocket === webSocket) settleRpc(webSocket, message)
                }
            }
        }

        override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
            webSocket.close(1000, null)
            directClosed(webSocket)
        }

        override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
            directClosed(webSocket)
        }

        override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
            directClosed(webSocket)
        }
    }

    @Synchronized
    private fun directClosed(webSocket: WebSocket) {
        val attempt = directAttempt ?: return
        if (attempt.socket !== webSocket) return
        directAttempt = null
        attempt.authenticated.complete(false)
        if (directSocket !== webSocket) return

        directSocket = null
        _session.value?.let { active ->
            _session.value = active.copy(transport = "relay", directEndpoint = null, directRttMs = null)
            _statusText.value = "已连接 ${active.device.name} · 中继"
        }
        // A command may already have executed on the agent when the direct socket drops.
        failPendingRpcs("直连已断开，后续请求将通过信令中继", webSocket)
    }

    private fun directUrl(endpoint: Endpoint): HttpUrl? = try {
        HttpUrl.Builder().scheme("http").host(endpoint.host.removeSurrounding("[", "]"))
            .port(endpoint.port).addPathSegment("direct").build()
    } catch (_: IllegalArgumentException) {
        null
    }

    private fun sendSignal(message: JSONObject): Boolean {
        if (socket?.send(message.toString()) == true) return true
        showNotice("信令连接不可用")
        return false
    }

    @Synchronized
    private fun reportWol(origin: WebSocket, message: String) {
        if (socket === origin) showNotice(message)
    }

    private fun showNotice(message: String) {
        _statusText.value = message
        _lastNotice.value = message
    }

    private fun parseDevices(message: JSONObject): List<Device> =
        message.optJSONArray("devices").objects().mapNotNull(::parseDevice)

    private fun parseDevice(item: JSONObject): Device? {
        val deviceId = item.optionalString("deviceId") ?: return null
        val hostname = item.optString("hostname")
        val stream = item.optJSONObject("stream")
        return Device(
            deviceId, item.optionalString("name") ?: hostname, hostname, item.optString("platform"),
            item.optBoolean("online"), parseEndpoints(item.optJSONArray("endpoints")),
            item.optJSONArray("macAddresses").strings(), stream?.optInt("maxFps") ?: 0,
            stream?.optBoolean("apolloRunning") == true, stream?.optBoolean("virtualDisplayAvailable") == true,
            stream?.optBoolean("easyTierRunning") == true
        )
    }

    private fun parseEndpoints(array: JSONArray?): List<Endpoint> = array.objects().mapNotNull { item ->
        val kind = item.optionalString("kind") ?: return@mapNotNull null
        val host = item.optionalString("host") ?: return@mapNotNull null
        Endpoint(kind, host, item.optInt("port"), item.optInt("priority"))
    }

    private fun parseFrame(text: String): JSONObject? = try {
        JSONObject(text)
    } catch (_: JSONException) {
        null
    }

    private fun JSONObject.optionalString(key: String): String? =
        (opt(key) as? String)?.takeIf(String::isNotBlank)

    private fun frame(type: String) = JSONObject().put("type", type)

    private fun newId() = UUID.randomUUID().toString()

    private data class PendingRpc(
        val sessionId: String,
        val socket: WebSocket,
        val response: CompletableDeferred<JSONObject>
    )

    private data class DirectAttempt(
        val socket: WebSocket,
        val authenticated: CompletableDeferred<Boolean>
    )

    private companion object {
        const val RPC_TIMEOUT_MS = 12_000L
        const val DIRECT_TIMEOUT_MS = 2_500L
        val DIRECT_KINDS = listOf("ipv6", "ipv4_lan", "easytier")
        val CONTROL_SCOPES = listOf("view_screen", "input_control", "shell_exec", "ai_automation")
    }
}
