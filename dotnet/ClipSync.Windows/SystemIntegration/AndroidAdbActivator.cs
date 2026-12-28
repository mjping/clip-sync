using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using ClipSync.Windows.Storage;

namespace ClipSync.Windows.SystemIntegration;

/// <summary>
/// USB 一键激活过程中的实时进度反馈。
/// </summary>
public sealed record AdbActivationProgress(
    string Message,
    int? DownloadPercent = null);

/// <summary>
/// USB 一键激活 Android 后台剪贴板守护进程的结果摘要。
/// </summary>
public sealed record AdbActivationResult(
    bool Success,
    string Summary,
    string? Detail = null,
    string? AdbPathUsed = null,
    int ActivatedDeviceCount = 0);

/// <summary>
/// Windows 端 USB 一键激活 Android 手机后台无感同步服务：
/// 自动探测本机 adb.exe（PATH / Android SDK / 本地缓存），缺失时按需自动下载官方 Platform-Tools 精简缓存，
/// 连接手机后自动查询 ClipSync APK 路径并拉起独立特权守护进程，全程无需用户配置环境变量或敲命令行。
/// </summary>
public sealed class AndroidAdbActivator
{
    public const string OfficialPlatformToolsZipUrl =
        "https://dl.google.com/android/repository/platform-tools-latest-windows.zip";

    public const string AndroidPackageName = "com.clipsync.app";
    public const string DaemonMainClass = "com.clipsync.app.clipboard.PrivilegedClipboardDaemon";
    public const string DaemonLogPath = "/data/local/tmp/clipsync_daemon.log";

    private static readonly string[] RequiredPlatformToolFiles =
    [
        "adb.exe",
        "AdbWinApi.dll",
        "AdbWinUsbApi.dll"
    ];

    private static readonly HttpClient DownloadHttp = CreateDownloadClient();

    private static HttpClient CreateDownloadClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            UseProxy = true
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"ClipSync-Windows/{AppUpdateService.CurrentVersion}");
        return client;
    }

    public static string CachedPlatformToolsDir =>
        Path.Combine(AppSettingsStore.AppDataDir, "tools", "platform-tools");

    public static string CachedAdbExePath =>
        Path.Combine(CachedPlatformToolsDir, "adb.exe");

    /// <summary>
    /// 检测本机是否已有可用的 adb.exe（依次检查本地缓存、系统 PATH、常见 Android SDK 目录）。
    /// </summary>
    public static string? TryLocateExistingAdb()
    {
        if (IsCompleteAdbDir(CachedPlatformToolsDir))
            return CachedAdbExePath;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var rawDir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(rawDir.Trim('"'), "adb.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var sdkRoots = new[]
        {
            Environment.GetEnvironmentVariable("ANDROID_HOME"),
            Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
            Path.Combine(localAppData, "Android", "Sdk"),
            Path.Combine(userProfile, "Android", "Sdk"),
            @"C:\Android\Sdk"
        };

        foreach (var root in sdkRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            try
            {
                var candidate = Path.Combine(root.Trim(), "platform-tools", "adb.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
                // Ignore invalid env paths.
            }
        }

        const string directStandalone = @"C:\platform-tools\adb.exe";
        if (File.Exists(directStandalone))
            return directStandalone;

        return null;
    }

    private static bool IsCompleteAdbDir(string dir) =>
        RequiredPlatformToolFiles.All(f => File.Exists(Path.Combine(dir, f)));

    /// <summary>
    /// 一键执行：确保 adb 可用 → 检测已连接手机 → 查询 APK 路径 → 启动并校验守护进程。
    /// </summary>
    public async Task<AdbActivationResult> ActivateConnectedDevicesAsync(
        IProgress<AdbActivationProgress>? progress = null,
        CancellationToken ct = default)
    {
        try
        {
            progress?.Report(new AdbActivationProgress("正在检测本机 ADB 工具..."));
            var adbPath = TryLocateExistingAdb();
            if (string.IsNullOrWhiteSpace(adbPath))
            {
                adbPath = await DownloadOfficialPlatformToolsAsync(progress, ct);
            }

            AppLogger.Info("AndroidAdb", $"Using adb executable: {adbPath}");
            progress?.Report(new AdbActivationProgress("正在检测通过 USB 连接的手机..."));

            var devOut = await RunProcessAsync(adbPath, "devices -l", timeoutMs: 15_000, ct);
            var devices = ParseAdbDevicesOutput(devOut.StdOut);
            if (devices.Count == 0)
            {
                return new AdbActivationResult(
                    false,
                    "未检测到已连接的 Android 手机",
                    "请用数据线将手机连接至电脑，并在手机「开发者选项」中打开「USB 调试」后重试。",
                    adbPath);
            }

            var readyDevices = devices.Where(d => d.State == "device").ToList();
            if (readyDevices.Count == 0)
            {
                if (devices.Any(d => d.State == "unauthorized"))
                {
                    return new AdbActivationResult(
                        false,
                        "等待手机端授权 USB 调试",
                        "请在手机屏幕上点击「允许 USB 调试」（建议勾选「一律允许」），然后再次点击「USB 一键激活」。",
                        adbPath);
                }

                return new AdbActivationResult(
                    false,
                    "已检测到手机，但连接状态异常",
                    "请重新拔插数据线，或在手机开发者选项中重新开关「USB 调试」后重试。",
                    adbPath);
            }

            var activatedNames = new List<string>();
            var errors = new List<string>();

            foreach (var dev in readyDevices)
            {
                var label = dev.DisplayName;
                progress?.Report(new AdbActivationProgress($"正在为 {label} 激活后台无感同步..."));

                var pmRes = await RunProcessAsync(adbPath, $"-s {dev.Serial} shell pm path {AndroidPackageName}", timeoutMs: 10_000, ct);
                var apkPath = ParseApkPath(pmRes.StdOut);
                if (string.IsNullOrWhiteSpace(apkPath))
                {
                    errors.Add($"{label} 尚未安装 ClipSync");
                    continue;
                }

                if (!IsSafeApkPath(apkPath))
                {
                    errors.Add($"{label} 应用路径异常，无法安全执行");
                    continue;
                }

                var launchShellCmd =
                    $"rm -f {DaemonLogPath}; " +
                    $"CLASSPATH={apkPath} nohup app_process /system/bin {DaemonMainClass} --source=pc_adb " +
                    $"</dev/null >{DaemonLogPath} 2>&1 &";

                await RunProcessAsync(adbPath, $"-s {dev.Serial} shell \"{launchShellCmd}\"", timeoutMs: 12_000, ct);

                string daemonLog = string.Empty;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    await Task.Delay(attempt == 0 ? 1_200 : 800, ct);
                    var logRes = await RunProcessAsync(adbPath, $"-s {dev.Serial} shell cat {DaemonLogPath}", timeoutMs: 8_000, ct);
                    daemonLog = logRes.StdOut.Trim();
                    if (daemonLog.Contains("CLIPSYNC_DAEMON_READY", StringComparison.Ordinal) ||
                        daemonLog.Contains("CLIPSYNC_DAEMON_ERROR", StringComparison.Ordinal))
                    {
                        break;
                    }
                }

                AppLogger.Info("AndroidAdb", $"Activation log for {label} ({dev.Serial}): {daemonLog}");

                if (daemonLog.Contains("CLIPSYNC_DAEMON_READY", StringComparison.Ordinal))
                {
                    activatedNames.Add(label);
                }
                else if (daemonLog.Contains("CLIPSYNC_DAEMON_ERROR", StringComparison.Ordinal))
                {
                    var idx = daemonLog.IndexOf("CLIPSYNC_DAEMON_ERROR", StringComparison.Ordinal);
                    var reason = daemonLog[(idx + "CLIPSYNC_DAEMON_ERROR".Length)..].Trim();
                    errors.Add($"{label} 启动失败：{(string.IsNullOrWhiteSpace(reason) ? "请先打开一次手机端 ClipSync 后重试" : reason)}");
                }
                else
                {
                    errors.Add($"{label} 未返回就绪状态，请先在手机上打开一次 ClipSync 后重试");
                }
            }

            if (activatedNames.Count > 0)
            {
                var joined = string.Join("、", activatedNames);
                var extra = errors.Count > 0 ? $"（另有设备未成功：{string.Join("；", errors)}）" : string.Empty;
                return new AdbActivationResult(
                    true,
                    $"✓ 已激活 {joined} 的后台无感同步，现在可拔掉数据线！{extra}",
                    null,
                    adbPath,
                    activatedNames.Count);
            }

            return new AdbActivationResult(
                false,
                errors.Count > 0 ? string.Join("；", errors) : "激活失败，请确认手机已安装并打开 ClipSync 后重试",
                null,
                adbPath);
        }
        catch (OperationCanceledException)
        {
            return new AdbActivationResult(false, "已取消激活操作");
        }
        catch (Exception ex)
        {
            AppLogger.Error("AndroidAdb", "USB one-click activation failed", ex);
            return new AdbActivationResult(false, $"激活失败：{ex.Message}");
        }
    }

    private static async Task<string> DownloadOfficialPlatformToolsAsync(
        IProgress<AdbActivationProgress>? progress,
        CancellationToken ct)
    {
        progress?.Report(new AdbActivationProgress("本机未检测到 ADB，正在自动下载官方工具（仅首次，约 6MB）...", 0));
        AppLogger.Info("AndroidAdb", $"Downloading official Android Platform-Tools from {OfficialPlatformToolsZipUrl}");

        Directory.CreateDirectory(CachedPlatformToolsDir);
        var tempZip = Path.Combine(CachedPlatformToolsDir, $"platform-tools-{Guid.NewGuid():N}.zip.tmp");

        try
        {
            using var resp = await DownloadHttp.GetAsync(OfficialPlatformToolsZipUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
            await using (var input = await resp.Content.ReadAsStreamAsync(ct))
            await using (var output = File.Create(tempZip))
            {
                var buffer = new byte[32 * 1024];
                long downloaded = 0;
                int lastPct = -1;
                while (true)
                {
                    var n = await input.ReadAsync(buffer, ct);
                    if (n <= 0) break;
                    await output.WriteAsync(buffer.AsMemory(0, n), ct);
                    downloaded += n;
                    if (totalBytes > 0)
                    {
                        var pct = (int)Math.Clamp(downloaded * 100L / totalBytes, 0, 100);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            progress?.Report(new AdbActivationProgress($"正在下载官方 ADB 工具 ({pct}%)...", pct));
                        }
                    }
                }
            }

            progress?.Report(new AdbActivationProgress("正在解压 ADB 组件...", 100));
            using (var archive = ZipFile.OpenRead(tempZip))
            {
                foreach (var required in RequiredPlatformToolFiles)
                {
                    var entry = archive.Entries.FirstOrDefault(e =>
                        string.Equals(Path.GetFileName(e.FullName), required, StringComparison.OrdinalIgnoreCase));
                    if (entry is null)
                        throw new InvalidOperationException($"下载包中缺少必需文件 {required}");

                    var destPath = Path.Combine(CachedPlatformToolsDir, required);
                    var stagePath = destPath + ".new";
                    entry.ExtractToFile(stagePath, overwrite: true);
                    File.Move(stagePath, destPath, overwrite: true);
                }
            }

            if (!IsCompleteAdbDir(CachedPlatformToolsDir))
                throw new InvalidOperationException("ADB 组件解压不完整，请重试");

            AppLogger.Info("AndroidAdb", $"Cached official adb tools to {CachedPlatformToolsDir}");
            return CachedAdbExePath;
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                $"无法自动下载官方 ADB 工具（{ex.Message}）。请检查网络连接或手动安装 Android Platform-Tools 后重试。", ex);
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { /* ignore */ }
        }
    }

    public sealed record AdbDeviceInfo(string Serial, string State, string? Model)
    {
        public string DisplayName => !string.IsNullOrWhiteSpace(Model) ? Model : Serial;
    }

    public static List<AdbDeviceInfo> ParseAdbDevicesOutput(string stdout)
    {
        var list = new List<AdbDeviceInfo>();
        if (string.IsNullOrWhiteSpace(stdout)) return list;

        foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 ||
                line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("*", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = Regex.Split(line, @"\s+");
            if (parts.Length < 2) continue;

            var serial = parts[0];
            var state = parts[1].ToLowerInvariant();
            string? model = null;
            foreach (var token in parts.Skip(2))
            {
                if (token.StartsWith("model:", StringComparison.OrdinalIgnoreCase))
                {
                    model = token["model:".Length..].Replace('_', ' ').Trim();
                    break;
                }
            }
            list.Add(new AdbDeviceInfo(serial, state, model));
        }

        return list;
    }

    public static string? ParseApkPath(string pmPathOutput)
    {
        if (string.IsNullOrWhiteSpace(pmPathOutput)) return null;
        var candidates = pmPathOutput
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("package:", StringComparison.OrdinalIgnoreCase))
            .Select(l => l["package:".Length..].Trim())
            .Where(p => p.Length > 0)
            .ToList();

        return candidates.FirstOrDefault(p => p.EndsWith("/base.apk", StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault();
    }

    public static bool IsSafeApkPath(string apkPath) =>
        !string.IsNullOrWhiteSpace(apkPath) &&
        !apkPath.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or ';' or '`' or '$' or '|' or '&');

    private sealed record ProcessRunResult(int ExitCode, string StdOut, string StdErr);

    private static async Task<ProcessRunResult> RunProcessAsync(
        string exePath,
        string arguments,
        int timeoutMs,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动 {Path.GetFileName(exePath)}");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
            return new ProcessRunResult(proc.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { proc.Kill(entireProcessTree: false); } catch { /* ignore */ }
            throw new TimeoutException($"执行 ADB 命令超时（{timeoutMs / 1000} 秒）");
        }
    }
}
