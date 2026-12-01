using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JuiceBar;

internal enum DisplayStyle { Ring, Number, Percentage, Bar }

internal enum StripLayout { SideBySide, Stacked }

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
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, SettingsJson.Default.Settings));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(Settings))]
internal sealed partial class SettingsJson : JsonSerializerContext;
