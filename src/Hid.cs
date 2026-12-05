using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace JuiceBar;

// HID plumbing shared by the USB battery readers.
internal static class Hid
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID, ProductID, VersionNumber; }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
            NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices,
            NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("hid.dll")] private static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES a);
    [DllImport("hid.dll")] private static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr p);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr p);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr p, ref HIDP_CAPS c);
    [DllImport("hid.dll", CharSet = CharSet.Unicode)] private static extern bool HidD_GetProductString(SafeFileHandle h, char[] buf, int bytes);
    [DllImport("hid.dll", CharSet = CharSet.Unicode)] private static extern bool HidD_GetSerialNumberString(SafeFileHandle h, char[] buf, int bytes);
    [DllImport("hid.dll", SetLastError = true)] public static extern bool HidD_SetFeature(SafeFileHandle h, byte[] b, int n);
    [DllImport("hid.dll", SetLastError = true)] public static extern bool HidD_GetFeature(SafeFileHandle h, byte[] b, int n);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SetupDiGetClassDevsW(ref Guid g, string? e, IntPtr h, int f);
    [DllImport("setupapi.dll")] private static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, int i, ref SP_DEVICE_INTERFACE_DATA o);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr s, ref SP_DEVICE_INTERFACE_DATA d, IntPtr b, int n, out int r, IntPtr x);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string n, uint a, uint s, IntPtr sa, uint c, uint f, IntPtr t);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WriteFile(SafeFileHandle h, IntPtr b, int n, IntPtr done, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(SafeFileHandle h, IntPtr b, int n, IntPtr done, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetOverlappedResult(SafeFileHandle h, IntPtr ov, out int n, bool wait);
    [DllImport("kernel32.dll")] private static extern bool CancelIoEx(SafeFileHandle h, IntPtr ov);

    public readonly record struct Caps(ushort UsagePage, ushort Usage, int Input, int Output, int Feature);
    public readonly record struct DeviceInfo(SafeFileHandle Handle, Caps Caps, ushort Pid, string Path);

    // Opens each present HID interface of vid:pid whose top-level collection matches the usage page
    // and usage. The caller disposes the handle.
    public static IEnumerable<(SafeFileHandle Handle, Caps Caps)> Open(ushort vid, ushort pid, ushort usagePage, ushort usage, bool overlapped = false, bool readOnly = false)
    {
        foreach (var dev in OpenMatching($"vid_{vid:x4}&pid_{pid:x4}", vid, (p, c) => p == pid && c.UsagePage == usagePage && c.Usage == usage, overlapped, readOnly))
            yield return (dev.Handle, dev.Caps);
    }

    // Opens each present HID interface of vid matching the predicate. The caller disposes each handle.
    public static IEnumerable<DeviceInfo> OpenVendor(ushort vid, Func<ushort, Caps, bool> match, bool overlapped = false, bool readOnly = false) =>
        OpenMatching($"vid_{vid:x4}&", vid, match, overlapped, readOnly);

    private static IEnumerable<DeviceInfo> OpenMatching(string needle, ushort vid, Func<ushort, Caps, bool> match, bool overlapped, bool readOnly)
    {
        uint access = readOnly ? 0x80000000u : 0xC0000000u;
        uint flags = overlapped ? 0x40000000u : 0u;
        foreach (string path in InterfacePaths(needle))
        {
            var h = CreateFileW(path, access, 3, IntPtr.Zero, 3, flags, IntPtr.Zero);
            if (h.IsInvalid) { h.Dispose(); continue; }

            var attrs = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
            Caps? caps = null;
            if (HidD_GetAttributes(h, ref attrs) && attrs.VendorID == vid && HidD_GetPreparsedData(h, out var pp))
            {
                var c = new HIDP_CAPS { Reserved = new ushort[17] };
                if (HidP_GetCaps(pp, ref c) == 0x00110000 /* HIDP_STATUS_SUCCESS */)
                    caps = new Caps(c.UsagePage, c.Usage, c.InputReportByteLength, c.OutputReportByteLength, c.FeatureReportByteLength);
                HidD_FreePreparsedData(pp);
            }
            if (caps is not { } k || !match(attrs.ProductID, k)) { h.Dispose(); continue; }
            yield return new DeviceInfo(h, k, attrs.ProductID, path);
        }
    }

    public static string? GetProductString(SafeFileHandle h) => ReadHidString(h, HidD_GetProductString);

    public static string? GetSerialString(SafeFileHandle h) => ReadHidString(h, HidD_GetSerialNumberString);

    private static string? ReadHidString(SafeFileHandle h, Func<SafeFileHandle, char[], int, bool> getter)
    {
        var buf = new char[128];
        if (!getter(h, buf, buf.Length * 2)) return null;
        int end = Array.IndexOf(buf, '\0');
        string s = new string(buf, 0, end >= 0 ? end : buf.Length).Trim();
        return s.Length > 0 ? s : null;
    }

    // One overlapped read or write, cancelled after timeoutMs. Waits for cancellation to finish
    // before returning so the buffer and OVERLAPPED are no longer in use.
    public static int Transfer(SafeFileHandle h, bool write, IntPtr buf, int len, int timeoutMs)
    {
        using var done = new ManualResetEvent(false);
        IntPtr ov = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
        try
        {
            Marshal.StructureToPtr(new NativeOverlapped { EventHandle = done.SafeWaitHandle.DangerousGetHandle() }, ov, false);
            bool ok = write ? WriteFile(h, buf, len, IntPtr.Zero, ov) : ReadFile(h, buf, len, IntPtr.Zero, ov);
            if (!ok)
            {
                if (Marshal.GetLastWin32Error() != 997 /* ERROR_IO_PENDING */) return -1;
                if (!done.WaitOne(timeoutMs)) CancelIoEx(h, ov);
            }
            return GetOverlappedResult(h, ov, out int n, true) ? n : -1;
        }
        finally { Marshal.FreeHGlobal(ov); }
    }

    private static List<string> InterfacePaths(string needle)
    {
        var paths = new List<string>();
        HidD_GetHidGuid(out var hid);
        IntPtr set = SetupDiGetClassDevsW(ref hid, null, IntPtr.Zero, 0x12 /* PRESENT | DEVICEINTERFACE */);
        if (set == new IntPtr(-1)) return paths;
        try
        {
            var data = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hid, i, ref data); i++)
            {
                SetupDiGetDeviceInterfaceDetailW(set, ref data, IntPtr.Zero, 0, out int need, IntPtr.Zero);
                if (need <= 0) continue;
                IntPtr buf = Marshal.AllocHGlobal(need);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(set, ref data, buf, need, out _, IntPtr.Zero)) continue;
                    string path = Marshal.PtrToStringUni(buf + 4) ?? "";
                    if (path.Contains(needle, StringComparison.OrdinalIgnoreCase)) paths.Add(path);
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return paths;
    }
}
