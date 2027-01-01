using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace ClipSync.Protocol.Wire;

/// <summary>
/// 基于 RFC 5389 UDP Binding 探测的 STUN 优先级选择器。
/// 用于规避 libdatachannel 内部对多 STUN 随机打乱且无失败回退的问题：
/// 按候选优先级并发探测（给予第 0 项短暂优先窗口），只返回单个已确认存活的 STUN 地址并缓存结果。
/// </summary>
public sealed class StunServerSelector
{
    public const int DefaultPrimaryGraceMs = 350;
    public const int DefaultProbeTimeoutMs = 1_200;
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(5);

    private const ushort StunBindingRequestType = 0x0001;
    private const ushort StunBindingSuccessResponseType = 0x0101;
    private const uint StunMagicCookie = 0x2112A442;
    private const ushort StunAttrSoftware = 0x8022;
    private const ushort StunAttrFingerprint = 0x8028;
    private const uint StunFingerprintXor = 0x5354554E;
    private const int StunHeaderBytes = 20;
    private static readonly byte[] SoftwareLibjuice = "libjuice"u8.ToArray();

    private readonly Func<string, CancellationToken, Task<bool>> _probeFunc;
    private readonly int _primaryGraceMs;
    private readonly int _probeTimeoutMs;
    private readonly TimeSpan _cacheTtl;
    private readonly Lock _cacheGate = new();

    private string? _cachedKey;
    private string? _cachedWinner;
    private long _cachedAtMs;

    public StunServerSelector(
        Func<string, CancellationToken, Task<bool>>? probeFunc = null,
        int primaryGraceMs = DefaultPrimaryGraceMs,
        int probeTimeoutMs = DefaultProbeTimeoutMs,
        TimeSpan? cacheTtl = null)
    {
        _probeFunc = probeFunc ?? ProbeUdpStunAsync;
        _primaryGraceMs = Math.Max(0, primaryGraceMs);
        _probeTimeoutMs = Math.Max(100, probeTimeoutMs);
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
    }

    /// <summary>
    /// 同步读取未过期的优先 STUN 缓存；命中时返回单元素列表，未命中返回 null。
    /// </summary>
    public IReadOnlyList<string>? GetCached(IReadOnlyList<string> candidates)
    {
        if (candidates.Count == 0) return candidates;
        if (candidates.Count == 1) return candidates;

        var key = BuildCacheKey(candidates);
        var now = Environment.TickCount64;
        lock (_cacheGate)
        {
            if (_cachedWinner is not null &&
                string.Equals(_cachedKey, key, StringComparison.Ordinal) &&
                now - _cachedAtMs < (long)_cacheTtl.TotalMilliseconds)
            {
                return [_cachedWinner];
            }
        }
        return null;
    }

    /// <summary>
    /// 清空已缓存的 STUN 探测结果（用于网络切换或中转配置变更后重新择优）。
    /// </summary>
    public void Invalidate()
    {
        lock (_cacheGate)
        {
            _cachedKey = null;
            _cachedWinner = null;
            _cachedAtMs = 0;
        }
    }

    /// <summary>
    /// 按优先级并发探测候选 STUN，返回单个已确认存活的 STUN 地址（全部超时时回退返回第 0 项且不写缓存）。
    /// </summary>
    public async Task<IReadOnlyList<string>> SelectAsync(IReadOnlyList<string> candidates, CancellationToken ct = default)
    {
        if (candidates.Count <= 1) return candidates;

        var cached = GetCached(candidates);
        if (cached is not null) return cached;

        var key = BuildCacheKey(candidates);
        var count = candidates.Count;
        var results = new int[count]; // 0=pending, 1=ok, -1=failed
        var winnerTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stateGate = new Lock();
        var graceElapsed = _primaryGraceMs <= 0;
        var remaining = count;

        void TryResolveLocked()
        {
            if (results[0] == 1)
            {
                winnerTcs.TrySetResult(candidates[0]);
                return;
            }

            if (results[0] == -1 || graceElapsed)
            {
                for (var i = 0; i < count; i++)
                {
                    if (results[i] == 1)
                    {
                        winnerTcs.TrySetResult(candidates[i]);
                        return;
                    }
                }
            }

            if (remaining <= 0)
            {
                winnerTcs.TrySetResult(null);
            }
        }

        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(_probeTimeoutMs);
        var probeToken = probeCts.Token;

        var probeTasks = new Task[count];
        for (var i = 0; i < count; i++)
        {
            var idx = i;
            var uri = candidates[i];
            probeTasks[i] = Task.Run(async () =>
            {
                var ok = false;
                try
                {
                    ok = await _probeFunc(uri, probeToken).ConfigureAwait(false);
                }
                catch
                {
                    ok = false;
                }

                lock (stateGate)
                {
                    results[idx] = ok ? 1 : -1;
                    remaining--;
                    TryResolveLocked();
                }
            }, CancellationToken.None);
        }

        Task? graceTask = null;
        if (_primaryGraceMs > 0)
        {
            graceTask = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(_primaryGraceMs, probeToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                lock (stateGate)
                {
                    graceElapsed = true;
                    TryResolveLocked();
                }
            }, CancellationToken.None);
        }

        string? winner = null;
        try
        {
            winner = await winnerTcs.Task.WaitAsync(probeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Probe timeout elapsed; pick any candidate that already succeeded.
            lock (stateGate)
            {
                for (var i = 0; i < count; i++)
                {
                    if (results[i] == 1)
                    {
                        winner = candidates[i];
                        break;
                    }
                }
            }
        }
        finally
        {
            try { await probeCts.CancelAsync().ConfigureAwait(false); } catch { }
            _ = Task.WhenAll(probeTasks);
            _ = graceTask;
        }

        if (!string.IsNullOrWhiteSpace(winner))
        {
            lock (_cacheGate)
            {
                _cachedKey = key;
                _cachedWinner = winner;
                _cachedAtMs = Environment.TickCount64;
            }
            return [winner];
        }

        // All probes timed out (e.g. outbound UDP blocked); still pass deterministic primary entry without caching failure.
        return [candidates[0]];
    }

    public static async Task<bool> ProbeUdpStunAsync(string stunUri, CancellationToken ct)
    {
        if (!P2pDataChannelCodec.TryParseStunHostPort(stunUri, out var host, out var port))
            return false;

        IPAddress? targetIp;
        if (IPAddress.TryParse(host, out var parsed))
        {
            targetIp = parsed;
        }
        else
        {
            IPAddress[] addrs;
            try
            {
                addrs = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            }
            catch
            {
                return false;
            }

            targetIp = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6);
        }

        if (targetIp is null) return false;

        var txId = RandomNumberGenerator.GetBytes(12);
        var request = BuildBindingRequest(txId);

        using var udp = new UdpClient(targetIp.AddressFamily);
        var remoteEp = new IPEndPoint(targetIp, port);
        await udp.SendAsync(request, remoteEp, ct).ConfigureAwait(false);

        while (!ct.IsCancellationRequested)
        {
            var received = await udp.ReceiveAsync(ct).ConfigureAwait(false);
            if (IsValidBindingSuccessResponse(received.Buffer, txId))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 构造与 libjuice 一致的 RFC 5389 STUN Binding Request（含 SOFTWARE="libjuice" 与 FINGERPRINT 属性），
    /// 防止仅接受 20B 裸请求但丢弃带 FINGERPRINT 请求的 STUN 节点（如 stun.hitv.com）被误判可用。
    /// </summary>
    public static byte[] BuildBindingRequest(ReadOnlySpan<byte> txId)
    {
        const int softwareAttrBytes = 4 + 8;     // type(2) + len(2) + "libjuice"(8)
        const int fingerprintAttrBytes = 4 + 4;  // type(2) + len(2) + crc32^xor(4)
        const int bodyBytes = softwareAttrBytes + fingerprintAttrBytes;

        var req = new byte[StunHeaderBytes + bodyBytes];
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(0, 2), StunBindingRequestType);
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(2, 2), bodyBytes);
        BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(4, 4), StunMagicCookie);
        txId.CopyTo(req.AsSpan(8, 12));

        // SOFTWARE attribute (0x8022, length 8, "libjuice")
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(20, 2), StunAttrSoftware);
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(22, 2), (ushort)SoftwareLibjuice.Length);
        SoftwareLibjuice.CopyTo(req.AsSpan(24, SoftwareLibjuice.Length));

        // FINGERPRINT attribute (0x8028, length 4, CRC32(bytes[0..32]) ^ 0x5354554E)
        var fpOffset = StunHeaderBytes + softwareAttrBytes;
        var fingerprint = ComputeCrc32(req.AsSpan(0, fpOffset)) ^ StunFingerprintXor;
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(fpOffset, 2), StunAttrFingerprint);
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(fpOffset + 2, 2), 4);
        BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(fpOffset + 4, 4), fingerprint);
        return req;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        return ~crc;
    }

    internal static bool IsValidBindingSuccessResponse(ReadOnlySpan<byte> response, ReadOnlySpan<byte> expectedTxId)
    {
        if (response.Length < StunHeaderBytes || expectedTxId.Length != 12)
            return false;
        if (BinaryPrimitives.ReadUInt16BigEndian(response.Slice(0, 2)) != StunBindingSuccessResponseType)
            return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(response.Slice(4, 4)) != StunMagicCookie)
            return false;
        return response.Slice(8, 12).SequenceEqual(expectedTxId);
    }

    private static string BuildCacheKey(IReadOnlyList<string> candidates) =>
        string.Join('|', candidates);
}
