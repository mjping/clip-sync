package com.clipsync.app.data

import android.content.Context
import android.util.Log
import java.io.File

object AppLogger {
    @Volatile
    private var logger: DailyFileLogger? = null

    @Volatile
    private var crashHandlerInstalled = false

    fun init(context: Context) {
        if (logger != null) return
        val logDir = File(context.applicationContext.filesDir, "logs")
        val instance = DailyFileLogger(logDir, filePrefix = "clipsync", enablePeriodicCleanup = true)
        logger = instance
        installCrashHandler()
        info("App", "ClipSync Android started. logDir=${logDir.absolutePath}")
    }

    fun getTodayLogFile(): File? {
        val inst = logger ?: return null
        val file = inst.getTodayLogFile()
        if (!file.exists()) {
            inst.info("App", "Log file requested by user.")
        }
        return file
    }

    fun info(tag: String, message: String) {
        Log.i("ClipSync-$tag", message)
        logger?.info(tag, message)
    }

    fun warn(tag: String, message: String, throwable: Throwable? = null) {
        if (throwable != null) Log.w("ClipSync-$tag", message, throwable)
        else Log.w("ClipSync-$tag", message)
        logger?.warn(tag, message, throwable)
    }

    fun error(tag: String, message: String, throwable: Throwable? = null) {
        if (throwable != null) Log.e("ClipSync-$tag", message, throwable)
        else Log.e("ClipSync-$tag", message)
        logger?.error(tag, message, throwable)
    }

    private fun installCrashHandler() {
        if (crashHandlerInstalled) return
        crashHandlerInstalled = true
        val previous = Thread.getDefaultUncaughtExceptionHandler()
        Thread.setDefaultUncaughtExceptionHandler { thread, throwable ->
            runCatching {
                logger?.error("Crash", "Uncaught exception on thread=${thread.name}", throwable)
            }
            previous?.uncaughtException(thread, throwable)
        }
    }
}
