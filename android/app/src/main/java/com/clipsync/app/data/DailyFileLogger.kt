package com.clipsync.app.data

import java.io.File
import java.io.FileOutputStream
import java.io.PrintWriter
import java.io.RandomAccessFile
import java.io.StringWriter
import java.nio.charset.StandardCharsets
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.TimeUnit

/**
 * Lightweight, privacy-safe daily file logger with automatic daily cleanup of previous days' logs
 * and a single-day size cap to prevent unbounded disk growth during error loops.
 */
class DailyFileLogger(
    val logDirectory: File,
    private val filePrefix: String = "clipsync",
    private val maxDailyBytes: Long = DEFAULT_MAX_DAILY_BYTES,
    enablePeriodicCleanup: Boolean = true,
    private val nowMillisProvider: () -> Long = { System.currentTimeMillis() },
    private val zoneId: ZoneId = ZoneId.systemDefault()
) {
    companion object {
        const val DEFAULT_MAX_DAILY_BYTES: Long = 10L * 1024L * 1024L
        private const val TAIL_KEEP_BYTES: Int = 2 * 1024 * 1024
        private val DATE_FMT: DateTimeFormatter = DateTimeFormatter.ofPattern("yyyy-MM-dd")
        private val TS_FMT: DateTimeFormatter = DateTimeFormatter.ofPattern("yyyy-MM-dd HH:mm:ss.SSS")
    }

    private val effectiveMaxBytes = maxOf(64L * 1024L, maxDailyBytes)
    private val gate = Any()
    private var lastCleanupDate: LocalDate? = null

    @Volatile
    private var closed = false

    private val scheduler: ScheduledExecutorService? = if (enablePeriodicCleanup) {
        Executors.newSingleThreadScheduledExecutor { r ->
            Thread(r, "ClipSync-LogCleanup").apply { isDaemon = true }
        }.also { exec ->
            exec.scheduleAtFixedRate({ cleanupOldLogs() }, 1L, 1L, TimeUnit.HOURS)
        }
    } else {
        null
    }

    init {
        synchronized(gate) {
            runCatching {
                logDirectory.mkdirs()
                cleanupOldLogsLocked(currentDate(nowMillisProvider()))
            }
        }
    }

    fun getLogFile(date: LocalDate): File =
        File(logDirectory, "$filePrefix-${date.format(DATE_FMT)}.log")

    fun getTodayLogFile(): File =
        getLogFile(currentDate(nowMillisProvider()))

    fun info(tag: String, message: String) = write("INFO", tag, message, null)
    fun warn(tag: String, message: String, throwable: Throwable? = null) = write("WARN", tag, message, throwable)
    fun error(tag: String, message: String, throwable: Throwable? = null) = write("ERROR", tag, message, throwable)

    fun write(level: String, tag: String, message: String, throwable: Throwable? = null) {
        if (closed) return
        val nowMs = nowMillisProvider()
        val zdt = Instant.ofEpochMilli(nowMs).atZone(zoneId)
        val today = zdt.toLocalDate()
        val line = formatLine(zdt.format(TS_FMT), level, tag, message, throwable)

        synchronized(gate) {
            if (closed) return
            runCatching {
                if (!logDirectory.exists()) logDirectory.mkdirs()
                if (today != lastCleanupDate) {
                    cleanupOldLogsLocked(today)
                }
                appendLineWithCapLocked(getLogFile(today), line, zdt.format(TS_FMT))
            }
        }
    }

    fun cleanupOldLogs(): Int {
        val today = currentDate(nowMillisProvider())
        synchronized(gate) {
            if (closed) return 0
            return cleanupOldLogsLocked(today)
        }
    }

    fun close() {
        synchronized(gate) {
            if (closed) return
            closed = true
        }
        scheduler?.shutdownNow()
    }

    private fun currentDate(nowMs: Long): LocalDate =
        Instant.ofEpochMilli(nowMs).atZone(zoneId).toLocalDate()

    private fun cleanupOldLogsLocked(today: LocalDate): Int {
        lastCleanupDate = today
        var deleted = 0
        val files = logDirectory.listFiles() ?: return 0
        val prefixWithDash = "$filePrefix-"
        for (file in files) {
            if (!file.isFile || !file.name.endsWith(".log", ignoreCase = true)) continue
            val parsedDate = parseLogDate(file.name, prefixWithDash)
            val isExpired = if (parsedDate != null) {
                parsedDate.isBefore(today)
            } else {
                Instant.ofEpochMilli(file.lastModified()).atZone(zoneId).toLocalDate().isBefore(today)
            }
            if (isExpired && runCatching { file.delete() }.getOrDefault(false)) {
                deleted++
            }
        }
        return deleted
    }

    private fun appendLineWithCapLocked(file: File, line: String, timestamp: String) {
        val bytes = line.toByteArray(StandardCharsets.UTF_8)
        if (file.exists() && file.length() + bytes.size > effectiveMaxBytes) {
            trimLogFileLocked(file, timestamp)
        }
        FileOutputStream(file, true).use { fos ->
            fos.write(bytes)
            fos.flush()
        }
    }

    private fun trimLogFileLocked(file: File, timestamp: String) {
        try {
            val keep = minOf(TAIL_KEEP_BYTES.toLong(), effectiveMaxBytes / 2L).toInt()
            val tail: ByteArray
            RandomAccessFile(file, "r").use { raf ->
                val len = raf.length()
                val start = maxOf(0L, len - keep)
                val readLen = (len - start).toInt()
                raf.seek(start)
                tail = ByteArray(readLen)
                raf.readFully(tail)
            }

            val firstNewline = tail.indexOf('\n'.code.toByte())
            val offset = if (firstNewline >= 0 && firstNewline + 1 < tail.size) firstNewline + 1 else 0
            val marker = "[$timestamp] [WARN] [Logger] Daily log exceeded ${effectiveMaxBytes / (1024L * 1024L)} MB cap; trimmed older entries.\n"
                .toByteArray(StandardCharsets.UTF_8)

            FileOutputStream(file, false).use { fos ->
                fos.write(marker)
                fos.write(tail, offset, tail.size - offset)
                fos.flush()
            }
        } catch (_: Throwable) {
            runCatching { file.writeText("", StandardCharsets.UTF_8) }
        }
    }

    private fun parseLogDate(fileName: String, prefixWithDash: String): LocalDate? {
        if (!fileName.startsWith(prefixWithDash, ignoreCase = true) ||
            !fileName.endsWith(".log", ignoreCase = true)
        ) return null
        val datePart = fileName.substring(prefixWithDash.length, fileName.length - 4)
        return runCatching { LocalDate.parse(datePart, DATE_FMT) }.getOrNull()
    }

    private fun formatLine(
        timestamp: String,
        level: String,
        tag: String,
        message: String,
        throwable: Throwable?
    ): String {
        val sb = StringBuilder(160)
        sb.append('[').append(timestamp).append("] ")
        sb.append('[').append(level).append("] ")
        sb.append('[').append(tag).append("] ")
        sb.append(message)
        if (throwable != null) {
            sb.append(" | ").append(throwable.javaClass.simpleName).append(": ").append(throwable.message ?: "")
            val sw = StringWriter()
            throwable.printStackTrace(PrintWriter(sw))
            sb.append('\n').append(sw.toString().trimEnd())
        }
        sb.append('\n')
        return sb.toString()
    }
}
