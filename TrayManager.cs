using H.NotifyIcon.Core;
using Microsoft.UI.Dispatching;
using Windows.Win32;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace TrueRotate;

/// <summary>
/// Owns the system-tray icon, context menu, and hotkey registration.
/// Uses H.NotifyIcon.Core.TrayIcon for the taskbar icon and notifications.
/// The context menu is a raw Win32 TrackPopupMenu built on right-click.
/// </summary>
internal sealed class TrayManager : IDisposable
{
    // Hotkey IDs (arbitrary ints, must be unique per process)
    private const int HkUp    = 1;  // → 0°
    private const int HkRight = 2;  // → 90°
    private const int HkDown  = 3;  // → 180°
    private const int HkLeft  = 4;  // → 270°
    private const int HkCycle = 5;  // → next orientation (cycle 0→90→180→270)

    private const string IconName = "TrueRotate";
    private const int    IconRetryIntervalSec = 5;
    private const int    IconRetryCount       = 24;   // ~2 minutes, then tell the user once

    private TrayIcon?                    _icon;       // null while Windows hasn't accepted one
    private readonly System.Drawing.Icon? _iconImage;
    private readonly nint                _iconHandle;
    private readonly DispatcherQueueTimer _iconRetry;
    private int                          _iconRetriesLeft;
    private readonly HotkeyWindow     _hotkeyWindow;
    private readonly OrientationStore _store;
    private readonly Action           _openSettings;
    private readonly Action           _exitApp;

    // Runtime map of per-monitor hotkey ids → (monitor DevicePath, degrees).
    private readonly Dictionary<int, (string devicePath, uint degrees)> _perMonitorHotkeys = new();

    public OrientationStore Store => _store;

    public TrayManager(
        OrientationStore store,
        HotkeyWindow     hotkeyWindow,
        Action           openSettings,
        Action           exitApp)
    {
        _store        = store;
        _hotkeyWindow = hotkeyWindow;
        _openSettings = openSettings;
        _exitApp      = exitApp;

        _iconImage  = LoadAppIcon();
        _iconHandle = _iconImage?.Handle ?? CreateFallbackIconHandle();

        _iconRetry = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
        _iconRetry.Interval = TimeSpan.FromSeconds(IconRetryIntervalSec);
        _iconRetry.Tick += (_, _) => RetryIcon();

        // The core TrayIcon (unlike the WinUI TaskbarIcon wrapper) does not re-add
        // itself when Explorer restarts; without this the icon vanishes and Settings
        // becomes unreachable while hotkeys keep working. Also fires at sign-in once
        // the taskbar is up, which covers starting before it.
        _hotkeyWindow.TaskbarCreated += OnTaskbarCreated;

        if (!TryAddIcon("startup"))
            StartIconRetry();   // never fatal: rotation, hotkeys and auto-reapply don't need the icon
    }

    private void StartIconRetry()
    {
        _iconRetriesLeft = IconRetryCount;
        _iconRetry.Start();
    }

    // ── Tray icon ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Adds the tray icon; returns false (caller retries) instead of throwing.
    /// TrayIcon.Create() throws when Shell_NotifyIcon fails, and up to 1.0.4.0 that ended
    /// the app at startup (a XAML 0xc000027b crash, "Uncategorized" in Partner Center).
    /// Seen for real when the taskbar isn't there yet, e.g. a start at sign-in.
    /// The icon normally uses a GUID derived from the app name, so Windows keeps the
    /// user's "show on taskbar" choice across updates. Windows documents that such a GUID
    /// is bound to the first exe path that used it and refused from other paths unless
    /// both files carry the same Authenticode signature; ours isn't signed and every Store
    /// update moves it. Windows 11 24H2 didn't enforce that in our tests, older Windows
    /// may: if the taskbar is up and the app GUID is still refused, fall back to a GUID
    /// derived from this exe's path.
    /// </summary>
    private bool TryAddIcon(string reason)
    {
        if (_icon is { IsCreated: true }) return true;
        bool taskbarUp = FindWindowW("Shell_TrayWnd", null) != IntPtr.Zero;

        var candidates = new (string label, Func<TrayIcon> create)[]
        {
            ("app GUID",  () => new TrayIcon(IconName)),
            ("path GUID", () => new TrayIcon(TrayIcon.CreateUniqueGuidFromString($"{IconName}|{Environment.ProcessPath}"))),
        };

        foreach (var (label, create) in candidates)
        {
            TrayIcon? icon = null;
            try
            {
                icon = create();
                icon.UpdateToolTip(IconName);
                icon.UpdateIcon(_iconHandle);
                icon.Create();
                icon.MessageWindow.MouseEventReceived += OnMouseEvent;

                _icon?.Dispose();
                _icon = icon;
                Log.Info($"Tray icon added ({label}, {reason})");
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn($"Tray icon refused ({label}, {reason}, taskbar {(taskbarUp ? "up" : "missing")}): {ex.Message}");
                try { icon?.Dispose(); } catch { /* best-effort */ }
                // No taskbar: any GUID would fail now, and the app GUID will work once it's
                // up. Don't trade away the user's tray settings for nothing.
                if (!taskbarUp) return false;
            }
        }
        return false;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string lpClassName, string? lpWindowName);

    private void RetryIcon()
    {
        if (TryAddIcon("retry")) { _iconRetry.Stop(); return; }
        if (--_iconRetriesLeft > 0) return;

        _iconRetry.Stop();
        Log.Error("No tray icon after retries; running on hotkeys only");
        // The taskbar may still come up later (TaskbarCreated); meanwhile say how to reach Settings.
        if (_trayMissingShown) return;   // once per run, however often the retries restart
        _trayMissingShown = true;
        Support.ShowMessage(L.Get("TrayMissingText"), error: false);
    }

    private bool _trayMissingShown;

    private void OnTaskbarCreated()
    {
        try
        {
            if (_icon is not null)
            {
                _ = _icon.TryRemove();
                _icon.Create();
                Log.Info("Taskbar recreated; tray icon re-added");
                return;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Re-adding tray icon after taskbar restart failed: {ex.Message}");
            try { _icon?.Dispose(); } catch { /* best-effort */ }
            _icon = null;
        }

        if (TryAddIcon("taskbar created")) _iconRetry.Stop();
        else StartIconRetry();   // e.g. the shell isn't ready yet right after the broadcast
    }

    /// <summary>Loads the embedded app icon (app_icon.ico); kept alive for the tray's lifetime.</summary>
    private static System.Drawing.Icon? LoadAppIcon()
    {
        try
        {
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream("app_icon.ico");
            return stream is null ? null : new System.Drawing.Icon(stream, new System.Drawing.Size(32, 32));
        }
        catch { return null; }
    }

    /// <summary>Fallback tray icon drawn at runtime if the embedded icon can't be loaded.</summary>
    private static nint CreateFallbackIconHandle()
    {
        using var bmp = new System.Drawing.Bitmap(16, 16);
        using var g   = System.Drawing.Graphics.FromImage(bmp);
        g.Clear(System.Drawing.Color.Transparent);
        g.FillEllipse(System.Drawing.Brushes.SteelBlue, 1, 1, 14, 14);

        using var pen = new System.Drawing.Pen(System.Drawing.Color.White, 1.5f);
        g.DrawArc(pen, 3, 3, 10, 10, -30, 260);
        g.DrawLine(pen, 12, 3, 12, 7);
        g.DrawLine(pen, 9,  3, 12, 3);

        return bmp.GetHicon();
    }

    // ── Mouse events ──────────────────────────────────────────────────────────

    private void OnMouseEvent(object? sender, MessageWindow.MouseEventReceivedEventArgs e)
    {
        // Raised from the tray icon's native window procedure: an exception escaping it
        // would end the process at once, without our handlers or WinUI's seeing it.
        try
        {
            switch (e.MouseEvent)
            {
                case MouseEvent.IconRightMouseUp:
                    OpenContextMenu();
                    break;
                case MouseEvent.IconLeftDoubleClick:
                    _openSettings();
                    break;
                case MouseEvent.BalloonToolTipClicked:
                    var onClick = _balloonClick;
                    _balloonClick = null;
                    onClick?.Invoke();
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Tray {e.MouseEvent} handler failed", ex);
        }
    }

    // ── Context menu ──────────────────────────────────────────────────────────

    private unsafe void OpenContextMenu()
    {
        var menu = PInvoke.CreatePopupMenu();
        if (menu.IsNull) return;

        List<MonitorInfo> monitors;
        var subMenuHandles = new List<nint>();

        try
        {
            monitors = DisplayService.EnumerateMonitors();
        }
        catch (Exception ex)
        {
            Log.Error("Tray menu: monitor enumeration failed", ex);
            AppendMenuItem(menu, 9999, L.Fmt("MenuError", ex.Message), enabled: false);
            AppendMenuSeparator(menu);
            AppendMenuItem(menu, MenuId.Exit, L.Get("MenuExit"));
            TrackAndDispatch(menu, subMenuHandles, monitors: null);
            return;
        }

        // Per-monitor submenus
        for (int i = 0; i < monitors.Count; i++)
        {
            var mon = monitors[i];
            var sub = PInvoke.CreatePopupMenu();
            subMenuHandles.Add((nint)sub.Value);

            AppendCheckMenuItem(sub, MenuId.Rot0(i),   "0°",   mon.Rotation == 0);
            AppendCheckMenuItem(sub, MenuId.Rot90(i),  "90°",  mon.Rotation == 90);
            AppendCheckMenuItem(sub, MenuId.Rot180(i), "180°", mon.Rotation == 180);
            AppendCheckMenuItem(sub, MenuId.Rot270(i), "270°", mon.Rotation == 270);

            AppendSubMenu(menu, sub, mon.FriendlyName);
        }

        AppendMenuSeparator(menu);
        AppendMenuItem(menu, MenuId.Settings, L.Get("MenuSettings"));
        AppendMenuSeparator(menu);
        AppendCheckMenuItem(menu, MenuId.AutoReapply, L.Get("MenuAutoReapply"), _store.AutoReapply);
        AppendMenuSeparator(menu);
        AppendMenuItem(menu, MenuId.Exit, L.Get("MenuExit"));

        int cmd = TrackAndDispatch(menu, subMenuHandles, monitors);

        if (cmd <= 0) return;

        if (cmd == MenuId.Settings) { _openSettings(); return; }
        if (cmd == MenuId.AutoReapply) { _store.AutoReapply = !_store.AutoReapply; return; }
        if (cmd == MenuId.Exit) { _exitApp(); return; }

        for (int i = 0; i < monitors.Count; i++)
        {
            uint? deg = null;
            if      (cmd == MenuId.Rot0(i))   deg = 0;
            else if (cmd == MenuId.Rot90(i))  deg = 90;
            else if (cmd == MenuId.Rot180(i)) deg = 180;
            else if (cmd == MenuId.Rot270(i)) deg = 270;

            if (deg.HasValue) { ApplyRotation(monitors[i], deg.Value); break; }
        }
    }

    // ── Win32 menu helpers ────────────────────────────────────────────────────

    private static unsafe void AppendMenuItem(
        Windows.Win32.UI.WindowsAndMessaging.HMENU menu,
        int id, string text, bool enabled = true)
    {
        uint flags = 0x00000000u; // MF_STRING
        if (!enabled) flags |= 0x00000001u; // MF_GRAYED
        fixed (char* p = text)
            PInvoke.AppendMenu(menu, (Windows.Win32.UI.WindowsAndMessaging.MENU_ITEM_FLAGS)flags, (nuint)id, p);
    }

    private static unsafe void AppendCheckMenuItem(
        Windows.Win32.UI.WindowsAndMessaging.HMENU menu,
        int id, string text, bool isChecked)
    {
        uint flags = 0x00000000u; // MF_STRING
        if (isChecked) flags |= 0x00000008u; // MF_CHECKED
        fixed (char* p = text)
            PInvoke.AppendMenu(menu, (Windows.Win32.UI.WindowsAndMessaging.MENU_ITEM_FLAGS)flags, (nuint)id, p);
    }

    private static unsafe void AppendSubMenu(
        Windows.Win32.UI.WindowsAndMessaging.HMENU menu,
        Windows.Win32.UI.WindowsAndMessaging.HMENU sub,
        string text)
    {
        uint flags = 0x00000010u; // MF_POPUP
        fixed (char* p = text)
            PInvoke.AppendMenu(menu, (Windows.Win32.UI.WindowsAndMessaging.MENU_ITEM_FLAGS)flags, (nuint)sub.Value, p);
    }

    private static void AppendMenuSeparator(Windows.Win32.UI.WindowsAndMessaging.HMENU menu)
        => PInvoke.AppendMenu(menu, Windows.Win32.UI.WindowsAndMessaging.MENU_ITEM_FLAGS.MF_SEPARATOR, 0, null);

    private unsafe int TrackAndDispatch(
        Windows.Win32.UI.WindowsAndMessaging.HMENU menu,
        List<nint> subMenuHandles,
        List<MonitorInfo>? monitors)
    {
        PInvoke.GetCursorPos(out System.Drawing.Point pt);
        PInvoke.SetForegroundWindow(_hotkeyWindow.HWND);

        int cmd = PInvoke.TrackPopupMenu(
            menu,
            Windows.Win32.UI.WindowsAndMessaging.TRACK_POPUP_MENU_FLAGS.TPM_RETURNCMD
            | Windows.Win32.UI.WindowsAndMessaging.TRACK_POPUP_MENU_FLAGS.TPM_RIGHTBUTTON
            | Windows.Win32.UI.WindowsAndMessaging.TRACK_POPUP_MENU_FLAGS.TPM_BOTTOMALIGN,
            pt.X, pt.Y, 0,
            _hotkeyWindow.HWND,
            null);

        foreach (var h in subMenuHandles)
            PInvoke.DestroyMenu(new Windows.Win32.UI.WindowsAndMessaging.HMENU(h));
        PInvoke.DestroyMenu(menu);

        return cmd;
    }

    // ── Rotation ──────────────────────────────────────────────────────────────

    private void ApplyRotation(MonitorInfo mon, uint degrees)
    {
        try
        {
            DisplayService.SetRotation(mon, degrees);
            _store.SetDesired(mon.DevicePath, degrees);
        }
        catch (Exception ex)
        {
            ShowBalloon(L.Get("BalloonRotateFailedTitle"), ex.Message);
        }
    }

    // ── Hotkeys ───────────────────────────────────────────────────────────────

    public void RegisterHotkeys()
    {
        var hk = _store.HotkeyBindings;
        var registrations = new (int id, HotkeyBinding binding)[]
        {
            (HkUp,    hk.Rotate0),
            (HkRight, hk.Rotate90),
            (HkDown,  hk.Rotate180),
            (HkLeft,  hk.Rotate270),
        };

        var failed = new List<string>();
        foreach (var (id, binding) in registrations)
        {
            uint vk = binding.ToVirtualKey();
            if (vk == 0 || !PInvoke.RegisterHotKey(_hotkeyWindow.HWND, id, binding.ToHotKeyModifiers(), vk))
                failed.Add(binding.DisplayText);
        }

        // Optional cycle hotkey.
        var cycle = _store.CycleHotkey;
        uint cycleVk = cycle.ToVirtualKey();
        if (cycleVk != 0 &&
            !PInvoke.RegisterHotKey(_hotkeyWindow.HWND, HkCycle, cycle.ToHotKeyModifiers(), cycleVk))
            failed.Add(cycle.DisplayText);

        // Per-monitor hotkeys: optional sets bound to a specific monitor by DevicePath.
        _perMonitorHotkeys.Clear();
        int nextId = PerMonitorIdBase;
        foreach (var (devicePath, set) in _store.MonitorHotkeys)
        {
            foreach (var (binding, deg) in EnumerateSet(set))
            {
                uint vk = binding.ToVirtualKey();
                if (vk == 0) continue;   // unset → not bound
                int id = nextId++;
                if (PInvoke.RegisterHotKey(_hotkeyWindow.HWND, id, binding.ToHotKeyModifiers(), vk))
                    _perMonitorHotkeys[id] = (devicePath, deg);
                else
                    failed.Add(binding.DisplayText);
            }
        }

        Log.Info($"Hotkeys registered ({_perMonitorHotkeys.Count} per-monitor); failed: {(failed.Count > 0 ? string.Join(", ", failed) : "none")}");
        if (failed.Count > 0)
            ShowBalloon(
                L.Get("BalloonHotkeyConflictTitle"),
                L.Fmt("BalloonHotkeyConflictText", string.Join(", ", failed)).Replace("\\n", "\n"));
    }

    private const int PerMonitorIdBase = 100;

    private static IEnumerable<(HotkeyBinding binding, uint degrees)> EnumerateSet(HotkeyBindings set)
    {
        yield return (set.Rotate0,   0);
        yield return (set.Rotate90,  90);
        yield return (set.Rotate180, 180);
        yield return (set.Rotate270, 270);
    }

    public void UnregisterHotkeys()
    {
        PInvoke.UnregisterHotKey(_hotkeyWindow.HWND, HkUp);
        PInvoke.UnregisterHotKey(_hotkeyWindow.HWND, HkRight);
        PInvoke.UnregisterHotKey(_hotkeyWindow.HWND, HkDown);
        PInvoke.UnregisterHotKey(_hotkeyWindow.HWND, HkLeft);
        PInvoke.UnregisterHotKey(_hotkeyWindow.HWND, HkCycle);

        foreach (int id in _perMonitorHotkeys.Keys)
            PInvoke.UnregisterHotKey(_hotkeyWindow.HWND, id);
        _perMonitorHotkeys.Clear();
    }

    public void ReregisterHotkeys()
    {
        UnregisterHotkeys();
        RegisterHotkeys();
    }

    public void HandleHotkey(int id)
    {
        // Per-monitor hotkey → rotate that specific monitor (by DevicePath), if connected.
        if (_perMonitorHotkeys.TryGetValue(id, out var pm))
        {
            try
            {
                var target = DisplayService.EnumerateMonitors()
                    .FirstOrDefault(m => string.Equals(m.DevicePath, pm.devicePath, StringComparison.OrdinalIgnoreCase));
                if (target is not null) ApplyAndPersist(target, pm.degrees);
                else Log.Info($"Per-monitor hotkey {id}: monitor not connected; ignored");
            }
            catch (Exception ex)
            {
                Log.Error($"Per-monitor hotkey {id} failed", ex);
                ShowBalloon(L.Get("BalloonHotkeyRotateFailedTitle"), ex.Message);
            }
            return;
        }

        bool isCycle = id == HkCycle;
        uint degrees = id switch
        {
            HkUp    => 0,
            HkRight => 90,
            HkDown  => 180,
            HkLeft  => 270,
            _       => uint.MaxValue,
        };
        if (!isCycle && degrees == uint.MaxValue) return;

        try
        {
            var monitors = DisplayService.EnumerateMonitors();
            if (monitors.Count == 0) return;

            foreach (var t in ResolveTargets(monitors))
                ApplyAndPersist(t, isCycle ? NextRotation(t.Rotation) : degrees);
        }
        catch (Exception ex)
        {
            Log.Error($"Hotkey {id} failed", ex);
            ShowBalloon(L.Get("BalloonHotkeyRotateFailedTitle"), ex.Message);
        }
    }

    /// <summary>Monitors a global hotkey acts on, per the "Rotate target" setting.</summary>
    private List<MonitorInfo> ResolveTargets(List<MonitorInfo> monitors)
    {
        switch (_store.HotkeyTarget)
        {
            case "primary":
            {
                var pt = new System.Drawing.Point(0, 0);
                var hMon = PInvoke.MonitorFromPoint(pt,
                    Windows.Win32.Graphics.Gdi.MONITOR_FROM_FLAGS.MONITOR_DEFAULTTOPRIMARY);
                return [FindMonitorByHandle(monitors, hMon) ?? monitors[0]];
            }
            case "all":
                return monitors;
            default: // "cursor"
                return [DisplayService.GetMonitorUnderCursor(monitors) ?? monitors[0]];
        }
    }

    private static uint NextRotation(uint deg) => deg switch
    {
        0   => 90,
        90  => 180,
        180 => 270,
        _   => 0,
    };

    private static unsafe MonitorInfo? FindMonitorByHandle(
        List<MonitorInfo> monitors,
        Windows.Win32.Graphics.Gdi.HMONITOR hMon)
    {
        if (hMon == IntPtr.Zero) return null;
        var mi = new Windows.Win32.Graphics.Gdi.MONITORINFOEXW();
        mi.monitorInfo.cbSize = (uint)sizeof(Windows.Win32.Graphics.Gdi.MONITORINFOEXW);
        if (!PInvoke.GetMonitorInfo(hMon, ref mi.monitorInfo)) return null;
        string szDevice = mi.szDevice.ToString();
        return monitors.FirstOrDefault(m =>
            string.Equals(m.GdiDeviceName, szDevice, StringComparison.OrdinalIgnoreCase));
    }

    private void ApplyAndPersist(MonitorInfo mon, uint degrees)
    {
        DisplayService.SetRotation(mon, degrees);
        _store.SetDesired(mon.DevicePath, degrees);
    }

    // ── Notifications ─────────────────────────────────────────────────────────

    // Action for a click on the most recent balloon; replaced by every new balloon.
    private Action? _balloonClick;

    public void ShowBalloon(string title, string text, Action? onClick = null)
    {
        _balloonClick = onClick;
        if (_icon is null) { Log.Info($"No tray icon for balloon: {title}"); return; }
        try { _icon.ShowNotification(title, text); }
        catch { /* best-effort */ }
    }

    // ── Dispose ───────────────────────────────────────────────────────────────

    public void Dispose()
    {
        _iconRetry.Stop();
        UnregisterHotkeys();
        _icon?.Dispose();
        _iconImage?.Dispose();
    }

    // ── Menu IDs ──────────────────────────────────────────────────────────────

    private static class MenuId
    {
        public const int Settings    = 10000;
        public const int AutoReapply = 10001;
        public const int Exit        = 10002;

        // Monitor rotation IDs: monitorIndex * 4 + (0=0°, 1=90°, 2=180°, 3=270°)
        public static int Rot0  (int i) => i * 4 + 1;
        public static int Rot90 (int i) => i * 4 + 2;
        public static int Rot180(int i) => i * 4 + 3;
        public static int Rot270(int i) => i * 4 + 4;
    }
}
