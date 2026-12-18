package com.nexdesk.companion.data

import android.content.Context
import android.os.SystemClock
import android.util.Base64
import com.nexdesk.companion.host.NexDeskHostManager
import com.nexdesk.companion.stream.VideoPacket
import kotlinx.coroutines.channels.BufferOverflow
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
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
import okio.ByteString
import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import java.io.IOException
import java.util.UUID
import java.util.concurrent.TimeUnit

/** Controller client for the NexDesk WebSocket protocol. */
class NexDeskSignalingClient internal constructor(
    val store: LocalStore,
    private val http: OkHttpClient,
    private val sockets: WebSocket.Factory = http,
    private val retryDelayMs: Long = 750,
    private val elapsedMs: () -> Long = SystemClock::elapsedRealtime
) {
    constructor(context: Context) : this(
        LocalStore(context), OkHttpClient.Builder().pingInterval(5, TimeUnit.SECONDS)
            .followRedirects(false).followSslRedirects(false).build()
    )
    private val accountHttp = http.newBuilder()
        .followRedirects(false).followSslRedirects(false).callTimeout(10, TimeUnit.SECONDS).build()
    private val accountMutex = Mutex()
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

    // Socket callbacks, session transitions, and the RPC table share this instance's monitor.
    private var socket: WebSocket? = null
    private var ownerToken: String? = null
    private var connection: Connection? = null
    private var networkAvailable = true
    private var reconnectJob: Job? = null
    private var authTimeout: Job? = null
    private var reconnectFailures = 0
    private var sessionRequest: SessionRequest? = null
    private var activeTarget: SessionTarget? = null
    private var resumeTarget: SessionTarget? = null
    private var trustedQueryId: String? = null
    private var trustedDevices: Map<String, Device> = emptyMap()
    private var directJob: Job? = null
    private var directAttempt: DirectAttempt? = null
    private var directSocket: WebSocket? = null
    internal val audio = com.nexdesk.companion.audio.RemoteAudioPlayer(this, scope,
        rpc = { id, method, params -> rpcSuspend(method, params, expectedSessionId = id).getOrThrow() },
        stopRemote = { id, stream ->
            if (_session.value?.sessionId == id) {
                val payload = frame("rpc.request").put("requestId", newId()).put("sessionId", id)
                    .put("method", "audio.stop").put("actor", "human:android")
                    .put("params", JSONObject().put("streamId", stream)).toString()
                if (directSocket?.send(payload) != true) socket?.send(payload)
            }
        })

    private val pendingRpcs = mutableMapOf<String, PendingRpc>()
    internal class VideoFeed(val sessionId: String, val transport: String) {
        val streamId = UUID.randomUUID().toString()
        // Sequence gaps let the decoder detect an evicted reference frame.
        val frames = Channel<VideoPacket>(4, BufferOverflow.DROP_OLDEST)
        var directSequence = 0L
        var receivingOn: WebSocket? = null
        var startedOn: WebSocket? = null
    }
    private var videoFeed: VideoFeed? = null

    internal suspend fun startVideo(feed: VideoFeed, display: Int, width: Int, fps: Int, kbps: Int) {
        val params = videoParams(feed).put("displayIndex", display)
            .put("maxWidth", width).put("fps", fps).put("bitrateKbps", kbps)
        // Use one ordered connection for starts and stops across route changes. Media packets have
        // no stream ID, so direct delivery also waits for an acknowledgement on the media socket.
        val ready = rpc("video.start", params, "human:android", feed.sessionId, feed).getOrThrow()
        check(isVideoReady(feed, ready)) { "主机未启用 H.264" }
        if (feed.transport != "relay") {
            val barrier = rpc("video.keyframe", videoParams(feed), "human:android", feed.sessionId, feed).getOrThrow()
            check(barrier.optBoolean("ok")) { "直连视频未就绪" }
        }
        synchronized(this) {
            check(videoFeed === feed && feed.receivingOn != null) { "视频连接已切换" }
            // Direct already requested an IDR on the receiving socket as its ordering barrier.
            if (feed.transport == "relay") requestVideoKey(feed)
        }
    }

    @Synchronized
    internal fun requestVideoKey(feed: VideoFeed) {
        val destination = feed.receivingOn ?: return
        if (videoFeed !== feed) return
        if (!sendVideoCommand(destination, feed, "video.keyframe")) {
            if (destination === directSocket) {
                directClosed(destination)
                destination.cancel()
            } else signalingClosed(destination, "信令连接不可用")
        }
    }

    @Synchronized
    internal fun stopVideo(feed: VideoFeed) {
        if (videoFeed === feed) closeVideoFeed()
        feed.frames.cancel()
        val origin = feed.startedOn ?: return
        feed.startedOn = null
        if (_session.value?.sessionId == feed.sessionId && socket === origin &&
            !sendVideoCommand(origin, feed, "video.stop")) {
            signalingClosed(origin, "信令连接不可用")
        }
    }

    private fun videoParams(feed: VideoFeed) = JSONObject().put("streamId", feed.streamId)

    private fun sendVideoCommand(destination: WebSocket, feed: VideoFeed, method: String): Boolean =
        destination.send(frame("rpc.request").put("sessionId", feed.sessionId).put("requestId", newId())
            .put("actor", "human:android").put("method", method).put("params", videoParams(feed)).toString())

    private fun closeVideoFeed() {
        videoFeed?.frames?.cancel()
        videoFeed = null
    }

    private fun isVideoReady(feed: VideoFeed, response: JSONObject): Boolean =
        response.optBoolean("ok") && response.optString("streamId") == feed.streamId &&
            response.optString("codec") == "h264"

    private val _connected = MutableStateFlow(false)
    val connected: StateFlow<Boolean> = _connected.asStateFlow()
    private val _hasOwnerAccess = MutableStateFlow(false)
    val hasOwnerAccess: StateFlow<Boolean> = _hasOwnerAccess.asStateFlow()
    private val _account = MutableStateFlow<AccountInfo?>(null)
    val account: StateFlow<AccountInfo?> = _account.asStateFlow()
    private val _devices = MutableStateFlow<List<Device>>(emptyList())
    val devices: StateFlow<List<Device>> = _devices.asStateFlow()
    private val _savedHosts = MutableStateFlow(savedHostsForCurrentServer())
    val savedHosts: StateFlow<List<SavedHost>> = _savedHosts.asStateFlow()
    private val _session = MutableStateFlow<ActiveSession?>(null)
    val session: StateFlow<ActiveSession?> = _session.asStateFlow()
    private val _statusText = MutableStateFlow("未连接")
    val statusText: StateFlow<String> = _statusText.asStateFlow()
    private val _lastNotice = MutableStateFlow<String?>(null)
    val lastNotice: StateFlow<String?> = _lastNotice.asStateFlow()
    private var displayQuery = 0L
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
        connection = Connection(request, authToken, authLabel)
        publishSavedHosts()
        if (networkAvailable) openSignaling()
        else _statusText.value = "等待网络恢复…"
        return true
    }

    @Synchronized
    fun disconnect() {
        connection = null
        resumeTarget = null
        reconnectFailures = 0
        reconnectJob?.cancel()
        reconnectJob = null
        audio.stop()
        releaseInput()
        val previous = socket
        socket = null
        resetConnection("未连接")
        previous?.close(1000, "user disconnect")
    }

    @Synchronized
    internal fun networkChanged(available: Boolean) {
        networkAvailable = available
        restartSignaling(if (available) "网络已切换，正在重连…" else "网络已断开，等待恢复…")
    }

    @Synchronized
    internal fun resumedAfterSleep() {
        if (networkAvailable) restartSignaling("正在恢复信令连接…")
    }

    private fun restartSignaling(status: String) {
        if (connection == null) return
        reconnectJob?.cancel()
        reconnectJob = null
        reconnectFailures = 0
        audio.stop()
        releaseInput()
        val previous = socket
        if (previous != null) rememberSessionForRecovery()
        socket = null
        resetConnection(status)
        previous?.cancel()
        if (networkAvailable) scheduleReconnect()
    }

    private fun openSignaling() {
        val next = connection ?: return
        if (socket != null || !networkAvailable) return
        ownerToken = next.token
        _statusText.value = "正在连接信令…"
        val opened = sockets.newWebSocket(next.request, signalingListener(next.token, next.label))
        socket = opened
        authTimeout = scope.launch {
            delay(8_000)
            synchronized(this@NexDeskSignalingClient) {
                if (socket === opened && !_connected.value) signalingClosed(opened, "信令鉴权超时")
            }
        }
    }

    private fun scheduleReconnect() {
        val target = connection ?: return
        if (!networkAvailable || reconnectJob != null) return
        val wait = retryDelayMs * (1L shl reconnectFailures.coerceAtMost(4))
        reconnectFailures = (reconnectFailures + 1).coerceAtMost(4)
        reconnectJob = scope.launch {
            delay(wait)
            val retry = currentCoroutineContext()[Job]
            synchronized(this@NexDeskSignalingClient) {
                if (connection !== target || reconnectJob !== retry) return@synchronized
                reconnectJob = null
                openSignaling()
            }
        }
    }

    private fun rememberSessionForRecovery() {
        val request = sessionRequest
        // A newer explicit request takes priority over the old desktop.
        if (request != null) resumeTarget = request.target?.takeIf { it.recovering }
        else resumeTarget = activeTarget ?: resumeTarget
        if (_session.value != null && activeTarget == null) {
            _lastNotice.value = "临时协助已断开，请重新发起连接"
        }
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
        requestTarget(SessionTarget(deviceId, CONTROL_SCOPES))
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
        val host = savedHostsForCurrentServer().find { it.deviceId == deviceId }
        if (host == null) {
            showNotice("没有此设备的信任凭据")
            return
        }

        if (host.signalingServer == null) {
            showNotice("旧信任凭据缺少服务器记录，请重新协助并保存设备")
            return
        }
        requestTarget(SessionTarget(host.deviceId, host.scopes, host.trustId))
    }

    @Synchronized
    fun removeSavedHost(deviceId: String) {
        store.removeSavedHost(deviceId, currentServer())
        trustedDevices = trustedDevices - deviceId
        publishSavedHosts()
        if (_connected.value) queryTrustedDevices()
    }

    @Synchronized
    fun closeSession(expectedSessionId: String? = null) {
        val current = _session.value
        if (expectedSessionId != null && current?.sessionId != expectedSessionId) return
        sessionRequest = null
        resumeTarget = null
        if (current == null) return
        resetSession("会话已关闭")
        if (sendClose(current.sessionId)) _statusText.value = "会话已关闭"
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
        actor: String = "human:android",
        expectedSessionId: String? = null
    ): Result<JSONObject> = rpc(method, params, actor, expectedSessionId)

    suspend fun captureScreen(
        displayIndex: Int = 0,
        quality: Int = 68,
        maxWidth: Int = 1280,
        expectedSessionId: String? = null,
        expectedTransport: String? = null
    ): Result<ScreenFrame> {
        val startedAt = elapsedMs()
        val params = JSONObject().put("format", "jpeg").put("displayIndex", displayIndex)
            .put("quality", quality).put("maxWidth", maxWidth)
        return rpc("screen.capture", params, "human:android", expectedSessionId,
            expectedTransport = expectedTransport).mapCatching {
            ScreenFrame(
                displayIndex = it.optInt("displayIndex", displayIndex),
                width = it.getInt("width"),
                height = it.getInt("height"),
                jpegBytes = Base64.decode(it.getString("base64"), Base64.DEFAULT),
                elapsedMs = elapsedMs() - startedAt
            )
        }
    }

    suspend fun queryDisplays(expectedSessionId: String? = null): Result<List<DisplayInfo>> {
        val (active, queryId) = synchronized(this) {
            val current = _session.value ?: return Result.failure(IllegalStateException("请先连接设备"))
            if (expectedSessionId != null && current.sessionId != expectedSessionId) {
                return Result.failure(IllegalStateException("会话已切换"))
            }
            current to ++displayQuery
        }
        return rpc("screen.displays", JSONObject(), "human:android", active.sessionId,
            expectedTransport = active.transport).mapCatching { result ->
            val displayList = result.getJSONArray("displays").objects().map { display ->
                DisplayInfo(
                    display.getInt("index"), display.optString("name"), display.optBoolean("primary"),
                    display.getInt("x"), display.getInt("y"), display.getInt("width"), display.getInt("height"),
                    display.optBoolean("isVirtual")
                )
            }
            synchronized(this) {
                val current = _session.value
                if (queryId == displayQuery && current?.sessionId == active.sessionId &&
                    current.transport == active.transport) {
                    _displays.value = displayList
                }
            }
            displayList
        }
    }

    internal suspend fun probeInput(id: String) = com.nexdesk.companion.input.InputCaps.parse(
        rpcSuspend("input.state", JSONObject().put("events", JSONArray().put(JSONObject().put("kind", "probe"))),
            expectedSessionId = id).getOrNull()
    )

    // All input state is confined to the client monitor. No event payload is retained for replay.
    private data class InputReceipt(val socket: WebSocket, val release: Boolean, val timer: Job)
    private val inputs = mutableMapOf<String, InputReceipt>()
    private val _inputEpoch = MutableStateFlow(0L)
    internal val inputEpoch = _inputEpoch.asStateFlow()
    private var inputActive = false
    private var latestRelease: String? = null
    private var recoveringInput = false
    private var retryInput: Job? = null

    @Synchronized
    internal fun sendInput(id: String, transport: String, events: List<JSONObject>, epoch: Long = inputEpoch.value) {
        val active = _session.value ?: return
        if (active.sessionId != id || active.transport != transport || epoch != inputEpoch.value ||
            recoveringInput || events.isEmpty() || "input_control" !in active.grantedScopes ||
            active.device.platform != "win32") return
        if (inputs.size >= 24) return recoverInput()
        if (events.any { it.optBoolean("down") }) {
            inputActive = true
            latestRelease = null
        }
        queueInput(id, events, events.last().optString("kind") == "release")
    }

    private fun queueInput(id: String, events: List<JSONObject>, release: Boolean) {
        val destination = directSocket ?: socket ?: return
        val token = newId()
        val payload = frame("rpc.request").put("requestId", token).put("sessionId", id)
            .put("method", "input.state").put("actor", "human:android")
            .put("params", JSONObject().put("events", JSONArray(events))).toString()
        if (release) latestRelease = token
        if (!destination.send(payload)) {
            if (destination === directSocket) {
                directClosed(destination)
                destination.cancel()
            } else if (recoveringInput) {
                scheduleInputRetry()
            } else recoverInput()
            return
        }
        inputs[token] = InputReceipt(destination, release, scope.launch {
            delay(4000)
            synchronized(this@NexDeskSignalingClient) { settleInput(destination, token, false) }
        })
    }

    private fun settleInput(source: WebSocket, token: String, ok: Boolean) {
        val receipt = inputs[token] ?: return
        if (receipt.socket !== source) return
        inputs.remove(token)
        receipt.timer.cancel()
        if (!ok) {
            if (recoveringInput) scheduleInputRetry() else recoverInput()
        } else if (receipt.release && token == latestRelease) {
            inputActive = false
            latestRelease = null
            if (recoveringInput) _inputEpoch.value++
            recoveringInput = false
        }
    }

    private fun clearReceipts() {
        retryInput?.cancel()
        retryInput = null
        inputs.values.forEach { it.timer.cancel() }
        inputs.clear()
        latestRelease = null
    }

    private fun recoverInput() {
        clearReceipts()
        _inputEpoch.value++
        recoveringInput = true
        releaseInput()
    }

    private fun scheduleInputRetry() {
        val epoch = inputEpoch.value
        retryInput = scope.launch {
            delay(1000)
            synchronized(this@NexDeskSignalingClient) {
                if (recoveringInput && inputEpoch.value == epoch) releaseInput()
            }
        }
    }

    private fun releaseInput() {
        val active = _session.value ?: return
        if ((inputActive || recoveringInput) && "input_control" in active.grantedScopes)
            queueInput(active.sessionId, listOf(JSONObject().put("kind", "release")), true)
    }

    suspend fun sendClick(
        x: Int, y: Int, button: String = "left", doubleClick: Boolean = false, expectedSessionId: String? = null
    ): Result<Unit> = rpcSuspend("input.click", JSONObject().put("x", x).put("y", y)
        .put("button", button).put("doubleClick", doubleClick), expectedSessionId = expectedSessionId).map { Unit }

    suspend fun sendScroll(deltaY: Int, x: Int? = null, y: Int? = null, expectedSessionId: String? = null): Result<Unit> {
        val params = JSONObject().put("deltaY", deltaY)
        x?.let { params.put("x", it) }
        y?.let { params.put("y", it) }
        return rpcSuspend("input.scroll", params, expectedSessionId = expectedSessionId).map { Unit }
    }

    suspend fun sendType(text: String, pressEnter: Boolean = false, expectedSessionId: String? = null): Result<Unit> =
        rpcSuspend("input.type", JSONObject().put("text", text).put("pressEnter", pressEnter),
            expectedSessionId = expectedSessionId).map { Unit }

    suspend fun sendHotkey(keys: List<String>, expectedSessionId: String? = null): Result<Unit> =
        rpcSuspend("input.hotkey", JSONObject().put("keys", JSONArray(keys)), expectedSessionId = expectedSessionId).map { Unit }

    suspend fun getRemoteClipboard(expectedSessionId: String? = null): Result<String> =
        rpcSuspend("clipboard.get", expectedSessionId = expectedSessionId).mapCatching { it.getString("text") }

    suspend fun setRemoteClipboard(text: String, expectedSessionId: String? = null): Result<Unit> =
        rpcSuspend("clipboard.set", JSONObject().put("text", text), expectedSessionId = expectedSessionId).map { Unit }

    suspend fun togglePrivacy(enabled: Boolean, expectedSessionId: String? = null): Result<Boolean> {
        val active = session.value ?: return Result.failure(IllegalStateException("请先连接设备"))
        if (expectedSessionId != null && active.sessionId != expectedSessionId) {
            return Result.failure(IllegalStateException("会话已切换"))
        }
        val params = JSONObject().put("enabled", enabled)
        return rpc("stream.privacy", params, "human:android", active.sessionId).mapCatching {
            val actual = it.getBoolean("enabled")
            synchronized(this) {
                if (_session.value?.sessionId == active.sessionId) _privacyEnabled.value = actual
            }
            actual
        }
    }

    suspend fun prepareStream(expectedSessionId: String? = null): Result<JSONObject> {
        val params = JSONObject().put("width", 1920).put("height", 1080).put("fps", 144)
            .put("bitrateKbps", 50000).put("chroma444", true).put("useVirtualDisplay", true)
        return rpcSuspend("stream.prepare", params, expectedSessionId = expectedSessionId)
    }

    suspend fun execShell(
        command: String, shell: String = "pwsh", aiActor: Boolean = false, expectedSessionId: String? = null
    ): Result<ShellResult> {
        val params = JSONObject().put("command", command).put("shell", shell)
        val actor = if (aiActor) "ai:android" else "human:android"
        return rpcSuspend("shell.exec", params, actor, expectedSessionId).mapCatching {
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
            if (message.optString("type") == "video.frame") {
                val sessionId = message.optString("sessionId")
                val feed = synchronized(this@NexDeskSignalingClient) {
                    videoFeed?.takeIf { it.sessionId == sessionId && it.receivingOn === webSocket }
                } ?: return
                VideoPacket.relay(message)?.let { feed.frames.trySend(it) }
                return
            }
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
        rememberSessionForRecovery()
        socket = null
        resetConnection(reason)
        webSocket.cancel()
        scheduleReconnect()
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
                authTimeout?.cancel()
                authTimeout = null
                reconnectFailures = 0
                if (firstResponse) {
                    refreshAll()
                    val target = resumeTarget
                    resumeTarget = null
                    if (socket === webSocket && target != null) requestTarget(target.copy(recovering = true))
                    else if (target != null) resumeTarget = target
                }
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
            "session.rejected" -> if (requestId == sessionRequest?.id) {
                sessionRequest = null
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
                if (requestId == sessionRequest?.id) sessionRequest = null
                if (requestId == trustedQueryId) trustedQueryId = null
                val error = message.optString("message", message.optString("code", "未知错误"))
                if (requestId in inputs) return settleInput(webSocket, requestId, false)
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

    private fun requestTarget(target: SessionTarget) {
        if (target.trustId == null) {
            if (!_hasOwnerAccess.value) {
                showNotice("需要自有设备权限")
                return
            }
            requestSession("session.connect_owned", target.scopes, target) { put("deviceId", target.deviceId) }
        } else {
            val host = savedHostsForCurrentServer().find {
                it.deviceId == target.deviceId && it.trustId == target.trustId && it.signalingServer != null
            }
            if (host == null) {
                showNotice("设备信任已变更，请重新连接设备")
                return
            }
            val scopes = target.scopes.intersect(host.scopes.toSet()).toList()
            requestSession("session.connect_trusted", scopes, target) {
                put("deviceId", host.deviceId)
                put("trustToken", host.trustToken)
            }
        }
    }

    private fun requestSession(
        type: String, scopes: List<String> = CONTROL_SCOPES, target: SessionTarget? = null,
        fill: JSONObject.() -> Unit
    ) {
        if (!_connected.value) {
            showNotice("请先连接信令服")
            return
        }
        if (scopes.isEmpty()) {
            showNotice("设备没有可用的授权")
            return
        }
        val requestId = newId()
        val message = frame(type).put("requestId", requestId)
            .put("requestedScopes", JSONArray(scopes)).apply(fill)
        sessionRequest = SessionRequest(requestId, target, scopes)
        if (sendSignal(message)) _statusText.value = "正在请求会话…"
    }

    private fun establishSession(message: JSONObject) {
        val sessionId = message.optionalString("sessionId") ?: return
        val current = _session.value
        if (current?.sessionId == sessionId) return
        val request = sessionRequest
        if (request == null || message.optString("requestId") != request.id) {
            sendClose(sessionId)
            return
        }
        sessionRequest = null

        val deviceJson = message.optJSONObject("device")
        val device = deviceJson?.let(::parseDevice)
        if (device == null || (request.target != null && request.target.deviceId != device.deviceId)) {
            sendClose(sessionId)
            showNotice("会话缺少设备信息")
            return
        }
        val origin = socket
        audio.stop()
        releaseInput()
        if (current != null) sendClose(current.sessionId)
        if (socket !== origin) return
        resetSession("会话已切换")

        val granted = message.optJSONArray("grantedScopes").strings()
        if (!request.scopes.containsAll(granted) || (request.target?.recovering == true && granted.isEmpty())) {
            sendClose(sessionId)
            showNotice("会话返回了不匹配的授权")
            return
        }
        val active = ActiveSession(sessionId, device, granted, trusted = message.optBoolean("trusted"),
            owned = request.target != null && request.target.trustId == null)
        activeTarget = request.target?.copy(scopes = granted, recovering = false)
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
        val server = connection?.request?.url?.toString() ?: return
        val scopes = grant.optJSONArray("scopes").strings().filter { it in active.grantedScopes }
        val host = SavedHost(
            device.deviceId,
            grant.optionalString("deviceName") ?: device.name,
            grant.optionalString("hostname") ?: device.hostname,
            trustId, trustToken, scopes, grant.optLong("grantedAt", System.currentTimeMillis()),
            signalingServer = server
        )
        store.upsertSavedHost(host)
        trustedDevices = trustedDevices + (device.deviceId to device)
        publishSavedHosts()
        _session.value = active.copy(trusted = true)
        _lastNotice.value = "已保存 ${host.name} 的信任凭据"
        queryTrustedDevices()
    }

    private fun queryTrustedDevices() {
        val hosts = savedHostsForCurrentServer().filter { it.signalingServer != null }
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

    private fun currentServer(): String? = connection?.request?.url?.toString()
        ?: runCatching { signalingRequest(store.serverUrl).url.toString() }.getOrNull()

    private fun savedHostsForCurrentServer(): List<SavedHost> {
        val server = currentServer()
        val saved = store.savedHosts
        val current = saved.filter { it.signalingServer == server && server != null }
        val currentIds = current.mapTo(mutableSetOf(), SavedHost::deviceId)
        return current + saved.filter { it.signalingServer == null && it.deviceId !in currentIds }
    }

    private fun publishSavedHosts() {
        _savedHosts.value = savedHostsForCurrentServer().map { host ->
            val live = trustedDevices[host.deviceId]
            host.copy(online = live?.online == true, device = live)
        }
    }

    private fun sendClose(sessionId: String): Boolean =
        sendSignal(frame("session.close").put("sessionId", sessionId).put("reason", "controller requested"))

    private fun resetConnection(reason: String) {
        ownerToken = null
        authTimeout?.cancel()
        authTimeout = null
        sessionRequest = null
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
        audio.stop()
        releaseInput()
        clearReceipts()
        _inputEpoch.value++
        recoveringInput = false
        inputActive = false
        closeVideoFeed()
        directJob?.cancel()
        directJob = null
        val direct = directAttempt
        directAttempt = null
        directSocket = null
        direct?.authenticated?.complete(false)
        direct?.socket?.close(1000, "session ended")
        _session.value = null
        activeTarget = null
        _displays.value = emptyList()
        _privacyEnabled.value = false
        failPendingRpcs(reason)
    }

    private suspend fun rpc(
        method: String,
        params: JSONObject,
        actor: String,
        expectedSessionId: String? = null,
        feed: VideoFeed? = null,
        expectedTransport: String? = null
    ): Result<JSONObject> {
        val caller = currentCoroutineContext()
        val requestId = newId()
        val result = CompletableDeferred<JSONObject>()
        synchronized(this) {
            caller.ensureActive()
            val active = _session.value
                ?: return Result.failure(IllegalStateException("请先连接设备"))
            if ((expectedSessionId != null && active.sessionId != expectedSessionId) ||
                (expectedTransport != null && active.transport != expectedTransport)) {
                return Result.failure(IllegalStateException("会话已切换"))
            }
            val required = RPC_SCOPES[method]
            if (required != null && required !in active.grantedScopes) {
                return Result.failure(IllegalStateException("当前会话未获 $required 权限"))
            }
            if (feed != null && (active.transport != feed.transport ||
                    (method != "video.start" && videoFeed !== feed))) {
                return Result.failure(IllegalStateException("视频连接已切换"))
            }
            val payload = frame("rpc.request").put("requestId", requestId)
                .put("sessionId", active.sessionId).put("method", method).put("params", params)
                .put("actor", actor).toString()
            val destination = when {
                feed == null -> sendRpc(payload)
                method == "video.start" -> {
                    closeVideoFeed()
                    videoFeed = feed
                    sendSignaling(payload)?.also { feed.startedOn = it }
                }
                else -> directSocket?.takeIf { direct ->
                    if (direct.send(payload)) true else {
                        directClosed(direct)
                        direct.cancel()
                        false
                    }
                }
            } ?: return Result.failure(IOException("发送远程请求失败"))
            val videoFence = feed?.takeIf { method == "video.keyframe" || it.transport == "relay" }
            pendingRpcs[requestId] = PendingRpc(active.sessionId, destination, result, videoFence, method)
        }

        return try {
            val response = withTimeoutOrNull(RPC_TIMEOUT_MS) { result.await() }
            if (response == null) Result.failure(IOException("远程请求超时：$method"))
            else {
                val current = _session.value
                if ((expectedSessionId != null && current?.sessionId != expectedSessionId) ||
                    (expectedTransport != null && current?.transport != expectedTransport)) {
                    Result.failure(IOException("会话已切换"))
                } else Result.success(response)
            }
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
        return sendSignaling(payload)
    }

    private fun sendSignaling(payload: String): WebSocket? {
        val current = socket ?: return null
        if (current.send(payload)) return current
        signalingClosed(current, "信令连接不可用")
        return null
    }

    private fun settleRpc(webSocket: WebSocket, message: JSONObject) {
        val requestId = message.optString("requestId")
        if (requestId in inputs && message.optString("sessionId") == _session.value?.sessionId) {
            settleInput(webSocket, requestId, message.opt("ok") == true &&
                message.optJSONObject("result")?.opt("ok") == true)
            return
        }
        val pending = pendingRpcs[requestId] ?: return
        if (pending.socket !== webSocket || pending.sessionId != message.optString("sessionId")) return
        pendingRpcs.remove(requestId)
        if (message.optBoolean("ok")) {
            val response = message.optJSONObject("result") ?: JSONObject()
            val feed = pending.videoFence
            if (feed != null && videoFeed === feed &&
                (if (pending.method == "video.start") isVideoReady(feed, response) else response.optBoolean("ok"))) {
                feed.receivingOn = webSocket
            }
            pending.response.complete(response)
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
            val startedAt = elapsedMs()
            val attempt = synchronized(this) {
                if (_session.value?.sessionId != sessionId) return
                val authenticated = CompletableDeferred<Boolean>()
                val listener = directListener(sessionId, token, authenticated)
                val newSocket = sockets.newWebSocket(Request.Builder().url(url).build(), listener)
                DirectAttempt(newSocket, authenticated).also { directAttempt = it }
            }
            val accepted = withTimeoutOrNull(DIRECT_TIMEOUT_MS) { attempt.authenticated.await() } == true
            val needRelayFence = accepted && synchronized(this) {
                val active = _session.value
                if (directAttempt === attempt && active?.sessionId == sessionId &&
                    (inputActive || inputs.isNotEmpty() || recoveringInput)) {
                    recoveringInput = true
                    _inputEpoch.value++
                    true
                } else false
            }
            // Fence all in-flight relay inputs before upgrading to direct so a late relay release
            // can never arrive after new key/button presses on the direct socket.
            val relayFenced = if (needRelayFence) {
                withTimeoutOrNull(1500L) {
                    rpcSuspend(
                        "input.state",
                        JSONObject().put("events", JSONArray().put(JSONObject().put("kind", "release"))),
                        expectedSessionId = sessionId
                    ).getOrNull()?.optBoolean("ok") == true
                } == true
            } else false
            synchronized(this) {
                val active = _session.value
                if (directAttempt === attempt && active?.sessionId == sessionId && accepted) {
                    val transport = when (endpoint.kind) {
                        "ipv6" -> "direct-ipv6"
                        "ipv4_lan" -> "direct-lan"
                        else -> "direct-mesh"
                    }
                    closeVideoFeed()
                    directSocket = attempt.socket
                    if (needRelayFence) {
                        clearReceipts()
                        if (relayFenced) {
                            inputActive = false
                            recoveringInput = false
                            _inputEpoch.value++
                        } else {
                            recoverInput()
                        }
                    } else if (inputActive || inputs.isNotEmpty() || recoveringInput) {
                        recoverInput()
                    }
                    _session.value = active.copy(
                        transport = transport,
                        directEndpoint = url.toString().replaceFirst("http://", "ws://"),
                        directRttMs = elapsedMs() - startedAt
                    )
                    _statusText.value = "已连接 ${active.device.name} · 直连"
                    return
                }
                if (directAttempt === attempt) directAttempt = null
                attempt.socket.cancel()
                if (needRelayFence && _session.value?.sessionId == sessionId) {
                    clearReceipts()
                    if (relayFenced) {
                        inputActive = false
                        recoveringInput = false
                        _inputEpoch.value++
                    } else {
                        recoverInput()
                    }
                }
            }
        }
    }

    private fun directListener(
        sessionId: String,
        token: String,
        authenticated: CompletableDeferred<Boolean>
    ) = object : WebSocketListener() {
        override fun onMessage(webSocket: WebSocket, bytes: ByteString) {
            synchronized(this@NexDeskSignalingClient) {
                val feed = videoFeed ?: return
                if (feed.receivingOn !== webSocket || webSocket !== directSocket ||
                    feed.sessionId != sessionId || bytes.size > 8 * 1024 * 1024 + 17) return
                VideoPacket.direct(bytes.toByteArray(), feed.directSequence++)?.let { feed.frames.trySend(it) }
            }
        }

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
                    "error" -> settleInput(webSocket, message.optString("requestId"), false)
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

        closeVideoFeed()
        directSocket = null
        audio.stop()
        if (inputActive || inputs.isNotEmpty() || recoveringInput) recoverInput()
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
        return sendSignaling(message.toString()) != null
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

    private data class Connection(val request: Request, val token: String?, val label: String)

    private data class SessionTarget(
        val deviceId: String, val scopes: List<String>, val trustId: String? = null, val recovering: Boolean = false
    )

    private data class SessionRequest(val id: String, val target: SessionTarget?, val scopes: List<String>)

    private data class PendingRpc(
        val sessionId: String,
        val socket: WebSocket,
        val response: CompletableDeferred<JSONObject>,
        val videoFence: VideoFeed?,
        val method: String
    )

    private data class DirectAttempt(
        val socket: WebSocket,
        val authenticated: CompletableDeferred<Boolean>
    )

    private companion object {
        const val RPC_TIMEOUT_MS = 12_000L
        const val DIRECT_TIMEOUT_MS = 2_500L
        val DIRECT_KINDS = listOf("ipv6", "ipv4_lan", "easytier")
        val RPC_SCOPES = mapOf(
            "audio.status" to "view_screen", "audio.start" to "view_screen",
            "audio.read" to "view_screen", "audio.stop" to "view_screen",
            "video.start" to "view_screen", "video.keyframe" to "view_screen",
            "screen.capture" to "view_screen", "screen.displays" to "view_screen",
            "sys.info" to "view_screen", "stream.prepare" to "view_screen",
            "input.click" to "input_control", "input.scroll" to "input_control", "input.type" to "input_control",
            "input.state" to "input_control", "input.hotkey" to "input_control", "stream.privacy" to "input_control",
            "clipboard.get" to "input_control", "clipboard.set" to "input_control",
            "shell.exec" to "shell_exec", "power.wol" to "shell_exec"
        )
        val CONTROL_SCOPES = listOf("view_screen", "input_control", "shell_exec", "ai_automation")
    }
}
