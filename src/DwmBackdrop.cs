using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace JuiceBar;

// Reads Windows 11 theme state (dark/light, transparency effects, accent color, color prevalence)
// and applies matching DWM / Acrylic / Mica / Solid backdrops and rounded corners to popup windows.
internal static unsafe class DwmBackdrop
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AccentKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent";
    private const string DwmKey = @"Software\Microsoft\Windows\DWM";

    public readonly record struct ThemeSnapshot(bool Light, bool Transparency, bool ColorPrevalence, Color Accent);

    public static ThemeSnapshot ReadTheme()
    {
        bool light = StripRenderer.TaskbarIsLight();
        bool transparency = TransparencyEnabled();
        bool prevalence = ColorPrevalenceEnabled();
        Color accent = ReadAccentColor(light);
        return new ThemeSnapshot(light, transparency, prevalence, accent);
    }

    public static bool TransparencyEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
        return key?.GetValue("EnableTransparency") is not int v || v != 0;
    }

    public static bool ColorPrevalenceEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
        return key?.GetValue("ColorPrevalence") is int v && v != 0;
    }

    public static Color Accent(bool light) => ReadAccentColor(light);

    public static Color AccentForeground(Color accent)
    {
        double lum = 0.2126 * accent.R + 0.7152 * accent.G + 0.0722 * accent.B;
        return lum > 140 ? Color.FromArgb(15, 15, 18) : Color.White;
    }

    private static Color ReadAccentColor(bool light)
    {
        // Windows 11 Fluent palette: index 1 (AccentLight2) for dark surfaces, index 4 (AccentDark1) for light.
        using (var key = Registry.CurrentUser.OpenSubKey(AccentKey))
        {
            if (key?.GetValue("AccentPalette") is byte[] pal && pal.Length >= 20)
            {
                int off = (light ? 4 : 1) * 4;
                return Color.FromArgb(255, pal[off], pal[off + 1], pal[off + 2]);
            }
        }
        using (var key = Registry.CurrentUser.OpenSubKey(DwmKey))
        {
            if (key?.GetValue("AccentColor") is int raw)
            {
                uint u = unchecked((uint)raw);
                return Color.FromArgb(255, (int)(u & 0xFF), (int)((u >> 8) & 0xFF), (int)((u >> 16) & 0xFF));
            }
        }
        return light ? Color.FromArgb(0, 103, 192) : Color.FromArgb(76, 194, 255);
    }

    public static Color SurfaceBase(bool light)
    {
        Color baseCol = light ? Color.FromArgb(243, 243, 243) : Color.FromArgb(44, 44, 44);
        if (!ColorPrevalenceEnabled()) return baseCol;
        Color acc = ReadAccentColor(light);
        return Blend(baseCol, acc, light ? 0.14 : 0.20);
    }

    private static Color Blend(Color a, Color b, double t) => Color.FromArgb(255,
        (int)Math.Round(a.R + (b.R - a.R) * t),
        (int)Math.Round(a.G + (b.G - a.G) * t),
        (int)Math.Round(a.B + (b.B - a.B) * t));

    private static int PackAbgr(byte alpha, Color c) =>
        unchecked((int)(((uint)alpha << 24) | ((uint)c.B << 16) | ((uint)c.G << 8) | c.R));

    // Applies the requested backdrop while respecting Windows' global EnableTransparency setting.
    // nonActivating: true for WS_EX_NOACTIVATE popups (Tooltip, AlertBanner), where DWMWA_SYSTEMBACKDROP_TYPE
    // falls back to opaque inactive gray, so live Acrylic uses SetWindowCompositionAttribute instead.
    public static bool Apply(IntPtr hwnd, BackdropStyle style, bool light, bool smallCorner = false, bool nonActivating = false)
    {
        if (hwnd == IntPtr.Zero) return false;
        int dark = light ? 0 : 1;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

        int corner = smallCorner ? Native.DWMWCP_ROUNDSMALL : Native.DWMWCP_ROUND;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

        bool allowTransparency = style != BackdropStyle.Solid && TransparencyEnabled();
        if (!allowTransparency)
        {
            SetAccentPolicy(hwnd, Native.ACCENT_DISABLED, 0);
            int none = Native.DWMSBT_NONE;
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_SYSTEMBACKDROP_TYPE, ref none, sizeof(int));
            var zero = new MARGINS();
            Native.DwmExtendFrameIntoClientArea(hwnd, ref zero);
            return false;
        }

        var full = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        int hrMargin = Native.DwmExtendFrameIntoClientArea(hwnd, ref full);
        if (hrMargin != 0) return false;

        if (style == BackdropStyle.Mica && !nonActivating)
        {
            SetAccentPolicy(hwnd, Native.ACCENT_DISABLED, 0);
            int mica = Native.DWMSBT_MAINWINDOW;
            int hrMica = Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_SYSTEMBACKDROP_TYPE, ref mica, sizeof(int));
            return hrMica == 0;
        }

        // Acrylic (active and non-activating windows) or Mica fallback for non-activating popups:
        // SetWindowCompositionAttribute keeps real translucent blur alive even without window focus,
        // tinted to match Windows 11's dark/light (and optional ColorPrevalence) theme.
        int dwmNone = Native.DWMSBT_NONE;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_SYSTEMBACKDROP_TYPE, ref dwmNone, sizeof(int));
        Color tint = SurfaceBase(light);
        byte alpha = style == BackdropStyle.Mica
            ? (byte)(light ? 0xDC : 0xD8)
            : (byte)(light ? 0xC4 : 0xB8);
        return SetAccentPolicy(hwnd, Native.ACCENT_ENABLE_ACRYLICBLURBEHIND, PackAbgr(alpha, tint));
    }

    private static bool SetAccentPolicy(IntPtr hwnd, int state, int abgrColor)
    {
        var policy = new ACCENT_POLICY
        {
            AccentState = state,
            AccentFlags = state == Native.ACCENT_ENABLE_ACRYLICBLURBEHIND ? 2 : 0,
            GradientColor = abgrColor,
        };
        var data = new WINDOWCOMPOSITIONATTRIBDATA
        {
            Attribute = Native.WCA_ACCENT_POLICY,
            Data = (IntPtr)(&policy),
            SizeOfData = sizeof(ACCENT_POLICY),
        };
        return Native.SetWindowCompositionAttribute(hwnd, ref data) != 0;
    }

    public static void Paint(IntPtr hwnd, Bitmap? bmp)
    {
        IntPtr hdc = Native.BeginPaint(hwnd, out PAINTSTRUCT ps);
        try
        {
            if (hdc == IntPtr.Zero || bmp is null || bmp.Width <= 0 || bmp.Height <= 0) return;

            var header = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = bmp.Width,
                biHeight = -bmp.Height,
                biPlanes = 1,
                biBitCount = 32,
            };
            IntPtr mem = IntPtr.Zero, dib = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                mem = Native.CreateCompatibleDC(hdc);
                if (mem == IntPtr.Zero) return;
                dib = Native.CreateDIBSection(hdc, ref header, 0, out IntPtr bits, IntPtr.Zero, 0);
                if (dib == IntPtr.Zero || bits == IntPtr.Zero) return;
                old = Native.SelectObject(mem, dib);

                var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    int rowBytes = bmp.Width * 4;
                    if (data.Stride == rowBytes)
                    {
                        long total = (long)rowBytes * bmp.Height;
                        Buffer.MemoryCopy((void*)data.Scan0, (void*)bits, total, total);
                    }
                    else
                    {
                        for (int y = 0; y < bmp.Height; y++)
                            Buffer.MemoryCopy((byte*)data.Scan0 + (long)y * data.Stride, (byte*)bits + (long)y * rowBytes, rowBytes, rowBytes);
                    }
                }
                finally { bmp.UnlockBits(data); }

                Native.BitBlt(hdc, 0, 0, bmp.Width, bmp.Height, mem, 0, 0, Native.SRCCOPY);
            }
            finally
            {
                if (old != IntPtr.Zero && mem != IntPtr.Zero) Native.SelectObject(mem, old);
                if (dib != IntPtr.Zero) Native.DeleteObject(dib);
                if (mem != IntPtr.Zero) Native.DeleteDC(mem);
            }
        }
        finally { Native.EndPaint(hwnd, ref ps); }
    }
}
