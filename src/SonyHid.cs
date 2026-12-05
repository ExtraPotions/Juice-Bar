using System.Runtime.InteropServices;

namespace JuiceBar;

// Passive read-only HID battery reader for Sony DualSense / DualSense Edge / DualShock 4
// controllers over USB or Bluetooth. Opens read-only and never writes to the device.
internal static class SonyHid
{
    public const ushort SonyVid = 0x054C;
    private const ushort PidDs4V1 = 0x05C4, PidDs4V2 = 0x09CC, PidDualSense = 0x0CE6, PidDualSenseEdge = 0x0DF2;
    private const int TimeoutMs = 150;

    public readonly record struct Reading(string Name, string Address, int Level, bool Plugged, bool Charging);

    private static bool IsKnownPid(ushort pid) =>
        pid is PidDs4V1 or PidDs4V2 or PidDualSense or PidDualSenseEdge;

    private static string DefaultName(ushort pid) => pid switch
    {
        PidDualSense => "DualSense",
        PidDualSenseEdge => "DualSense Edge",
        _ => "DualShock 4",
    };

    public static List<Reading> Read()
    {
        var list = new List<Reading>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dev in Hid.OpenVendor(SonyVid,
                     (pid, caps) => IsKnownPid(pid) && caps.UsagePage == 0x01 && caps.Usage == 0x05 && caps.Input >= 31,
                     overlapped: true, readOnly: true))
        {
            using var h = dev.Handle;
            IntPtr buf = Marshal.AllocHGlobal(dev.Caps.Input);
            try
            {
                int n = Hid.Transfer(h, write: false, buf, dev.Caps.Input, TimeoutMs);
                if (n <= 0) continue;
                var raw = new byte[n];
                Marshal.Copy(buf, raw, 0, n);
                if (ParseReport(dev.Pid, raw) is not { } parsed) continue;

                string addr = NormalizeAddress(Hid.GetSerialString(h)) ?? $"USB-054C-{dev.Pid:X4}";
                if (!seen.Add(addr)) continue;
                string name = Hid.GetProductString(h) ?? DefaultName(dev.Pid);
                list.Add(new Reading(name, addr, parsed.Level, parsed.Plugged, parsed.Charging));
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        return list;
    }

    internal static (int Level, bool Plugged, bool Charging)? ParseReport(ushort pid, ReadOnlySpan<byte> report)
    {
        if (report.IsEmpty) return null;
        if (pid is PidDualSense or PidDualSenseEdge)
        {
            byte status;
            bool plugged;
            if (report[0] == 0x01 && report.Length >= 54) { status = report[53]; plugged = true; }
            else if (report[0] == 0x31 && report.Length >= 55) { status = report[54]; plugged = false; }
            else return null;

            int rawLevel = status & 0x0F;
            int chargeState = (status >> 4) & 0x0F;
            return chargeState switch
            {
                0x02 => (100, plugged, false),
                0x01 => (Math.Min(rawLevel * 10 + 5, 100), true, true),
                0x00 => (Math.Min(rawLevel * 10 + 5, 100), plugged, false),
                _ => null,
            };
        }

        if (pid is PidDs4V1 or PidDs4V2)
        {
            byte status;
            bool usb;
            if (report[0] == 0x01 && report.Length >= 31) { status = report[30]; usb = true; }
            else if (report[0] == 0x11 && report.Length >= 33) { status = report[32]; usb = false; }
            else return null;

            int rawLevel = status & 0x0F;
            bool cable = (status & 0x10) != 0;
            bool charging = cable && rawLevel < 11;
            int level = cable
                ? (rawLevel >= 11 ? 100 : Math.Min(rawLevel * 10, 100))
                : Math.Min(rawLevel * 10 + 5, 100);
            return (level, usb || cable, charging);
        }

        return null;
    }

    private static string? NormalizeAddress(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return null;
        string clean = new string(serial.Where(c => c is not (':' or '-' or ' ')).ToArray()).ToUpperInvariant();
        return clean.Length == 12 && clean.All(Uri.IsHexDigit) ? clean : null;
    }
}
