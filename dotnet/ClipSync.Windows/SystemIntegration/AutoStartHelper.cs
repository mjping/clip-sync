using ClipSync.Windows.Storage;
using Microsoft.Win32;

namespace ClipSync.Windows.SystemIntegration;

public static class AutoStartHelper
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ClipSync";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("AutoStart", $"Failed reading Run registry key: {ex.Message}", ex);
            return false;
        }
    }

    public static bool SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null) return false;

            if (enabled)
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath)) return false;
                key.SetValue(ValueName, $"\"{exePath}\" --minimized");
                AppLogger.Info("AutoStart", $"Enabled Windows startup entry: {exePath}");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                AppLogger.Info("AutoStart", "Disabled Windows startup entry.");
            }
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("AutoStart", $"Failed updating Run registry key (enabled={enabled})", ex);
            return false;
        }
    }
}
