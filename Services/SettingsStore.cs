using System.IO;
using System.Text.Json;

namespace D365EntitySqlGenerator.Services;

public sealed class AppSettings
{
    public string? PackagesLocalDirectory { get; set; }

    /// <summary>Font multiplier of the whole window (1 = WPF's 12 pt). Also the value for a settings file without it.</summary>
    public double FontScale { get; set; } = 1.2;

    /// <summary>Levels of nested entities read to check fields of read-only nested datasources (0 = none).</summary>
    public int NestedEntityLevels { get; set; } = 1;
}

/// <summary>Persists app settings to %AppData%\D365EntitySqlGenerator\settings.json.</summary>
public sealed class SettingsStore
{
    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "D365EntitySqlGenerator");

    private static readonly string FilePath = Path.Combine(Dir, "settings.json");

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch { /* corrupt settings fall back to defaults */ }
        return new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, JsonOpts));
    }
}
