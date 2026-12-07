package com.nexdesk.companion

import com.nexdesk.companion.data.MeshInvite
import com.nexdesk.companion.data.QuickParsers
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class QuickParsersTest {
    @Test
    fun parsesFormattedAndPastedQuickConnectCodes() {
        val expected = "482-910-374" to "123456"
        listOf(
            "482-910-374 123456",
            "482910374/123456",
            "482910374 / 123456",
            "NexDesk 识别码：482-910-374 验证码：123456",
            "482910374123456"
        ).forEach { raw -> assertEquals(raw, expected, QuickParsers.parseQuickConnect(raw)) }
    }

    @Test
    fun rejectsInvalidOrAmbiguousQuickConnectCodes() {
        listOf(
            "",
            "just a note",
            "482-910-374",
            "482-910-374 12345",
            "482-910-374 1234567",
            "4829103741234567",
            "482-910-374 123456 654321",
            "482910374 123456 111222333"
        ).forEach { raw -> assertNull(raw, QuickParsers.parseQuickConnect(raw)) }
    }

    @Test
    fun roundTripsMeshInviteWithChineseTitleAndIpv6Peer() {
        val invite = MeshInvite(
            "local-id", "周末联机房", "nxm-friends", "secret",
            listOf("tcp://[2001:db8::10]:11010", "udp://192.0.2.8:11010"), 0L
        )
        val encoded = QuickParsers.encodeMeshInvite(invite)
        assertTrue(encoded.matches(Regex("NXM1-[A-Za-z0-9_-]+")))

        val decoded = QuickParsers.decodeMeshInvite("NexDesk 邀请码：$encoded")!!
        assertEquals(invite.title, decoded.title)
        assertEquals(invite.networkName, decoded.networkName)
        assertEquals(invite.networkSecret, decoded.networkSecret)
        assertEquals(invite.peers, decoded.peers)
    }

    @Test
    fun decodesDesktopMeshPayload() {
        val code = "NXM1-eyJ0IjoiXHU4MDU0XHU2NzNBXHU2MjNGIiwibiI6Im54bS1wZWVyIiwicyI6InNlY3JldCIsInAiOlsidGNwOi8vWzIwMDE6ZGI4OjoxXToxMTAxMCJdfQ"
        val invite = QuickParsers.decodeMeshInvite(code)!!
        assertEquals("联机房", invite.title)
        assertEquals("nxm-peer", invite.networkName)
        assertEquals("secret", invite.networkSecret)
        assertEquals(listOf("tcp://[2001:db8::1]:11010"), invite.peers)
    }

    @Test
    fun parsesManualMeshInviteAndRejectsBrokenCode() {
        listOf("room/secret", " room secret ").forEach { raw ->
            val invite = QuickParsers.decodeMeshInvite(raw)
            assertNotNull(invite)
            assertEquals("room", invite?.networkName)
            assertEquals("secret", invite?.networkSecret)
            assertTrue(invite?.peers.orEmpty().isEmpty())
        }
        assertNull(QuickParsers.decodeMeshInvite("NXM1-invalid!"))
        assertNull(QuickParsers.decodeMeshInvite("NXM1-e30"))
    }
}
