using System.Text.Json;
using JuiceBar;

int passed = 0, failed = 0;

void Test(string name, Action body)
{
    try
    {
        body();
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}: {ex.Message}");
    }
}

void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

void AssertEqual<T>(T expected, T actual, string label = "")
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{label} expected '{expected}', got '{actual}'".Trim());
}

// ---- BatteryTracker ----

Test("BatteryTracker: discharge ETA after steady drop", () =>
{
    var tracker = new BatteryTracker();
    var dev = new BtDevice("Mouse", "AA", true, 80, "Input.Mouse");
    tracker.Record(new[] { dev }, nowMs: 0);
    tracker.Record(new[] { dev with { Battery = 78 } }, nowMs: 6 * 60_000);
    string? eta = tracker.TryFormatEstimate(dev with { Battery = 78 });
    Assert(eta is not null && eta.EndsWith("left", StringComparison.Ordinal), $"expected discharge ETA, got '{eta}'");
});

Test("BatteryTracker: charge ETA to full", () =>
{
    var tracker = new BatteryTracker();
    var dev = new BtDevice("Mouse", "AA", true, 50, "Input.Mouse", Plugged: true, LiveUsb: true, Charging: true);
    tracker.Record(new[] { dev }, nowMs: 0);
    tracker.Record(new[] { dev with { Battery = 60 } }, nowMs: 6 * 60_000);
    string? eta = tracker.TryFormatEstimate(dev with { Battery = 60 });
    AssertEqual("~24m to full", eta);
});

Test("BatteryTracker: rejects window shorter than 5 minutes", () =>
{
    var tracker = new BatteryTracker();
    var dev = new BtDevice("Mouse", "AA", true, 80, "Input.Mouse");
    tracker.Record(new[] { dev }, nowMs: 0);
    tracker.Record(new[] { dev with { Battery = 75 } }, nowMs: 4 * 60_000);
    AssertEqual(null, tracker.TryFormatEstimate(dev with { Battery = 75 }));
});

Test("BatteryTracker: gap > 10 minutes resets track", () =>
{
    var tracker = new BatteryTracker();
    var dev = new BtDevice("Mouse", "AA", true, 80, "Input.Mouse");
    tracker.Record(new[] { dev }, nowMs: 0);
    tracker.Record(new[] { dev with { Battery = 70 } }, nowMs: 11 * 60_000);
    AssertEqual(null, tracker.TryFormatEstimate(dev with { Battery = 70 }));
});

Test("BatteryTracker: ResetGaps clears all history", () =>
{
    var tracker = new BatteryTracker();
    var dev = new BtDevice("Mouse", "AA", true, 80, "Input.Mouse");
    tracker.Record(new[] { dev }, nowMs: 0);
    tracker.Record(new[] { dev with { Battery = 76 } }, nowMs: 6 * 60_000);
    Assert(tracker.TryFormatEstimate(dev with { Battery = 76 }) is not null, "expected estimate before ResetGaps");
    tracker.ResetGaps();
    AssertEqual(null, tracker.TryFormatEstimate(dev with { Battery = 76 }));
});

// ---- AlertBanner ----

Test("AlertBanner: low battery threshold and +5% hysteresis", () =>
{
    var alerted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var dev = new BtDevice("Headset", "BB", true, 26, "Communication.Headset");
    Assert(!AlertBanner.UpdateAlertState(dev, 25, false, alerted), "26% should not alert at 25% threshold");
    Assert(AlertBanner.UpdateAlertState(dev with { Battery = 25 }, 25, false, alerted), "25% should alert once");
    Assert(!AlertBanner.UpdateAlertState(dev with { Battery = 24 }, 25, false, alerted), "should not repeat while still low");
    Assert(!AlertBanner.UpdateAlertState(dev with { Battery = 29 }, 25, false, alerted), "29% is below 30% hysteresis reset");
    Assert(!AlertBanner.UpdateAlertState(dev with { Battery = 25 }, 25, false, alerted), "still suppressed until >= 30%");
    Assert(!AlertBanner.UpdateAlertState(dev with { Battery = 30 }, 25, false, alerted), "30% clears alerted state");
    Assert(AlertBanner.UpdateAlertState(dev with { Battery = 25 }, 25, false, alerted), "re-arms after hysteresis reset");
});

Test("AlertBanner: disabled, hidden, or plugged suppresses low battery alert", () =>
{
    var alerted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var dev = new BtDevice("Mouse", "CC", true, 10, "Input.Mouse");
    Assert(!AlertBanner.UpdateAlertState(dev, 0, false, alerted), "threshold 0 disables alert");
    Assert(!AlertBanner.UpdateAlertState(dev, 20, true, alerted), "hidden suppresses alert");
    Assert(!AlertBanner.UpdateAlertState(dev with { Plugged = true }, 20, false, alerted), "plugged suppresses alert");
});

Test("AlertBanner: full charge alert requires prior charging or <100% observation", () =>
{
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var alerted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var fullPlugged = new BtDevice("Mouse", "DD", true, 100, "Input.Mouse", Plugged: true);

    Assert(!AlertBanner.UpdateFullChargeState(fullPlugged, true, false, seen, alerted), "already at 100% at startup should not alert");
    Assert(!AlertBanner.UpdateFullChargeState(fullPlugged with { Battery = 90, Charging = true }, true, false, seen, alerted), "90% charging arms tracker");
    Assert(AlertBanner.UpdateFullChargeState(fullPlugged, true, false, seen, alerted), "hitting 100% triggers once");
    Assert(!AlertBanner.UpdateFullChargeState(fullPlugged, true, false, seen, alerted), "does not repeat while plugged at 100%");
    Assert(!AlertBanner.UpdateFullChargeState(fullPlugged with { Plugged = false, Charging = false }, true, false, seen, alerted), "unplugging clears state");
    Assert(!AlertBanner.UpdateFullChargeState(fullPlugged, true, false, seen, alerted), "re-plugging at 100% does not false-trigger");
});

// ---- TrayIcon.FormatTooltip ----

Test("TrayIcon: NOTIFYICONDATAW is blittable UTF-16 (976 bytes on x64)", () =>
{
    AssertEqual(976, System.Runtime.InteropServices.Marshal.SizeOf<NOTIFYICONDATAW>(), "Marshal.SizeOf");
    AssertEqual(976, System.Runtime.CompilerServices.Unsafe.SizeOf<NOTIFYICONDATAW>(), "Unsafe.SizeOf");
});

Test("TrayIcon: empty list formats idle text", () =>
{
    string tip = TrayIcon.FormatTooltip(Array.Empty<BtDevice>(), "No Bluetooth devices connected");
    AssertEqual("Juice Bar\nNo Bluetooth devices connected", tip);
});

Test("TrayIcon: multi-battery details and 127-char limit", () =>
{
    var many = Enumerable.Range(1, 10)
        .Select(i => new BtDevice($"Long Device Name Number {i}", $"A{i}", true, 50 + i, "Input.Mouse"))
        .ToList();
    string tip = TrayIcon.FormatTooltip(many, "Idle");
    Assert(tip.Length <= 127, $"tooltip length {tip.Length} exceeded 127");
    Assert(tip.Contains("more", StringComparison.Ordinal), $"expected overflow indicator in '{tip}'");

    var multi = new[] { new BtDevice("Earbuds", "E1", true, 45, "Communication.Headset", BatteryDetails: "45% / 80%") };
    AssertEqual("Juice Bar\nEarbuds: 45% / 80%", TrayIcon.FormatTooltip(multi, "Idle"));
});

// ---- DeviceReader.CombineBatteries ----

Test("DeviceReader: CombineBatteries handles empty, duplicate, and multi readings", () =>
{
    AssertEqual((null, null), DeviceReader.CombineBatteries(Array.Empty<int>()));
    AssertEqual((80, null), DeviceReader.CombineBatteries(new[] { 80 }));
    AssertEqual((80, null), DeviceReader.CombineBatteries(new[] { 80, 80 }));
    AssertEqual((45, "45% / 70% / 90%"), DeviceReader.CombineBatteries(new[] { 90, 45, 70, 45 }));
});

// ---- SonyHid.ParseReport ----

Test("SonyHid: DualSense USB charging and full states", () =>
{
    var report = new byte[54];
    report[0] = 0x01;
    report[53] = 0x14; // charging (1), rawLevel 4 -> 45%
    AssertEqual((45, true, true), SonyHid.ParseReport(0x0CE6, report));

    report[53] = 0x20; // full (2)
    AssertEqual((100, true, false), SonyHid.ParseReport(0x0CE6, report));

    AssertEqual(null, SonyHid.ParseReport(0x0CE6, new byte[10]));
});

Test("SonyHid: DualShock 4 BT discharging", () =>
{
    var report = new byte[33];
    report[0] = 0x11;
    report[32] = 0x07; // no cable, level 7 -> 75%
    AssertEqual((75, false, false), SonyHid.ParseReport(0x09CC, report));
});

// ---- LogitechHid ----

Test("LogitechHid: UnifiedBattery, BatteryStatus, and BatteryVoltage parsers", () =>
{
    AssertEqual((82, false, false), LogitechHid.ParseUnifiedBattery(new byte[] { 82, 0, 0 }));
    AssertEqual((20, true, true), LogitechHid.ParseUnifiedBattery(new byte[] { 0, 2, 1 }));
    AssertEqual(null, LogitechHid.ParseUnifiedBattery(new byte[] { 50, 0, 5 }));

    AssertEqual((64, true, false), LogitechHid.ParseBatteryStatus(new byte[] { 64, 0, 3 }));
    AssertEqual(null, LogitechHid.ParseBatteryStatus(new byte[] { 0, 0, 0 }));

    // 4180 mV = 0x1054 -> 100%, charging flag 0x80
    AssertEqual((100, true, true), LogitechHid.ParseBatteryVoltage(new byte[] { 0x10, 0x54, 0x80 }));
    AssertEqual(null, LogitechHid.ParseBatteryVoltage(new byte[] { 0x00, 0x10, 0x00 }));
});

// ---- Settings JSON compatibility ----

Test("Settings: legacy JSON defaults and new fields round-trip", () =>
{
    var legacy = JsonSerializer.Deserialize(
        """{"Style":"Percentage","Layout":"SideBySide","Hidden":[],"Monitor":"all"}""",
        SettingsJson.Default.Settings);
    Assert(legacy is not null, "legacy deserialized null");
    AssertEqual(false, legacy!.TrayIcon, "TrayIcon");
    AssertEqual(true, legacy.LowBatteryAlerts, "LowBatteryAlerts");
    AssertEqual(20, legacy.EffectiveLowBatteryThreshold, "EffectiveLowBatteryThreshold");
    AssertEqual(false, legacy.FullChargeAlerts, "FullChargeAlerts");
    AssertEqual(FlyoutMode.Compact, legacy.Flyout, "Flyout");
    AssertEqual(BackdropStyle.Acrylic, legacy.Backdrop, "Backdrop");
    AssertEqual(100, legacy.EffectiveStripOpacity, "EffectiveStripOpacity");
    AssertEqual((byte)255, legacy.EffectiveStripAlpha, "EffectiveStripAlpha");
    AssertEqual(false, legacy.StripGlassPlate, "StripGlassPlate");

    var custom = new Settings
    {
        TrayIcon = true,
        Monitor = Settings.TrayOnlyMonitor,
        LowBatteryAlerts = true,
        LowBatteryThreshold = 15,
        FullChargeAlerts = true,
        Flyout = FlyoutMode.Settings,
        Backdrop = BackdropStyle.Mica,
        StripOpacity = 70,
        StripGlassPlate = true,
    };
    string json = JsonSerializer.Serialize(custom, SettingsJson.Default.Settings);
    var roundTrip = JsonSerializer.Deserialize(json, SettingsJson.Default.Settings)!;
    AssertEqual(true, roundTrip.TrayIcon);
    AssertEqual(Settings.TrayOnlyMonitor, roundTrip.Monitor);
    AssertEqual(15, roundTrip.EffectiveLowBatteryThreshold);
    AssertEqual(true, roundTrip.FullChargeAlerts);
    AssertEqual(FlyoutMode.Settings, roundTrip.Flyout);
    AssertEqual(BackdropStyle.Mica, roundTrip.Backdrop);
    AssertEqual(70, roundTrip.EffectiveStripOpacity);
    AssertEqual((byte)178, roundTrip.EffectiveStripAlpha);
    AssertEqual(true, roundTrip.StripGlassPlate);
});

Test("Rendering: StripRenderer glass plate and AlertBanner transparent backdrop", () =>
{
    var sample = new[] { new BtDevice("Keychron M3", "AA", true, 65, "Input.Mouse") };
    var (bmpDark, cellsDark) = StripRenderer.Render(sample, DisplayStyle.Percentage, StripLayout.SideBySide, 48, light: false, hover: -1, active: -1, glassPlate: true);
    using (bmpDark)
    {
        Assert(bmpDark.Width > 0 && bmpDark.Height == 48, "strip dimensions invalid");
        AssertEqual(1, cellsDark.Count);
    }

    using var alertSolid = AlertBanner.Render(sample[0], 1f, light: false, fullCharge: false, transparent: false);
    using var alertGlass = AlertBanner.Render(sample[0], 1f, light: true, fullCharge: true, transparent: true);
    Assert(alertSolid.Width > 0 && alertSolid.Height > 0, "solid alert invalid");
    Assert(alertGlass.Width > 0 && alertGlass.Height > 0, "transparent alert invalid");
    AssertEqual(0, alertGlass.GetPixel(0, 0).A, "transparent alert corner alpha");

    using var tipRich = Tooltip.Render(sample[0], "Idle", "~4h left", 1f, light: false, transparent: true);
    using var tipIdle = Tooltip.Render(null, "No Bluetooth devices connected", null, 1f, light: true, transparent: false);
    Assert(tipRich.Width > 0 && tipRich.Height > 0, "rich tooltip invalid");
    Assert(tipIdle.Width > 0 && tipIdle.Height > 0, "idle tooltip invalid");
    AssertEqual(0, tipRich.GetPixel(0, 0).A, "transparent tooltip corner alpha");
});

Console.WriteLine();
Console.WriteLine($"Unit tests complete: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
