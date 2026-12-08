package com.nexdesk.companion.host

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.content.ClipData
import android.content.ClipboardManager
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Path
import android.graphics.Rect
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.ViewConfiguration
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import kotlinx.coroutines.suspendCancellableCoroutine
import org.json.JSONArray
import org.json.JSONObject
import kotlin.coroutines.resume
import kotlin.math.abs
import kotlin.math.max

@Suppress("DEPRECATION")
class NexDeskAccessibilityService : AccessibilityService() {
    companion object {
        @Volatile
        var instance: NexDeskAccessibilityService? = null
            private set

        fun isEnabled(context: Context): Boolean {
            if (instance != null) return true
            val component = ComponentName(context, NexDeskAccessibilityService::class.java)
            val services = Settings.Secure.getString(
                context.contentResolver, Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES,
            )
            return services?.split(':')?.any { ComponentName.unflattenFromString(it) == component } == true
        }

        fun openSettings(context: Context) {
            context.startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
        }

        fun mapHotkeyToGlobalAction(keys: List<String>): Int? =
            when (keys.joinToString("+") { it.trim().lowercase() }) {
                "escape", "esc", "back" -> GLOBAL_ACTION_BACK
                "home", "meta+d" -> GLOBAL_ACTION_HOME
                "alt+tab", "recents" -> GLOBAL_ACTION_RECENTS
                "notifications" -> GLOBAL_ACTION_NOTIFICATIONS
                "meta+l", "lock" -> GLOBAL_ACTION_LOCK_SCREEN
                else -> null
            }
    }

    override fun onServiceConnected() {
        super.onServiceConnected()
        instance = this
        NexDeskHostManager.refreshPermissions(this)
    }

    override fun onUnbind(intent: Intent?): Boolean {
        clearInstance()
        return super.onUnbind(intent)
    }

    override fun onDestroy() {
        clearInstance()
        super.onDestroy()
    }

    private fun clearInstance() {
        if (instance === this) {
            instance = null
            NexDeskHostManager.refreshPermissions(this)
        }
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) = Unit
    override fun onInterrupt() = Unit

    suspend fun tap(x: Float, y: Float, doubleTap: Boolean = false, longPress: Boolean = false): Boolean {
        val duration = if (longPress) ViewConfiguration.getLongPressTimeout().toLong() + 100L else 55L
        val path = Path().apply { moveTo(x, y) }
        val gesture = GestureDescription.Builder()
            .addStroke(GestureDescription.StrokeDescription(path, 0, duration))
        if (doubleTap && !longPress) {
            gesture.addStroke(GestureDescription.StrokeDescription(path, 130L, duration))
        }
        return dispatch(gesture.build())
    }

    suspend fun scroll(x: Float, y: Float, deltaY: Int): Boolean {
        if (deltaY == 0) return true
        val metrics = physicalDisplayMetrics(this)
        val limit = metrics.heightPixels - 1f
        val distance = (abs(deltaY.toFloat()) * metrics.density * 1.75f)
            .coerceIn(minOf(32f, limit * 0.8f), limit * 0.8f)
        val downward = deltaY > 0
        val top = (y - distance / 2).coerceIn(0f, limit - distance)
        val bottom = top + distance
        val path = Path().apply {
            moveTo(x, if (downward) bottom else top)
            lineTo(x, if (downward) top else bottom)
        }
        return dispatch(GestureDescription.Builder()
            .addStroke(GestureDescription.StrokeDescription(path, 0, 260))
            .build())
    }

    private suspend fun dispatch(gesture: GestureDescription): Boolean =
        suspendCancellableCoroutine { result ->
            val sent = dispatchGesture(gesture, object : GestureResultCallback() {
                override fun onCompleted(gestureDescription: GestureDescription?) {
                    if (result.isActive) result.resume(true)
                }

                override fun onCancelled(gestureDescription: GestureDescription?) {
                    if (result.isActive) result.resume(false)
                }
            }, null)
            if (!sent && result.isActive) result.resume(false)
        }

    fun inputText(text: String, pressEnter: Boolean = false): Boolean = withEditableFocus { node ->
        val inserted = text.isEmpty() || insertText(node, text)
        inserted && (!pressEnter || sendEnter(node))
    }

    fun dumpCompactSummary(maxNodes: Int = 120, windowHandle: String? = null): JSONObject {
        val limit = maxNodes.coerceIn(1, 300)
        val root = if (windowHandle == null) rootInActiveWindow else rootForWindow(windowHandle)
        if (root == null) return JSONObject().put("packageName", "").put("windowTitle", "")
            .put("nodeCount", 0).put("elements", JSONArray()).put("summaryText", "")
        val nodes = mutableListOf<AccessibilityNodeInfo>()
        val elements = mutableListOf<UiElement>()
        val seen = mutableSetOf<String>()
        var rootPackage = ""
        fun visit(node: AccessibilityNodeInfo) {
            if (!node.isVisibleToUser || elements.size >= limit) {
                node.recycle()
                return
            }
            nodes += node
            val text = node.text?.toString().orEmpty().takeUnless { node.isPassword }.orEmpty().trim()
            val description = node.contentDescription?.toString().orEmpty()
                .takeUnless { node.isPassword }.orEmpty().trim()
            val rect = Rect().also(node::getBoundsInScreen)
            val meaningful = node.isClickable || node.isEditable || node.isScrollable || node.isCheckable ||
                text.isNotBlank() || description.isNotBlank()
            val type = node.className?.toString().orEmpty().substringAfterLast('.').ifBlank { "View" }
            val resourceId = node.viewIdResourceName.orEmpty()
            if (meaningful && rect.width() > 0 && rect.height() > 0) {
                val signature = listOf(text, description, resourceId, type, rect.left, rect.top, rect.right, rect.bottom).joinToString("|")
                if (seen.add(signature)) {
                    elements += UiElement(
                        index = elements.size + 1, text = text, description = description,
                        resourceId = resourceId, controlType = type,
                        centerX = rect.centerX(), centerY = rect.centerY(), x = rect.left, y = rect.top,
                        width = rect.width(), height = rect.height(), clickable = node.isClickable,
                        editable = node.isEditable, scrollable = node.isScrollable,
                        checked = node.isCheckable && node.isChecked, enabled = node.isEnabled,
                    )
                }
            }
            if (rootPackage.isBlank()) rootPackage = node.packageName?.toString().orEmpty()
            for (i in 0 until node.childCount) {
                if (elements.size >= limit) break
                val child = node.getChild(i) ?: continue
                visit(child)
            }
        }
        val handle = windowHandle ?: root.windowId.toString()
        try {
            visit(root)
            val title = windows.let { all ->
                try { all.firstOrNull { it.id.toString() == handle }?.title?.toString().orEmpty() }
                finally { all.forEach { it.recycle() } }
            }
            val array = JSONArray()
            elements.forEach { array.put(CompactUiFormatter.elementJson(it)) }
            return JSONObject().put("packageName", rootPackage).put("windowTitle", title.ifBlank { rootPackage })
                .put("nodeCount", elements.size).put("elements", array)
                .put("summaryText", CompactUiFormatter.summaryText(elements))
        } finally {
            nodes.asReversed().forEach { runCatching { it.recycle() } }
        }
    }

    suspend fun findAndTapTarget(
        text: String? = null,
        description: String? = null,
        resourceId: String? = null,
        exact: Boolean = false,
        index: Int = 0,
        doubleClick: Boolean = false,
        longPress: Boolean = false,
    ): JSONObject? {
        val match = findVisibleTarget(text, description, resourceId, exact, index) ?: return null
        val (node, element) = match
        try {
            val hasBounds = element.width > 0 && element.height > 0
            var tapped = false
            if (hasBounds) tapped = tap(element.centerX.toFloat(), element.centerY.toFloat(), doubleClick, longPress)
            if (!tapped && !doubleClick && !longPress) {
                tapped = performClickableAction(node)
            }
            if (!tapped) return null
            return CompactUiFormatter.elementJson(element)
        } finally { node.recycle() }
    }

    suspend fun findAndInputTarget(
        text: String,
        targetText: String? = null,
        description: String? = null,
        resourceId: String? = null,
        clear: Boolean = false,
        pressEnter: Boolean = false,
    ): JSONObject? {
        val node = findEditableTarget(targetText, description, resourceId) ?: return null
        try {
            val rect = Rect().also(node::getBoundsInScreen)
            val element = elementFor(node, 1, rect)
            if (!node.isFocused) {
                val focused = node.performAction(AccessibilityNodeInfo.ACTION_FOCUS) ||
                    node.performAction(AccessibilityNodeInfo.ACTION_ACCESSIBILITY_FOCUS)
                if (!focused && rect.width() > 0 && rect.height() > 0) {
                    tap(rect.centerX().toFloat(), rect.centerY().toFloat())
                }
            }
            if (clear && !node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, Bundle().apply {
                    putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, "")
                })) return null
            if (clear) node.refresh()
            if (text.isNotEmpty() && !insertText(node, text)) return null
            if (pressEnter && !sendEnter(node)) return null
            return CompactUiFormatter.elementJson(element)
        } finally { node.recycle() }
    }

    private fun findVisibleTarget(
        text: String?, description: String?, resourceId: String?, exact: Boolean, index: Int,
    ): Pair<AccessibilityNodeInfo, UiElement>? {
        if (index < 0) return null
        val root = rootInActiveWindow ?: return null
        val owned = mutableListOf<AccessibilityNodeInfo>()
        val matches = mutableListOf<Pair<AccessibilityNodeInfo, UiElement>>()
        val seen = mutableSetOf<String>()
        fun visit(node: AccessibilityNodeInfo) {
            if (!node.isVisibleToUser || matches.size > index) {
                node.recycle()
                return
            }
            owned += node
            if (node.isEnabled) {
                val element = elementFor(node, matches.size + 1, Rect().also(node::getBoundsInScreen))
                if (UiMatcher.matches(element, text, description, resourceId, exact)) {
                    val sig = listOf(element.text, element.description, element.resourceId, element.x, element.y).joinToString("|")
                    if (seen.add(sig)) matches += node to element
                }
            }
            for (i in 0 until node.childCount) {
                if (matches.size > index) break
                node.getChild(i)?.let(::visit)
            }
        }
        visit(root)
        val target = matches.getOrNull(index)
        // Keep only selected reference alive; all other acquired nodes are released here.
        owned.filter { it !== target?.first }.asReversed().forEach { runCatching { it.recycle() } }
        return target
    }

    private fun findEditableTarget(targetText: String?, description: String?, resourceId: String?): AccessibilityNodeInfo? {
        fun valid(node: AccessibilityNodeInfo?) = node?.takeIf { it.isVisibleToUser && it.isEnabled && it.isEditable }
        if (targetText.isNullOrBlank() && description.isNullOrBlank() && resourceId.isNullOrBlank()) {
            val focused = findFocus(AccessibilityNodeInfo.FOCUS_INPUT)
            if (focused != null) {
                valid(focused)?.let { return it }
                focused.recycle()
            }
        }
        val root = rootInActiveWindow ?: return null
        var result: AccessibilityNodeInfo? = null
        val owned = mutableListOf<AccessibilityNodeInfo>()
        fun visit(node: AccessibilityNodeInfo) {
            if (!node.isVisibleToUser || result != null) {
                node.recycle()
                return
            }
            owned += node
            if (node.isEnabled && node.isEditable) {
                val element = elementFor(node, 1, Rect().also(node::getBoundsInScreen))
                val noCriteria = targetText.isNullOrBlank() && description.isNullOrBlank() && resourceId.isNullOrBlank()
                if (noCriteria || UiMatcher.matches(element, targetText, description, resourceId)) {
                    result = node
                    return
                }
            }
            for (i in 0 until node.childCount) node.getChild(i)?.let(::visit)
        }
        visit(root)
        owned.filter { it !== result }.asReversed().forEach { runCatching { it.recycle() } }
        return result
    }

    private fun elementFor(node: AccessibilityNodeInfo, index: Int, rect: Rect): UiElement = UiElement(
        index = index,
        text = node.text?.toString().orEmpty().takeUnless { node.isPassword }.orEmpty().trim(),
        description = node.contentDescription?.toString().orEmpty().takeUnless { node.isPassword }.orEmpty().trim(),
        resourceId = node.viewIdResourceName.orEmpty(),
        controlType = node.className?.toString().orEmpty().substringAfterLast('.').ifBlank { "View" },
        centerX = rect.centerX(), centerY = rect.centerY(), x = rect.left, y = rect.top,
        width = max(0, rect.width()), height = max(0, rect.height()), clickable = node.isClickable,
        editable = node.isEditable, scrollable = node.isScrollable,
        checked = node.isCheckable && node.isChecked, enabled = node.isEnabled,
    )

    private fun performClickableAction(node: AccessibilityNodeInfo): Boolean {
        var current: AccessibilityNodeInfo? = AccessibilityNodeInfo.obtain(node)
        try {
            repeat(8) {
                val candidate = current ?: return false
                if (candidate.isClickable && candidate.actionList.any { it.id == AccessibilityNodeInfo.ACTION_CLICK }) {
                    return candidate.performAction(AccessibilityNodeInfo.ACTION_CLICK)
                }
                val parent = candidate.parent
                candidate.recycle()
                current = parent
            }
            return false
        } finally { current?.recycle() }
    }

    companion object {
        fun launchApp(context: Context, packageName: String?, appName: String?): JSONObject {
            val packageManager = context.packageManager
            val launchIntent: Intent
            val resolvedPackage: String
            val resolvedName: String
            if (!packageName.isNullOrBlank()) {
                launchIntent = packageManager.getLaunchIntentForPackage(packageName)
                    ?: throw IllegalArgumentException("No launchable app: $packageName")
                resolvedPackage = packageName
                resolvedName = runCatching { packageManager.getApplicationLabel(packageManager.getApplicationInfo(packageName, 0)).toString() }
                    .getOrDefault(appName.orEmpty())
            } else {
                require(!appName.isNullOrBlank()) { "packageName or appName is required" }
                val query = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
                val activities = if (Build.VERSION.SDK_INT >= 33) {
                    packageManager.queryIntentActivities(query, PackageManager.ResolveInfoFlags.of(PackageManager.MATCH_ALL.toLong()))
                } else {
                    @Suppress("DEPRECATION")
                    packageManager.queryIntentActivities(query, PackageManager.MATCH_ALL)
                }
                val exact = activities.firstOrNull { it.loadLabel(packageManager).toString().equals(appName, true) }
                val match = exact ?: activities.firstOrNull { it.loadLabel(packageManager).toString().contains(appName, true) }
                    ?: throw IllegalArgumentException("No launchable app named: $appName")
                launchIntent = packageManager.getLaunchIntentForPackage(match.activityInfo.packageName)
                    ?: throw IllegalArgumentException("No launch intent for: $appName")
                resolvedPackage = match.activityInfo.packageName
                resolvedName = match.loadLabel(packageManager).toString()
            }
            context.startActivity(launchIntent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_RESET_TASK_IF_NEEDED))
            return JSONObject().put("launched", true).put("packageName", resolvedPackage).put("appName", resolvedName)
        }
    }

    private fun insertText(node: AccessibilityNodeInfo, text: String): Boolean {
        // Preserve surrounding text and the selection just like keyboard input.
        if (!node.isPassword) {
            val existing = if (node.isShowingHintText) "" else node.text?.toString().orEmpty()
            val start = node.textSelectionStart.takeIf { it in 0..existing.length } ?: existing.length
            val end = node.textSelectionEnd.takeIf { it in 0..existing.length } ?: start
            val cursor = minOf(start, end) + text.length
            val replacement = existing.replaceRange(minOf(start, end), maxOf(start, end), text)
            val args = Bundle().apply {
                putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, replacement)
            }
            if (node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)) {
                node.performAction(AccessibilityNodeInfo.ACTION_SET_SELECTION, Bundle().apply {
                    putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_START_INT, cursor)
                    putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_END_INT, cursor)
                })
                return true
            }
        }
        requireNotNull(getSystemService(ClipboardManager::class.java))
            .setPrimaryClip(ClipData.newPlainText("NexDesk", text))
        return node.performAction(AccessibilityNodeInfo.ACTION_PASTE)
    }

    private fun sendEnter(node: AccessibilityNodeInfo): Boolean {
        if (Build.VERSION.SDK_INT >= 30 &&
            node.performAction(AccessibilityNodeInfo.AccessibilityAction.ACTION_IME_ENTER.id)
        ) return true
        return node.isMultiLine && node.refresh() && insertText(node, "\n")
    }

    private inline fun withEditableFocus(action: (AccessibilityNodeInfo) -> Boolean): Boolean {
        val node = findFocus(AccessibilityNodeInfo.FOCUS_INPUT) ?: return false
        return try {
            node.isEditable && action(node)
        } finally {
            node.recycle()
        }
    }

    fun performHotkey(keys: List<String>): Boolean {
        val action = mapHotkeyToGlobalAction(keys)
        if (action != null) {
            return (action != GLOBAL_ACTION_LOCK_SCREEN || Build.VERSION.SDK_INT >= 28) &&
                performGlobalAction(action)
        }
        val editableAction = when (keys.joinToString("+") { it.trim().lowercase() }) {
            "ctrl+c", "control+c" -> AccessibilityNodeInfo.ACTION_COPY
            "ctrl+x", "control+x" -> AccessibilityNodeInfo.ACTION_CUT
            "ctrl+v", "control+v" -> AccessibilityNodeInfo.ACTION_PASTE
            "enter", "return" -> return inputText("", pressEnter = true)
            "backspace", "delete" -> return withEditableFocus { deleteText(it, keys.single().trim().equals("backspace", true)) }
            else -> return false
        }
        return withEditableFocus { it.performAction(editableAction) }
    }

    private fun deleteText(node: AccessibilityNodeInfo, backward: Boolean): Boolean {
        if (node.isPassword) return false
        val text = node.text?.toString().orEmpty()
        val start = node.textSelectionStart
        val end = node.textSelectionEnd
        if (start !in 0..text.length || end !in 0..text.length) return false
        val from = if (start == end && backward && start > 0) text.offsetByCodePoints(start, -1) else minOf(start, end)
        val to = if (start == end && !backward && end < text.length) text.offsetByCodePoints(end, 1) else maxOf(start, end)
        if (from == to) return true
        val args = Bundle().apply {
            putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, text.removeRange(from, to))
        }
        if (!node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)) return false
        node.performAction(AccessibilityNodeInfo.ACTION_SET_SELECTION, Bundle().apply {
            putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_START_INT, from)
            putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_END_INT, from)
        })
        return true
    }

    internal fun isHostWindowFocused(): Boolean {
        val windows = windows
        return try {
            val root = windows.firstOrNull { it.isFocused }?.root
            try { root?.packageName?.toString() == packageName } finally { root?.recycle() }
        } finally {
            windows.forEach { it.recycle() }
        }
    }

    fun dumpWindows(): JSONArray {
        val result = JSONArray()
        for (window in windows) {
            try {
                val rect = Rect().also(window::getBoundsInScreen)
                val root = window.root
                val pkg = try { root?.packageName?.toString().orEmpty() } finally { root?.recycle() }
                val handle = window.id.toString()
                result.put(withBounds(rect)
                    .put("hwnd", handle).put("handle", handle)
                    .put("title", window.title?.toString() ?: pkg)
                    .put("processName", pkg).put("pid", 0)
                    .put("focused", window.isFocused).put("isActive", window.isActive)
                    .put("isMinimized", false))
            } finally {
                window.recycle()
            }
        }
        return result
    }

    fun dumpUiTree(maxDepth: Int = 8): JSONObject = dumpUiTree(maxDepth, null)

    internal fun dumpUiTree(maxDepth: Int, windowHandle: String?): JSONObject {
        val root = if (windowHandle == null) rootInActiveWindow else rootForWindow(windowHandle)
        var remaining = 1_000
        fun serialize(node: AccessibilityNodeInfo, depth: Int, id: String): JSONObject {
            remaining--
            val text = node.text?.toString().orEmpty().takeUnless { node.isPassword }.orEmpty()
            val description = node.contentDescription?.toString().orEmpty().takeUnless { node.isPassword }.orEmpty()
            val className = node.className?.toString().orEmpty()
            val children = JSONArray()
            if (depth < maxDepth.coerceIn(0, 24)) {
                for (index in 0 until node.childCount) {
                    if (remaining <= 0) break
                    val child = node.getChild(index) ?: continue
                    try {
                        children.put(serialize(child, depth + 1, "$id.$index"))
                    } finally {
                        child.recycle()
                    }
                }
            }
            return withBounds(Rect().also(node::getBoundsInScreen))
                .put("id", id).put("name", text.ifEmpty { description })
                .put("text", text).put("contentDescription", description)
                .put("className", className).put("controlType", className.substringAfterLast('.'))
                .put("packageName", node.packageName?.toString().orEmpty())
                .put("automationId", node.viewIdResourceName)
                .put("clickable", node.isClickable).put("editable", node.isEditable)
                .put("isEnabled", node.isEnabled).put("value", text).put("children", children)
        }
        return try {
            JSONObject().put("root", root?.let { serialize(it, 0, it.windowId.toString()) } ?: JSONObject.NULL)
        } finally {
            root?.recycle()
        }
    }

    private fun rootForWindow(handle: String): AccessibilityNodeInfo? {
        val windows = windows
        return try {
            windows.firstOrNull { it.id.toString() == handle }?.root
        } finally {
            windows.forEach { it.recycle() }
        }
    }

    private fun withBounds(rect: Rect): JSONObject {
        fun coordinates() = JSONObject().put("x", rect.left).put("y", rect.top)
            .put("width", rect.width()).put("height", rect.height())
        return coordinates().put("bounds", coordinates())
    }
}
