package com.clipsync.app.clipboard

import android.annotation.SuppressLint
import android.content.AttributionSource
import android.content.Context
import android.content.ContextWrapper
import android.os.Binder
import android.os.Build
import android.os.Bundle
import android.os.IBinder
import android.os.Looper
import android.os.Process
import android.util.Log
import androidx.annotation.RequiresApi
import com.clipsync.app.BuildConfig
import com.clipsync.app.IClipboardEventCallback
import com.clipsync.app.IClipboardMonitorService
import org.lsposed.hiddenapibypass.HiddenApiBypass
import java.io.BufferedReader
import java.io.File
import java.io.InputStreamReader
import java.lang.reflect.Method
import java.net.InetAddress
import java.net.ServerSocket
import java.security.MessageDigest
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.system.exitProcess

/**
 * Standalone privileged clipboard daemon executed via `app_process` under UID 2000 (shell) or UID 0 (root).
 * Shared by both built-in Wireless ADB and PC ADB activation modes — zero Shizuku dependency.
 *
 * Security model:
 * - Delivers its IClipboardMonitorService Binder directly to ClipSync's PrivilegedBridgeProvider
 *   via hidden IActivityManager.getContentProviderExternal + IContentProvider.call.
 * - ClipSync enforces Binder.getCallingUid() == SHELL_UID (2000) || ROOT_UID (0).
 * - If ClipSync's UI process restarts while this daemon is still alive, ClipSync knocks on a
 *   loopback-only doorbell port with a 256-bit secret token to ask this daemon to re-push its Binder.
 *   No clipboard content ever crosses TCP.
 */
object PrivilegedClipboardDaemon {

    const val TAG = "ClipSyncPrivDaemon"
    const val PROVIDER_AUTHORITY = "com.clipsync.app.privileged"
    const val METHOD_REGISTER_DAEMON = "register_daemon"
    const val EXTRA_MONITOR_BINDER = "monitor_binder"
    const val EXTRA_DAEMON_UID = "daemon_uid"
    const val EXTRA_DAEMON_PID = "daemon_pid"
    const val EXTRA_REATTACH_PORT = "reattach_port"
    const val EXTRA_LAUNCH_SOURCE = "launch_source"
    const val EXTRA_APP_VERSION_CODE = "app_version_code"
    const val EXTRA_REATTACH_TOKEN = "reattach_token"
    const val LOG_FILE_PATH = "/data/local/tmp/clipsync_daemon.log"

    private val shuttingDown = AtomicBoolean(false)

    @Volatile
    private var reattachToken: String = ""

    @Volatile
    private var doorbellSocket: ServerSocket? = null

    @JvmStatic
    fun main(args: Array<String>) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            runCatching { HiddenApiBypass.addHiddenApiExemptions("") }
        }

        val launchSource = parseSourceArg(args)
        val uid = Process.myUid()
        val pid = Process.myPid()

        if (uid != Process.SHELL_UID && uid != Process.ROOT_UID) {
            reportStatus("CLIPSYNC_DAEMON_ERROR invalid_uid=$uid (must run via ADB shell or root)")
            exitProcess(2)
        }

        try {
            Looper.prepareMainLooper()
            val daemonContext = createDaemonContext(uid)
            val doorbell = ServerSocket(0, 8, InetAddress.getByName("127.0.0.1"))
            doorbellSocket = doorbell
            val doorbellPort = doorbell.localPort

            val service = DaemonClipboardService(
                context = daemonContext,
                modeDisplayName = if (launchSource == "wireless_adb") "内置无线调试" else "电脑 ADB",
                onDestroyRequested = { terminateDaemon() }
            )

            val attached = deliverBinderWithRetries(
                binder = service,
                uid = uid,
                pid = pid,
                doorbellPort = doorbellPort,
                launchSource = launchSource
            )
            if (!attached) {
                reportStatus("CLIPSYNC_DAEMON_ERROR attach_failed (ClipSync app not installed or provider unreachable)")
                terminateDaemon(exitCode = 3)
                return
            }

            startDoorbellLoop(doorbell, service, uid, pid, doorbellPort, launchSource)
            reportStatus("CLIPSYNC_DAEMON_READY uid=$uid pid=$pid port=$doorbellPort source=$launchSource")

            Looper.loop()
        } catch (t: Throwable) {
            Log.e(TAG, "Fatal error in PrivilegedClipboardDaemon", t)
            reportStatus("CLIPSYNC_DAEMON_ERROR ${t.javaClass.simpleName}: ${t.message}")
            terminateDaemon(exitCode = 1)
        }
    }

    private fun parseSourceArg(args: Array<String>): String {
        for (arg in args) {
            if (arg.startsWith("--source=")) {
                val value = arg.removePrefix("--source=").trim()
                if (value == "wireless_adb" || value == "pc_adb") return value
            }
        }
        return "pc_adb"
    }

    @SuppressLint("PrivateApi")
    private fun createDaemonContext(uid: Int): Context {
        val atClass = Class.forName("android.app.ActivityThread")
        val activityThread = atClass.getMethod("systemMain").invoke(null)
            ?: error("ActivityThread.systemMain() returned null")
        val sysContext = atClass.getMethod("getSystemContext").invoke(activityThread) as? Context
            ?: error("ActivityThread.getSystemContext() returned null")

        if (uid == Process.ROOT_UID) {
            return sysContext
        }

        val shellPkg = "com.android.shell"
        val pkgCtx = runCatching {
            sysContext.createPackageContext(shellPkg, Context.CONTEXT_IGNORE_SECURITY)
        }.getOrNull()
        if (pkgCtx != null && pkgCtx.packageName == shellPkg) {
            return pkgCtx
        }

        return ShellContextWrapper(sysContext, shellPkg, uid)
    }

    private class ShellContextWrapper(
        base: Context,
        private val shellPkg: String,
        private val uid: Int
    ) : ContextWrapper(base) {
        override fun getPackageName(): String = shellPkg
        override fun getOpPackageName(): String = shellPkg

        @RequiresApi(Build.VERSION_CODES.S)
        override fun getAttributionSource(): AttributionSource {
            return AttributionSource.Builder(uid)
                .setPackageName(shellPkg)
                .build()
        }
    }

    private fun deliverBinderWithRetries(
        binder: IBinder,
        uid: Int,
        pid: Int,
        doorbellPort: Int,
        launchSource: String
    ): Boolean {
        val delaysMs = longArrayOf(0L, 350L, 700L, 1_100L, 1_500L)
        var lastError: Throwable? = null
        for (delayMs in delaysMs) {
            if (delayMs > 0L) {
                runCatching { Thread.sleep(delayMs) }
            }
            try {
                val reply = invokeProviderRegister(binder, uid, pid, doorbellPort, launchSource)
                val token = reply?.getString(EXTRA_REATTACH_TOKEN).orEmpty()
                if (token.isNotBlank()) {
                    reattachToken = token
                    return true
                }
            } catch (t: Throwable) {
                lastError = t
                Log.w(TAG, "Binder delivery attempt failed: ${t.javaClass.simpleName}: ${t.message}")
            }
        }
        if (lastError != null) {
            Log.e(TAG, "All Binder delivery attempts failed", lastError)
        }
        return false
    }

    @SuppressLint("PrivateApi")
    private fun invokeProviderRegister(
        monitorBinder: IBinder,
        uid: Int,
        pid: Int,
        doorbellPort: Int,
        launchSource: String
    ): Bundle? {
        val callingPkg = if (uid == Process.ROOT_UID) "android" else "com.android.shell"
        val am = resolveActivityManager()
        val token = Binder()
        val holder = acquireContentProviderExternal(am, PROVIDER_AUTHORITY, 0, token, callingPkg)
            ?: error("getContentProviderExternal returned null for $PROVIDER_AUTHORITY")
        try {
            val providerField = holder.javaClass.getField("provider")
            val provider = providerField.get(holder)
                ?: error("ContentProviderHolder.provider is null")

            val extras = Bundle().apply {
                putBinder(EXTRA_MONITOR_BINDER, monitorBinder)
                putInt(EXTRA_DAEMON_UID, uid)
                putInt(EXTRA_DAEMON_PID, pid)
                putInt(EXTRA_REATTACH_PORT, doorbellPort)
                putString(EXTRA_LAUNCH_SOURCE, launchSource)
                putInt(EXTRA_APP_VERSION_CODE, BuildConfig.VERSION_CODE)
            }
            return invokeIContentProviderCall(
                provider = provider,
                callingPkg = callingPkg,
                uid = uid,
                authority = PROVIDER_AUTHORITY,
                method = METHOD_REGISTER_DAEMON,
                arg = null,
                extras = extras
            )
        } finally {
            releaseContentProviderExternal(am, PROVIDER_AUTHORITY, token, 0)
        }
    }

    @SuppressLint("PrivateApi")
    private fun resolveActivityManager(): Any {
        val amClass = Class.forName("android.app.ActivityManager")
        val getService = amClass.getMethod("getService")
        return getService.invoke(null) ?: error("ActivityManager.getService() returned null")
    }

    private fun acquireContentProviderExternal(
        am: Any,
        authority: String,
        userId: Int,
        token: IBinder,
        tag: String
    ): Any? {
        val methods = am.javaClass.methods.filter { it.name == "getContentProviderExternal" }
        var lastError: Throwable? = null
        for (m in methods.sortedByDescending { it.parameterTypes.size }) {
            val p = m.parameterTypes
            val args: Array<Any?> = when {
                p.size == 4 &&
                    p[0] == String::class.java &&
                    p[1] == Int::class.javaPrimitiveType &&
                    IBinder::class.java.isAssignableFrom(p[2]) &&
                    p[3] == String::class.java ->
                    arrayOf(authority, userId, token, tag)
                p.size == 3 &&
                    p[0] == String::class.java &&
                    p[1] == Int::class.javaPrimitiveType &&
                    IBinder::class.java.isAssignableFrom(p[2]) ->
                    arrayOf(authority, userId, token)
                else -> continue
            }
            try {
                return m.invoke(am, *args)
            } catch (t: Throwable) {
                lastError = t
            }
        }
        throw IllegalStateException("No compatible getContentProviderExternal found", lastError)
    }

    private fun releaseContentProviderExternal(am: Any, authority: String, token: IBinder, userId: Int) {
        val asUserMethods = am.javaClass.methods.filter { it.name == "removeContentProviderExternalAsUser" }
        for (m in asUserMethods) {
            val p = m.parameterTypes
            if (p.size == 3 &&
                p[0] == String::class.java &&
                IBinder::class.java.isAssignableFrom(p[1]) &&
                p[2] == Int::class.javaPrimitiveType
            ) {
                if (runCatching { m.invoke(am, authority, token, userId) }.isSuccess) return
            }
        }
        val legacyMethods = am.javaClass.methods.filter { it.name == "removeContentProviderExternal" }
        for (m in legacyMethods) {
            val p = m.parameterTypes
            if (p.size == 2 &&
                p[0] == String::class.java &&
                IBinder::class.java.isAssignableFrom(p[1])
            ) {
                if (runCatching { m.invoke(am, authority, token) }.isSuccess) return
            }
        }
    }

    private fun invokeIContentProviderCall(
        provider: Any,
        callingPkg: String,
        uid: Int,
        authority: String,
        method: String,
        arg: String?,
        extras: Bundle
    ): Bundle? {
        val callMethods = provider.javaClass.methods.filter { it.name == "call" }
        var lastError: Throwable? = null
        // Prefer AttributionSource-based signature on Android 12+ (API 31+)
        val prioritized = callMethods.sortedByDescending { m ->
            val p = m.parameterTypes
            when {
                Build.VERSION.SDK_INT >= Build.VERSION_CODES.S &&
                    p.isNotEmpty() && p[0].name == "android.content.AttributionSource" -> 100 + p.size
                else -> p.size
            }
        }
        for (m in prioritized) {
            val args = buildProviderCallArgs(m, callingPkg, uid, authority, method, arg, extras) ?: continue
            try {
                return m.invoke(provider, *args) as? Bundle
            } catch (t: Throwable) {
                lastError = t
            }
        }
        throw IllegalStateException("No compatible IContentProvider.call found", lastError)
    }

    private fun buildProviderCallArgs(
        m: Method,
        callingPkg: String,
        uid: Int,
        authority: String,
        method: String,
        arg: String?,
        extras: Bundle
    ): Array<Any?>? {
        val p = m.parameterTypes
        return when {
            // API 31+ (Android 12-15+): call(AttributionSource, String authority, String method, String arg, Bundle extras)
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.S &&
                p.size == 5 &&
                p[0].name == "android.content.AttributionSource" &&
                p[1] == String::class.java &&
                p[2] == String::class.java &&
                p[3] == String::class.java &&
                p[4] == Bundle::class.java -> {
                val attr = AttributionSource.Builder(uid)
                    .setPackageName(callingPkg)
                    .build()
                arrayOf(attr, authority, method, arg, extras)
            }
            // API 30 (Android 11): call(String callingPkg, String attributionTag, String authority, String method, String arg, Bundle extras)
            p.size == 6 &&
                p[0] == String::class.java &&
                p[1] == String::class.java &&
                p[2] == String::class.java &&
                p[3] == String::class.java &&
                p[4] == String::class.java &&
                p[5] == Bundle::class.java ->
                arrayOf(callingPkg, null, authority, method, arg, extras)
            // API 29 (Android 10): call(String callingPkg, String authority, String method, String arg, Bundle extras)
            p.size == 5 &&
                p[0] == String::class.java &&
                p[1] == String::class.java &&
                p[2] == String::class.java &&
                p[3] == String::class.java &&
                p[4] == Bundle::class.java ->
                arrayOf(callingPkg, authority, method, arg, extras)
            // Fallback 4-arg: call(String callingPkg, String method, String arg, Bundle extras)
            p.size == 4 &&
                p[0] == String::class.java &&
                p[1] == String::class.java &&
                p[2] == String::class.java &&
                p[3] == Bundle::class.java ->
                arrayOf(callingPkg, method, arg, extras)
            else -> null
        }
    }

    private fun startDoorbellLoop(
        server: ServerSocket,
        service: IBinder,
        uid: Int,
        pid: Int,
        doorbellPort: Int,
        launchSource: String
    ) {
        Thread({
            while (!shuttingDown.get() && !server.isClosed) {
                val client = runCatching { server.accept() }.getOrNull() ?: continue
                runCatching {
                    client.use { sock ->
                        sock.soTimeout = 3_000
                        val reader = BufferedReader(InputStreamReader(sock.getInputStream(), Charsets.UTF_8))
                        val line = reader.readLine()?.trim().orEmpty()
                        val parts = line.split(' ', limit = 2)
                        val cmd = parts.getOrNull(0).orEmpty()
                        val suppliedToken = parts.getOrNull(1).orEmpty()
                        val expectedToken = reattachToken
                        val tokenMatches = expectedToken.isNotBlank() &&
                            suppliedToken.isNotBlank() &&
                            MessageDigest.isEqual(
                                expectedToken.toByteArray(Charsets.UTF_8),
                                suppliedToken.toByteArray(Charsets.UTF_8)
                            )
                        if (!tokenMatches) {
                            sock.getOutputStream().write("ERR\n".toByteArray(Charsets.UTF_8))
                            return@use
                        }

                        when (cmd) {
                            "PING" -> {
                                sock.getOutputStream().write("PONG $pid $uid\n".toByteArray(Charsets.UTF_8))
                            }
                            "REATTACH" -> {
                                sock.getOutputStream().write("OK\n".toByteArray(Charsets.UTF_8))
                                sock.getOutputStream().flush()
                                Thread {
                                    deliverBinderWithRetries(service, uid, pid, doorbellPort, launchSource)
                                }.start()
                            }
                            "SHUTDOWN" -> {
                                sock.getOutputStream().write("BYE\n".toByteArray(Charsets.UTF_8))
                                sock.getOutputStream().flush()
                                terminateDaemon(exitCode = 0)
                            }
                            else -> {
                                sock.getOutputStream().write("ERR\n".toByteArray(Charsets.UTF_8))
                            }
                        }
                    }
                }
            }
        }, "ClipSyncDoorbell").apply {
            isDaemon = true
            start()
        }
    }

    private fun terminateDaemon(exitCode: Int = 0) {
        if (!shuttingDown.compareAndSet(false, true)) return
        runCatching { doorbellSocket?.close() }
        Thread {
            runCatching { Thread.sleep(80L) }
            exitProcess(exitCode)
        }.apply {
            isDaemon = true
            start()
        }
    }

    private fun reportStatus(line: String) {
        println(line)
        Log.i(TAG, line)
        runCatching {
            File(LOG_FILE_PATH).writeText("$line\n", Charsets.UTF_8)
        }
    }

    /**
     * Binder implementation hosted by PrivilegedClipboardDaemon.
     * Unlike ShizukuClipboardUserService, host app death only pauses monitoring so the daemon
     * survives app restarts and can be reattached via authenticated loopback doorbell.
     */
    private class DaemonClipboardService(
        context: Context,
        modeDisplayName: String,
        private val onDestroyRequested: () -> Unit
    ) : IClipboardMonitorService.Stub() {
        private val callbackGate = Any()

        @Volatile
        private var callback: IClipboardEventCallback? = null

        @Volatile
        private var linkedCallbackBinder: IBinder? = null

        private val core = PrivilegedClipboardCore(
            context = context,
            tag = TAG,
            modeDisplayName = modeDisplayName,
            callbackProvider = { callback }
        )

        private val hostDeathRecipient = IBinder.DeathRecipient {
            Log.i(TAG, "Host app process died; pausing daemon monitoring and awaiting reattach.")
            synchronized(callbackGate) {
                linkedCallbackBinder = null
                callback = null
            }
            core.stopMonitoring(emitStatus = false)
        }

        override fun startMonitoring(callback: IClipboardEventCallback?) {
            synchronized(callbackGate) {
                linkedCallbackBinder?.let { old ->
                    runCatching { old.unlinkToDeath(hostDeathRecipient, 0) }
                }
                linkedCallbackBinder = null
                this.callback = callback
                val binder = callback?.asBinder()
                if (binder != null) {
                    runCatching {
                        binder.linkToDeath(hostDeathRecipient, 0)
                        linkedCallbackBinder = binder
                    }.onFailure {
                        this.callback = null
                        return
                    }
                }
            }
            if (callback != null) {
                core.startMonitoring()
            }
        }

        override fun stopMonitoring() {
            core.stopMonitoring(emitStatus = true)
        }

        override fun pullCurrentNow() {
            core.pullCurrentNow()
        }

        override fun destroy() {
            synchronized(callbackGate) {
                linkedCallbackBinder?.let { old ->
                    runCatching { old.unlinkToDeath(hostDeathRecipient, 0) }
                }
                linkedCallbackBinder = null
                callback = null
            }
            core.shutdownNow()
            onDestroyRequested()
        }
    }
}
