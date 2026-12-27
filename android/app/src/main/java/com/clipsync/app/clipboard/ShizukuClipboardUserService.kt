package com.clipsync.app.clipboard

import android.annotation.SuppressLint
import android.content.ClipData
import android.content.Context
import android.content.IOnPrimaryClipChangedListener
import android.os.Build
import android.os.IBinder
import android.os.ParcelFileDescriptor
import android.os.Process
import android.util.Log
import com.clipsync.app.IClipboardEventCallback
import com.clipsync.app.IClipboardMonitorService
import com.clipsync.app.protocol.ProtocolConstants
import org.lsposed.hiddenapibypass.HiddenApiBypass
import java.io.ByteArrayOutputStream
import java.lang.reflect.Method
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.system.exitProcess

/**
 * Runs inside Shizuku's privileged process (UID 2000 / com.android.shell or root UID 0).
 * Dynamically adapts to Android 10..15+ IClipboard hidden Binder signatures and reads both
 * text and image content:// URIs with UID 2000 temporary URI permissions.
 */
class ShizukuClipboardUserService(private val context: Context) : IClipboardMonitorService.Stub() {

    private val tag = "ClipSyncUserSvc"
    private val worker = Executors.newSingleThreadExecutor()
    private val monitoring = AtomicBoolean(false)
    private val destroying = AtomicBoolean(false)
    private val callbackGate = Any()

    @Volatile
    private var callback: IClipboardEventCallback? = null

    @Volatile
    private var linkedCallbackBinder: IBinder? = null

    private val clientDeathRecipient = IBinder.DeathRecipient {
        Log.i(tag, "Host app process died; terminating Shizuku clipboard user service.")
        terminateProcess()
    }

    @Volatile
    private var clipboardService: Any? = null

    private var registeredListener: IOnPrimaryClipChangedListener? = null
    private var lastDispatchedSignature: String = ""
    private var lastDispatchedAtMs: Long = 0L

    private val callingPkg: String
        get() = if (Process.myUid() == 0) "android" else "com.android.shell"

    init {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            runCatching { HiddenApiBypass.addHiddenApiExemptions("") }
        }
    }

    override fun startMonitoring(callback: IClipboardEventCallback?) {
        updateCallbackLink(callback)
        if (callback == null) return

        worker.execute {
            try {
                if (monitoring.get()) {
                    safeStatus(true, "Shizuku 后台监听运行中 (UID ${Process.myUid()})")
                    return@execute
                }
                val svc = resolveClipboardService()
                clipboardService = svc

                val listener = object : IOnPrimaryClipChangedListener.Stub() {
                    override fun dispatchPrimaryClipChanged() {
                        worker.execute { readAndEmitClip() }
                    }
                }
                invokeAddListener(svc, listener)
                registeredListener = listener
                monitoring.set(true)
                safeStatus(true, "Shizuku 后台监听已激活 (UID ${Process.myUid()})")
            } catch (t: Throwable) {
                Log.e(tag, "Failed to start Shizuku clipboard monitoring", t)
                safeStatus(false, "Shizuku 注册监听失败: ${t.javaClass.simpleName}: ${t.message}")
            }
        }
    }

    override fun stopMonitoring() {
        worker.execute {
            unregisterInternal()
            safeStatus(false, "Shizuku 监听已停止")
        }
    }

    override fun pullCurrentNow() {
        worker.execute { readAndEmitClip(force = true) }
    }

    override fun destroy() {
        terminateProcess()
    }

    private fun updateCallbackLink(newCallback: IClipboardEventCallback?) {
        var alreadyDead = false
        synchronized(callbackGate) {
            linkedCallbackBinder?.let { old ->
                runCatching { old.unlinkToDeath(clientDeathRecipient, 0) }
            }
            linkedCallbackBinder = null
            callback = newCallback
            val newBinder = newCallback?.asBinder()
            if (newBinder != null) {
                try {
                    newBinder.linkToDeath(clientDeathRecipient, 0)
                    linkedCallbackBinder = newBinder
                } catch (_: Throwable) {
                    alreadyDead = true
                }
            }
        }
        if (alreadyDead) {
            terminateProcess()
        }
    }

    private fun terminateProcess() {
        if (!destroying.compareAndSet(false, true)) return
        synchronized(callbackGate) {
            linkedCallbackBinder?.let { old ->
                runCatching { old.unlinkToDeath(clientDeathRecipient, 0) }
            }
            linkedCallbackBinder = null
            callback = null
        }
        Thread {
            runCatching { unregisterInternal() }
            runCatching { worker.shutdownNow() }
            exitProcess(0)
        }.apply {
            isDaemon = true
            start()
        }
    }

    private fun unregisterInternal() {
        val svc = clipboardService
        val listener = registeredListener
        if (svc != null && listener != null) {
            runCatching { invokeRemoveListener(svc, listener) }
        }
        registeredListener = null
        monitoring.set(false)
    }

    private fun readAndEmitClip(force: Boolean = false) {
        val cb = callback ?: return
        try {
            val svc = clipboardService ?: resolveClipboardService().also { clipboardService = it }
            val clip = invokeGetPrimaryClip(svc) ?: return
            if (clip.itemCount <= 0) return

            val desc = clip.description
            val originEventId = desc?.extras?.getString(AndroidClipboardController.EXTRA_ORIGIN_EVENT_ID) ?: ""
            val item = clip.getItemAt(0)

            // 1. Check image URI first if MIME is image/*
            val uri = item.uri
            if (uri != null) {
                val uriStr = uri.toString()
                if (uriStr.contains("/synced_images/")) return

                val mime = resolveImageMime(desc, uriStr)
                if (mime != null) {
                    val sig = "img|$uriStr|${desc?.timestamp ?: 0L}"
                    val now = System.currentTimeMillis()
                    if (!force && sig == lastDispatchedSignature && now - lastDispatchedAtMs < 1500L) return

                    val bytes = readUriBounded(uri, ProtocolConstants.MAX_IMAGE_BYTES)
                    if (bytes == null) {
                        safeStatus(true, "剪贴板图片读取失败或超过 10MB 限制")
                        return
                    }
                    lastDispatchedSignature = sig
                    lastDispatchedAtMs = now
                    sendImageViaPipe(cb, mime, bytes, originEventId)
                    return
                }
            }

            // 2. Plain text / HTML rich text (do NOT skip EXTRA_IS_SENSITIVE per user requirement)
            val html = item.htmlText?.takeIf { it.isNotBlank() }
            val text = item.text?.toString()
                ?: item.coerceToText(context)?.toString()
                ?: return
            if (text.isEmpty() && html == null) return

            val sig = "txt|${text.hashCode()}|${text.length}|${html?.hashCode() ?: 0}"
            val now = System.currentTimeMillis()
            if (!force && sig == lastDispatchedSignature && now - lastDispatchedAtMs < 1500L) return
            lastDispatchedSignature = sig
            lastDispatchedAtMs = now

            cb.onTextChanged(text, html ?: "", originEventId)
        } catch (t: Throwable) {
            Log.w(tag, "readAndEmitClip failed", t)
        }
    }

    private fun sendImageViaPipe(cb: IClipboardEventCallback, mime: String, bytes: ByteArray, originEventId: String) {
        val pipe = ParcelFileDescriptor.createPipe()
        val readEnd = pipe[0]
        val writeEnd = pipe[1]

        Thread {
            try {
                ParcelFileDescriptor.AutoCloseOutputStream(writeEnd).use { out ->
                    out.write(bytes)
                    out.flush()
                }
            } catch (t: Throwable) {
                Log.w(tag, "Pipe write failed", t)
            }
        }.start()

        try {
            cb.onImageChanged(mime, readEnd, bytes.size, originEventId)
        } finally {
            runCatching { readEnd.close() }
        }
    }

    private fun readUriBounded(uri: android.net.Uri, maxBytes: Int): ByteArray? {
        return try {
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
        } catch (t: Throwable) {
            Log.w(tag, "Unable to read image URI $uri", t)
            null
        }
    }

    private fun resolveImageMime(desc: android.content.ClipDescription?, uriStr: String): String? {
        if (desc != null) {
            for (i in 0 until desc.mimeTypeCount) {
                val m = desc.getMimeType(i).lowercase()
                if (m == ProtocolConstants.MIME_IMAGE_PNG ||
                    m == ProtocolConstants.MIME_IMAGE_JPEG ||
                    m == ProtocolConstants.MIME_IMAGE_WEBP ||
                    m.startsWith("image/")
                ) {
                    return normalizeImageMime(m)
                }
            }
        }
        val resolverMime = runCatching {
            context.contentResolver.getType(android.net.Uri.parse(uriStr))?.lowercase()
        }.getOrNull()
        if (resolverMime != null && resolverMime.startsWith("image/")) {
            return normalizeImageMime(resolverMime)
        }
        return null
    }

    private fun normalizeImageMime(mime: String): String = when {
        mime.contains("jpeg") || mime.contains("jpg") -> ProtocolConstants.MIME_IMAGE_JPEG
        mime.contains("webp") -> ProtocolConstants.MIME_IMAGE_WEBP
        else -> ProtocolConstants.MIME_IMAGE_PNG
    }

    @SuppressLint("PrivateApi")
    private fun resolveClipboardService(): Any {
        val smClass = Class.forName("android.os.ServiceManager")
        val getService = smClass.getMethod("getService", String::class.java)
        val binder = getService.invoke(null, Context.CLIPBOARD_SERVICE) as? IBinder
            ?: error("ServiceManager.getService(clipboard) returned null")
        val stubClass = Class.forName("android.content.IClipboard\$Stub")
        val asInterface = stubClass.getMethod("asInterface", IBinder::class.java)
        return asInterface.invoke(null, binder) ?: error("IClipboard.Stub.asInterface returned null")
    }

    private fun invokeAddListener(service: Any, listener: IOnPrimaryClipChangedListener) {
        val methods = service.javaClass.methods.filter { it.name == "addPrimaryClipChangedListener" }
        var lastError: Throwable? = null
        for (m in methods.sortedByDescending { it.parameterTypes.size }) {
            val args = buildListenerArgs(m, listener) ?: continue
            try {
                m.invoke(service, *args)
                return
            } catch (t: Throwable) {
                lastError = t
            }
        }
        throw IllegalStateException("No compatible addPrimaryClipChangedListener found", lastError)
    }

    private fun invokeRemoveListener(service: Any, listener: IOnPrimaryClipChangedListener) {
        val methods = service.javaClass.methods.filter { it.name == "removePrimaryClipChangedListener" }
        for (m in methods.sortedByDescending { it.parameterTypes.size }) {
            val args = buildListenerArgs(m, listener) ?: continue
            runCatching {
                m.invoke(service, *args)
                return
            }
        }
    }

    private fun invokeGetPrimaryClip(service: Any): ClipData? {
        val methods = service.javaClass.methods.filter { it.name == "getPrimaryClip" }
        var lastError: Throwable? = null
        for (m in methods.sortedByDescending { it.parameterTypes.size }) {
            val args = buildGetClipArgs(m) ?: continue
            try {
                return m.invoke(service, *args) as? ClipData
            } catch (t: Throwable) {
                lastError = t
            }
        }
        if (lastError != null) Log.w(tag, "getPrimaryClip failed", lastError)
        return null
    }

    private fun buildListenerArgs(method: Method, listener: IOnPrimaryClipChangedListener): Array<Any?>? {
        val p = method.parameterTypes
        if (p.isEmpty() || !IOnPrimaryClipChangedListener::class.java.isAssignableFrom(p[0])) return null
        return when (p.size) {
            2 -> if (p[1] == String::class.java) arrayOf(listener, callingPkg) else null
            3 -> when {
                p[1] == String::class.java && p[2] == Int::class.javaPrimitiveType ->
                    arrayOf(listener, callingPkg, 0)
                p[1] == String::class.java && p[2] == String::class.java ->
                    arrayOf(listener, callingPkg, null)
                else -> null
            }
            4 -> if (p[1] == String::class.java && p[2] == String::class.java && p[3] == Int::class.javaPrimitiveType)
                arrayOf(listener, callingPkg, null, 0) else null
            5 -> if (p[1] == String::class.java && p[2] == String::class.java &&
                p[3] == Int::class.javaPrimitiveType && p[4] == Int::class.javaPrimitiveType
            ) arrayOf(listener, callingPkg, null, 0, 0) else null
            else -> null
        }
    }

    private fun buildGetClipArgs(method: Method): Array<Any?>? {
        val p = method.parameterTypes
        return when (p.size) {
            1 -> if (p[0] == String::class.java) arrayOf(callingPkg) else null
            2 -> when {
                p[0] == String::class.java && p[1] == Int::class.javaPrimitiveType ->
                    arrayOf(callingPkg, 0)
                p[0] == String::class.java && p[1] == String::class.java ->
                    arrayOf(callingPkg, null)
                else -> null
            }
            3 -> if (p[0] == String::class.java && p[1] == String::class.java && p[2] == Int::class.javaPrimitiveType)
                arrayOf(callingPkg, null, 0) else null
            4 -> if (p[0] == String::class.java && p[1] == String::class.java &&
                p[2] == Int::class.javaPrimitiveType && p[3] == Int::class.javaPrimitiveType
            ) arrayOf(callingPkg, null, 0, 0) else null
            else -> null
        }
    }

    private fun safeStatus(active: Boolean, msg: String) {
        runCatching { callback?.onStatusChanged(active, msg) }
    }
}
