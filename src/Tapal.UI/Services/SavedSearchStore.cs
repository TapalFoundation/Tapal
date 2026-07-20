using System.Text.Json;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record SavedSearchDefinition(
    string Id,
    string Name,
    string SearchText,
    string From,
    string To,
    string After,
    string Before,
    string? FolderId,
    string? FolderName,
    string? LabelId,
    string? LabelName,
    bool UnreadOnly,
    bool FlaggedOnly,
    bool HasAttachments,
    bool HasOpenReminder = false,
    bool IsCleanupCandidate = false,
    bool ImportedOnly = false);

public sealed record SavedSearchDocument(
    int SchemaVersion,
    DateTimeOffset ExportedAtUtc,
    IReadOnlyList<SavedSearchDefinition> Searches);

public sealed class SavedSearchStore
{
    public const int CurrentSchemaVersion = 2;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly EncryptedPrivateJsonFileStore fileStore;

    public SavedSearchStore(IPlatformServices platformServices)
    {
        DefaultPath = Path.Combine(platformServices.Paths.ConfigDirectory, "tapal-saved-searches.json");
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            DefaultPath,
            "tapal.saved-searches.key.v1",
            "Tapal.SavedSearches.v1");
    }

    public string DefaultPath { get; }

    public async Task<IReadOnlyList<SavedSearchDefinition>> LoadAsync(CancellationToken cancellationToken)
    {
        var document = await fileStore.LoadAsync<SavedSearchDocument>(
            AppJsonSerializer.TypeInfo<SavedSearchDocument>(JsonOptions),
            value =>
                (value.SchemaVersion is 1 or CurrentSchemaVersion) &&
                value.Searches is not null,
            cancellationToken);
        if (document is null)
        {
            return [];
        }

        var searches = Normalize(document.Searches);
        if (document.SchemaVersion != CurrentSchemaVersion)
        {
            await SaveAsync(searches, cancellationToken);
        }

        return searches;
    }

    public async Task SaveAsync(
        IReadOnlyList<SavedSearchDefinition> searches,
        CancellationToken cancellationToken)
    {
        var document = new SavedSearchDocument(
            CurrentSchemaVersion,
            DateTimeOffset.UtcNow,
            Normalize(searches));
        await fileStore.SaveAsync(
            document,
            AppJsonSerializer.TypeInfo<SavedSearchDocument>(JsonOptions),
            cancellationToken);
    }

    public static IReadOnlyList<SavedSearchDefinition> Normalize(
        IEnumerable<SavedSearchDefinition> searches) =>
        searches
            .Where(search => !string.IsNullOrWhiteSpace(search.Name))
            .Select(search => search with
            {
                Id = string.IsNullOrWhiteSpace(search.Id) ? $"saved-search-{Guid.NewGuid():N}" : search.Id,
                Name = search.Name.Trim(),
                SearchText = search.SearchText.Trim(),
                From = search.From.Trim(),
                To = search.To.Trim(),
                After = search.After.Trim(),
                Before = search.Before.Trim()
            })
            .GroupBy(search => search.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
}
