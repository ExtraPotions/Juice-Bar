using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace JuiceBar;

// Read-only Logitech HID++ 2.0 battery reader for Unifying / Bolt / Lightspeed receivers and
// direct USB devices. Queries only IRoot (0x0000), DeviceNameType (0x0005), UnifiedBattery
// (0x1004), BatteryStatus (0x1000), and BatteryVoltage (0x1001).
internal static class LogitechHid
{
    public const ushort LogitechVid = 0x046D;
    private const ushort VendorPage = 0xFF00;
    private const byte ReportShort = 0x10, ReportLong = 0x11, SwId = 0x0A;
    private const ushort FeatRoot = 0x0000, FeatNameType = 0x0005, FeatBatteryStatus = 0x1000,
        FeatBatteryVoltage = 0x1001, FeatUnifiedBattery = 0x1004;
    private const int ProbeTimeoutMs = 80, QueryTimeoutMs = 150;

    public readonly record struct Reading(string Name, string Address, int Level, string? Category, bool Plugged, bool Charging);

    public static List<Reading> Read()
    {
        var list = new List<Reading>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dev in Hid.OpenVendor(LogitechVid,
                     (_, caps) => caps.UsagePage == VendorPage && caps.Output >= 20 && caps.Input >= 20,
                     overlapped: true))
        {
            using var h = dev.Handle;
            bool anySlot = false;
            for (byte slot = 1; slot <= 6; slot++)
            {
                if (TryReadDevice(h, dev.Caps, dev.Pid, slot, ProbeTimeoutMs) is not { } r) continue;
                anySlot = true;
                if (seen.Add(r.Address)) list.Add(r);
            }
            if (!anySlot && TryReadDevice(h, dev.Caps, dev.Pid, 0xFF, QueryTimeoutMs) is { } direct && seen.Add(direct.Address))
                list.Add(direct);
        }
        return list;
    }

    private static Reading? TryReadDevice(SafeFileHandle h, Hid.Caps caps, ushort pid, byte devIdx, int probeTimeoutMs)
    {
        // Resolve one battery feature first; this doubles as a fast online probe for receiver slots.
        (int Level, bool Plugged, bool Charging)? bat = null;
        if (GetFeatureIndex(h, caps, devIdx, FeatUnifiedBattery, probeTimeoutMs) is byte uIdx && uIdx > 0)
        {
            if (Query(h, caps, devIdx, uIdx, (byte)(0x10 | SwId), 0, 0, QueryTimeoutMs) is { } r)
                bat = ParseUnifiedBattery(r.AsSpan(4));
        }
        else if (GetFeatureIndex(h, caps, devIdx, FeatBatteryStatus, probeTimeoutMs) is byte sIdx && sIdx > 0)
        {
            if (Query(h, caps, devIdx, sIdx, (byte)(0x00 | SwId), 0, 0, QueryTimeoutMs) is { } r)
                bat = ParseBatteryStatus(r.AsSpan(4));
        }
        else if (GetFeatureIndex(h, caps, devIdx, FeatBatteryVoltage, probeTimeoutMs) is byte vIdx && vIdx > 0)
        {
            if (Query(h, caps, devIdx, vIdx, (byte)(0x00 | SwId), 0, 0, QueryTimeoutMs) is { } r)
                bat = ParseBatteryVoltage(r.AsSpan(4));
        }
        if (bat is not { } b) return null;

        var (name, category) = ReadNameAndCategory(h, caps, devIdx);
        name ??= Hid.GetProductString(h) ?? "Logitech Device";
        string addr = $"USB-046D-{pid:X4}-{devIdx:X2}";
        return new Reading(name, addr, b.Level, category, b.Plugged, b.Charging);
    }

    private static (string? Name, string? Category) ReadNameAndCategory(SafeFileHandle h, Hid.Caps caps, byte devIdx)
    {
        if (GetFeatureIndex(h, caps, devIdx, FeatNameType, QueryTimeoutMs) is not byte idx || idx == 0)
            return (null, null);

        string? category = null;
        if (Query(h, caps, devIdx, idx, (byte)(0x20 | SwId), 0, 0, QueryTimeoutMs) is { } typeResp)
            category = typeResp[4] switch
            {
                0 or 2 => "Input.Keyboard",
                3 or 4 or 5 => "Input.Mouse",
                8 => "Communication.Headset",
                _ => null,
            };

        string? name = null;
        if (Query(h, caps, devIdx, idx, (byte)(0x00 | SwId), 0, 0, QueryTimeoutMs) is { } cntResp)
        {
            int total = Math.Min((int)cntResp[4], 64);
            var sb = new StringBuilder(total);
            for (int offset = 0; offset < total && offset < 64;)
            {
                if (Query(h, caps, devIdx, idx, (byte)(0x10 | SwId), (byte)offset, 0, QueryTimeoutMs) is not { } chunk) break;
                int take = Math.Min(16, total - offset);
                for (int i = 0; i < take; i++)
                {
                    byte ch = chunk[4 + i];
                    if (ch == 0) { offset = total; break; }
                    if (ch is >= 0x20 and < 0x7F) sb.Append((char)ch);
                }
                offset += 16;
            }
            if (sb.Length > 0) name = sb.ToString().Trim();
        }
        return (name, category);
    }

    private static byte? GetFeatureIndex(SafeFileHandle h, Hid.Caps caps, byte devIdx, ushort featureId, int timeoutMs)
    {
        var resp = Query(h, caps, devIdx, (byte)FeatRoot, SwId, (byte)(featureId >> 8), (byte)featureId, timeoutMs);
        return resp is null ? null : resp[4];
    }

    private static byte[]? Query(SafeFileHandle h, Hid.Caps caps, byte devIdx, byte featIdx, byte fnSw, byte p0, byte p1, int timeoutMs)
    {
        int len = Math.Max(caps.Output, caps.Input);
        IntPtr buf = Marshal.AllocHGlobal(len);
        try
        {
            var req = new byte[caps.Output];
            req[0] = ReportLong;
            req[1] = devIdx;
            req[2] = featIdx;
            req[3] = fnSw;
            req[4] = p0;
            req[5] = p1;
            Marshal.Copy(req, 0, buf, req.Length);
            if (Hid.Transfer(h, write: true, buf, req.Length, timeoutMs) <= 0) return null;

            long deadline = Environment.TickCount64 + timeoutMs;
            var resp = new byte[caps.Input];
            for (int tries = 0; tries < 8; tries++)
            {
                int left = (int)(deadline - Environment.TickCount64);
                if (left <= 0) return null;
                int n = Hid.Transfer(h, write: false, buf, caps.Input, left);
                if (n < 7) return null;
                Marshal.Copy(buf, resp, 0, Math.Min(n, resp.Length));
                if (resp[0] == ReportLong && resp[1] == devIdx && resp[2] == featIdx && resp[3] == fnSw)
                    return resp;
                if ((resp[0] == ReportLong && resp[1] == devIdx && resp[2] == 0xFF && resp[3] == featIdx && resp[4] == fnSw) ||
                    (resp[0] == ReportShort && resp[1] == devIdx && resp[2] == 0x8F))
                    return null;
            }
            return null;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    internal static (int Level, bool Plugged, bool Charging)? ParseUnifiedBattery(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 3) return null;
        int pct = payload[0], bucket = payload[1], status = payload[2];
        if (status >= 5) return null;
        bool charging = status is 1 or 2 or 4;
        bool plugged = charging || status == 3;
        int level = pct is >= 1 and <= 100
            ? pct
            : bucket switch { 1 => 5, 2 => 20, 3 => 55, 4 => 100, _ => -1 };
        return level >= 0 ? (level, plugged, charging) : null;
    }

    internal static (int Level, bool Plugged, bool Charging)? ParseBatteryStatus(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 3) return null;
        int pct = payload[0], status = payload[2];
        if (pct is <= 0 or > 100 || status >= 5) return null;
        bool charging = status is 1 or 2 or 4;
        bool plugged = charging || status == 3;
        return (pct, plugged, charging);
    }

    internal static (int Level, bool Plugged, bool Charging)? ParseBatteryVoltage(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 3) return null;
        int mv = (payload[0] << 8) | payload[1];
        byte flags = payload[2];
        if (mv < 2500 || mv > 5000) return null;
        bool charging = (flags & 0x80) != 0;
        bool plugged = charging || (flags & 0x40) != 0;
        int level = mv switch
        {
            <= 3500 => 0,
            <= 3700 => (int)Math.Round((mv - 3500) * 15.0 / 200.0),
            <= 3850 => 15 + (int)Math.Round((mv - 3700) * 35.0 / 150.0),
            <= 4050 => 50 + (int)Math.Round((mv - 3850) * 35.0 / 200.0),
            <= 4180 => 85 + (int)Math.Round((mv - 4050) * 15.0 / 130.0),
            _ => 100,
        };
        return (Math.Clamp(level, 0, 100), plugged, charging);
    }
}
