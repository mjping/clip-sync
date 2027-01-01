package com.clipsync.app.data

import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Environment
import android.os.ParcelFileDescriptor
import android.provider.DocumentsContract
import android.provider.MediaStore
import android.provider.OpenableColumns
import androidx.core.content.FileProvider
import com.clipsync.app.crypto.ClipboardPayload
import com.clipsync.app.protocol.FileStreamCodec
import com.clipsync.app.protocol.FileStreamMeta
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.protocol.ProtocolJson
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import java.io.BufferedOutputStream
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.io.RandomAccessFile
import java.security.MessageDigest
import java.util.Locale
import java.util.UUID

/**
 * 单条文件传输记录（支持持久化至本地 JSON 文件并在应用重启后恢复）。
 *
 * @property eventId 传输唯一事件 ID
 * @property timeMillis 传输开始时间戳（毫秒）
 * @property isIncoming 是否为接收文件（`false` 表示本机发送）
 * @property fileName 文件展示名
 * @property mime 文件 MIME 类型
 * @property senderName 对端设备名称或发送目标展示文案
 * @property localUri 本地文件访问 URI（MediaStore / FileProvider / SAF）
 * @property byteSize 文件总字节数
 * @property transportLabel 传输通道标签（如局域网、中转、离线）
 * @property statusLabel 当前状态文案
 * @property isError 是否传输失败
 * @property isInProgress 是否仍在传输中（仅运行态为 `true`，重启加载时自动归一化为中断）
 * @property isCancelled 是否已取消
 * @property isPaused 是否已暂停并保留断点
 * @property canResume 是否支持从断点继续传输
 * @property transferredBytes 已传输字节数
 * @property progressPercent 当前进度百分比（0~100）
 * @property speedLabel 实时速率展示文本
 * @property resumeKey 确定性断点续传标识（仅可续传任务存在）
 * @property senderDeviceId 发送方设备 ID（接收端用于向对端发起续传请求）
 * @property targetDeviceId 定向接收目标设备 ID（发送端冷启动续传时沿用）
 * @property targetDeviceName 定向接收目标设备名称
 */
@Serializable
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
    val isError: Boolean = false,
    val isInProgress: Boolean = false,
    val isCancelled: Boolean = false,
    val isPaused: Boolean = false,
    val canResume: Boolean = false,
    val transferredBytes: Long = if (isInProgress) 0L else byteSize,
    val progressPercent: Int = if (isInProgress) 0 else 100,
    val speedLabel: String = "",
    val resumeKey: String? = null,
    val senderDeviceId: String? = null,
    val targetDeviceId: String? = null,
    val targetDeviceName: String? = null
) {
    val canOpenFile: Boolean
        get() = !isInProgress && !isPaused && !isError && !isCancelled && localUri.isNotBlank()
}

/**
 * 接收端断点续传元数据（与 `.clipsync.part` 同目录存放，用于校验并恢复未完成的接收任务）。
 *
 * @property resumeKey 确定性断点续传标识（32 位十六进制）
 * @property senderId 发送方设备 ID
 * @property senderName 发送方设备名称
 * @property fileName 目标文件名
 * @property mime 文件 MIME 类型
 * @property totalBytes 文件总字节数
 * @property chunkSize 单分片字节数
 * @property totalChunks 总分片数
 * @property fileFingerprint 源文件快速指纹
 * @property receivedChunks 已落盘的完整分片数
 * @property uiEventId 关联的 UI 传输卡片事件 ID
 * @property updatedAtMs 最近更新时间戳（毫秒）
 */
@Serializable
data class IncomingResumeMetadata(
    val resumeKey: String,
    val senderId: String,
    val senderName: String,
    val fileName: String,
    val mime: String,
    val totalBytes: Long,
    val chunkSize: Int,
    val totalChunks: Long,
    val fileFingerprint: String,
    val receivedChunks: Long,
    val uiEventId: String,
    val updatedAtMs: Long
)

/**
 * 支持断点续传与暂停保留的接收端文件写入句柄（先写入应用私有分片目录，校验通过后再提交至公共下载目录）。
 */
interface ResumableIncomingSink {
    val resumeChunks: Long
    val existingUiEventId: String?
    val initialBytes: Long
    fun preHashPrefix(digest: MessageDigest)
    fun writeChunk(data: ByteArray)
    fun flushAndSaveProgress(completedChunks: Long, uiEventId: String)
    fun suspendForResume(completedChunks: Long, uiEventId: String)
    fun commit(): Pair<String, String>
    fun abortAndDelete()
}

data class LocalFileSource(
    val fileName: String,
    val mime: String,
    val byteSize: Long,
    val localUri: String,
    val uri: Uri,
    val preopenedPfd: ParcelFileDescriptor? = null
) {
    fun closeQuietly() {
        runCatching { preopenedPfd?.close() }
    }
}

interface IncomingFileSink {
    val outputStream: OutputStream
    fun commit(): Pair<String, String>
    fun abort()
}

/**
 * 单条文件传输记录删除结果。
 *
 * @property removedRecord 是否成功从传输记录列表中移除
 * @property deletedLocalFile 是否已删除对应的本地文件
 * @property localFileDeleteFailed 勾选删除本地文件但实际删除失败
 */
data class RemoveFileTransferResult(
    val removedRecord: Boolean,
    val deletedLocalFile: Boolean = false,
    val localFileDeleteFailed: Boolean = false
)

/**
 * 批量清空已完成文件传输记录的结果。
 *
 * @property removedRecordCount 移除的已完成传输记录条数
 * @property deletedLocalFileCount 成功删除的本机已收到文件个数
 * @property failedLocalFileCount 尝试删除但失败的本机已收到文件个数
 */
data class ClearFileTransfersResult(
    val removedRecordCount: Int,
    val deletedLocalFileCount: Int = 0,
    val failedLocalFileCount: Int = 0
)

class FileTransferStore internal constructor(
    private val context: Context?,
    private val fallbackDir: File,
    private val recordsFile: File? = null,
    private val maxItems: Int = DEFAULT_MAX_ITEMS
) {
    constructor(context: Context) : this(
        context = context.applicationContext,
        fallbackDir = File(context.applicationContext.filesDir, "received_files"),
        recordsFile = File(context.applicationContext.filesDir, RECORDS_FILE_NAME),
        maxItems = DEFAULT_MAX_ITEMS
    )

    private val _items = MutableStateFlow<List<FileTransferItem>>(emptyList())
    val items: StateFlow<List<FileTransferItem>> = _items.asStateFlow()

    private val partsDir: File = File(fallbackDir.parentFile ?: fallbackDir, PARTS_DIR_NAME)
    private val gate = Any()

    init {
        fallbackDir.mkdirs()
        partsDir.mkdirs()
        cleanupOrphanPartFiles()
        val rawLoaded = loadPersistedItems()
        val normalized = normalizeLoadedItems(rawLoaded)
        _items.value = normalized
        if (rawLoaded != normalized) {
            persistSnapshot(normalized)
        }
    }

    private fun requireContext(): Context =
        checkNotNull(context) { "Android Context is required for file storage operations" }

    fun getByEventId(eventId: String): FileTransferItem? =
        synchronized(gate) { _items.value.firstOrNull { it.eventId == eventId } }

    fun add(item: FileTransferItem) {
        val dropped: List<FileTransferItem>
        val keptResumeKeys: Set<String>
        synchronized(gate) {
            val list = _items.value.filterNot { it.eventId == item.eventId }.toMutableList()
            list.add(0, item)
            dropped = trimExcessItems(list)
            _items.value = list
            persistSnapshot(list)
            releaseDroppedUriPermissions(dropped, list)
            keptResumeKeys = list.mapNotNullTo(HashSet()) { it.resumeKey?.takeIf(String::isNotBlank) }
        }
        cleanupDroppedResumeArtifacts(dropped, keptResumeKeys)
    }

    fun updateStatus(eventId: String, transportLabel: String, statusLabel: String, isError: Boolean = false) {
        synchronized(gate) {
            var changed = false
            val updated = _items.value.map {
                if (it.eventId == eventId) {
                    changed = true
                    it.copy(
                        transportLabel = transportLabel,
                        statusLabel = statusLabel,
                        isError = isError,
                        isInProgress = false,
                        speedLabel = ""
                    )
                } else it
            }
            if (changed) {
                _items.value = updated
                persistSnapshot(updated)
            }
        }
    }

    fun updateProgress(
        eventId: String,
        transferredBytes: Long,
        speedBytesPerSec: Double,
        transportLabel: String? = null,
        statusLabel: String? = null
    ) {
        synchronized(gate) {
            _items.value = _items.value.map {
                if (it.eventId == eventId) {
                    val clamped = transferredBytes.coerceIn(0L, it.byteSize.coerceAtLeast(1L))
                    val pct = if (it.byteSize > 0L) ((clamped * 100.0) / it.byteSize).toInt().coerceIn(0, 100) else 0
                    val speed = if (speedBytesPerSec > 0.0) "${formatSize(speedBytesPerSec.toLong())}/s" else ""
                    it.copy(
                        transferredBytes = clamped,
                        progressPercent = pct,
                        speedLabel = speed,
                        transportLabel = transportLabel ?: it.transportLabel,
                        statusLabel = statusLabel ?: it.statusLabel,
                        isInProgress = true,
                        isPaused = false,
                        isError = false,
                        isCancelled = false
                    )
                } else it
            }
        }
    }

    fun markResuming(
        eventId: String,
        transportLabel: String,
        statusLabel: String,
        transferredBytes: Long? = null,
        resumeKey: String? = null,
        senderDeviceId: String? = null
    ) {
        synchronized(gate) {
            var changed = false
            val updated = _items.value.map {
                if (it.eventId == eventId) {
                    changed = true
                    val nextBytes = (transferredBytes ?: it.transferredBytes).coerceIn(0L, it.byteSize.coerceAtLeast(1L))
                    val nextPct = if (it.byteSize > 0L) ((nextBytes * 100.0) / it.byteSize).toInt().coerceIn(0, 100) else 0
                    it.copy(
                        transferredBytes = nextBytes,
                        progressPercent = nextPct,
                        speedLabel = "",
                        isInProgress = true,
                        isPaused = false,
                        isError = false,
                        isCancelled = false,
                        canResume = false,
                        transportLabel = transportLabel,
                        statusLabel = statusLabel,
                        resumeKey = resumeKey ?: it.resumeKey,
                        senderDeviceId = senderDeviceId ?: it.senderDeviceId
                    )
                } else it
            }
            if (changed) {
                _items.value = updated
                persistSnapshot(updated)
            }
        }
    }

    fun markPaused(
        eventId: String,
        statusLabel: String,
        transportLabel: String? = null,
        canResume: Boolean = true,
        transferredBytes: Long? = null,
        resumeKey: String? = null
    ) {
        synchronized(gate) {
            var changed = false
            val updated = _items.value.map {
                if (it.eventId == eventId) {
                    changed = true
                    val nextBytes = (transferredBytes ?: it.transferredBytes).coerceIn(0L, it.byteSize.coerceAtLeast(1L))
                    val nextPct = if (it.byteSize > 0L) ((nextBytes * 100.0) / it.byteSize).toInt().coerceIn(0, 100) else 0
                    it.copy(
                        transferredBytes = nextBytes,
                        progressPercent = nextPct,
                        speedLabel = "",
                        isInProgress = false,
                        isPaused = true,
                        isError = false,
                        isCancelled = false,
                        canResume = canResume,
                        transportLabel = transportLabel ?: it.transportLabel,
                        statusLabel = statusLabel,
                        resumeKey = resumeKey ?: it.resumeKey
                    )
                } else it
            }
            if (changed) {
                _items.value = updated
                persistSnapshot(updated)
            }
        }
    }

    fun markCompleted(
        eventId: String,
        finalFileName: String,
        localUri: String,
        transportLabel: String,
        statusLabel: String
    ) {
        synchronized(gate) {
            var changed = false
            val updated = _items.value.map {
                if (it.eventId == eventId) {
                    changed = true
                    it.copy(
                        fileName = finalFileName,
                        localUri = localUri,
                        transferredBytes = it.byteSize,
                        progressPercent = 100,
                        speedLabel = "",
                        isInProgress = false,
                        isPaused = false,
                        isError = false,
                        isCancelled = false,
                        canResume = false,
                        resumeKey = null,
                        transportLabel = transportLabel,
                        statusLabel = statusLabel
                    )
                } else it
            }
            if (changed) {
                _items.value = updated
                persistSnapshot(updated)
            }
        }
    }

    fun markFailed(
        eventId: String,
        transportLabel: String,
        statusLabel: String,
        canResume: Boolean = false
    ) {
        synchronized(gate) {
            var changed = false
            val updated = _items.value.map {
                if (it.eventId == eventId) {
                    changed = true
                    it.copy(
                        speedLabel = "",
                        isInProgress = false,
                        isPaused = false,
                        isError = true,
                        canResume = canResume,
                        transportLabel = transportLabel,
                        statusLabel = statusLabel
                    )
                } else it
            }
            if (changed) {
                _items.value = updated
                persistSnapshot(updated)
            }
        }
    }

    fun markCancelled(eventId: String, statusLabel: String, transportLabel: String? = null) {
        synchronized(gate) {
            var changed = false
            val updated = _items.value.map {
                if (it.eventId == eventId) {
                    changed = true
                    it.copy(
                        speedLabel = "",
                        isInProgress = false,
                        isPaused = false,
                        isCancelled = true,
                        isError = false,
                        canResume = false,
                        resumeKey = null,
                        transportLabel = transportLabel ?: it.transportLabel,
                        statusLabel = statusLabel
                    )
                } else it
            }
            if (changed) {
                _items.value = updated
                persistSnapshot(updated)
            }
        }
    }

    /** 判断该传输记录关联的本地文件是否仍存在且支持应用直接删除（仅允许删除收到的文件副本，保护发送的原文件）。 */
    fun canDeleteLocalFile(item: FileTransferItem): Boolean {
        if (!item.isIncoming || item.isInProgress || item.isPaused || item.isError || item.isCancelled || item.localUri.isBlank()) {
            return false
        }
        val uriStr = item.localUri.trim()
        if (uriStr.startsWith("file:", ignoreCase = true)) {
            val file = parseLocalFileUri(uriStr) ?: return false
            return file.exists() && file.isFile
        }
        val ctx = context ?: return false
        val uri = runCatching { Uri.parse(uriStr) }.getOrNull() ?: return false
        if (!"content".equals(uri.scheme, ignoreCase = true)) return false
        return contentUriExists(ctx, uri)
    }

    fun removeByEventId(eventId: String): Boolean =
        deleteRecord(eventId, deleteLocalFile = false).removedRecord

    /**
     * 按 eventId 删除单条已结束的文件传输记录，并按需删除未被其他记录引用的本地文件。
     */
    fun deleteRecord(eventId: String, deleteLocalFile: Boolean = false): RemoveFileTransferResult {
        if (eventId.isBlank()) return RemoveFileTransferResult(removedRecord = false)
        val target: FileTransferItem
        val stillReferencedByOther: Boolean
        val stillSharesResumeKey: Boolean
        synchronized(gate) {
            val current = _items.value
            val found = current.firstOrNull { it.eventId == eventId }
                ?: return RemoveFileTransferResult(removedRecord = false)
            if (found.isInProgress || found.isPaused) return RemoveFileTransferResult(removedRecord = false)
            val kept = current.filterNot { it.eventId == eventId }
            _items.value = kept
            persistSnapshot(kept)
            releaseDroppedUriPermissions(listOf(found), kept)
            target = found
            stillReferencedByOther = found.localUri.isNotBlank() && kept.any { it.localUri == found.localUri }
            stillSharesResumeKey = !found.resumeKey.isNullOrBlank() && kept.any { it.resumeKey == found.resumeKey }
        }

        if (!stillSharesResumeKey && !target.resumeKey.isNullOrBlank()) {
            deleteResumeArtifacts(target.resumeKey)
        }

        if (!deleteLocalFile || !target.isIncoming || target.localUri.isBlank() || stillReferencedByOther) {
            return RemoveFileTransferResult(removedRecord = true)
        }

        val deleted = deleteLocalFileQuietly(target)
        return RemoveFileTransferResult(
            removedRecord = true,
            deletedLocalFile = deleted,
            localFileDeleteFailed = !deleted
        )
    }

    private fun deleteLocalFileQuietly(item: FileTransferItem): Boolean {
        val uriStr = item.localUri.trim()
        if (uriStr.startsWith("file:", ignoreCase = true)) {
            val file = parseLocalFileUri(uriStr) ?: return false
            return runCatching { !file.exists() || file.delete() }.getOrDefault(false)
        }
        val ctx = context ?: return false
        val uri = runCatching { Uri.parse(uriStr) }.getOrNull() ?: return false
        if (!"content".equals(uri.scheme, ignoreCase = true)) return false

        val deletedByResolver = runCatching {
            ctx.contentResolver.delete(uri, null, null) > 0
        }.getOrDefault(false)
        if (deletedByResolver) return true

        val deletedByDoc = runCatching {
            if (DocumentsContract.isDocumentUri(ctx, uri)) {
                DocumentsContract.deleteDocument(ctx.contentResolver, uri)
            } else {
                false
            }
        }.getOrDefault(false)
        if (deletedByDoc) return true

        return !contentUriExists(ctx, uri)
    }

    private fun parseLocalFileUri(uriStr: String): File? = runCatching {
        File(java.net.URI(uriStr))
    }.getOrNull()

    private fun contentUriExists(ctx: Context, uri: Uri): Boolean {
        val opened = runCatching {
            ctx.contentResolver.openAssetFileDescriptor(uri, "r")?.use { true } ?: false
        }.getOrDefault(false)
        if (opened) return true
        return runCatching {
            ctx.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use {
                it.moveToFirst()
            } ?: false
        }.getOrDefault(false)
    }

    /**
     * 统计已完成记录中可安全删除的本机已收到文件数量（自动去重、跳过发送原文件及仍被进行中/已暂停任务引用的 URI）。
     */
    fun countDeletableFinishedReceivedFiles(): Int {
        val finished: List<FileTransferItem>
        val activeUris: Set<String>
        synchronized(gate) {
            val (active, fin) = _items.value.partition { it.isInProgress || it.isPaused }
            finished = fin
            activeUris = active.mapNotNullTo(HashSet()) { it.localUri.trim().takeIf(String::isNotEmpty) }
        }
        val seenUris = HashSet<String>()
        var count = 0
        for (item in finished) {
            val uri = item.localUri.trim()
            if (uri.isEmpty() || uri in activeUris || !seenUris.add(uri)) continue
            if (canDeleteLocalFile(item)) count++
        }
        return count
    }

    /**
     * 清空全部已完成的文件传输记录（保留进行中与已暂停的传输），并按需删除本机已收到的文件副本（保护发出的原文件）。
     */
    fun clearFinishedWithResult(deleteLocalFiles: Boolean = false): ClearFileTransfersResult {
        val dropped: List<FileTransferItem>
        val keptUris: Set<String>
        val keptResumeKeys: Set<String>
        synchronized(gate) {
            val current = _items.value
            val (kept, fin) = current.partition { it.isInProgress || it.isPaused }
            if (fin.isEmpty()) return ClearFileTransfersResult(removedRecordCount = 0)
            _items.value = kept
            persistSnapshot(kept)
            releaseDroppedUriPermissions(fin, kept)
            dropped = fin
            keptUris = kept.mapNotNullTo(HashSet()) { it.localUri.trim().takeIf(String::isNotEmpty) }
            keptResumeKeys = kept.mapNotNullTo(HashSet()) { it.resumeKey?.takeIf(String::isNotBlank) }
        }

        cleanupDroppedResumeArtifacts(dropped, keptResumeKeys)

        if (!deleteLocalFiles) {
            return ClearFileTransfersResult(removedRecordCount = dropped.size)
        }

        val seenUris = HashSet<String>()
        var deletedCount = 0
        var failedCount = 0
        for (item in dropped) {
            if (!item.isIncoming || item.isError || item.isCancelled) continue
            val uri = item.localUri.trim()
            if (uri.isEmpty() || uri in keptUris || !seenUris.add(uri)) continue
            if (!canDeleteLocalFile(item)) continue
            if (deleteLocalFileQuietly(item)) {
                deletedCount++
            } else {
                failedCount++
            }
        }
        return ClearFileTransfersResult(
            removedRecordCount = dropped.size,
            deletedLocalFileCount = deletedCount,
            failedLocalFileCount = failedCount
        )
    }

    fun clearFinished() {
        clearFinishedWithResult(deleteLocalFiles = false)
    }

    fun clear() {
        clearFinished()
    }

    private fun trimExcessItems(list: MutableList<FileTransferItem>): List<FileTransferItem> {
        if (list.size <= maxItems) return emptyList()
        val dropped = ArrayList<FileTransferItem>()
        while (list.size > maxItems) {
            val idx = list.indexOfLast { !it.isInProgress && !it.isPaused }.takeIf { it >= 0 } ?: list.lastIndex
            dropped.add(list.removeAt(idx))
        }
        return dropped
    }

    private fun cleanupDroppedResumeArtifacts(dropped: List<FileTransferItem>, keptResumeKeys: Set<String>) {
        for (item in dropped) {
            val key = item.resumeKey?.takeIf(String::isNotBlank) ?: continue
            if (key !in keptResumeKeys) {
                deleteResumeArtifacts(key)
            }
        }
    }

    private fun isLocalSourceReadable(localUri: String): Boolean {
        val trimmed = localUri.trim()
        if (trimmed.isEmpty()) return false
        if (trimmed.startsWith("file:", ignoreCase = true)) {
            val file = parseLocalFileUri(trimmed) ?: return false
            return file.exists() && file.isFile
        }
        val ctx = context ?: return false
        val uri = runCatching { Uri.parse(trimmed) }.getOrNull() ?: return false
        if (!"content".equals(uri.scheme, ignoreCase = true)) return false
        return contentUriExists(ctx, uri)
    }

    private fun loadPersistedItems(): List<FileTransferItem> {
        val file = recordsFile ?: return emptyList()
        if (!file.exists()) return emptyList()
        return runCatching {
            val raw = file.readText(Charsets.UTF_8)
            if (raw.isBlank()) emptyList()
            else ProtocolJson.json.decodeFromString<List<FileTransferItem>>(raw)
        }.onFailure { err ->
            AppLogger.warn("FileTransferStore", "Failed to load persisted file transfer records: ${err.message}")
        }.getOrDefault(emptyList())
    }

    private fun normalizeLoadedItems(raw: List<FileTransferItem>): List<FileTransferItem> {
        if (raw.isEmpty()) return emptyList()
        val seen = HashSet<String>(raw.size)
        val normalized = ArrayList<FileTransferItem>(minOf(raw.size, maxItems))
        for (item in raw) {
            if (item.eventId.isBlank() || !seen.add(item.eventId)) continue
            val resumable = if (item.isIncoming) {
                !item.resumeKey.isNullOrBlank() && hasValidResumePart(item.resumeKey)
            } else {
                isLocalSourceReadable(item.localUri)
            }

            val fixed = when {
                item.isInProgress -> {
                    val safeTransport = if (item.transportLabel.isBlank() || item.transportLabel == "准备中") {
                        "中断"
                    } else {
                        item.transportLabel
                    }
                    val status = when {
                        item.isIncoming && resumable -> "接收中断，可继续"
                        item.isIncoming -> "接收中断"
                        resumable -> "发送中断，可继续"
                        else -> "发送中断"
                    }
                    item.copy(
                        isInProgress = false,
                        isPaused = false,
                        isError = true,
                        isCancelled = false,
                        canResume = resumable,
                        speedLabel = "",
                        transportLabel = safeTransport,
                        statusLabel = status
                    )
                }

                item.isPaused -> {
                    if (resumable) {
                        item.copy(canResume = true, speedLabel = "")
                    } else {
                        item.copy(
                            isPaused = false,
                            isError = true,
                            canResume = false,
                            speedLabel = "",
                            statusLabel = if (item.isIncoming) "断点已过期" else "源文件已失效"
                        )
                    }
                }

                item.canResume && !resumable -> {
                    item.copy(canResume = false)
                }

                else -> item
            }
            normalized.add(fixed)
            if (normalized.size >= maxItems) break
        }
        return normalized
    }

    private fun persistSnapshot(items: List<FileTransferItem>) {
        val file = recordsFile ?: return
        runCatching {
            file.parentFile?.mkdirs()
            val tmp = File(file.parentFile, "${file.name}.tmp")
            val payload = ProtocolJson.json.encodeToString(items).toByteArray(Charsets.UTF_8)
            FileOutputStream(tmp).use { fos ->
                fos.write(payload)
                fos.flush()
                runCatching { fos.fd.sync() }
            }
            if (!tmp.renameTo(file)) {
                tmp.copyTo(file, overwrite = true)
                tmp.delete()
            }
        }.onFailure { err ->
            AppLogger.warn("FileTransferStore", "Failed to persist file transfer records: ${err.message}")
        }
    }

    private fun cleanupOrphanPartFiles() {
        runCatching {
            fallbackDir.listFiles()?.forEach { file ->
                if (file.isFile && file.name.endsWith(".clipsync.part")) {
                    runCatching { file.delete() }
                }
            }
        }
        runCatching {
            if (!partsDir.exists()) return
            val nowMs = System.currentTimeMillis()
            val validPartNames = HashSet<String>()

            partsDir.listFiles()?.forEach { file ->
                if (!file.isFile) return@forEach
                if (file.name.endsWith(RESUME_META_SUFFIX)) {
                    val meta = readResumeMetadataFile(file)
                    val partFile = meta?.let { partFileForKey(it.resumeKey) }
                    val valid = meta != null &&
                        partFile != null &&
                        partFile.exists() &&
                        meta.receivedChunks > 0L &&
                        meta.chunkSize > 0 &&
                        partFile.length() >= meta.chunkSize.toLong() &&
                        (nowMs - meta.updatedAtMs) <= ProtocolConstants.FILE_RESUME_PART_TTL_MS
                    if (valid) {
                        validPartNames.add(partFile!!.name)
                    } else {
                        runCatching { file.delete() }
                        if (partFile != null && partFile.exists()) {
                            runCatching { partFile.delete() }
                        }
                    }
                }
            }

            partsDir.listFiles()?.forEach { file ->
                if (!file.isFile) return@forEach
                when {
                    file.name.endsWith(PART_SUFFIX) && file.name !in validPartNames -> {
                        runCatching { file.delete() }
                    }
                    file.name.endsWith(".tmp") && (nowMs - file.lastModified()) > 3_600_000L -> {
                        runCatching { file.delete() }
                    }
                }
            }
        }
    }

    private fun partFileForKey(resumeKey: String): File {
        val safeKey = ClipboardPayload.sanitizeFileName(resumeKey)
        return File(partsDir, ".$safeKey$PART_SUFFIX")
    }

    private fun metaFileForKey(resumeKey: String): File {
        val safeKey = ClipboardPayload.sanitizeFileName(resumeKey)
        return File(partsDir, ".$safeKey$RESUME_META_SUFFIX")
    }

    private fun readResumeMetadataFile(metaFile: File): IncomingResumeMetadata? {
        if (!metaFile.exists()) return null
        return runCatching {
            val raw = metaFile.readText(Charsets.UTF_8)
            if (raw.isBlank()) null
            else ProtocolJson.json.decodeFromString<IncomingResumeMetadata>(raw)
        }.getOrNull()
    }

    private fun writeResumeMetadataFile(metaFile: File, meta: IncomingResumeMetadata) {
        runCatching {
            metaFile.parentFile?.mkdirs()
            val tmp = File(metaFile.parentFile, "${metaFile.name}.tmp")
            val payload = ProtocolJson.json.encodeToString(meta).toByteArray(Charsets.UTF_8)
            FileOutputStream(tmp).use { fos ->
                fos.write(payload)
                fos.flush()
            }
            if (!tmp.renameTo(metaFile)) {
                tmp.copyTo(metaFile, overwrite = true)
                tmp.delete()
            }
        }.onFailure { err ->
            AppLogger.warn("FileTransferStore", "Failed to save resume metadata: ${err.message}")
        }
    }

    fun readResumeMetadata(resumeKey: String): IncomingResumeMetadata? {
        if (resumeKey.isBlank()) return null
        val meta = readResumeMetadataFile(metaFileForKey(resumeKey)) ?: return null
        val partFile = partFileForKey(resumeKey)
        if (!partFile.exists() || meta.receivedChunks <= 0L || meta.chunkSize <= 0) return null
        val ageMs = System.currentTimeMillis() - meta.updatedAtMs
        if (ageMs > ProtocolConstants.FILE_RESUME_PART_TTL_MS) {
            deleteResumeArtifacts(resumeKey)
            return null
        }
        val diskChunks = partFile.length() / meta.chunkSize.toLong()
        val usableChunks = minOf(meta.receivedChunks, diskChunks)
        if (usableChunks <= 0L) return null
        return if (usableChunks == meta.receivedChunks) meta else meta.copy(receivedChunks = usableChunks)
    }

    fun hasValidResumePart(resumeKey: String): Boolean = readResumeMetadata(resumeKey) != null

    fun deleteResumeArtifacts(resumeKey: String) {
        if (resumeKey.isBlank()) return
        runCatching { partFileForKey(resumeKey).delete() }
        runCatching { metaFileForKey(resumeKey).delete() }
    }

    /**
     * 打开支持断点续传的接收分片写入句柄：匹配现有有效 `.part` 时自动对齐到整分片偏移继续写入，否则新建空分片文件。
     */
    fun openResumableIncomingSink(
        transferId: String,
        resumeKey: String?,
        streamMeta: FileStreamMeta
    ): ResumableIncomingSink {
        partsDir.mkdirs()
        val safeName = ClipboardPayload.sanitizeFileName(streamMeta.fileName)
        val resolvedMime = streamMeta.mime.ifBlank { guessMimeFromName(safeName) }
        val normalizedKey = resumeKey?.takeIf { it.isNotBlank() && !streamMeta.fileFingerprint.isNullOrBlank() }

        val partFile = if (normalizedKey != null) {
            partFileForKey(normalizedKey)
        } else {
            val safeId = ClipboardPayload.sanitizeFileName(transferId)
            File(partsDir, ".$safeId-${UUID.randomUUID().toString().take(8)}$PART_SUFFIX")
        }
        val metaFile = normalizedKey?.let { metaFileForKey(it) }

        var resumeChunks = 0L
        var existingUiEventId: String? = null

        if (normalizedKey != null && metaFile != null && partFile.exists() && metaFile.exists()) {
            val existing = readResumeMetadataFile(metaFile)
            val nowMs = System.currentTimeMillis()
            val matches = existing != null &&
                existing.resumeKey == normalizedKey &&
                existing.senderId == streamMeta.senderId &&
                existing.fileName == streamMeta.fileName &&
                existing.totalBytes == streamMeta.totalBytes &&
                existing.chunkSize == streamMeta.chunkSize &&
                existing.totalChunks == streamMeta.totalChunks &&
                existing.fileFingerprint == streamMeta.fileFingerprint &&
                (nowMs - existing.updatedAtMs) <= ProtocolConstants.FILE_RESUME_PART_TTL_MS

            if (matches) {
                val diskChunks = partFile.length() / streamMeta.chunkSize.toLong()
                var safeChunks = minOf(existing!!.receivedChunks.coerceAtLeast(0L), diskChunks)
                if (safeChunks >= streamMeta.totalChunks) {
                    safeChunks = (streamMeta.totalChunks - 1L).coerceAtLeast(0L)
                }
                if (safeChunks > 0L) {
                    resumeChunks = safeChunks
                    existingUiEventId = existing.uiEventId.takeIf { it.isNotBlank() }
                }
            }
        }

        val raf = RandomAccessFile(partFile, "rw")
        try {
            val targetOffset = resumeChunks * streamMeta.chunkSize.toLong()
            if (partFile.length() != targetOffset) {
                raf.setLength(targetOffset)
            }
            raf.seek(targetOffset)
            if (resumeChunks == 0L && metaFile != null && metaFile.exists()) {
                runCatching { metaFile.delete() }
            }
        } catch (t: Throwable) {
            runCatching { raf.close() }
            throw t
        }

        return object : ResumableIncomingSink {
            @Volatile
            private var closed = false

            override val resumeChunks: Long = resumeChunks
            override val existingUiEventId: String? = existingUiEventId
            override val initialBytes: Long = resumeChunks * streamMeta.chunkSize.toLong()

            override fun preHashPrefix(digest: MessageDigest) {
                if (initialBytes <= 0L) return
                raf.seek(0L)
                val buf = ByteArray(streamMeta.chunkSize.coerceAtMost(ProtocolConstants.FILE_STREAM_CHUNK_SIZE_BYTES))
                var remaining = initialBytes
                while (remaining > 0L) {
                    val toRead = minOf(buf.size.toLong(), remaining).toInt()
                    val n = raf.read(buf, 0, toRead)
                    if (n <= 0) throw IOException("本地断点临时文件损坏，请重新传输")
                    digest.update(buf, 0, n)
                    remaining -= n
                }
                raf.seek(initialBytes)
            }

            override fun writeChunk(data: ByteArray) {
                raf.write(data)
            }

            override fun flushAndSaveProgress(completedChunks: Long, uiEventId: String) {
                if (closed || normalizedKey == null || metaFile == null || streamMeta.fileFingerprint.isNullOrBlank()) return
                if (completedChunks <= 0L) return
                writeResumeMetadataFile(
                    metaFile,
                    IncomingResumeMetadata(
                        resumeKey = normalizedKey,
                        senderId = streamMeta.senderId,
                        senderName = streamMeta.senderName,
                        fileName = streamMeta.fileName,
                        mime = resolvedMime,
                        totalBytes = streamMeta.totalBytes,
                        chunkSize = streamMeta.chunkSize,
                        totalChunks = streamMeta.totalChunks,
                        fileFingerprint = streamMeta.fileFingerprint,
                        receivedChunks = completedChunks,
                        uiEventId = uiEventId,
                        updatedAtMs = System.currentTimeMillis()
                    )
                )
            }

            override fun suspendForResume(completedChunks: Long, uiEventId: String) {
                val canKeep = normalizedKey != null && metaFile != null && completedChunks > 0L && !streamMeta.fileFingerprint.isNullOrBlank()
                if (canKeep) {
                    flushAndSaveProgress(completedChunks, uiEventId)
                }
                closeQuietly()
                if (!canKeep) {
                    runCatching { if (partFile.exists()) partFile.delete() }
                    runCatching { if (metaFile != null && metaFile.exists()) metaFile.delete() }
                }
            }

            override fun commit(): Pair<String, String> {
                closeQuietly()
                val committed = commitPartFileToDestination(partFile, safeName, resolvedMime)
                runCatching { if (partFile.exists()) partFile.delete() }
                runCatching { if (metaFile != null && metaFile.exists()) metaFile.delete() }
                return committed
            }

            override fun abortAndDelete() {
                closeQuietly()
                runCatching { if (partFile.exists()) partFile.delete() }
                runCatching { if (metaFile != null && metaFile.exists()) metaFile.delete() }
            }

            private fun closeQuietly() {
                if (!closed) {
                    closed = true
                    runCatching { raf.close() }
                }
            }
        }
    }

    private fun commitPartFileToDestination(partFile: File, safeName: String, resolvedMime: String): Pair<String, String> {
        val ctx = context
        if (ctx != null) {
            val mediaResult = runCatching {
                val resolver = ctx.contentResolver
                val values = ContentValues().apply {
                    put(MediaStore.Downloads.DISPLAY_NAME, safeName)
                    put(MediaStore.Downloads.MIME_TYPE, resolvedMime)
                    put(MediaStore.Downloads.RELATIVE_PATH, "${Environment.DIRECTORY_DOWNLOADS}/ClipSync")
                    put(MediaStore.Downloads.IS_PENDING, 1)
                }
                val uri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                    ?: error("MediaStore insert returned null")
                try {
                    val rawOut = resolver.openOutputStream(uri) ?: error("Unable to open MediaStore output stream")
                    FileInputStream(partFile).use { input ->
                        BufferedOutputStream(rawOut, 256 * 1024).use { output ->
                            val buf = ByteArray(256 * 1024)
                            while (true) {
                                val n = input.read(buf)
                                if (n <= 0) break
                                output.write(buf, 0, n)
                            }
                            output.flush()
                        }
                    }
                    val done = ContentValues().apply { put(MediaStore.Downloads.IS_PENDING, 0) }
                    resolver.update(uri, done, null, null)
                    val actualName = queryDisplayName(uri) ?: safeName
                    Pair(actualName, uri.toString())
                } catch (t: Throwable) {
                    runCatching { resolver.delete(uri, null, null) }
                    throw t
                }
            }.getOrNull()
            if (mediaResult != null) return mediaResult
        }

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
        if (!partFile.renameTo(target)) {
            partFile.copyTo(target, overwrite = false)
            partFile.delete()
        }
        val uriStr = if (ctx != null) {
            FileProvider.getUriForFile(ctx, "${ctx.packageName}.fileprovider", target).toString()
        } else {
            target.toURI().toString()
        }
        return Pair(target.name, uriStr)
    }

    /**
     * 计算发送端源文件的快速断点指纹（异常或流不可随机定位时安全回退为 null，不影响正常发送）。
     */
    fun computeFileFingerprint(source: LocalFileSource): String? {
        if (source.byteSize <= 0L) return null
        return runCatching {
            val uriStr = source.localUri.trim()
            if (uriStr.startsWith("file:", ignoreCase = true)) {
                val file = parseLocalFileUri(uriStr) ?: return null
                FileInputStream(file).use { fis ->
                    FileStreamCodec.computeFileFingerprint(fis.channel, source.byteSize)
                }
            } else {
                val ctx = context
                val opened = ctx?.let {
                    runCatching { it.contentResolver.openFileDescriptor(source.uri, "r") }.getOrNull()
                }
                if (opened != null) {
                    opened.use { pfd ->
                        FileInputStream(pfd.fileDescriptor).use { fis ->
                            FileStreamCodec.computeFileFingerprint(fis.channel, source.byteSize)
                        }
                    }
                } else {
                    val dup = source.preopenedPfd?.dup() ?: return null
                    dup.use { pfd ->
                        FileInputStream(pfd.fileDescriptor).use { fis ->
                            FileStreamCodec.computeFileFingerprint(fis.channel, source.byteSize)
                        }
                    }
                }
            }
        }.onFailure { err ->
            AppLogger.warn("FileTransferStore", "Failed to compute fingerprint for ${source.fileName}: ${err.message}")
        }.getOrNull()
    }

    private fun releaseDroppedUriPermissions(
        dropped: List<FileTransferItem>,
        kept: List<FileTransferItem>
    ) {
        val ctx = context ?: return
        if (dropped.isEmpty()) return
        val keptUris = kept.asSequence().map { it.localUri }.filter { it.isNotBlank() }.toHashSet()
        val candidateUris = dropped.asSequence()
            .filter { !it.isIncoming && it.localUri.isNotBlank() && it.localUri !in keptUris }
            .map { it.localUri }
            .toSet()
        if (candidateUris.isEmpty()) return

        runCatching {
            val resolver = ctx.contentResolver
            for (perm in resolver.persistedUriPermissions) {
                if (perm.isReadPermission && perm.uri.toString() in candidateUris) {
                    runCatching {
                        resolver.releasePersistableUriPermission(perm.uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
                    }
                }
            }
        }
    }

    fun openIncomingFileSink(rawFileName: String?, mime: String, transferId: String): IncomingFileSink {
        val ctx = requireContext()
        val safeName = ClipboardPayload.sanitizeFileName(rawFileName)
        val resolvedMime = mime.ifBlank { guessMimeFromName(safeName) }

        val mediaSink = runCatching {
            val resolver = ctx.contentResolver
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, safeName)
                put(MediaStore.Downloads.MIME_TYPE, resolvedMime)
                put(MediaStore.Downloads.RELATIVE_PATH, "${Environment.DIRECTORY_DOWNLOADS}/ClipSync")
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val uri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                ?: error("MediaStore insert returned null")
            val rawOut = try {
                resolver.openOutputStream(uri) ?: error("Unable to open MediaStore output stream")
            } catch (t: Throwable) {
                runCatching { resolver.delete(uri, null, null) }
                throw t
            }
            val bufferedOut = BufferedOutputStream(rawOut, 256 * 1024)

            object : IncomingFileSink {
                @Volatile
                private var closed = false

                override val outputStream: OutputStream = bufferedOut

                override fun commit(): Pair<String, String> {
                    if (!closed) {
                        closed = true
                        bufferedOut.flush()
                        bufferedOut.close()
                    }
                    val done = ContentValues().apply { put(MediaStore.Downloads.IS_PENDING, 0) }
                    resolver.update(uri, done, null, null)
                    val actualName = queryDisplayName(uri) ?: safeName
                    return Pair(actualName, uri.toString())
                }

                override fun abort() {
                    if (!closed) {
                        closed = true
                        runCatching { bufferedOut.close() }
                    }
                    runCatching { resolver.delete(uri, null, null) }
                }
            }
        }.getOrNull()

        if (mediaSink != null) return mediaSink

        // Fallback: streaming write to a .clipsync.part temp file in app-private storage, atomic rename on commit
        fallbackDir.mkdirs()
        val safeId = ClipboardPayload.sanitizeFileName(transferId)
        val partFile = File(fallbackDir, ".$safeId-${UUID.randomUUID().toString().take(8)}.clipsync.part")
        val bufferedOut = BufferedOutputStream(FileOutputStream(partFile), 256 * 1024)

        return object : IncomingFileSink {
            @Volatile
            private var closed = false

            override val outputStream: OutputStream = bufferedOut

            override fun commit(): Pair<String, String> {
                if (!closed) {
                    closed = true
                    bufferedOut.flush()
                    bufferedOut.close()
                }
                val dot = safeName.lastIndexOf('.')
                val stem = if (dot > 0) safeName.substring(0, dot) else safeName
                val ext = if (dot > 0) safeName.substring(dot) else ""
                var target = File(fallbackDir, safeName)
                var idx = 1
                while (target.exists()) {
                    target = File(fallbackDir, "$stem ($idx)$ext")
                    idx++
                }
                if (!partFile.renameTo(target)) {
                    partFile.copyTo(target, overwrite = false)
                    partFile.delete()
                }
                val providerUri = FileProvider.getUriForFile(ctx, "${ctx.packageName}.fileprovider", target)
                return Pair(target.name, providerUri.toString())
            }

            override fun abort() {
                if (!closed) {
                    closed = true
                    runCatching { bufferedOut.close() }
                }
                runCatching { if (partFile.exists()) partFile.delete() }
            }
        }
    }

    fun saveIncomingFile(rawFileName: String?, mime: String, bytes: ByteArray): Pair<String, String> {
        val sink = openIncomingFileSink(rawFileName, mime, UUID.randomUUID().toString().take(12))
        return try {
            sink.outputStream.write(bytes)
            sink.commit()
        } catch (t: Throwable) {
            sink.abort()
            throw t
        }
    }

    fun inspectFileUri(uri: Uri, preopenFd: Boolean = false): Result<LocalFileSource> {
        return runCatching {
            val resolver = requireContext().contentResolver
            val (queriedName, queriedSize) = queryDisplayNameAndSize(uri)
            val name = ClipboardPayload.sanitizeFileName(
                queriedName ?: uri.lastPathSegment?.substringAfterLast('/') ?: "file.bin"
            )
            val mime = resolver.getType(uri)?.takeIf { it.isNotBlank() } ?: guessMimeFromName(name)

            val pfd = if (preopenFd) resolver.openFileDescriptor(uri, "r") else null
            try {
                var size = queriedSize
                if (size <= 0L && pfd != null && pfd.statSize > 0L) {
                    size = pfd.statSize
                }
                if (size <= 0L) {
                    size = runCatching {
                        resolver.openAssetFileDescriptor(uri, "r")?.use { it.length } ?: -1L
                    }.getOrDefault(-1L)
                }
                if (size <= 0L) {
                    // Last-resort constant-memory streaming byte count for providers that omit SIZE
                    size = countStreamBytes(uri)
                }
                if (size <= 0L) {
                    error("无法发送空文件：$name")
                }

                LocalFileSource(
                    fileName = name,
                    mime = mime,
                    byteSize = size,
                    localUri = uri.toString(),
                    uri = uri,
                    preopenedPfd = pfd
                )
            } catch (t: Throwable) {
                runCatching { pfd?.close() }
                throw t
            }
        }
    }

    fun openInputStream(source: LocalFileSource): InputStream {
        val uriStr = source.localUri.trim()
        if (uriStr.startsWith("file:", ignoreCase = true)) {
            val file = parseLocalFileUri(uriStr)
                ?: error("无法读取所选文件：${source.fileName}")
            return FileInputStream(file)
        }
        val resolverStream = context?.let { ctx ->
            runCatching { ctx.contentResolver.openInputStream(source.uri) }.getOrNull()
        }
        if (resolverStream != null) return resolverStream

        val preopened = source.preopenedPfd
        if (preopened != null) {
            val dup = runCatching { preopened.dup() }.getOrNull()
            if (dup != null) {
                val fis = ParcelFileDescriptor.AutoCloseInputStream(dup)
                runCatching { fis.channel.position(0L) }
                return fis
            }
        }
        error("无法读取所选文件：${source.fileName}")
    }

    private fun countStreamBytes(uri: Uri): Long {
        var total = 0L
        requireContext().contentResolver.openInputStream(uri)?.use { input ->
            val buf = ByteArray(64 * 1024)
            while (true) {
                val n = input.read(buf)
                if (n <= 0) break
                total += n
            }
        } ?: error("无法打开所选文件")
        return total
    }

    private fun queryDisplayName(uri: Uri): String? = queryDisplayNameAndSize(uri).first

    private fun queryDisplayNameAndSize(uri: Uri): Pair<String?, Long> {
        return runCatching {
            requireContext().contentResolver.query(
                uri,
                arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE),
                null,
                null,
                null
            )?.use { c ->
                if (!c.moveToFirst()) return@use Pair(null, -1L)
                val nameIdx = c.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                val sizeIdx = c.getColumnIndex(OpenableColumns.SIZE)
                val name = if (nameIdx >= 0 && !c.isNull(nameIdx)) c.getString(nameIdx)?.takeIf { it.isNotBlank() } else null
                val size = if (sizeIdx >= 0 && !c.isNull(sizeIdx)) c.getLong(sizeIdx) else -1L
                Pair(name, size)
            } ?: Pair(null, -1L)
        }.getOrDefault(Pair(null, -1L))
    }

    companion object {
        const val DEFAULT_MAX_ITEMS = 100
        const val RECORDS_FILE_NAME = "file_transfers.json"
        const val PARTS_DIR_NAME = "incoming_parts"
        private const val PART_SUFFIX = ".clipsync.part"
        private const val RESUME_META_SUFFIX = ".clipsync.resume.json"

        fun formatSize(bytes: Long): String = when {
            bytes < 1024L -> "$bytes B"
            bytes < 1024L * 1024L -> String.format(Locale.US, "%.1f KB", bytes / 1024.0)
            bytes < 1024L * 1024L * 1024L -> String.format(Locale.US, "%.2f MB", bytes / (1024.0 * 1024.0))
            else -> String.format(Locale.US, "%.2f GB", bytes / (1024.0 * 1024.0 * 1024.0))
        }

        fun extensionBadge(fileName: String): String {
            val ext = fileName.substringAfterLast('.', "").uppercase(Locale.ROOT)
            if (ext.isBlank() || ext == fileName.uppercase(Locale.ROOT)) return "FILE"
            return if (ext.length > 5) ext.substring(0, 5) else ext
        }

        fun guessMimeFromName(fileName: String): String = when (fileName.substringAfterLast('.', "").lowercase(Locale.ROOT)) {
            "txt", "log", "md", "csv" -> "text/plain"
            "json" -> "application/json"
            "xml" -> "application/xml"
            "pdf" -> "application/pdf"
            "png" -> ProtocolConstants.MIME_IMAGE_PNG
            "jpg", "jpeg" -> ProtocolConstants.MIME_IMAGE_JPEG
            "webp" -> ProtocolConstants.MIME_IMAGE_WEBP
            "gif" -> "image/gif"
            "zip" -> "application/zip"
            "7z" -> "application/x-7z-compressed"
            "rar" -> "application/vnd.rar"
            "apk" -> "application/vnd.android.package-archive"
            "mp4" -> "video/mp4"
            "mkv" -> "video/x-matroska"
            "mov" -> "video/quicktime"
            "mp3" -> "audio/mpeg"
            "wav" -> "audio/wav"
            "flac" -> "audio/flac"
            "doc", "docx" -> "application/vnd.openxmlformats-officedocument.wordprocessingml.document"
            "xls", "xlsx" -> "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
            "ppt", "pptx" -> "application/vnd.openxmlformats-officedocument.presentationml.presentation"
            else -> ProtocolConstants.MIME_OCTET_STREAM
        }
    }
}
