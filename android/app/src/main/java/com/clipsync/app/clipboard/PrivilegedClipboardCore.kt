package com.clipsync.app.clipboard

import android.annotation.SuppressLint
import android.content.ClipData
import android.content.ClipDescription
import android.content.Context
import android.content.IOnPrimaryClipChangedListener
import android.net.Uri
import android.os.Build
import android.os.IBinder
import android.os.ParcelFileDescriptor
import android.os.Process
import android.util.Log
import com.clipsync.app.IClipboardEventCallback
import com.clipsync.app.protocol.ProtocolConstants
import org.lsposed.hiddenapibypass.HiddenApiBypass
import java.lang.reflect.Method
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Shared privileged IClipboard monitor core running in UID 2000 (shell) or UID 0 (root).
 * Reused identically by both ShizukuClipboardUserService and the standalone PrivilegedClipboardDaemon
 * so Wireless ADB, PC ADB, and Shizuku achieve identical real-time text/HTML/image capture quality.
 */
class PrivilegedClipboardCore(
    private val context: Context,
    private val tag: String,
    private val modeDisplayName: String,
    private val callbackProvider: () -> IClipboardEventCallback?
) {
    private val worker = Executors.newSingleThreadExecutor()
    private val monitoring = AtomicBoolean(false)

    @Volatile
    private var clipboardService: Any? = null

    private var registeredListener: IOnPrimaryClipChangedListener? = null
    private var lastDispatchedSignature: String = ""
    private var lastDispatchedAtMs: Long = 0L

    val callingPkg: String
        get() = if (Process.myUid() == 0) "android" else "com.android.shell"

    init {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            runCatching { HiddenApiBypass.addHiddenApiExemptions("") }
        }
    }

    fun startMonitoring() {
        worker.execute {
            try {
                if (monitoring.get()) {
                    safeStatus(true, "$modeDisplayName 后台监听运行中 (UID ${Process.myUid()})")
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
                safeStatus(true, "$modeDisplayName 后台监听已激活 (UID ${Process.myUid()})")
            } catch (t: Throwable) {
                Log.e(tag, "Failed to start privileged clipboard monitoring", t)
                safeStatus(false, "$modeDisplayName 注册监听失败: ${t.javaClass.simpleName}: ${t.message}")
            }
        }
    }

    fun stopMonitoring(emitStatus: Boolean = true) {
        worker.execute {
            unregisterInternal()
            if (emitStatus) {
                safeStatus(false, "$modeDisplayName 监听已停止")
            }
        }
    }

    fun pullCurrentNow() {
        worker.execute { readAndEmitClip(force = true) }
    }

    fun shutdownNow() {
        runCatching { unregisterInternal() }
        runCatching { worker.shutdownNow() }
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
        val cb = callbackProvider() ?: return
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

                val mimeResolution = resolveImageMime(desc, uri)
                if (mimeResolution != null) {
                    val sig = "img|$uriStr|${desc?.timestamp ?: 0L}"
                    val now = System.currentTimeMillis()
                    if (!force && sig == lastDispatchedSignature && now - lastDispatchedAtMs < 1500L) return

                    when (val readResult = readUriBounded(uri, ProtocolConstants.MAX_IMAGE_BYTES)) {
                        is PrivilegedContentProviderClient.ReadResult.Success -> {
                            val finalMime = if (mimeResolution.isExact) {
                                mimeResolution.mime
                            } else {
                                PrivilegedContentProviderClient.detectImageMimeFromMagic(readResult.bytes)
                                    ?: mimeResolution.mime
                            }
                            lastDispatchedSignature = sig
                            lastDispatchedAtMs = now
                            sendImageViaPipe(cb, finalMime, readResult.bytes, originEventId)
                        }
                        is PrivilegedContentProviderClient.ReadResult.TooLarge -> {
                            Log.w(tag, "Clipboard image exceeds ${ProtocolConstants.MAX_IMAGE_BYTES} bytes: $uri")
                            safeStatus(true, "剪贴板图片超过 10MB 限制，已跳过同步")
                        }
                        is PrivilegedContentProviderClient.ReadResult.Failed -> {
                            Log.w(tag, "Unable to read image URI $uri: ${readResult.reason}", readResult.cause)
                            safeStatus(true, "剪贴板图片读取失败：${readResult.reason}")
                        }
                    }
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

    private data class ResolvedImageMime(
        val mime: String,
        val isExact: Boolean
    )

    private fun readUriBounded(uri: Uri, maxBytes: Int): PrivilegedContentProviderClient.ReadResult {
        return PrivilegedContentProviderClient.readUriBytes(
            uri = uri,
            callingPkg = callingPkg,
            uid = Process.myUid(),
            maxBytes = maxBytes,
            fallbackResolver = context.contentResolver
        )
    }

    private fun resolveImageMime(desc: ClipDescription?, uri: Uri): ResolvedImageMime? {
        var hasGenericImage = false
        if (desc != null) {
            for (i in 0 until desc.mimeTypeCount) {
                val m = desc.getMimeType(i).lowercase()
                if (m == ProtocolConstants.MIME_IMAGE_PNG ||
                    m == ProtocolConstants.MIME_IMAGE_JPEG ||
                    m == "image/jpg" ||
                    m == ProtocolConstants.MIME_IMAGE_WEBP
                ) {
                    return ResolvedImageMime(normalizeImageMime(m), isExact = true)
                }
                if (m.startsWith("image/")) {
                    hasGenericImage = true
                }
            }
        }
        val providerMime = PrivilegedContentProviderClient.getType(
            uri = uri,
            callingPkg = callingPkg,
            uid = Process.myUid(),
            fallbackResolver = context.contentResolver
        )?.lowercase()
        if (providerMime != null && providerMime.startsWith("image/")) {
            val isExact = providerMime == ProtocolConstants.MIME_IMAGE_PNG ||
                providerMime == ProtocolConstants.MIME_IMAGE_JPEG ||
                providerMime == "image/jpg" ||
                providerMime == ProtocolConstants.MIME_IMAGE_WEBP
            return ResolvedImageMime(normalizeImageMime(providerMime), isExact = isExact)
        }
        if (hasGenericImage) {
            return ResolvedImageMime(ProtocolConstants.MIME_IMAGE_PNG, isExact = false)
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
        runCatching { callbackProvider()?.onStatusChanged(active, msg) }
    }
}
