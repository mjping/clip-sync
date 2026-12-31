package com.clipsync.app

import com.clipsync.app.data.FileTransferItem
import com.clipsync.app.data.FileTransferStore
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

/**
 * Android 文件传输记录本地持久化、重启中断归一化与高频进度防写盘单元测试。
 */
class FileTransferStoreTest {

    private fun withTempDir(block: (File) -> Unit) {
        val dir = File(System.getProperty("java.io.tmpdir"), "clipsync-file-store-${System.nanoTime()}").apply { mkdirs() }
        try {
            block(dir)
        } finally {
            dir.deleteRecursively()
        }
    }

    private fun sampleItem(
        id: String,
        isIncoming: Boolean = true,
        isInProgress: Boolean = false,
        transport: String = "局域网",
        status: String = "已存至 Download/ClipSync",
        localUri: String = "content://downloads/$id"
    ) = FileTransferItem(
        eventId = id,
        timeMillis = 1_700_000_000_000L,
        isIncoming = isIncoming,
        fileName = "$id.pdf",
        mime = "application/pdf",
        senderName = if (isIncoming) "OfficePC" else "发给 OfficePC",
        localUri = localUri,
        byteSize = 4096L,
        transportLabel = transport,
        statusLabel = status,
        isInProgress = isInProgress
    )

    @Test
    fun persistedRecords_surviveProcessRestartWithFullTerminalState() = withTempDir { dir ->
        val fallbackDir = File(dir, "received_files")
        val recordsFile = File(dir, FileTransferStore.RECORDS_FILE_NAME)

        val store = FileTransferStore(context = null, fallbackDir = fallbackDir, recordsFile = recordsFile)
        store.add(sampleItem("t1", isIncoming = true, isInProgress = true, status = "接收中 0%", localUri = ""))
        store.markCompleted("t1", "report.pdf", "content://downloads/report", "局域网", "已存至 Download/ClipSync")
        store.add(sampleItem("t2", isIncoming = false, isInProgress = true, status = "发送中 0%"))
        store.markFailed("t2", "中转", "连接中断")
        store.add(sampleItem("t3", isIncoming = false, isInProgress = true, status = "发送中 0%"))
        store.markCancelled("t3", "已取消", "局域网")

        assertTrue(recordsFile.exists())

        val reloaded = FileTransferStore(context = null, fallbackDir = fallbackDir, recordsFile = recordsFile)
        val items = reloaded.items.value
        assertEquals(listOf("t3", "t2", "t1"), items.map { it.eventId })

        val completed = items.first { it.eventId == "t1" }
        assertEquals("report.pdf", completed.fileName)
        assertEquals("content://downloads/report", completed.localUri)
        assertEquals(4096L, completed.transferredBytes)
        assertEquals(100, completed.progressPercent)
        assertTrue(completed.canOpenFile)

        val failed = items.first { it.eventId == "t2" }
        assertTrue(failed.isError)
        assertFalse(failed.canOpenFile)

        val cancelled = items.first { it.eventId == "t3" }
        assertTrue(cancelled.isCancelled)
        assertFalse(cancelled.isError)
        assertFalse(cancelled.canOpenFile)
    }

    @Test
    fun coldStart_normalizesStaleInProgressTransfersAndPersistsCleanup() = withTempDir { dir ->
        val fallbackDir = File(dir, "received_files")
        val recordsFile = File(dir, FileTransferStore.RECORDS_FILE_NAME)

        val first = FileTransferStore(context = null, fallbackDir = fallbackDir, recordsFile = recordsFile)
        first.add(sampleItem("in-1", isIncoming = true, isInProgress = true, transport = "局域网", status = "接收中 30%", localUri = ""))
        first.add(sampleItem("out-1", isIncoming = false, isInProgress = true, transport = "准备中", status = "等待对端响应..."))

        val restarted = FileTransferStore(context = null, fallbackDir = fallbackDir, recordsFile = recordsFile)
        val items = restarted.items.value
        assertEquals(2, items.size)

        val outItem = items.first { it.eventId == "out-1" }
        assertFalse(outItem.isInProgress)
        assertTrue(outItem.isError)
        assertFalse(outItem.isCancelled)
        assertEquals("", outItem.speedLabel)
        assertEquals("中断", outItem.transportLabel)
        assertEquals("发送中断", outItem.statusLabel)
        assertFalse(outItem.canOpenFile)

        val inItem = items.first { it.eventId == "in-1" }
        assertFalse(inItem.isInProgress)
        assertTrue(inItem.isError)
        assertEquals("局域网", inItem.transportLabel)
        assertEquals("接收中断", inItem.statusLabel)
        assertFalse(inItem.canOpenFile)

        // 归一化结果已回写磁盘且允许被 clearFinished 正常清除
        val persistedText = recordsFile.readText(Charsets.UTF_8)
        assertTrue(persistedText.contains("发送中断"))
        assertTrue(persistedText.contains("接收中断"))

        restarted.clearFinished()
        assertTrue(restarted.items.value.isEmpty())
    }

    @Test
    fun updateProgress_neverWritesToDiskUntilTerminalState() = withTempDir { dir ->
        val fallbackDir = File(dir, "received_files")
        val recordsFile = File(dir, FileTransferStore.RECORDS_FILE_NAME)

        val store = FileTransferStore(context = null, fallbackDir = fallbackDir, recordsFile = recordsFile)
        store.add(sampleItem("prog-1", isIncoming = true, isInProgress = true, status = "接收中 0%", localUri = ""))
        val initialDiskSnapshot = recordsFile.readText(Charsets.UTF_8)

        for (step in 1..20) {
            store.updateProgress("prog-1", step * 200L, 1024.0 * step, "局域网", "接收中 ${step * 5}%")
        }

        // 内存状态实时更新，但磁盘内容保持与 add 时完全一致
        assertEquals(4000L, store.items.value.first().transferredBytes)
        assertEquals(initialDiskSnapshot, recordsFile.readText(Charsets.UTF_8))

        store.markCompleted("prog-1", "done.pdf", "content://downloads/done", "局域网", "已存至 Download/ClipSync")
        val finalDiskSnapshot = recordsFile.readText(Charsets.UTF_8)
        assertTrue(finalDiskSnapshot.contains("done.pdf"))
        assertTrue(finalDiskSnapshot.contains("已存至 Download/ClipSync"))
    }

    @Test
    fun clearFinished_persistsRemovalAndKeepsInProgress() = withTempDir { dir ->
        val fallbackDir = File(dir, "received_files")
        val recordsFile = File(dir, FileTransferStore.RECORDS_FILE_NAME)

        val store = FileTransferStore(context = null, fallbackDir = fallbackDir, recordsFile = recordsFile)
        store.add(sampleItem("done-1", isIncoming = true, isInProgress = false))
        store.add(sampleItem("active-1", isIncoming = false, isInProgress = true, status = "发送中 40%"))
        store.clearFinished()

        assertEquals(listOf("active-1"), store.items.value.map { it.eventId })

        val reloaded = FileTransferStore(context = null, fallbackDir = fallbackDir, recordsFile = recordsFile)
        assertEquals(listOf("active-1"), reloaded.items.value.map { it.eventId })
        assertEquals("发送中断", reloaded.items.value.first().statusLabel)
    }

    @Test
    fun removeByEventId_removesSingleFinishedRecordAndProtectsInProgress() = withTempDir { dir ->
        val fallbackDir = File(dir, "received_files")
        val recordsFile = File(dir, FileTransferStore.RECORDS_FILE_NAME)

        val store = FileTransferStore(context = null, fallbackDir = fallbackDir, recordsFile = recordsFile)
        store.add(sampleItem("done-1", isIncoming = true, isInProgress = false))
        store.add(sampleItem("done-2", isIncoming = false, isInProgress = false))
        store.add(sampleItem("active-1", isIncoming = true, isInProgress = true, status = "接收中 50%", localUri = ""))

        assertFalse(store.removeByEventId(""))
        assertFalse(store.removeByEventId("missing"))
        assertFalse(store.removeByEventId("active-1"))
        assertTrue(store.removeByEventId("done-1"))
        assertFalse(store.removeByEventId("done-1"))

        assertEquals(listOf("active-1", "done-2"), store.items.value.map { it.eventId })

        val reloaded = FileTransferStore(context = null, fallbackDir = fallbackDir, recordsFile = recordsFile)
        assertEquals(listOf("active-1", "done-2"), reloaded.items.value.map { it.eventId })
    }

    @Test
    fun deleteRecord_optionallyDeletesLocalFileAndRespectsSharedReferences() = withTempDir { dir ->
        val fallbackDir = File(dir, "received_files").apply { mkdirs() }
        val recordsFile = File(dir, FileTransferStore.RECORDS_FILE_NAME)
        val keepFile = File(fallbackDir, "keep-me.pdf").apply { writeText("keep") }
        val deleteFile = File(fallbackDir, "delete-me.pdf").apply { writeText("gone") }
        val sharedFile = File(fallbackDir, "shared.pdf").apply { writeText("shared") }

        val store = FileTransferStore(context = null, fallbackDir = fallbackDir, recordsFile = recordsFile)
        val keepItem = sampleItem("f-keep", localUri = keepFile.toURI().toString())
        val deleteItem = sampleItem("f-del", localUri = deleteFile.toURI().toString())
        val shared1 = sampleItem("f-shared-1", localUri = sharedFile.toURI().toString())
        val shared2 = sampleItem("f-shared-2", localUri = sharedFile.toURI().toString())
        store.add(keepItem)
        store.add(deleteItem)
        store.add(shared1)
        store.add(shared2)

        assertTrue(store.canDeleteLocalFile(keepItem))
        assertTrue(store.canDeleteLocalFile(deleteItem))

        // 不勾选删除本地文件：仅移除记录
        val resKeep = store.deleteRecord("f-keep", deleteLocalFile = false)
        assertTrue(resKeep.removedRecord)
        assertFalse(resKeep.deletedLocalFile)
        assertTrue(keepFile.exists())

        // 勾选删除本地文件：同时删掉磁盘文件
        val resDel = store.deleteRecord("f-del", deleteLocalFile = true)
        assertTrue(resDel.removedRecord)
        assertTrue(resDel.deletedLocalFile)
        assertFalse(resDel.localFileDeleteFailed)
        assertFalse(deleteFile.exists())

        // 仍有其他记录引用同一文件时不误删，删除最后一条引用时再删
        val resShared1 = store.deleteRecord("f-shared-1", deleteLocalFile = true)
        assertTrue(resShared1.removedRecord)
        assertFalse(resShared1.deletedLocalFile)
        assertTrue(sharedFile.exists())

        val resShared2 = store.deleteRecord("f-shared-2", deleteLocalFile = true)
        assertTrue(resShared2.removedRecord)
        assertTrue(resShared2.deletedLocalFile)
        assertFalse(sharedFile.exists())

        // 发送记录绝不允许删除本地原文件（即便 deleteLocalFile=true 也仅删除传输记录）
        val outgoingFile = File(fallbackDir, "outgoing-source.pdf").apply { writeText("source") }
        val outgoingItem = sampleItem("f-out", isIncoming = false, localUri = outgoingFile.toURI().toString())
        store.add(outgoingItem)
        assertFalse(store.canDeleteLocalFile(outgoingItem))
        val resOut = store.deleteRecord("f-out", deleteLocalFile = true)
        assertTrue(resOut.removedRecord)
        assertFalse(resOut.deletedLocalFile)
        assertFalse(resOut.localFileDeleteFailed)
        assertTrue(outgoingFile.exists())
    }

    @Test
    fun maxItemsTrim_prefersDroppingFinishedItemsAndPersistsCap() = withTempDir { dir ->
        val fallbackDir = File(dir, "received_files")
        val recordsFile = File(dir, FileTransferStore.RECORDS_FILE_NAME)

        val store = FileTransferStore(context = null, fallbackDir = fallbackDir, recordsFile = recordsFile, maxItems = 3)
        store.add(sampleItem("inprog-old", isIncoming = true, isInProgress = true, status = "接收中 10%"))
        store.add(sampleItem("fin-1", isIncoming = true, isInProgress = false))
        store.add(sampleItem("fin-2", isIncoming = true, isInProgress = false))
        store.add(sampleItem("fin-3", isIncoming = true, isInProgress = false))

        assertEquals(listOf("fin-3", "fin-2", "inprog-old"), store.items.value.map { it.eventId })

        val reloaded = FileTransferStore(context = null, fallbackDir = fallbackDir, recordsFile = recordsFile, maxItems = 3)
        assertEquals(3, reloaded.items.value.size)
        assertEquals(listOf("fin-3", "fin-2", "inprog-old"), reloaded.items.value.map { it.eventId })
    }

    @Test
    fun corruptJsonAndOrphanPartFiles_areHandledSafelyOnStartup() = withTempDir { dir ->
        val fallbackDir = File(dir, "received_files").apply { mkdirs() }
        val recordsFile = File(dir, FileTransferStore.RECORDS_FILE_NAME)
        recordsFile.writeText("{ broken json !!!", Charsets.UTF_8)

        val orphanPart = File(fallbackDir, ".stale-1234.clipsync.part").apply { writeText("partial") }
        val realFile = File(fallbackDir, "keep.txt").apply { writeText("ok") }

        val store = FileTransferStore(context = null, fallbackDir = fallbackDir, recordsFile = recordsFile)
        assertTrue(store.items.value.isEmpty())
        assertFalse(orphanPart.exists())
        assertTrue(realFile.exists())
    }

    @Test
    fun clearFinishedWithResult_deletesOnlyUnreferencedReceivedFilesAndProtectsOutgoingAndInProgress() = withTempDir { dir ->
        val fallbackDir = File(dir, "received_files").apply { mkdirs() }
        val recordsFile = File(dir, FileTransferStore.RECORDS_FILE_NAME)

        val recvFileA = File(fallbackDir, "recv-a.txt").apply { writeText("a") }
        val recvFileDup = File(fallbackDir, "recv-dup.txt").apply { writeText("dup") }
        val recvFileInProg = File(fallbackDir, "recv-inprog.txt").apply { writeText("inprog") }
        val outSourceFile = File(fallbackDir, "outgoing-src.txt").apply { writeText("src") }

        val store = FileTransferStore(context = null, fallbackDir = fallbackDir, recordsFile = recordsFile)
        store.add(sampleItem("r-a", isIncoming = true, localUri = recvFileA.toURI().toString()))
        store.add(sampleItem("r-dup-1", isIncoming = true, localUri = recvFileDup.toURI().toString()))
        store.add(sampleItem("r-dup-2", isIncoming = true, localUri = recvFileDup.toURI().toString()))
        store.add(sampleItem("r-shared-fin", isIncoming = true, localUri = recvFileInProg.toURI().toString()))
        store.add(sampleItem("r-shared-inprog", isIncoming = true, isInProgress = true, status = "接收中 50%", localUri = recvFileInProg.toURI().toString()))
        store.add(sampleItem("out-fin", isIncoming = false, localUri = outSourceFile.toURI().toString()))

        // 可删已收到文件数：recvFileA + recvFileDup（去重后计 2 个，跳过发送原文件与仍被进行中任务引用的 recvFileInProg）
        assertEquals(2, store.countDeletableFinishedReceivedFiles())

        // 勾选删除本机已收到文件
        val res = store.clearFinishedWithResult(deleteLocalFiles = true)
        assertEquals(5, res.removedRecordCount)
        assertEquals(2, res.deletedLocalFileCount)
        assertEquals(0, res.failedLocalFileCount)

        // 仅进行中任务保留在列表中
        assertEquals(listOf("r-shared-inprog"), store.items.value.map { it.eventId })
        assertFalse(recvFileA.exists())
        assertFalse(recvFileDup.exists())
        assertTrue(recvFileInProg.exists())
        assertTrue(outSourceFile.exists())
    }
}
