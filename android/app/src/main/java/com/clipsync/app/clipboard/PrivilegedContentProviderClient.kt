package com.clipsync.app.clipboard

import android.annotation.SuppressLint
import android.content.AttributionSource
import android.content.ContentResolver
import android.content.res.AssetFileDescriptor
import android.net.Uri
import android.os.Binder
import android.os.Build
import android.os.Bundle
import android.os.IBinder
import android.os.ParcelFileDescriptor
import android.util.Log
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileInputStream
import java.io.InputStream
import java.lang.reflect.InvocationTargetException
import java.lang.reflect.Method
import java.lang.reflect.Proxy
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference

/**
 * 供 UID 2000 (com.android.shell) 与 UID 0 (root) 特权进程使用的外部 ContentProvider 访问工具。
 *
 * 在 `app_process` 独立守护进程中，`ActivityThread.systemMain().getSystemContext()` 内部
 * `ApplicationContentResolver` 始终绑定系统包名 `"android"`，在 UID 2000 下直接调用
 * `ContentResolver.openInputStream/getType` 会触发
 * `SecurityException: Given calling package android does not match caller's uid 2000`。
 * 本工具统一经 `IActivityManager.getContentProviderExternal` 获取远端 `IContentProvider`
 * 并携带与当前 UID 一致的 `AttributionSource` / `callingPkg` 执行 `call`、`openAssetFile`、
 * `openFile` 与 `getType`/`getTypeAsync`，兼容 Android 10~17+。
 */
object PrivilegedContentProviderClient {

    private const val TAG = "ClipSyncPrivProvider"
    private const val REMOTE_CALLBACK_RESULT_KEY = "result"
    private const val GET_TYPE_ASYNC_TIMEOUT_MS = 2_000L

    /** 图片或内容流读取结果。 */
    sealed class ReadResult {
        /** 读取成功，返回完整字节数组。 */
        data class Success(val bytes: ByteArray) : ReadResult()

        /** 内容体积超过允许上限。 */
        data class TooLarge(val maxBytes: Int) : ReadResult()

        /** 读取失败，携带简明原因与原始异常。 */
        data class Failed(val reason: String, val cause: Throwable? = null) : ReadResult()
    }

    /** 解析后的 content:// URI（拆分可选的 `userId@authority` 前缀）。 */
    internal data class ParsedContentUri(
        val authority: String,
        val userId: Int,
        val uriWithoutUserId: Uri
    )

    internal fun resolveUserIdAndAuthority(rawAuthority: String?, defaultUserId: Int = 0): Pair<Int, String>? {
        if (rawAuthority.isNullOrBlank()) return null
        val atIdx = rawAuthority.lastIndexOf('@')
        if (atIdx >= 0) {
            val userPart = rawAuthority.substring(0, atIdx)
            val authPart = rawAuthority.substring(atIdx + 1)
            val parsedUser = userPart.toIntOrNull()
            if (parsedUser != null && parsedUser >= 0 && authPart.isNotBlank()) {
                return parsedUser to authPart
            }
        }
        return defaultUserId to rawAuthority
    }

    internal fun parseContentUri(uri: Uri, defaultUserId: Int = 0): ParsedContentUri? {
        val rawEncoded = uri.encodedAuthority
        val decoded = uri.authority
        val resolvedEncoded = resolveUserIdAndAuthority(rawEncoded, defaultUserId) ?: return null
        val resolvedDecoded = resolveUserIdAndAuthority(decoded, defaultUserId) ?: return null
        val userId = resolvedDecoded.first
        val cleanAuthority = resolvedDecoded.second
        val uriWithoutUserId = if (rawEncoded != null && rawEncoded != resolvedEncoded.second) {
            uri.buildUpon().encodedAuthority(resolvedEncoded.second).build()
        } else {
            uri
        }
        return ParsedContentUri(
            authority = cleanAuthority,
            userId = userId,
            uriWithoutUserId = uriWithoutUserId
        )
    }

    internal fun readStreamBounded(input: InputStream, maxBytes: Int): ReadResult {
        val out = ByteArrayOutputStream()
        val buf = ByteArray(16 * 1024)
        var total = 0
        while (true) {
            val n = input.read(buf)
            if (n <= 0) break
            total += n
            if (total > maxBytes) {
                return ReadResult.TooLarge(maxBytes)
            }
            out.write(buf, 0, n)
        }
        val bytes = out.toByteArray()
        return if (bytes.isEmpty()) {
            ReadResult.Failed("内容为空")
        } else {
            ReadResult.Success(bytes)
        }
    }

    internal fun detectImageMimeFromMagic(bytes: ByteArray): String? {
        if (bytes.size >= 8 &&
            bytes[0] == 0x89.toByte() &&
            bytes[1] == 0x50.toByte() &&
            bytes[2] == 0x4E.toByte() &&
            bytes[3] == 0x47.toByte() &&
            bytes[4] == 0x0D.toByte() &&
            bytes[5] == 0x0A.toByte() &&
            bytes[6] == 0x1A.toByte() &&
            bytes[7] == 0x0A.toByte()
        ) {
            return "image/png"
        }
        if (bytes.size >= 3 &&
            bytes[0] == 0xFF.toByte() &&
            bytes[1] == 0xD8.toByte() &&
            bytes[2] == 0xFF.toByte()
        ) {
            return "image/jpeg"
        }
        if (bytes.size >= 12 &&
            bytes[0] == 'R'.code.toByte() &&
            bytes[1] == 'I'.code.toByte() &&
            bytes[2] == 'F'.code.toByte() &&
            bytes[3] == 'F'.code.toByte() &&
            bytes[8] == 'W'.code.toByte() &&
            bytes[9] == 'E'.code.toByte() &&
            bytes[10] == 'B'.code.toByte() &&
            bytes[11] == 'P'.code.toByte()
        ) {
            return "image/webp"
        }
        return null
    }

    /** 调用外部 ContentProvider 的 `call()` 方法（供守护进程向主应用回传 Binder）。 */
    fun call(
        authority: String,
        callingPkg: String,
        uid: Int,
        method: String,
        arg: String?,
        extras: Bundle,
        userId: Int = 0
    ): Bundle? {
        return withExternalProvider(authority, userId, callingPkg) { provider, _ ->
            invokeIContentProviderCall(
                provider = provider,
                callingPkg = callingPkg,
                uid = uid,
                authority = authority,
                method = method,
                arg = arg,
                extras = extras
            )
        }
    }

    /** 查询指定 URI 的 MIME 类型（优先通过外部 IContentProvider，失败时回退 ContentResolver）。 */
    fun getType(
        uri: Uri,
        callingPkg: String,
        uid: Int,
        fallbackResolver: ContentResolver? = null
    ): String? {
        if (uri.scheme.equals("content", ignoreCase = true)) {
            val parsed = parseContentUri(uri)
            if (parsed != null) {
                val externalType = runCatching {
                    withExternalProvider(parsed.authority, parsed.userId, callingPkg) { provider, _ ->
                        invokeGetType(provider, callingPkg, uid, parsed.uriWithoutUserId)
                    }
                }.onFailure { err ->
                    Log.w(TAG, "External getType failed for $uri: ${describeThrowable(err)}")
                }.getOrNull()
                if (!externalType.isNullOrBlank()) {
                    return externalType
                }
            }
        }
        return runCatching { fallbackResolver?.getType(uri) }.getOrNull()
    }

    /** 读取指定 URI 的字节内容，受 [maxBytes] 上限约束。 */
    fun readUriBytes(
        uri: Uri,
        callingPkg: String,
        uid: Int,
        maxBytes: Int,
        fallbackResolver: ContentResolver? = null
    ): ReadResult {
        if (uri.scheme.equals("file", ignoreCase = true)) {
            val path = uri.path
            if (path.isNullOrBlank()) return ReadResult.Failed("无效的 file:// 路径")
            return try {
                FileInputStream(File(path)).use { input -> readStreamBounded(input, maxBytes) }
            } catch (t: Throwable) {
                ReadResult.Failed(describeThrowable(t), t)
            }
        }

        var primaryFailure: ReadResult.Failed? = null
        if (uri.scheme.equals("content", ignoreCase = true)) {
            val parsed = parseContentUri(uri)
            if (parsed == null) {
                primaryFailure = ReadResult.Failed("无法解析 ContentProvider authority")
            } else {
                val externalResult = try {
                    withExternalProvider(parsed.authority, parsed.userId, callingPkg) { provider, token ->
                        readViaExternalProvider(
                            provider = provider,
                            callingPkg = callingPkg,
                            uid = uid,
                            uri = parsed.uriWithoutUserId,
                            callerToken = token,
                            maxBytes = maxBytes
                        )
                    }
                } catch (t: Throwable) {
                    val root = unwrapReflectionError(t)
                    ReadResult.Failed(describeThrowable(root), root)
                }

                when (externalResult) {
                    is ReadResult.Success,
                    is ReadResult.TooLarge -> return externalResult
                    is ReadResult.Failed -> primaryFailure = externalResult
                }
            }
        }

        if (fallbackResolver != null) {
            val fallbackResult = try {
                val stream = fallbackResolver.openInputStream(uri)
                if (stream == null) {
                    ReadResult.Failed("ContentResolver 返回空流")
                } else {
                    stream.use { input -> readStreamBounded(input, maxBytes) }
                }
            } catch (t: Throwable) {
                ReadResult.Failed(describeThrowable(t), t)
            }
            when (fallbackResult) {
                is ReadResult.Success,
                is ReadResult.TooLarge -> return fallbackResult
                is ReadResult.Failed -> {
                    if (primaryFailure == null) return fallbackResult
                }
            }
        }

        return primaryFailure ?: ReadResult.Failed("无法打开剪贴板图片流")
    }

    private fun readViaExternalProvider(
        provider: Any,
        callingPkg: String,
        uid: Int,
        uri: Uri,
        callerToken: IBinder,
        maxBytes: Int
    ): ReadResult {
        var assetFailure: Throwable? = null
        try {
            val afd = invokeOpenAssetFile(provider, callingPkg, uid, uri, "r", callerToken)
            if (afd != null) {
                return try {
                    afd.createInputStream().use { input -> readStreamBounded(input, maxBytes) }
                } finally {
                    runCatching { afd.close() }
                }
            }
        } catch (t: Throwable) {
            assetFailure = unwrapReflectionError(t)
        }

        var fileFailure: Throwable? = null
        try {
            val pfd = invokeOpenFile(provider, callingPkg, uid, uri, "r", callerToken)
            if (pfd != null) {
                return ParcelFileDescriptor.AutoCloseInputStream(pfd).use { input ->
                    readStreamBounded(input, maxBytes)
                }
            }
        } catch (t: Throwable) {
            fileFailure = unwrapReflectionError(t)
        }

        val cause = assetFailure ?: fileFailure
        return if (cause != null) {
            ReadResult.Failed(describeThrowable(cause), cause)
        } else {
            ReadResult.Failed("远端 Provider 返回空文件句柄")
        }
    }

    private fun <T> withExternalProvider(
        authority: String,
        userId: Int,
        callingPkg: String,
        block: (provider: Any, token: IBinder) -> T
    ): T {
        val am = resolveActivityManager()
        val token = Binder()
        val holder = acquireContentProviderExternal(am, authority, userId, token, callingPkg)
            ?: error("getContentProviderExternal returned null for $authority (user=$userId)")
        try {
            val providerField = holder.javaClass.getField("provider")
            val provider = providerField.get(holder)
                ?: error("ContentProviderHolder.provider is null for $authority")
            return block(provider, token)
        } finally {
            releaseContentProviderExternal(am, authority, token, userId)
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
                lastError = unwrapReflectionError(t)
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
        val callMethods = prioritizeAttributionMethods(
            provider.javaClass.methods.filter { it.name == "call" }
        )
        var lastError: Throwable? = null
        for (m in callMethods) {
            val args = buildProviderCallArgs(m, callingPkg, uid, authority, method, arg, extras) ?: continue
            try {
                return m.invoke(provider, *args) as? Bundle
            } catch (t: Throwable) {
                lastError = unwrapReflectionError(t)
            }
        }
        throw IllegalStateException("No compatible IContentProvider.call found", lastError)
    }

    private fun invokeOpenAssetFile(
        provider: Any,
        callingPkg: String,
        uid: Int,
        uri: Uri,
        mode: String,
        callerToken: IBinder
    ): AssetFileDescriptor? {
        val methods = prioritizeAttributionMethods(
            provider.javaClass.methods.filter { it.name == "openAssetFile" }
        )
        var lastError: Throwable? = null
        var invoked = false
        for (m in methods) {
            val args = buildOpenFileArgs(m, callingPkg, uid, uri, mode, callerToken) ?: continue
            invoked = true
            try {
                return m.invoke(provider, *args) as? AssetFileDescriptor
            } catch (t: Throwable) {
                lastError = unwrapReflectionError(t)
            }
        }
        if (lastError != null) throw lastError
        if (!invoked) throw NoSuchMethodException("No compatible IContentProvider.openAssetFile found")
        return null
    }

    private fun invokeOpenFile(
        provider: Any,
        callingPkg: String,
        uid: Int,
        uri: Uri,
        mode: String,
        callerToken: IBinder
    ): ParcelFileDescriptor? {
        val methods = prioritizeAttributionMethods(
            provider.javaClass.methods.filter { it.name == "openFile" }
        )
        var lastError: Throwable? = null
        var invoked = false
        for (m in methods) {
            val args = buildOpenFileArgs(m, callingPkg, uid, uri, mode, callerToken) ?: continue
            invoked = true
            try {
                return m.invoke(provider, *args) as? ParcelFileDescriptor
            } catch (t: Throwable) {
                lastError = unwrapReflectionError(t)
            }
        }
        if (lastError != null) throw lastError
        if (!invoked) throw NoSuchMethodException("No compatible IContentProvider.openFile found")
        return null
    }

    private fun invokeGetType(
        provider: Any,
        callingPkg: String,
        uid: Int,
        uri: Uri
    ): String? {
        val syncMethods = prioritizeAttributionMethods(
            provider.javaClass.methods.filter { it.name == "getType" }
        )
        for (m in syncMethods) {
            val args = buildGetTypeArgs(m, callingPkg, uid, uri) ?: continue
            val res = runCatching { m.invoke(provider, *args) as? String }.getOrNull()
            if (!res.isNullOrBlank()) return res
        }

        val asyncMethods = prioritizeAttributionMethods(
            provider.javaClass.methods.filter { it.name == "getTypeAsync" }
        )
        for (m in asyncMethods) {
            val res = runCatching { invokeGetTypeAsync(provider, m, callingPkg, uid, uri) }.getOrNull()
            if (!res.isNullOrBlank()) return res
        }
        return null
    }

    @SuppressLint("PrivateApi")
    private fun invokeGetTypeAsync(
        provider: Any,
        method: Method,
        callingPkg: String,
        uid: Int,
        uri: Uri
    ): String? {
        val listenerClass = Class.forName("android.os.RemoteCallback\$OnResultListener")
        val remoteCallbackClass = Class.forName("android.os.RemoteCallback")
        val latch = CountDownLatch(1)
        val resultRef = AtomicReference<String?>(null)
        val listener = Proxy.newProxyInstance(
            listenerClass.classLoader,
            arrayOf(listenerClass)
        ) { _, m, args ->
            if (m.name == "onResult") {
                val bundle = args?.firstOrNull() as? Bundle
                resultRef.set(bundle?.getString(REMOTE_CALLBACK_RESULT_KEY))
                latch.countDown()
            }
            null
        }
        val callback = remoteCallbackClass.getConstructor(listenerClass).newInstance(listener)
        val args = buildGetTypeAsyncArgs(method, callingPkg, uid, uri, callback) ?: return null
        method.invoke(provider, *args)
        latch.await(GET_TYPE_ASYNC_TIMEOUT_MS, TimeUnit.MILLISECONDS)
        return resultRef.get()
    }

    internal fun prioritizeAttributionMethods(
        methods: List<Method>,
        sdkInt: Int = Build.VERSION.SDK_INT
    ): List<Method> {
        return methods.sortedByDescending { m ->
            val p = m.parameterTypes
            when {
                sdkInt >= Build.VERSION_CODES.S &&
                    p.isNotEmpty() && p[0].name == "android.content.AttributionSource" -> 100 + p.size
                else -> p.size
            }
        }
    }

    internal fun buildProviderCallArgs(
        m: Method,
        callingPkg: String,
        uid: Int,
        authority: String,
        method: String,
        arg: String?,
        extras: Bundle,
        sdkInt: Int = Build.VERSION.SDK_INT,
        attributionSourceBuilder: (Int, String) -> Any? = ::createAttributionSource
    ): Array<Any?>? {
        val p = m.parameterTypes
        return when {
            // API 31+ (Android 12-17+): call(AttributionSource, String authority, String method, String arg, Bundle extras)
            sdkInt >= Build.VERSION_CODES.S &&
                p.size == 5 &&
                p[0].name == "android.content.AttributionSource" &&
                p[1] == String::class.java &&
                p[2] == String::class.java &&
                p[3] == String::class.java &&
                p[4] == Bundle::class.java ->
                arrayOf(attributionSourceBuilder(uid, callingPkg), authority, method, arg, extras)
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

    internal fun buildOpenFileArgs(
        m: Method,
        callingPkg: String,
        uid: Int,
        uri: Any?,
        mode: String,
        callerToken: IBinder?,
        sdkInt: Int = Build.VERSION.SDK_INT,
        attributionSourceBuilder: (Int, String) -> Any? = ::createAttributionSource
    ): Array<Any?>? {
        val p = m.parameterTypes
        fun isUri(c: Class<*>) = c == Uri::class.java || c.name == "android.net.Uri"
        fun isCancelSignal(c: Class<*>) = c.name == "android.os.ICancellationSignal"
        fun isBinder(c: Class<*>) = IBinder::class.java.isAssignableFrom(c)

        return when {
            // API 31+: (AttributionSource, Uri, String mode, ICancellationSignal)
            sdkInt >= Build.VERSION_CODES.S &&
                p.size == 4 &&
                p[0].name == "android.content.AttributionSource" &&
                isUri(p[1]) &&
                p[2] == String::class.java &&
                isCancelSignal(p[3]) ->
                arrayOf(attributionSourceBuilder(uid, callingPkg), uri, mode, null)
            // API 31+ extended 5-arg: (AttributionSource, Uri, String mode, ICancellationSignal, IBinder|Bundle)
            sdkInt >= Build.VERSION_CODES.S &&
                p.size == 5 &&
                p[0].name == "android.content.AttributionSource" &&
                isUri(p[1]) &&
                p[2] == String::class.java &&
                isCancelSignal(p[3]) &&
                isBinder(p[4]) ->
                arrayOf(attributionSourceBuilder(uid, callingPkg), uri, mode, null, callerToken)
            sdkInt >= Build.VERSION_CODES.S &&
                p.size == 5 &&
                p[0].name == "android.content.AttributionSource" &&
                isUri(p[1]) &&
                p[2] == String::class.java &&
                isCancelSignal(p[3]) &&
                p[4] == Bundle::class.java ->
                arrayOf(attributionSourceBuilder(uid, callingPkg), uri, mode, null, null)
            // API 30: (String callingPkg, String attributionTag, Uri, String mode, ICancellationSignal)
            p.size == 5 &&
                p[0] == String::class.java &&
                p[1] == String::class.java &&
                isUri(p[2]) &&
                p[3] == String::class.java &&
                isCancelSignal(p[4]) ->
                arrayOf(callingPkg, null, uri, mode, null)
            // API 30 openFile 6-arg: (String callingPkg, String attributionTag, Uri, String mode, ICancellationSignal, IBinder)
            p.size == 6 &&
                p[0] == String::class.java &&
                p[1] == String::class.java &&
                isUri(p[2]) &&
                p[3] == String::class.java &&
                isCancelSignal(p[4]) &&
                isBinder(p[5]) ->
                arrayOf(callingPkg, null, uri, mode, null, callerToken)
            // API 29: (String callingPkg, Uri, String mode, ICancellationSignal)
            p.size == 4 &&
                p[0] == String::class.java &&
                isUri(p[1]) &&
                p[2] == String::class.java &&
                isCancelSignal(p[3]) ->
                arrayOf(callingPkg, uri, mode, null)
            // API 29 openFile 5-arg: (String callingPkg, Uri, String mode, ICancellationSignal, IBinder)
            p.size == 5 &&
                p[0] == String::class.java &&
                isUri(p[1]) &&
                p[2] == String::class.java &&
                isCancelSignal(p[3]) &&
                isBinder(p[4]) ->
                arrayOf(callingPkg, uri, mode, null, callerToken)
            else -> null
        }
    }

    internal fun buildGetTypeArgs(
        m: Method,
        callingPkg: String,
        uid: Int,
        uri: Any?,
        sdkInt: Int = Build.VERSION.SDK_INT,
        attributionSourceBuilder: (Int, String) -> Any? = ::createAttributionSource
    ): Array<Any?>? {
        val p = m.parameterTypes
        fun isUri(c: Class<*>) = c == Uri::class.java || c.name == "android.net.Uri"
        return when {
            // API 34+: getType(AttributionSource, Uri)
            sdkInt >= Build.VERSION_CODES.S &&
                p.size == 2 &&
                p[0].name == "android.content.AttributionSource" &&
                isUri(p[1]) ->
                arrayOf(attributionSourceBuilder(uid, callingPkg), uri)
            // API 29-33: getType(Uri)
            p.size == 1 && isUri(p[0]) ->
                arrayOf(uri)
            else -> null
        }
    }

    internal fun buildGetTypeAsyncArgs(
        m: Method,
        callingPkg: String,
        uid: Int,
        uri: Any?,
        remoteCallback: Any,
        sdkInt: Int = Build.VERSION.SDK_INT,
        attributionSourceBuilder: (Int, String) -> Any? = ::createAttributionSource
    ): Array<Any?>? {
        val p = m.parameterTypes
        fun isUri(c: Class<*>) = c == Uri::class.java || c.name == "android.net.Uri"
        fun isRemoteCallback(c: Class<*>) = c.name == "android.os.RemoteCallback"
        return when {
            // API 34+: getTypeAsync(AttributionSource, Uri, RemoteCallback)
            sdkInt >= Build.VERSION_CODES.S &&
                p.size == 3 &&
                p[0].name == "android.content.AttributionSource" &&
                isUri(p[1]) &&
                isRemoteCallback(p[2]) ->
                arrayOf(attributionSourceBuilder(uid, callingPkg), uri, remoteCallback)
            // API 33: getTypeAsync(Uri, RemoteCallback)
            p.size == 2 && isUri(p[0]) && isRemoteCallback(p[1]) ->
                arrayOf(uri, remoteCallback)
            else -> null
        }
    }

    private fun createAttributionSource(uid: Int, callingPkg: String): Any? {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.S) return null
        return AttributionSource.Builder(uid)
            .setPackageName(callingPkg)
            .build()
    }

    private fun unwrapReflectionError(t: Throwable): Throwable =
        if (t is InvocationTargetException && t.targetException != null) t.targetException else t

    private fun describeThrowable(t: Throwable): String {
        val root = unwrapReflectionError(t)
        val msg = root.message?.trim().orEmpty()
        return if (msg.isNotEmpty()) "${root.javaClass.simpleName}: $msg" else root.javaClass.simpleName
    }
}
