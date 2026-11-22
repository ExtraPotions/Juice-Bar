using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace JuiceBar;

internal static class Layered
{
    // Pushes a premultiplied ARGB bitmap to a layered window. A null position keeps the window where it is.
    public static void Apply(IntPtr hwnd, Bitmap bmp, POINT? position)
    {
        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = bmp.Width,
            biHeight = -bmp.Height,
            biPlanes = 1,
            biBitCount = 32,
        };
        IntPtr screen = Native.GetDC(IntPtr.Zero);
        IntPtr mem = Native.CreateCompatibleDC(screen);
        IntPtr dib = Native.CreateDIBSection(screen, ref header, 0, out IntPtr bits, IntPtr.Zero, 0);
        IntPtr old = Native.SelectObject(mem, dib);
        IntPtr dst = IntPtr.Zero;
        try
        {
            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int rowBytes = bmp.Width * 4;
                var row = new byte[rowBytes];
                for (int y = 0; y < bmp.Height; y++)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, rowBytes);
                    Marshal.Copy(row, 0, bits + y * rowBytes, rowBytes);
                }
            }
            finally { bmp.UnlockBits(data); }

            var size = new SIZE { Cx = bmp.Width, Cy = bmp.Height };
            var src = new POINT();
            var blend = new BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 /* AC_SRC_ALPHA */ };
            if (position is POINT p)
            {
                dst = Marshal.AllocHGlobal(Marshal.SizeOf<POINT>());
                Marshal.StructureToPtr(p, dst, false);
            }
            else
            {
                Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, bmp.Width, bmp.Height, Native.SWP_NOMOVE | Native.SWP_NOACTIVATE);
            }
            Native.UpdateLayeredWindow(hwnd, screen, dst, ref size, mem, ref src, 0, ref blend, Native.ULW_ALPHA);
        }
        finally
        {
            if (dst != IntPtr.Zero) Marshal.FreeHGlobal(dst);
            Native.SelectObject(mem, old);
            Native.DeleteObject(dib);
            Native.DeleteDC(mem);
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
    }
}
