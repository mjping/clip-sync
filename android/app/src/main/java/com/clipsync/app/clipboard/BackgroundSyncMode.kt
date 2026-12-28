package com.clipsync.app.clipboard

import android.os.Build

/**
 * Available backends for Android 10+ seamless background clipboard monitoring.
 * All three modes operate at UID 2000/0 IClipboard level and deliver identical capture fidelity
 * (plain text, HTML rich text, and images up to 10MB).
 */
enum class BackgroundSyncMode(
    val storageValue: String,
    val displayName: String,
    val shortLabel: String
) {
    WIRELESS_ADB(
        storageValue = "wireless_adb",
        displayName = "内置无线调试",
        shortLabel = "无线调试"
    ),
    SHIZUKU(
        storageValue = "shizuku",
        displayName = "Shizuku 接入",
        shortLabel = "Shizuku"
    ),
    PC_ADB(
        storageValue = "pc_adb",
        displayName = "电脑 USB 激活",
        shortLabel = "电脑 USB"
    );

    companion object {
        const val MIN_SDK_WIRELESS_ADB = Build.VERSION_CODES.R // Android 11 (API 30)

        fun isWirelessAdbSupported(sdkInt: Int = Build.VERSION.SDK_INT): Boolean =
            sdkInt >= MIN_SDK_WIRELESS_ADB

        fun defaultForSdk(sdkInt: Int = Build.VERSION.SDK_INT): BackgroundSyncMode =
            if (isWirelessAdbSupported(sdkInt)) WIRELESS_ADB else PC_ADB

        fun fromStorageValue(raw: String?, sdkInt: Int = Build.VERSION.SDK_INT): BackgroundSyncMode {
            val normalized = raw?.trim()?.lowercase().orEmpty()
            return entries.firstOrNull { it.storageValue == normalized } ?: defaultForSdk(sdkInt)
        }
    }
}
