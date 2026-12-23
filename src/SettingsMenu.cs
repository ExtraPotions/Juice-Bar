using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace JuiceBar;

// Tabbed Windows 11 Fluent settings panel (Devices / Display / Alerts / About) replacing the classic
// Win32 popup menu. Uses native DWM Acrylic/Mica/Solid backdrops, rounded rectangles, and toggle switches.
internal sealed class SettingsMenu : Win32Window
{
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x8;

    private enum Tab { Devices, Display, Alerts, About }

    private enum HitKind
    {
        Tab, DeviceIconBtn, DeviceIconPick, DeviceToggle, ResetOrder,
        Style, Layout, Monitor, Backdrop, Opacity,
        GlassPlate, TrayIcon, LowAlert, FlyoutMode, FullCharge, Startup,
        UpdateCheck, UpdateInstall, ReleaseNotes,
        Bluetooth, Exit,
    }

    private readonly record struct HitItem(Rectangle Bounds, HitKind Kind, int Arg = 0, string? Str = null);

    private readonly Controller _owner;
    private readonly List<HitItem> _hits = new();
    private readonly Updater _updater = new();
    private Bitmap? _surface;
    private Tab _tab = Tab.Devices;
    private string? _iconEditAddr;
    private bool _visible, _tracking, _suppressDeactivate;
    private int _hover = -1;
    private long _closedAtMs;
    private POINT _anchor;
    private RECT _taskbar, _screen;
    private float _scale = 1f;

    public bool IsVisible => _visible;

    public SettingsMenu(Controller owner)
    {
        _owner = owner;
        Create("JuiceBarMenu", "JuiceBarMenu", WS_POPUP, WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW, owner.Handle);
        _updater.Changed = Refresh;
    }

    private string? UpdateStatus => _updater.State switch
    {
        Updater.Stage.UpToDate => "Up to date",
        Updater.Stage.Available when _updater.Latest is { } r => $"Version {Updater.Format(r.Version)} available",
        Updater.Stage.Offline => "Couldn't reach GitHub",
        Updater.Stage.CheckFailed => "Couldn't check for updates",
        Updater.Stage.Failed => "Update failed",
        Updater.Stage.Unwritable => "Can't write to the app folder",
        _ => null,
    };

    public void Show(POINT? anchor, RECT taskbar, RECT screen)
    {
        if (_visible)
        {
            Hide();
            return;
        }
        if (Environment.TickCount64 - _closedAtMs < 300) return;

        _taskbar = taskbar;
        _screen = screen;
        _scale = Math.Max(1f, taskbar.Height / 48f);
        if (anchor is POINT a && (a.X != 0 || a.Y != 0)) _anchor = a;
        else Native.GetCursorPos(out _anchor);

        _hover = -1;
        _iconEditAddr = null;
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
        _iconEditAddr = null;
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
        bool transparent = DwmBackdrop.Apply(Handle, _owner.Settings.Backdrop, light, smallCorner: false);
        var bmp = Render(light, transparent);
        _surface?.Dispose();
        _surface = bmp;

        float s = _scale;
        int gap = (int)(8 * s), margin = (int)(10 * s);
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
        var devices = _owner.AllDevices;
        var taskbars = _owner.Taskbars.OrderBy(t => Controller.DisplayNumber(t.DeviceName)).ToList();

        int pad = (int)MathF.Round(12 * s);
        int width = (int)MathF.Round(324 * s);
        int innerW = width - pad * 2;
        int tabBarH = (int)MathF.Round(30 * s);
        int devRowH = (int)MathF.Round(30 * s);
        int rowGap = (int)MathF.Round(4 * s);
        int pickerH = (int)MathF.Round(58 * s);
        int labelH = (int)MathF.Round(16 * s);
        int segH = (int)MathF.Round(26 * s);
        int fieldGap = (int)MathF.Round(8 * s);
        int switchH = (int)MathF.Round(26 * s);
        int btnH = (int)MathF.Round(28 * s);
        int divGap = (int)MathF.Round(10 * s);

        int y = pad + tabBarH + (int)MathF.Round(10 * s);

        switch (_tab)
        {
            case Tab.Devices:
                if (devices.Count == 0) y += (int)MathF.Round(34 * s);
                else
                {
                    int shown = Math.Min(devices.Count, 12);
                    for (int i = 0; i < shown; i++)
                    {
                        y += devRowH;
                        if (string.Equals(_iconEditAddr, devices[i].Address, StringComparison.OrdinalIgnoreCase))
                            y += rowGap + pickerH;
                        if (i + 1 < shown) y += rowGap;
                    }
                }
                if (settings.Order.Count > 0) y += (int)MathF.Round(8 * s) + btnH;
                break;

            case Tab.Display:
                // 5 labeled segmented rows: Style, Layout, Show on, Backdrop, Opacity
                y += 5 * (labelH + (int)MathF.Round(4 * s) + segH) + 4 * fieldGap;
                y += (int)MathF.Round(8 * s) + 2 * switchH + rowGap;
                break;

            case Tab.Alerts:
                // 2 labeled segmented rows: Low battery alert, Click flyout
                y += 2 * (labelH + (int)MathF.Round(4 * s) + segH) + fieldGap;
                y += (int)MathF.Round(8 * s) + 2 * switchH + rowGap;
                break;

            case Tab.About:
                y += switchH + rowGap;
                if (UpdateStatus is not null) y += switchH + rowGap;
                y += btnH;
                break;
        }

        y += divGap + 1 + divGap + btnH + pad;
        int height = y;

        var bmp = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        Color bg = DwmBackdrop.SurfaceBase(light);
        Color fg = light ? Color.FromArgb(26, 26, 26) : Color.FromArgb(244, 244, 245);
        Color muted = Color.FromArgb(light ? 130 : 155, fg);
        Color divColor = light ? Color.FromArgb(26, 0, 0, 0) : Color.FromArgb(30, 255, 255, 255);
        Color wellBg = light ? Color.FromArgb(14, 0, 0, 0) : Color.FromArgb(18, 255, 255, 255);
        Color hoverBg = light ? Color.FromArgb(18, 0, 0, 0) : Color.FromArgb(24, 255, 255, 255);
        Color btnBg = light ? Color.FromArgb(14, 0, 0, 0) : Color.FromArgb(20, 255, 255, 255);
        Color btnHoverBg = light ? Color.FromArgb(26, 0, 0, 0) : Color.FromArgb(36, 255, 255, 255);
        Color btnBorder = light ? Color.FromArgb(26, 0, 0, 0) : Color.FromArgb(32, 255, 255, 255);
        Color accent = DwmBackdrop.Accent(light);
        Color accentFg = DwmBackdrop.AccentForeground(accent);

        g.Clear(transparent ? Color.FromArgb(0, 0, 0, 0) : bg);

        using var glyphFont = new Font(StripRenderer.GlyphFamilyName, 13.5f * s, GraphicsUnit.Pixel);
        using var nameFont = new Font(StripRenderer.TextFamilyName, 12.2f * s, GraphicsUnit.Pixel);
        using var smallFont = new Font(StripRenderer.TextFamilyName, 11.5f * s, GraphicsUnit.Pixel);
        using var tinyFont = new Font(StripRenderer.TextFamilyName, 10.5f * s, GraphicsUnit.Pixel);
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

        int AddHit(Rectangle rect, HitKind kind, int arg = 0, string? str = null)
        {
            int idx = _hits.Count;
            _hits.Add(new HitItem(rect, kind, arg, str));
            return idx;
        }

        // Top tab bar
        int curY = pad;
        var tabBarRect = new Rectangle(pad, curY, innerW, tabBarH);
        using (var tp = StripRenderer.RoundRect(tabBarRect, 6 * s))
        using (var tb = new SolidBrush(wellBg))
            g.FillPath(tb, tp);

        int tabPad = (int)MathF.Round(3 * s);
        int tabGap = (int)MathF.Round(3 * s);
        int tabInnerW = innerW - tabPad * 2;
        var tabDefs = new[] { ("Devices", Tab.Devices), ("Display", Tab.Display), ("Alerts", Tab.Alerts), ("About", Tab.About) };
        int tabW = (tabInnerW - tabGap * (tabDefs.Length - 1)) / tabDefs.Length;
        for (int i = 0; i < tabDefs.Length; i++)
        {
            int tx = pad + tabPad + i * (tabW + tabGap);
            int tw = i == tabDefs.Length - 1 ? pad + innerW - tabPad - tx : tabW;
            var tr = new Rectangle(tx, curY + tabPad, tw, tabBarH - tabPad * 2);
            int idx = AddHit(tr, HitKind.Tab, (int)tabDefs[i].Item2);
            bool active = _tab == tabDefs[i].Item2;
            if (active || idx == _hover)
            {
                using var p = StripRenderer.RoundRect(tr, 4 * s);
                using var b = new SolidBrush(active ? accent : hoverBg);
                g.FillPath(b, p);
            }
            using var tb = new SolidBrush(active ? accentFg : (idx == _hover ? fg : muted));
            g.DrawString(tabDefs[i].Item1, smallFont, tb, tr, centerFmt);
        }
        curY += tabBarH + (int)MathF.Round(10 * s);

        void DrawSwitch(Rectangle r, bool on)
        {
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
            using var kp = StripRenderer.RoundRect(new RectangleF(kx, ky, knob, knob), 2 * s);
            using var kb = new SolidBrush(on ? accentFg : (light ? Color.FromArgb(90, 90, 96) : Color.FromArgb(212, 212, 216)));
            g.FillPath(kb, kp);
        }

        void DrawSwitchRow(string label, bool on, HitKind kind)
        {
            var r = new Rectangle(pad, curY, innerW, switchH);
            int idx = AddHit(r, kind);
            if (idx == _hover)
            {
                using var hp = StripRenderer.RoundRect(r, 4 * s);
                using var hb = new SolidBrush(hoverBg);
                g.FillPath(hb, hp);
            }
            g.DrawString(label, smallFont, fgBrush, new RectangleF(r.X + 4 * s, r.Y, r.Width - 46 * s, r.Height), leftFmt);
            DrawSwitch(r, on);
            curY += switchH + rowGap;
        }

        void DrawButton(Rectangle r, string text, HitKind? kind, bool primary = false)
        {
            int idx = kind is HitKind k ? AddHit(r, k) : -1;
            bool hover = idx >= 0 && idx == _hover;
            using var p = StripRenderer.RoundRect(r, 4 * s);
            Color fill = primary ? (hover ? Color.FromArgb(220, accent) : accent) : (hover ? btnHoverBg : btnBg);
            using (var b = new SolidBrush(fill)) g.FillPath(b, p);
            if (!primary)
            {
                using var pen = new Pen(btnBorder, 1);
                g.DrawPath(pen, p);
            }
            using var tb = new SolidBrush(primary ? accentFg : (kind is null ? muted : fg));
            g.DrawString(text, smallFont, tb, r, centerFmt);
        }

        void DrawLabeledSeg(string label, (string Text, int Arg, string? Str, bool Sel)[] items, HitKind kind, bool addAfterGap = true)
        {
            g.DrawString(label, smallFont, mutedBrush, new RectangleF(pad + 2 * s, curY, innerW, labelH), leftFmt);
            curY += labelH + (int)MathF.Round(4 * s);

            int gapPx = (int)MathF.Round(4 * s);
            int segW = (innerW - gapPx * (items.Length - 1)) / items.Length;
            for (int i = 0; i < items.Length; i++)
            {
                int x = pad + i * (segW + gapPx);
                int w = i == items.Length - 1 ? pad + innerW - x : segW;
                var r = new Rectangle(x, curY, w, segH);
                int idx = AddHit(r, kind, items[i].Arg, items[i].Str);
                bool sel = items[i].Sel;
                using (var p = StripRenderer.RoundRect(r, 4 * s))
                using (var b = new SolidBrush(sel ? accent : (idx == _hover ? btnHoverBg : btnBg)))
                    g.FillPath(b, p);
                using var tb = new SolidBrush(sel ? accentFg : fg);
                g.DrawString(items[i].Text, smallFont, tb, r, centerFmt);
            }
            curY += segH + (addAfterGap ? fieldGap : 0);
        }

        if (_tab == Tab.Devices)
        {
            if (devices.Count == 0)
            {
                g.DrawString("No paired devices", nameFont, mutedBrush, new RectangleF(pad, curY, innerW, 34 * s), centerFmt);
                curY += (int)MathF.Round(34 * s);
            }
            else
            {
                int shown = Math.Min(devices.Count, 12);
                int icoSize = (int)MathF.Round(24 * s);
                for (int i = 0; i < shown; i++)
                {
                    var d = devices[i];
                    bool enabled = !_owner.IsHidden(d);
                    bool editingIcon = string.Equals(_iconEditAddr, d.Address, StringComparison.OrdinalIgnoreCase);

                    var icoRect = new Rectangle(pad + (int)MathF.Round(2 * s), curY + (devRowH - icoSize) / 2, icoSize, icoSize);
                    int icoIdx = AddHit(icoRect, HitKind.DeviceIconBtn, i, d.Address);

                    var togRect = new Rectangle(icoRect.Right + (int)MathF.Round(6 * s), curY, pad + innerW - (icoRect.Right + (int)MathF.Round(6 * s)), devRowH);
                    int togIdx = AddHit(togRect, HitKind.DeviceToggle, i, d.Address);

                    if (togIdx == _hover)
                    {
                        using var hp = StripRenderer.RoundRect(new Rectangle(pad, curY, innerW, devRowH), 5 * s);
                        using var hb = new SolidBrush(hoverBg);
                        g.FillPath(hb, hp);
                    }

                    using (var ip = StripRenderer.RoundRect(icoRect, 4 * s))
                    using (var ib = new SolidBrush(editingIcon ? accent : (icoIdx == _hover ? btnHoverBg : btnBg)))
                    {
                        g.FillPath(ib, ip);
                        if (!editingIcon)
                        {
                            using var ipen = new Pen(btnBorder, 1);
                            g.DrawPath(ipen, ip);
                        }
                    }
                    using (var igb = new SolidBrush(editingIcon ? accentFg : fg))
                        g.DrawString(StripRenderer.Glyph(d), glyphFont, igb, icoRect, centerFmt);

                    string pctText = d.Battery is int b ? $"{b}%" : "\u2014";
                    float pctW = 36 * s;
                    float swSpace = 44 * s;
                    float nameW = Math.Max(30 * s, togRect.Width - pctW - swSpace - 6 * s);
                    g.DrawString(d.Name, nameFont, enabled ? fgBrush : mutedBrush,
                        new RectangleF(togRect.X + 2 * s, togRect.Y, nameW, togRect.Height), leftFmt);

                    Color pctColor = (d.Connected || d.LiveUsb) && enabled && d.Battery is int bv
                        ? StripRenderer.LevelColor(bv, light)
                        : muted;
                    using (var pb = new SolidBrush(pctColor))
                        g.DrawString(pctText, smallFont, pb,
                            new RectangleF(togRect.Right - swSpace - pctW, togRect.Y, pctW, togRect.Height), rightFmt);

                    DrawSwitch(togRect, enabled);
                    curY += devRowH;

                    if (editingIcon)
                    {
                        curY += rowGap;
                        var pickerRect = new Rectangle(pad, curY, innerW, pickerH);
                        using (var pp = StripRenderer.RoundRect(pickerRect, 6 * s))
                        using (var pb = new SolidBrush(wellBg))
                            g.FillPath(pb, pp);

                        var allIcons = Enum.GetValues<DeviceIcon>();
                        var curIcon = settings.GetIcon(d.Address);
                        int pPad = (int)MathF.Round(4 * s), pGap = (int)MathF.Round(4 * s);
                        int cols = 5, rows = 2;
                        int cw = (innerW - pPad * 2 - pGap * (cols - 1)) / cols;
                        int ch = (pickerH - pPad * 2 - pGap * (rows - 1)) / rows;
                        for (int k = 0; k < allIcons.Length && k < cols * rows; k++)
                        {
                            int col = k % cols, row = k / cols;
                            int cx = pad + pPad + col * (cw + pGap);
                            int cy = curY + pPad + row * (ch + pGap);
                            int w = col == cols - 1 ? pad + innerW - pPad - cx : cw;
                            var cr = new Rectangle(cx, cy, w, ch);
                            int pidx = AddHit(cr, HitKind.DeviceIconPick, (int)allIcons[k], d.Address);
                            bool sel = curIcon == allIcons[k];
                            using (var cp = StripRenderer.RoundRect(cr, 4 * s))
                            using (var cb = new SolidBrush(sel ? accent : (pidx == _hover ? btnHoverBg : btnBg)))
                                g.FillPath(cb, cp);
                            using var cbText = new SolidBrush(sel ? accentFg : fg);
                            if (allIcons[k] == DeviceIcon.Auto)
                                g.DrawString("Auto", tinyFont, cbText, cr, centerFmt);
                            else
                                g.DrawString(StripRenderer.Glyph(allIcons[k]), glyphFont, cbText, cr, centerFmt);
                        }
                        curY += pickerH;
                    }

                    if (i + 1 < shown) curY += rowGap;
                }
            }

            if (settings.Order.Count > 0)
            {
                curY += (int)MathF.Round(8 * s);
                var r = new Rectangle(pad, curY, innerW, btnH);
                int idx = AddHit(r, HitKind.ResetOrder);
                using (var p = StripRenderer.RoundRect(r, 4 * s))
                {
                    using var b = new SolidBrush(idx == _hover ? btnHoverBg : btnBg);
                    g.FillPath(b, p);
                    using var pen = new Pen(btnBorder, 1);
                    g.DrawPath(pen, p);
                }
                g.DrawString("Reset order", smallFont, fgBrush, r, centerFmt);
                curY += btnH;
            }
        }
        else if (_tab == Tab.Display)
        {
            DrawLabeledSeg("Style", new (string, int, string?, bool)[]
            {
                ("Ring", (int)DisplayStyle.Ring, null, settings.Style == DisplayStyle.Ring),
                ("123", (int)DisplayStyle.Number, null, settings.Style == DisplayStyle.Number),
                ("%", (int)DisplayStyle.Percentage, null, settings.Style == DisplayStyle.Percentage),
                ("Bar", (int)DisplayStyle.Bar, null, settings.Style == DisplayStyle.Bar),
            }, HitKind.Style);

            DrawLabeledSeg("Layout", new (string, int, string?, bool)[]
            {
                ("Side by side", (int)StripLayout.SideBySide, null, settings.Layout == StripLayout.SideBySide),
                ("Stacked", (int)StripLayout.Stacked, null, settings.Layout == StripLayout.Stacked),
            }, HitKind.Layout);

            var monItems = new List<(string, int, string?, bool)>
            {
                ("All", 0, Settings.AllMonitors, settings.Monitor == Settings.AllMonitors),
            };
            for (int i = 0; i < taskbars.Count; i++)
            {
                var t = taskbars[i];
                bool sel = settings.Monitor != Settings.AllMonitors && settings.Monitor != Settings.TrayOnlyMonitor && _owner.IsSelectedTaskbar(t);
                monItems.Add(($"{Controller.DisplayNumber(t.DeviceName)}", 0, t.DeviceName, sel));
            }
            monItems.Add(("Tray", 0, Settings.TrayOnlyMonitor, settings.Monitor == Settings.TrayOnlyMonitor));
            DrawLabeledSeg("Show on", monItems.ToArray(), HitKind.Monitor);

            DrawLabeledSeg("Backdrop", new (string, int, string?, bool)[]
            {
                ("Acrylic", (int)BackdropStyle.Acrylic, null, settings.Backdrop == BackdropStyle.Acrylic),
                ("Mica", (int)BackdropStyle.Mica, null, settings.Backdrop == BackdropStyle.Mica),
                ("Solid", (int)BackdropStyle.Solid, null, settings.Backdrop == BackdropStyle.Solid),
            }, HitKind.Backdrop);

            DrawLabeledSeg("Opacity", new (string, int, string?, bool)[]
            {
                ("100%", 100, null, settings.EffectiveStripOpacity == 100),
                ("85%", 85, null, settings.EffectiveStripOpacity == 85),
                ("70%", 70, null, settings.EffectiveStripOpacity == 70),
                ("55%", 55, null, settings.EffectiveStripOpacity == 55),
            }, HitKind.Opacity, addAfterGap: false);

            curY += (int)MathF.Round(8 * s);
            DrawSwitchRow("Glass plate", settings.StripGlassPlate, HitKind.GlassPlate);
            DrawSwitchRow("System tray icon", settings.TrayIcon, HitKind.TrayIcon);
            curY -= rowGap;
        }
        else if (_tab == Tab.Alerts)
        {
            int low = settings.EffectiveLowBatteryThreshold;
            DrawLabeledSeg("Low battery alert", new (string, int, string?, bool)[]
            {
                ("Off", 0, null, low == 0),
                ("10%", 10, null, low == 10),
                ("15%", 15, null, low == 15),
                ("20%", 20, null, low == 20),
                ("25%", 25, null, low == 25),
                ("30%", 30, null, low == 30),
            }, HitKind.LowAlert);

            DrawLabeledSeg("Click flyout", new (string, int, string?, bool)[]
            {
                ("Compact", (int)FlyoutMode.Compact, null, settings.Flyout == FlyoutMode.Compact),
                ("Settings", (int)FlyoutMode.Settings, null, settings.Flyout == FlyoutMode.Settings),
                ("Off", (int)FlyoutMode.Off, null, settings.Flyout == FlyoutMode.Off),
            }, HitKind.FlyoutMode, addAfterGap: false);

            curY += (int)MathF.Round(8 * s);
            DrawSwitchRow("Full charge alerts", settings.FullChargeAlerts, HitKind.FullCharge);
            DrawSwitchRow("Start with Windows", Controller.StartupEnabled(), HitKind.Startup);
            curY -= rowGap;
        }
        else // Tab.About
        {
            var vr = new Rectangle(pad, curY, innerW, switchH);
            g.DrawString("Version", smallFont, fgBrush, new RectangleF(vr.X + 4 * s, vr.Y, vr.Width / 2f, vr.Height), leftFmt);
            g.DrawString(Updater.CurrentText, smallFont, mutedBrush, new RectangleF(vr.X, vr.Y, vr.Width - 4 * s, vr.Height), rightFmt);
            curY += switchH + rowGap;

            if (UpdateStatus is string status)
            {
                bool good = _updater.State is Updater.Stage.UpToDate or Updater.Stage.Available;
                using var sb = new SolidBrush(good ? fg : muted);
                g.DrawString(status, smallFont, sb, new RectangleF(pad + 4 * s, curY, innerW - 8 * s, switchH), leftFmt);
                curY += switchH + rowGap;
            }

            var br = new Rectangle(pad, curY, innerW, btnH);
            switch (_updater.State)
            {
                case Updater.Stage.Checking:
                    DrawButton(br, "Checking\u2026", null);
                    break;
                case Updater.Stage.Downloading:
                    DrawButton(br, "Updating\u2026", null);
                    break;
                case Updater.Stage.Available when _updater.Latest is { } r:
                    int gap2 = (int)MathF.Round(6 * s);
                    int half = (innerW - gap2) / 2;
                    DrawButton(new Rectangle(pad, curY, half, btnH), "Release notes", HitKind.ReleaseNotes);
                    DrawButton(new Rectangle(pad + half + gap2, curY, innerW - half - gap2, btnH), $"Update to {Updater.Format(r.Version)}", HitKind.UpdateInstall, primary: true);
                    break;
                default:
                    DrawButton(br, "Check for updates", HitKind.UpdateCheck);
                    break;
            }
            curY += btnH;
        }

        // Footer divider & buttons
        curY += divGap;
        g.DrawLine(divPen, pad, curY, width - pad, curY);
        curY += 1 + divGap;

        int btnGap = (int)MathF.Round(6 * s);
        int bw = (innerW - btnGap) / 2;
        var footer = new[] { ("Bluetooth", HitKind.Bluetooth), ("Exit", HitKind.Exit) };
        for (int i = 0; i < 2; i++)
        {
            int bx = pad + i * (bw + btnGap);
            int w = i == 1 ? pad + innerW - bx : bw;
            var r = new Rectangle(bx, curY, w, btnH);
            int idx = AddHit(r, footer[i].Item2);
            using var p = StripRenderer.RoundRect(r, 4 * s);
            using (var b = new SolidBrush(idx == _hover ? btnHoverBg : btnBg)) g.FillPath(b, p);
            using (var pen = new Pen(btnBorder, 1)) g.DrawPath(pen, p);
            g.DrawString(footer[i].Item1, smallFont, fgBrush, r, centerFmt);
        }

        return bmp;
    }

    private int HitTest(int x, int y) => _hits.FindIndex(h => h.Bounds.Contains(x, y));

    private void OnClick(HitItem hit)
    {
        switch (hit.Kind)
        {
            case HitKind.Tab:
                _tab = (Tab)hit.Arg;
                _iconEditAddr = null;
                _hover = -1;
                Refresh();
                break;
            case HitKind.DeviceIconBtn when hit.Str is not null:
                _iconEditAddr = string.Equals(_iconEditAddr, hit.Str, StringComparison.OrdinalIgnoreCase) ? null : hit.Str;
                Refresh();
                break;
            case HitKind.DeviceIconPick when hit.Str is not null:
                _owner.SetDeviceIcon(hit.Str, (DeviceIcon)hit.Arg);
                _iconEditAddr = null;
                Refresh();
                break;
            case HitKind.DeviceToggle when hit.Str is not null:
                _owner.ToggleDeviceHidden(hit.Str);
                Refresh();
                break;
            case HitKind.ResetOrder:
                _owner.ResetOrder();
                Refresh();
                break;
            case HitKind.Style:
                _owner.SetStyle((DisplayStyle)hit.Arg);
                Refresh();
                break;
            case HitKind.Layout:
                _owner.SetLayout((StripLayout)hit.Arg);
                Refresh();
                break;
            case HitKind.Monitor when hit.Str is not null:
                _owner.SetMonitor(hit.Str);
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
            case HitKind.GlassPlate:
                _owner.ToggleStripGlassPlate();
                Refresh();
                break;
            case HitKind.TrayIcon:
                _owner.ToggleTrayIcon();
                Refresh();
                break;
            case HitKind.LowAlert:
                _owner.SetLowBatteryThreshold(hit.Arg);
                Refresh();
                break;
            case HitKind.FlyoutMode:
                _owner.SetFlyoutMode((FlyoutMode)hit.Arg);
                Refresh();
                break;
            case HitKind.FullCharge:
                _owner.ToggleFullChargeAlerts();
                Refresh();
                break;
            case HitKind.Startup:
                Controller.SetStartup(!Controller.StartupEnabled());
                Refresh();
                break;
            case HitKind.UpdateCheck:
                _updater.Check();
                break;
            case HitKind.UpdateInstall:
                _updater.Install();
                break;
            case HitKind.ReleaseNotes when _updater.Latest is { } rel:
                Hide();
                Controller.OpenUrl($"https://github.com/{Updater.Repo}/releases/tag/{Uri.EscapeDataString(rel.Tag)}");
                break;
            case HitKind.Bluetooth:
                Hide();
                Controller.OpenBluetoothSettings();
                break;
            case HitKind.Exit:
                Hide();
                Native.PostQuitMessage(0);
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
            case Native.WM_DESTROY:
                _surface?.Dispose();
                _surface = null;
                break;
        }
        return null;
    }
}
