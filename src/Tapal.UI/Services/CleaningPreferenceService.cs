using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum CleaningGroupPreferenceKind
{
    Keep,
    NeverSuggest,
    AlwaysApplyAction
}

public sealed record CleaningGroupPreference(
    string GroupId,
    string GroupTitle,
    CleaningGroupPreferenceKind Kind,
    string? ActionKey,
    string? ActionLabel,
    DateTimeOffset UpdatedAtUtc,
    string Note);

public sealed record CleaningPreferenceDocument(
    int SchemaVersion,
    IReadOnlyList<CleaningGroupPreference> Preferences);

public sealed class CleaningPreferenceService
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly EncryptedPrivateJsonFileStore fileStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public CleaningPreferenceService(IPlatformServices platformServices)
    {
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            Path.Combine(platformServices.Paths.ConfigDirectory, "cleaning-preferences.json"),
            "tapal.cleaning-preferences.key.v1",
            "Tapal.CleaningPreferences.v1");
    }

    public async Task<CleaningPreferenceDocument> LoadAsync(CancellationToken cancellationToken)
    {
        var document = await fileStore.LoadAsync<CleaningPreferenceDocument>(
            AppJsonSerializer.TypeInfo<CleaningPreferenceDocument>(JsonOptions),
            candidate => candidate.SchemaVersion == CurrentSchemaVersion && candidate.Preferences is not null,
            cancellationToken);
        return document?.SchemaVersion == CurrentSchemaVersion
            ? document
            : new CleaningPreferenceDocument(CurrentSchemaVersion, []);
    }

    public async Task<CleaningGroupPreference> SaveAsync(
        string groupId,
        string groupTitle,
        CleaningGroupPreferenceKind kind,
        string? actionKey,
        string? actionLabel,
        string note,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var preference = new CleaningGroupPreference(
                groupId.Trim(),
                groupTitle.Trim(),
                kind,
                string.IsNullOrWhiteSpace(actionKey) ? null : actionKey.Trim(),
                string.IsNullOrWhiteSpace(actionLabel) ? null : actionLabel.Trim(),
                DateTimeOffset.UtcNow,
                note.Trim());
            var document = await LoadAsync(cancellationToken);
            var preferences = document.Preferences
                .Where(existing => !string.Equals(existing.GroupId, preference.GroupId, StringComparison.Ordinal))
                .Append(preference)
                .OrderBy(existing => existing.GroupTitle, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            await WriteAsync(document with { Preferences = preferences }, cancellationToken);
            return preference;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task ClearAsync(CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await WriteAsync(new CleaningPreferenceDocument(CurrentSchemaVersion, []), cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task WriteAsync(
        CleaningPreferenceDocument document,
        CancellationToken cancellationToken)
    {
        await fileStore.SaveAsync(
            document,
            AppJsonSerializer.TypeInfo<CleaningPreferenceDocument>(JsonOptions),
            cancellationToken);
    }
}
