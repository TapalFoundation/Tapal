using System.Text.Json;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record AppearancePreferences(
    int SchemaVersion,
    string ThemeMode,
    string Density,
    bool? ReducedMotionOverride,
    bool HighContrastEnabled);

public sealed class AppearancePreferenceService
{
    public const int CurrentSchemaVersion = 2;
    public const string SystemThemeMode = "System";
    public const string LightThemeMode = "Light";
    public const string DarkThemeMode = "Dark";
    public const string ComfortableDensity = "Comfortable";
    public const string CompactDensity = "Compact";
    public const string HighDensity = "High Density";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string path;

    public AppearancePreferenceService(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "appearance-preferences.json");
    }

    public async Task<AppearancePreferences> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return Defaults();
        }

        var text = await File.ReadAllTextAsync(path, cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
        {
            return Defaults();
        }

        var preferences = AppJsonSerializer.Deserialize<AppearancePreferences>(text, JsonOptions);
        return preferences?.SchemaVersion == CurrentSchemaVersion
            ? Normalize(preferences)
            : Defaults();
    }

    public async Task<AppearancePreferences> SaveAsync(
        string themeMode,
        string density,
        bool? reducedMotionOverride,
        bool highContrastEnabled,
        CancellationToken cancellationToken)
    {
        var preferences = Normalize(new AppearancePreferences(
            CurrentSchemaVersion,
            themeMode,
            density,
            reducedMotionOverride,
            highContrastEnabled));

        await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
            path,
            AppJsonSerializer.Serialize(preferences, JsonOptions) + Environment.NewLine,
            cancellationToken);
        return preferences;
    }

    public static AppearancePreferences Defaults() =>
        new(
            CurrentSchemaVersion,
            LightThemeMode,
            ComfortableDensity,
            ReducedMotionOverride: null,
            HighContrastEnabled: false);

    public static AppearancePreferences Normalize(AppearancePreferences preferences) =>
        preferences with
        {
            SchemaVersion = CurrentSchemaVersion,
            ThemeMode = NormalizeThemeMode(preferences.ThemeMode),
            Density = NormalizeDensity(preferences.Density)
        };

    public static string NormalizeThemeMode(string? mode) =>
        mode?.Trim() switch
        {
            LightThemeMode => LightThemeMode,
            DarkThemeMode => DarkThemeMode,
            _ => SystemThemeMode
        };

    public static string NormalizeDensity(string? density) =>
        density?.Trim() switch
        {
            CompactDensity => CompactDensity,
            "HighDensity" => HighDensity,
            HighDensity => HighDensity,
            _ => ComfortableDensity
        };
}
