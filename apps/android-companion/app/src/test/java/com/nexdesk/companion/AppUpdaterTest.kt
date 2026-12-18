package com.nexdesk.companion

import com.nexdesk.companion.data.UpdateParsers
import com.nexdesk.companion.data.UpdateRelease
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class AppUpdaterTest {
    @Test fun defaultRepository() {
        assertEquals("https://api.github.com/repos/sldgtr/nexdesk/releases/latest",
            UpdateParsers.DEFAULT_GITHUB_RELEASE_API)
    }

    private val hash = "0123456789abcdef".repeat(4)
    private val apkUrl = "https://github.com/owner/repo/releases/download/v0.2.2/NexDesk-Android.apk"
    private val manifestUrl = "https://github.com/owner/repo/releases/download/v0.2.2/android-update.json"

    @Test
    fun comparesNumericVersionSegmentsAndIgnoresBuildMetadata() {
        assertEquals(0, UpdateParsers.compareVersions(" V0.2.02+build.4 ", "v0.2.2.0"))
        assertTrue(UpdateParsers.compareVersions("0.10.0", "0.2.99") > 0)
        assertTrue(UpdateParsers.compareVersions("2.0", "2.0.1") < 0)
        assertTrue(UpdateParsers.compareVersions("999999999999999999999.0", "2.0") > 0)
        assertTrue(UpdateParsers.compareVersions("not-a-version", "0.2.2") < 0)
    }

    @Test
    fun comparesPrereleaseIdentifiersUsingSemverPrecedence() {
        val ordered = listOf("alpha", "alpha.1", "alpha.beta", "beta", "beta.2", "beta.11", "rc.1")
            .map { "1.0.0-$it" } + "1.0.0"
        ordered.zipWithNext().forEach { (earlier, later) ->
            assertTrue("$earlier should precede $later", UpdateParsers.compareVersions(earlier, later) < 0)
            assertTrue("$later should follow $earlier", UpdateParsers.compareVersions(later, earlier) > 0)
        }
        assertEquals(0, UpdateParsers.compareVersions("v1.0.0-rc.1+metadata", "1.0.0-rc.1"))
        assertTrue(UpdateParsers.compareVersions("1.0.0-rc.1", "1.0.0-rc.-1") < 0)
    }

    @Test
    fun usesVersionCodeWhenPresentEvenIfVersionNamesDisagree() {
        assertTrue(UpdateParsers.isNewer("0.1.0", 4, "0.2.2", 3))
        assertFalse(UpdateParsers.isNewer("1.0.0", 3, "0.2.2", 3))
        assertFalse(UpdateParsers.isNewer("1.0.0", 2, "0.2.2", 3))
    }

    @Test
    fun fallsBackToVersionNameWhenVersionCodeIsAbsent() {
        assertTrue(UpdateParsers.isNewer("V0.2.10", null, "0.2.2", 3))
        assertTrue(UpdateParsers.isNewer("0.2.2", null, "0.2.2-rc.1", 3))
        assertFalse(UpdateParsers.isNewer("v0.2.2", null, "0.2.2.0", 3))
        assertFalse(UpdateParsers.isNewer("0.2.2-rc.1", null, "0.2.2", 3))
    }

    @Test
    fun readsManifestWithReleaseMetadata() {
        val parsed = UpdateParsers.parseUpdateManifest(
            """
            {
              "versionName": "0.2.2",
              "versionCode": 3,
              "tagName": "android-v0.2.2",
              "apkUrl": "$apkUrl",
              "sha256": "${hash.uppercase()}",
              "sizeBytes": 4294967296,
              "notes": "更新说明\n第二行"
            }
            """.trimIndent()
        )
        assertEquals(UpdateRelease("0.2.2", 3, "android-v0.2.2", apkUrl, hash, 4_294_967_296L, "更新说明\n第二行"), parsed)
    }

    @Test
    fun acceptsDownloadUrlAliasAndAbsentOptionalManifestFields() {
        val parsed = UpdateParsers.parseUpdateManifest(
            """{"versionName":"0.2.2","versionCode":null,"tagName":"v0.2.2","downloadUrl":"$apkUrl"}"""
        )
        assertEquals(UpdateRelease("0.2.2", null, "v0.2.2", apkUrl, null, 0, ""), parsed)
    }

    @Test
    fun rejectsMalformedOrIncompleteManifest() {
        assertNull(UpdateParsers.parseUpdateManifest("invalid JSON"))
        assertNull(UpdateParsers.parseUpdateManifest("""{"tagName":"v0.2.2","apkUrl":"$apkUrl"}"""))
        assertNull(UpdateParsers.parseUpdateManifest("""{"versionName":"0.2.2","tagName":"v0.2.2"}"""))
        assertNull(UpdateParsers.parseUpdateManifest(
            """{"versionName":"0.2.2","tagName":"v0.2.2","apkUrl":"file:///update.apk"}"""
        ))
        assertNull(UpdateParsers.parseUpdateManifest(
            """{"versionName":"0.2.2","tagName":"v0.2.2","apkUrl":"$apkUrl","versionCode":3.5}"""
        ))
        assertNull(UpdateParsers.parseUpdateManifest(
            """{"versionName":"0.2.2","tagName":"v0.2.2","apkUrl":"$apkUrl","sha256":"invalid"}"""
        ))
    }

    @Test
    fun selectsNamedGithubReleaseAssetsAndPreservesNotes() {
        val checksumUrl = "$apkUrl.sha256"
        val parsed = requireNotNull(UpdateParsers.parseGithubRelease(
            """
            {
              "tag_name":"v0.2.2",
              "body":"Release notes",
              "assets":[
                {"name":"desktop.zip","browser_download_url":"https://example.com/desktop.zip","size":900},
                {"name":"android-update.json","browser_download_url":"$manifestUrl","size":500},
                {"name":"NexDesk-Android.apk.sha256","browser_download_url":"$checksumUrl","size":100},
                {"name":"NexDesk-Android.apk","browser_download_url":"$apkUrl","size":12345}
              ]
            }
            """.trimIndent()
        ))
        assertEquals("v0.2.2", parsed.tagName)
        assertEquals("Release notes", parsed.notes)
        assertEquals(apkUrl, parsed.apkUrl)
        assertEquals(12_345L, parsed.sizeBytes)
        assertEquals(manifestUrl, parsed.manifestUrl)
        assertEquals(checksumUrl, parsed.sha256Url)
    }

    @Test
    fun readsLegacyGithubReleaseWithoutSidecarsAndRejectsMissingApk() {
        val parsed = requireNotNull(UpdateParsers.parseGithubRelease(
            """
            {"tag_name":"v0.2.2","body":null,"assets":[{"name":"NexDesk-Android.apk","browser_download_url":"$apkUrl"}]}
            """.trimIndent()
        ))
        assertNull(parsed.manifestUrl)
        assertNull(parsed.sha256Url)
        assertEquals(0L, parsed.sizeBytes)
        assertEquals("", parsed.notes)
        assertNull(UpdateParsers.parseGithubRelease("""{"tag_name":"v0.2.2","assets":[]}"""))
        assertNull(UpdateParsers.parseGithubRelease("[]"))
    }

    @Test
    fun extractsSha256FromTextAndRejectsPartialHexTokens() {
        assertEquals(hash, UpdateParsers.parseSha256Text("${hash.uppercase()}  NexDesk-Android.apk\n"))
        assertEquals(hash, UpdateParsers.parseSha256Text("$hash *NexDesk-Android.apk\r\n"))
        assertEquals(hash, UpdateParsers.parseSha256Text("  $hash  "))
        assertNull(UpdateParsers.parseSha256Text(hash.dropLast(1)))
        assertNull(UpdateParsers.parseSha256Text("${hash}0  NexDesk-Android.apk"))
        assertNull(UpdateParsers.parseSha256Text("NexDesk-Android-$hash.apk"))
    }

    @Test
    fun appliesNormalizedMirrorToGithubDownloadHosts() {
        val prefix = "https://gh-proxy.com"
        val objectUrl = "https://objects.githubusercontent.com/asset"
        assertEquals("$prefix/$apkUrl", UpdateParsers.applyMirrorPrefix(apkUrl, prefix))
        assertEquals("$prefix/$apkUrl", UpdateParsers.applyMirrorPrefix(apkUrl, " $prefix/// "))
        assertEquals("$prefix/$objectUrl", UpdateParsers.applyMirrorPrefix(objectUrl, "$prefix/"))
    }

    @Test
    fun ignoresBlankMirrorsAndCustomManifestUrlsAndLeavesOtherHostsAlone() {
        val prefix = "https://gh-proxy.com/"
        assertEquals(apkUrl, UpdateParsers.applyMirrorPrefix(apkUrl, "  "))
        assertEquals(apkUrl, UpdateParsers.applyMirrorPrefix(apkUrl, manifestUrl))
        assertEquals(apkUrl, UpdateParsers.applyMirrorPrefix(apkUrl, "http://example.com/custom.json?channel=beta"))
        assertEquals(apkUrl, UpdateParsers.applyMirrorPrefix(apkUrl, "https://example.com/manifest?key=android-update.json"))
        val otherUrl = "https://github.com.example.com/NexDesk-Android.apk"
        assertEquals(otherUrl, UpdateParsers.applyMirrorPrefix(otherUrl, prefix))
        assertEquals(UpdateParsers.DEFAULT_GITHUB_RELEASE_API,
            UpdateParsers.applyMirrorPrefix(UpdateParsers.DEFAULT_GITHUB_RELEASE_API, prefix))
    }
}
