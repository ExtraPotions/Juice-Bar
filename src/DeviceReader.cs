using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace JuiceBar;

// Plugged: a USB device with the same USB vendor/product ID as this Bluetooth device is present,
// i.e. it is on a cable. Battery is then the last level Windows received over Bluetooth, unless
// LiveUsb is set: a cabled Keychron mouse reports its level (and Charging) over USB.
internal sealed record BtDevice(string Name, string Address, bool Connected, int? Battery, string? Category,
    bool Plugged = false, bool LiveUsb = false, bool Charging = false, DeviceIcon Icon = DeviceIcon.Auto,
    string? BatteryDetails = null);

// Windows stores the battery level on the BTHLE\DEV_ node for LE devices and on the
// Hands-Free AG child for classic headsets, so nodes are grouped by container ID.
internal static partial class DeviceReader
{
    private static DEVPROPKEY BatteryKey = new("104EA319-6EE2-4701-BD47-8DDBF425BBE5", 2);
    private static DEVPROPKEY ConnectedKey = new("83DA6326-97A6-4088-9453-A1923F573B29", 15);
    private static DEVPROPKEY ContainerKey = new("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C", 2);
    private static DEVPROPKEY FriendlyNameKey = new("A45C254E-DF1C-4EFD-8020-67D146A850E0", 14);
    private static DEVPROPKEY NameKey = new("B725F130-47EF-101A-A5F1-02608C9EBAC0", 10);
    private static DEVPROPKEY CategoryKey = new("78C34FC8-104A-4ACA-9EA4-524D52996E57", 90);
    private static DEVPROPKEY AddressKey = new("2BD67D8B-8BEB-48D5-87E0-6CDA3428040A", 1);

    // Bluetooth child IDs carry the Device ID profile, e.g. "_DEV_VID&023434_PID&D033" (LE) or
    // "_VID&0002045E_PID&02FD" (classic). The 02 / 0002 source prefix means a USB-IF vendor ID.
    [GeneratedRegex(@"VID&(?:02|0002)([0-9A-F]{4})_PID&([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex BtUsbIds();

    [GeneratedRegex(@"^USB\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex UsbIds();

    public static List<BtDevice> Read()
    {
        var roots = new Dictionary<Guid, (string Name, string Address, bool Connected, string? Category)>();
        var batteries = new Dictionary<Guid, List<int>>();
        var btUsbIds = new Dictionary<Guid, List<string>>();
        var usbPresent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scratch = new byte[512];

        IntPtr set = Native.SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, Native.DIGCF_PRESENT | Native.DIGCF_ALLCLASSES);
        if (set == new IntPtr(-1)) return new();
        try
        {
            var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var idBuf = new char[512];
            for (uint i = 0; Native.SetupDiEnumDeviceInfo(set, i, ref data); i++)
            {
                if (!Native.SetupDiGetDeviceInstanceIdW(set, ref data, idBuf, idBuf.Length, out int len)) continue;
                string id = new string(idBuf, 0, Math.Max(0, len - 1));

                if (UsbIds().Match(id) is { Success: true } usb)
                {
                    usbPresent.Add($"{usb.Groups[1].Value}:{usb.Groups[2].Value}");
                    continue;
                }
                if (!id.StartsWith("BTH", StringComparison.OrdinalIgnoreCase)) continue;

                var container = GetGuid(set, ref data, ContainerKey, scratch);
                if (container is null) continue;

                if (BtUsbIds().Match(id) is { Success: true } bt)
                {
                    string vidPid = $"{bt.Groups[1].Value}:{bt.Groups[2].Value}";
                    if (!btUsbIds.TryGetValue(container.Value, out var list))
                        btUsbIds[container.Value] = list = new();
                    if (!list.Contains(vidPid, StringComparer.OrdinalIgnoreCase))
                        list.Add(vidPid);
                }

                if (id.StartsWith(@"BTHENUM\DEV_", StringComparison.OrdinalIgnoreCase) ||
                    id.StartsWith(@"BTHLE\DEV_", StringComparison.OrdinalIgnoreCase))
                {
                    string name = (GetString(set, ref data, FriendlyNameKey, scratch) ?? GetString(set, ref data, NameKey, scratch) ?? id).Trim();
                    string address = (GetString(set, ref data, AddressKey, scratch) ?? id).ToUpperInvariant();
                    bool connected = GetBool(set, ref data, ConnectedKey, scratch) ?? false;
                    string? category = GetString(set, ref data, CategoryKey, scratch)?.Split('\0')[0];
                    if (roots.TryGetValue(container.Value, out var prev))
                    {
                        bool newHasName = !name.StartsWith("BTH", StringComparison.OrdinalIgnoreCase);
                        bool prevHasName = !prev.Name.StartsWith("BTH", StringComparison.OrdinalIgnoreCase);
                        bool newHasAddr = !address.StartsWith("BTH", StringComparison.OrdinalIgnoreCase);
                        bool prevHasAddr = !prev.Address.StartsWith("BTH", StringComparison.OrdinalIgnoreCase);
                        name = !prevHasName && newHasName ? name : prev.Name;
                        address = !prevHasAddr && newHasAddr ? address : prev.Address;
                        connected = prev.Connected || connected;
                        category = prev.Category ?? category;
                    }
                    roots[container.Value] = (name, address, connected, category);
                }

                var battery = GetByte(set, ref data, BatteryKey, scratch);
                if (battery is <= 100)
                {
                    if (!batteries.TryGetValue(container.Value, out var list))
                        batteries[container.Value] = list = new();
                    list.Add(battery.Value);
                }
            }
        }
        finally { Native.SetupDiDestroyDeviceInfoList(set); }

        var devices = roots
            .Select(kv =>
            {
                string? matchedUsb = btUsbIds.TryGetValue(kv.Key, out var usbCandidates)
                    ? usbCandidates.FirstOrDefault(c => usbPresent.Contains(c) &&
                          c.StartsWith($"{KeychronUsb.KeychronVid:X4}:", StringComparison.OrdinalIgnoreCase))
                      ?? usbCandidates.FirstOrDefault(usbPresent.Contains)
                    : null;
                var (level, details) = batteries.TryGetValue(kv.Key, out var bl) ? CombineBatteries(bl) : (null, null);
                var d = new BtDevice(kv.Value.Name, kv.Value.Address, kv.Value.Connected,
                    level, kv.Value.Category, matchedUsb is not null, BatteryDetails: details);
                if (matchedUsb is not null &&
                    matchedUsb.StartsWith($"{KeychronUsb.KeychronVid:X4}:", StringComparison.OrdinalIgnoreCase) &&
                    KeychronUsb.TryRead(Convert.ToUInt16(matchedUsb[5..], 16)) is { } r)
                    d = d with { Battery = r.Level, LiveUsb = true, Charging = r.Charging, BatteryDetails = null };
                return d;
            })
            .ToList();

        // A Fractal Scape on its USB dongle is disconnected from Windows' Bluetooth, so its level
        // comes from the dongle and goes onto the paired device (or a new entry if unpaired).
        if (usbPresent.Contains($"{FractalUsb.Vid:X4}:{FractalUsb.DonglePid:X4}"))
        {
            if (FractalUsb.TryRead() is { } f)
            {
                int i = devices.FindIndex(d => d.Address == f.BtAddress);
                if (i >= 0) devices[i] = devices[i] with { Connected = true, Battery = f.Level };
                else devices.Add(new BtDevice("Fractal Scape", f.BtAddress ?? "USB-36BC-0001", true, f.Level, "Communication.Headset"));
            }
        }
        else
        {
            FractalUsb.ClearCache();
        }

        // XInput wireless/adapter controllers (avoids duplicating already-reported Bluetooth Xbox pads).
        var xinput = XInputBattery.Read();
        if (xinput.Count > 0)
        {
            int connectedPads = devices.Count(d => d.Connected &&
                d.Category?.StartsWith("Input.Gaming", StringComparison.OrdinalIgnoreCase) == true);
            int xi = 0;
            for (int i = 0; i < devices.Count && xi < xinput.Count; i++)
            {
                var d = devices[i];
                if (d.Connected && d.Battery is null &&
                    d.Category?.StartsWith("Input.Gaming", StringComparison.OrdinalIgnoreCase) == true)
                    devices[i] = d with { Battery = xinput[xi++].Level };
            }
            for (int extra = connectedPads; extra < xinput.Count; extra++)
                devices.Add(new BtDevice($"Xbox Controller {xinput[extra].Index + 1}", $"XINPUT-{xinput[extra].Index + 1}",
                    true, xinput[extra].Level, "Input.Gaming"));
        }

        // Sony DualSense / DualShock 4 (passive read-only HID when USB or controller is present).
        bool checkSony = usbPresent.Any(u => u.StartsWith($"{SonyHid.SonyVid:X4}:", StringComparison.OrdinalIgnoreCase)) ||
            devices.Any(d => d.Connected && (d.Category?.StartsWith("Input.Gaming", StringComparison.OrdinalIgnoreCase) == true ||
                d.Name.Contains("Wireless Controller", StringComparison.OrdinalIgnoreCase) ||
                d.Name.Contains("DualSense", StringComparison.OrdinalIgnoreCase)));
        if (checkSony)
        {
            foreach (var s in SonyHid.Read())
            {
                int i = devices.FindIndex(d => string.Equals(d.Address, s.Address, StringComparison.OrdinalIgnoreCase));
                if (i >= 0) devices[i] = devices[i] with { Connected = true, Battery = s.Level, Plugged = s.Plugged, LiveUsb = s.Plugged, Charging = s.Charging };
                else devices.Add(new BtDevice(s.Name, s.Address, true, s.Level, "Input.Gaming", s.Plugged, s.Plugged, s.Charging));
            }
        }

        // Logitech HID++ 2.0 (only when a Logitech USB receiver/device is attached).
        if (usbPresent.Any(u => u.StartsWith($"{LogitechHid.LogitechVid:X4}:", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var l in LogitechHid.Read())
            {
                int i = devices.FindIndex(d => string.Equals(d.Name, l.Name, StringComparison.OrdinalIgnoreCase));
                if (i >= 0) devices[i] = devices[i] with { Connected = true, Battery = l.Level, Plugged = l.Plugged, LiveUsb = l.Plugged, Charging = l.Charging };
                else devices.Add(new BtDevice(l.Name, l.Address, true, l.Level, l.Category, l.Plugged, l.Plugged, l.Charging));
            }
        }

        return devices
            .OrderBy(d => CategoryOrder(d.Category, d.Name, d.Icon))
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Address, StringComparer.Ordinal)
            .ToList();
    }

    internal static (int? Level, string? Details) CombineBatteries(IEnumerable<int> readings)
    {
        var distinct = readings.Where(v => v is >= 0 and <= 100).Distinct().OrderBy(v => v).ToList();
        if (distinct.Count == 0) return (null, null);
        if (distinct.Count == 1) return (distinct[0], null);
        return (distinct[0], string.Join(" / ", distinct.Select(v => $"{v}%")));
    }

    public static int CategoryOrder(string? category, string name, DeviceIcon icon = DeviceIcon.Auto)
    {
        if (icon != DeviceIcon.Auto)
            return icon switch
            {
                DeviceIcon.Mouse => 0,
                DeviceIcon.Keyboard => 1,
                DeviceIcon.Headphones or DeviceIcon.Headset or DeviceIcon.Earbuds => 2,
                DeviceIcon.Controller => 3,
                DeviceIcon.Speaker => 4,
                DeviceIcon.Pen => 5,
                _ => 6,
            };
        string c = category ?? "";
        if (c.StartsWith("Input.Mouse", StringComparison.OrdinalIgnoreCase)) return 0;
        if (c.StartsWith("Input.Keyboard", StringComparison.OrdinalIgnoreCase)) return 1;
        if (c.Contains("Headset", StringComparison.OrdinalIgnoreCase) ||
            c.Contains("Headphone", StringComparison.OrdinalIgnoreCase) ||
            c.Contains("Earbud", StringComparison.OrdinalIgnoreCase)) return 2;
        if (c.StartsWith("Input.Gaming", StringComparison.OrdinalIgnoreCase)) return 3;
        if (c.Contains("Speaker", StringComparison.OrdinalIgnoreCase)) return 4;
        if (c.StartsWith("Input.Pen", StringComparison.OrdinalIgnoreCase)) return 5;
        return 6;
    }

    private static ReadOnlySpan<byte> GetRaw(IntPtr set, ref SP_DEVINFO_DATA data, DEVPROPKEY key, byte[] scratch)
    {
        if (Native.SetupDiGetDevicePropertyW(set, ref data, ref key, out _, scratch, scratch.Length, out int size, 0))
            return size > 0 ? scratch.AsSpan(0, size) : ReadOnlySpan<byte>.Empty;
        if (size <= scratch.Length) return ReadOnlySpan<byte>.Empty;
        var buf = new byte[size];
        return Native.SetupDiGetDevicePropertyW(set, ref data, ref key, out _, buf, size, out size, 0) && size > 0
            ? buf.AsSpan(0, size)
            : ReadOnlySpan<byte>.Empty;
    }

    private static string? GetString(IntPtr set, ref SP_DEVINFO_DATA data, DEVPROPKEY key, byte[] scratch)
    {
        var raw = GetRaw(set, ref data, key, scratch);
        return raw.IsEmpty ? null : System.Text.Encoding.Unicode.GetString(raw).TrimEnd('\0');
    }

    private static Guid? GetGuid(IntPtr set, ref SP_DEVINFO_DATA data, DEVPROPKEY key, byte[] scratch)
    {
        var raw = GetRaw(set, ref data, key, scratch);
        return raw.Length == 16 ? new Guid(raw) : null;
    }

    private static byte? GetByte(IntPtr set, ref SP_DEVINFO_DATA data, DEVPROPKEY key, byte[] scratch)
    {
        var raw = GetRaw(set, ref data, key, scratch);
        return raw.Length >= 1 ? raw[0] : null;
    }

    private static bool? GetBool(IntPtr set, ref SP_DEVINFO_DATA data, DEVPROPKEY key, byte[] scratch)
    {
        var raw = GetRaw(set, ref data, key, scratch);
        return raw.Length >= 1 ? raw[0] != 0 : null;
    }
}
