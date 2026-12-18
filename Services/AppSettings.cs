using WpfKit.Settings;
using WpfKit.Windows;

namespace D365EntitySqlGenerator.Services;

/// <summary>
/// User preferences kept between sessions in %AppData%\D365EntitySqlGenerator\settings.json, through WpfKit: a corrupt
/// or unreadable file gives the defaults, a failed save is ignored. A new preference is a new property.
/// </summary>
public sealed class AppSettings
{
    public string? PackagesLocalDirectory { get; set; }

    /// <summary>Font multiplier of the whole window (1 = WPF's 12 pt). Also the value for a settings file without it.</summary>
    public double FontScale { get; set; } = 1.2;

    /// <summary>Levels of nested entities read to check fields of read-only nested datasources (0 = none).</summary>
    public int NestedEntityLevels { get; set; } = 1;

    /// <summary>The main window's size and position; null until the tool was closed once.</summary>
    public WindowPlacement? Window { get; set; }

    public static JsonSettingsStore<AppSettings> Open() => JsonSettingsStore<AppSettings>.ForApp("D365EntitySqlGenerator");
}
