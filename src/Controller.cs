using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace JuiceBar;

// A hidden top-level window that owns the timers, settings, menu and tooltip, plus one strip per
// selected taskbar. Strips are layered child windows of the taskbar, so their input queue is
// attached to Explorer's: anything slow (device enumeration, UI Automation) runs off this thread.
internal sealed class Controller : Win32Window, IDisposable
{
    private const int CmdStyleFirst = 10, CmdMonitorAll = 20, CmdMonitorFirst = 21, CmdLayoutFirst = 40, CmdDeviceFirst = 100;
    private const int CmdBluetooth = 2, CmdStartup = 3, CmdExit = 4;
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "JuiceBar";

    // Window timers: layout every second, poll every 30 s, and one poll 1.5 s after a burst of
    // WM_DEVICECHANGE (plugging or unplugging anything) settles.
    private const int TimerLayout = 1, TimerPoll = 2, TimerDeviceChange = 3;

    private readonly UiContext _ui;
    private readonly int _taskbarCreated = Native.RegisterWindowMessageW("TaskbarCreated");
    private readonly System.Threading.Timer _anchorTimer;
    private readonly Dictionary<IntPtr, Strip> _strips = new();
    private readonly HashSet<IntPtr> _refused = new();
    private readonly Tooltip _tooltip;
    private readonly Settings _settings = Settings.Load();
    private List<BtDevice> _devices = new();
    private int _devicesVersion;
    private bool _light = StripRenderer.TaskbarIsLight();
    private bool _reading;
    private int _scanning;
    private volatile IntPtr[] _taskbarHandles = Array.Empty<IntPtr>();
    private volatile Dictionary<IntPtr, Anchor> _anchors = new();
    private List<Taskbar> _taskbars = new();

    public Controller()
    {
        // A hidden top-level window, so it receives broadcasts (TaskbarCreated, settings, display,
        // power and device changes).
        Create("JuiceBarController", "JuiceBar", 0, 0, IntPtr.Zero);
        _ui = new UiContext(Handle);
        SynchronizationContext.SetSynchronizationContext(_ui);
        ApplyMenuTheme();
        _tooltip = new Tooltip(Handle);
        Native.SetTimer(Handle, (UIntPtr)TimerLayout, 1000, IntPtr.Zero);
        Native.SetTimer(Handle, (UIntPtr)TimerPoll, 30_000, IntPtr.Zero);
        _anchorTimer = new System.Threading.Timer(_ => ScanAnchors(), null, 0, 3000);
        Layout();
        Poll();
    }

    public Settings Settings => _settings;
    public bool Light => _light;
    public int DevicesVersion => _devicesVersion;
    public IReadOnlyList<BtDevice> Visible { get; private set; } = Array.Empty<BtDevice>();

    private async void Poll()
    {
        if (_reading) return;
        _reading = true;
        try
        {
            var devices = await Task.Run(DeviceReader.Read);
            if (!devices.SequenceEqual(_devices))
            {
                _devices = devices;
                RecomputeVisible();
            }
        }
        finally { _reading = false; }
    }

    private void RecomputeVisible()
    {
        Visible = _devices.Where(d => Showable(d) && !IsHidden(d)).ToList();
        _devicesVersion++;
        Layout();
    }

    private static bool Showable(BtDevice d) => (d.Connected && d.Battery is not null) || d.Plugged;

    public static string Describe(BtDevice d) => (d.Plugged, d.Connected, d.Battery) switch
    {
        _ when d.LiveUsb => $"{d.Name}: {d.Battery}%, {(d.Charging ? "charging" : "plugged in")}",
        (true, true, int b) => $"{d.Name}: {b}%, plugged in",
        (true, false, int b) => $"{d.Name}: plugged in, last {b}%",
        (true, _, null) => $"{d.Name}: plugged in",
        (_, _, var b) => $"{d.Name}: {b}%",
    };

    private bool IsHidden(BtDevice d) => _settings.Hidden.Contains(d.Address, StringComparer.OrdinalIgnoreCase);

    public string IdleText => _devices.Any(Showable)
        ? "All devices turned off"
        : "No Bluetooth devices connected";

    private void ScanAnchors()
    {
        if (Interlocked.Exchange(ref _scanning, 1) == 1) return;
        try
        {
            var result = new Dictionary<IntPtr, Anchor>();
            foreach (var h in _taskbarHandles)
                if (TaskbarLocator.Locate(h) is Anchor a) result[h] = a;
            bool changed = result.Count != _anchors.Count || result.Any(kv => !_anchors.TryGetValue(kv.Key, out var o) || o != kv.Value);
            _anchors = result;
            if (changed) _ui.Post(_ => Layout(), null);
        }
        finally { Interlocked.Exchange(ref _scanning, 0); }
    }

    // A saved display that no longer has a taskbar falls back to the main one, so the strip
    // (and its menu) never disappears entirely.
    private bool Selected(Taskbar t) => _settings.Monitor switch
    {
        Settings.AllMonitors => true,
        Settings.PrimaryMonitor => t.IsPrimary,
        var name when _taskbars.Any(x => string.Equals(name, x.DeviceName, StringComparison.OrdinalIgnoreCase))
            => string.Equals(name, t.DeviceName, StringComparison.OrdinalIgnoreCase),
        _ => t.IsPrimary,
    };

    private void Layout()
    {
        _taskbars = TaskbarLocator.Enumerate();
        _taskbarHandles = _taskbars.Select(t => t.Handle).ToArray();
        var wanted = _taskbars.Where(Selected).ToList();

        foreach (var h in _strips.Keys.Where(h => wanted.All(t => t.Handle != h)).ToList())
        {
            _strips[h].Destroy();
            _strips.Remove(h);
        }

        foreach (var t in wanted)
        {
            if (!_strips.TryGetValue(t.Handle, out var strip) || !strip.IsAlive)
            {
                strip?.Destroy();
                _strips.Remove(t.Handle);
                // Right after logon Explorer can refuse child windows (access denied); the layout
                // timer retries every second instead of letting the app die at startup.
                try { strip = new Strip(this, t); }
                catch (System.ComponentModel.Win32Exception e)
                {
                    if (_refused.Add(t.Handle))
                        Program.Log($"strip refused on {(t.IsPrimary ? "main" : "secondary")} taskbar {t.DeviceName}: error {e.NativeErrorCode} {e.Message}");
                    continue;
                }
                if (_refused.Remove(t.Handle))
                    Program.Log($"strip created on {(t.IsPrimary ? "main" : "secondary")} taskbar {t.DeviceName} after retry");
                _strips[t.Handle] = strip;
            }
            _anchors.TryGetValue(t.Handle, out var anchor);
            strip.Update(_anchors.ContainsKey(t.Handle) ? anchor : null);
        }
    }

    private void Rebuild()
    {
        foreach (var s in _strips.Values) s.Destroy();
        _strips.Clear();
        _tooltip.Hide();
        Layout();
    }

    public void ShowTip(string text, int centerX, RECT taskbar)
    {
        var screen = Monitors.Bounds(taskbar);
        bool above = taskbar.Top > screen.Top + screen.Height / 2;
        int gap = (int)(8 * taskbar.Height / 48f);
        _tooltip.Show(text, centerX, above ? taskbar.Top - gap : taskbar.Bottom + gap, above, taskbar.Height / 48f, _light);
    }

    public void HideTip() => _tooltip.Hide();

    public static void OpenBluetoothSettings()
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private void ApplyMenuTheme()
    {
        try
        {
            Native.SetPreferredAppMode(_light ? 3 /* ForceLight */ : 2 /* ForceDark */);
            Native.FlushMenuThemes();
        }
        catch (EntryPointNotFoundException) { }
    }

    private void OnPreferenceChanged()
    {
        bool light = StripRenderer.TaskbarIsLight();
        if (light == _light) return;
        _light = light;
        ApplyMenuTheme();
        Layout();
    }

    protected override IntPtr? WndProc(uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == (uint)_taskbarCreated)
        {
            Rebuild();
            return IntPtr.Zero;
        }
        switch (msg)
        {
            case UiContext.WM_RUN:
                _ui.Drain();
                return IntPtr.Zero;
            case Native.WM_TIMER:
                switch ((int)wParam)
                {
                    case TimerLayout: Layout(); break;
                    case TimerPoll: Poll(); break;
                    case TimerDeviceChange:
                        Native.KillTimer(Handle, (UIntPtr)TimerDeviceChange);
                        Poll();
                        break;
                }
                return IntPtr.Zero;
            case Native.WM_DEVICECHANGE:
                Native.SetTimer(Handle, (UIntPtr)TimerDeviceChange, 1500, IntPtr.Zero); // restarts the countdown
                break;
            case Native.WM_SETTINGCHANGE:
                OnPreferenceChanged();
                break;
            case Native.WM_DISPLAYCHANGE:
                Rebuild();
                break;
            case Native.WM_POWERBROADCAST when (int)wParam is Native.PBT_APMRESUMEAUTOMATIC or Native.PBT_APMRESUMESUSPEND:
                Poll();
                break;
        }
        return null;
    }

    private HookProc? _menuHook; // kept alive while the menu loop runs

    // Settings items apply immediately and keep the menu open (a message-filter hook swallows the
    // click inside the menu loop); Bluetooth settings and Exit close it as usual.
    public void ShowMenu()
    {
        _tooltip.Hide();
        IntPtr menu = Native.CreatePopupMenu(), styleMenu = Native.CreatePopupMenu(), monitorMenu = Native.CreatePopupMenu(),
            layoutMenu = Native.CreatePopupMenu(), deviceMenu = Native.CreatePopupMenu();
        IntPtr hook = IntPtr.Zero;
        try
        {
            var styles = Enum.GetValues<DisplayStyle>();
            for (int i = 0; i < styles.Length; i++)
                Native.AppendMenuW(styleMenu, Native.MF_STRING, (UIntPtr)(CmdStyleFirst + i), styles[i].ToString());
            void CheckStyle() => Native.CheckMenuRadioItem(styleMenu, CmdStyleFirst, (uint)(CmdStyleFirst + styles.Length - 1),
                (uint)(CmdStyleFirst + (int)_settings.Style), Native.MF_BYCOMMAND);
            CheckStyle();

            var layouts = Enum.GetValues<StripLayout>();
            for (int i = 0; i < layouts.Length; i++)
                Native.AppendMenuW(layoutMenu, Native.MF_STRING, (UIntPtr)(CmdLayoutFirst + i),
                    layouts[i] == StripLayout.SideBySide ? "Side by side" : "Stacked");
            void CheckLayout() => Native.CheckMenuRadioItem(layoutMenu, CmdLayoutFirst, (uint)(CmdLayoutFirst + layouts.Length - 1),
                (uint)(CmdLayoutFirst + (int)_settings.Layout), Native.MF_BYCOMMAND);
            CheckLayout();

            // Every paired device, so one can be turned off before it next connects.
            var devices = _devices.ToList();
            // Escaped so "&" doesn't underline the next letter and a tab doesn't split the label.
            string DeviceLabel(BtDevice d) => $"{d.Name.Replace("&", "&&").Replace('\t', ' ')}\t{(IsHidden(d) ? "Off" : "On")}";
            for (int i = 0; i < devices.Count; i++)
                Native.AppendMenuW(deviceMenu, Native.MF_STRING, (UIntPtr)(CmdDeviceFirst + i), DeviceLabel(devices[i]));
            if (devices.Count == 0)
                Native.AppendMenuW(deviceMenu, Native.MF_STRING | Native.MF_GRAYED, UIntPtr.Zero, "No paired devices");

            var taskbars = _taskbars.OrderBy(t => DisplayNumber(t.DeviceName)).ToList();
            Native.AppendMenuW(monitorMenu, Native.MF_STRING, (UIntPtr)CmdMonitorAll, "All monitors");
            for (int i = 0; i < taskbars.Count; i++)
            {
                var t = taskbars[i];
                Native.AppendMenuW(monitorMenu, Native.MF_STRING, (UIntPtr)(CmdMonitorFirst + i),
                    $"Display {DisplayNumber(t.DeviceName)}" + (t.IsPrimary ? " (main)" : ""));
            }
            void CheckMonitor()
            {
                int id = CmdMonitorAll;
                if (_settings.Monitor != Settings.AllMonitors)
                    for (int i = 0; i < taskbars.Count; i++)
                        if (Selected(taskbars[i])) { id = CmdMonitorFirst + i; break; }
                Native.CheckMenuRadioItem(monitorMenu, CmdMonitorAll, (uint)(CmdMonitorFirst + taskbars.Count - 1), (uint)id, Native.MF_BYCOMMAND);
            }
            CheckMonitor();

            string StartupLabel() => StartupEnabled() ? "Start with Windows: On" : "Start with Windows: Off";
            Native.AppendMenuW(menu, Native.MF_POPUP, (UIntPtr)(ulong)deviceMenu, "Devices");
            Native.AppendMenuW(menu, Native.MF_POPUP, (UIntPtr)(ulong)styleMenu, "Style");
            Native.AppendMenuW(menu, Native.MF_POPUP, (UIntPtr)(ulong)layoutMenu, "Layout");
            Native.AppendMenuW(menu, Native.MF_POPUP, (UIntPtr)(ulong)monitorMenu, "Show on");
            Native.AppendMenuW(menu, Native.MF_SEPARATOR, UIntPtr.Zero, null);
            Native.AppendMenuW(menu, Native.MF_STRING, (UIntPtr)CmdBluetooth, "Bluetooth settings");
            Native.AppendMenuW(menu, Native.MF_STRING, (UIntPtr)CmdStartup, StartupLabel());
            Native.AppendMenuW(menu, Native.MF_STRING, (UIntPtr)CmdExit, "Exit");

            // Applies a settings command and refreshes its menu item. Returns false for commands that close the menu.
            bool Apply(int cmd)
            {
                if (cmd >= CmdDeviceFirst && cmd < CmdDeviceFirst + devices.Count)
                {
                    var d = devices[cmd - CmdDeviceFirst];
                    if (IsHidden(d)) _settings.Hidden.RemoveAll(x => string.Equals(x, d.Address, StringComparison.OrdinalIgnoreCase));
                    else _settings.Hidden.Add(d.Address);
                    _settings.Save();
                    RecomputeVisible();
                    Native.ModifyMenuW(deviceMenu, (uint)cmd, Native.MF_BYCOMMAND | Native.MF_STRING, (UIntPtr)cmd, DeviceLabel(d));
                }
                else if (cmd >= CmdLayoutFirst && cmd < CmdLayoutFirst + layouts.Length)
                {
                    _settings.Layout = layouts[cmd - CmdLayoutFirst];
                    _settings.Save();
                    Layout();
                    CheckLayout();
                }
                else if (cmd >= CmdStyleFirst && cmd < CmdStyleFirst + styles.Length)
                {
                    _settings.Style = styles[cmd - CmdStyleFirst];
                    _settings.Save();
                    Layout();
                    CheckStyle();
                }
                else if (cmd == CmdMonitorAll || (cmd >= CmdMonitorFirst && cmd < CmdMonitorFirst + taskbars.Count))
                {
                    _settings.Monitor = cmd == CmdMonitorAll ? Settings.AllMonitors : taskbars[cmd - CmdMonitorFirst].DeviceName;
                    _settings.Save();
                    Layout();
                    CheckMonitor();
                }
                else if (cmd == CmdStartup)
                {
                    SetStartup(!StartupEnabled());
                    Native.ModifyMenuW(menu, CmdStartup, Native.MF_BYCOMMAND | Native.MF_STRING, (UIntPtr)CmdStartup, StartupLabel());
                }
                else return false;
                return true;
            }

            _menuHook = (code, w, l) =>
            {
                if (code == Native.MSGF_MENU)
                {
                    var msg = Marshal.PtrToStructure<MSG>(l);
                    (IntPtr wnd, int id) target = (IntPtr.Zero, -1);
                    if (msg.message is Native.WM_LBUTTONUP or 0x00A2 /* WM_NCLBUTTONUP */) target = ItemAtPoint(msg.pt);
                    else if (msg.message == Native.WM_KEYDOWN && (int)msg.wParam is 0x0D or 0x20) target = HighlightedItem();
                    if (target.id > 0 && Apply(target.id))
                    {
                        Native.InvalidateRect(target.wnd, IntPtr.Zero, true);
                        return (IntPtr)1;
                    }
                }
                return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
            };
            hook = Native.SetWindowsHookExW(Native.WH_MSGFILTER, _menuHook, IntPtr.Zero, Native.GetCurrentThreadId());

            Native.GetCursorPos(out POINT pt);
            Native.SetForegroundWindow(Handle);
            int cmd = Native.TrackPopupMenuEx(menu, Native.TPM_RETURNCMD | Native.TPM_RIGHTBUTTON | Native.TPM_BOTTOMALIGN,
                pt.X, pt.Y, Handle, IntPtr.Zero);
            Native.PostMessageW(Handle, Native.WM_NULL, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case CmdBluetooth: OpenBluetoothSettings(); break;
                case CmdExit: Native.PostQuitMessage(0); break;
                default: if (cmd > 0) Apply(cmd); break; // only if the hook could not be installed
            }
        }
        finally
        {
            if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
            _menuHook = null;
            Native.DestroyMenu(menu);
        }
    }

    private static bool IsMenuWindow(IntPtr hwnd)
    {
        var sb = new System.Text.StringBuilder(16);
        return hwnd != IntPtr.Zero && Native.GetClassNameW(hwnd, sb, sb.Capacity) > 0 && sb.ToString() == "#32768";
    }

    private static (IntPtr, int) ItemAtPoint(POINT pt)
    {
        IntPtr wnd = Native.WindowFromPoint(pt);
        if (!IsMenuWindow(wnd)) return (IntPtr.Zero, -1);
        IntPtr hmenu = Native.SendMessageW(wnd, Native.MN_GETHMENU, IntPtr.Zero, IntPtr.Zero);
        for (int i = 0; i < Native.GetMenuItemCount(hmenu); i++)
            if (Native.GetMenuItemRect(IntPtr.Zero, hmenu, (uint)i, out RECT r) &&
                pt.X >= r.Left && pt.X < r.Right && pt.Y >= r.Top && pt.Y < r.Bottom)
                return (wnd, Native.GetMenuItemID(hmenu, i));
        return (IntPtr.Zero, -1);
    }

    // The keyboard-highlighted command item in whichever of this thread's menus is open.
    private static (IntPtr, int) HighlightedItem()
    {
        (IntPtr, int) found = (IntPtr.Zero, -1);
        Native.EnumThreadWindows(Native.GetCurrentThreadId(), (wnd, _) =>
        {
            if (!IsMenuWindow(wnd) || !Native.IsWindowVisible(wnd)) return true;
            IntPtr hmenu = Native.SendMessageW(wnd, Native.MN_GETHMENU, IntPtr.Zero, IntPtr.Zero);
            for (int i = 0; i < Native.GetMenuItemCount(hmenu); i++)
                if ((Native.GetMenuState(hmenu, (uint)i, Native.MF_BYPOSITION) & Native.MF_HILITE) != 0 &&
                    Native.GetSubMenu(hmenu, i) == IntPtr.Zero)
                {
                    found = (wnd, Native.GetMenuItemID(hmenu, i));
                    return false;
                }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static int DisplayNumber(string deviceName)
    {
        string digits = new(deviceName.Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
        return int.TryParse(digits, out int n) ? n : 0;
    }

    public static bool StartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValue) is string;
    }

    public static void SetStartup(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(RunValue, $"\"{Environment.ProcessPath}\"");
        else key.DeleteValue(RunValue, false);
    }

    public void Dispose()
    {
        _anchorTimer.Dispose();
        foreach (int id in new[] { TimerLayout, TimerPoll, TimerDeviceChange }) Native.KillTimer(Handle, (UIntPtr)id);
        foreach (var s in _strips.Values) s.Destroy();
        _strips.Clear();
        _tooltip.DestroyHandle();
        DestroyHandle();
    }

    private sealed class Strip : Win32Window
    {
        private readonly Controller _owner;
        private readonly Taskbar _taskbar;
        private List<Cell> _cells = new();
        private (int Version, DisplayStyle Style, StripLayout Layout, bool Light, int Height, int Hover) _rendered = (-1, default, default, false, 0, -1);
        private int _hover = -1, _width, _x = int.MinValue;
        private bool _tracking, _visible;

        public Strip(Controller owner, Taskbar taskbar)
        {
            _owner = owner;
            _taskbar = taskbar;
            Create("JuiceBarStrip", "JuiceBarStrip", Native.WS_CHILD | Native.WS_CLIPSIBLINGS,
                Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW, taskbar.Handle);
        }

        public bool IsAlive => Handle != IntPtr.Zero && Native.IsWindow(Handle) && Native.IsWindow(_taskbar.Handle);

        public void Update(Anchor? anchor)
        {
            if (!Native.GetWindowRect(_taskbar.Handle, out RECT tb) || tb.Height <= 0 || tb.Height > tb.Width) { Hide(); return; }
            var devices = _owner.Visible;
            var key = (Version: _owner.DevicesVersion, Style: _owner.Settings.Style, Layout: _owner.Settings.Layout,
                Light: _owner.Light, Height: tb.Height, Hover: _hover);
            if (key != _rendered)
            {
                if (_rendered.Version != key.Version || _rendered.Layout != key.Layout) { _hover = -1; key.Hover = -1; }
                var result = StripRenderer.Render(devices, key.Style, key.Layout, tb.Height, key.Light, _hover);
                using var bmp = result.Bitmap;
                _cells = result.Cells;
                SetImage(bmp);
                _width = bmp.Width;
                _rendered = key;
                _x = int.MinValue;
            }

            // Fallbacks until UI Automation reports: the tray window on the primary taskbar, or the
            // clock's usual width on secondary taskbars.
            int right, left;
            if (anchor is Anchor a) { right = a.Right; left = a.Left; }
            else if (_taskbar.IsPrimary &&
                     Native.FindWindowExW(_taskbar.Handle, IntPtr.Zero, "TrayNotifyWnd", null) is var tray && tray != IntPtr.Zero &&
                     Native.GetWindowRect(tray, out RECT tr)) { right = tr.Left; left = tb.Left; }
            else { right = tb.Right - (int)(120 * tb.Height / 48f); left = tb.Left; }

            // On the primary taskbar the tray window moves immediately when icons change.
            if (_taskbar.IsPrimary && Native.FindWindowExW(_taskbar.Handle, IntPtr.Zero, "TrayNotifyWnd", null) is var t2 &&
                t2 != IntPtr.Zero && Native.GetWindowRect(t2, out RECT tr2)) right = Math.Min(right, tr2.Left);

            int x = right - tb.Left - _width - (int)(2 * tb.Height / 48f);
            if (x + tb.Left < left + (int)(4 * tb.Height / 48f)) { Hide(); return; }
            if (x != _x || !_visible || Native.GetWindow(_taskbar.Handle, Native.GW_CHILD) != Handle)
            {
                Native.SetWindowPos(Handle, IntPtr.Zero, x, 0, _width, tb.Height, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
                _x = x;
                _visible = true;
            }
        }

        private void Hide()
        {
            if (!_visible) return;
            Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_HIDEWINDOW);
            _visible = false;
            _x = int.MinValue;
        }

        private void SetImage(Bitmap bmp) => Layered.Apply(Handle, bmp, null);

        public void Destroy() => DestroyHandle();

        private int HitTest(IntPtr lParam)
        {
            int x = (short)(lParam.ToInt64() & 0xFFFF), y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
            int index = _cells.FindIndex(c => c.Bounds.Contains(x, y));
            // Between stacked rows, fall back to the nearest cell in that column.
            if (index >= 0) return index;
            return _cells.Select((c, i) => (c, i)).Where(t => x >= t.c.Bounds.Left && x < t.c.Bounds.Right)
                .OrderBy(t => Math.Abs(y - (t.c.Bounds.Top + t.c.Bounds.Height / 2))).Select(t => t.i).DefaultIfEmpty(-1).First();
        }

        private void SetHover(int index)
        {
            if (index == _hover) return;
            _hover = index;
            Update(_owner._anchors.TryGetValue(_taskbar.Handle, out var a) ? a : null);
            if (index < 0 || index >= _cells.Count) { _owner.HideTip(); return; }
            var cell = _cells[index];
            Native.GetWindowRect(_taskbar.Handle, out RECT tb);
            Native.GetWindowRect(Handle, out RECT me);
            string text = cell.Device is { } d ? Describe(d) : _owner.IdleText;
            _owner.ShowTip(text, me.Left + cell.Bounds.X + cell.Bounds.Width / 2, tb);
        }

        protected override IntPtr? WndProc(uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case Native.WM_MOUSEACTIVATE:
                    return Native.MA_NOACTIVATE;
                case Native.WM_MOUSEMOVE:
                    if (!_tracking)
                    {
                        var tme = new TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = Native.TME_LEAVE, hwndTrack = Handle };
                        _tracking = Native.TrackMouseEvent(ref tme);
                    }
                    SetHover(HitTest(lParam));
                    return IntPtr.Zero;
                case Native.WM_MOUSELEAVE:
                    _tracking = false;
                    SetHover(-1);
                    return IntPtr.Zero;
                case Native.WM_RBUTTONUP:
                    _owner.ShowMenu();
                    return IntPtr.Zero;
            }
            return null;
        }
    }
}
