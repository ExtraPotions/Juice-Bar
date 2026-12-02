using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace JuiceBar;

// Battery of a Fractal Scape headset on its 2.4 GHz USB dongle, using the read-only queries
// Fractal Adjust sends on the dongle's vendor collection (usage page FF00, output report 2):
//   11 21  dongle state:   reply byte 4 is 1 while the headset is connected to the dongle
//   F1 05  headset BT address: reply bytes 4..9, reversed, to match the paired Bluetooth device
//   F1 21  headset state:  reply byte 15 is the battery percentage
// Replies echo [2, family, command, 0]. Every other command of this protocol (firmware update,
// factory reset, EQ and lighting writes) must never be sent from here.
internal static class FractalUsb
{
    public const ushort Vid = 0x36BC, DonglePid = 0x0001;
    private const ushort VendorPage = 0xFF00, VendorUsage = 0x01;
    private const byte ReportId = 2, DongleFactory = 0x11, HeadsetFactory = 0xF1, GetBtAddr = 0x05, GetState = 0x21;
    private const int TimeoutMs = 2000;

    // BtAddress is in Windows' form, e.g. "98FDB46F3DF2".
    public readonly record struct Reading(int Level, string? BtAddress);

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WriteFile(SafeFileHandle h, IntPtr b, int n, IntPtr done, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(SafeFileHandle h, IntPtr b, int n, IntPtr done, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetOverlappedResult(SafeFileHandle h, IntPtr ov, out int n, bool wait);
    [DllImport("kernel32.dll")] private static extern bool CancelIoEx(SafeFileHandle h, IntPtr ov);

    // Returns the headset's level while it is connected to the dongle, or null.
    public static Reading? TryRead()
    {
        foreach (var (handle, caps) in Hid.Open(Vid, DonglePid, VendorPage, VendorUsage, overlapped: true))
        {
            using var h = handle;
            if (caps.Output < 3 || caps.Input < 16) continue;

            if (Query(h, caps, DongleFactory, GetState) is not { } dongle || dongle[4] != 1) return null;
            if (Query(h, caps, HeadsetFactory, GetState) is not { } headset) return null;
            // The address arrives least significant byte first.
            string? addr = Query(h, caps, HeadsetFactory, GetBtAddr) is { } a ? Convert.ToHexString(a[4..10].Reverse().ToArray()) : null;
            return new Reading(Math.Min((int)headset[15], 100), addr);
        }
        return null;
    }

    private static byte[]? Query(SafeFileHandle h, Hid.Caps caps, byte family, byte command)
    {
        int len = Math.Max(caps.Output, caps.Input);
        IntPtr buf = Marshal.AllocHGlobal(len);
        try
        {
            var req = new byte[caps.Output];
            req[0] = ReportId;
            req[1] = family;
            req[2] = command;
            Marshal.Copy(req, 0, buf, req.Length);
            if (!Transfer(h, write: true, buf, req.Length, TimeoutMs)) return null;

            // Skip any unrelated input report that was already queued.
            long deadline = Environment.TickCount64 + TimeoutMs;
            var resp = new byte[caps.Input];
            for (int tries = 0; tries < 8; tries++)
            {
                int left = (int)(deadline - Environment.TickCount64);
                if (left <= 0 || !Transfer(h, write: false, buf, caps.Input, left)) return null;
                Marshal.Copy(buf, resp, 0, resp.Length);
                if (resp[0] == ReportId && resp[1] == family && resp[2] == command && resp[3] == 0) return resp;
            }
            return null;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    // One overlapped read or write, cancelled after the timeout. Waits for the cancellation to
    // finish before returning, so the buffer and OVERLAPPED are no longer in use.
    private static bool Transfer(SafeFileHandle h, bool write, IntPtr buf, int len, int timeoutMs)
    {
        using var done = new ManualResetEvent(false);
        IntPtr ov = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
        try
        {
            Marshal.StructureToPtr(new NativeOverlapped { EventHandle = done.SafeWaitHandle.DangerousGetHandle() }, ov, false);
            bool ok = write ? WriteFile(h, buf, len, IntPtr.Zero, ov) : ReadFile(h, buf, len, IntPtr.Zero, ov);
            if (!ok)
            {
                if (Marshal.GetLastWin32Error() != 997 /* ERROR_IO_PENDING */) return false;
                if (!done.WaitOne(timeoutMs)) CancelIoEx(h, ov);
            }
            return GetOverlappedResult(h, ov, out int n, true) && n > 0;
        }
        finally { Marshal.FreeHGlobal(ov); }
    }
}
