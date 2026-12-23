using System.IO;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace JuiceBar;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] is "--list" or "--render" or "--startup")
        {
            AttachParentConsole();
            return args[0] switch
            {
                "--list" => List(),
                "--render" => Render(args.Length > 1 ? args[1] : "strips.png"),
                _ => Startup(args.Length > 1 ? args[1] : ""),
            };
        }

        using var mutex = new Mutex(true, @"Local\ExtraPotions.JuiceBar", out bool first);
        // After an update the previous instance is still exiting: wait for it.
        if (!first && args.Length > 0 && args[0] == "--updated")
        {
            try { first = mutex.WaitOne(TimeSpan.FromSeconds(15)); }
            catch (AbandonedMutexException) { first = true; }
        }
        if (!first) return 0;
        Updater.CleanUp();
        MigrateFromLegacyName();

        // Failures in window messages are logged by Win32Window and the app keeps running.
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log($"fatal: {e.ExceptionObject}");
        using var app = new Controller();
        Win32Window.RunMessageLoop();
        return 0;
    }

    private static int List()
    {
        foreach (var d in DeviceReader.Read())
            Console.WriteLine($"{(d.Connected ? "connected   " : "disconnected")}  {(d.Battery is int b ? $"{b,3}%" : "  --")}  {(d.LiveUsb ? (d.Charging ? "usb+chg" : "usb+lvl") : d.Plugged ? "usb    " : "       ")}  {d.Address}  {d.Name}  [{d.Category}]");
        foreach (var t in TaskbarLocator.Enumerate())
            Console.WriteLine($"taskbar {t.DeviceName}{(t.IsPrimary ? " (main)" : "")}  anchor {TaskbarLocator.Locate(t.Handle)}");
        var s = Settings.Load();
        string lowAlert = s.EffectiveLowBatteryThreshold > 0 ? $"{s.EffectiveLowBatteryThreshold}%" : "off";
        Console.WriteLine($"style: {s.Style}  layout: {s.Layout}  show on: {s.Monitor}  backdrop: {s.Backdrop}  opacity: {s.EffectiveStripOpacity}%  glass plate: {(s.StripGlassPlate ? "on" : "off")}  flyout: {s.Flyout}  low alert: {lowAlert}  full alert: {(s.FullChargeAlerts ? "on" : "off")}  tray icon: {(s.TrayIcon ? "on" : "off")}  start with windows: {(Controller.StartupEnabled() ? "on" : "off")}");
        return 0;
    }

    // One sheet with every style on a dark and a light taskbar, the second tile hovered, at 2x.
    private static int Render(string path)
    {
        // Two mice show the duplicate-type badges; earbuds + headset show distinct audio icons;
        // plugged-only vs live-charging show muted vs green bolts; empty list shows the idle tile.
        var sample = new List<BtDevice>
        {
            new("soundcore Liberty", "1", true, 97, "Communication.Headset.Bluetooth"),
            new("Fractal Scape", "2", true, 87, "Communication.Headset.Bluetooth"),
            new("Keyboard", "3", true, 73, "Input.Keyboard", Plugged: true),
            new("Mouse", "4", true, 35, "Input.Mouse"),
            new("Travel mouse", "5", false, 12, "Input.Mouse", Plugged: true, LiveUsb: true, Charging: true),
            new("Controller", "6", true, 55, "Input.Gaming"),
        };
        const int h = 48, zoom = 2, margin = 16;
        var rows = new List<(Bitmap Bmp, bool Light)>();
        foreach (bool light in new[] { false, true })
        {
            foreach (var layout in Enum.GetValues<StripLayout>())
                foreach (var style in Enum.GetValues<DisplayStyle>())
                    rows.Add((StripRenderer.Render(sample, style, layout, h, light, 1).Bitmap, light));
            rows.Add((StripRenderer.Render(Array.Empty<BtDevice>(), DisplayStyle.Percentage, StripLayout.SideBySide, h, light, -1).Bitmap, light));
        }

        int width = rows.Max(r => r.Bmp.Width) * zoom + margin * 2;
        using var sheet = new Bitmap(width, rows.Count * h * zoom);
        using (var g = Graphics.FromImage(sheet))
        {
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            for (int i = 0; i < rows.Count; i++)
            {
                var (bmp, light) = rows[i];
                using var bg = new SolidBrush(light ? Color.FromArgb(238, 238, 238) : Color.FromArgb(32, 32, 32));
                g.FillRectangle(bg, 0, i * h * zoom, width, h * zoom);
                g.DrawImage(bmp, margin, i * h * zoom, bmp.Width * zoom, h * zoom);
                bmp.Dispose();
            }
        }
        sheet.Save(path, ImageFormat.Png);
        Console.WriteLine($"rendered to {Path.GetFullPath(path)}");
        return 0;
    }

    private static int Startup(string mode)
    {
        if (mode is "on" or "off") Controller.SetStartup(mode == "on");
        Console.WriteLine($"start with windows: {(Controller.StartupEnabled() ? "on" : "off")}");
        return 0;
    }

    // The app was called Bluetooth Battery Tracker before 1.7: carry over its settings and its
    // Start with Windows entry (now pointing at this exe).
    private static void MigrateFromLegacyName()
    {
        const string legacy = "BluetoothBatteryTracker";
        Settings.ImportLegacy(legacy);
        using var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
        if (run?.GetValue(legacy) is not string) return;
        run.DeleteValue(legacy, false);
        Controller.SetStartup(true);
    }

    private static readonly object LogGate = new();

    // %APPDATA%\JuiceBar\juicebar.log, restarted once it passes 256 KB.
    public static void Log(string message)
    {
        try
        {
            lock (LogGate)
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "JuiceBar");
                string path = Path.Combine(dir, "juicebar.log");
                Directory.CreateDirectory(dir);
                if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024) File.Delete(path);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
            }
        }
        catch (Exception) { }
    }

    private static void AttachParentConsole()
    {
        const int STD_OUTPUT_HANDLE = -11;
        var h = Native.GetStdHandle(STD_OUTPUT_HANDLE);
        if (h == IntPtr.Zero || h == new IntPtr(-1) || Native.GetFileType(h) == 0)
            Native.AttachConsole(-1);
    }
}
