using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace JuiceBar;

// Drawn like the Windows 11 taskbar tooltips: small rounded rectangle, theme-matched, click-through.
internal sealed class Tooltip : Win32Window
{
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20;
    private bool _visible;

    public Tooltip(IntPtr owner) =>
        Create("JuiceBarTip", "JuiceBarTip", WS_POPUP,
            Native.WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE, owner);

    public void Show(string text, int centerX, int edgeY, bool above, float scale, bool light, RECT bounds)
    {
        using var font = new Font("Segoe UI", 12 * scale, GraphicsUnit.Pixel);
        using var fmt = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };
        SizeF textSize;
        using (var probe = new Bitmap(1, 1))
        using (var pg = Graphics.FromImage(probe))
        {
            pg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            textSize = pg.MeasureString(text, font, PointF.Empty, fmt);
        }

        float padX = 9 * scale, padY = 6 * scale, radius = 4 * scale;
        int w = (int)MathF.Ceiling(textSize.Width + padX * 2), h = (int)MathF.Ceiling(textSize.Height + padY * 2);
        using var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            Color bg = light ? Color.FromArgb(249, 249, 249) : Color.FromArgb(44, 44, 44);
            Color border = light ? Color.FromArgb(28, 0, 0, 0) : Color.FromArgb(60, 255, 255, 255);
            Color fg = light ? Color.FromArgb(26, 26, 26) : Color.White;
            using var path = RoundRect(new RectangleF(0.5f, 0.5f, w - 1, h - 1), radius);
            using (var b = new SolidBrush(bg)) g.FillPath(b, path);
            using (var p = new Pen(border, 1)) g.DrawPath(p, path);
            using var tb = new SolidBrush(fg);
            g.DrawString(text, font, tb, padX, padY, fmt);
        }

        int margin = (int)(4 * scale);
        int maxX = Math.Max(bounds.Left + margin, bounds.Right - w - margin);
        int maxY = Math.Max(bounds.Top + margin, bounds.Bottom - h - margin);
        var pos = new POINT
        {
            X = Math.Clamp(centerX - w / 2, bounds.Left + margin, maxX),
            Y = Math.Clamp(above ? edgeY - h : edgeY, bounds.Top + margin, maxY),
        };
        Layered.Apply(Handle, bmp, pos);
        if (!_visible)
        {
            Native.SetWindowPos(Handle, new IntPtr(-1) /* HWND_TOPMOST */, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            _visible = true;
        }
    }

    public void Hide()
    {
        if (!_visible) return;
        Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_HIDEWINDOW);
        _visible = false;
    }

    private static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        float d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
