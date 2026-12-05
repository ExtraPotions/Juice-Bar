using System.Runtime.InteropServices;

namespace JuiceBar;

// Read-only XInput battery readings (Xbox Wireless Adapter and Bluetooth/wireless controllers).
internal static class XInputBattery
{
    private const byte DevTypeGamepad = 0;
    private const byte BatteryTypeAlkaline = 2, BatteryTypeNimh = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_BATTERY_INFORMATION
    {
        public byte BatteryType;
        public byte BatteryLevel;
    }

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputGetBatteryInformation(uint dwUserIndex, byte devType, out XINPUT_BATTERY_INFORMATION info);

    public readonly record struct Reading(int Index, int Level);

    public static List<Reading> Read()
    {
        var list = new List<Reading>();
        try
        {
            for (uint i = 0; i < 4; i++)
            {
                if (XInputGetBatteryInformation(i, DevTypeGamepad, out var info) != 0) continue;
                if (info.BatteryType is not (BatteryTypeAlkaline or BatteryTypeNimh)) continue;
                int level = info.BatteryLevel switch
                {
                    0 => 5,
                    1 => 25,
                    2 => 65,
                    3 => 100,
                    _ => -1,
                };
                if (level >= 0) list.Add(new Reading((int)i, level));
            }
        }
        catch (DllNotFoundException) { }
        return list;
    }
}
