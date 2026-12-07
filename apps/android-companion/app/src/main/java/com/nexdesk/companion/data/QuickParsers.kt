package com.nexdesk.companion.data

import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import java.text.Normalizer
import java.util.Base64
import java.util.Locale
import java.util.UUID

object QuickParsers {
    private const val MESH_PREFIX = "NXM1-"
    private val compactConnect = Regex("([0-9]{9})([0-9]{6})")
    private val assistCode = Regex("(?<![0-9-])(?:[0-9]{9}|[0-9]{3}[ -][0-9]{3}[ -][0-9]{3})(?![0-9-])")
    private val assistPin = Regex("(?<![0-9])[0-9]{6}(?![0-9])")
    private val dashes = Regex("[‐‑‒–—−]")
    private val meshBody = Regex("[A-Za-z0-9_-]+")
    private val meshSeparators = Regex("[/\\s|]+")

    fun parseQuickConnect(raw: String): Pair<String, String>? {
        val text = Normalizer.normalize(raw, Normalizer.Form.NFKC).trim().replace(dashes, "-")
        compactConnect.matchEntire(text)?.let { match ->
            return match.groupValues[1].chunked(3).joinToString("-") to match.groupValues[2]
        }

        val code = assistCode.findAll(text).singleOrNull() ?: return null
        val remaining = text.replaceRange(code.range, " ")
        val pin = assistPin.findAll(remaining).singleOrNull() ?: return null
        return code.value.filter(Char::isDigit).chunked(3).joinToString("-") to pin.value
    }

    fun decodeMeshInvite(raw: String): MeshInvite? {
        val text = raw.trim()
        val prefixAt = text.indexOf(MESH_PREFIX, ignoreCase = true)
        if (prefixAt >= 0) {
            val bodyAt = prefixAt + MESH_PREFIX.length
            val body = meshBody.matchAt(text, bodyAt)?.value ?: return null
            val payload = try {
                JSONObject(Base64.getUrlDecoder().decode(body).toString(Charsets.UTF_8))
            } catch (_: IllegalArgumentException) {
                return null
            } catch (_: JSONException) {
                return null
            }
            val name = (payload.opt("n") as? String)?.takeIf(String::isNotBlank) ?: return null
            val title = (payload.opt("t") as? String)?.takeIf(String::isNotBlank) ?: name
            val secret = payload.opt("s") as? String ?: ""
            return meshInvite(title, name, secret, payload.optJSONArray("p").strings())
        }

        val parts = text.split(meshSeparators).filter(String::isNotEmpty)
        if (parts.size !in 1..2 || parts[0].length < 2) return null
        return meshInvite(parts[0], parts[0], parts.getOrElse(1) { "" }, emptyList())
    }

    fun encodeMeshInvite(invite: MeshInvite): String {
        val peers = invite.peers.filter(String::isNotBlank)
            .distinctBy { it.lowercase(Locale.ROOT) }.take(8)
        val payload = JSONObject()
            .put("t", invite.title)
            .put("n", invite.networkName)
            .put("s", invite.networkSecret)
            .put("p", JSONArray(peers))
        return MESH_PREFIX + Base64.getUrlEncoder().withoutPadding()
            .encodeToString(payload.toString().toByteArray(Charsets.UTF_8))
    }

    private fun meshInvite(title: String, name: String, secret: String, peers: List<String>) =
        MeshInvite(UUID.randomUUID().toString(), title, name, secret, peers, System.currentTimeMillis())
}

internal fun JSONArray?.strings(): List<String> =
    if (this == null) emptyList() else (0 until length()).mapNotNull { opt(it) as? String }
