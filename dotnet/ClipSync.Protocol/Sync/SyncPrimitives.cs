using System.Security.Cryptography;

namespace ClipSync.Protocol.Sync;

public static class EventIdGenerator
{
    public static string Next(DateTimeOffset? nowUtc = null)
    {
        var ms = (nowUtc ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
        var rand = RandomNumberGenerator.GetBytes(4);
        return $"{ms:x12}-{Convert.ToHexString(rand).ToLowerInvariant()}";
    }
}

public sealed class DeduplicationCache
{
    private readonly Lock _gate = new();
    private readonly int _capacity;
    private readonly HashSet<string> _set = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public DeduplicationCache(int capacity = 256)
    {
        _capacity = Math.Max(16, capacity);
    }

    public bool TryMarkSeen(string eventId)
    {
        if (string.IsNullOrEmpty(eventId)) return false;

        lock (_gate)
        {
            if (!_set.Add(eventId))
                return false;

            _order.Enqueue(eventId);
            while (_order.Count > _capacity)
            {
                var oldest = _order.Dequeue();
                _set.Remove(oldest);
            }

            return true;
        }
    }

    public bool HasSeen(string eventId)
    {
        if (string.IsNullOrEmpty(eventId)) return false;
        lock (_gate)
        {
            return _set.Contains(eventId);
        }
    }
}

public sealed class LoopGuard
{
    private readonly Lock _gate = new();
    private readonly TimeSpan _window;
    private readonly List<AppliedEntry> _entries = [];

    public LoopGuard(int windowMs = 6_000)
    {
        _window = TimeSpan.FromMilliseconds(windowMs);
    }

    public void RecordRemoteApply(string eventId, string sha256Hex, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            PruneLocked(now);
            _entries.Add(new AppliedEntry(eventId, sha256Hex, now));
        }
    }

    public bool ShouldSuppress(string? originEventId, string? sha256Hex, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            PruneLocked(now);
            foreach (var entry in _entries)
            {
                if (!string.IsNullOrEmpty(originEventId) &&
                    string.Equals(entry.EventId, originEventId, StringComparison.Ordinal))
                {
                    return true;
                }

                if (!string.IsNullOrEmpty(sha256Hex) &&
                    string.Equals(entry.Sha256Hex, sha256Hex, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private void PruneLocked(DateTimeOffset now)
    {
        _entries.RemoveAll(e => now - e.AppliedAt > _window);
    }

    private sealed record AppliedEntry(string EventId, string Sha256Hex, DateTimeOffset AppliedAt);
}
