using System.IO;
using System.Text.Json;

namespace ClipSync.Windows.Storage;

/// <summary>
/// 文件传输记录的磁盘持久化数据结构（保存至 `file_transfers.json`）。
/// </summary>
/// <param name="EventId">传输唯一事件 ID</param>
/// <param name="TimeUnixMs">传输开始时间戳（UTC 毫秒）</param>
/// <param name="IsIncoming">是否为接收文件（false 表示本机发送）</param>
/// <param name="FileName">文件展示名</param>
/// <param name="Mime">文件 MIME 类型</param>
/// <param name="SenderName">发送方名称或目标设备描述</param>
/// <param name="LocalFilePath">本地文件绝对路径</param>
/// <param name="ByteSize">文件总字节数</param>
/// <param name="TransportLabel">传输通道标签（局域网/中转/离线等）</param>
/// <param name="StatusLabel">传输状态文案</param>
/// <param name="IsError">是否传输失败</param>
/// <param name="IsInProgress">持久化时是否处于进行中（冷启动加载时自动归一化为中断）</param>
/// <param name="IsCancelled">是否已取消</param>
/// <param name="TransferredBytes">已传输字节数</param>
/// <param name="ProgressPercent">传输进度百分比（0~100）</param>
public sealed record FileTransferRecord(
    string EventId,
    long TimeUnixMs,
    bool IsIncoming,
    string FileName,
    string Mime,
    string SenderName,
    string LocalFilePath,
    long ByteSize,
    string TransportLabel,
    string StatusLabel,
    bool IsError,
    bool IsInProgress,
    bool IsCancelled,
    long TransferredBytes,
    double ProgressPercent,
    bool IsPaused = false,
    bool CanResume = false,
    string? TargetDeviceId = null,
    string? TargetDeviceName = null,
    string? ResumeKey = null,
    string? SenderDeviceId = null);

/// <summary>
/// Windows 端文件传输记录的本地 JSON 原子持久化存储。
/// 仅在新增、进入终态或清空时写入磁盘，避免高频进度刷新引起额外磁盘 IO；
/// 冷启动时自动将上次异常退出遗留的进行中记录归一化为中断态。
/// </summary>
public static class FileTransferHistoryStore
{
    public const int DefaultMaxItems = 100;

    private static readonly Lock IoGate = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// 从本地 JSON 文件加载历史文件传输记录，并清理接收目录遗留的临时分片文件。
    /// </summary>
    public static List<FileTransferItem> Load(
        string? filePath = null,
        string? downloadDir = null,
        int maxItems = DefaultMaxItems)
    {
        if (!string.IsNullOrWhiteSpace(downloadDir))
            FileSaveHelper.CleanupOrphanTempFiles(downloadDir);

        var path = string.IsNullOrWhiteSpace(filePath) ? AppSettingsStore.FileTransfersPath : filePath;
        List<FileTransferRecord>? rawRecords = null;

        lock (IoGate)
        {
            if (!File.Exists(path))
                return [];

            try
            {
                var json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json))
                    return [];
                rawRecords = JsonSerializer.Deserialize<List<FileTransferRecord>>(json, JsonOpts);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("FileHistory", $"Failed to load persisted file transfer records: {ex.Message}", ex);
                return [];
            }
        }

        if (rawRecords is null || rawRecords.Count == 0)
            return [];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var normalized = new List<FileTransferRecord>(Math.Min(rawRecords.Count, maxItems));
        var modified = false;

        foreach (var rec in rawRecords)
        {
            if (string.IsNullOrWhiteSpace(rec.EventId) || !seen.Add(rec.EventId))
            {
                modified = true;
                continue;
            }

            if (normalized.Count >= maxItems)
            {
                modified = true;
                break;
            }

            if (rec.IsInProgress)
            {
                modified = true;
                var safeTransport = string.IsNullOrWhiteSpace(rec.TransportLabel) || rec.TransportLabel == "准备中"
                    ? "中断"
                    : rec.TransportLabel;
                var resumable = CanResumeAfterColdStart(rec, downloadDir);
                normalized.Add(rec with
                {
                    IsInProgress = false,
                    IsPaused = false,
                    IsError = true,
                    IsCancelled = false,
                    CanResume = resumable,
                    TransportLabel = safeTransport,
                    StatusLabel = resumable
                        ? (rec.IsIncoming ? "接收中断，可继续" : "发送中断，可继续")
                        : (rec.IsIncoming ? "接收中断" : "发送中断")
                });
            }
            else if (rec.IsPaused || rec.CanResume)
            {
                var resumable = CanResumeAfterColdStart(rec, downloadDir);
                if (resumable != rec.CanResume || (rec.IsPaused && !resumable))
                {
                    modified = true;
                    normalized.Add(rec with
                    {
                        IsPaused = resumable && rec.IsPaused,
                        IsError = !resumable && !rec.IsCancelled,
                        CanResume = resumable,
                        StatusLabel = resumable ? rec.StatusLabel : (rec.IsIncoming ? "接收中断" : "源文件已失效")
                    });
                }
                else
                {
                    normalized.Add(rec);
                }
            }
            else
            {
                normalized.Add(rec);
            }
        }

        if (modified)
            SaveRecords(normalized, path);

        return normalized.Select(ToItem).ToList();
    }

    /// <summary>
    /// 将当前文件传输记录快照原子写入本地 JSON 文件。
    /// </summary>
    public static void Save(
        IEnumerable<FileTransferItem> items,
        string? filePath = null,
        int maxItems = DefaultMaxItems)
    {
        var snapshot = items
            .Where(i => !string.IsNullOrWhiteSpace(i.EventId))
            .Take(maxItems)
            .Select(FromItem)
            .ToList();
        SaveRecords(snapshot, filePath);
    }

    private static void SaveRecords(IReadOnlyList<FileTransferRecord> records, string? filePath = null)
    {
        var path = string.IsNullOrWhiteSpace(filePath) ? AppSettingsStore.FileTransfersPath : filePath;
        lock (IoGate)
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);

                var tmp = path + ".tmp";
                var json = JsonSerializer.Serialize(records, JsonOpts);
                File.WriteAllText(tmp, json);
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("FileHistory", $"Failed to persist file transfer records: {ex.Message}", ex);
            }
        }
    }

    private static bool CanResumeAfterColdStart(FileTransferRecord rec, string? downloadDir)
    {
        if (rec.IsCancelled) return false;
        if (!rec.IsIncoming)
            return !string.IsNullOrWhiteSpace(rec.LocalFilePath) && File.Exists(rec.LocalFilePath);
        return !string.IsNullOrWhiteSpace(rec.ResumeKey) && FileSaveHelper.HasValidResumePart(downloadDir, rec.ResumeKey);
    }

    private static FileTransferRecord FromItem(FileTransferItem item)
    {
        var timeMs = new DateTimeOffset(item.LocalTime).ToUnixTimeMilliseconds();
        return new FileTransferRecord(
            EventId: item.EventId,
            TimeUnixMs: timeMs,
            IsIncoming: item.IsIncoming,
            FileName: item.FileName,
            Mime: item.Mime,
            SenderName: item.SenderName,
            LocalFilePath: item.LocalFilePath,
            ByteSize: item.ByteSize,
            TransportLabel: item.TransportLabel,
            StatusLabel: item.StatusLabel,
            IsError: item.IsError,
            IsInProgress: item.IsInProgress,
            IsCancelled: item.IsCancelled,
            TransferredBytes: item.TransferredBytes,
            ProgressPercent: item.ProgressPercent,
            IsPaused: item.IsPaused,
            CanResume: item.CanResume,
            TargetDeviceId: item.TargetDeviceId,
            TargetDeviceName: item.TargetDeviceName,
            ResumeKey: item.ResumeKey,
            SenderDeviceId: item.SenderDeviceId);
    }

    private static FileTransferItem ToItem(FileTransferRecord rec)
    {
        var localTime = rec.TimeUnixMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(rec.TimeUnixMs).LocalDateTime
            : DateTime.Now;
        return new FileTransferItem(
            eventId: rec.EventId,
            localTime: localTime,
            isIncoming: rec.IsIncoming,
            fileName: rec.FileName,
            mime: rec.Mime,
            senderName: rec.SenderName,
            localFilePath: rec.LocalFilePath,
            byteSize: rec.ByteSize,
            transportLabel: rec.TransportLabel,
            statusLabel: rec.StatusLabel,
            isError: rec.IsError,
            isInProgress: rec.IsInProgress,
            isCancelled: rec.IsCancelled,
            transferredBytes: rec.TransferredBytes,
            progressPercent: rec.ProgressPercent,
            isPaused: rec.IsPaused,
            canResume: rec.CanResume,
            targetDeviceId: rec.TargetDeviceId,
            targetDeviceName: rec.TargetDeviceName,
            resumeKey: rec.ResumeKey,
            senderDeviceId: rec.SenderDeviceId);
    }
}
