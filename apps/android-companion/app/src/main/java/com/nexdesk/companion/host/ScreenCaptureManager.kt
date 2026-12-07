package com.nexdesk.companion.host

import android.content.Context
import android.graphics.Bitmap
import android.graphics.PixelFormat
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.Image
import android.media.ImageReader
import android.media.projection.MediaProjection
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.util.DisplayMetrics
import android.util.Size
import android.view.Display
import kotlinx.coroutines.suspendCancellableCoroutine
import java.io.ByteArrayOutputStream
import java.nio.ByteBuffer
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException
import kotlin.math.roundToInt

data class CapturedFrame(val width: Int, val height: Int, val jpegBytes: ByteArray)

internal data class PngFrame(val width: Int, val height: Int, val bytes: ByteArray)

internal class ScreenCaptureManager(
    private val context: Context,
    private val projection: MediaProjection,
    private val onStopped: () -> Unit,
) {
    private val displays = requireNotNull(context.getSystemService(DisplayManager::class.java))
    private val thread = HandlerThread("nexdesk-screen-capture").apply { start() }
    private val handler = Handler(thread.looper)
    private val closed = AtomicBoolean()
    private var virtualDisplay: VirtualDisplay? = null
    private var reader: ImageReader? = null
    private var bitmap: Bitmap? = null
    private var packedPixels: ByteBuffer? = null
    private var latestImage: Image? = null

    @Volatile
    var captureSize: Size? = null
        private set

    private val projectionCallback = object : MediaProjection.Callback() {
        override fun onStop() {
            if (!closed.get()) {
                close()
                onStopped()
            }
        }

        override fun onCapturedContentResize(width: Int, height: Int) {
            resize(width, height)
        }
    }

    private val displayListener = object : DisplayManager.DisplayListener {
        override fun onDisplayAdded(displayId: Int) = Unit
        override fun onDisplayRemoved(displayId: Int) = Unit

        override fun onDisplayChanged(displayId: Int) {
            if (displayId == Display.DEFAULT_DISPLAY && Build.VERSION.SDK_INT < 34) {
                val metrics = physicalDisplayMetrics(context)
                resize(metrics.widthPixels, metrics.heightPixels)
            }
        }
    }

    suspend fun start() = onCaptureThread {
        val metrics = physicalDisplayMetrics(context)
        projection.registerCallback(projectionCallback, handler)
        val source = newReader(metrics.widthPixels, metrics.heightPixels)
        reader = source
        virtualDisplay = requireNotNull(projection.createVirtualDisplay(
            "NexDesk",
            source.width,
            source.height,
            metrics.densityDpi,
            DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR,
            source.surface,
            null,
            handler,
        ))
        if (Build.VERSION.SDK_INT < 34) captureSize = Size(source.width, source.height)
        displays.registerDisplayListener(displayListener, handler)
    }

    suspend fun capture(maxWidth: Int, quality: Int): CapturedFrame? = onCaptureThread {
        encode(maxWidth, quality, Bitmap.CompressFormat.JPEG, ::CapturedFrame)
    }

    suspend fun capturePng(maxWidth: Int): PngFrame? = onCaptureThread {
        encode(maxWidth, 100, Bitmap.CompressFormat.PNG, ::PngFrame)
    }

    private fun newReader(width: Int, height: Int): ImageReader =
        ImageReader.newInstance(width, height, PixelFormat.RGBA_8888, 2).apply {
            setOnImageAvailableListener({ source ->
                if (source === reader && !closed.get()) {
                    source.acquireLatestImage()?.let { next ->
                        latestImage?.close()
                        latestImage = next
                    }
                }
            }, handler)
        }

    private fun resize(width: Int, height: Int) {
        val display = virtualDisplay ?: return
        if (closed.get() || width <= 0 || height <= 0 || captureSize == Size(width, height)) return
        if (reader?.width == width && reader?.height == height) {
            captureSize = Size(width, height)
            return
        }
        val replacement = newReader(width, height)
        try {
            display.resize(width, height, physicalDisplayMetrics(context).densityDpi)
            display.surface = replacement.surface
        } catch (_: RuntimeException) {
            replacement.close()
            close()
            onStopped()
            return
        }
        latestImage?.close()
        latestImage = null
        reader?.close()
        reader = replacement
        captureSize = Size(width, height)
        bitmap?.recycle()
        bitmap = null
        packedPixels = null
    }

    private fun copyPixels(image: Image) {
        val plane = image.planes[0]
        val source = plane.buffer
        val width = image.width
        val height = image.height
        val rowBytes = width * 4
        val target = bitmap ?: Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
            .also { bitmap = it }
        if (plane.rowStride == rowBytes) {
            target.copyPixelsFromBuffer(source)
            return
        }

        // The last row can lack padding. Copy only the pixel bytes from every row.
        val packed = packedPixels ?: ByteBuffer.allocateDirect(rowBytes * height)
            .also { packedPixels = it }
        val start = source.position()
        val limit = source.limit()
        packed.clear()
        repeat(height) { row ->
            val offset = start + row * plane.rowStride
            source.limit(limit)
            source.position(offset)
            source.limit(offset + rowBytes)
            packed.put(source)
        }
        packed.flip()
        target.copyPixelsFromBuffer(packed)
    }

    private fun <T> encode(
        maxWidth: Int,
        quality: Int,
        format: Bitmap.CompressFormat,
        result: (Int, Int, ByteArray) -> T,
    ): T? {
        val queued = latestImage
        val newest = reader?.acquireLatestImage()
        latestImage = null
        if (newest != null) queued?.close()
        (newest ?: queued)?.use(::copyPixels)
        val original = bitmap ?: return null
        val width = minOf(original.width, maxWidth)
        val height = (original.height * (width.toDouble() / original.width)).roundToInt().coerceAtLeast(1)
        val output = if (width == original.width) original
            else Bitmap.createScaledBitmap(original, width, height, true)
        return try {
            val bytes = ByteArrayOutputStream()
            check(output.compress(format, quality, bytes)) { "屏幕画面编码失败" }
            result(output.width, output.height, bytes.toByteArray())
        } finally {
            if (output !== original) output.recycle()
        }
    }

    private suspend fun <T> onCaptureThread(block: () -> T): T = suspendCancellableCoroutine { result ->
        if (!handler.post {
                if (!result.isActive) return@post
                try {
                    check(!closed.get()) { "屏幕共享已停止" }
                    result.resume(block())
                } catch (error: Exception) {
                    result.resumeWithException(error)
                }
            }
        ) {
            result.resumeWithException(IllegalStateException("屏幕共享已停止"))
        }
    }

    fun close() {
        if (!closed.compareAndSet(false, true)) return
        handler.post {
            displays.unregisterDisplayListener(displayListener)
            projection.unregisterCallback(projectionCallback)
            virtualDisplay?.release()
            latestImage?.close()
            latestImage = null
            reader?.close()
            bitmap?.recycle()
            captureSize = null
            virtualDisplay = null
            reader = null
            bitmap = null
            packedPixels = null
            projection.stop()
            thread.quitSafely()
        }
    }
}

@Suppress("DEPRECATION")
internal fun physicalDisplayMetrics(context: Context): DisplayMetrics {
    val manager = requireNotNull(context.getSystemService(DisplayManager::class.java))
    val display = requireNotNull(manager.getDisplay(Display.DEFAULT_DISPLAY))
    return DisplayMetrics().also(display::getRealMetrics)
}
