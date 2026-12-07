package com.nexdesk.companion.data

import android.content.Context
import android.provider.Settings
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import okhttp3.Callback
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import org.json.JSONArray
import org.json.JSONObject
import java.util.UUID
import java.util.concurrent.TimeUnit

/** JSON WebSocket client for the NexDesk packages/protocol wire frames. */
class NexDeskSignalingClient(context: Context) {
    data class Device(
        val deviceId: String, val name: String, val hostname: String, val platform: String,
        val online: Boolean, val endpoints: List<Endpoint>, val macAddresses: List<String>,
        val stream: JSONObject
    )
    data class Endpoint(val kind: String, val host: String, val port: Int, val priority: Int)
    data class Session(val sessionId: String, val device: Device, val directControlUrl: String?, val raw: JSONObject)
    data class RpcResult(val requestId: String, val ok: Boolean, val result: JSONObject?, val error: String?)

    private val appContext = context.applicationContext
    private val clientId = Settings.Secure.getString(appContext.contentResolver, Settings.Secure.ANDROID_ID)
        ?.takeIf { it.isNotBlank() } ?: UUID.randomUUID().toString()
    private val http = OkHttpClient.Builder().pingInterval(25, TimeUnit.SECONDS).build()
    private var socket: WebSocket? = null
    private var ownerToken: String? = null
    private val pendingMethods = mutableMapOf<String, String>()
    private val _connected = MutableStateFlow(false)
    val connected: StateFlow<Boolean> = _connected.asStateFlow()
    private val _devices = MutableStateFlow<List<Device>>(emptyList())
    val devices: StateFlow<List<Device>> = _devices.asStateFlow()
    private val _events = MutableStateFlow("未连接")
    val events: StateFlow<String> = _events.asStateFlow()
    private val _session = MutableStateFlow<Session?>(null)
    val session: StateFlow<Session?> = _session.asStateFlow()
    var onStreamPrepared: ((JSONObject) -> Unit)? = null

    @Synchronized fun connect(serverUrl: String, token: String?, label: String = "NexDesk Android"): Boolean {
        disconnect()
        val normalized = serverUrl.trim()
        if (!(normalized.startsWith("ws://") || normalized.startsWith("wss://"))) {
            _events.value = "信令地址需以 ws:// 或 wss:// 开头"
            return false
        }
        ownerToken = token?.trim()?.takeIf { it.isNotEmpty() }
        val request = Request.Builder().url(normalized).build()
        socket = http.newWebSocket(request, object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                _connected.value = true
                _events.value = "信令已连接，正在鉴权…"
                val auth = JSONObject().put("type", "controller.auth").put("controllerId", "android:$clientId").put("label", label)
                ownerToken?.let { auth.put("ownerToken", it) }
                send(auth)
            }
            override fun onMessage(webSocket: WebSocket, text: String) { handleFrame(text) }
            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                _connected.value = false
                _events.value = "连接失败：${t.message ?: "未知错误"}"
            }
            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                _connected.value = false
                _events.value = "连接已关闭：$reason"
            }
        })
        return true
    }

    @Synchronized fun disconnect() {
        socket?.close(1000, "user disconnect")
        socket = null
        _connected.value = false
        _session.value = null
        pendingMethods.clear()
    }

    fun refreshDevices() = send(JSONObject().put("type", "devices.list").put("requestId", id()))

    fun connectOwned(deviceId: String, scopes: List<String> = listOf("view_screen", "input_control", "shell_exec", "ai_automation")) {
        val requestId = id()
        send(JSONObject().put("type", "session.connect_owned").put("requestId", requestId).put("deviceId", deviceId).put("requestedScopes", JSONArray(scopes)))
    }

    fun connectAssist(code: String, pin: String, scopes: List<String> = listOf("view_screen", "input_control", "shell_exec", "ai_automation")) {
        val requestId = id()
        send(JSONObject().put("type", "session.connect_assist").put("requestId", requestId).put("assistCode", code.trim()).put("pin", pin.trim()).put("requestedScopes", JSONArray(scopes)))
    }

    fun rpc(method: String, params: JSONObject = JSONObject(), actor: String = "android:$clientId") {
        val active = _session.value ?: run { _events.value = "请先连接设备"; return }
        val requestId = id()
        pendingMethods[requestId] = method
        send(JSONObject().put("type", "rpc.request").put("requestId", requestId).put("sessionId", active.sessionId)
            .put("actor", actor).put("method", method).put("params", params))
    }

    fun prepareStream() {
        if (_session.value == null) { _events.value = "请先连接设备"; return }
        rpc("stream.prepare", JSONObject().put("width", 1920).put("height", 1080).put("fps", 144)
            .put("bitrateKbps", 50000).put("chroma444", true).put("useVirtualDisplay", true))
    }

    fun wakeOnLan(deviceId: String, mac: String) {
        val active = _session.value
        if (active?.device?.deviceId == deviceId) {
            rpc("power.wol", JSONObject().put("mac", mac))
            return
        }
        val current = socket ?: run { _events.value = "请先连接信令服"; return }
        val server = current.request().url.toString()
        val parsed = runCatching { android.net.Uri.parse(server) }.getOrNull()
        if (parsed == null) { _events.value = "信令地址无效"; return }
        val scheme = if (parsed.scheme == "wss") "https" else "http"
        val basePath = parsed.path.orEmpty().removeSuffix("/ws").trimEnd('/')
        val apiPath = (basePath + "/api/wol").ifEmpty { "/api/wol" }
        val apiUri = parsed.buildUpon().scheme(scheme).encodedPath(apiPath).clearQuery().fragment(null).build()
        val body = JSONObject().put("deviceId", deviceId).put("mac", mac).toString()
            .toRequestBody("application/json; charset=utf-8".toMediaType())
        val builder = Request.Builder().url(apiUri.toString()).post(body)
        ownerToken?.let { builder.header("Authorization", "Bearer $it") }
        http.newCall(builder.build()).enqueue(object : Callback {
            override fun onFailure(call: okhttp3.Call, e: java.io.IOException) { _events.value = "WOL 请求失败：${e.message ?: "网络错误"}" }
            override fun onResponse(call: okhttp3.Call, response: Response) {
                response.use {
                    val payload = runCatching { JSONObject(it.body?.string().orEmpty()) }.getOrNull()
                    _events.value = if (it.isSuccessful && payload?.optBoolean("ok") == true) "WOL 已通过 ${payload.optString("relayDeviceId")} 中继发送" else "WOL 失败：${payload?.optJSONObject("error")?.optString("message") ?: "HTTP ${it.code}"}"
                }
            }
        })
    }
    fun closeSession() {
        val active = _session.value ?: return
        send(JSONObject().put("type", "session.close").put("sessionId", active.sessionId).put("reason", "controller requested"))
        _session.value = null
    }

    private fun handleFrame(text: String) {
        val frame = try { JSONObject(text) } catch (_: Exception) { _events.value = "收到无法解析的信令帧"; return }
        when (frame.optString("type")) {
            "controller.authed" -> { _events.value = if (frame.optBoolean("hasOwnerAccess")) "已鉴权 · 自有设备权限" else "已鉴权 · 临时协助权限"; if (frame.optBoolean("hasOwnerAccess")) refreshDevices() }
            "devices.list.result" -> {
                val array = frame.optJSONArray("devices") ?: JSONArray()
                _devices.value = (0 until array.length()).mapNotNull { array.optJSONObject(it)?.let(::parseDevice) }
                _events.value = "设备列表已更新 · ${_devices.value.size} 台"
            }
            "session.ready" -> {
                val device = frame.optJSONObject("device")?.let(::parseDevice)
                if (device != null) {
                    _session.value = Session(frame.optString("sessionId"), device, frame.optString("directControlUrl").takeIf { it.isNotBlank() }, frame)
                    _events.value = "已连接 ${device.name} · 权限由目标端授权"
                }
            }
            "session.rejected", "error" -> _events.value = "请求失败：${frame.optString("message", frame.optString("code"))}"
            "rpc.response" -> {
                val method = pendingMethods.remove(frame.optString("requestId"))
                val result = frame.optJSONObject("result")
                if (frame.optBoolean("ok") && result != null && method == "stream.prepare") onStreamPrepared?.invoke(result)
                if (frame.optBoolean("ok") && result != null && method == "screen.capture") _events.value = "屏幕截图已返回（${result.optInt("width")}×${result.optInt("height")}）"
                _events.value = if (frame.optBoolean("ok")) "RPC 完成" else "RPC 失败：${frame.optJSONObject("error")?.optString("message") ?: "未知错误"}"
            }
            "session.closed" -> { _session.value = null; _events.value = "会话已关闭：${frame.optString("reason")}" }
        }
    }

    private fun parseDevice(d: JSONObject): Device {
        val eps = d.optJSONArray("endpoints") ?: JSONArray()
        val macs = d.optJSONArray("macAddresses") ?: JSONArray()
        return Device(d.optString("deviceId"), d.optString("name", d.optString("hostname")), d.optString("hostname"),
            d.optString("platform"), d.optBoolean("online"), (0 until eps.length()).mapNotNull { i -> eps.optJSONObject(i)?.let { Endpoint(it.optString("kind"), it.optString("host"), it.optInt("port"), it.optInt("priority")) } },
            (0 until macs.length()).mapNotNull { macs.optString(it).takeIf(String::isNotBlank) }, d.optJSONObject("stream") ?: JSONObject())
    }

    private fun send(frame: JSONObject) {
        if (socket?.send(frame.toString()) != true) _events.value = "信令尚未连接或发送失败"
    }
    private fun id() = UUID.randomUUID().toString()
}





