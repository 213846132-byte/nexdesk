package com.nexdesk.companion.data

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.SystemClock
import android.provider.Settings
import androidx.core.content.FileProvider
import com.nexdesk.companion.BuildConfig
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.ResponseBody
import org.json.JSONException
import org.json.JSONObject
import java.io.File
import java.io.IOException
import java.nio.file.Files
import java.nio.file.StandardCopyOption
import java.security.MessageDigest

enum class InstallOutcome { LAUNCHED, NEEDS_PERMISSION, FAILED }

data class UpdateRelease(
    val versionName: String,
    val versionCode: Int?,
    val tagName: String,
    val downloadUrl: String,
    val sha256: String?,
    val sizeBytes: Long,
    val notes: String,
)

sealed interface UpdateState {
    data object Idle : UpdateState
    data object Checking : UpdateState
    data class UpToDate(val currentVersion: String) : UpdateState
    data class Available(val release: UpdateRelease) : UpdateState
    data class Downloading(val release: UpdateRelease, val bytesRead: Long, val totalBytes: Long) : UpdateState
    data class Verifying(val release: UpdateRelease) : UpdateState
    data class ReadyToInstall(val release: UpdateRelease, val apkFile: File) : UpdateState
    data class Error(val message: String) : UpdateState
}

data class GithubReleaseParsed(
    val tagName: String,
    val notes: String,
    val apkUrl: String,
    val sizeBytes: Long,
    val manifestUrl: String?,
    val sha256Url: String?,
)

object UpdateParsers {
    const val DEFAULT_GITHUB_RELEASE_API = "https://api.github.com/repos/213846132-byte/nexdesk/releases/latest"

    private val versionPattern = Regex(
        """[vV]?([0-9]+(?:\.[0-9]+)*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?"""
    )
    private val checksumPattern = Regex("""(?m)^[ \t]*\\?([a-fA-F0-9]{64})(?=\s|$)""")

    fun compareVersions(a: String, b: String): Int {
        val left = versionPattern.matchEntire(a.trim())
        val right = versionPattern.matchEntire(b.trim())
        if (left == null || right == null) {
            return compareValues(left != null, right != null)
        }

        val leftCore = left.groupValues[1].split('.')
        val rightCore = right.groupValues[1].split('.')
        for (index in 0 until maxOf(leftCore.size, rightCore.size)) {
            val comparison = leftCore.getOrElse(index) { "0" }.toBigInteger()
                .compareTo(rightCore.getOrElse(index) { "0" }.toBigInteger())
            if (comparison != 0) return comparison
        }

        val leftPre = left.groups[2]?.value?.split('.')
        val rightPre = right.groups[2]?.value?.split('.')
        if (leftPre == null || rightPre == null) {
            return compareValues(leftPre == null, rightPre == null)
        }
        for ((leftPart, rightPart) in leftPre.zip(rightPre)) {
            val leftNumber = leftPart.takeIf { it.all { char -> char in '0'..'9' } }?.toBigInteger()
            val rightNumber = rightPart.takeIf { it.all { char -> char in '0'..'9' } }?.toBigInteger()
            val comparison = when {
                leftNumber != null && rightNumber != null -> leftNumber.compareTo(rightNumber)
                leftNumber != null -> -1
                rightNumber != null -> 1
                else -> leftPart.compareTo(rightPart)
            }
            if (comparison != 0) return comparison
        }
        return leftPre.size.compareTo(rightPre.size)
    }

    fun isNewer(
        remoteVersionName: String,
        remoteVersionCode: Int?,
        currentVersionName: String,
        currentVersionCode: Int,
    ): Boolean = if (remoteVersionCode != null) {
        remoteVersionCode > currentVersionCode
    } else {
        compareVersions(remoteVersionName, currentVersionName) > 0
    }

    fun parseUpdateManifest(json: String): UpdateRelease? {
        val manifest = parseObject(json) ?: return null
        val versionName = manifest.text("versionName") ?: return null
        val tagName = manifest.text("tagName") ?: return null
        val downloadUrl = manifest.text("apkUrl") ?: manifest.text("downloadUrl") ?: return null
        if (downloadUrl.toHttpUrlOrNull() == null) return null

        val versionCode = if (manifest.isNull("versionCode")) {
            null
        } else {
            manifest.opt("versionCode")?.toString()?.toIntOrNull() ?: return null
        }
        val sha256 = manifest.text("sha256")?.let { hash ->
            parseSha256Text(hash) ?: return null
        }

        return UpdateRelease(
            versionName = versionName,
            versionCode = versionCode,
            tagName = tagName,
            downloadUrl = downloadUrl,
            sha256 = sha256,
            sizeBytes = manifest.optLong("sizeBytes").coerceAtLeast(0),
            notes = (manifest.opt("notes") as? String).orEmpty(),
        )
    }

    fun parseGithubRelease(json: String): GithubReleaseParsed? {
        val release = parseObject(json) ?: return null
        val tagName = release.text("tag_name") ?: return null
        val assets = release.optJSONArray("assets").objects().associateBy { it.optString("name") }
        val apk = assets["NexDesk-Android.apk"] ?: return null
        val apkUrl = apk.text("browser_download_url") ?: return null
        if (apkUrl.toHttpUrlOrNull() == null) return null

        return GithubReleaseParsed(
            tagName = tagName,
            notes = (release.opt("body") as? String).orEmpty(),
            apkUrl = apkUrl,
            sizeBytes = apk.optLong("size").coerceAtLeast(0),
            manifestUrl = assets["android-update.json"]?.text("browser_download_url"),
            sha256Url = assets["NexDesk-Android.apk.sha256"]?.text("browser_download_url"),
        )
    }

    fun parseSha256Text(raw: String): String? = checksumPattern.find(raw)?.groupValues?.get(1)?.lowercase()

    fun applyMirrorPrefix(url: String, mirrorInput: String): String {
        val mirror = mirrorInput.trim()
        if (mirror.isEmpty() || mirror.endsWith(".json", ignoreCase = true) || isManifestUrl(mirror)) {
            return url
        }
        return if (url.startsWith("https://github.com/") || url.startsWith("https://objects.githubusercontent.com/")) {
            "${mirror.trimEnd('/')}/$url"
        } else {
            url
        }
    }

    internal fun isManifestUrl(input: String): Boolean =
        (input.startsWith("https://", ignoreCase = true) || input.startsWith("http://", ignoreCase = true)) &&
            (input.substringBefore('?').substringBefore('#').endsWith(".json", ignoreCase = true) ||
                input.contains("android-update.json", ignoreCase = true))

    private fun JSONObject.text(key: String): String? =
        (opt(key) as? String)?.trim()?.takeIf(String::isNotEmpty)

    private fun parseObject(json: String): JSONObject? = try {
        JSONObject(json)
    } catch (_: JSONException) {
        null
    }
}

class AppUpdater(context: Context, private val store: LocalStore) {
    private val appContext = context.applicationContext
    private val http = OkHttpClient()
    private val operationLock = Mutex()
    private val _state = MutableStateFlow<UpdateState>(UpdateState.Idle)
    val state: StateFlow<UpdateState> = _state.asStateFlow()
    val currentVersionName: String = BuildConfig.VERSION_NAME
    val currentVersionCode: Int = BuildConfig.VERSION_CODE

    suspend fun checkForUpdates(silent: Boolean = false) = withContext(Dispatchers.IO) {
        operationLock.withLock {
            val previousState = _state.value
            if (!silent) _state.value = UpdateState.Checking

            try {
                val mirror = store.updateMirror.trim()
                val release = if (UpdateParsers.isManifestUrl(mirror)) {
                    readManifest(mirror)
                } else {
                    readGithubRelease(mirror)
                }
                currentCoroutineContext().ensureActive()
                if (UpdateParsers.isNewer(release.versionName, release.versionCode, currentVersionName, currentVersionCode)) {
                    _state.value = UpdateState.Available(release)
                } else if (!silent) {
                    _state.value = UpdateState.UpToDate(currentVersionName)
                }
            } catch (cancelled: CancellationException) {
                if (!silent) _state.value = previousState
                throw cancelled
            } catch (_: Exception) {
                val coroutine = currentCoroutineContext()
                if (!coroutine.isActive) {
                    if (!silent) _state.value = previousState
                    coroutine.ensureActive()
                }
                if (!silent) _state.value = UpdateState.Error("检查更新失败，请检查网络或更新源")
            }
        }
    }

    suspend fun downloadUpdate(release: UpdateRelease) = withContext(Dispatchers.IO) {
        operationLock.withLock {
            val ready = _state.value as? UpdateState.ReadyToInstall
            if (ready?.release == release && ready.apkFile.isFile) return@withLock

            var temporaryFile: File? = null
            try {
                _state.value = UpdateState.Downloading(release, 0, release.sizeBytes)
                val updates = File(appContext.cacheDir, "updates")
                updates.mkdirs()
                val staleBefore = System.currentTimeMillis() - 24 * 60 * 60 * 1000L
                updates.listFiles()?.forEach { file ->
                    if (file.isFile && file.extension in setOf("apk", "tmp") && file.lastModified() < staleBefore) {
                        file.delete()
                    }
                }

                val target = File.createTempFile("nexdesk-", ".tmp", updates)
                temporaryFile = target
                val actualHash = downloadApk(release, target)

                _state.value = UpdateState.Verifying(release)
                val expectedHash = release.sha256?.trim().orEmpty()
                if (expectedHash.isNotEmpty() && !expectedHash.equals(actualHash, ignoreCase = true)) {
                    _state.value = UpdateState.Error("安装包校验失败")
                    return@withLock
                }

                currentCoroutineContext().ensureActive()
                val version = release.versionName.replace(Regex("[^A-Za-z0-9._-]"), "_").take(100)
                val finalFile = File(updates, "NexDesk-Android-$version.apk")
                Files.move(target.toPath(), finalFile.toPath(), StandardCopyOption.ATOMIC_MOVE)
                _state.value = UpdateState.ReadyToInstall(release, finalFile)
            } catch (cancelled: CancellationException) {
                _state.value = UpdateState.Available(release)
                throw cancelled
            } catch (_: Exception) {
                val coroutine = currentCoroutineContext()
                if (!coroutine.isActive) {
                    _state.value = UpdateState.Available(release)
                    coroutine.ensureActive()
                }
                _state.value = UpdateState.Error("下载安装包失败，请重试")
            } finally {
                temporaryFile?.delete()
            }
        }
    }

    fun installApk(context: Context, apkFile: File): InstallOutcome {
        if (!apkFile.isFile) {
            _state.value = UpdateState.Error("安装包已丢失，请重新下载")
            return InstallOutcome.FAILED
        }

        return try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && !context.packageManager.canRequestPackageInstalls()) {
                val intent = Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:${context.packageName}"))
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                context.startActivity(intent)
                InstallOutcome.NEEDS_PERMISSION
            } else {
                val uri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", apkFile)
                val intent = Intent(Intent.ACTION_VIEW)
                    .setDataAndType(uri, "application/vnd.android.package-archive")
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_GRANT_READ_URI_PERMISSION)
                context.startActivity(intent)
                InstallOutcome.LAUNCHED
            }
        } catch (_: Exception) {
            _state.value = UpdateState.Error("无法打开系统安装器")
            InstallOutcome.FAILED
        }
    }

    fun clearError() {
        val current = _state.value
        if (current is UpdateState.Error) _state.compareAndSet(current, UpdateState.Idle)
    }

    private fun readManifest(url: String): UpdateRelease =
        UpdateParsers.parseUpdateManifest(readText(url)) ?: throw IOException("Invalid update manifest")

    private fun readGithubRelease(mirror: String): UpdateRelease {
        val github = UpdateParsers.parseGithubRelease(
            readText(UpdateParsers.DEFAULT_GITHUB_RELEASE_API, accept = "application/vnd.github+json")
        ) ?: throw IOException("Invalid GitHub release")

        val release = if (github.manifestUrl != null) {
            readManifest(UpdateParsers.applyMirrorPrefix(github.manifestUrl, mirror))
        } else {
            val checksum = github.sha256Url?.let { url ->
                UpdateParsers.parseSha256Text(readText(UpdateParsers.applyMirrorPrefix(url, mirror)))
                    ?: throw IOException("Invalid APK checksum")
            }
            UpdateRelease(
                versionName = github.tagName.removePrefix("v").removePrefix("V"),
                versionCode = null,
                tagName = github.tagName,
                downloadUrl = github.apkUrl,
                sha256 = checksum,
                sizeBytes = github.sizeBytes,
                notes = github.notes,
            )
        }
        return release.copy(downloadUrl = UpdateParsers.applyMirrorPrefix(release.downloadUrl, mirror))
    }

    private fun readText(url: String, accept: String? = null): String =
        readResponse(url, accept) { it.string() }

    private suspend fun downloadApk(release: UpdateRelease, target: File): String {
        val coroutineContext = currentCoroutineContext()
        val digest = MessageDigest.getInstance("SHA-256")
        readResponse(release.downloadUrl) { body ->
            val totalBytes = release.sizeBytes.takeIf { it > 0 } ?: body.contentLength()
            var bytesRead = 0L
            var lastProgress = SystemClock.elapsedRealtime()
            _state.value = UpdateState.Downloading(release, bytesRead, totalBytes)

            val input = body.byteStream()
            target.outputStream().use { output ->
                val buffer = ByteArray(16 * 1024)
                while (true) {
                    coroutineContext.ensureActive()
                    val count = input.read(buffer)
                    if (count < 0) break
                    output.write(buffer, 0, count)
                    digest.update(buffer, 0, count)
                    bytesRead += count
                    val now = SystemClock.elapsedRealtime()
                    if (now - lastProgress >= 120) {
                        _state.value = UpdateState.Downloading(release, bytesRead, totalBytes)
                        lastProgress = now
                    }
                }
            }
            if (bytesRead == 0L || (totalBytes > 0 && bytesRead != totalBytes)) {
                throw IOException("Incomplete APK")
            }
            coroutineContext.ensureActive()
            _state.value = UpdateState.Downloading(release, bytesRead, totalBytes)
        }
        return digest.digest().joinToString("") { "%02x".format(it) }
    }

    private fun <T> readResponse(url: String, accept: String? = null, read: (ResponseBody) -> T): T {
        val request = Request.Builder().url(url).header("User-Agent", "NexDesk-Android").apply {
            if (accept != null) header("Accept", accept)
        }.build()
        return http.newCall(request).execute().use { response ->
            if (!response.isSuccessful) throw IOException("HTTP ${response.code}")
            read(response.body ?: throw IOException("Empty HTTP response body"))
        }
    }
}
