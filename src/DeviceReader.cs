using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace JuiceBar;

// Plugged: a USB device with the same USB vendor/product ID as this Bluetooth device is present,
// i.e. it is on a cable. Battery is then the last level Windows received over Bluetooth, unless
// LiveUsb is set: a cabled Keychron mouse reports its level (and Charging) over USB.
internal sealed record BtDevice(string Name, string Address, bool Connected, int? Battery, string? Category,
    bool Plugged = false, bool LiveUsb = false, bool Charging = false);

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
        var batteries = new Dictionary<Guid, int>();
        var btUsbId = new Dictionary<Guid, string>();
        var usbPresent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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

                var container = GetGuid(set, ref data, ContainerKey);
                if (container is null) continue;

                if (BtUsbIds().Match(id) is { Success: true } bt)
                    btUsbId[container.Value] = $"{bt.Groups[1].Value}:{bt.Groups[2].Value}";

                if (id.StartsWith(@"BTHENUM\DEV_", StringComparison.OrdinalIgnoreCase) ||
                    id.StartsWith(@"BTHLE\DEV_", StringComparison.OrdinalIgnoreCase))
                {
                    string name = GetString(set, ref data, FriendlyNameKey) ?? GetString(set, ref data, NameKey) ?? id;
                    string address = GetString(set, ref data, AddressKey) ?? id;
                    bool connected = GetBool(set, ref data, ConnectedKey) ?? false;
                    string? category = GetString(set, ref data, CategoryKey)?.Split('\0')[0];
                    roots[container.Value] = (name.Trim(), address.ToUpperInvariant(), connected, category);
                }

                var battery = GetByte(set, ref data, BatteryKey);
                if (battery is not null) batteries[container.Value] = battery.Value;
            }
        }
        finally { Native.SetupDiDestroyDeviceInfoList(set); }

        var devices = roots
            .Select(kv =>
            {
                var d = new BtDevice(kv.Value.Name, kv.Value.Address, kv.Value.Connected,
                    batteries.TryGetValue(kv.Key, out var b) ? Math.Clamp(b, 0, 100) : null, kv.Value.Category,
                    btUsbId.TryGetValue(kv.Key, out var u) && usbPresent.Contains(u));
                if (d.Plugged && u!.StartsWith($"{KeychronUsb.KeychronVid:X4}:", StringComparison.OrdinalIgnoreCase) &&
                    KeychronUsb.TryRead(Convert.ToUInt16(u[5..], 16)) is { } r)
                    d = d with { Battery = r.Level, LiveUsb = true, Charging = r.Charging };
                return d;
            })
            .ToList();

        // A Fractal Scape on its USB dongle is disconnected from Windows' Bluetooth, so its level
        // comes from the dongle and goes onto the paired device (or a new entry if unpaired).
        if (usbPresent.Contains($"{FractalUsb.Vid:X4}:{FractalUsb.DonglePid:X4}") && FractalUsb.TryRead() is { } f)
        {
            int i = devices.FindIndex(d => d.Address == f.BtAddress);
            if (i >= 0) devices[i] = devices[i] with { Connected = true, Battery = f.Level };
            else devices.Add(new BtDevice("Fractal Scape", f.BtAddress ?? "USB-36BC-0001", true, f.Level, "Communication.Headset"));
        }

        return devices.OrderBy(d => d.Address, StringComparer.Ordinal).ToList();
    }

    private static byte[]? GetRaw(IntPtr set, ref SP_DEVINFO_DATA data, DEVPROPKEY key)
    {
        Native.SetupDiGetDevicePropertyW(set, ref data, ref key, out _, null, 0, out int size, 0);
        if (size <= 0) return null;
        var buf = new byte[size];
        return Native.SetupDiGetDevicePropertyW(set, ref data, ref key, out _, buf, size, out _, 0) ? buf : null;
    }

    private static string? GetString(IntPtr set, ref SP_DEVINFO_DATA data, DEVPROPKEY key)
    {
        var raw = GetRaw(set, ref data, key);
        return raw is null ? null : System.Text.Encoding.Unicode.GetString(raw).TrimEnd('\0');
    }

    private static Guid? GetGuid(IntPtr set, ref SP_DEVINFO_DATA data, DEVPROPKEY key)
    {
        var raw = GetRaw(set, ref data, key);
        return raw is { Length: 16 } ? new Guid(raw) : null;
    }

    private static byte? GetByte(IntPtr set, ref SP_DEVINFO_DATA data, DEVPROPKEY key)
    {
        var raw = GetRaw(set, ref data, key);
        return raw is { Length: >= 1 } ? raw[0] : null;
    }

    private static bool? GetBool(IntPtr set, ref SP_DEVINFO_DATA data, DEVPROPKEY key)
    {
        var raw = GetRaw(set, ref data, key);
        return raw is { Length: >= 1 } ? raw[0] != 0 : null;
    }
}
