package com.nexdesk.companion

import android.accessibilityservice.AccessibilityService
import com.nexdesk.companion.host.HostAssistInvite
import com.nexdesk.companion.host.HostDevice
import com.nexdesk.companion.host.HostProtocol
import com.nexdesk.companion.host.HostRpcError
import com.nexdesk.companion.host.NexDeskAccessibilityService
import com.nexdesk.companion.host.TrustedController
import com.nexdesk.companion.host.scaleDisplayCoordinate
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class HostProtocolTest {
    private val device = HostDevice("android-host:example", "Pixel", "Pixel 9", "arm64-v8a", "15")

    @Test
    fun pingRequiresViewPermissionAndRepliesWithOnlyOk() {
        assertEquals("view_screen", HostProtocol.authorize("net.ping", "human:desktop", listOf("view_screen")))
        val result = HostProtocol.ping()
        assertEquals(setOf("ok"), result.keySet())
        assertEquals(true, result.get("ok"))
        val error = org.junit.Assert.assertThrows(HostRpcError::class.java) {
            HostProtocol.authorize("net.ping", "human:desktop", listOf("input_control"))
        }
        assertEquals("forbidden", error.code)
    }

    @Test
    fun registersAsAnAndroidAssistAgentWhenOwnedModeIsDisabled() {
        val identity = "a".repeat(64)
        val frame = HostProtocol.registration(device, "owner", identity, listOf("trust_1"), "123456", ownedMode = false)
        assertEquals(
            setOf("type", "deviceId", "name", "hostname", "platform", "arch", "osVersion",
                "mode", "endpoints", "stream", "allowAssistCode", "assistPin", "trustIdentity", "trustedIds"),
            frame.keySet(),
        )
        assertEquals("agent.register", frame.getString("type"))
        assertEquals(device.id, frame.getString("deviceId"))
        assertEquals(device.name, frame.getString("name"))
        assertEquals(device.hostname, frame.getString("hostname"))
        assertEquals(device.arch, frame.getString("arch"))
        assertEquals(device.osVersion, frame.getString("osVersion"))
        assertEquals("android", frame.getString("platform"))
        assertEquals("assist", frame.getString("mode"))
        assertFalse(frame.has("ownerToken"))
        assertTrue(frame.getBoolean("allowAssistCode"))
        assertEquals("123456", frame.getString("assistPin"))
        assertEquals(identity, frame.getString("trustIdentity"))
        assertEquals("trust_1", frame.getJSONArray("trustedIds").getString(0))
        assertEquals(0, frame.getJSONArray("endpoints").length())
        assertFalse(HostProtocol.registration(device, null, identity, emptyList(), "123456").has("ownerToken"))

        val stream = frame.getJSONObject("stream")
        assertEquals(30, stream.getInt("maxFps"))
        assertFalse(stream.getBoolean("supports444"))
        assertFalse(stream.getBoolean("virtualDisplay"))
        assertFalse(stream.getBoolean("virtualDisplayAvailable"))
        assertFalse(stream.getBoolean("apolloRunning"))
        assertFalse(stream.getBoolean("easyTierRunning"))
    }

    @Test
    fun registersAsOwnedAndRetainsAssistCodeAndPin() {
        val identity = "b".repeat(64)
        val frame = HostProtocol.registration(device, "owner", identity, emptyList(), "654321", ownedMode = true)

        assertEquals("owned", frame.getString("mode"))
        assertEquals("owner", frame.getString("ownerToken"))
        assertTrue(frame.getBoolean("allowAssistCode"))
        assertEquals("654321", frame.getString("assistPin"))
        assertEquals(identity, frame.getString("trustIdentity"))

        val withoutOwner = HostProtocol.registration(device, null, identity, emptyList(), "654321", ownedMode = true)
        assertEquals("assist", withoutOwner.getString("mode"))
        assertFalse(withoutOwner.has("ownerToken"))
        assertTrue(withoutOwner.getBoolean("allowAssistCode"))
    }

    @Test
    fun mapsControllerHotkeysToAndroidGlobalActions() {
        val cases = mapOf(
            listOf("Escape") to AccessibilityService.GLOBAL_ACTION_BACK,
            listOf("back") to AccessibilityService.GLOBAL_ACTION_BACK,
            listOf("home") to AccessibilityService.GLOBAL_ACTION_HOME,
            listOf("meta", "d") to AccessibilityService.GLOBAL_ACTION_HOME,
            listOf("ALT", "Tab") to AccessibilityService.GLOBAL_ACTION_RECENTS,
            listOf("recents") to AccessibilityService.GLOBAL_ACTION_RECENTS,
            listOf("notifications") to AccessibilityService.GLOBAL_ACTION_NOTIFICATIONS,
            listOf("meta", "l") to AccessibilityService.GLOBAL_ACTION_LOCK_SCREEN,
            listOf("lock") to AccessibilityService.GLOBAL_ACTION_LOCK_SCREEN,
        )
        cases.forEach { (keys, action) ->
            assertEquals(keys.toString(), action, NexDeskAccessibilityService.mapHotkeyToGlobalAction(keys))
        }
        assertNull(NexDeskAccessibilityService.mapHotkeyToGlobalAction(listOf("ctrl", "d")))
    }

    @Test
    fun verifiesTrustOnlyForTheMatchingControllerAndPreviouslyGrantedScopes() {
        val token = HostProtocol.newToken()
        val trusted = TrustedController("trust_1", "controller_1", "Desktop", token, listOf("view_screen", "input_control"), 42L)
        val entries = listOf(trusted)
        assertTrue(Regex("[a-f0-9]{64}").matches(token))
        assertEquals(
            listOf("view_screen"),
            HostProtocol.verifyTrust(entries, "controller_1", token, listOf("view_screen", "ai_automation", "shell_exec")),
        )
        assertEquals(emptyList<String>(), HostProtocol.verifyTrust(entries, "controller_1", token, listOf("file_transfer")))
        assertNull(HostProtocol.verifyTrust(entries, "other", token, listOf("view_screen")))
        assertNull(HostProtocol.verifyTrust(entries, "controller_1", if (token[0] == 'a') "b" + token.drop(1) else "a" + token.drop(1), listOf("view_screen")))
        assertNull(HostProtocol.verifyTrust(emptyList(), "controller_1", token, listOf("view_screen")))

        val grant = HostProtocol.trustGrant(device, trusted)
        assertEquals(setOf("trustId", "trustToken", "deviceId", "deviceName", "hostname", "scopes", "grantedAt"), grant.keySet())
        assertEquals(token, grant.getString("trustToken"))
        assertEquals(device.id, grant.getString("deviceId"))
        assertEquals(42L, grant.getLong("grantedAt"))
    }

    @Test
    fun mapsCachedDesktopCoordinatesAfterTheHostRotates() {
        assertEquals(1200f, scaleDisplayCoordinate(540.0, 2400, 1080), 0.01f)
        assertEquals(540f, scaleDisplayCoordinate(1200.0, 1080, 2400), 0.01f)
        assertEquals(539f, scaleDisplayCoordinate(539.0, 1080), 0.01f)
        assertEquals(1079f, scaleDisplayCoordinate(2400.0, 1080, 2400), 0.01f)
    }

    @Test
    fun usesSixDigitPinsAndReadsFormattedInvitesForThisDevice() {
        repeat(100) { assertTrue(Regex("[0-9]{6}").matches(HostProtocol.newPin())) }
        val json = JSONObject()
            .put("assistCode", "123-456-789")
            .put("pin", "012345")
            .put("expiresAt", 42_000L)
            .put("deviceId", device.id)
        assertEquals(HostAssistInvite("123-456-789", "012345", 42_000L), HostProtocol.readInvite(json, device.id))
        assertNull(HostProtocol.readInvite(json, "another-device"))
        assertNull(HostProtocol.readInvite(JSONObject(json.toString()).put("assistCode", "123456789"), device.id))
        assertNull(HostProtocol.readInvite(JSONObject(json.toString()).put("pin", "12345"), device.id))
        assertNull(HostProtocol.readInvite(JSONObject(json.toString()).put("expiresAt", 0L), device.id))
    }
}
