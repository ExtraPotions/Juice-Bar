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

    private bool _visible;
    public bool IsVisible => _visible;
    public Action? OnDismissed { get; set; }

    public AlertBanner(IntPtr owner) =>
        Create("JuiceBarAlert", "JuiceBarAlert", WS_POPUP,
            Native.WS_EX_LAYERED | WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE, owner);

    public static bool UpdateAlertState(BtDevice d, bool alertsEnabled, bool hidden, ISet<string> alerted)
    {
        if (d.Plugged || d.Charging || (d.Battery is int b && b >= 25))
        {
            alerted.Remove(d.Address);
            return false;
        }
        return alertsEnabled && !hidden && d.Connected && d.Battery is <= 20 && alerted.Add(d.Address);
    }

    public static Bitmap Render(BtDevice device, float scale, bool light)
    {
        string glyph = StripRenderer.Glyph(device);
        string name = device.Name;
        string pct = $"{device.Battery ?? 0}%";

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

        float padX = 12 * scale, padY = 8 * scale, gap = 8 * scale, glyphBox = 16 * scale, radius = 6 * scale;
        int w = (int)MathF.Ceiling(padX * 2 + glyphBox + gap + nameSize.Width + gap + pctSize.Width);
        int h = (int)MathF.Ceiling(MathF.Max(18 * scale, MathF.Max(nameSize.Height, pctSize.Height)) + padY * 2);

        var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        Color bg = light ? Color.FromArgb(249, 249, 249) : Color.FromArgb(44, 44, 44);
        Color border = light ? Color.FromArgb(28, 0, 0, 0) : Color.FromArgb(60, 255, 255, 255);
        Color fg = light ? Color.FromArgb(26, 26, 26) : Color.White;
        Color level = StripRenderer.LevelColor(device.Battery ?? 0, light);

        using var path = StripRenderer.RoundRect(new RectangleF(0.5f, 0.5f, w - 1, h - 1), radius);
        using (var bgBrush = new SolidBrush(bg)) g.FillPath(bgBrush, path);
        using (var borderPen = new Pen(border, 1)) g.DrawPath(borderPen, path);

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

    public void Show(BtDevice device, int rightEdgeX, int edgeY, bool above, float scale, bool light, RECT bounds)
    {
        using var bmp = Render(device, scale, light);
        int margin = (int)(8 * scale);
        int maxX = Math.Max(bounds.Left + margin, bounds.Right - bmp.Width - margin);
        int maxY = Math.Max(bounds.Top + margin, bounds.Bottom - bmp.Height - margin);
        var pos = new POINT
        {
            X = Math.Clamp(rightEdgeX - bmp.Width, bounds.Left + margin, maxX),
            Y = Math.Clamp(above ? edgeY - bmp.Height : edgeY, bounds.Top + margin, maxY),
        };
        Layered.Apply(Handle, bmp, pos);
        if (!_visible)
        {
            Native.SetWindowPos(Handle, new IntPtr(-1) /* HWND_TOPMOST */, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            _visible = true;
        }
        Native.SetTimer(Handle, (UIntPtr)TimerDismiss, 8000, IntPtr.Zero);
    }

    public void Hide()
    {
        if (Handle != IntPtr.Zero) Native.KillTimer(Handle, (UIntPtr)TimerDismiss);
        if (!_visible) return;
        Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_HIDEWINDOW);
        _visible = false;
    }

    protected override IntPtr? WndProc(uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Native.WM_MOUSEACTIVATE:
                return Native.MA_NOACTIVATE;
            case Native.WM_LBUTTONUP:
            case Native.WM_RBUTTONUP:
            case Native.WM_TIMER when (int)wParam == TimerDismiss:
                Hide();
                OnDismissed?.Invoke();
                return IntPtr.Zero;
        }
        return null;
    }
}
