using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace JuiceBar;

// Compact Fluent low-battery alert card shown once when a discharging device crosses 20%.
// Clickable to dismiss immediately and auto-dismisses after 8 s without stealing focus.
internal sealed class AlertBanner : Win32Window
{
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x8;
    private const int TimerDismiss = 1;

    private readonly IntPtr _owner;
    private Bitmap? _surface;
    private bool _visible;
    public bool IsVisible => _visible;
    public Action? OnDismissed { get; set; }

    public AlertBanner(IntPtr owner)
    {
        _owner = owner;
        Create("JuiceBarAlert", "JuiceBarAlert", WS_POPUP,
            WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE, owner);
    }

    public static bool UpdateAlertState(BtDevice d, int threshold, bool hidden, ISet<string> alerted)
    {
        if (threshold <= 0) return false;
        int resetAt = Math.Min(100, threshold + 5);
        if (d.Plugged || d.Charging || (d.Battery is int b && b >= resetAt))
        {
            alerted.Remove(d.Address);
            return false;
        }
        return !hidden && d.Connected && d.Battery is int lvl && lvl <= threshold && alerted.Add(d.Address);
    }

    public static bool UpdateFullChargeState(BtDevice d, bool enabled, bool hidden, ISet<string> seenCharging, ISet<string> alerted)
    {
        if (!d.Plugged && !d.Charging)
        {
            seenCharging.Remove(d.Address);
            alerted.Remove(d.Address);
            return false;
        }
        if (d.Battery is int low && low < 95)
            alerted.Remove(d.Address);
        if (d.Charging || d.Battery is < 100)
            seenCharging.Add(d.Address);
        if (!enabled || hidden || d.Battery is not 100) return false;
        return seenCharging.Contains(d.Address) && alerted.Add(d.Address);
    }

    public static Bitmap Render(BtDevice device, float scale, bool light, bool fullCharge = false, bool transparent = false)
    {
        string glyph = StripRenderer.Glyph(device);
        string name = device.Name;
        string pct = fullCharge ? "100%" : $"{device.Battery ?? 0}%";

        using var glyphFont = new Font(StripRenderer.GlyphFamilyName, 16 * scale, GraphicsUnit.Pixel);
        using var textFont = new Font(StripRenderer.TextFamilyName, 13 * scale, GraphicsUnit.Pixel);
        using var left = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        };
        using var center = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        };

        SizeF nameSize, pctSize;
        using (var probe = new Bitmap(1, 1))
        using (var pg = Graphics.FromImage(probe))
        {
            pg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            nameSize = pg.MeasureString(name, textFont, PointF.Empty, left);
            pctSize = pg.MeasureString(pct, textFont, PointF.Empty, left);
        }

        float padX = 12 * scale, padY = 8 * scale, gap = 8 * scale, glyphBox = 16 * scale;
        int w = (int)MathF.Ceiling(padX * 2 + glyphBox + gap + nameSize.Width + gap + pctSize.Width);
        int h = (int)MathF.Ceiling(MathF.Max(18 * scale, MathF.Max(nameSize.Height, pctSize.Height)) + padY * 2);

        var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        Color bg = DwmBackdrop.SurfaceBase(light);
        Color fg = light ? Color.FromArgb(26, 26, 26) : Color.White;
        Color level = StripRenderer.LevelColor(fullCharge ? 100 : (device.Battery ?? 0), light);

        g.Clear(transparent ? Color.FromArgb(0, 0, 0, 0) : bg);

        float cy = h / 2f;
        float gx = padX;
        using (var fgBrush = new SolidBrush(fg))
        {
            g.DrawString(glyph, glyphFont, fgBrush, new RectangleF(gx - glyphBox, cy - glyphBox, glyphBox * 3, glyphBox * 2), center);
            g.DrawString(name, textFont, fgBrush, new RectangleF(gx + glyphBox + gap, 0, nameSize.Width + 4, h), left);
        }
        using (var lvlBrush = new SolidBrush(level))
            g.DrawString(pct, textFont, lvlBrush, new RectangleF(gx + glyphBox + gap + nameSize.Width + gap, 0, pctSize.Width + 4, h), left);

        return bmp;
    }

    public void Show(BtDevice device, int rightEdgeX, int edgeY, bool above, float scale, bool light, RECT bounds,
        bool fullCharge = false, BackdropStyle backdrop = BackdropStyle.Acrylic)
    {
        bool transparent = DwmBackdrop.Apply(Handle, backdrop, light, smallCorner: false, nonActivating: true);
        var bmp = Render(device, scale, light, fullCharge, transparent);
        _surface?.Dispose();
        _surface = bmp;

        int margin = (int)(8 * scale);
        int maxX = Math.Max(bounds.Left + margin, bounds.Right - bmp.Width - margin);
        int maxY = Math.Max(bounds.Top + margin, bounds.Bottom - bmp.Height - margin);
        int x = Math.Clamp(rightEdgeX - bmp.Width, bounds.Left + margin, maxX);
        int y = Math.Clamp(above ? edgeY - bmp.Height : edgeY, bounds.Top + margin, maxY);

        Native.SetWindowPos(Handle, new IntPtr(-1) /* HWND_TOPMOST */, x, y, bmp.Width, bmp.Height,
            Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        _visible = true;
        Native.InvalidateRect(Handle, IntPtr.Zero, false);
        Native.SetTimer(Handle, (UIntPtr)TimerDismiss, 8000, IntPtr.Zero);
    }

    public void Hide()
    {
        if (Handle != IntPtr.Zero) Native.KillTimer(Handle, (UIntPtr)TimerDismiss);
        if (!_visible) return;
        Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_HIDEWINDOW);
        _visible = false;
        _surface?.Dispose();
        _surface = null;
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
                Native.PostMessageW(_owner, (int)Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                return IntPtr.Zero;
            case Native.WM_MOUSEACTIVATE:
                return Native.MA_NOACTIVATE;
            case Native.WM_LBUTTONUP:
            case Native.WM_RBUTTONUP:
            case Native.WM_TIMER when (int)wParam == TimerDismiss:
                Hide();
                OnDismissed?.Invoke();
                return IntPtr.Zero;
            case Native.WM_DESTROY:
                _surface?.Dispose();
                _surface = null;
                break;
        }
        return null;
    }
}
