using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace JuiceBar;

// Rich single-line Windows 11 Fluent hover tooltip: icon, device name, optional charging bolt,
// colour-coded level, and ETA, rendered with native Acrylic / Mica / Solid DWM backdrops.
internal sealed class Tooltip : Win32Window
{
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20;
    private readonly IntPtr _owner;
    private Bitmap? _surface;
    private bool _visible;

    public Tooltip(IntPtr owner)
    {
        _owner = owner;
        Create("JuiceBarTip", "JuiceBarTip", WS_POPUP,
            WS_EX_TOPMOST | WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE, owner);
    }

    public static Bitmap Render(BtDevice? device, string fallbackText, string? eta, float scale, bool light, bool transparent)
    {
        using var glyphFont = new Font(StripRenderer.GlyphFamilyName, 14 * scale, GraphicsUnit.Pixel);
        using var nameFont = new Font(StripRenderer.TextFamilyName, 12.5f * scale, GraphicsUnit.Pixel);
        using var metaFont = new Font(StripRenderer.TextFamilyName, 11.5f * scale, GraphicsUnit.Pixel);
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

        Color bg = DwmBackdrop.SurfaceBase(light);
        Color fg = light ? Color.FromArgb(26, 26, 26) : Color.FromArgb(244, 244, 245);
        Color muted = Color.FromArgb(light ? 130 : 155, fg);

        float padX = 11 * scale, padY = 7 * scale, gap = 7 * scale, glyphBox = 14 * scale;

        if (device is null)
        {
            SizeF idleSize;
            using (var probe = new Bitmap(1, 1))
            using (var pg = Graphics.FromImage(probe))
            {
                pg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                idleSize = pg.MeasureString(fallbackText, nameFont, PointF.Empty, left);
            }
            int iw = (int)MathF.Ceiling(padX * 2 + glyphBox + gap + idleSize.Width);
            int ih = (int)MathF.Ceiling(MathF.Max(16 * scale, idleSize.Height) + padY * 2);
            var ibmp = new Bitmap(iw, ih, PixelFormat.Format32bppPArgb);
            using var ig = Graphics.FromImage(ibmp);
            ig.SmoothingMode = SmoothingMode.AntiAlias;
            ig.PixelOffsetMode = PixelOffsetMode.HighQuality;
            ig.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            ig.Clear(transparent ? Color.FromArgb(0, 0, 0, 0) : bg);
            float icy = ih / 2f;
            using var mb = new SolidBrush(muted);
            ig.DrawString(StripRenderer.BluetoothGlyph, glyphFont, mb,
                new RectangleF(padX - glyphBox, icy - glyphBox, glyphBox * 3, glyphBox * 2), center);
            ig.DrawString(fallbackText, nameFont, mb, new RectangleF(padX + glyphBox + gap, 0, idleSize.Width + 4, ih), left);
            return ibmp;
        }

        string glyph = StripRenderer.Glyph(device);
        string name = device.Name;
        bool bolt = device.Plugged || device.Charging;
        string valText = device.BatteryDetails ?? (device.Battery is int b ? $"{b}%" : (device.Plugged ? "plugged in" : "\u2014"));
        string? suffix = !string.IsNullOrEmpty(eta) ? $"\u00B7 {eta}" : null;

        SizeF nameSize, valSize, suffixSize = SizeF.Empty;
        using (var probe = new Bitmap(1, 1))
        using (var pg = Graphics.FromImage(probe))
        {
            pg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            nameSize = pg.MeasureString(name, nameFont, PointF.Empty, left);
            valSize = pg.MeasureString(valText, nameFont, PointF.Empty, left);
            if (suffix is not null) suffixSize = pg.MeasureString(suffix, metaFont, PointF.Empty, left);
        }

        float boltW = bolt ? (10.5f * scale * 0.62f + 4 * scale) : 0;
        float suffixW = suffix is not null ? (5 * scale + suffixSize.Width) : 0;
        int w = (int)MathF.Ceiling(padX * 2 + glyphBox + gap + nameSize.Width + boltW + gap + valSize.Width + suffixW);
        int h = (int)MathF.Ceiling(MathF.Max(16 * scale, MathF.Max(nameSize.Height, valSize.Height)) + padY * 2);

        var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(transparent ? Color.FromArgb(0, 0, 0, 0) : bg);

        float cy = h / 2f;
        float x = padX;
        using (var fgBrush = new SolidBrush(fg))
        {
            g.DrawString(glyph, glyphFont, fgBrush,
                new RectangleF(x - glyphBox, cy - glyphBox, glyphBox * 3, glyphBox * 2), center);
            x += glyphBox + gap;
            g.DrawString(name, nameFont, fgBrush, new RectangleF(x, 0, nameSize.Width + 4, h), left);
            x += nameSize.Width;
        }
        if (bolt)
        {
            x += 4 * scale;
            StripRenderer.DrawBolt(g, x, cy - 5.25f * scale, 10.5f * scale, device.Charging, light, fg);
            x += 10.5f * scale * 0.62f;
        }
        x += gap;
        Color lvlColor = device.Connected || device.LiveUsb
            ? StripRenderer.LevelColor(device.Battery ?? 0, light)
            : muted;
        using (var lvlBrush = new SolidBrush(lvlColor))
            g.DrawString(valText, nameFont, lvlBrush, new RectangleF(x, 0, valSize.Width + 4, h), left);
        if (suffix is not null)
        {
            x += valSize.Width + 5 * scale;
            using var mb = new SolidBrush(muted);
            g.DrawString(suffix, metaFont, mb, new RectangleF(x, 0, suffixSize.Width + 4, h), left);
        }
        return bmp;
    }

    public void Show(BtDevice? device, string fallbackText, string? eta, int centerX, int edgeY, bool above, float scale,
        bool light, RECT bounds, BackdropStyle backdrop = BackdropStyle.Acrylic)
    {
        bool transparent = DwmBackdrop.Apply(Handle, backdrop, light, smallCorner: false, nonActivating: true);
        var bmp = Render(device, fallbackText, eta, scale, light, transparent);

        _surface?.Dispose();
        _surface = bmp;

        int margin = (int)(4 * scale);
        int maxX = Math.Max(bounds.Left + margin, bounds.Right - bmp.Width - margin);
        int maxY = Math.Max(bounds.Top + margin, bounds.Bottom - bmp.Height - margin);
        int x = Math.Clamp(centerX - bmp.Width / 2, bounds.Left + margin, maxX);
        int y = Math.Clamp(above ? edgeY - bmp.Height : edgeY, bounds.Top + margin, maxY);

        Native.SetWindowPos(Handle, new IntPtr(-1) /* HWND_TOPMOST */, x, y, bmp.Width, bmp.Height,
            Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        _visible = true;
        Native.InvalidateRect(Handle, IntPtr.Zero, false);
    }

    public void Hide()
    {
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
            case Native.WM_DESTROY:
                _surface?.Dispose();
                _surface = null;
                break;
        }
        return null;
    }
}
