using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JuiceBar;

internal enum DisplayStyle { Ring, Number, Percentage, Bar }

internal enum StripLayout { SideBySide, Stacked }

internal enum DeviceIcon { Auto, Mouse, Keyboard, Headphones, Headset, Earbuds, Controller, Speaker, Pen, Bluetooth }

internal sealed class Settings
{
    public const string AllMonitors = "all";
    public const string PrimaryMonitor = "primary";

    public DisplayStyle Style { get; set; } = DisplayStyle.Percentage;

    public StripLayout Layout { get; set; } = StripLayout.SideBySide;

    // Bluetooth addresses of devices the user turned off.
    public List<string> Hidden { get; set; } = new();

    // "all", "primary", or a display device name such as \\.\DISPLAY2.
    public string Monitor { get; set; } = PrimaryMonitor;

    public bool LowBatteryAlerts { get; set; } = true;

    public List<string> Order { get; set; } = new();

    public Dictionary<string, DeviceIcon> Icons { get; set; } = new();

    public DeviceIcon GetIcon(string address) =>
        Icons.FirstOrDefault(kv => string.Equals(kv.Key, address, StringComparison.OrdinalIgnoreCase)).Value;

    public void SetIcon(string address, DeviceIcon icon)
    {
        foreach (string k in Icons.Keys.Where(k => string.Equals(k, address, StringComparison.OrdinalIgnoreCase)).ToList())
            Icons.Remove(k);
        if (icon != DeviceIcon.Auto) Icons[address.ToUpperInvariant()] = icon;
    }

    public int OrderIndex(string address)
    {
        int i = Order.FindIndex(x => string.Equals(x, address, StringComparison.OrdinalIgnoreCase));
        return i >= 0 ? i : int.MaxValue;
    }

    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "JuiceBar");
    private static readonly string FilePath = Path.Combine(Dir, "settings.json");

    public static void ImportLegacy(string legacyFolder)
    {
        try
        {
            string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), legacyFolder, "settings.json");
            if (File.Exists(FilePath) || !File.Exists(old)) return;
            Directory.CreateDirectory(Dir);
            File.Copy(old, FilePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize(File.ReadAllText(FilePath), SettingsJson.Default.Settings) ?? new();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, SettingsJson.Default.Settings));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(Settings))]
internal sealed partial class SettingsJson : JsonSerializerContext;
