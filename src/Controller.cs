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
    private const int CmdStyleFirst = 10, CmdMonitorAll = 20, CmdMonitorFirst = 21, CmdLayoutFirst = 40,
        CmdDeviceFirst = 100, CmdIconFirst = 1000, IconStride = 16;
    private const int CmdBluetooth = 2, CmdStartup = 3, CmdExit = 4, CmdLowBattery = 5;
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "JuiceBar";

    // Window timers: layout every second, poll every 30 s, 1.5 s debounce after WM_DEVICECHANGE,
    // and 250 ms debounce for event-driven taskbar anchor scans.
    private const int TimerLayout = 1, TimerPoll = 2, TimerDeviceChange = 3, TimerAnchorScan = 4;

    private readonly UiContext _ui;
    private readonly int _taskbarCreated = Native.RegisterWindowMessageW("TaskbarCreated");
    private readonly int _shellHook = Native.RegisterWindowMessageW("SHELLHOOK");
    private readonly bool _shellHookRegistered, _wtsRegistered;
    private readonly IntPtr _powerNotify;
    private readonly System.Threading.Timer _anchorTimer;
    private readonly Dictionary<IntPtr, Strip> _strips = new();
    private readonly HashSet<IntPtr> _refused = new();
    private readonly Tooltip _tooltip;
    private readonly AlertBanner _alert;
    private readonly BatteryTracker _tracker = new();
    private readonly HashSet<string> _alerted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<BtDevice> _alertQueue = new();
    private readonly Settings _settings = Settings.Load();
    private List<BtDevice> _devices = new();
    private int _devicesVersion;
    private bool _light = StripRenderer.TaskbarIsLight();
    private bool _reading, _pollPending, _exiting, _locked, _displayOff;
    private int _scanning;
    private volatile IntPtr[] _taskbarHandles = Array.Empty<IntPtr>();
    private volatile Dictionary<IntPtr, Anchor> _anchors = new();
    private List<Taskbar> _taskbars = new();

    private bool Paused => _locked || _displayOff;

    public Controller()
    {
        // A hidden top-level window, so it receives broadcasts (TaskbarCreated, SHELLHOOK,
        // session/power notifications, settings, display and device changes).
        Create("JuiceBarController", "JuiceBar", 0, 0, IntPtr.Zero);
        _ui = new UiContext(Handle);
        SynchronizationContext.SetSynchronizationContext(_ui);
        ApplyMenuTheme();
        _tooltip = new Tooltip(Handle);
        _alert = new AlertBanner(Handle) { OnDismissed = PumpAlerts };
        _shellHookRegistered = Native.RegisterShellHookWindow(Handle);
        _wtsRegistered = Native.WTSRegisterSessionNotification(Handle, Native.NOTIFY_FOR_THIS_SESSION);
        _powerNotify = Native.RegisterPowerSettingNotification(Handle, Native.GuidConsoleDisplayState, Native.DEVICE_NOTIFY_WINDOW_HANDLE);
        Native.SetTimer(Handle, (UIntPtr)TimerLayout, 1000, IntPtr.Zero);
        Native.SetTimer(Handle, (UIntPtr)TimerPoll, 30_000, IntPtr.Zero);
        Layout();
        _anchorTimer = new System.Threading.Timer(_ => ScanAnchors(), null, 0, _shellHookRegistered ? 15_000 : 3_000);
        Poll();
    }

    public Settings Settings => _settings;
    public bool Light => _light;
    public int DevicesVersion => _devicesVersion;
    public IReadOnlyList<BtDevice> Visible { get; private set; } = Array.Empty<BtDevice>();

    public void ForcePoll() => Poll();

    private async void Poll()
    {
        if (_exiting || Paused) return;
        if (_reading) { _pollPending = true; return; }
        _reading = true;
        try
        {
            var devices = await Task.Run(DeviceReader.Read);
            if (_exiting) return;
            var enriched = devices.Select(d => d with { Icon = _settings.GetIcon(d.Address) }).ToList();
            _tracker.Record(enriched);
            if (!enriched.SequenceEqual(_devices))
            {
                _devices = enriched;
                RecomputeVisible();
            }
            CheckLowBatteryAlerts();
        }
        catch (Exception e) { Program.Log($"poll: {e}"); }
        finally
        {
            _reading = false;
            if (_pollPending && !_exiting && !Paused)
            {
                _pollPending = false;
                Poll();
            }
        }
    }

    private void RecomputeVisible()
    {
        Visible = _devices
            .Select(d => d with { Icon = _settings.GetIcon(d.Address) })
            .Where(d => Showable(d) && !IsHidden(d))
            .OrderBy(d => _settings.OrderIndex(d.Address))
            .ThenBy(d => DeviceReader.CategoryOrder(d.Category, d.Name, d.Icon))
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Address, StringComparer.Ordinal)
            .ToList();
        _devicesVersion++;
        Layout();
    }

    public void ReorderVisible(int from, int to)
    {
        if (from == to || from < 0 || to < 0 || from >= Visible.Count || to >= Visible.Count) return;
        var list = Visible.ToList();
        var item = list[from];
        list.RemoveAt(from);
        list.Insert(to, item);

        var visibleAddrs = new HashSet<string>(list.Select(d => d.Address), StringComparer.OrdinalIgnoreCase);
        var newOrder = list.Select(d => d.Address.ToUpperInvariant()).ToList();
        foreach (string old in _settings.Order)
            if (!visibleAddrs.Contains(old) && !newOrder.Contains(old, StringComparer.OrdinalIgnoreCase))
                newOrder.Add(old.ToUpperInvariant());
        _settings.Order = newOrder;

        Visible = list;
        _devicesVersion++;
        Layout();
    }

    public void SaveOrder() => _settings.Save();

    private void CheckLowBatteryAlerts()
    {
        foreach (var d in _devices)
        {
            if (AlertBanner.UpdateAlertState(d, _settings.LowBatteryAlerts, IsHidden(d), _alerted) &&
                !_alertQueue.Any(q => string.Equals(q.Address, d.Address, StringComparison.OrdinalIgnoreCase)))
                _alertQueue.Enqueue(d);
        }
        PumpAlerts();
    }

    private void PumpAlerts()
    {
        if (_exiting || Paused || _alert.IsVisible || !_alertQueue.TryDequeue(out var next)) return;
        var primary = _taskbars.FirstOrDefault(t => t.IsPrimary) ?? _taskbars.FirstOrDefault();
        if (primary is null || !Native.GetWindowRect(primary.Handle, out RECT tb) || tb.Height <= 0) return;

        var screen = Monitors.Bounds(tb);
        bool above = tb.Top > screen.Top + screen.Height / 2;
        float scale = tb.Height / 48f;
        int gap = (int)(8 * scale);
        int rightEdgeX = screen.Right - (int)(12 * scale);
        if (_strips.TryGetValue(primary.Handle, out var strip) && strip.IsAlive &&
            Native.GetWindowRect(strip.Handle, out RECT sr) && sr.Width > 0)
            rightEdgeX = sr.Right;
        else if (_anchors.TryGetValue(primary.Handle, out var a))
            rightEdgeX = a.Right;

        _alert.Show(next, rightEdgeX, above ? tb.Top - gap : tb.Bottom + gap, above, scale, _light, screen);
    }

    private static bool Showable(BtDevice d) => (d.Connected && d.Battery is not null) || d.Plugged;

    public string Describe(BtDevice d)
    {
        string text = (d.Plugged, d.Connected, d.Battery) switch
        {
            _ when d.LiveUsb => $"{d.Name}: {d.Battery}%, {(d.Charging ? "charging" : "plugged in")}",
            (true, true, int b) => $"{d.Name}: {b}%, plugged in",
            (true, false, int b) => $"{d.Name}: plugged in, last {b}%",
            (true, _, null) => $"{d.Name}: plugged in",
            (_, _, var b) => $"{d.Name}: {b}%",
        };
        return _tracker.TryFormatEstimate(d) is string eta ? $"{text} ({eta})" : text;
    }

    private bool IsHidden(BtDevice d) => _settings.Hidden.Contains(d.Address, StringComparer.OrdinalIgnoreCase);

    public string IdleText => _devices.Any(Showable)
        ? "All devices turned off"
        : "No Bluetooth devices connected";

    private void ScheduleAnchorScan(uint delayMs = 250)
    {
        if (!_exiting && !Paused && Handle != IntPtr.Zero)
            Native.SetTimer(Handle, (UIntPtr)TimerAnchorScan, delayMs, IntPtr.Zero);
    }

    private void TriggerAnchorScan()
    {
        if (!_exiting && !Paused) ThreadPool.QueueUserWorkItem(_ => ScanAnchors());
    }

    private void ScanAnchors()
    {
        if (_exiting || Paused || Interlocked.Exchange(ref _scanning, 1) == 1) return;
        try
        {
            var result = new Dictionary<IntPtr, Anchor>();
            foreach (var h in _taskbarHandles)
                if (TaskbarLocator.Locate(h) is Anchor a) result[h] = a;
            bool changed = result.Count != _anchors.Count || result.Any(kv => !_anchors.TryGetValue(kv.Key, out var o) || o != kv.Value);
            _anchors = result;
            if (changed && !_exiting) _ui.Post(_ => Layout(), null);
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
        var wanted = _taskbars.Where(Selected).ToList();
        bool sameHandles = _taskbarHandles.Length == wanted.Count;
        if (sameHandles)
            for (int i = 0; i < wanted.Count; i++)
                if (_taskbarHandles[i] != wanted[i].Handle) { sameHandles = false; break; }
        if (!sameHandles) _taskbarHandles = wanted.Select(t => t.Handle).ToArray();

        List<IntPtr>? stale = null;
        foreach (var h in _strips.Keys)
            if (wanted.All(t => t.Handle != h)) (stale ??= new()).Add(h);
        if (stale is not null)
        {
            foreach (var h in stale)
            {
                _strips[h].Destroy();
                _strips.Remove(h);
            }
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
        _refused.Clear();
        _anchors = new();
        foreach (var s in _strips.Values) s.Destroy();
        _strips.Clear();
        _tooltip.Hide();
        Layout();
        TriggerAnchorScan();
    }

    public void ShowTip(string text, int centerX, RECT taskbar)
    {
        var screen = Monitors.Bounds(taskbar);
        bool above = taskbar.Top > screen.Top + screen.Height / 2;
        int gap = (int)(8 * taskbar.Height / 48f);
        _tooltip.Show(text, centerX, above ? taskbar.Top - gap : taskbar.Bottom + gap, above, taskbar.Height / 48f, _light, screen);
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

    private void UpdateIdleState(bool locked, bool displayOff)
    {
        bool wasPaused = Paused;
        _locked = locked;
        _displayOff = displayOff;
        bool nowPaused = Paused;
        if (wasPaused == nowPaused) return;

        if (nowPaused)
        {
            _anchorTimer.Change(Timeout.Infinite, Timeout.Infinite);
            if (Handle != IntPtr.Zero)
                foreach (int id in new[] { TimerLayout, TimerPoll, TimerDeviceChange, TimerAnchorScan })
                    Native.KillTimer(Handle, (UIntPtr)id);
            _tooltip.Hide();
            _alert.Hide();
        }
        else
        {
            if (_exiting || Handle == IntPtr.Zero) return;
            Native.SetTimer(Handle, (UIntPtr)TimerLayout, 1000, IntPtr.Zero);
            Native.SetTimer(Handle, (UIntPtr)TimerPoll, 30_000, IntPtr.Zero);
            _anchorTimer.Change(0, _shellHookRegistered ? 15_000 : 3_000);
            Layout();
            TriggerAnchorScan();
            Poll();
            Native.SetTimer(Handle, (UIntPtr)TimerDeviceChange, 3000, IntPtr.Zero);
        }
    }

    protected override IntPtr? WndProc(uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == (uint)_taskbarCreated)
        {
            Rebuild();
            return IntPtr.Zero;
        }
        if (msg == (uint)_shellHook)
        {
            if (wParam.ToInt64() is Native.HSHELL_WINDOWCREATED or Native.HSHELL_WINDOWDESTROYED or
                Native.HSHELL_WINDOWREPLACED or Native.HSHELL_MONITORCHANGED)
                ScheduleAnchorScan(250);
            return IntPtr.Zero;
        }
        switch (msg)
        {
            case UiContext.WM_RUN:
                _ui.Drain();
                return IntPtr.Zero;
            case Native.WM_CLOSE:
                _exiting = true;
                Native.PostQuitMessage(0);
                return IntPtr.Zero;
            case Native.WM_ENDSESSION when wParam != IntPtr.Zero:
                _exiting = true;
                Native.PostQuitMessage(0);
                return IntPtr.Zero;
            case Native.WM_DESTROY when !_exiting:
                _exiting = true;
                Native.PostQuitMessage(0);
                return IntPtr.Zero;
            case Native.WM_WTSSESSION_CHANGE:
                if ((int)wParam == Native.WTS_SESSION_LOCK) UpdateIdleState(true, _displayOff);
                else if ((int)wParam == Native.WTS_SESSION_UNLOCK) UpdateIdleState(false, _displayOff);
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
                    case TimerAnchorScan:
                        Native.KillTimer(Handle, (UIntPtr)TimerAnchorScan);
                        TriggerAnchorScan();
                        break;
                }
                return IntPtr.Zero;
            case Native.WM_DEVICECHANGE:
                if (!Paused) Native.SetTimer(Handle, (UIntPtr)TimerDeviceChange, 1500, IntPtr.Zero); // restarts the countdown
                break;
            case Native.WM_SETTINGCHANGE:
                OnPreferenceChanged();
                ScheduleAnchorScan(250);
                break;
            case Native.WM_DISPLAYCHANGE:
                Rebuild();
                break;
            case Native.WM_POWERBROADCAST when (int)wParam == Native.PBT_POWERSETTINGCHANGE && lParam != IntPtr.Zero:
                if (Marshal.PtrToStructure<Guid>(lParam) == Native.GuidConsoleDisplayState && Marshal.ReadInt32(lParam, 16) >= 4)
                    UpdateIdleState(_locked, Marshal.ReadInt32(lParam, 20) == 0);
                break;
            case Native.WM_POWERBROADCAST when (int)wParam is Native.PBT_APMRESUMEAUTOMATIC or Native.PBT_APMRESUMESUSPEND:
                Poll();
                if (!Paused) Native.SetTimer(Handle, (UIntPtr)TimerDeviceChange, 3000, IntPtr.Zero);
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
            layoutMenu = Native.CreatePopupMenu(), deviceMenu = Native.CreatePopupMenu(), iconMenu = Native.CreatePopupMenu();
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

            // Every paired device, so one can be turned off or assigned an icon before it next connects.
            var devices = _devices.Take(CmdIconFirst - CmdDeviceFirst).ToList();
            var icons = Enum.GetValues<DeviceIcon>();
            var iconSubMenus = new List<IntPtr>(devices.Count);
            // Escaped so "&" doesn't underline the next letter and a tab doesn't split the label.
            string SafeName(BtDevice d) => d.Name.Replace("&", "&&").Replace('\t', ' ');
            string DeviceLabel(BtDevice d) => $"{SafeName(d)}\t{(IsHidden(d) ? "Off" : "On")}";
            void CheckIcon(int idx, IntPtr subMenu)
            {
                uint first = (uint)(CmdIconFirst + idx * IconStride);
                Native.CheckMenuRadioItem(subMenu, first, first + (uint)(icons.Length - 1),
                    first + (uint)(int)_settings.GetIcon(devices[idx].Address), Native.MF_BYCOMMAND);
            }
            for (int i = 0; i < devices.Count; i++)
            {
                Native.AppendMenuW(deviceMenu, Native.MF_STRING, (UIntPtr)(CmdDeviceFirst + i), DeviceLabel(devices[i]));
                IntPtr sub = Native.CreatePopupMenu();
                int idBase = CmdIconFirst + i * IconStride;
                for (int k = 0; k < icons.Length; k++)
                    Native.AppendMenuW(sub, Native.MF_STRING, (UIntPtr)(idBase + k), icons[k].ToString());
                CheckIcon(i, sub);
                iconSubMenus.Add(sub);
                Native.AppendMenuW(iconMenu, Native.MF_POPUP, (UIntPtr)(ulong)sub, SafeName(devices[i]));
            }
            if (devices.Count == 0)
            {
                Native.AppendMenuW(deviceMenu, Native.MF_STRING | Native.MF_GRAYED, UIntPtr.Zero, "No paired devices");
                Native.AppendMenuW(iconMenu, Native.MF_STRING | Native.MF_GRAYED, UIntPtr.Zero, "No paired devices");
            }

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
            string AlertsLabel() => _settings.LowBatteryAlerts ? "Low battery alerts: On" : "Low battery alerts: Off";
            Native.AppendMenuW(menu, Native.MF_POPUP, (UIntPtr)(ulong)deviceMenu, "Devices");
            Native.AppendMenuW(menu, Native.MF_POPUP, (UIntPtr)(ulong)iconMenu, "Icons");
            Native.AppendMenuW(menu, Native.MF_POPUP, (UIntPtr)(ulong)styleMenu, "Style");
            Native.AppendMenuW(menu, Native.MF_POPUP, (UIntPtr)(ulong)layoutMenu, "Layout");
            Native.AppendMenuW(menu, Native.MF_POPUP, (UIntPtr)(ulong)monitorMenu, "Show on");
            Native.AppendMenuW(menu, Native.MF_SEPARATOR, UIntPtr.Zero, null);
            Native.AppendMenuW(menu, Native.MF_STRING, (UIntPtr)CmdBluetooth, "Bluetooth settings");
            Native.AppendMenuW(menu, Native.MF_STRING, (UIntPtr)CmdLowBattery, AlertsLabel());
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
                else if (cmd >= CmdIconFirst && cmd < CmdIconFirst + devices.Count * IconStride)
                {
                    int idx = (cmd - CmdIconFirst) / IconStride;
                    int iconIdx = (cmd - CmdIconFirst) % IconStride;
                    if (iconIdx < icons.Length)
                    {
                        _settings.SetIcon(devices[idx].Address, icons[iconIdx]);
                        _settings.Save();
                        RecomputeVisible();
                        CheckIcon(idx, iconSubMenus[idx]);
                    }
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
                    TriggerAnchorScan();
                    CheckMonitor();
                }
                else if (cmd == CmdLowBattery)
                {
                    _settings.LowBatteryAlerts = !_settings.LowBatteryAlerts;
                    _settings.Save();
                    if (!_settings.LowBatteryAlerts) { _alertQueue.Clear(); _alert.Hide(); }
                    Native.ModifyMenuW(menu, CmdLowBattery, Native.MF_BYCOMMAND | Native.MF_STRING, (UIntPtr)CmdLowBattery, AlertsLabel());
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
                    if (msg.message is Native.WM_LBUTTONUP or 0x00A2 /* WM_NCLBUTTONUP */ or
                        Native.WM_RBUTTONUP or Native.WM_NCRBUTTONUP) target = ItemAtPoint(msg.pt);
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
        _exiting = true;
        _anchorTimer.Dispose();
        if (_powerNotify != IntPtr.Zero) Native.UnregisterPowerSettingNotification(_powerNotify);
        if (_wtsRegistered && Handle != IntPtr.Zero) Native.WTSUnRegisterSessionNotification(Handle);
        if (_shellHookRegistered && Handle != IntPtr.Zero) Native.DeregisterShellHookWindow(Handle);
        if (Handle != IntPtr.Zero)
            foreach (int id in new[] { TimerLayout, TimerPoll, TimerDeviceChange, TimerAnchorScan })
                Native.KillTimer(Handle, (UIntPtr)id);
        foreach (var s in _strips.Values) s.Destroy();
        _strips.Clear();
        _alert.DestroyHandle();
        _tooltip.DestroyHandle();
        DestroyHandle();
    }

    private sealed class Strip : Win32Window
    {
        private const int TimerFlash = 1;
        private readonly Controller _owner;
        private readonly Taskbar _taskbar;
        private List<Cell> _cells = new();
        private (int Version, DisplayStyle Style, StripLayout Layout, bool Light, int Height, int Hover, int Active) _rendered = (-1, default, default, false, 0, -1, -1);
        private int _hover = -1, _flash = -1, _pressIndex = -1, _dragTarget = -1, _width, _x = int.MinValue, _lastTrayLeft = int.MinValue;
        private POINT _pressPt;
        private bool _tracking, _visible, _dragging;

        public Strip(Controller owner, Taskbar taskbar)
        {
            _owner = owner;
            _taskbar = taskbar;
            Create("JuiceBarStrip", "JuiceBarStrip", Native.WS_CHILD | Native.WS_CLIPSIBLINGS,
                Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW, taskbar.Handle, Native.CS_DBLCLKS);
        }

        public bool IsAlive => Handle != IntPtr.Zero && Native.IsWindow(Handle) && Native.IsWindow(_taskbar.Handle);

        public void Update(Anchor? anchor)
        {
            if (!Native.GetWindowRect(_taskbar.Handle, out RECT tb) || tb.Height <= 0 || tb.Height > tb.Width) { Hide(); return; }

            // On the primary taskbar the tray window moves immediately when icons change.
            int trayLeft = int.MaxValue;
            if (_taskbar.IsPrimary &&
                Native.FindWindowExW(_taskbar.Handle, IntPtr.Zero, "TrayNotifyWnd", null) is var tray && tray != IntPtr.Zero &&
                Native.GetWindowRect(tray, out RECT tr))
            {
                trayLeft = tr.Left;
                if (trayLeft != _lastTrayLeft)
                {
                    if (_lastTrayLeft != int.MinValue) _owner.ScheduleAnchorScan(250);
                    _lastTrayLeft = trayLeft;
                }
            }

            // Fallbacks until UI Automation reports: the tray window on the primary taskbar, or the
            // clock's usual width on secondary taskbars.
            int right, left;
            if (anchor is Anchor a) { right = Math.Min(a.Right, trayLeft); left = a.Left; }
            else if (trayLeft != int.MaxValue) { right = trayLeft; left = tb.Left; }
            else { right = tb.Right - (int)(120 * tb.Height / 48f); left = tb.Left; }

            var devices = _owner.Visible;
            bool contentChanged = _rendered.Version != _owner.DevicesVersion ||
                _rendered.Layout != _owner.Settings.Layout || _rendered.Style != _owner.Settings.Style;
            bool wasHovered = !_dragging && contentChanged && _hover >= 0;
            if (_dragging) _hover = _dragTarget;
            else if (contentChanged) _hover = -1;

            var key = (Version: _owner.DevicesVersion, Style: _owner.Settings.Style, Layout: _owner.Settings.Layout,
                Light: _owner.Light, Height: tb.Height, Hover: _hover, Active: _flash);
            Bitmap? fresh = null;
            List<Cell>? freshCells = null;
            if (key != _rendered)
            {
                var result = StripRenderer.Render(devices, key.Style, key.Layout, tb.Height, key.Light, _hover, _flash);
                fresh = result.Bitmap;
                freshCells = result.Cells;
            }

            int width = fresh?.Width ?? _width;
            int x = right - tb.Left - width - (int)(2 * tb.Height / 48f);
            if (x + tb.Left < left + (int)(4 * tb.Height / 48f))
            {
                fresh?.Dispose();
                Hide();
                return;
            }

            if (fresh is not null)
            {
                using (fresh)
                {
                    _cells = freshCells!;
                    _width = width;
                    _rendered = key;
                    if (x != _x || !_visible)
                    {
                        Native.SetWindowPos(Handle, IntPtr.Zero, x, 0, _width, tb.Height, Native.SWP_NOACTIVATE | Native.SWP_NOZORDER);
                        _x = x;
                    }
                    SetImage(fresh);
                }
            }

            if (x != _x || !_visible || Native.GetWindow(_taskbar.Handle, Native.GW_CHILD) != Handle)
            {
                Native.SetWindowPos(Handle, IntPtr.Zero, x, 0, _width, tb.Height, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
                _x = x;
                _visible = true;
            }

            if (wasHovered)
            {
                int hit = Native.GetCursorPos(out POINT pt) && Native.ScreenToClient(Handle, ref pt) &&
                    pt.X >= 0 && pt.X < _width && pt.Y >= 0 && pt.Y < tb.Height
                    ? HitTest(pt.X, pt.Y)
                    : -1;
                if (hit >= 0) SetHover(hit);
                else _owner.HideTip();
            }
        }

        private void Hide()
        {
            if (Handle != IntPtr.Zero) Native.KillTimer(Handle, (UIntPtr)TimerFlash);
            if (_hover >= 0) { _hover = -1; _owner.HideTip(); }
            _flash = -1;
            _pressIndex = -1;
            _dragging = false;
            _tracking = false;
            if (!_visible) return;
            Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_HIDEWINDOW);
            _visible = false;
            _x = int.MinValue;
        }

        private void SetImage(Bitmap bmp) => Layered.Apply(Handle, bmp, null);

        public void Destroy() => DestroyHandle();

        private void RefreshVisual() => Update(_owner._anchors.TryGetValue(_taskbar.Handle, out var a) ? a : null);

        private int HitTest(IntPtr lParam) =>
            HitTest((short)(lParam.ToInt64() & 0xFFFF), (short)((lParam.ToInt64() >> 16) & 0xFFFF));

        private int HitTest(int x, int y)
        {
            int index = _cells.FindIndex(c => c.Bounds.Contains(x, y));
            // Between stacked rows, fall back to the nearest cell in that column.
            if (index >= 0) return index;
            return _cells.Select((c, i) => (c, i)).Where(t => x >= t.c.Bounds.Left && x < t.c.Bounds.Right)
                .OrderBy(t => Math.Abs(y - (t.c.Bounds.Top + t.c.Bounds.Height / 2))).Select(t => t.i).DefaultIfEmpty(-1).First();
        }

        private bool PastCellMidpoint(int x, int y, Rectangle targetBounds, int from, int to)
        {
            var cur = _cells[from].Bounds;
            if (cur.Left == targetBounds.Left)
                return to < from ? y <= targetBounds.Top + targetBounds.Height / 2 : y >= targetBounds.Top + targetBounds.Height / 2;
            return to < from ? x <= targetBounds.Left + targetBounds.Width / 2 : x >= targetBounds.Left + targetBounds.Width / 2;
        }

        private void SetHover(int index)
        {
            if (index == _hover) return;
            _hover = index;
            RefreshVisual();
            if (!_visible || _hover < 0 || _hover >= _cells.Count) { _owner.HideTip(); return; }
            var cell = _cells[_hover];
            Native.GetWindowRect(_taskbar.Handle, out RECT tb);
            Native.GetWindowRect(Handle, out RECT me);
            string text = cell.Device is { } d ? _owner.Describe(d) : _owner.IdleText;
            _owner.ShowTip(text, me.Left + cell.Bounds.X + cell.Bounds.Width / 2, tb);
        }

        protected override IntPtr? WndProc(uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case Native.WM_MOUSEACTIVATE:
                    return Native.MA_NOACTIVATE;
                case Native.WM_LBUTTONDOWN:
                    int down = HitTest(lParam);
                    if (down >= 0 && down < _cells.Count && _cells[down].Device is not null)
                    {
                        _pressIndex = down;
                        _dragTarget = down;
                        _pressPt = new POINT { X = (short)(lParam.ToInt64() & 0xFFFF), Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF) };
                        _dragging = false;
                        Native.SetCapture(Handle);
                    }
                    return IntPtr.Zero;
                case Native.WM_LBUTTONDBLCLK:
                    if (_pressIndex >= 0) { _pressIndex = -1; _dragging = false; Native.ReleaseCapture(); }
                    if (_flash >= 0) { Native.KillTimer(Handle, (UIntPtr)TimerFlash); _flash = -1; RefreshVisual(); }
                    OpenBluetoothSettings();
                    return IntPtr.Zero;
                case Native.WM_LBUTTONUP:
                    if (_pressIndex >= 0)
                    {
                        int clicked = _pressIndex;
                        bool wasDragging = _dragging;
                        _pressIndex = -1;
                        _dragging = false;
                        Native.ReleaseCapture();
                        if (wasDragging) _owner.SaveOrder();
                        else
                        {
                            _flash = clicked;
                            Native.SetTimer(Handle, (UIntPtr)TimerFlash, 180, IntPtr.Zero);
                            RefreshVisual();
                            _owner.ForcePoll();
                        }
                    }
                    return IntPtr.Zero;
                case Native.WM_CAPTURECHANGED:
                    if (_pressIndex >= 0)
                    {
                        bool wasDragging = _dragging;
                        _pressIndex = -1;
                        _dragging = false;
                        if (wasDragging) _owner.SaveOrder();
                    }
                    return IntPtr.Zero;
                case Native.WM_TIMER when (int)wParam == TimerFlash:
                    Native.KillTimer(Handle, (UIntPtr)TimerFlash);
                    if (_flash >= 0) { _flash = -1; RefreshVisual(); }
                    return IntPtr.Zero;
                case Native.WM_MOUSEMOVE:
                    if (!_tracking)
                    {
                        var tme = new TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = Native.TME_LEAVE, hwndTrack = Handle };
                        _tracking = Native.TrackMouseEvent(ref tme);
                    }
                    int mx = (short)(lParam.ToInt64() & 0xFFFF), my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    if (_pressIndex >= 0)
                    {
                        float s = Math.Max(1, _rendered.Height) / 48f;
                        if (!_dragging && (Math.Abs(mx - _pressPt.X) >= 6 * s || Math.Abs(my - _pressPt.Y) >= 6 * s))
                        {
                            _dragging = true;
                            _owner.HideTip();
                        }
                        if (_dragging)
                        {
                            int target = HitTest(mx, my);
                            if (target >= 0 && target < _cells.Count && _cells[target].Device is not null &&
                                target != _dragTarget && PastCellMidpoint(mx, my, _cells[target].Bounds, _dragTarget, target))
                            {
                                int from = _dragTarget;
                                _dragTarget = target;
                                _hover = target;
                                _owner.ReorderVisible(from, target);
                            }
                        }
                        return IntPtr.Zero;
                    }
                    SetHover(HitTest(mx, my));
                    return IntPtr.Zero;
                case Native.WM_MOUSELEAVE:
                    _tracking = false;
                    if (_pressIndex < 0) SetHover(-1);
                    return IntPtr.Zero;
                case Native.WM_RBUTTONUP:
                    _owner.ShowMenu();
                    return IntPtr.Zero;
            }
            return null;
        }
    }
}
