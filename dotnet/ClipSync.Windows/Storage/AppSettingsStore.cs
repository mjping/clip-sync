using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Wire;

namespace ClipSync.Windows.Storage;

/// <summary>
/// 本地记住的常用房间，支持一键切换而不丢失原房间密码。
/// </summary>
public sealed class SavedRoom
{
    public string RoomName { get; set; } = string.Empty;
    public string SyncKey { get; set; } = string.Empty;
    public bool VisibleInLobby { get; set; } = true;
    public long LastUsedUnixMs { get; set; }
    public string? LastPublicRoomId { get; set; }

    [JsonIgnore]
    public string GroupId
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SyncKey)) return string.Empty;
            try { return SyncCrypto.DeriveKeys(SyncKey).GroupId; }
            catch { return string.Empty; }
        }
    }
}

public sealed class AppSettings
{
    public const int DefaultHistoryRetentionHours = 168; // 7 days; 0 = forever
    public const int MaxSavedRooms = 12;
    public const string ShortcutAltV = "alt+v";
    public const string ShortcutCtrlAltV = "ctrl+alt+v";
    public const string ShortcutCtrlShiftV = "ctrl+shift+v";

    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public string SyncKey { get; set; } = string.Empty;
    public string RoomName { get; set; } = string.Empty;
    public bool RoomVisibleInLobby { get; set; } = true;
    public List<SavedRoom> SavedRooms { get; set; } = [];
    public bool RelayEnabled { get; set; }
    public string RelayUrl { get; set; } = string.Empty;
    public string RelayToken { get; set; } = string.Empty;
    public bool P2pEnabled { get; set; } = true;
    public string CustomStunServers { get; set; } = string.Empty;
    public int LanWsPort { get; set; } = ProtocolConstants.DefaultLanWsPort;
    public int LanUdpPort { get; set; } = ProtocolConstants.DefaultLanUdpPort;
    public string FileDownloadDir { get; set; } = string.Empty;
    public bool AutoStart { get; set; }
    public bool AutoCheckUpdatesOnStartup { get; set; } = true;
    public bool SyncEnabled { get; set; } = true;
    public int HistoryRetentionHours { get; set; } = DefaultHistoryRetentionHours;
    public bool TakeOverSystemWinV { get; set; }
    public string AlternatePopupShortcut { get; set; } = ShortcutAltV;
    public double? QuickPopupLeft { get; set; }
    public double? QuickPopupTop { get; set; }
    public string LastFileTargetDeviceId { get; set; } = string.Empty;

    [JsonIgnore]
    public string EffectiveRelayUrl => RelayEnabled ? RelayUrlNormalizer.NormalizeOrEmpty(RelayUrl) : string.Empty;

    [JsonIgnore]
    public string EffectiveRelayToken => RelayEnabled ? RelayToken.Trim() : string.Empty;

    public AppSettings WithSyncKey(string syncKey, string? roomName = null, bool? visibleInLobby = null)
    {
        var updated = Clone();
        updated.SyncKey = syncKey.Trim();
        if (!string.IsNullOrWhiteSpace(roomName))
            updated.RoomName = RoomNameGenerator.Normalize(roomName);
        else if (string.IsNullOrWhiteSpace(updated.RoomName))
            updated.RoomName = RoomNameGenerator.Generate();

        if (visibleInLobby.HasValue)
            updated.RoomVisibleInLobby = visibleInLobby.Value;

        updated.UpsertCurrentRoomIntoSaved();
        return updated;
    }

    public AppSettings Clone()
    {
        var copy = (AppSettings)MemberwiseClone();
        copy.SavedRooms = SavedRooms
            .Select(r => new SavedRoom
            {
                RoomName = r.RoomName,
                SyncKey = r.SyncKey,
                VisibleInLobby = r.VisibleInLobby,
                LastUsedUnixMs = r.LastUsedUnixMs,
                LastPublicRoomId = r.LastPublicRoomId
            })
            .ToList();
        return copy;
    }

    public void UpsertCurrentRoomIntoSaved(string? publicRoomId = null)
    {
        if (string.IsNullOrWhiteSpace(SyncKey)) return;
        string groupId;
        try { groupId = SyncCrypto.DeriveKeys(SyncKey).GroupId; }
        catch { return; }

        RoomName = RoomNameGenerator.Normalize(RoomName);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        SavedRooms ??= [];
        SavedRooms.RemoveAll(r => string.IsNullOrWhiteSpace(r.SyncKey));

        var existingIdx = SavedRooms.FindIndex(r =>
            string.Equals(r.GroupId, groupId, StringComparison.OrdinalIgnoreCase));
        var existingPublicId = existingIdx >= 0 ? SavedRooms[existingIdx].LastPublicRoomId : null;
        var resolvedPublicId = !string.IsNullOrWhiteSpace(publicRoomId)
            ? publicRoomId.Trim()
            : existingPublicId;

        var entry = new SavedRoom
        {
            RoomName = RoomName,
            SyncKey = SyncKey.Trim(),
            VisibleInLobby = RoomVisibleInLobby,
            LastUsedUnixMs = now,
            LastPublicRoomId = resolvedPublicId
        };

        if (existingIdx >= 0)
        {
            SavedRooms[existingIdx] = entry;
            for (var i = SavedRooms.Count - 1; i > existingIdx; i--)
            {
                if (string.Equals(SavedRooms[i].GroupId, groupId, StringComparison.OrdinalIgnoreCase))
                    SavedRooms.RemoveAt(i);
            }
        }
        else
        {
            SavedRooms.Add(entry);
            while (SavedRooms.Count > MaxSavedRooms)
            {
                var evictIdx = 0;
                var oldestTs = long.MaxValue;
                for (var i = 0; i < SavedRooms.Count - 1; i++)
                {
                    if (SavedRooms[i].LastUsedUnixMs < oldestTs)
                    {
                        oldestTs = SavedRooms[i].LastUsedUnixMs;
                        evictIdx = i;
                    }
                }
                SavedRooms.RemoveAt(evictIdx);
            }
        }
    }

    public bool UpdateCurrentRoomPublicId(string? publicRoomId)
    {
        if (string.IsNullOrWhiteSpace(publicRoomId) || string.IsNullOrWhiteSpace(SyncKey))
            return false;
        string groupId;
        try { groupId = SyncCrypto.DeriveKeys(SyncKey).GroupId; }
        catch { return false; }

        var trimmed = publicRoomId.Trim();
        var existing = SavedRooms?.FirstOrDefault(r =>
            string.Equals(r.GroupId, groupId, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && string.Equals(existing.LastPublicRoomId, trimmed, StringComparison.OrdinalIgnoreCase))
            return false;

        UpsertCurrentRoomIntoSaved(trimmed);
        return true;
    }

    public bool RemoveSavedRoom(string groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId) || SavedRooms is null) return false;
        return SavedRooms.RemoveAll(r => string.Equals(r.GroupId, groupId, StringComparison.OrdinalIgnoreCase)) > 0;
    }

    public static string NormalizeAlternateShortcut(string? shortcut) => shortcut?.Trim().ToLowerInvariant() switch
    {
        ShortcutCtrlAltV => ShortcutCtrlAltV,
        ShortcutCtrlShiftV => ShortcutCtrlShiftV,
        _ => ShortcutAltV
    };

    public static string FormatActiveShortcutLabel(bool takeOverWinV, string? alternateShortcut)
    {
        if (takeOverWinV) return "Win + V";
        return NormalizeAlternateShortcut(alternateShortcut) switch
        {
            ShortcutCtrlAltV => "Ctrl + Alt + V",
            ShortcutCtrlShiftV => "Ctrl + Shift + V",
            _ => "Alt + V"
        };
    }

    public static int NormalizeRetentionHours(int hours) =>
        hours < 0 ? DefaultHistoryRetentionHours : hours;

    public static string FormatRetentionLabel(int hours) => hours switch
    {
        <= 0 => "永久",
        24 => "24 小时",
        _ when hours % 24 == 0 => $"{hours / 24} 天",
        _ => $"{hours} 小时"
    };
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
    public static string HistoryDbPath => Path.Combine(AppDataDir, "history.db");
    public static string LegacyHistoryJsonPath => Path.Combine(AppDataDir, "history.json");
    public static string FileTransfersPath => Path.Combine(AppDataDir, "file_transfers.json");
    public static string ImageCacheDir => Path.Combine(AppDataDir, "cache");
    public static string LogDir => Path.Combine(AppDataDir, "logs");
    public static string DefaultFileDownloadDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "ClipSync");

    public static AppSettings LoadOrCreate()
    {
        Directory.CreateDirectory(AppDataDir);
        Directory.CreateDirectory(ImageCacheDir);

        AppSettings? settings = null;
        string? rawJson = null;
        if (File.Exists(SettingsPath))
        {
            try
            {
                rawJson = File.ReadAllText(SettingsPath);
                settings = JsonSerializer.Deserialize<AppSettings>(rawJson, JsonOpts);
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
        else if (rawJson is not null &&
                 !rawJson.Contains("\"RelayEnabled\"", StringComparison.OrdinalIgnoreCase) &&
                 !string.IsNullOrWhiteSpace(settings.RelayUrl))
        {
            settings.RelayEnabled = true;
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

        if (string.IsNullOrWhiteSpace(settings.RoomName))
        {
            settings.RoomName = RoomNameGenerator.Generate();
            changed = true;
        }

        if (rawJson is not null && !rawJson.Contains("\"RoomVisibleInLobby\"", StringComparison.OrdinalIgnoreCase))
        {
            settings.RoomVisibleInLobby = true;
            changed = true;
        }

        settings.SavedRooms ??= [];
        var currentGroupId = SyncCrypto.DeriveKeys(settings.SyncKey).GroupId;
        if (!settings.SavedRooms.Any(r => string.Equals(r.GroupId, currentGroupId, StringComparison.OrdinalIgnoreCase)))
        {
            settings.UpsertCurrentRoomIntoSaved();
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

        if (settings.HistoryRetentionHours < 0)
        {
            settings.HistoryRetentionHours = AppSettings.DefaultHistoryRetentionHours;
            changed = true;
        }

        var normalizedAlt = AppSettings.NormalizeAlternateShortcut(settings.AlternatePopupShortcut);
        if (!string.Equals(settings.AlternatePopupShortcut, normalizedAlt, StringComparison.Ordinal))
        {
            settings.AlternatePopupShortcut = normalizedAlt;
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
