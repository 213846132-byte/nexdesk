package com.nexdesk.companion.data

import android.content.Context
import android.content.SharedPreferences
import android.os.Build
import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import java.util.UUID

class LocalStore internal constructor(private val prefs: SharedPreferences) {
    constructor(context: Context) : this(
        context.applicationContext.getSharedPreferences("nexdesk_prefs", Context.MODE_PRIVATE)
    )

    var serverUrl: String
        get() = prefs.getString("serverUrl", "").orEmpty()
        set(value) { prefs.edit().putString("serverUrl", value).apply() }

    var ownerToken: String
        get() = prefs.getString("ownerToken", "").orEmpty()
        set(value) { prefs.edit().putString("ownerToken", value).apply() }

    var accountUsername: String
        get() = prefs.getString("accountUsername", "").orEmpty()
        set(value) { prefs.edit().putString("accountUsername", value).apply() }

    var accountDisplayName: String
        get() = prefs.getString("accountDisplayName", "").orEmpty()
        set(value) { prefs.edit().putString("accountDisplayName", value).apply() }

    internal fun saveAccount(serverUrl: String, ownerToken: String, account: AccountInfo?) {
        prefs.edit()
            .putString("serverUrl", serverUrl)
            .putString("ownerToken", ownerToken)
            .putString("accountUsername", account?.username.orEmpty())
            .putString("accountDisplayName", account?.displayName.orEmpty())
            .apply()
    }

    var allowOwnedDirect: Boolean
        get() = prefs.getBoolean("allowOwnedDirect", true)
        set(value) { prefs.edit().putBoolean("allowOwnedDirect", value).apply() }

    var updateMirror: String
        get() = prefs.getString("updateMirror", "").orEmpty()
        set(value) { prefs.edit().putString("updateMirror", value).apply() }

    var controllerLabel: String
        get() = prefs.getString("controllerLabel", null) ?: Build.MODEL ?: "NexDesk Android"
        set(value) { prefs.edit().putString("controllerLabel", value).apply() }

    val controllerId: String = synchronized(storeLock) {
        prefs.getString("controllerId", null) ?: "android:${UUID.randomUUID()}".also {
            prefs.edit().putString("controllerId", it).apply()
        }
    }

    internal fun saveConnection(serverUrl: String, ownerToken: String, controllerLabel: String) {
        prefs.edit()
            .putString("serverUrl", serverUrl)
            .putString("ownerToken", ownerToken)
            .putString("controllerLabel", controllerLabel)
            .apply()
    }

    val savedHosts: List<SavedHost>
        get() = readArray("savedHosts").objects().mapNotNull { item ->
            val deviceId = (item.opt("deviceId") as? String)?.takeIf(String::isNotBlank)
            val trustId = (item.opt("trustId") as? String)?.takeIf(String::isNotBlank)
            val trustToken = (item.opt("trustToken") as? String)?.takeIf(String::isNotBlank)
            if (deviceId == null || trustId == null || trustToken == null) return@mapNotNull null
            SavedHost(
                deviceId, item.optString("name"), item.optString("hostname"), trustId, trustToken,
                item.optJSONArray("scopes").strings(), item.optLong("pinnedAt"),
                signalingServer = (item.opt("signalingServer") as? String)?.takeIf(String::isNotBlank)
            )
        }

    val meshRooms: List<MeshInvite>
        get() = readArray("meshRooms").objects().mapNotNull { item ->
            val id = (item.opt("id") as? String)?.takeIf(String::isNotBlank)
            val name = (item.opt("networkName") as? String)?.takeIf(String::isNotBlank)
            if (id == null || name == null) return@mapNotNull null
            MeshInvite(
                id, item.optString("title", name), name, item.optString("networkSecret"),
                item.optJSONArray("peers").strings(), item.optLong("savedAt")
            )
        }

    fun upsertSavedHost(host: SavedHost): List<SavedHost> = synchronized(storeLock) {
        writeSavedHosts(listOf(host.copy(online = false, device = null)) + savedHosts.filterNot {
            it.deviceId == host.deviceId && (it.signalingServer == null || it.signalingServer == host.signalingServer)
        })
    }

    fun removeSavedHost(deviceId: String, signalingServer: String?): List<SavedHost> = synchronized(storeLock) {
        writeSavedHosts(savedHosts.filterNot {
            it.deviceId == deviceId && (it.signalingServer == null || it.signalingServer == signalingServer)
        })
    }

    fun upsertMeshRoom(room: MeshInvite): List<MeshInvite> = synchronized(storeLock) {
        writeMeshRooms(listOf(room) + meshRooms.filterNot { it.id == room.id })
    }

    fun removeMeshRoom(id: String): List<MeshInvite> = synchronized(storeLock) {
        writeMeshRooms(meshRooms.filterNot { it.id == id })
    }

    private fun readArray(key: String): JSONArray = try {
        JSONArray(prefs.getString(key, "[]"))
    } catch (_: JSONException) {
        JSONArray()
    }

    private fun writeSavedHosts(hosts: List<SavedHost>): List<SavedHost> {
        val json = JSONArray(hosts.map { host ->
            JSONObject()
                .put("deviceId", host.deviceId)
                .put("name", host.name)
                .put("hostname", host.hostname)
                .put("trustId", host.trustId)
                .put("trustToken", host.trustToken)
                .put("scopes", JSONArray(host.scopes))
                .put("pinnedAt", host.pinnedAt)
                .put("signalingServer", host.signalingServer)
        })
        prefs.edit().putString("savedHosts", json.toString()).apply()
        return hosts
    }

    private fun writeMeshRooms(rooms: List<MeshInvite>): List<MeshInvite> {
        val json = JSONArray(rooms.map { room ->
            JSONObject()
                .put("id", room.id)
                .put("title", room.title)
                .put("networkName", room.networkName)
                .put("networkSecret", room.networkSecret)
                .put("peers", JSONArray(room.peers))
                .put("savedAt", room.savedAt)
        })
        prefs.edit().putString("meshRooms", json.toString()).apply()
        return rooms
    }

    private companion object {
        val storeLock = Any()
    }
}

internal fun JSONArray?.objects(): List<JSONObject> =
    if (this == null) emptyList() else (0 until length()).mapNotNull { optJSONObject(it) }
