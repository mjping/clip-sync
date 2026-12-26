package com.clipsync.app.clipboard

import android.content.ClipData
import android.content.ClipDescription
import android.content.ClipboardManager
import android.content.Context
import android.os.Handler
import android.os.Looper
import android.os.PersistableBundle
import androidx.core.content.FileProvider
import com.clipsync.app.crypto.ClipboardPayload
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.data.HistoryStore
import com.clipsync.app.protocol.EventIdGenerator
import com.clipsync.app.protocol.LoopGuard
import com.clipsync.app.protocol.ProtocolConstants
import java.io.ByteArrayOutputStream
import java.io.File

data class LocalCapturedClip(
    val kind: String,
    val mime: String,
    val data: ByteArray,
    val sha256Hex: String,
    val text: String?,
    val html: String? = null,
    val rtf: String? = null
)

class AndroidClipboardController(
    private val context: Context,
    private val loopGuard: LoopGuard,
    private val historyStore: HistoryStore
) {
    companion object {
        const val EXTRA_ORIGIN_EVENT_ID = "clipsync_origin_event_id"
        private const val PREFS_CLIP_STATE = "clipsync_clip_state"
        private const val KEY_LAST_HANDLED_SHA = "last_handled_clip_sha"

        internal fun shouldSkipForegroundClip(
            originEventId: String?,
            sha256Hex: String?,
            lastHandledSha: String?
        ): Boolean {
            if (!originEventId.isNullOrBlank()) return true
            if (!sha256Hex.isNullOrBlank() &&
                !lastHandledSha.isNullOrBlank() &&
                sha256Hex.equals(lastHandledSha, ignoreCase = true)
            ) {
                return true
            }
            return false
        }
    }

    private val mainHandler = Handler(Looper.getMainLooper())
    private val clipStatePrefs = context.getSharedPreferences(PREFS_CLIP_STATE, Context.MODE_PRIVATE)
    private val handledGate = Any()
    @Volatile
    private var lastHandledClipSha: String? =
        clipStatePrefs.getString(KEY_LAST_HANDLED_SHA, null)?.takeIf { it.isNotBlank() }

    private val clipboardManager: ClipboardManager
        get() = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager

    fun recordHandledClipSha(sha256Hex: String?) {
        val normalized = sha256Hex?.trim()?.lowercase().orEmpty()
        if (normalized.isEmpty()) return
        synchronized(handledGate) {
            if (lastHandledClipSha == normalized) return
            lastHandledClipSha = normalized
        }
        clipStatePrefs.edit().putString(KEY_LAST_HANDLED_SHA, normalized).apply()
    }

    fun applyRemotePayload(payload: ClipboardPayload): File? {
        loopGuard.recordRemoteApply(payload.eventId, payload.sha256Hex)
        recordHandledClipSha(payload.sha256Hex)
        val rich = if (payload.kind == ProtocolConstants.KIND_TEXT) payload.getRichText() else null
        if (rich != null && rich.text.isNotEmpty()) {
            val plainSha = SyncCrypto.sha256Hex(rich.text)
            loopGuard.recordRemoteApply(payload.eventId, plainSha)
        }
        val savedFile = if (payload.kind == ProtocolConstants.KIND_IMAGE) {
            historyStore.saveImageFile(payload.eventId, payload.mime, payload.data)
        } else {
            null
        }

        mainHandler.post {
            runCatching {
                val extras = PersistableBundle().apply {
                    putString(EXTRA_ORIGIN_EVENT_ID, payload.eventId)
                }
                if (payload.kind == ProtocolConstants.KIND_TEXT && rich != null) {
                    val clip = if (!rich.html.isNullOrBlank()) {
                        ClipData.newHtmlText("ClipSync", rich.text, rich.html)
                    } else {
                        ClipData.newPlainText("ClipSync", rich.text)
                    }
                    clip.description.extras = extras
                    clipboardManager.setPrimaryClip(clip)
                } else if (savedFile != null) {
                    val uri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", savedFile)
                    val clip = ClipData.newUri(context.contentResolver, "ClipSync Image", uri)
                    clip.description.extras = extras
                    clipboardManager.setPrimaryClip(clip)
                }
            }
        }
        return savedFile
    }

    fun copyFromHistoryLocally(
        kind: String,
        mime: String,
        text: String?,
        html: String?,
        imageFilePath: String?
    ) {
        val fakeId = "re-${EventIdGenerator.next()}"
        mainHandler.post {
            runCatching {
                val extras = PersistableBundle().apply { putString(EXTRA_ORIGIN_EVENT_ID, fakeId) }
                if (kind == ProtocolConstants.KIND_TEXT && text != null) {
                    val encoded = ClipboardPayload.encodeTextContent(text, html, null)
                    val encodedSha = SyncCrypto.sha256Hex(encoded.data)
                    val plainSha = SyncCrypto.sha256Hex(text)
                    loopGuard.recordRemoteApply(fakeId, encodedSha)
                    loopGuard.recordRemoteApply(fakeId, plainSha)
                    recordHandledClipSha(encodedSha)
                    val clip = if (!html.isNullOrBlank()) {
                        ClipData.newHtmlText("ClipSync", text, html)
                    } else {
                        ClipData.newPlainText("ClipSync", text)
                    }
                    clip.description.extras = extras
                    clipboardManager.setPrimaryClip(clip)
                } else if (kind == ProtocolConstants.KIND_IMAGE && !imageFilePath.isNullOrBlank()) {
                    val file = File(imageFilePath)
                    if (file.exists()) {
                        val sha = SyncCrypto.sha256Hex(file.readBytes())
                        loopGuard.recordRemoteApply(fakeId, sha)
                        recordHandledClipSha(sha)
                        val uri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", file)
                        val clip = ClipData.newUri(context.contentResolver, "ClipSync Image", uri)
                        clip.description.extras = extras
                        clipboardManager.setPrimaryClip(clip)
                    }
                }
            }
        }
    }

    /**
     * Reads clipboard from foreground context (used by QuickSyncActivity / Tile / Foreground resume fallback).
     */
    fun readForegroundClipboard(): LocalCapturedClip? {
        val clip = runCatching { clipboardManager.primaryClip }.getOrNull() ?: return null
        if (clip.itemCount <= 0) return null

        val desc = clip.description
        val originId = desc?.extras?.getString(EXTRA_ORIGIN_EVENT_ID)
        val lastSha = lastHandledClipSha
        if (shouldSkipForegroundClip(originId, null, lastSha) || loopGuard.shouldSuppress(originId, null)) {
            return null
        }

        val item = clip.getItemAt(0)
        val uri = item.uri
        if (uri != null) {
            if (uri.toString().contains("/synced_images/")) return null
            val mime = resolveImageMime(desc, uri)
            if (mime != null) {
                val bytes = readUriBounded(uri, ProtocolConstants.MAX_IMAGE_BYTES) ?: return null
                val sha = SyncCrypto.sha256Hex(bytes)
                if (shouldSkipForegroundClip(originId, sha, lastSha) || loopGuard.shouldSuppress(originId, sha)) {
                    return null
                }
                return LocalCapturedClip(ProtocolConstants.KIND_IMAGE, mime, bytes, sha, null)
            }
        }

        val html = item.htmlText?.takeIf { it.isNotBlank() }
        val text = item.text?.toString() ?: item.coerceToText(context)?.toString() ?: ""
        if (text.isEmpty() && html == null) return null
        val plainBytes = text.toByteArray(Charsets.UTF_8)
        if (plainBytes.size > ProtocolConstants.MAX_TEXT_BYTES) return null

        val encoded = ClipboardPayload.encodeTextContent(text, html, null)
        val sha = SyncCrypto.sha256Hex(encoded.data)
        if (shouldSkipForegroundClip(originId, sha, lastSha) || loopGuard.shouldSuppress(originId, sha)) {
            return null
        }

        return LocalCapturedClip(
            kind = ProtocolConstants.KIND_TEXT,
            mime = encoded.mime,
            data = encoded.data,
            sha256Hex = sha,
            text = text,
            html = encoded.html,
            rtf = encoded.rtf
        )
    }

    fun readImageUri(uri: android.net.Uri): LocalCapturedClip? {
        val rawMime = context.contentResolver.getType(uri)?.lowercase() ?: ProtocolConstants.MIME_IMAGE_PNG
        val mime = when {
            rawMime.contains("jpeg") || rawMime.contains("jpg") -> ProtocolConstants.MIME_IMAGE_JPEG
            rawMime.contains("webp") -> ProtocolConstants.MIME_IMAGE_WEBP
            else -> ProtocolConstants.MIME_IMAGE_PNG
        }
        val bytes = readUriBounded(uri, ProtocolConstants.MAX_IMAGE_BYTES) ?: return null
        val sha = SyncCrypto.sha256Hex(bytes)
        return LocalCapturedClip(ProtocolConstants.KIND_IMAGE, mime, bytes, sha, null)
    }

    private fun resolveImageMime(desc: ClipDescription?, uri: android.net.Uri): String? {
        if (desc != null) {
            for (i in 0 until desc.mimeTypeCount) {
                val m = desc.getMimeType(i).lowercase()
                if (m.startsWith("image/")) {
                    return when {
                        m.contains("jpeg") || m.contains("jpg") -> ProtocolConstants.MIME_IMAGE_JPEG
                        m.contains("webp") -> ProtocolConstants.MIME_IMAGE_WEBP
                        else -> ProtocolConstants.MIME_IMAGE_PNG
                    }
                }
            }
        }
        val m = context.contentResolver.getType(uri)?.lowercase() ?: return null
        if (!m.startsWith("image/")) return null
        return when {
            m.contains("jpeg") || m.contains("jpg") -> ProtocolConstants.MIME_IMAGE_JPEG
            m.contains("webp") -> ProtocolConstants.MIME_IMAGE_WEBP
            else -> ProtocolConstants.MIME_IMAGE_PNG
        }
    }

    private fun readUriBounded(uri: android.net.Uri, maxBytes: Int): ByteArray? {
        return runCatching {
            context.contentResolver.openInputStream(uri)?.use { input ->
                val out = ByteArrayOutputStream()
                val buf = ByteArray(16 * 1024)
                var total = 0
                while (true) {
                    val n = input.read(buf)
                    if (n <= 0) break
                    total += n
                    if (total > maxBytes) return null
                    out.write(buf, 0, n)
                }
                out.toByteArray().takeIf { it.isNotEmpty() }
            }
        }.getOrNull()
    }
}
