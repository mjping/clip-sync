# ClipSync privileged daemon & Shizuku user service (launched via app_process / Binder reflection)
-keep class com.clipsync.app.clipboard.ShizukuClipboardUserService** { *; }
-keep class com.clipsync.app.clipboard.PrivilegedClipboardDaemon** { *; }
-keep class com.clipsync.app.clipboard.PrivilegedClipboardCore** { *; }
-keep class com.clipsync.app.clipboard.PrivilegedContentProviderClient** { *; }
-keep class com.clipsync.app.clipboard.PrivilegedBridgeProvider { *; }
-keep class com.clipsync.app.IClipboardMonitorService** { *; }
-keep class com.clipsync.app.IClipboardEventCallback** { *; }

# Hidden API compileOnly stub & HiddenApiBypass reflection helpers
-dontwarn android.content.IOnPrimaryClipChangedListener**
-keep class org.lsposed.hiddenapibypass.** { *; }

# Conscrypt & libadb-android JNI / TLS provider bindings
-keep class org.conscrypt.** { *; }
-dontwarn org.conscrypt.**
-keep class io.github.muntashirakon.adb.** { *; }
-dontwarn io.github.muntashirakon.adb.**
-dontwarn sun.misc.Unsafe
-dontwarn javax.annotation.**
-dontwarn org.bouncycastle.**

# libdatachannel-java JNI native callbacks & classes
-keep class tel.schich.libdatachannel.** { *; }
-dontwarn tel.schich.libdatachannel.**
-dontwarn org.slf4j.**

# Keep kotlinx.serialization models & generated serializers
-keepattributes *Annotation*, InnerClasses
-keepclassmembers class kotlinx.serialization.json.** {
    *** Companion;
}
-keepclasseswithmembers class kotlinx.serialization.json.** {
    kotlinx.serialization.KSerializer serializer(...);
}
-keep,includedescriptorclasses class com.clipsync.app.**$$serializer { *; }
-keepclassmembers class com.clipsync.app.** {
    *** Companion;
}
-keepclasseswithmembers class com.clipsync.app.** {
    kotlinx.serialization.KSerializer serializer(...);
}

# Preserve readable stack traces in local crash logs
-keepattributes SourceFile,LineNumberTable
