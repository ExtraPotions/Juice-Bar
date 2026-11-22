using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace JuiceBar;

// Battery over USB for cabled Keychron mice, using the read-only "get device info" command of
// Keychron Launcher's 1k protocol: feature report 81 = [6, 0...], read back report 81, where
// byte 10 is the level and byte 11 & 3 is the charging state (non-zero = charging).
// Keychron keyboards (QMK) have no battery command over USB, so they are not queried.
internal static class KeychronUsb
{
    public const ushort KeychronVid = 0x3434;
    private const byte ReportId = 81, CmdDeviceInfo = 6;
    private const ushort VendorPage = 0x8C, VendorUsage = 0x01;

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
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_SetFeature(SafeFileHandle h, byte[] b, int n);
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetFeature(SafeFileHandle h, byte[] b, int n);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SetupDiGetClassDevsW(ref Guid g, string? e, IntPtr h, int f);
    [DllImport("setupapi.dll")] private static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, int i, ref SP_DEVICE_INTERFACE_DATA o);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr s, ref SP_DEVICE_INTERFACE_DATA d, IntPtr b, int n, out int r, IntPtr x);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string n, uint a, uint s, IntPtr sa, uint c, uint f, IntPtr t);

    public readonly record struct Reading(int Level, bool Charging);

    // Returns the reading for the cabled device with this product ID, or null if it can't be read.
    public static Reading? TryRead(ushort pid)
    {
        foreach (string path in InterfacePaths(pid))
        {
            using var h = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid) continue;

            var attrs = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
            if (!HidD_GetAttributes(h, ref attrs) || attrs.VendorID != KeychronVid || attrs.ProductID != pid) continue;
            if (!HidD_GetPreparsedData(h, out var pp)) continue;
            var caps = new HIDP_CAPS { Reserved = new ushort[17] };
            HidP_GetCaps(pp, ref caps);
            HidD_FreePreparsedData(pp);
            if (caps.UsagePage != VendorPage || caps.Usage != VendorUsage || caps.FeatureReportByteLength < 21) continue;

            var req = new byte[21];
            req[0] = ReportId;
            req[1] = CmdDeviceInfo;
            if (!HidD_SetFeature(h, req, req.Length)) continue;
            Thread.Sleep(250);
            var resp = new byte[21];
            resp[0] = ReportId;
            if (!HidD_GetFeature(h, resp, resp.Length)) continue;

            // Reply: [81, 6, ver lo, ver hi, vid lo, vid hi, pid lo, pid hi, fw, fw, mode, level, state, ...]
            ushort vid = (ushort)(resp[4] | resp[5] << 8), rpid = (ushort)(resp[6] | resp[7] << 8);
            if (resp[1] != CmdDeviceInfo || vid != KeychronVid || rpid != pid || resp[11] > 100) continue;
            return new Reading(resp[11], (resp[12] & 3) != 0);
        }
        return null;
    }

    private static List<string> InterfacePaths(ushort pid)
    {
        var paths = new List<string>();
        string needle = $"vid_{KeychronVid:x4}&pid_{pid:x4}";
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
