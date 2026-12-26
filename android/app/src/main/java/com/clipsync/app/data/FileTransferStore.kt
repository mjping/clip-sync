package com.clipsync.app.data

import android.content.ContentValues
import android.content.Context
import android.net.Uri
import android.os.Environment
import android.provider.MediaStore
import android.provider.OpenableColumns
import androidx.core.content.FileProvider
import com.clipsync.app.crypto.ClipboardPayload
import com.clipsync.app.protocol.ProtocolConstants
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.io.ByteArrayOutputStream
import java.io.File
import java.util.Locale

data class FileTransferItem(
    val eventId: String,
    val timeMillis: Long,
    val isIncoming: Boolean,
    val fileName: String,
    val mime: String,
    val senderName: String,
    val localUri: String,
    val byteSize: Long,
    val transportLabel: String,
    val statusLabel: String,
    val isError: Boolean = false
)

data class LocalSelectedFile(
    val fileName: String,
    val mime: String,
    val bytes: ByteArray,
    val localUri: String
)

class FileTransferStore(private val context: Context) {
    private val maxItems = 50
    private val fallbackDir = File(context.filesDir, "received_files").apply { mkdirs() }
    private val _items = MutableStateFlow<List<FileTransferItem>>(emptyList())
    val items: StateFlow<List<FileTransferItem>> = _items.asStateFlow()

    fun add(item: FileTransferItem) {
        val list = _items.value.toMutableList()
        list.add(0, item)
        if (list.size > maxItems) {
            list.subList(maxItems, list.size).clear()
        }
        _items.value = list
    }

    fun updateStatus(eventId: String, transportLabel: String, statusLabel: String, isError: Boolean = false) {
        _items.value = _items.value.map {
            if (it.eventId == eventId) {
                it.copy(transportLabel = transportLabel, statusLabel = statusLabel, isError = isError)
            } else {
                it
            }
        }
    }

    fun clear() {
        _items.value = emptyList()
    }

    fun saveIncomingFile(rawFileName: String?, mime: String, bytes: ByteArray): Pair<String, String> {
        val safeName = ClipboardPayload.sanitizeFileName(rawFileName)
        val resolvedMime = mime.ifBlank { guessMimeFromName(safeName) }

        val mediaSaved = runCatching {
            val resolver = context.contentResolver
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, safeName)
                put(MediaStore.Downloads.MIME_TYPE, resolvedMime)
                put(MediaStore.Downloads.RELATIVE_PATH, "${Environment.DIRECTORY_DOWNLOADS}/ClipSync")
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val uri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                ?: error("MediaStore insert returned null")
            try {
                resolver.openOutputStream(uri)?.use { out ->
                    out.write(bytes)
                    out.flush()
                } ?: error("Unable to open output stream")

                val done = ContentValues().apply { put(MediaStore.Downloads.IS_PENDING, 0) }
                resolver.update(uri, done, null, null)
            } catch (t: Throwable) {
                runCatching { resolver.delete(uri, null, null) }
                throw t
            }
            val actualName = queryDisplayName(uri) ?: safeName
            Pair(actualName, uri.toString())
        }.getOrNull()

        if (mediaSaved != null) return mediaSaved

        // Fallback to app-private directory exposed through FileProvider
        fallbackDir.mkdirs()
        val dot = safeName.lastIndexOf('.')
        val stem = if (dot > 0) safeName.substring(0, dot) else safeName
        val ext = if (dot > 0) safeName.substring(dot) else ""
        var target = File(fallbackDir, safeName)
        var idx = 1
        while (target.exists()) {
            target = File(fallbackDir, "$stem ($idx)$ext")
            idx++
        }
        target.writeBytes(bytes)
        val providerUri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", target)
        return Pair(target.name, providerUri.toString())
    }

    fun readFileFromUri(uri: Uri): Result<LocalSelectedFile> {
        return runCatching {
            val resolver = context.contentResolver
            val name = queryDisplayName(uri) ?: uri.lastPathSegment?.substringAfterLast('/') ?: "file.bin"
            val mime = resolver.getType(uri)?.takeIf { it.isNotBlank() } ?: guessMimeFromName(name)

            val out = ByteArrayOutputStream()
            resolver.openInputStream(uri)?.use { input ->
                val buf = ByteArray(32 * 1024)
                var total = 0
                while (true) {
                    val n = input.read(buf)
                    if (n <= 0) break
                    total += n
                    if (total > ProtocolConstants.MAX_FILE_BYTES) {
                        error("文件超过 50 MB 上限：$name")
                    }
                    out.write(buf, 0, n)
                }
            } ?: error("无法读取所选文件：$name")

            val bytes = out.toByteArray()
            if (bytes.isEmpty()) error("无法发送空文件：$name")

            LocalSelectedFile(
                fileName = ClipboardPayload.sanitizeFileName(name),
                mime = mime,
                bytes = bytes,
                localUri = uri.toString()
            )
        }
    }

    private fun queryDisplayName(uri: Uri): String? {
        return runCatching {
            context.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { c ->
                if (c.moveToFirst()) c.getString(0)?.takeIf { it.isNotBlank() } else null
            }
        }.getOrNull()
    }

    companion object {
        fun formatSize(bytes: Long): String = when {
            bytes < 1024L -> "$bytes B"
            bytes < 1024L * 1024L -> String.format(Locale.US, "%.1f KB", bytes / 1024.0)
            else -> String.format(Locale.US, "%.2f MB", bytes / (1024.0 * 1024.0))
        }

        fun extensionBadge(fileName: String): String {
            val ext = fileName.substringAfterLast('.', "").uppercase(Locale.ROOT)
            if (ext.isBlank() || ext == fileName.uppercase(Locale.ROOT)) return "FILE"
            return if (ext.length > 5) ext.substring(0, 5) else ext
        }

        fun guessMimeFromName(fileName: String): String = when (fileName.substringAfterLast('.', "").lowercase(Locale.ROOT)) {
            "txt", "log", "md", "csv" -> "text/plain"
            "json" -> "application/json"
            "pdf" -> "application/pdf"
            "png" -> ProtocolConstants.MIME_IMAGE_PNG
            "jpg", "jpeg" -> ProtocolConstants.MIME_IMAGE_JPEG
            "webp" -> ProtocolConstants.MIME_IMAGE_WEBP
            "gif" -> "image/gif"
            "zip" -> "application/zip"
            "apk" -> "application/vnd.android.package-archive"
            "mp4" -> "video/mp4"
            "mp3" -> "audio/mpeg"
            "doc", "docx" -> "application/vnd.openxmlformats-officedocument.wordprocessingml.document"
            "xls", "xlsx" -> "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
            "ppt", "pptx" -> "application/vnd.openxmlformats-officedocument.presentationml.presentation"
            else -> ProtocolConstants.MIME_OCTET_STREAM
        }
    }
}
