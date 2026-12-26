using System.IO;
using ClipSync.Protocol.Diagnostics;

namespace ClipSync.Windows.Storage;

public static class AppLogger
{
    private static DailyFileLogger? _instance;

    public static string LogDirectory => AppSettingsStore.LogDir;

    public static void Initialize()
    {
        if (_instance is not null) return;
        _instance = new DailyFileLogger(AppSettingsStore.LogDir, filePrefix: "clipsync");
        Info("App", $"ClipSync Windows started. logDir={AppSettingsStore.LogDir}");
    }

    public static string GetTodayLogPath() =>
        _instance?.GetTodayLogFilePath() ?? Path.Combine(AppSettingsStore.LogDir, $"clipsync-{DateTime.Now:yyyy-MM-dd}.log");

    public static void Info(string tag, string message) => _instance?.Info(tag, message);
    public static void Warn(string tag, string message, Exception? ex = null) => _instance?.Warn(tag, message, ex);
    public static void Error(string tag, string message, Exception? ex = null) => _instance?.Error(tag, message, ex);

    public static void Shutdown()
    {
        Info("App", "ClipSync Windows shutting down.");
        var prev = Interlocked.Exchange(ref _instance, null);
        prev?.Dispose();
    }
}
