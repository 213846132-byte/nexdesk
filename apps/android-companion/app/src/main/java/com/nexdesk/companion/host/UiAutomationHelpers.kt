package com.nexdesk.companion.host

import org.json.JSONObject

internal data class UiElement(
    val index: Int = 0,
    val text: String = "",
    val description: String = "",
    val resourceId: String = "",
    val controlType: String = "View",
    val centerX: Int = 0,
    val centerY: Int = 0,
    val x: Int = 0,
    val y: Int = 0,
    val width: Int = 0,
    val height: Int = 0,
    val clickable: Boolean = false,
    val editable: Boolean = false,
    val scrollable: Boolean = false,
    val checked: Boolean = false,
    val enabled: Boolean = true,
)

internal object UiMatcher {
    fun matches(
        element: UiElement,
        text: String? = null,
        description: String? = null,
        resourceId: String? = null,
        exact: Boolean = false,
        packageName: String? = null,
        elementPackageName: String? = null,
    ): Boolean {
        val criteria = listOfNotNull(text, description, resourceId).filter(String::isNotBlank)
        val hasCriteria = criteria.isNotEmpty() || !packageName.isNullOrBlank()
        if (!hasCriteria) return false
        val fieldsMatch = criteria.any { query ->
            fieldMatches(element.text, query, exact) ||
                fieldMatches(element.description, query, exact) ||
                fieldMatches(element.resourceId, query, exact)
        }
        val packageMatches = !packageName.isNullOrBlank() &&
            fieldMatches(elementPackageName.orEmpty(), packageName, exact)
        return fieldsMatch || packageMatches
    }

    private fun fieldMatches(value: String, query: String, exact: Boolean): Boolean =
        if (exact) value.equals(query, ignoreCase = true)
        else value.contains(query, ignoreCase = true)
}

internal object CompactUiFormatter {
    fun elementJson(element: UiElement): JSONObject = JSONObject()
        .put("index", element.index)
        .put("text", element.text)
        .put("description", element.description)
        .put("resourceId", element.resourceId)
        .put("controlType", element.controlType)
        .put("centerX", element.centerX)
        .put("centerY", element.centerY)
        .put("bounds", JSONObject().put("x", element.x).put("y", element.y)
            .put("width", element.width).put("height", element.height))
        .put("clickable", element.clickable)
        .put("editable", element.editable)
        .put("scrollable", element.scrollable)
        .put("checked", element.checked)

    fun summaryLine(element: UiElement): String = buildString {
        append("[").append(element.index).append("] ").append(element.controlType)
        val label = element.text.ifBlank { element.description }
        if (label.isNotBlank()) append(" ").append(JSONObject.quote(label))
        if (element.resourceId.isNotBlank()) append(" id=").append(element.resourceId)
        append(" @(").append(element.centerX).append(',').append(element.centerY).append(')')
        val flags = buildList {
            if (element.clickable) add("clickable")
            if (element.editable) add("editable")
            if (element.scrollable) add("scrollable")
            if (element.checked) add("checked")
        }
        if (flags.isNotEmpty()) append(" [").append(flags.joinToString(", ")).append(']')
    }

    fun summaryText(elements: List<UiElement>): String = elements.joinToString("\n", transform = ::summaryLine)
}

