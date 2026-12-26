using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using ClipSync.Windows.Storage;

namespace ClipSync.Windows.SystemIntegration;

/// <summary>
/// Manages global quick-clipboard shortcut registration without touching Windows registry.
/// Supports standard Alt+V (RegisterHotKey) and experimental Win+V interception (WH_KEYBOARD_LL).
/// Disabling immediately unregisters hotkeys / unhooks keyboard hooks so native Win+V restores instantly.
/// </summary>
public sealed class GlobalShortcutHost : IDisposable
{
    private const int HotkeyIdAltV = 0x4353; // "CS"
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModNoRepeat = 0x4000;

    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const uint LlkhfInjected = 0x00000010;

    private const int VkControl = 0x11;
    private const int VkMenu = 0x12; // Alt
    private const int VkShift = 0x10;
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;
    private const int VkV = 0x56;
    private const ushort VkMaskKey = 0xFF; // Unassigned VK to prevent Start Menu opening on Win release

    private const uint InputKeyboard = 1;
    private const uint KeyEventFKeyUp = 0x0002;

    private readonly Dispatcher _dispatcher;
    private readonly LowLevelKeyboardProc _hookProcDelegate;
    private HwndSource? _hotkeyHwndSource;
    private bool _altVRegistered;
    private IntPtr _keyboardHook = IntPtr.Zero;
    private bool _suppressNextVKeyUp;
    private bool _disposed;

    public event Action? Triggered;

    public bool IsActive => _altVRegistered || _keyboardHook != IntPtr.Zero;
    public string ActiveShortcut { get; private set; } = string.Empty;

    public GlobalShortcutHost(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _hookProcDelegate = HookCallback;
    }

    /// <summary>
    /// Applies the requested shortcut setting immediately.
    /// Returns null on success, or a user-facing error message if registration failed.
    /// </summary>
    public string? ApplyConfiguration(bool enabled, string shortcut)
    {
        return _dispatcher.Invoke(() =>
        {
            DeactivateInternal();

            if (_disposed || !enabled)
                return null;

            var normalized = AppSettings.NormalizeQuickPopupShortcut(shortcut);
            if (normalized == AppSettings.QuickPopupShortcutWinV)
            {
                if (InstallWinVHook())
                {
                    ActiveShortcut = normalized;
                    AppLogger.Info("Shortcut", "Experimental Win+V low-level keyboard hook installed.");
                    return null;
                }

                var err = Marshal.GetLastWin32Error();
                AppLogger.Warn("Shortcut", $"Failed to install Win+V keyboard hook (win32={err}).");
                return $"无法启用实验性 Win + V 接管（错误码 {err}），建议切换为 Alt + V";
            }

            if (RegisterAltVHotkey())
            {
                ActiveShortcut = normalized;
                AppLogger.Info("Shortcut", "Global Alt+V hotkey registered.");
                return null;
            }

            var hkErr = Marshal.GetLastWin32Error();
            AppLogger.Warn("Shortcut", $"Failed to register Alt+V hotkey (win32={hkErr}).");
            return "Alt + V 已被其他程序占用，请检查冲突或切换快捷键";
        });
    }

    public void Deactivate()
    {
        if (_disposed) return;
        _dispatcher.Invoke(DeactivateInternal);
    }

    private void DeactivateInternal()
    {
        var wasHooked = _keyboardHook != IntPtr.Zero;
        var wasHotkey = _altVRegistered;

        if (_keyboardHook != IntPtr.Zero)
        {
            _ = UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
        _suppressNextVKeyUp = false;

        if (_hotkeyHwndSource is not null)
        {
            if (_altVRegistered)
            {
                _ = UnregisterHotKey(_hotkeyHwndSource.Handle, HotkeyIdAltV);
                _altVRegistered = false;
            }
            _hotkeyHwndSource.RemoveHook(HotkeyWndProc);
            _hotkeyHwndSource.Dispose();
            _hotkeyHwndSource = null;
        }

        ActiveShortcut = string.Empty;

        if (wasHooked)
            AppLogger.Info("Shortcut", "Experimental Win+V hook uninstalled; native Win+V restored.");
        if (wasHotkey)
            AppLogger.Info("Shortcut", "Global Alt+V hotkey unregistered.");
    }

    private bool RegisterAltVHotkey()
    {
        var parameters = new HwndSourceParameters("ClipSyncQuickShortcutHost")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _hotkeyHwndSource = new HwndSource(parameters);
        _hotkeyHwndSource.AddHook(HotkeyWndProc);

        if (!RegisterHotKey(_hotkeyHwndSource.Handle, HotkeyIdAltV, ModAlt | ModNoRepeat, VkV))
        {
            _hotkeyHwndSource.RemoveHook(HotkeyWndProc);
            _hotkeyHwndSource.Dispose();
            _hotkeyHwndSource = null;
            return false;
        }

        _altVRegistered = true;
        return true;
    }

    private IntPtr HotkeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyIdAltV)
        {
            handled = true;
            _dispatcher.BeginInvoke(DispatcherPriority.Send, () => Triggered?.Invoke());
        }
        return IntPtr.Zero;
    }

    private bool InstallWinVHook()
    {
        using var proc = Process.GetCurrentProcess();
        using var mod = proc.MainModule;
        var hMod = mod is not null ? GetModuleHandle(mod.ModuleName) : IntPtr.Zero;
        _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _hookProcDelegate, hMod, 0);
        return _keyboardHook != IntPtr.Zero;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = wParam.ToInt32();
            var kb = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);

            if ((kb.Flags & LlkhfInjected) == 0)
            {
                var vk = (int)kb.VkCode;

                if ((msg == WmKeyDown || msg == WmSysKeyDown) && vk == VkV)
                {
                    var winDown = IsKeyDown(VkLWin) || IsKeyDown(VkRWin);
                    var otherModsDown = IsKeyDown(VkControl) || IsKeyDown(VkMenu) || IsKeyDown(VkShift);

                    if (winDown && !otherModsDown)
                    {
                        if (!_suppressNextVKeyUp)
                        {
                            _suppressNextVKeyUp = true;
                            SendStartMenuMaskKey();
                            _dispatcher.BeginInvoke(DispatcherPriority.Send, () => Triggered?.Invoke());
                        }
                        return (IntPtr)1; // Swallow V so native Win+V does not trigger
                    }
                }
                else if ((msg == WmKeyUp || msg == WmSysKeyUp) && vk == VkV && _suppressNextVKeyUp)
                {
                    _suppressNextVKeyUp = false;
                    return (IntPtr)1;
                }
            }
        }

        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private static void SendStartMenuMaskKey()
    {
        var inputs = new INPUT[2];
        inputs[0] = CreateKeyInput(VkMaskKey, keyUp: false);
        inputs[1] = CreateKeyInput(VkMaskKey, keyUp: true);
        _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    public static async Task PasteIntoWindowAsync(IntPtr targetHwnd)
    {
        if (targetHwnd != IntPtr.Zero && IsWindow(targetHwnd))
        {
            _ = SetForegroundWindow(targetHwnd);
        }

        // Wait briefly for user to release Alt/Win if they hit Enter rapidly after hotkey
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 200 &&
               (IsKeyDown(VkMenu) || IsKeyDown(VkLWin) || IsKeyDown(VkRWin)))
        {
            await Task.Delay(15).ConfigureAwait(false);
        }

        await Task.Delay(65).ConfigureAwait(false);

        if (targetHwnd != IntPtr.Zero && IsWindow(targetHwnd))
        {
            _ = SetForegroundWindow(targetHwnd);
        }

        var inputs = new INPUT[4];
        inputs[0] = CreateKeyInput(VkControl, keyUp: false);
        inputs[1] = CreateKeyInput(VkV, keyUp: false);
        inputs[2] = CreateKeyInput(VkV, keyUp: true);
        inputs[3] = CreateKeyInput(VkControl, keyUp: true);
        _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    public static IntPtr CaptureForegroundWindow() => GetForegroundWindow();

    public static bool TryGetCaretScreenPoint(IntPtr targetHwnd, out int screenX, out int screenY)
    {
        screenX = 0;
        screenY = 0;
        if (targetHwnd == IntPtr.Zero) return false;

        var threadId = GetWindowThreadProcessId(targetHwnd, out _);
        if (threadId == 0) return false;

        var info = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        if (!GetGUIThreadInfo(threadId, ref info) || info.hwndCaret == IntPtr.Zero)
            return false;

        if (info.rcCaret.Left == 0 && info.rcCaret.Top == 0 && info.rcCaret.Right == 0 && info.rcCaret.Bottom == 0)
            return false;

        var pt = new POINT { X = info.rcCaret.Left, Y = info.rcCaret.Bottom };
        if (!ClientToScreen(info.hwndCaret, ref pt))
            return false;

        screenX = pt.X;
        screenY = pt.Y;
        return true;
    }

    public static void ForceFocusPopup(IntPtr popupHwnd, IntPtr previousForegroundHwnd)
    {
        if (popupHwnd == IntPtr.Zero) return;

        var prevThread = previousForegroundHwnd != IntPtr.Zero
            ? GetWindowThreadProcessId(previousForegroundHwnd, out _)
            : 0u;
        var curThread = GetCurrentThreadId();
        var attached = false;

        try
        {
            if (prevThread != 0 && prevThread != curThread)
                attached = AttachThreadInput(prevThread, curThread, true);

            _ = BringWindowToTop(popupHwnd);
            _ = SetForegroundWindow(popupHwnd);
        }
        finally
        {
            if (attached)
                _ = AttachThreadInput(prevThread, curThread, false);
        }
    }

    private static bool IsKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static INPUT CreateKeyInput(ushort vk, bool keyUp) => new()
    {
        type = InputKeyboard,
        u = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = 0,
                dwFlags = keyUp ? KeyEventFKeyUp : 0,
                time = 0,
                dwExtraInfo = IntPtr.Zero
            }
        }
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_dispatcher.CheckAccess())
                DeactivateInternal();
            else
                _dispatcher.Invoke(DeactivateInternal);
        }
        catch
        {
            // Dispatcher may already be shutting down; ensure native hook is unhooked anyway.
            if (_keyboardHook != IntPtr.Zero)
            {
                _ = UnhookWindowsHookEx(_keyboardHook);
                _keyboardHook = IntPtr.Zero;
            }
        }
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public uint cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);
}
