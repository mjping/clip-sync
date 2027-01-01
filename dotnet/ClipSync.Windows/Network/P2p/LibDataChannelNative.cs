using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using ClipSync.Windows.Storage;

namespace ClipSync.Windows.Network.P2p;

internal enum RtcState
{
    New = 0,
    Connecting = 1,
    Connected = 2,
    Disconnected = 3,
    Failed = 4,
    Closed = 5
}

internal enum RtcIceState
{
    New = 0,
    Checking = 1,
    Connected = 2,
    Completed = 3,
    Failed = 4,
    Disconnected = 5,
    Closed = 6
}

[StructLayout(LayoutKind.Sequential)]
internal struct RtcConfigurationNative
{
    public nint IceServers;
    public int IceServersCount;
    public nint ProxyServer;
    public nint BindAddress;
    public int CertificateType;
    public nint CertificatePemFile;
    public nint KeyPemFile;
    public nint KeyPemPass;
    public int IceTransportPolicy;
    public byte EnableIceTcp;
    public byte EnableIceUdpMux;
    public byte DisableAutoNegotiation;
    public byte ForceMediaTransport;
    public ushort PortRangeBegin;
    public ushort PortRangeEnd;
    public int Mtu;
    public int MaxMessageSize;
    public byte DisableFingerprintVerification;
}

/// <summary>
/// libdatachannel v0.25.x (datachannel.dll) 的 .NET 10 原生 P/Invoke 封装。
/// 所有原生回调采用 UnmanagedCallersOnly + 整数句柄查表，避免委托 GC 回收与释放后晚到回调崩溃。
/// </summary>
internal static unsafe partial class LibDataChannelNative
{
    private const string DllName = "datachannel";

    private static readonly Lock InitGate = new();
    private static bool _probeAttempted;
    private static bool _available;
    private static string? _unavailableReason;

    private static int _nextHandleKey;
    private static readonly ConcurrentDictionary<int, NativePeerConnection> PeerRegistry = new();
    private static readonly ConcurrentDictionary<int, NativeDataChannel> ChannelRegistry = new();

    public static string? UnavailableReason => _unavailableReason;

    public static bool TryEnsureLoaded()
    {
        if (_probeAttempted) return _available;
        lock (InitGate)
        {
            if (_probeAttempted) return _available;
            _probeAttempted = true;
            try
            {
                if (NativeLibrary.TryLoad(DllName, typeof(LibDataChannelNative).Assembly, DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.SafeDirectories, out _))
                {
                    rtcInitLogger(2 /* RTC_LOG_ERROR */, null);
                    _available = true;
                    _unavailableReason = null;
                    AppLogger.Info("P2P", "Loaded native datachannel.dll successfully.");
                }
                else
                {
                    _available = false;
                    _unavailableReason = "datachannel.dll 未找到或缺少 MSVC 运行库";
                    AppLogger.Warn("P2P", $"Native {DllName}.dll unavailable; P2P disabled (falling back to LAN + Relay).");
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                _available = false;
                _unavailableReason = ex.Message;
                AppLogger.Warn("P2P", $"Failed to initialize {DllName}.dll: {ex.Message}");
            }
            return _available;
        }
    }

    internal static int RegisterPeer(NativePeerConnection peer)
    {
        var key = Interlocked.Increment(ref _nextHandleKey);
        PeerRegistry[key] = peer;
        return key;
    }

    internal static void UnregisterPeer(int key) => PeerRegistry.TryRemove(key, out _);

    internal static int RegisterChannel(NativeDataChannel dc)
    {
        var key = Interlocked.Increment(ref _nextHandleKey);
        ChannelRegistry[key] = dc;
        return key;
    }

    internal static void UnregisterChannel(int key) => ChannelRegistry.TryRemove(key, out _);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void rtcInitLogger(int level, void* cb);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void rtcSetUserPointer(int id, void* ptr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcCreatePeerConnection(RtcConfigurationNative* config);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcClosePeerConnection(int pc);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcDeletePeerConnection(int pc);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetLocalDescriptionCallback(int pc, delegate* unmanaged[Cdecl]<int, byte*, byte*, void*, void> cb);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetLocalCandidateCallback(int pc, delegate* unmanaged[Cdecl]<int, byte*, byte*, void*, void> cb);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetStateChangeCallback(int pc, delegate* unmanaged[Cdecl]<int, int, void*, void> cb);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetIceStateChangeCallback(int pc, delegate* unmanaged[Cdecl]<int, int, void*, void> cb);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetDataChannelCallback(int pc, delegate* unmanaged[Cdecl]<int, int, void*, void> cb);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetRemoteDescription(int pc, byte* sdp, byte* type);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcAddRemoteCandidate(int pc, byte* cand, byte* mid);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcGetSelectedCandidatePair(int pc, byte* local, int localSize, byte* remote, int remoteSize);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcCreateDataChannel(int pc, byte* label);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcDeleteDataChannel(int dc);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetOpenCallback(int id, delegate* unmanaged[Cdecl]<int, void*, void> cb);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetClosedCallback(int id, delegate* unmanaged[Cdecl]<int, void*, void> cb);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetErrorCallback(int id, delegate* unmanaged[Cdecl]<int, byte*, void*, void> cb);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetMessageCallback(int id, delegate* unmanaged[Cdecl]<int, byte*, int, void*, void> cb);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSendMessage(int id, byte* data, int size);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcClose(int id);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool rtcIsOpen(int id);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcGetBufferedAmount(int id);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetBufferedAmountLowThreshold(int id, int amount);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetBufferedAmountLowCallback(int id, delegate* unmanaged[Cdecl]<int, void*, void> cb);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnLocalDescriptionTrampoline(int pc, byte* sdp, byte* type, void* ptr)
    {
        try
        {
            var key = (int)(nint)ptr;
            if (!PeerRegistry.TryGetValue(key, out var peer)) return;
            var sdpStr = Marshal.PtrToStringUTF8((nint)sdp) ?? string.Empty;
            var typeStr = Marshal.PtrToStringUTF8((nint)type) ?? string.Empty;
            peer.DispatchLocalDescription(sdpStr, typeStr);
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnLocalCandidateTrampoline(int pc, byte* cand, byte* mid, void* ptr)
    {
        try
        {
            var key = (int)(nint)ptr;
            if (!PeerRegistry.TryGetValue(key, out var peer)) return;
            var candStr = Marshal.PtrToStringUTF8((nint)cand) ?? string.Empty;
            var midStr = Marshal.PtrToStringUTF8((nint)mid) ?? string.Empty;
            peer.DispatchLocalCandidate(candStr, midStr);
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnStateChangeTrampoline(int pc, int state, void* ptr)
    {
        try
        {
            var key = (int)(nint)ptr;
            if (!PeerRegistry.TryGetValue(key, out var peer)) return;
            peer.DispatchStateChange((RtcState)state);
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnIceStateChangeTrampoline(int pc, int state, void* ptr)
    {
        try
        {
            var key = (int)(nint)ptr;
            if (!PeerRegistry.TryGetValue(key, out var peer)) return;
            peer.DispatchIceStateChange((RtcIceState)state);
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnDataChannelTrampoline(int pc, int dc, void* ptr)
    {
        try
        {
            var key = (int)(nint)ptr;
            if (!PeerRegistry.TryGetValue(key, out var peer)) return;
            peer.DispatchIncomingDataChannel(dc);
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnChannelOpenTrampoline(int id, void* ptr)
    {
        try
        {
            var key = (int)(nint)ptr;
            if (ChannelRegistry.TryGetValue(key, out var ch))
                ch.DispatchOpen();
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnChannelClosedTrampoline(int id, void* ptr)
    {
        try
        {
            var key = (int)(nint)ptr;
            if (ChannelRegistry.TryGetValue(key, out var ch))
                ch.DispatchClosed();
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnChannelErrorTrampoline(int id, byte* error, void* ptr)
    {
        try
        {
            var key = (int)(nint)ptr;
            if (ChannelRegistry.TryGetValue(key, out var ch))
                ch.DispatchError(Marshal.PtrToStringUTF8((nint)error) ?? "unknown error");
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnChannelMessageTrampoline(int id, byte* message, int size, void* ptr)
    {
        try
        {
            var key = (int)(nint)ptr;
            if (!ChannelRegistry.TryGetValue(key, out var ch)) return;
            if (size > 0 && message != null)
            {
                var copy = new byte[size];
                Marshal.Copy((nint)message, copy, 0, size);
                ch.DispatchBinaryMessage(copy);
            }
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnChannelBufferedAmountLowTrampoline(int id, void* ptr)
    {
        try
        {
            var key = (int)(nint)ptr;
            if (ChannelRegistry.TryGetValue(key, out var ch))
                ch.DispatchBufferedAmountLow();
        }
        catch { }
    }

    internal static byte[] ToNullTerminatedUtf8(string value)
    {
        var byteCount = Encoding.UTF8.GetByteCount(value);
        var buf = new byte[byteCount + 1];
        Encoding.UTF8.GetBytes(value, buf);
        buf[byteCount] = 0;
        return buf;
    }
}

/// <summary>
/// 单个 libdatachannel PeerConnection 的托管生命周期包装（销毁动作禁止在原生回调线程同步调用）。
/// </summary>
internal sealed unsafe class NativePeerConnection : IDisposable
{
    private readonly int _pcHandle;
    private readonly int _registryKey;
    private int _disposed;

    public event Action<string, string>? LocalDescriptionReady;
    public event Action<string, string>? LocalCandidateReady;
    public event Action<RtcState>? StateChanged;
    public event Action<RtcIceState>? IceStateChanged;
    public event Action<NativeDataChannel>? DataChannelReceived;

    public NativePeerConnection(IReadOnlyList<string> iceServers, int maxMessageSize = 64 * 1024)
    {
        var serverPtrs = new List<nint>(iceServers.Count);
        nint serversArrayPtr = 0;
        try
        {
            foreach (var srv in iceServers)
            {
                if (!string.IsNullOrWhiteSpace(srv))
                    serverPtrs.Add(Marshal.StringToCoTaskMemUTF8(srv));
            }

            if (serverPtrs.Count > 0)
            {
                serversArrayPtr = Marshal.AllocHGlobal(serverPtrs.Count * IntPtr.Size);
                for (var i = 0; i < serverPtrs.Count; i++)
                    Marshal.WriteIntPtr(serversArrayPtr, i * IntPtr.Size, serverPtrs[i]);
            }

            var cfg = new RtcConfigurationNative
            {
                IceServers = serversArrayPtr,
                IceServersCount = serverPtrs.Count,
                CertificateType = 0,
                IceTransportPolicy = 0,
                EnableIceTcp = 0,
                EnableIceUdpMux = 0,
                DisableAutoNegotiation = 0,
                ForceMediaTransport = 0,
                PortRangeBegin = 0,
                PortRangeEnd = 0,
                Mtu = 0,
                MaxMessageSize = maxMessageSize,
                DisableFingerprintVerification = 0
            };

            _pcHandle = LibDataChannelNative.rtcCreatePeerConnection(&cfg);
            if (_pcHandle < 0)
                throw new InvalidOperationException($"rtcCreatePeerConnection failed ({_pcHandle}).");
        }
        finally
        {
            if (serversArrayPtr != 0) Marshal.FreeHGlobal(serversArrayPtr);
            foreach (var ptr in serverPtrs) Marshal.FreeCoTaskMem(ptr);
        }

        _registryKey = LibDataChannelNative.RegisterPeer(this);
        LibDataChannelNative.rtcSetUserPointer(_pcHandle, (void*)(nint)_registryKey);
        LibDataChannelNative.rtcSetLocalDescriptionCallback(_pcHandle, &LibDataChannelNative.OnLocalDescriptionTrampoline);
        LibDataChannelNative.rtcSetLocalCandidateCallback(_pcHandle, &LibDataChannelNative.OnLocalCandidateTrampoline);
        LibDataChannelNative.rtcSetStateChangeCallback(_pcHandle, &LibDataChannelNative.OnStateChangeTrampoline);
        LibDataChannelNative.rtcSetIceStateChangeCallback(_pcHandle, &LibDataChannelNative.OnIceStateChangeTrampoline);
        LibDataChannelNative.rtcSetDataChannelCallback(_pcHandle, &LibDataChannelNative.OnDataChannelTrampoline);
    }

    public NativeDataChannel CreateDataChannel(string label, int bufferedAmountLowThreshold)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(NativePeerConnection));

        var labelUtf8 = LibDataChannelNative.ToNullTerminatedUtf8(label);
        int dcHandle;
        fixed (byte* pLabel = labelUtf8)
        {
            dcHandle = LibDataChannelNative.rtcCreateDataChannel(_pcHandle, pLabel);
        }
        if (dcHandle < 0)
            throw new InvalidOperationException($"rtcCreateDataChannel failed ({dcHandle}).");

        return new NativeDataChannel(dcHandle, bufferedAmountLowThreshold);
    }

    public bool SetRemoteDescription(string sdp, string type)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        var sdpUtf8 = LibDataChannelNative.ToNullTerminatedUtf8(sdp);
        var typeUtf8 = LibDataChannelNative.ToNullTerminatedUtf8(type);
        fixed (byte* pSdp = sdpUtf8)
        fixed (byte* pType = typeUtf8)
        {
            return LibDataChannelNative.rtcSetRemoteDescription(_pcHandle, pSdp, pType) >= 0;
        }
    }

    public bool AddRemoteCandidate(string candidate, string mid)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        var candUtf8 = LibDataChannelNative.ToNullTerminatedUtf8(candidate);
        var midUtf8 = LibDataChannelNative.ToNullTerminatedUtf8(mid);
        fixed (byte* pCand = candUtf8)
        fixed (byte* pMid = midUtf8)
        {
            return LibDataChannelNative.rtcAddRemoteCandidate(_pcHandle, pCand, pMid) >= 0;
        }
    }

    public (string Local, string Remote)? TryGetSelectedCandidatePair()
    {
        if (Volatile.Read(ref _disposed) != 0) return null;
        var localBuf = new byte[256];
        var remoteBuf = new byte[256];
        fixed (byte* pLocal = localBuf)
        fixed (byte* pRemote = remoteBuf)
        {
            var res = LibDataChannelNative.rtcGetSelectedCandidatePair(_pcHandle, pLocal, localBuf.Length, pRemote, remoteBuf.Length);
            if (res < 0) return null;
            return (
                Marshal.PtrToStringUTF8((nint)pLocal) ?? string.Empty,
                Marshal.PtrToStringUTF8((nint)pRemote) ?? string.Empty);
        }
    }

    internal void DispatchLocalDescription(string sdp, string type) => LocalDescriptionReady?.Invoke(sdp, type);
    internal void DispatchLocalCandidate(string candidate, string mid) => LocalCandidateReady?.Invoke(candidate, mid);
    internal void DispatchStateChange(RtcState state) => StateChanged?.Invoke(state);
    internal void DispatchIceStateChange(RtcIceState state) => IceStateChanged?.Invoke(state);

    internal void DispatchIncomingDataChannel(int dcHandle)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var channel = new NativeDataChannel(dcHandle, Protocol.Wire.ProtocolConstants.P2pBufferedAmountLowWaterBytes);
        DataChannelReceived?.Invoke(channel);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        LibDataChannelNative.UnregisterPeer(_registryKey);
        try { LibDataChannelNative.rtcClosePeerConnection(_pcHandle); } catch { }
        try { LibDataChannelNative.rtcDeletePeerConnection(_pcHandle); } catch { }
    }
}

/// <summary>
/// 单个 libdatachannel DataChannel 的托管包装（支持异步背压等待与安全销毁）。
/// </summary>
internal sealed unsafe class NativeDataChannel : IDisposable
{
    private readonly int _dcHandle;
    private readonly int _registryKey;
    private int _openFired;
    private int _closedFired;
    private int _disposed;

    public event Action? Opened;
    public event Action? Closed;
    public event Action<string>? ErrorOccurred;
    public event Action<byte[]>? BinaryMessageReceived;
    public event Action? BufferedAmountLow;

    public bool IsOpen => Volatile.Read(ref _disposed) == 0 && LibDataChannelNative.rtcIsOpen(_dcHandle);

    public NativeDataChannel(int dcHandle, int bufferedAmountLowThreshold)
    {
        _dcHandle = dcHandle;
        _registryKey = LibDataChannelNative.RegisterChannel(this);
        LibDataChannelNative.rtcSetUserPointer(_dcHandle, (void*)(nint)_registryKey);
        LibDataChannelNative.rtcSetBufferedAmountLowThreshold(_dcHandle, bufferedAmountLowThreshold);
        LibDataChannelNative.rtcSetOpenCallback(_dcHandle, &LibDataChannelNative.OnChannelOpenTrampoline);
        LibDataChannelNative.rtcSetClosedCallback(_dcHandle, &LibDataChannelNative.OnChannelClosedTrampoline);
        LibDataChannelNative.rtcSetErrorCallback(_dcHandle, &LibDataChannelNative.OnChannelErrorTrampoline);
        LibDataChannelNative.rtcSetMessageCallback(_dcHandle, &LibDataChannelNative.OnChannelMessageTrampoline);
        LibDataChannelNative.rtcSetBufferedAmountLowCallback(_dcHandle, &LibDataChannelNative.OnChannelBufferedAmountLowTrampoline);
    }

    public void CheckInitialOpen()
    {
        if (IsOpen)
            DispatchOpen();
    }

    public int GetBufferedAmount()
    {
        if (Volatile.Read(ref _disposed) != 0) return -1;
        return LibDataChannelNative.rtcGetBufferedAmount(_dcHandle);
    }

    public bool TrySendBinary(ReadOnlySpan<byte> payload)
    {
        if (Volatile.Read(ref _disposed) != 0 || payload.Length == 0) return false;
        fixed (byte* pData = payload)
        {
            return LibDataChannelNative.rtcSendMessage(_dcHandle, pData, payload.Length) >= 0;
        }
    }

    internal void DispatchOpen()
    {
        if (Interlocked.Exchange(ref _openFired, 1) == 0)
            Opened?.Invoke();
    }

    internal void DispatchClosed()
    {
        if (Interlocked.Exchange(ref _closedFired, 1) == 0)
            Closed?.Invoke();
    }

    internal void DispatchError(string error) => ErrorOccurred?.Invoke(error);
    internal void DispatchBinaryMessage(byte[] data) => BinaryMessageReceived?.Invoke(data);
    internal void DispatchBufferedAmountLow() => BufferedAmountLow?.Invoke();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        LibDataChannelNative.UnregisterChannel(_registryKey);
        try { LibDataChannelNative.rtcClose(_dcHandle); } catch { }
        try { LibDataChannelNative.rtcDeleteDataChannel(_dcHandle); } catch { }
        DispatchClosed();
    }
}
