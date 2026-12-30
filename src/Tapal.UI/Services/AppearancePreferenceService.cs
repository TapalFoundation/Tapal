using System.Text.Json;
using Innvt.Framework.Core.Localization;
using Tapal.Platform;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

public sealed record AppearancePreferences(
    int SchemaVersion,
    string ThemeMode,
    string Density,
    bool? ReducedMotionOverride,
    bool HighContrastEnabled,
    string? UiLanguageTag = null);

public enum AppearancePreferenceReadState
{
    Pending, Absent, Current, LegacyMigrated,
    PreservedUnsupported, PreservedMalformed
}

// Display-only known data. This result cannot authorize profile import or a write.
public sealed record AppearancePreferenceLoadResult(
    AppearancePreferences Preferences, AppearancePreferenceReadState State)
{
    public bool IsWriteAvailable => State is AppearancePreferenceReadState.Absent or
        AppearancePreferenceReadState.Current or AppearancePreferenceReadState.LegacyMigrated;
}

public sealed partial class AppearancePreferenceService
{
    public const int CurrentSchemaVersion = AppearanceRestoreProjection.CurrentSchemaVersion;
    public const string SystemThemeMode = AppearanceRestoreProjection.SystemThemeMode;
    public const string LightThemeMode = AppearanceRestoreProjection.LightThemeMode;
    public const string DarkThemeMode = AppearanceRestoreProjection.DarkThemeMode;
    public const string ComfortableDensity = AppearanceRestoreProjection.ComfortableDensity;
    public const string CompactDensity = AppearanceRestoreProjection.CompactDensity;
    public const string HighDensity = AppearanceRestoreProjection.HighDensity;

    public static PreferenceContract<AppearancePreferences> Contract { get; } =
        new(
            "appearance",
            Defaults(),
            PreferenceScope.Device,
            PreferenceCommitMode.Immediate,
            PreferencePersistenceKind.OwnerOnlyLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Preview |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Appearance settings reset",
            originalRestorePolicy: PreferenceOriginalRestorePolicy.CurrentAppearanceFreshTargetPrerequisite);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
    private static readonly HashSet<string> OriginalMembers = new(StringComparer.OrdinalIgnoreCase)
    {
        "schemaVersion", "themeMode", "density", "reducedMotionOverride", "highContrastEnabled"
    };
    private const int MaximumShapeCharacters = 65536;
    private readonly string path;

    public AppearancePreferenceService(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "appearance-preferences.json");
    }

    // Existing callers retain the same display fallback. The actual UI also sees
    // preservation status through LoadWithStatusAsync. Loading never writes.
    public async Task<AppearancePreferences> LoadAsync(CancellationToken cancellationToken) =>
        (await LoadWithStatusAsync(cancellationToken).ConfigureAwait(false)).Preferences;

    public Task<AppearancePreferenceLoadResult> LoadWithStatusAsync(CancellationToken cancellationToken) =>
        ProfileDocumentMutationOwnership.RunAsync(this,
            () => ReadProfileDocumentAsync(cancellationToken), cancellationToken);

    private async Task<AppearancePreferenceLoadResult> ReadProfileDocumentAsync(CancellationToken token)
    {
        if (!File.Exists(path)) return new(Defaults(), AppearancePreferenceReadState.Absent);
        var text = await ProfileDocumentPhysicalFile.ReadAllTextAsync(path, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumShapeCharacters)
            return new(Defaults(), AppearancePreferenceReadState.PreservedMalformed);
        try
        {
            using var parsed = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 2 });
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new(Defaults(), AppearancePreferenceReadState.PreservedMalformed);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var version = 0;
            foreach (var member in root.EnumerateObject())
            {
                if (!seen.Add(member.Name))
                    return new(Defaults(), AppearancePreferenceReadState.PreservedMalformed);
                if (member.Name.Equals("schemaVersion", StringComparison.OrdinalIgnoreCase))
                {
                    if (member.Value.ValueKind != JsonValueKind.Number || !member.Value.TryGetInt32(out version))
                        return new(Defaults(), AppearancePreferenceReadState.PreservedMalformed);
                }
                else if (!OriginalMembers.Contains(member.Name) &&
                         !member.Name.Equals("uiLanguageTag", StringComparison.OrdinalIgnoreCase))
                    return new(Defaults(), AppearancePreferenceReadState.PreservedUnsupported);
            }
            if (version is < 1 or > CurrentSchemaVersion)
                return new(Defaults(), AppearancePreferenceReadState.PreservedUnsupported);
            if (!seen.Contains("themeMode") || !seen.Contains("density") ||
                version < 3 && seen.Contains("uiLanguageTag"))
                return new(Defaults(), AppearancePreferenceReadState.PreservedMalformed);
            var actual = AppJsonSerializer.Deserialize<AppearancePreferences>(text, JsonOptions);
            if (actual is null || actual.UiLanguageTag is { } tag && !LanguageTags.IsWellFormed(tag))
                return new(Defaults(), AppearancePreferenceReadState.PreservedMalformed);
            return new(Normalize(actual), version == CurrentSchemaVersion
                ? AppearancePreferenceReadState.Current : AppearancePreferenceReadState.LegacyMigrated);
        }
        catch (JsonException)
        {
            // Keep malformed/unknown original bytes. Neither load nor a later
            // ordinary edit/reset may silently replace an unsupported document.
            return new(Defaults(), AppearancePreferenceReadState.PreservedMalformed);
        }
    }

    // Compatibility callers preserve the known language choice through the same
    // producer; a missing optional argument never silently means System.
    public Task<AppearancePreferences> SaveAsync(string themeMode, string density,
        bool? reducedMotionOverride, bool highContrastEnabled, CancellationToken cancellationToken) =>
        ProfileDocumentMutationOwnership.RunAsync(this, () => SaveProfileDocumentAsync(
            themeMode, density, reducedMotionOverride, highContrastEnabled, null,
            preserveLanguage: true, cancellationToken), cancellationToken);

    public Task<AppearancePreferences> SaveAsync(string themeMode, string density,
        bool? reducedMotionOverride, bool highContrastEnabled, string? uiLanguageTag,
        CancellationToken cancellationToken) =>
        ProfileDocumentMutationOwnership.RunAsync(this, () => SaveProfileDocumentAsync(
            themeMode, density, reducedMotionOverride, highContrastEnabled, uiLanguageTag,
            preserveLanguage: false, cancellationToken), cancellationToken);

    private async Task<AppearancePreferences> SaveProfileDocumentAsync(string themeMode, string density,
        bool? reducedMotionOverride, bool highContrastEnabled, string? uiLanguageTag,
        bool preserveLanguage, CancellationToken token)
    {
        var prior = await ReadProfileDocumentAsync(token).ConfigureAwait(false);
        if (!prior.IsWriteAvailable)
            throw new InvalidDataException("The saved appearance document is unsupported or damaged and has been preserved.");
        var preferences = Normalize(new AppearancePreferences(CurrentSchemaVersion, themeMode, density,
            reducedMotionOverride, highContrastEnabled,
            preserveLanguage ? prior.Preferences.UiLanguageTag : uiLanguageTag));
        await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(path,
            AppJsonSerializer.Serialize(preferences, JsonOptions) + Environment.NewLine, token).ConfigureAwait(false);
        return preferences;
    }

    public Task<AppearancePreferences> ResetAsync(CancellationToken cancellationToken) =>
        ProfileDocumentMutationOwnership.RunAsync(this,
            () => ResetProfileDocumentAsync(cancellationToken), cancellationToken);

    private Task<AppearancePreferences> ResetProfileDocumentAsync(CancellationToken token)
    {
        var defaults = Defaults();
        return SaveAsync(defaults.ThemeMode, defaults.Density, defaults.ReducedMotionOverride,
            defaults.HighContrastEnabled, defaults.UiLanguageTag, token);
    }

    public static AppearancePreferences Defaults() => new(CurrentSchemaVersion,
        LightThemeMode, ComfortableDensity, ReducedMotionOverride: null,
        HighContrastEnabled: false, UiLanguageTag: null);

    public static AppearancePreferences Normalize(AppearancePreferences preferences) => preferences with
    {
        SchemaVersion = CurrentSchemaVersion,
        ThemeMode = NormalizeThemeMode(preferences.ThemeMode),
        Density = NormalizeDensity(preferences.Density),
        UiLanguageTag = preferences.UiLanguageTag is null ? null : LanguageTags.Normalize(preferences.UiLanguageTag)
    };

    public static string NormalizeThemeMode(string? mode) => mode?.Trim() switch
    {
        LightThemeMode => LightThemeMode,
        DarkThemeMode => DarkThemeMode,
        _ => SystemThemeMode
    };

    public static string NormalizeDensity(string? density) => density?.Trim() switch
    {
        CompactDensity => CompactDensity,
        "HighDensity" => HighDensity,
        HighDensity => HighDensity,
        _ => ComfortableDensity
    };
}
