using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using ClipSync.Windows.Storage;
using Microsoft.Win32;

namespace ClipSync.Windows.SystemIntegration;

/// <summary>
/// Manages global quick-clipboard shortcut registration using official Win32 RegisterHotKey
/// (no low-level keyboard hook).
/// When Win+V takeover is enabled, appends 'V' to
/// HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Advanced\DisabledHotkeys,
/// restarts explorer.exe to release native Win+V, and registers official Win+V hotkey.
/// When disabled, removes 'V' cleanly (deleting the value if empty) and restarts explorer.exe
/// so native Windows Win+V restores immediately.
/// </summary>
public sealed class GlobalShortcutHost : IDisposable
{
    private const string ExplorerAdvancedKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string DisabledHotkeysValueName = "DisabledHotkeys";

    private const int HotkeyIdQuickPopup = 0x4353; // "CS"
    private const int WmHotkey = 0x0312;

    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;

    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12; // Alt
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;
    private const int VkV = 0x56;

    private const uint InputKeyboard = 1;
    private const uint KeyEventFKeyUp = 0x0002;

    private readonly Dispatcher _dispatcher;
    private readonly SemaphoreSlim _applyGate = new(1, 1);
    private HwndSource? _hotkeyHwndSource;
    private bool _hotkeyRegistered;
    private bool _disposed;

    public event Action? Triggered;

    public string ActiveShortcutLabel { get; private set; } = "Alt + V";

    public GlobalShortcutHost(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public sealed record ShortcutApplyResult(
        bool Success,
        bool ExplorerRestarted,
        string ActiveLabel,
        string? ErrorMessage);

    /// <summary>
    /// Applies Win+V takeover or alternative shortcut configuration via official RegisterHotKey.
    /// </summary>
    public async Task<ShortcutApplyResult> ApplyConfigurationAsync(
        bool takeOverWinV,
        string alternateShortcut,
        bool allowExplorerRestart,
        Action? onExplorerRestarted = null)
    {
        await _applyGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return new ShortcutApplyResult(false, false, string.Empty, "热键服务已关闭");

            await _dispatcher.InvokeAsync(UnregisterCurrentHotkeyInternal);

            var normalizedAlt = AppSettings.NormalizeAlternateShortcut(alternateShortcut);
            var explorerRestarted = false;

            if (takeOverWinV)
            {
                var regChanged = SetWinVDisabledInRegistry(disableWinV: true);
                if (regChanged && allowExplorerRestart)
                {
                    await RestartExplorerAsync().ConfigureAwait(false);
                    explorerRestarted = true;
                    onExplorerRestarted?.Invoke();
                }

                // Wait/retry briefly after Explorer restarts so Win+V registration succeeds reliably
                var maxAttempts = explorerRestarted ? 20 : 2;
                var registered = false;
                for (var attempt = 0; attempt < maxAttempts; attempt++)
                {
                    registered = await _dispatcher.InvokeAsync(() => RegisterHotkeyInternal(ModWin | ModNoRepeat, VkV));
                    if (registered) break;
                    await Task.Delay(200).ConfigureAwait(false);
                }

                // If 'V' was already in registry before Explorer reloaded it, restart Explorer once and retry
                if (!registered && !explorerRestarted && allowExplorerRestart)
                {
                    await RestartExplorerAsync().ConfigureAwait(false);
                    explorerRestarted = true;
                    onExplorerRestarted?.Invoke();

                    for (var attempt = 0; attempt < 20; attempt++)
                    {
                        registered = await _dispatcher.InvokeAsync(() => RegisterHotkeyInternal(ModWin | ModNoRepeat, VkV));
                        if (registered) break;
                        await Task.Delay(200).ConfigureAwait(false);
                    }
                }

                if (registered)
                {
                    ActiveShortcutLabel = "Win + V";
                    AppLogger.Info("Shortcut", $"Registered official Win+V hotkey (explorerRestarted={explorerRestarted}).");
                    return new ShortcutApplyResult(true, explorerRestarted, "Win + V", null);
                }

                AppLogger.Warn("Shortcut", "Failed to register Win+V hotkey; falling back to alternate shortcut.");
                var fallbackOk = await RegisterAlternateHotkeyAsync(normalizedAlt).ConfigureAwait(false);
                var fallbackLabel = AppSettings.FormatActiveShortcutLabel(false, normalizedAlt);
                if (fallbackOk)
                    ActiveShortcutLabel = fallbackLabel;

                return new ShortcutApplyResult(
                    false,
                    explorerRestarted,
                    ActiveShortcutLabel,
                    fallbackOk
                        ? $"接管 Win + V 失败（可能被系统策略或其他程序占用），已临时回退至 {fallbackLabel}"
                        : "接管 Win + V 失败，请关闭开关并选择其他快捷键");
            }

            // Takeover disabled: remove 'V' from DisabledHotkeys and restore native Win+V
            var restoredReg = SetWinVDisabledInRegistry(disableWinV: false);
            if (restoredReg && allowExplorerRestart)
            {
                await RestartExplorerAsync().ConfigureAwait(false);
                explorerRestarted = true;
                onExplorerRestarted?.Invoke();
            }

            var altRegistered = await RegisterAlternateHotkeyAsync(normalizedAlt).ConfigureAwait(false);
            var altLabel = AppSettings.FormatActiveShortcutLabel(false, normalizedAlt);
            if (altRegistered)
            {
                ActiveShortcutLabel = altLabel;
                AppLogger.Info("Shortcut", $"Registered alternate hotkey {altLabel} (winVRestored={restoredReg}, explorerRestarted={explorerRestarted}).");
                return new ShortcutApplyResult(true, explorerRestarted, altLabel, null);
            }

            AppLogger.Warn("Shortcut", $"Failed to register alternate hotkey {altLabel}.");
            return new ShortcutApplyResult(
                false,
                explorerRestarted,
                altLabel,
                $"{altLabel} 已被其他程序占用，请在设置中切换其他快捷键");
        }
        finally
        {
            _applyGate.Release();
        }
    }

    private Task<bool> RegisterAlternateHotkeyAsync(string normalizedAlt)
    {
        var modifiers = normalizedAlt switch
        {
            AppSettings.ShortcutCtrlAltV => ModControl | ModAlt | ModNoRepeat,
            AppSettings.ShortcutCtrlShiftV => ModControl | ModShift | ModNoRepeat,
            _ => ModAlt | ModNoRepeat
        };
        return _dispatcher.InvokeAsync(() => RegisterHotkeyInternal(modifiers, VkV)).Task;
    }

    private bool RegisterHotkeyInternal(uint modifiers, uint vk)
    {
        UnregisterCurrentHotkeyInternal();

        var parameters = new HwndSourceParameters("ClipSyncQuickShortcutHost")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _hotkeyHwndSource = new HwndSource(parameters);
        _hotkeyHwndSource.AddHook(HotkeyWndProc);

        if (!RegisterHotKey(_hotkeyHwndSource.Handle, HotkeyIdQuickPopup, modifiers, vk))
        {
            _hotkeyHwndSource.RemoveHook(HotkeyWndProc);
            _hotkeyHwndSource.Dispose();
            _hotkeyHwndSource = null;
            return false;
        }

        _hotkeyRegistered = true;
        return true;
    }

    private void UnregisterCurrentHotkeyInternal()
    {
        if (_hotkeyHwndSource is null) return;
        if (_hotkeyRegistered)
        {
            _ = UnregisterHotKey(_hotkeyHwndSource.Handle, HotkeyIdQuickPopup);
            _hotkeyRegistered = false;
        }
        _hotkeyHwndSource.RemoveHook(HotkeyWndProc);
        _hotkeyHwndSource.Dispose();
        _hotkeyHwndSource = null;
    }

    private IntPtr HotkeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyIdQuickPopup)
        {
            handled = true;
            _ = AllowSetForegroundWindow((uint)Environment.ProcessId);
            _dispatcher.BeginInvoke(DispatcherPriority.Send, () => Triggered?.Invoke());
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// Computes the updated DisabledHotkeys registry string without losing any other disabled letters.
    /// Returns null when the registry value should be deleted cleanly.
    /// </summary>
    public static string? ComputeDisabledHotkeysValue(string? existing, bool disableWinV)
    {
        var raw = existing ?? string.Empty;
        var filtered = new string(raw.Where(c => !char.IsWhiteSpace(c) && char.ToUpperInvariant(c) != 'V').ToArray());
        if (disableWinV)
            return filtered + "V";
        return filtered.Length == 0 ? null : filtered;
    }

    public static bool IsWinVDisabledInRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ExplorerAdvancedKeyPath, writable: false);
            var existing = key?.GetValue(DisabledHotkeysValueName) as string;
            return !string.IsNullOrEmpty(existing) && existing.Contains('V', StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 卸载前清理可能写入的 Win + V 禁用项，避免卸载后系统原生剪贴板历史快捷键永久失效。
    /// </summary>
    internal static bool RestoreSystemWinVOnUninstall() => SetWinVDisabledInRegistry(disableWinV: false);

    private static bool SetWinVDisabledInRegistry(bool disableWinV)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(ExplorerAdvancedKeyPath, writable: true);
            if (key is null) return false;

            var current = key.GetValue(DisabledHotkeysValueName) as string;
            var next = ComputeDisabledHotkeysValue(current, disableWinV);

            if (string.Equals(current, next, StringComparison.Ordinal))
                return false;

            if (next is null)
                key.DeleteValue(DisabledHotkeysValueName, throwOnMissingValue: false);
            else
                key.SetValue(DisabledHotkeysValueName, next, RegistryValueKind.String);

            AppLogger.Info("Shortcut", $"Updated DisabledHotkeys registry: '{current ?? "(none)"}' -> '{next ?? "(deleted)"}'");
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("Shortcut", "Failed to update DisabledHotkeys registry", ex);
            return false;
        }
    }

    private static async Task RestartExplorerAsync()
    {
        try
        {
            var currentSessionId = Process.GetCurrentProcess().SessionId;
            var explorers = Process.GetProcessesByName("explorer")
                .Where(p =>
                {
                    try { return p.SessionId == currentSessionId; }
                    catch { return false; }
                })
                .ToList();

            foreach (var proc in explorers)
            {
                try
                {
                    proc.Kill(entireProcessTree: false);
                }
                catch
                {
                    // Ignore already-exited explorer processes.
                }
            }

            foreach (var proc in explorers)
            {
                try { proc.WaitForExit(3000); } catch { }
                proc.Dispose();
            }

            // Wait briefly to see if Windows Shell auto-restarts explorer.exe
            await Task.Delay(500).ConfigureAwait(false);

            var hasExplorer = Process.GetProcessesByName("explorer").Any(p =>
            {
                try { return p.SessionId == currentSessionId && !p.HasExited; }
                catch { return false; }
                finally { p.Dispose(); }
            });

            if (!hasExplorer)
            {
                var explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                Process.Start(new ProcessStartInfo(explorerPath) { UseShellExecute = false });
            }

            // Wait for taskbar window to reappear so tray icon & hotkeys settle cleanly
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 4500)
            {
                if (FindWindow("Shell_TrayWnd", null) != IntPtr.Zero)
                    break;
                await Task.Delay(150).ConfigureAwait(false);
            }

            await Task.Delay(350).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Shortcut", $"Restart explorer encountered error: {ex.Message}", ex);
        }
    }

    public static async Task PasteIntoWindowAsync(IntPtr targetHwnd)
    {
        if (targetHwnd != IntPtr.Zero && IsWindow(targetHwnd))
            _ = SetForegroundWindow(targetHwnd);

        // Wait briefly for user to release hotkey modifiers if they pressed Enter rapidly
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 220 &&
               (IsKeyDown(VkMenu) || IsKeyDown(VkLWin) || IsKeyDown(VkRWin) || IsKeyDown(VkControl) || IsKeyDown(VkShift)))
        {
            await Task.Delay(15).ConfigureAwait(false);
        }

        await Task.Delay(65).ConfigureAwait(false);

        if (targetHwnd != IntPtr.Zero && IsWindow(targetHwnd))
            _ = SetForegroundWindow(targetHwnd);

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

        var currentFg = GetForegroundWindow();
        var fgThread = currentFg != IntPtr.Zero
            ? GetWindowThreadProcessId(currentFg, out _)
            : 0u;
        var prevThread = previousForegroundHwnd != IntPtr.Zero
            ? GetWindowThreadProcessId(previousForegroundHwnd, out _)
            : 0u;
        var curThread = GetCurrentThreadId();
        var attachedFg = false;
        var attachedPrev = false;

        try
        {
            if (fgThread != 0 && fgThread != curThread)
                attachedFg = AttachThreadInput(fgThread, curThread, true);
            if (prevThread != 0 && prevThread != curThread && prevThread != fgThread)
                attachedPrev = AttachThreadInput(prevThread, curThread, true);

            _ = BringWindowToTop(popupHwnd);
            _ = SetForegroundWindow(popupHwnd);
        }
        finally
        {
            if (attachedPrev)
                _ = AttachThreadInput(prevThread, curThread, false);
            if (attachedFg)
                _ = AttachThreadInput(fgThread, curThread, false);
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
                UnregisterCurrentHotkeyInternal();
            else
                _dispatcher.Invoke(UnregisterCurrentHotkeyInternal);
        }
        catch
        {
            // Ignore shutdown dispatcher errors.
        }
        _applyGate.Dispose();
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

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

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
