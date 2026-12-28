package com.clipsync.app.clipboard

/**
 * Pure builders & validators for launching PrivilegedClipboardDaemon via built-in Wireless ADB
 * or PC USB/TCP ADB. Kept free of Android framework calls for fast JVM unit testing.
 */
object AdbCommandBuilder {

    const val DAEMON_MAIN_CLASS = "com.clipsync.app.clipboard.PrivilegedClipboardDaemon"
    const val LOG_PATH = "/data/local/tmp/clipsync_daemon.log"

    data class PairingParams(
        val host: String,
        val port: Int,
        val pairingCode: String
    )

    /**
     * Device-side shell command executed over libadb-android's `shell:` stream.
     * Detaches app_process with nohup + redirected stdio so it survives ADB disconnection,
     * then waits briefly and prints the daemon status log line.
     */
    fun buildDeviceShellLaunchCommand(apkPath: String, source: String): String {
        val cleanApk = sanitizeApkPath(apkPath)
        val cleanSource = if (source == "wireless_adb") "wireless_adb" else "pc_adb"
        return "rm -f $LOG_PATH; " +
            "CLASSPATH=$cleanApk nohup app_process /system/bin $DAEMON_MAIN_CLASS --source=$cleanSource " +
            "</dev/null >$LOG_PATH 2>&1 & " +
            "sleep 1; cat $LOG_PATH 2>/dev/null || true"
    }

    /**
     * Single-line cross-platform PC ADB activation command.
     * Deliberately avoids `$variables` and nested quotes so pasting works identically in
     * Windows CMD, Windows PowerShell, Git Bash, macOS zsh, and Linux bash.
     */
    fun buildPcAdbOneLiner(apkPath: String): String {
        val cleanApk = sanitizeApkPath(apkPath)
        return "adb shell \"CLASSPATH=$cleanApk nohup app_process /system/bin $DAEMON_MAIN_CLASS --source=pc_adb </dev/null >$LOG_PATH 2>&1 &\""
    }

    fun validatePairingInput(hostRaw: String, portRaw: String, codeRaw: String): Result<PairingParams> {
        val host = hostRaw.trim().ifBlank { "127.0.0.1" }
        val port = parsePort(portRaw)
            ?: return Result.failure(IllegalArgumentException("请输入有效的配对端口（1 ~ 65535）"))
        val code = codeRaw.trim().filter { it.isDigit() }
        if (code.length != 6) {
            return Result.failure(IllegalArgumentException("请输入 6 位数字配对码"))
        }
        return Result.success(PairingParams(host = host, port = port, pairingCode = code))
    }

    fun validateConnectPort(portRaw: String): Result<Int> {
        val port = parsePort(portRaw)
            ?: return Result.failure(IllegalArgumentException("请输入有效的连接端口（1 ~ 65535）"))
        return Result.success(port)
    }

    /**
     * Accepts either a plain port ("37123") or host:port ("192.168.1.5:37123") and extracts the port.
     */
    fun parsePort(raw: String): Int? {
        val trimmed = raw.trim()
        if (trimmed.isEmpty()) return null
        val portPart = if (trimmed.contains(':')) trimmed.substringAfterLast(':') else trimmed
        val port = portPart.toIntOrNull() ?: return null
        return port.takeIf { it in 1..65535 }
    }

    private fun sanitizeApkPath(raw: String): String {
        val trimmed = raw.trim()
        require(trimmed.isNotBlank()) { "APK path must not be blank" }
        require(trimmed.none { it.isWhitespace() || it == '"' || it == '\'' || it == ';' || it == '`' || it == '$' }) {
            "Unexpected shell metacharacter in APK path: $trimmed"
        }
        return trimmed
    }
}
