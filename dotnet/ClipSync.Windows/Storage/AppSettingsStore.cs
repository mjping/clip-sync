using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Wire;

namespace ClipSync.Windows.Storage;

public sealed class AppSettings
{
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public string SyncKey { get; set; } = string.Empty;
    public string RelayUrl { get; set; } = string.Empty;
    public string RelayToken { get; set; } = string.Empty;
    public int LanWsPort { get; set; } = ProtocolConstants.DefaultLanWsPort;
    public int LanUdpPort { get; set; } = ProtocolConstants.DefaultLanUdpPort;
    public string FileDownloadDir { get; set; } = string.Empty;
    public bool AutoStart { get; set; }
    public bool SyncEnabled { get; set; } = true;
}

public static class AppSettingsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string AppDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClipSync");

    public static string SettingsPath => Path.Combine(AppDataDir, "config.json");
    public static string ImageCacheDir => Path.Combine(AppDataDir, "cache");
    public static string LogDir => Path.Combine(AppDataDir, "logs");
    public static string DefaultFileDownloadDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "ClipSync");

    public static AppSettings LoadOrCreate()
    {
        Directory.CreateDirectory(AppDataDir);
        Directory.CreateDirectory(ImageCacheDir);

        AppSettings? settings = null;
        if (File.Exists(SettingsPath))
        {
            try
            {
                var json = File.ReadAllText(SettingsPath);
                settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
            }
            catch
            {
                // Corrupt config falls back to regenerated defaults.
            }
        }

        var changed = false;
        if (settings is null)
        {
            settings = new AppSettings();
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(settings.DeviceId))
        {
            settings.DeviceId = "win-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(settings.DeviceName))
        {
            settings.DeviceName = Environment.MachineName;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(settings.SyncKey))
        {
            settings.SyncKey = SyncCrypto.GenerateSyncKey();
            changed = true;
        }

        if (settings.LanWsPort is <= 1024 or > 65535)
        {
            settings.LanWsPort = ProtocolConstants.DefaultLanWsPort;
            changed = true;
        }

        if (settings.LanUdpPort is <= 1024 or > 65535)
        {
            settings.LanUdpPort = ProtocolConstants.DefaultLanUdpPort;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(settings.FileDownloadDir))
        {
            settings.FileDownloadDir = DefaultFileDownloadDir;
            changed = true;
        }

        if (changed)
            Save(settings);

        return settings;
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(AppDataDir);
        var tmp = SettingsPath + ".tmp";
        var json = JsonSerializer.Serialize(settings, JsonOpts);
        File.WriteAllText(tmp, json);
        File.Move(tmp, SettingsPath, overwrite: true);
    }
}
