package com.clipsync.app

import android.content.AttributionSource
import android.net.Uri
import android.os.Bundle
import com.clipsync.app.clipboard.AdbDaemonStatus
import com.clipsync.app.clipboard.PrivilegedContentProviderClient
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream

class PrivilegedContentProviderClientTest {

    @Suppress("unused")
    private interface FakeProviderSignatures {
        fun getType(attr: AttributionSource, uri: Uri): String?
        fun getType(uri: Uri): String?
        fun call(attr: AttributionSource, authority: String, method: String, arg: String?, extras: Bundle): Bundle?
        fun call(callingPkg: String, attributionTag: String?, authority: String, method: String, arg: String?, extras: Bundle): Bundle?
        fun call(callingPkg: String, authority: String, method: String, arg: String?, extras: Bundle): Bundle?
    }

    @Test
    fun resolveUserIdAndAuthorityHandlesPlainAndEmbeddedUserIds() {
        assertEquals(0 to "com.miui.gallery.open", PrivilegedContentProviderClient.resolveUserIdAndAuthority("com.miui.gallery.open"))
        assertEquals(0 to "com.miui.gallery.open", PrivilegedContentProviderClient.resolveUserIdAndAuthority("0@com.miui.gallery.open"))
        assertEquals(999 to "com.miui.gallery.open", PrivilegedContentProviderClient.resolveUserIdAndAuthority("999@com.miui.gallery.open"))
        assertEquals(0 to "notnum@authority", PrivilegedContentProviderClient.resolveUserIdAndAuthority("notnum@authority"))
        assertNull(PrivilegedContentProviderClient.resolveUserIdAndAuthority(""))
        assertNull(PrivilegedContentProviderClient.resolveUserIdAndAuthority(null))
    }

    @Test
    fun readStreamBoundedEnforcesLimitAndRejectsEmpty() {
        val sample = byteArrayOf(1, 2, 3, 4, 5)
        val ok = PrivilegedContentProviderClient.readStreamBounded(ByteArrayInputStream(sample), maxBytes = 5)
        assertTrue(ok is PrivilegedContentProviderClient.ReadResult.Success)
        assertArrayEquals(sample, (ok as PrivilegedContentProviderClient.ReadResult.Success).bytes)

        val tooLarge = PrivilegedContentProviderClient.readStreamBounded(ByteArrayInputStream(sample), maxBytes = 4)
        assertTrue(tooLarge is PrivilegedContentProviderClient.ReadResult.TooLarge)

        val empty = PrivilegedContentProviderClient.readStreamBounded(ByteArrayInputStream(ByteArray(0)), maxBytes = 1024)
        assertTrue(empty is PrivilegedContentProviderClient.ReadResult.Failed)
    }

    @Test
    fun detectImageMimeFromMagicIdentifiesPngJpegWebp() {
        val png = byteArrayOf(0x89.toByte(), 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00)
        val jpeg = byteArrayOf(0xFF.toByte(), 0xD8.toByte(), 0xFF.toByte(), 0xE0.toByte())
        val webp = "RIFF1234WEBP".toByteArray(Charsets.US_ASCII)
        val unknown = "hello world".toByteArray(Charsets.US_ASCII)

        assertEquals("image/png", PrivilegedContentProviderClient.detectImageMimeFromMagic(png))
        assertEquals("image/jpeg", PrivilegedContentProviderClient.detectImageMimeFromMagic(jpeg))
        assertEquals("image/webp", PrivilegedContentProviderClient.detectImageMimeFromMagic(webp))
        assertNull(PrivilegedContentProviderClient.detectImageMimeFromMagic(unknown))
    }

    @Test
    fun prioritizeAndBuildGetTypeArgsAcrossApiLevels() {
        val methods = FakeProviderSignatures::class.java.methods.filter { it.name == "getType" }
        val sorted35 = PrivilegedContentProviderClient.prioritizeAttributionMethods(methods, sdkInt = 35)
        assertEquals(2, sorted35.first().parameterTypes.size)

        val fakeAttr = "fake-attr-source"
        val args35 = PrivilegedContentProviderClient.buildGetTypeArgs(
            m = sorted35.first(),
            callingPkg = "com.android.shell",
            uid = 2000,
            uri = null,
            sdkInt = 35,
            attributionSourceBuilder = { uid, pkg ->
                assertEquals(2000, uid)
                assertEquals("com.android.shell", pkg)
                fakeAttr
            }
        )
        assertNotNull(args35)
        assertEquals(fakeAttr, args35!![0])

        val legacyMethod = methods.first { it.parameterTypes.size == 1 }
        val args30 = PrivilegedContentProviderClient.buildGetTypeArgs(
            m = legacyMethod,
            callingPkg = "com.android.shell",
            uid = 2000,
            uri = null,
            sdkInt = 30
        )
        assertNotNull(args30)
        assertEquals(1, args30!!.size)
    }

    @Test
    fun buildProviderCallArgsSupportsApi29ToApi37() {
        val methods = FakeProviderSignatures::class.java.methods.filter { it.name == "call" }
        val sorted37 = PrivilegedContentProviderClient.prioritizeAttributionMethods(methods, sdkInt = 37)
        val bundle = Bundle()
        val fakeAttr = "attr-2000"

        val args37 = PrivilegedContentProviderClient.buildProviderCallArgs(
            m = sorted37.first(),
            callingPkg = "com.android.shell",
            uid = 2000,
            authority = "com.clipsync.app.privileged",
            method = "register_daemon",
            arg = null,
            extras = bundle,
            sdkInt = 37,
            attributionSourceBuilder = { _, _ -> fakeAttr }
        )
        assertNotNull(args37)
        assertEquals(fakeAttr, args37!![0])
        assertEquals("com.clipsync.app.privileged", args37[1])
        assertEquals("register_daemon", args37[2])

        val method30 = methods.first { it.parameterTypes.size == 6 }
        val args30 = PrivilegedContentProviderClient.buildProviderCallArgs(
            m = method30,
            callingPkg = "com.android.shell",
            uid = 2000,
            authority = "com.clipsync.app.privileged",
            method = "register_daemon",
            arg = null,
            extras = bundle,
            sdkInt = 30
        )
        assertNotNull(args30)
        assertEquals("com.android.shell", args30!![0])
        assertNull(args30[1])
        assertEquals("com.clipsync.app.privileged", args30[2])
    }

    @Test
    fun daemonStatusDetectsOutdatedVersionCode() {
        val outdated = AdbDaemonStatus(
            wirelessAdbPaired = true,
            daemonAlive = true,
            monitorActive = true,
            daemonUid = 2000,
            daemonPid = 11574,
            daemonVersionCode = BuildConfig.VERSION_CODE - 1,
            launchSource = "pc_adb",
            message = "active"
        )
        val current = outdated.copy(daemonVersionCode = BuildConfig.VERSION_CODE)
        val offline = outdated.copy(daemonAlive = false, monitorActive = false)

        assertTrue(outdated.isVersionOutdated)
        assertFalse(current.isVersionOutdated)
        assertFalse(offline.isVersionOutdated)
    }
}
