namespace JuiceBar;

// Optional system tray icon driven directly by Shell_NotifyIconW (no WinForms/WPF).
internal sealed unsafe class TrayIcon : IDisposable
{
    public const uint WM_TRAY = 0x8002; // WM_APP + 2
    private const uint IconId = 1;
    private const int MaxTipChars = 127;

    private readonly IntPtr _hwnd;
    private IntPtr _icon;
    private bool _added, _ownsIcon;
    private string _tip = "";

    public TrayIcon(IntPtr hwnd) => _hwnd = hwnd;

    public void Sync(bool enabled, string tip)
    {
        if (!enabled)
        {
            Remove();
            return;
        }
        tip = Truncate(tip, MaxTipChars);
        if (!_added) Add(tip);
        else if (tip != _tip) UpdateTip(tip);
    }

    public void OnTaskbarCreated(bool enabled, string tip)
    {
        _added = false;
        _tip = "";
        ReloadIcon();
        Sync(enabled, tip);
    }

    public void RefreshIcon(bool enabled, string tip)
    {
        ReloadIcon();
        if (!enabled)
        {
            Remove();
            return;
        }
        tip = Truncate(tip, MaxTipChars);
        if (!_added)
        {
            Add(tip);
            return;
        }
        var data = CreateData(Native.NIF_ICON | Native.NIF_TIP | Native.NIF_SHOWTIP);
        data.hIcon = _icon;
        WriteTip(ref data, tip);
        if (Native.Shell_NotifyIconW(Native.NIM_MODIFY, ref data)) _tip = tip;
    }

    public void Remove()
    {
        if (!_added) return;
        var data = CreateData(0);
        Native.Shell_NotifyIconW(Native.NIM_DELETE, ref data);
        _added = false;
        _tip = "";
    }

    public static string FormatTooltip(IReadOnlyList<BtDevice> devices, string idleText)
    {
        if (devices.Count == 0) return Truncate($"Juice Bar\n{idleText}", MaxTipChars);

        string tip = "Juice Bar";
        for (int i = 0; i < devices.Count; i++)
        {
            var d = devices[i];
            string line = d.BatteryDetails is string det ? $"{d.Name}: {det}"
                : d.Battery is int b ? $"{d.Name}: {b}%" : $"{d.Name}: plugged in";
            int remaining = devices.Count - i - 1;
            string suffix = remaining > 0 ? $"\n+{remaining} more" : "";
            if (tip.Length + 1 + line.Length + suffix.Length <= MaxTipChars)
            {
                tip += "\n" + line;
                continue;
            }
            if (i == 0) return Truncate($"{tip}\n{line}", MaxTipChars);
            string more = $"\n+{devices.Count - i} more";
            if (tip.Length + more.Length <= MaxTipChars) tip += more;
            break;
        }
        return tip;
    }

    private void Add(string tip)
    {
        if (_hwnd == IntPtr.Zero) return;
        EnsureIcon();
        // Register with the clean app name so Windows 11 Taskbar Settings records InitialTooltip = "Juice Bar".
        var data = CreateData(Native.NIF_MESSAGE | Native.NIF_ICON | Native.NIF_TIP | Native.NIF_SHOWTIP);
        data.uCallbackMessage = WM_TRAY;
        data.hIcon = _icon;
        WriteTip(ref data, "Juice Bar");
        if (!Native.Shell_NotifyIconW(Native.NIM_ADD, ref data)) return;

        var ver = CreateData(0);
        ver.uVersion = Native.NOTIFYICON_VERSION_4;
        Native.Shell_NotifyIconW(Native.NIM_SETVERSION, ref ver);
        _added = true;
        _tip = "Juice Bar";
        if (tip != _tip) UpdateTip(tip);
    }

    private void UpdateTip(string tip)
    {
        var data = CreateData(Native.NIF_TIP | Native.NIF_SHOWTIP);
        WriteTip(ref data, tip);
        if (Native.Shell_NotifyIconW(Native.NIM_MODIFY, ref data)) _tip = tip;
    }

    private void EnsureIcon()
    {
        if (_icon == IntPtr.Zero) (_icon, _ownsIcon) = LoadAppIcon();
    }

    private void ReloadIcon()
    {
        var (fresh, owns) = LoadAppIcon();
        if (fresh == IntPtr.Zero) return;
        if (_icon != IntPtr.Zero && _ownsIcon) Native.DestroyIcon(_icon);
        _icon = fresh;
        _ownsIcon = owns;
    }

    private static (IntPtr Icon, bool Owned) LoadAppIcon()
    {
        int cx = Native.GetSystemMetrics(Native.SM_CXSMICON);
        int cy = Native.GetSystemMetrics(Native.SM_CYSMICON);
        if (cx <= 0) cx = 16;
        if (cy <= 0) cy = 16;
        IntPtr icon = Native.LoadImageW(Native.GetModuleHandleW(null), Native.IDI_APPLICATION,
            Native.IMAGE_ICON, cx, cy, Native.LR_DEFAULTCOLOR);
        if (icon != IntPtr.Zero) return (icon, true);
        return (Native.LoadImageW(IntPtr.Zero, Native.IDI_APPLICATION,
            Native.IMAGE_ICON, cx, cy, Native.LR_SHARED), false);
    }

    private NOTIFYICONDATAW CreateData(uint flags) => new()
    {
        cbSize = (uint)sizeof(NOTIFYICONDATAW),
        hWnd = _hwnd,
        uID = IconId,
        uFlags = flags,
    };

    private static void WriteTip(ref NOTIFYICONDATAW data, string text)
    {
        int len = Math.Min(text.Length, MaxTipChars);
        fixed (char* dst = data.szTip)
        {
            for (int i = 0; i < len; i++) dst[i] = text[i];
            dst[len] = '\0';
        }
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)] + "\u2026";

    public void Dispose()
    {
        Remove();
        if (_icon != IntPtr.Zero && _ownsIcon) Native.DestroyIcon(_icon);
        _icon = IntPtr.Zero;
        _ownsIcon = false;
    }
}
