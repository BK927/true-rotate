using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace TrueRotate;

/// <summary>
/// A hidden top-level Win32 window that receives WM_HOTKEY, WM_DISPLAYCHANGE and two
/// registered broadcast-style messages, and forwards them to callbacks:
///   - "TaskbarCreated": Explorer's taskbar came up (sign-in) or restarted, so the tray
///     icon can be (re-)added. Listened for here rather than on the tray icon's own
///     window so it still arrives when no tray icon could be created yet.
///   - <see cref="ShowSettingsMessage"/>: posted by a second launch of the app, which
///     exits right away; the running instance opens Settings instead.
///
/// Deliberately NOT a message-only (HWND_MESSAGE) window: message-only windows don't
/// reliably receive WM_HOTKEY and never receive broadcasts such as TaskbarCreated.
/// </summary>
internal sealed class HotkeyWindow : IDisposable
{
    public const string ClassName           = "TrueRotate_HotkeyWindow";
    public const string ShowSettingsMessage = "TrueRotate.ShowSettings";

    private const uint WM_HOTKEY        = 0x0312;
    private const uint WM_DISPLAYCHANGE = 0x007E;

    private readonly Action<int> _onHotkey;
    private readonly Action      _onDisplayChange;
    private readonly uint        _wmTaskbarCreated;
    private readonly uint        _wmShowSettings;

    // Keep the delegate alive for the lifetime of the window — prevents GC
    private readonly WNDPROC _wndProcDelegate;

    private HWND _hwnd;

    public HWND HWND => _hwnd;

    /// <summary>Explorer's taskbar was (re)created.</summary>
    public event Action? TaskbarCreated;

    /// <summary>Another launch of TrueRotate asked this instance to open Settings.</summary>
    public event Action? ShowSettingsRequested;

    public HotkeyWindow(Action<int> onHotkey, Action onDisplayChange)
    {
        _onHotkey         = onHotkey;
        _onDisplayChange  = onDisplayChange;
        _wndProcDelegate  = WndProc;
        _wmTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        _wmShowSettings   = RegisterWindowMessageW(ShowSettingsMessage);

        CreateHiddenWindow();
    }

    /// <summary>True if a TrueRotate hidden window (any version) exists in this session.</summary>
    public static bool AnyInstanceWindow() => FindWindowW(ClassName, null) != IntPtr.Zero;

    /// <summary>
    /// Called by a second launch: asks the already-running instance (in this session) to
    /// open Settings. Waits up to <paramref name="waitMs"/> for its window, since that
    /// instance may still be starting. Returns false if none was found. Versions before
    /// 1.0.5.0 ignore the request.
    /// </summary>
    public static bool SignalRunningInstance(int waitMs = 3000)
    {
        IntPtr hwnd = FindWindowW(ClassName, null);
        for (int waited = 0; hwnd == IntPtr.Zero && waited < waitMs; waited += 200)
        {
            Thread.Sleep(200);
            hwnd = FindWindowW(ClassName, null);
        }
        if (hwnd == IntPtr.Zero) return false;

        // We were just launched by the user, so we may hand our foreground right to the
        // running instance; otherwise Windows keeps its Settings window in the background.
        if (GetWindowThreadProcessId(hwnd, out uint pid) != 0)
            AllowSetForegroundWindow(pid);
        return PostMessageW(hwnd, RegisterWindowMessageW(ShowSettingsMessage), IntPtr.Zero, IntPtr.Zero);
    }

    private unsafe void CreateHiddenWindow()
    {
        HINSTANCE hInst = PInvoke.GetModuleHandle((PCWSTR)null);

        fixed (char* pClassName = ClassName)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize        = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc   = _wndProcDelegate,
                hInstance     = hInst,
                lpszClassName = pClassName,
            };

            // It's fine if RegisterClassEx fails (class already registered from
            // a prior run in the same process — shouldn't happen, but be safe).
            PInvoke.RegisterClassEx(wc);
        }

        fixed (char* pClassName = ClassName)
        fixed (char* pTitle     = "TrueRotate hotkey sink")
        {
            _hwnd = PInvoke.CreateWindowEx(
                dwExStyle:     WINDOW_EX_STYLE.WS_EX_TOOLWINDOW,  // no taskbar entry
                lpClassName:   pClassName,
                lpWindowName:  pTitle,
                dwStyle:       WINDOW_STYLE.WS_OVERLAPPED,         // no WS_VISIBLE → never shown
                X: 0, Y: 0, nWidth: 0, nHeight: 0,
                hWndParent:    default,
                hMenu:         default,
                hInstance:     hInst,
                lpParam:       null);
        }

        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException(
                $"CreateWindowEx failed: {Marshal.GetLastWin32Error()}");
    }

    private LRESULT WndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        // This runs as a native callback: an exception escaping it would end the process
        // at once, without our handlers or WinUI's seeing it. Log and keep running.
        try
        {
            if (msg == WM_HOTKEY)
            {
                _onHotkey((int)(nuint)wParam);
                return new LRESULT(0);
            }

            if (msg == WM_DISPLAYCHANGE)
                _onDisplayChange();   // then DefWindowProc finishes the system's own handling
            else if (msg == _wmTaskbarCreated && _wmTaskbarCreated != 0)
                TaskbarCreated?.Invoke();
            else if (msg == _wmShowSettings && _wmShowSettings != 0)
            {
                ShowSettingsRequested?.Invoke();
                return new LRESULT(0);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Window message 0x{msg:X4} handler failed", ex);
        }

        return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero)
        {
            PInvoke.DestroyWindow(_hwnd);
            _hwnd = default;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowW(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
