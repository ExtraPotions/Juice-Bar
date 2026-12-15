using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using Microsoft.Win32;

namespace JuiceBar;

// Device is null for the idle tile shown when nothing is connected.
internal sealed record Cell(Rectangle Bounds, BtDevice? Device);

internal static class StripRenderer
{
    public static bool TaskbarIsLight()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("SystemUsesLightTheme") is int v && v == 1;
    }

    // Fluent success / caution / critical colours, tuned for the taskbar background.
    public static Color LevelColor(int pct, bool light) => pct switch
    {
        <= 20 => light ? Color.FromArgb(196, 43, 28) : Color.FromArgb(255, 153, 164),
        <= 50 => light ? Color.FromArgb(157, 93, 0) : Color.FromArgb(252, 225, 0),
        _ => light ? Color.FromArgb(15, 123, 15) : Color.FromArgb(108, 203, 95),
    };

    private static readonly Lazy<string> GlyphFamily = new(() => FirstInstalled("Segoe Fluent Icons", "Segoe MDL2 Assets"));
    private static readonly Lazy<string> TextFamily = new(() =>
        FirstInstalled("Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI"));

    internal static string GlyphFamilyName => GlyphFamily.Value;
    internal static string TextFamilyName => TextFamily.Value;

    private static string FirstInstalled(params string[] names)
    {
        using var fonts = new InstalledFontCollection();
        var installed = fonts.Families.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.FirstOrDefault(installed.Contains) ?? names[^1];
    }

    public const string BluetoothGlyph = "\uE702";
    private const string MouseGlyph = "\uE962", KeyboardGlyph = "\uE765", ControllerGlyph = "\uE7FC",
        HeadphonesGlyph = "\uE7F6", HeadsetGlyph = "\uE95B", EarbudsGlyph = "\uF4C0",
        SpeakerGlyph = "\uE7F5", PenGlyph = "\uEDC6";

    public static string Glyph(DeviceIcon icon) => icon switch
    {
        DeviceIcon.Mouse => MouseGlyph,
        DeviceIcon.Keyboard => KeyboardGlyph,
        DeviceIcon.Headphones => HeadphonesGlyph,
        DeviceIcon.Headset => HeadsetGlyph,
        DeviceIcon.Earbuds => EarbudsGlyph,
        DeviceIcon.Controller => ControllerGlyph,
        DeviceIcon.Speaker => SpeakerGlyph,
        DeviceIcon.Pen => PenGlyph,
        _ => BluetoothGlyph,
    };

    public static string Glyph(BtDevice d) =>
        d.Icon != DeviceIcon.Auto ? Glyph(d.Icon) : Glyph(d.Category, d.Name);

    public static string Glyph(string? category, string? name = null)
    {
        string c = category ?? "";
        if (c.StartsWith("Input.Mouse", StringComparison.OrdinalIgnoreCase)) return MouseGlyph;
        if (c.StartsWith("Input.Keyboard", StringComparison.OrdinalIgnoreCase)) return KeyboardGlyph;
        if (c.StartsWith("Input.Gaming", StringComparison.OrdinalIgnoreCase)) return ControllerGlyph;
        if (c.Contains("Earbud", StringComparison.OrdinalIgnoreCase)) return EarbudsGlyph;
        if (c.Contains("Headset", StringComparison.OrdinalIgnoreCase) ||
            c.Contains("Headphone", StringComparison.OrdinalIgnoreCase))
            return IsEarbudsName(name) ? EarbudsGlyph : HeadphonesGlyph;
        if (c.Contains("Speaker", StringComparison.OrdinalIgnoreCase)) return SpeakerGlyph;
        if (c.StartsWith("Input.Pen", StringComparison.OrdinalIgnoreCase)) return PenGlyph;
        return BluetoothGlyph;
    }

    private static bool IsEarbudsName(string? name) => !string.IsNullOrEmpty(name) &&
        (name.Contains("buds", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("earbud", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("airpod", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("liberty", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("freebuds", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("wf-", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("pods", StringComparison.OrdinalIgnoreCase));

    // Devices sharing an icon get a small number (1, 2, ...) in display order; others get none.
    private static int[] Badges(IReadOnlyList<BtDevice> devices)
    {
        var glyphs = devices.Select(Glyph).ToArray();
        var badges = new int[devices.Count];
        foreach (var group in glyphs.Select((g, i) => (g, i)).GroupBy(x => x.g).Where(g => g.Count() > 1))
        {
            int n = 1;
            foreach (var (_, i) in group) badges[i] = n++;
        }
        return badges;
    }

    private sealed class Ctx : IDisposable
    {
        public required Graphics G;
        public required float S;
        public required bool Light;
        public required Color Fg, Track;
        public required StringFormat Center, Left;
        private readonly Dictionary<(string, float), Font> _fonts = new();

        public Font GlyphFont(float px) => Get(GlyphFamily.Value, px);
        public Font TextFont(float px) => Get(TextFamily.Value, px);

        private Font Get(string family, float px)
        {
            if (!_fonts.TryGetValue((family, px), out var f))
                _fonts[(family, px)] = f = new Font(family, px, GraphicsUnit.Pixel);
            return f;
        }

        public float TextWidth(string text, float px) => G.MeasureString(text, TextFont(px), PointF.Empty, Left).Width;

        public float GlyphUnitWidth(float size, int badge, bool plug = false) =>
            size + (badge > 0 ? TextWidth(badge.ToString(), size * 0.6f) + 1 * S : 0) + (plug ? size * 0.5f + 1 * S : 0);

        // Draws the device icon in a size x size box at (x, centerY), with its badge and bolt after it.
        public void DrawGlyphUnit(string glyph, float x, float centerY, float size, int badge, Color color, bool plug = false, bool charging = false)
        {
            using var brush = new SolidBrush(color);
            G.DrawString(glyph, GlyphFont(size), brush, new RectangleF(x - size, centerY - size, size * 3, size * 2), Center);
            float after = x + size + 1 * S;
            if (badge > 0)
            {
                float bpx = size * 0.6f;
                G.DrawString(badge.ToString(), TextFont(bpx), brush,
                    new RectangleF(after, centerY + size * 0.5f - bpx, size, bpx * 1.3f), Left);
                after += TextWidth(badge.ToString(), bpx) + 1 * S;
            }
            if (plug) DrawPlug(after, centerY - size * 0.55f, size * 0.8f, charging);
        }

        // Small solid bolt marking a device that is plugged in or charging; height h, width about 0.62h.
        public void DrawPlug(float x, float top, float h, bool charging = false) =>
            DrawBolt(G, x, top, h, charging, Light, Fg);

        public void Dispose()
        {
            foreach (var f in _fonts.Values) f.Dispose();
            Center.Dispose();
            Left.Dispose();
        }
    }

    internal static void DrawBolt(Graphics g, float x, float top, float h, bool charging, bool light, Color fg)
    {
        float w = h * 0.62f;
        PointF P(float px, float py) => new(x + px * w, top + py * h);
        Color color = charging ? LevelColor(100, light) : Color.FromArgb(light ? 150 : 170, fg);
        using var brush = new SolidBrush(color);
        g.FillPolygon(brush, new[]
        {
            P(0.62f, 0f), P(0.02f, 0.58f), P(0.44f, 0.58f), P(0.30f, 1f), P(0.98f, 0.38f), P(0.56f, 0.38f), P(0.78f, 0f),
        });
    }

    // Pixels are premultiplied ARGB for UpdateLayeredWindow. Side-by-side tiles are sized like taskbar
    // buttons; the stacked layout puts two devices in each column.
    public static (Bitmap Bitmap, List<Cell> Cells) Render(IReadOnlyList<BtDevice> devices, DisplayStyle style,
        StripLayout layout, int height, bool light, int hover, int active = -1, bool glassPlate = false)
    {
        float s = height / 48f;
        using var probe = new Bitmap(1, 1);
        using var pg = Graphics.FromImage(probe);
        pg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        Color fg = light ? Color.FromArgb(26, 26, 26) : Color.White;
        using var measure = NewCtx(pg, s, light, fg);

        var badges = Badges(devices);
        var cells = devices.Count == 0
            ? new List<Cell> { new(new Rectangle(0, 0, (int)(32 * s), height), null) }
            : layout == StripLayout.Stacked
                ? StackedCells(measure, devices, badges, style, height)
                : SideCells(measure, devices, badges, style, height);

        int width = Math.Max(1, cells.Max(c => c.Bounds.Right));
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        // Alpha 1 keeps the whole strip hit-testable without being visible.
        g.Clear(Color.FromArgb(1, 0, 0, 0));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        if (glassPlate && devices.Count > 0)
        {
            float insetY = 2 * s;
            var plate = new RectangleF(0.5f, insetY, width - 1f, height - insetY * 2);
            using var path = RoundRect(plate, 5 * s);
            Color baseCol = DwmBackdrop.SurfaceBase(light);
            int plateAlpha = DwmBackdrop.TransparencyEnabled() ? (light ? 180 : 164) : 255;
            using var fill = new SolidBrush(Color.FromArgb(plateAlpha, baseCol));
            using var border = new Pen(light ? Color.FromArgb(32, 0, 0, 0) : Color.FromArgb(44, 255, 255, 255), 1);
            g.FillPath(fill, path);
            g.DrawPath(border, path);
        }
        using var ctx = NewCtx(g, s, light, fg);

        for (int i = 0; i < cells.Count; i++)
        {
            var cell = cells[i];
            if (i == active || i == hover)
            {
                Color tint = i == active
                    ? (light ? Color.FromArgb(145, 255, 255, 255) : Color.FromArgb(44, 255, 255, 255))
                    : (light ? Color.FromArgb(175, 255, 255, 255) : Color.FromArgb(28, 255, 255, 255));
                Color border = i == active
                    ? (light ? Color.FromArgb(44, 0, 0, 0) : Color.FromArgb(56, 255, 255, 255))
                    : (light ? Color.FromArgb(30, 0, 0, 0) : Color.FromArgb(44, 255, 255, 255));
                using var bgBrush = new SolidBrush(tint);
                using var borderPen = new Pen(border, 1);
                var r = cell.Bounds;
                float inset = layout == StripLayout.Stacked && cell.Device is not null ? 1f * s : 4 * s;
                var rect = new RectangleF(r.X + 2 * s, r.Y + inset, r.Width - 4 * s, r.Height - inset * 2);
                using var path = RoundRect(rect, 4 * s);
                g.FillPath(bgBrush, path);
                g.DrawPath(borderPen, path);
            }

            if (cell.Device is null)
            {
                ctx.DrawGlyphUnit(BluetoothGlyph, cell.Bounds.X + (cell.Bounds.Width - 16 * s) / 2, height / 2f, 16 * s, 0, ctx.Track);
                continue;
            }
            if (layout == StripLayout.Stacked) DrawStacked(ctx, cell, badges[i], style);
            else DrawSide(ctx, cell, badges[i], style);
        }
        return (bmp, cells);
    }

    private static Ctx NewCtx(Graphics g, float s, bool light, Color fg) => new()
    {
        G = g,
        S = s,
        Light = light,
        Fg = fg,
        Track = Color.FromArgb(light ? 46 : 70, fg),
        Center = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        },
        Left = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip | StringFormatFlags.MeasureTrailingSpaces,
        },
    };

    private static string Label(BtDevice d, DisplayStyle style) =>
        d.Battery is null ? "\u2014" : style == DisplayStyle.Number ? $"{d.Battery}" : $"{d.Battery}%";

    // A plugged-in device that is off Bluetooth only has its last reading, so it is drawn dimmed.
    private static Color ValueColor(Ctx c, BtDevice d) =>
        d.Connected || d.LiveUsb ? LevelColor(d.Battery ?? 0, c.Light) : Color.FromArgb(c.Light ? 120 : 140, c.Fg);

    // ---- Side by side: one taskbar-button-sized tile per device ----

    private static float RingExtra(Ctx c, int badge, bool plugged)
    {
        float extra = 0;
        if (plugged) extra = MathF.Max(extra, 1.5f * c.S + 10 * c.S * 0.62f);
        if (badge > 0) extra = MathF.Max(extra, 2.5f * c.S + c.TextWidth(badge.ToString(), 11 * c.S * 0.75f));
        return extra;
    }

    private static bool HasBolt(BtDevice d) => d.Plugged || d.Charging;

    private static List<Cell> SideCells(Ctx c, IReadOnlyList<BtDevice> devices, int[] badges, DisplayStyle style, int height)
    {
        float s = c.S, pad = 9 * s, gap = 5 * s;
        var cells = new List<Cell>();
        float x = 0;
        for (int i = 0; i < devices.Count; i++)
        {
            bool bolt = HasBolt(devices[i]);
            float glyphW = c.GlyphUnitWidth(16 * s, badges[i], bolt);
            float w = style switch
            {
                DisplayStyle.Ring => MathF.Max(40 * s, 22 * s + RingExtra(c, badges[i], bolt) + 16 * s),
                DisplayStyle.Bar => MathF.Max(40 * s, glyphW + 16 * s),
                _ => MathF.Max(40 * s, pad + glyphW + gap + c.TextWidth(Label(devices[i], style), 13 * s) + pad),
            };
            int left = (int)MathF.Round(x);
            cells.Add(new Cell(new Rectangle(left, 0, (int)MathF.Round(x + w) - left, height), devices[i]));
            x += w;
        }
        return cells;
    }

    private static void DrawSide(Ctx c, Cell cell, int badge, DisplayStyle style)
    {
        var g = c.G;
        float s = c.S, mid = cell.Bounds.Height / 2f, tileMid = cell.Bounds.X + cell.Bounds.Width / 2f;
        var dev = cell.Device!;
        int pct = dev.Battery ?? 0;
        Color level = ValueColor(c, dev);
        string glyph = Glyph(dev);
        bool bolt = HasBolt(dev);

        switch (style)
        {
            case DisplayStyle.Ring:
            {
                float r = 11 * s, cx = tileMid - RingExtra(c, badge, bolt) / 2f;
                DrawRing(c, cx, mid, r, 2.4f * s, pct, level);
                c.DrawGlyphUnit(glyph, cx - 5.5f * s, mid, 11 * s, 0, c.Fg);
                if (badge > 0) DrawBadgeAt(c, badge, cx + r + 2.5f * s, mid + r);
                if (bolt) c.DrawPlug(cx + r + 1.5f * s, mid - r, 10 * s, dev.Charging);
                break;
            }
            case DisplayStyle.Bar:
            {
                float gw = c.GlyphUnitWidth(16 * s, badge, bolt);
                c.DrawGlyphUnit(glyph, tileMid - gw / 2, mid - 3 * s, 16 * s, badge, c.Fg, bolt, dev.Charging);
                DrawBar(c, tileMid - 10 * s, mid + 9 * s, 20 * s, 3.5f * s, pct, level);
                break;
            }
            default:
            {
                float gx = cell.Bounds.X + 9 * s;
                c.DrawGlyphUnit(glyph, gx, mid, 16 * s, badge, c.Fg, bolt, dev.Charging);
                float tx = gx + c.GlyphUnitWidth(16 * s, badge, bolt) + 5 * s;
                using var brush = new SolidBrush(level);
                g.DrawString(Label(dev, style), c.TextFont(13 * s), brush,
                    new RectangleF(tx, mid - cell.Bounds.Height / 2f + s, cell.Bounds.Right - tx, cell.Bounds.Height), c.Left);
                break;
            }
        }
    }

    // ---- Stacked: two smaller rows per column ----

    private static float RowContentWidth(Ctx c, BtDevice d, int badge, DisplayStyle style)
    {
        float s = c.S;
        float glyph = c.GlyphUnitWidth(12 * s, badge, HasBolt(d)) + 4 * s;
        return glyph + style switch
        {
            DisplayStyle.Ring => 12 * s,
            DisplayStyle.Bar => 14 * s,
            _ => c.TextWidth(Label(d, style), 11 * s),
        };
    }

    private static List<Cell> StackedCells(Ctx c, IReadOnlyList<BtDevice> devices, int[] badges, DisplayStyle style, int height)
    {
        float s = c.S, pad = 7 * s, rowH = 19 * s;
        float[] centers = { height * 0.305f, height * 0.695f };
        var cells = new List<Cell>();
        float x = 0;
        for (int i = 0; i < devices.Count; i += 2)
        {
            int count = Math.Min(2, devices.Count - i);
            float w = pad * 2 + Enumerable.Range(i, count).Max(k => RowContentWidth(c, devices[k], badges[k], style));
            int left = (int)MathF.Round(x), right = (int)MathF.Round(x + w);
            for (int k = 0; k < count; k++)
            {
                float cy = count == 1 ? height / 2f : centers[k];
                cells.Add(new Cell(Rectangle.Round(new RectangleF(left, cy - rowH / 2, right - left, rowH)), devices[i + k]));
            }
            x += w;
        }
        return cells;
    }

    private static void DrawStacked(Ctx c, Cell cell, int badge, DisplayStyle style)
    {
        float s = c.S, cy = cell.Bounds.Y + cell.Bounds.Height / 2f, x = cell.Bounds.X + 7 * s;
        var dev = cell.Device!;
        int pct = dev.Battery ?? 0;
        Color level = ValueColor(c, dev);
        bool bolt = HasBolt(dev);
        c.DrawGlyphUnit(Glyph(dev), x, cy, 12 * s, badge, c.Fg, bolt, dev.Charging);
        x += c.GlyphUnitWidth(12 * s, badge, bolt) + 4 * s;
        switch (style)
        {
            case DisplayStyle.Ring:
                DrawRing(c, x + 6 * s, cy, 5.5f * s, 2f * s, pct, level);
                break;
            case DisplayStyle.Bar:
                DrawBar(c, x, cy - 1.5f * s, 14 * s, 3 * s, pct, level);
                break;
            default:
                using (var brush = new SolidBrush(level))
                    c.G.DrawString(Label(dev, style), c.TextFont(11 * s), brush,
                        new RectangleF(x, cy - 10 * s + 0.5f * s, cell.Bounds.Right - x, 20 * s), c.Left);
                break;
        }
    }

    // ---- Shared marks ----

    private static void DrawRing(Ctx c, float cx, float cy, float r, float stroke, int pct, Color level)
    {
        var ring = new RectangleF(cx - r, cy - r, r * 2, r * 2);
        using var trackPen = new Pen(c.Track, stroke);
        c.G.DrawEllipse(trackPen, ring);
        if (pct <= 0) return;
        using var levelPen = new Pen(level, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        c.G.DrawArc(levelPen, ring, -90, 360f * pct / 100f);
    }

    private static void DrawBar(Ctx c, float x, float y, float w, float h, int pct, Color level)
    {
        float radius = 1.2f * c.S;
        using (var trackBrush = new SolidBrush(c.Track))
        using (var trackPath = RoundRect(new RectangleF(x, y, w, h), radius))
            c.G.FillPath(trackBrush, trackPath);
        if (pct <= 0) return;
        using var fill = new SolidBrush(level);
        using var fillPath = RoundRect(new RectangleF(x, y, MathF.Max(h, w * pct / 100f), h), radius);
        c.G.FillPath(fill, fillPath);
    }

    private static void DrawBadgeAt(Ctx c, int badge, float x, float baselineY)
    {
        float px = 11 * c.S * 0.75f;
        using var brush = new SolidBrush(c.Fg);
        c.G.DrawString(badge.ToString(), c.TextFont(px), brush, new RectangleF(x, baselineY - px, px * 2, px * 1.3f), c.Left);
    }

    internal static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
