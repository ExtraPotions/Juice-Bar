using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace JuiceBar;

// Interactive Windows 11 Fluent flyout anchored above the tray/taskbar. Follows Windows theme
// automatically, uses native DWM Acrylic/Mica/Solid backdrops, rounded rectangles, and toggle switches.
internal sealed class Flyout : Win32Window
{
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x8;

    private enum HitKind
    {
        None, Device, Refresh, Bluetooth, Menu, Exit,
        ToggleTray, ToggleFullCharge, ToggleGlassPlate, ToggleStartup,
        Backdrop, Opacity, LowAlert,
    }

    private readonly record struct HitItem(Rectangle Bounds, HitKind Kind, int Arg = 0);

    private readonly Controller _owner;
    private readonly List<HitItem> _hits = new();
    private Bitmap? _surface;
    private bool _visible, _tracking, _suppressDeactivate;
    private int _hover = -1;
    private long _closedAtMs;
    private POINT _anchor;
    private IntPtr _taskbarHwnd;
    private RECT _taskbar, _screen;
    private float _scale = 1f;

    public bool IsVisible => _visible;

    public Flyout(Controller owner)
    {
        _owner = owner;
        Create("JuiceBarFlyout", "JuiceBarFlyout", WS_POPUP, WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW, owner.Handle);
    }

    public void Toggle(POINT? anchor, IntPtr taskbarHwnd, RECT taskbar, RECT screen)
    {
        if (_visible)
        {
            Hide();
            return;
        }
        // Ignore an immediate click that just dismissed this flyout via WM_ACTIVATE.
        if (Environment.TickCount64 - _closedAtMs < 300) return;

        _taskbarHwnd = taskbarHwnd;
        _taskbar = taskbar;
        _screen = screen;
        _scale = Math.Max(1f, taskbar.Height / 48f);
        if (anchor is POINT a && (a.X != 0 || a.Y != 0)) _anchor = a;
        else Native.GetCursorPos(out _anchor);

        _hover = -1;
        _suppressDeactivate = true;
        try
        {
            RenderAndPlace(show: true);
            Native.SetForegroundWindow(Handle);
        }
        finally { _suppressDeactivate = false; }
    }

    public void Refresh()
    {
        if (!_visible) return;
        RenderAndPlace(show: false);
    }

    public void Hide()
    {
        if (!_visible) return;
        _visible = false;
        _tracking = false;
        _hover = -1;
        _closedAtMs = Environment.TickCount64;
        Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_HIDEWINDOW);
        _surface?.Dispose();
        _surface = null;
        _hits.Clear();
    }

    private void RenderAndPlace(bool show)
    {
        bool light = _owner.Light;
        var s = _owner.Settings;
        bool transparent = DwmBackdrop.Apply(Handle, s.Backdrop, light, smallCorner: false);

        var bmp = Render(light, transparent);
        _surface?.Dispose();
        _surface = bmp;

        float sc = _scale;
        int gap = (int)(8 * sc), margin = (int)(10 * sc);
        bool above = _taskbar.Top > _screen.Top + _screen.Height / 2;
        int edgeY = above ? _taskbar.Top - gap : _taskbar.Bottom + gap;

        int maxX = Math.Max(_screen.Left + margin, _screen.Right - bmp.Width - margin);
        int maxY = Math.Max(_screen.Top + margin, _screen.Bottom - bmp.Height - margin);
        int x = Math.Clamp(_anchor.X - bmp.Width / 2, _screen.Left + margin, maxX);
        int y = Math.Clamp(above ? edgeY - bmp.Height : edgeY, _screen.Top + margin, maxY);

        uint flags = show ? Native.SWP_SHOWWINDOW : Native.SWP_NOACTIVATE;
        Native.SetWindowPos(Handle, new IntPtr(-1) /* HWND_TOPMOST */, x, y, bmp.Width, bmp.Height, flags);
        if (show) _visible = true;
        Native.InvalidateRect(Handle, IntPtr.Zero, false);
    }

    private Bitmap Render(bool light, bool transparent)
    {
        _hits.Clear();
        float s = _scale;
        var settings = _owner.Settings;
        bool showSettings = settings.Flyout == FlyoutMode.Settings;
        var devices = _owner.Visible;

        int pad = (int)MathF.Round(12 * s);
        int width = (int)MathF.Round(296 * s);
        int innerW = width - pad * 2;
        int rowGap = (int)MathF.Round(6 * s);
        int devRowH = (int)MathF.Round(34 * s);
        int toggleH = (int)MathF.Round(26 * s);
        int segH = (int)MathF.Round(24 * s);
        int btnH = (int)MathF.Round(28 * s);
        int divGap = (int)MathF.Round(10 * s);

        // Compute total height from layout items.
        int y = pad;
        int devCount = Math.Max(1, devices.Count);
        int devBlockH = devices.Count == 0
            ? (int)MathF.Round(30 * s)
            : devCount * devRowH + (devCount - 1) * rowGap;
        y += devBlockH;

        if (showSettings)
        {
            y += divGap + 1 + divGap; // divider
            y += 4 * toggleH + 3 * (int)MathF.Round(4 * s); // 4 switches
            y += (int)MathF.Round(8 * s);
            y += 3 * segH + 2 * (int)MathF.Round(6 * s); // Backdrop, Opacity, Low alert
        }

        y += divGap + 1 + divGap; // footer divider
        y += btnH + pad;
        int height = y;

        var bmp = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        Color bg = DwmBackdrop.SurfaceBase(light);
        Color fg = light ? Color.FromArgb(26, 26, 26) : Color.FromArgb(244, 244, 245);
        Color muted = Color.FromArgb(light ? 130 : 150, fg);
        Color divColor = light ? Color.FromArgb(26, 0, 0, 0) : Color.FromArgb(30, 255, 255, 255);
        Color hoverBg = light ? Color.FromArgb(16, 0, 0, 0) : Color.FromArgb(22, 255, 255, 255);
        Color btnBg = light ? Color.FromArgb(14, 0, 0, 0) : Color.FromArgb(20, 255, 255, 255);
        Color btnHoverBg = light ? Color.FromArgb(26, 0, 0, 0) : Color.FromArgb(36, 255, 255, 255);
        Color btnBorder = light ? Color.FromArgb(26, 0, 0, 0) : Color.FromArgb(32, 255, 255, 255);
        Color trackBg = Color.FromArgb(light ? 34 : 42, fg);
        Color accent = DwmBackdrop.Accent(light);
        Color accentFg = DwmBackdrop.AccentForeground(accent);

        g.Clear(transparent ? Color.FromArgb(0, 0, 0, 0) : bg);

        using var glyphFont = new Font(StripRenderer.GlyphFamilyName, 14 * s, GraphicsUnit.Pixel);
        using var nameFont = new Font(StripRenderer.TextFamilyName, 12.5f * s, GraphicsUnit.Pixel);
        using var pctFont = new Font(StripRenderer.TextFamilyName, 12.5f * s, GraphicsUnit.Pixel);
        using var smallFont = new Font(StripRenderer.TextFamilyName, 11.5f * s, GraphicsUnit.Pixel);
        using var leftFmt = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
            Trimming = StringTrimming.EllipsisCharacter,
        };
        using var rightFmt = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Far,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        };
        using var centerFmt = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        };
        using var fgBrush = new SolidBrush(fg);
        using var mutedBrush = new SolidBrush(muted);
        using var divPen = new Pen(divColor, 1);

        int AddHit(Rectangle rect, HitKind kind, int arg = 0)
        {
            int idx = _hits.Count;
            _hits.Add(new HitItem(rect, kind, arg));
            return idx;
        }

        int curY = pad;
        if (devices.Count == 0)
        {
            g.DrawString(_owner.IdleText, nameFont, mutedBrush, new RectangleF(pad, curY, innerW, devBlockH), centerFmt);
            curY += devBlockH;
        }
        else
        {
            for (int i = 0; i < devices.Count; i++)
            {
                var d = devices[i];
                var rowRect = new Rectangle(pad, curY, innerW, devRowH);
                int idx = AddHit(rowRect, HitKind.Device, i);
                if (idx == _hover)
                {
                    using var p = StripRenderer.RoundRect(rowRect, 5 * s);
                    using var b = new SolidBrush(hoverBg);
                    g.FillPath(b, p);
                }

                float rx = rowRect.X + 6 * s;
                float topH = 20 * s;
                float topCy = rowRect.Y + 3 * s + topH / 2f;
                float glyphBox = 14 * s;
                g.DrawString(StripRenderer.Glyph(d), glyphFont, fgBrush,
                    new RectangleF(rx - glyphBox, topCy - glyphBox, glyphBox * 3, glyphBox * 2), centerFmt);

                string valText = d.BatteryDetails ?? (d.Battery is int bv ? $"{bv}%" : "\u2014");
                string? eta = _owner.FormatEta(d);
                if (eta is not null) valText = $"{valText} \u00B7 {eta}";
                float valW = g.MeasureString(valText, pctFont, PointF.Empty, leftFmt).Width + 6 * s;
                float valX = rowRect.Right - 6 * s - valW;

                bool bolt = d.Plugged || d.Charging;
                float boltW = bolt ? 10 * s : 0;
                float nameX = rx + glyphBox + 7 * s;
                float nameW = Math.Max(20 * s, valX - nameX - boltW - 4 * s);
                g.DrawString(d.Name, nameFont, fgBrush, new RectangleF(nameX, rowRect.Y + 3 * s, nameW, topH), leftFmt);

                if (bolt)
                {
                    float measuredNameW = Math.Min(nameW, g.MeasureString(d.Name, nameFont, PointF.Empty, leftFmt).Width);
                    StripRenderer.DrawBolt(g, nameX + measuredNameW + 4 * s, topCy - 5.5f * s, 11 * s, d.Charging, light, fg);
                }

                Color lvlColor = d.Connected || d.LiveUsb
                    ? StripRenderer.LevelColor(d.Battery ?? 0, light)
                    : muted;
                using (var lvlBrush = new SolidBrush(lvlColor))
                    g.DrawString(valText, pctFont, lvlBrush, new RectangleF(valX, rowRect.Y + 3 * s, valW, topH), rightFmt);

                // Battery bar
                float barX = rowRect.X + 6 * s;
                float barY = rowRect.Bottom - 7 * s;
                float barW = rowRect.Width - 12 * s;
                float barH = 4 * s;
                using (var tp = StripRenderer.RoundRect(new RectangleF(barX, barY, barW, barH), 2 * s))
                using (var tb = new SolidBrush(trackBg))
                    g.FillPath(tb, tp);

                int pct = Math.Clamp(d.Battery ?? 0, 0, 100);
                if (pct > 0)
                {
                    float fillW = MathF.Max(barH, barW * pct / 100f);
                    using var fp = StripRenderer.RoundRect(new RectangleF(barX, barY, fillW, barH), 2 * s);
                    using var fb = new SolidBrush(lvlColor);
                    g.FillPath(fb, fp);
                }

                curY += devRowH + (i + 1 < devices.Count ? rowGap : 0);
            }
        }

        if (showSettings)
        {
            curY += divGap;
            g.DrawLine(divPen, pad, curY, width - pad, curY);
            curY += 1 + divGap;

            void DrawSwitchRow(string label, bool on, HitKind kind)
            {
                var r = new Rectangle(pad, curY, innerW, toggleH);
                int idx = AddHit(r, kind);
                if (idx == _hover)
                {
                    using var hp = StripRenderer.RoundRect(r, 4 * s);
                    using var hb = new SolidBrush(hoverBg);
                    g.FillPath(hb, hp);
                }
                g.DrawString(label, smallFont, fgBrush, new RectangleF(r.X + 4 * s, r.Y, r.Width - 46 * s, r.Height), leftFmt);

                float swW = 34 * s, swH = 18 * s;
                float swX = r.Right - swW - 4 * s;
                float swY = r.Y + (r.Height - swH) / 2f;
                var swRect = new RectangleF(swX, swY, swW, swH);
                using (var sp = StripRenderer.RoundRect(swRect, 4 * s))
                {
                    using var sb = new SolidBrush(on ? accent : btnBg);
                    g.FillPath(sb, sp);
                    if (!on)
                    {
                        using var spen = new Pen(light ? Color.FromArgb(72, 0, 0, 0) : Color.FromArgb(72, 255, 255, 255), 1);
                        g.DrawPath(spen, sp);
                    }
                }
                float knob = 12 * s;
                float kx = on ? swRect.Right - knob - 3 * s : swRect.X + 3 * s;
                float ky = swRect.Y + (swH - knob) / 2f;
                using (var kp = StripRenderer.RoundRect(new RectangleF(kx, ky, knob, knob), 2 * s))
                using (var kb = new SolidBrush(on ? accentFg : (light ? Color.FromArgb(90, 90, 96) : Color.FromArgb(212, 212, 216))))
                    g.FillPath(kb, kp);

                curY += toggleH + (int)MathF.Round(4 * s);
            }

            DrawSwitchRow("System tray icon", settings.TrayIcon, HitKind.ToggleTray);
            DrawSwitchRow("Full charge alerts", settings.FullChargeAlerts, HitKind.ToggleFullCharge);
            DrawSwitchRow("Glass plate", settings.StripGlassPlate, HitKind.ToggleGlassPlate);
            DrawSwitchRow("Start with Windows", Controller.StartupEnabled(), HitKind.ToggleStartup);
            curY += (int)MathF.Round(4 * s);

            void DrawSegRow((string Label, int Arg, bool Selected)[] items, HitKind kind)
            {
                int gapPx = (int)MathF.Round(4 * s);
                int segW = (innerW - gapPx * (items.Length - 1)) / items.Length;
                for (int i = 0; i < items.Length; i++)
                {
                    int x = pad + i * (segW + gapPx);
                    int w = i == items.Length - 1 ? pad + innerW - x : segW;
                    var r = new Rectangle(x, curY, w, segH);
                    int idx = AddHit(r, kind, items[i].Arg);
                    bool sel = items[i].Selected;
                    using (var p = StripRenderer.RoundRect(r, 4 * s))
                    using (var b = new SolidBrush(sel ? accent : (idx == _hover ? btnHoverBg : btnBg)))
                        g.FillPath(b, p);
                    using var tb = new SolidBrush(sel ? accentFg : fg);
                    g.DrawString(items[i].Label, smallFont, tb, r, centerFmt);
                }
                curY += segH + (int)MathF.Round(6 * s);
            }

            DrawSegRow(new[]
            {
                ("Acrylic", (int)BackdropStyle.Acrylic, settings.Backdrop == BackdropStyle.Acrylic),
                ("Mica", (int)BackdropStyle.Mica, settings.Backdrop == BackdropStyle.Mica),
                ("Solid", (int)BackdropStyle.Solid, settings.Backdrop == BackdropStyle.Solid),
            }, HitKind.Backdrop);

            DrawSegRow(new[]
            {
                ("100%", 100, settings.EffectiveStripOpacity == 100),
                ("85%", 85, settings.EffectiveStripOpacity == 85),
                ("70%", 70, settings.EffectiveStripOpacity == 70),
                ("55%", 55, settings.EffectiveStripOpacity == 55),
            }, HitKind.Opacity);

            int low = settings.EffectiveLowBatteryThreshold;
            DrawSegRow(new[]
            {
                ("Off", 0, low == 0),
                ("15%", 15, low == 15),
                ("20%", 20, low == 20),
                ("30%", 30, low == 30),
            }, HitKind.LowAlert);
            curY -= (int)MathF.Round(6 * s);
        }

        // Footer divider & buttons
        curY += divGap;
        g.DrawLine(divPen, pad, curY, width - pad, curY);
        curY += 1 + divGap;

        var buttons = showSettings
            ? new[] { ("Bluetooth", HitKind.Bluetooth), ("Menu", HitKind.Menu), ("Exit", HitKind.Exit) }
            : new[] { ("Refresh", HitKind.Refresh), ("Bluetooth", HitKind.Bluetooth), ("Menu", HitKind.Menu) };
        int btnGap = (int)MathF.Round(6 * s);
        int bw = (innerW - btnGap * (buttons.Length - 1)) / buttons.Length;
        for (int i = 0; i < buttons.Length; i++)
        {
            int bx = pad + i * (bw + btnGap);
            int w = i == buttons.Length - 1 ? pad + innerW - bx : bw;
            var r = new Rectangle(bx, curY, w, btnH);
            int idx = AddHit(r, buttons[i].Item2);
            using var p = StripRenderer.RoundRect(r, 4 * s);
            using (var b = new SolidBrush(idx == _hover ? btnHoverBg : btnBg)) g.FillPath(b, p);
            using (var pen = new Pen(btnBorder, 1)) g.DrawPath(pen, p);
            g.DrawString(buttons[i].Item1, smallFont, fgBrush, r, centerFmt);
        }

        return bmp;
    }

    private int HitTest(int x, int y) => _hits.FindIndex(h => h.Bounds.Contains(x, y));

    private void OnClick(HitItem hit)
    {
        switch (hit.Kind)
        {
            case HitKind.Device:
            case HitKind.Refresh:
                _owner.ForcePoll();
                break;
            case HitKind.Bluetooth:
                Hide();
                Controller.OpenBluetoothSettings();
                break;
            case HitKind.Menu:
                POINT mpt = _anchor;
                IntPtr mtb = _taskbarHwnd;
                Hide();
                _owner.ShowMenu(mpt, mtb);
                break;
            case HitKind.Exit:
                Hide();
                Native.PostQuitMessage(0);
                break;
            case HitKind.ToggleTray:
                _owner.ToggleTrayIcon();
                if (!_owner.Settings.TrayIcon) Hide();
                else Refresh();
                break;
            case HitKind.ToggleFullCharge:
                _owner.ToggleFullChargeAlerts();
                Refresh();
                break;
            case HitKind.ToggleGlassPlate:
                _owner.ToggleStripGlassPlate();
                Refresh();
                break;
            case HitKind.ToggleStartup:
                Controller.SetStartup(!Controller.StartupEnabled());
                Refresh();
                break;
            case HitKind.Backdrop:
                _owner.SetBackdrop((BackdropStyle)hit.Arg);
                Refresh();
                break;
            case HitKind.Opacity:
                _owner.SetStripOpacity(hit.Arg);
                Refresh();
                break;
            case HitKind.LowAlert:
                _owner.SetLowBatteryThreshold(hit.Arg);
                Refresh();
                break;
        }
    }

    protected override IntPtr? WndProc(uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Native.WM_ERASEBKGND:
                return (IntPtr)1;
            case Native.WM_PAINT:
                DwmBackdrop.Paint(Handle, _surface);
                return IntPtr.Zero;
            case Native.WM_CLOSE:
                if (_visible) Hide();
                else Native.PostMessageW(_owner.Handle, (int)Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                return IntPtr.Zero;
            case Native.WM_ACTIVATE:
                if (!_suppressDeactivate && (int)(wParam.ToInt64() & 0xFFFF) == Native.WA_INACTIVE)
                    Hide();
                return IntPtr.Zero;
            case Native.WM_KEYDOWN when (int)wParam == Native.VK_ESCAPE:
                Hide();
                return IntPtr.Zero;
            case Native.WM_MOUSEMOVE:
                if (!_tracking)
                {
                    var tme = new TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = Native.TME_LEAVE, hwndTrack = Handle };
                    _tracking = Native.TrackMouseEvent(ref tme);
                }
                int mx = (short)(lParam.ToInt64() & 0xFFFF), my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                int hit = HitTest(mx, my);
                if (hit != _hover)
                {
                    _hover = hit;
                    Refresh();
                }
                return IntPtr.Zero;
            case Native.WM_MOUSELEAVE:
                _tracking = false;
                if (_hover >= 0) { _hover = -1; Refresh(); }
                return IntPtr.Zero;
            case Native.WM_LBUTTONUP:
                int cx = (short)(lParam.ToInt64() & 0xFFFF), cy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                int clicked = HitTest(cx, cy);
                if (clicked >= 0 && clicked < _hits.Count) OnClick(_hits[clicked]);
                return IntPtr.Zero;
            case Native.WM_RBUTTONUP:
                POINT rpt = _anchor;
                IntPtr rtb = _taskbarHwnd;
                Hide();
                _owner.ShowMenu(rpt, rtb);
                return IntPtr.Zero;
            case Native.WM_DESTROY:
                _surface?.Dispose();
                _surface = null;
                break;
        }
        return null;
    }
}
