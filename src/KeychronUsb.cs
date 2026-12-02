namespace JuiceBar;

// Battery over USB for cabled Keychron mice, using the read-only "get device info" command of
// Keychron Launcher's 1k protocol: feature report 81 = [6, 0...], read back report 81, where
// byte 11 is the level and byte 12 & 3 is the charging state (non-zero = charging).
// Keychron keyboards (QMK) have no battery command over USB, so they are not queried.
internal static class KeychronUsb
{
    public const ushort KeychronVid = 0x3434;
    private const byte ReportId = 81, CmdDeviceInfo = 6;
    private const ushort VendorPage = 0x8C, VendorUsage = 0x01;

    public readonly record struct Reading(int Level, bool Charging);

    // Returns the reading for the cabled device with this product ID, or null if it can't be read.
    public static Reading? TryRead(ushort pid)
    {
        foreach (var (handle, caps) in Hid.Open(KeychronVid, pid, VendorPage, VendorUsage))
        {
            using var h = handle;
            if (caps.Feature < 21) continue;

            var req = new byte[21];
            req[0] = ReportId;
            req[1] = CmdDeviceInfo;
            if (!Hid.HidD_SetFeature(h, req, req.Length)) continue;
            Thread.Sleep(250);
            var resp = new byte[21];
            resp[0] = ReportId;
            if (!Hid.HidD_GetFeature(h, resp, resp.Length)) continue;

            // Reply: [81, 6, ver lo, ver hi, vid lo, vid hi, pid lo, pid hi, fw, fw, mode, level, state, ...]
            ushort vid = (ushort)(resp[4] | resp[5] << 8), rpid = (ushort)(resp[6] | resp[7] << 8);
            if (resp[1] != CmdDeviceInfo || vid != KeychronVid || rpid != pid || resp[11] > 100) continue;
            return new Reading(resp[11], (resp[12] & 3) != 0);
        }
        return null;
    }
}
