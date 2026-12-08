package com.nexdesk.companion

import android.accessibilityservice.AccessibilityService
import com.nexdesk.companion.host.CompactUiFormatter
import com.nexdesk.companion.host.NexDeskAccessibilityService
import com.nexdesk.companion.host.UiElement
import com.nexdesk.companion.host.UiMatcher
import com.nexdesk.companion.host.scaleDisplayCoordinate
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class UiAutomationHelpersTest {
    @Test
    fun matchesTextBySubstringOrExactValueCaseInsensitively() {
        val element = UiElement(text = "允许 NexDesk", description = "Grant access", resourceId = "com.example:id/allow")

        assertTrue(UiMatcher.matches(element, text = "允许"))
        assertTrue(UiMatcher.matches(element, description = "grant", exact = false))
        assertTrue(UiMatcher.matches(element, resourceId = "COM.EXAMPLE:ID/ALLOW", exact = true))
        assertTrue(UiMatcher.matches(element.copy(clickable = true), text = "允许"))
        assertTrue(UiMatcher.matches(element.copy(clickable = false), text = "允许"))
        assertFalse(UiMatcher.matches(element, text = "允许", exact = true))
        assertFalse(UiMatcher.matches(element, text = "deny"))
    }

    @Test
    fun summaryFormattingKeepsSemanticFieldsAndInteractionFlags() {
        val button = UiElement(
            index = 1, text = "允许", resourceId = "btn_allow", controlType = "Button",
            centerX = 540, centerY = 1800, x = 480, y = 1760, width = 120, height = 80,
            clickable = true,
        )
        val label = UiElement(index = 2, text = "说明", controlType = "TextView", centerX = 100, centerY = 200)

        assertEquals("[1] Button \"允许\" id=btn_allow @(540,1800) [clickable]\n[2] TextView \"说明\" @(100,200)",
            CompactUiFormatter.summaryText(listOf(button, label)))
        assertTrue(CompactUiFormatter.elementJson(button).getBoolean("clickable"))
        assertFalse(CompactUiFormatter.elementJson(label).getBoolean("clickable"))
        assertEquals(120, CompactUiFormatter.elementJson(button).getJSONObject("bounds").getInt("width"))
    }

    @Test
    fun preservesHotkeyAndCoordinateCompatibilityAlongsideSemanticActions() {
        assertEquals(AccessibilityService.GLOBAL_ACTION_BACK,
            NexDeskAccessibilityService.mapHotkeyToGlobalAction(listOf("Escape")))
        assertEquals(AccessibilityService.GLOBAL_ACTION_RECENTS,
            NexDeskAccessibilityService.mapHotkeyToGlobalAction(listOf("alt", "tab")))
        assertEquals(1200f, scaleDisplayCoordinate(540.0, 2400, 1080), 0.01f)
        assertEquals(539f, scaleDisplayCoordinate(900.0, 540), 0.01f)
    }
}
