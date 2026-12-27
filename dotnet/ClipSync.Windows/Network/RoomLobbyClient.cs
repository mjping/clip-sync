using System.Net.WebSockets;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Transport;
using ClipSync.Protocol.Wire;

namespace ClipSync.Windows.Network;

/// <summary>
/// 房间大厅短连接查询与密码预校验客户端（验密通过前不中断当前房间的同步连接）。
/// </summary>
public static class RoomLobbyClient
{
    public sealed record LobbyFetchResult(
        List<LobbyRoomInfo> Rooms,
        bool Supported,
        string? ErrorMessage);

    public sealed record PasswordVerifyResult(
        bool Success,
        string? ErrorMessage);

    public static async Task<LobbyFetchResult> FetchRelayRoomsAsync(
        Uri relayUri,
        string? relayToken,
        CancellationToken ct = default,
        bool bypassSystemProxy = false)
    {
        try
        {
            using var ws = new ClientWebSocket();
            if (bypassSystemProxy)
                ws.Options.Proxy = null;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

            await ws.ConnectAsync(relayUri, timeoutCts.Token).ConfigureAwait(false);
            await using var conn = new WebSocketConnection(ws);

            var challengeRaw = await conn.ReceiveMessageAsync(8_000, timeoutCts.Token).ConfigureAwait(false);
            if (challengeRaw is null || challengeRaw.Value.MessageType != WebSocketMessageType.Text)
                return new LobbyFetchResult([], false, "中转站握手异常");

            var challenge = ControlMessageParser.Deserialize<ChallengeMessage>(challengeRaw.Value.AsUtf8Text());
            var relaySig = !string.IsNullOrWhiteSpace(relayToken)
                ? SyncCrypto.ComputeRelayAuthSignature(relayToken.Trim(), challenge.Nonce, "lobby", "lobby", "lobby")
                : null;

            await conn.SendControlAsync(ListRoomsMessage.Create(relaySig), timeoutCts.Token).ConfigureAwait(false);

            var respRaw = await conn.ReceiveMessageAsync(8_000, timeoutCts.Token).ConfigureAwait(false);
            if (respRaw is null || respRaw.Value.MessageType != WebSocketMessageType.Text)
                return new LobbyFetchResult([], false, "当前中转站版本暂不支持房间大厅");

            var json = respRaw.Value.AsUtf8Text();
            var type = ControlMessageParser.PeekType(json);
            if (type == "rooms_list")
            {
                var list = ControlMessageParser.Deserialize<RoomsListMessage>(json);
                return new LobbyFetchResult(list.Rooms ?? [], true, null);
            }

            if (type == "auth_err")
            {
                var err = ControlMessageParser.Deserialize<AuthErrorMessage>(json);
                if (err.Code == "PROTOCOL_ERROR")
                    return new LobbyFetchResult([], false, "当前中转站版本暂不支持房间大厅");
                return new LobbyFetchResult([], true, MapAuthError(err));
            }

            return new LobbyFetchResult([], false, "当前中转站版本暂不支持房间大厅");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new LobbyFetchResult([], false, "拉取中转房间列表超时");
        }
        catch (Exception ex)
        {
            return new LobbyFetchResult([], false, $"连接中转站失败：{ex.Message}");
        }
    }

    public static async Task<PasswordVerifyResult> VerifyRelayRoomPasswordAsync(
        Uri relayUri,
        string? relayToken,
        string expectedPublicRoomId,
        string candidatePassword,
        string deviceId,
        string deviceName,
        CancellationToken ct = default,
        bool bypassSystemProxy = false)
    {
        var key = candidatePassword.Trim();
        if (key.Length < 8)
            return new PasswordVerifyResult(false, "房间密码至少需要 8 位");

        DerivedKeys derived;
        try { derived = SyncCrypto.DeriveKeys(key); }
        catch { return new PasswordVerifyResult(false, "房间密码格式无效"); }

        try
        {
            using var ws = new ClientWebSocket();
            if (bypassSystemProxy)
                ws.Options.Proxy = null;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

            await ws.ConnectAsync(relayUri, timeoutCts.Token).ConfigureAwait(false);
            await using var conn = new WebSocketConnection(ws);

            var challengeRaw = await conn.ReceiveMessageAsync(8_000, timeoutCts.Token).ConfigureAwait(false);
            if (challengeRaw is null || challengeRaw.Value.MessageType != WebSocketMessageType.Text)
                return new PasswordVerifyResult(false, "中转站握手失败");

            var challenge = ControlMessageParser.Deserialize<ChallengeMessage>(challengeRaw.Value.AsUtf8Text());
            var verifyDeviceId = $"{deviceId}-verify";
            var sig = SyncCrypto.ComputeClientAuthSignature(derived.AuthKey, challenge.Nonce, derived.GroupId, verifyDeviceId, ProtocolConstants.PlatformWindows);
            var relaySig = !string.IsNullOrWhiteSpace(relayToken)
                ? SyncCrypto.ComputeRelayAuthSignature(relayToken.Trim(), challenge.Nonce, derived.GroupId, verifyDeviceId, ProtocolConstants.PlatformWindows)
                : null;

            await conn.SendControlAsync(
                AuthMessage.Create(
                    derived.GroupId,
                    verifyDeviceId,
                    deviceName,
                    ProtocolConstants.PlatformWindows,
                    null,
                    0,
                    sig,
                    relaySig,
                    expectedPublicRoomId: expectedPublicRoomId),
                timeoutCts.Token).ConfigureAwait(false);

            var respRaw = await conn.ReceiveMessageAsync(8_000, timeoutCts.Token).ConfigureAwait(false);
            if (respRaw is null || respRaw.Value.MessageType != WebSocketMessageType.Text)
                return new PasswordVerifyResult(false, "未收到中转站校验响应");

            var json = respRaw.Value.AsUtf8Text();
            var type = ControlMessageParser.PeekType(json);
            if (type == "auth_ok")
            {
                await conn.TryCloseAsync(WebSocketCloseStatus.NormalClosure, "verified").ConfigureAwait(false);
                return new PasswordVerifyResult(true, null);
            }

            if (type == "auth_err")
            {
                var err = ControlMessageParser.Deserialize<AuthErrorMessage>(json);
                return new PasswordVerifyResult(false, MapAuthError(err));
            }

            return new PasswordVerifyResult(false, "校验失败，请重试");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new PasswordVerifyResult(false, "连接中转站超时，请重试");
        }
        catch (Exception ex)
        {
            return new PasswordVerifyResult(false, $"连接中转站失败：{ex.Message}");
        }
    }

    public static async Task<PasswordVerifyResult> VerifyLanRoomPasswordAsync(
        string host,
        int wsPort,
        string candidatePassword,
        string deviceId,
        string deviceName,
        CancellationToken ct = default)
    {
        var key = candidatePassword.Trim();
        if (key.Length < 8)
            return new PasswordVerifyResult(false, "房间密码至少需要 8 位");

        DerivedKeys derived;
        try { derived = SyncCrypto.DeriveKeys(key); }
        catch { return new PasswordVerifyResult(false, "房间密码格式无效"); }

        try
        {
            using var ws = new ClientWebSocket();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            var uri = new Uri($"ws://{host}:{wsPort}/ws");
            await ws.ConnectAsync(uri, timeoutCts.Token).ConfigureAwait(false);
            await using var conn = new WebSocketConnection(ws);

            var challengeRaw = await conn.ReceiveMessageAsync(4_000, timeoutCts.Token).ConfigureAwait(false);
            if (challengeRaw is null || challengeRaw.Value.MessageType != WebSocketMessageType.Text)
                return new PasswordVerifyResult(false, "局域网握手失败");

            var challenge = ControlMessageParser.Deserialize<ChallengeMessage>(challengeRaw.Value.AsUtf8Text());
            var verifyDeviceId = $"{deviceId}-verify";
            var sig = SyncCrypto.ComputeClientAuthSignature(derived.AuthKey, challenge.Nonce, derived.GroupId, verifyDeviceId, ProtocolConstants.PlatformWindows);

            await conn.SendControlAsync(
                AuthMessage.Create(derived.GroupId, verifyDeviceId, deviceName, ProtocolConstants.PlatformWindows, null, 0, sig),
                timeoutCts.Token).ConfigureAwait(false);

            var respRaw = await conn.ReceiveMessageAsync(4_000, timeoutCts.Token).ConfigureAwait(false);
            if (respRaw is null || respRaw.Value.MessageType != WebSocketMessageType.Text)
                return new PasswordVerifyResult(false, "未收到目标主机响应");

            var json = respRaw.Value.AsUtf8Text();
            var type = ControlMessageParser.PeekType(json);
            if (type == "auth_ok")
            {
                var ok = ControlMessageParser.Deserialize<AuthOkMessage>(json);
                if (string.IsNullOrWhiteSpace(ok.ServerDeviceId) || string.IsNullOrWhiteSpace(ok.ServerSig))
                    return new PasswordVerifyResult(false, "目标主机签名无效");

                var expectedSrv = SyncCrypto.ComputeServerAuthSignature(derived.AuthKey, challenge.Nonce, derived.GroupId, ok.ServerDeviceId);
                if (!SyncCrypto.VerifyHexSignature(expectedSrv, ok.ServerSig))
                    return new PasswordVerifyResult(false, "房间密码错误");

                await conn.TryCloseAsync(WebSocketCloseStatus.NormalClosure, "verified").ConfigureAwait(false);
                return new PasswordVerifyResult(true, null);
            }

            if (type == "auth_err")
                return new PasswordVerifyResult(false, "房间密码错误");

            return new PasswordVerifyResult(false, "房间密码错误");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new PasswordVerifyResult(false, "连接局域网主机超时");
        }
        catch (Exception ex)
        {
            return new PasswordVerifyResult(false, $"无法连接局域网主机：{ex.Message}");
        }
    }

    private static string MapAuthError(AuthErrorMessage err) => err.Code switch
    {
        "ROOM_PASSWORD_INVALID" => "房间密码错误",
        "ROOM_NOT_FOUND" => "该房间已关闭或无人在线",
        "RATE_LIMITED" => string.IsNullOrWhiteSpace(err.Message) ? "密码尝试过于频繁，请稍后再试" : err.Message,
        "INVALID_RELAY_TOKEN" => "中转站门禁口令错误，请在系统设置中核对",
        "GROUP_NOT_ALLOWED" => "该房间不在中转站白名单中",
        _ => string.IsNullOrWhiteSpace(err.Message) ? $"校验失败（{err.Code}）" : err.Message
    };
}
