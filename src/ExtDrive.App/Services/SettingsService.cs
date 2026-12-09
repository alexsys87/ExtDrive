using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ExtDrive.App.Services;

/// <summary>Loads/saves <see cref="AppSettings"/> as JSON in %LOCALAPPDATA%\ExtDrive.</summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path = Path.Combine(DataFolder, "settings.json");

    public SettingsService() => Settings = Load();

    /// <summary>Per-user data folder; the installer never removes it.</summary>
    public static string DataFolder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ExtDrive");

    public AppSettings Settings { get; }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            File.WriteAllText(_path, JsonSerializer.Serialize(Settings, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Settings are a convenience; failing to persist them must not break the app.
        }
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(_path) && JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path), JsonOptions) is { } loaded)
            {
                Migrate(loaded);
                return loaded;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }

        return new AppSettings { Version = AppSettings.CurrentVersion };
    }

    private static void Migrate(AppSettings settings)
    {
        // Example: if (settings.Version < 2) { settings.SomeNewOption = false; }
        settings.Version = AppSettings.CurrentVersion;
    }
}
