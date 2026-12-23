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
    private readonly Flyout _flyout;
    private readonly SettingsMenu _menu;
    private readonly TrayIcon _tray;
    private readonly BatteryTracker _tracker = new();
    private readonly HashSet<string> _alerted = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _seenCharging = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _fullAlerted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<(BtDevice Device, bool FullCharge)> _alertQueue = new();
    private readonly Settings _settings = Settings.Load();
    private List<BtDevice> _devices = new();
    private int _devicesVersion;
    private DwmBackdrop.ThemeSnapshot _theme = DwmBackdrop.ReadTheme();
    private bool _light = StripRenderer.TaskbarIsLight();
    private int _themeVersion;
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
        _tooltip = new Tooltip(Handle);
        _alert = new AlertBanner(Handle) { OnDismissed = PumpAlerts };
        _flyout = new Flyout(this);
        _menu = new SettingsMenu(this);
        _tray = new TrayIcon(Handle);
        if (_settings.Monitor == Settings.TrayOnlyMonitor && !_settings.TrayIcon) _settings.TrayIcon = true;
        // Initialize timer before registering power/session notifications, which can fire immediately.
        _anchorTimer = new System.Threading.Timer(_ => ScanAnchors(), null, Timeout.Infinite, Timeout.Infinite);
        _shellHookRegistered = Native.RegisterShellHookWindow(Handle);
        _wtsRegistered = Native.WTSRegisterSessionNotification(Handle, Native.NOTIFY_FOR_THIS_SESSION);
        _powerNotify = Native.RegisterPowerSettingNotification(Handle, Native.GuidConsoleDisplayState, Native.DEVICE_NOTIFY_WINDOW_HANDLE);
        if (!Paused)
        {
            Native.SetTimer(Handle, (UIntPtr)TimerLayout, 1000, IntPtr.Zero);
            Native.SetTimer(Handle, (UIntPtr)TimerPoll, 30_000, IntPtr.Zero);
            Layout();
            _anchorTimer.Change(0, _shellHookRegistered ? 15_000 : 3_000);
            Poll();
        }
        else Layout();
    }

    public Settings Settings => _settings;
    public bool Light => _light;
    public int ThemeVersion => _themeVersion;
    public int DevicesVersion => _devicesVersion;
    public IReadOnlyList<BtDevice> Visible { get; private set; } = Array.Empty<BtDevice>();
    public IReadOnlyList<BtDevice> AllDevices => _devices;
    public IReadOnlyList<Taskbar> Taskbars => _taskbars;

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
            CheckAlerts();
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
        _flyout.Refresh();
        _menu.Refresh();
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
        _flyout.Refresh();
        _menu.Refresh();
    }

    public void SaveOrder() => _settings.Save();

    private void CheckAlerts()
    {
        int threshold = _settings.EffectiveLowBatteryThreshold;
        foreach (var d in _devices)
        {
            bool hidden = IsHidden(d);
            if (AlertBanner.UpdateAlertState(d, threshold, hidden, _alerted) &&
                !_alertQueue.Any(q => !q.FullCharge && string.Equals(q.Device.Address, d.Address, StringComparison.OrdinalIgnoreCase)))
                _alertQueue.Enqueue((d, false));
            if (AlertBanner.UpdateFullChargeState(d, _settings.FullChargeAlerts, hidden, _seenCharging, _fullAlerted) &&
                !_alertQueue.Any(q => q.FullCharge && string.Equals(q.Device.Address, d.Address, StringComparison.OrdinalIgnoreCase)))
                _alertQueue.Enqueue((d, true));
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

        _alert.Show(next.Device, rightEdgeX, above ? tb.Top - gap : tb.Bottom + gap, above, scale, _light, screen,
            next.FullCharge, _settings.Backdrop);
    }

    private static bool Showable(BtDevice d) => (d.Connected && d.Battery is not null) || d.Plugged;

    public string? FormatEta(BtDevice d) => _tracker.TryFormatEstimate(d);

    public void ToggleTrayIcon()
    {
        _settings.TrayIcon = !_settings.TrayIcon;
        if (!_settings.TrayIcon && _settings.Monitor == Settings.TrayOnlyMonitor)
            _settings.Monitor = Settings.PrimaryMonitor;
        _settings.Save();
        _tray.Sync(_settings.TrayIcon, TrayTip());
        Layout();
        ScheduleAnchorScan(250);
    }

    public void ToggleFullChargeAlerts()
    {
        _settings.FullChargeAlerts = !_settings.FullChargeAlerts;
        _settings.Save();
        if (!_settings.FullChargeAlerts) _fullAlerted.Clear();
        else CheckAlerts();
    }

    public void ToggleStripGlassPlate()
    {
        _settings.StripGlassPlate = !_settings.StripGlassPlate;
        _settings.Save();
        Layout();
    }

    public void SetBackdrop(BackdropStyle style)
    {
        _settings.Backdrop = style;
        _settings.Save();
    }

    public void SetStripOpacity(int pct)
    {
        _settings.StripOpacity = pct;
        _settings.Save();
        Layout();
    }

    public void SetLowBatteryThreshold(int threshold)
    {
        if (threshold <= 0)
        {
            _settings.LowBatteryAlerts = false;
            _alerted.Clear();
            _settings.Save();
            _alertQueue.Clear();
            _alert.Hide();
            return;
        }
        _settings.LowBatteryAlerts = true;
        _settings.LowBatteryThreshold = threshold;
        _alerted.Clear();
        _settings.Save();
        CheckAlerts();
    }

    public void SetStyle(DisplayStyle style)
    {
        _settings.Style = style;
        _settings.Save();
        Layout();
    }

    public void SetLayout(StripLayout layout)
    {
        _settings.Layout = layout;
        _settings.Save();
        Layout();
    }

    public void SetMonitor(string monitor)
    {
        _settings.Monitor = monitor;
        if (monitor == Settings.TrayOnlyMonitor) _settings.TrayIcon = true;
        _settings.Save();
        _tray.Sync(_settings.TrayIcon, TrayTip());
        Layout();
        TriggerAnchorScan();
    }

    public void SetFlyoutMode(FlyoutMode mode)
    {
        _settings.Flyout = mode;
        _settings.Save();
    }

    public void ToggleDeviceHidden(string address)
    {
        if (_settings.Hidden.Contains(address, StringComparer.OrdinalIgnoreCase))
            _settings.Hidden.RemoveAll(x => string.Equals(x, address, StringComparison.OrdinalIgnoreCase));
        else
            _settings.Hidden.Add(address);
        _settings.Save();
        RecomputeVisible();
    }

    public void SetDeviceIcon(string address, DeviceIcon icon)
    {
        _settings.SetIcon(address, icon);
        _settings.Save();
        RecomputeVisible();
    }

    public void ResetOrder()
    {
        _settings.Order.Clear();
        _settings.Save();
        RecomputeVisible();
    }

    private IntPtr ResolveTaskbar(IntPtr? taskbarHwnd) =>
        taskbarHwnd is IntPtr h && h != IntPtr.Zero && Native.IsWindow(h)
            ? h
            : (_taskbars.FirstOrDefault(t => t.IsPrimary) ?? _taskbars.FirstOrDefault())?.Handle ?? IntPtr.Zero;

    private void ToggleFlyout(POINT? anchor, IntPtr? taskbarHwnd = null)
    {
        IntPtr tbHwnd = ResolveTaskbar(taskbarHwnd);
        if (tbHwnd == IntPtr.Zero || !Native.GetWindowRect(tbHwnd, out RECT tb) || tb.Height <= 0)
        {
            ShowMenu(anchor, taskbarHwnd);
            return;
        }
        _tooltip.Hide();
        _menu.Hide();
        _flyout.Toggle(anchor, tbHwnd, tb, Monitors.Bounds(tb));
    }

    public bool PopupVisible => _flyout.IsVisible || _menu.IsVisible;
    public void HideFlyout() => _flyout.Hide();

    public bool IsHidden(BtDevice d) => _settings.Hidden.Contains(d.Address, StringComparer.OrdinalIgnoreCase);

    public bool IsSelectedTaskbar(Taskbar t) => Selected(t);

    public string IdleText => _devices.Any(Showable)
        ? "All devices turned off"
        : "No Bluetooth devices connected";

    private string TrayTip() => TrayIcon.FormatTooltip(Visible, IdleText);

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
        Settings.TrayOnlyMonitor => false,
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
        _tray.Sync(_settings.TrayIcon, TrayTip());
    }

    private void Rebuild(bool taskbarCreated = false)
    {
        _refused.Clear();
        _anchors = new();
        foreach (var s in _strips.Values) s.Destroy();
        _strips.Clear();
        _tooltip.Hide();
        _flyout.Hide();
        _menu.Hide();
        if (taskbarCreated) _tray.OnTaskbarCreated(_settings.TrayIcon, TrayTip());
        else _tray.RefreshIcon(_settings.TrayIcon, TrayTip());
        Layout();
        TriggerAnchorScan();
    }

    public void ShowTip(BtDevice? device, int centerX, RECT taskbar)
    {
        var screen = Monitors.Bounds(taskbar);
        bool above = taskbar.Top > screen.Top + screen.Height / 2;
        int gap = (int)(8 * taskbar.Height / 48f);
        string? eta = device is not null ? _tracker.TryFormatEstimate(device) : null;
        _tooltip.Show(device, IdleText, eta, centerX, above ? taskbar.Top - gap : taskbar.Bottom + gap, above,
            taskbar.Height / 48f, _light, screen, _settings.Backdrop);
    }

    public void HideTip() => _tooltip.Hide();

    public static void OpenBluetoothSettings() => OpenUrl("ms-settings:bluetooth");

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private void OnPreferenceChanged()
    {
        var theme = DwmBackdrop.ReadTheme();
        if (theme == _theme) return;
        _theme = theme;
        _light = theme.Light;
        _themeVersion++;
        Layout();
        _flyout.Refresh();
        _menu.Refresh();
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
            _flyout.Hide();
            _menu.Hide();
        }
        else
        {
            if (_exiting || Handle == IntPtr.Zero) return;
            _tracker.ResetGaps();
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
            Rebuild(taskbarCreated: true);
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
            case TrayIcon.WM_TRAY:
                uint trayEvent = (uint)(lParam.ToInt64() & 0xFFFF);
                if (trayEvent is Native.WM_CONTEXTMENU or Native.NIN_SELECT or Native.NIN_KEYSELECT)
                {
                    var pt = new POINT { X = (short)(wParam.ToInt64() & 0xFFFF), Y = (short)((wParam.ToInt64() >> 16) & 0xFFFF) };
                    POINT? anchor = pt.X != 0 || pt.Y != 0 ? pt : null;
                    if (trayEvent == Native.WM_CONTEXTMENU || _settings.Flyout == FlyoutMode.Off)
                        ShowMenu(anchor);
                    else
                        ToggleFlyout(anchor);
                }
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
                _tracker.ResetGaps();
                Poll();
                if (!Paused) Native.SetTimer(Handle, (UIntPtr)TimerDeviceChange, 3000, IntPtr.Zero);
                break;
        }
        return null;
    }

    public void ShowMenu(POINT? anchor = null, IntPtr? taskbarHwnd = null)
    {
        IntPtr tbHwnd = ResolveTaskbar(taskbarHwnd);
        if (tbHwnd == IntPtr.Zero || !Native.GetWindowRect(tbHwnd, out RECT tb) || tb.Height <= 0) return;
        _tooltip.Hide();
        _flyout.Hide();
        _menu.Show(anchor, tb, Monitors.Bounds(tb));
    }

    public static int DisplayNumber(string deviceName)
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
        _tray.Dispose();
        _menu.DestroyHandle();
        _flyout.DestroyHandle();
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
        private (int Version, DisplayStyle Style, StripLayout Layout, bool Light, int ThemeVersion, int Height, int Hover, int Active, bool GlassPlate, byte Alpha) _rendered = (-1, default, default, false, -1, 0, -1, -1, false, 255);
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
            if (devices.Count == 0 && _owner.Settings.TrayIcon)
            {
                Hide();
                return;
            }
            bool contentChanged = _rendered.Version != _owner.DevicesVersion ||
                _rendered.Layout != _owner.Settings.Layout || _rendered.Style != _owner.Settings.Style;
            bool wasHovered = !_dragging && contentChanged && _hover >= 0;
            if (_dragging) _hover = _dragTarget;
            else if (contentChanged) _hover = -1;

            var key = (Version: _owner.DevicesVersion, Style: _owner.Settings.Style, Layout: _owner.Settings.Layout,
                Light: _owner.Light, ThemeVersion: _owner.ThemeVersion, Height: tb.Height, Hover: _hover, Active: _flash,
                GlassPlate: _owner.Settings.StripGlassPlate, Alpha: _owner.Settings.EffectiveStripAlpha);
            Bitmap? fresh = null;
            List<Cell>? freshCells = null;
            if (key != _rendered)
            {
                var result = StripRenderer.Render(devices, key.Style, key.Layout, tb.Height, key.Light, _hover, _flash, key.GlassPlate);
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
                    SetImage(fresh, key.Alpha);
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

        private void SetImage(Bitmap bmp, byte alpha) => Layered.Apply(Handle, bmp, null, alpha);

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
            if (!_visible || _hover < 0 || _hover >= _cells.Count || _owner.PopupVisible) { _owner.HideTip(); return; }
            var cell = _cells[_hover];
            Native.GetWindowRect(_taskbar.Handle, out RECT tb);
            Native.GetWindowRect(Handle, out RECT me);
            _owner.ShowTip(cell.Device, me.Left + cell.Bounds.X + cell.Bounds.Width / 2, tb);
        }

        protected override IntPtr? WndProc(uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case Native.WM_MOUSEACTIVATE:
                    return Native.MA_NOACTIVATE;
                case Native.WM_LBUTTONDOWN:
                    int down = HitTest(lParam);
                    if (down >= 0 && down < _cells.Count && (_cells[down].Device is not null || _owner.Settings.Flyout != FlyoutMode.Off))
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
                    _owner.HideFlyout();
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
                        else if (_owner.Settings.Flyout != FlyoutMode.Off)
                        {
                            POINT? anchor = Native.GetWindowRect(Handle, out RECT me)
                                ? new POINT { X = (me.Left + me.Right) / 2, Y = me.Top }
                                : null;
                            _owner.ToggleFlyout(anchor, _taskbar.Handle);
                        }
                        else if (clicked < _cells.Count && _cells[clicked].Device is not null)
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
                        if (_pressIndex < _cells.Count && _cells[_pressIndex].Device is not null)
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
                    POINT? rAnchor = Native.GetWindowRect(Handle, out RECT rme)
                        ? new POINT { X = (rme.Left + rme.Right) / 2, Y = rme.Top }
                        : null;
                    _owner.ShowMenu(rAnchor, _taskbar.Handle);
                    return IntPtr.Zero;
            }
            return null;
        }
    }
}
