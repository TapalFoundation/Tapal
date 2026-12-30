using System.Text.Json;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Application.Persistence;

namespace Tapal.Application.Features.Mail.SavedSearches;

/// <summary>Saved-search schema migration, normalization and document creation.</summary>
/// <remarks>The profile facade supplies nested migration saves under its original owner.</remarks>
public sealed class SavedSearchService : ISavedSearchService
{
    public const int CurrentSchemaVersion = 8;
    public const string DocumentFileName = "tapal-saved-searches.json";
    public const string EncryptionKeyName = "tapal.saved-searches.key.v1";
    public const string EncryptionPurpose = "Tapal.SavedSearches.v1";

    private readonly IPrivateJsonDocumentStore<SavedSearchDocument> documentStore;
    private readonly Func<IReadOnlyList<SavedSearchDefinition>, CancellationToken, Task> saveMigrated;

    public SavedSearchService(
        IPrivateJsonDocumentStore<SavedSearchDocument> documentStore,
        Func<IReadOnlyList<SavedSearchDefinition>, CancellationToken, Task> saveMigrated)
    {
        ArgumentNullException.ThrowIfNull(documentStore);
        ArgumentNullException.ThrowIfNull(saveMigrated);
        this.documentStore = documentStore;
        this.saveMigrated = saveMigrated;
    }

    public async Task<IReadOnlyList<SavedSearchDefinition>> LoadAsync(CancellationToken cancellationToken)
    {
        var document = await documentStore.LoadAsync(IsSupportedDocument, cancellationToken);
        if (document is null)
        {
            return [];
        }

        var searches = Normalize(document.Searches);
        if (document.SchemaVersion != CurrentSchemaVersion)
        {
            await saveMigrated(searches, cancellationToken);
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
        await documentStore.SaveAsync(document, cancellationToken);
    }

    // Borrowed wire only. The same Data owner calls this before envelope binding
    // and again after authentication, before payload binding can collapse members.
    // It neither decrypts data nor retains the bytes or JSON nodes.
    public static void ValidateRawDocument(ReadOnlyMemory<byte> wire)
    {
        using var document = JsonDocument.Parse(wire);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw UnsupportedRaw();
        var schemaCount = 0;
        var searchesCount = 0;
        var schema = 0;
        var searches = default(JsonElement);
        var envelopeMask = 0;
        var memberCount = 0;
        foreach (var member in root.EnumerateObject())
        {
            memberCount++;
            if (string.Equals(member.Name, "schemaVersion", StringComparison.OrdinalIgnoreCase))
            {
                if (++schemaCount != 1 || member.Value.ValueKind != JsonValueKind.Number || !member.Value.TryGetInt32(out schema)) throw UnsupportedRaw();
            }
            else if (string.Equals(member.Name, "searches", StringComparison.OrdinalIgnoreCase))
            {
                if (++searchesCount != 1 || member.Value.ValueKind != JsonValueKind.Array) throw UnsupportedRaw();
                searches = member.Value;
            }
            else
            {
                var bit = string.Equals(member.Name, "envelopeVersion", StringComparison.OrdinalIgnoreCase) ? 1 :
                    string.Equals(member.Name, "algorithm", StringComparison.OrdinalIgnoreCase) ? 2 :
                    string.Equals(member.Name, "nonce", StringComparison.OrdinalIgnoreCase) ? 4 :
                    string.Equals(member.Name, "ciphertext", StringComparison.OrdinalIgnoreCase) ? 8 :
                    string.Equals(member.Name, "tag", StringComparison.OrdinalIgnoreCase) ? 16 : 0;
                if (bit == 0) continue;
                if ((envelopeMask & bit) != 0 ||
                    (bit == 1 ? member.Value.ValueKind != JsonValueKind.Number || !member.Value.TryGetInt32(out _)
                        : member.Value.ValueKind != JsonValueKind.String)) throw UnsupportedRaw();
                envelopeMask |= bit;
            }
        }
        if (envelopeMask != 0)
        {
            // A payload cannot bypass its grammar by adding an envelope marker.
            // Only the complete envelope shape passes to the original AES owner;
            // that owner alone decides supported version/algorithm/key/authentication.
            if (schemaCount != 0 || searchesCount != 0 || envelopeMask != 31 || memberCount != 5)
                throw UnsupportedRaw();
            return;
        }
        if (schemaCount != 1 || searchesCount != 1 || schema is not (1 or 2 or 3 or 4 or 5 or 6 or 7 or CurrentSchemaVersion))
            throw UnsupportedRaw();
        foreach (var search in searches.EnumerateArray())
        {
            if (search.ValueKind != JsonValueKind.Object) throw UnsupportedRaw();
            var readCount = 0; var unreadCount = 0; var draftsCount = 0; var importanceCount = 0; var vipCount = 0;
            var readOnly = false; var unreadOnly = false; var draftsOnly = false;
            foreach (var member in search.EnumerateObject())
            {
                if (string.Equals(member.Name, "importance", StringComparison.OrdinalIgnoreCase))
                {
                    if (schema is not (7 or CurrentSchemaVersion) || ++importanceCount != 1 ||
                        member.Name != "importance" || member.Value.ValueKind != JsonValueKind.String ||
                        member.Value.GetString() is not ("Any" or "High" or "Normal" or "Low")) throw UnsupportedRaw();
                }
                else if (string.Equals(member.Name, "vipContactsOnly", StringComparison.OrdinalIgnoreCase))
                {
                    if (schema != CurrentSchemaVersion || ++vipCount != 1 ||
                        member.Name != "vipContactsOnly" || member.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw UnsupportedRaw();
                }
                else if (string.Equals(member.Name, "readOnly", StringComparison.OrdinalIgnoreCase))
                {
                    if (++readCount != 1 || member.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw UnsupportedRaw();
                    readOnly = member.Value.GetBoolean();
                }
                else if (string.Equals(member.Name, "draftsOnly", StringComparison.OrdinalIgnoreCase))
                {
                    if (++draftsCount != 1 || member.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw UnsupportedRaw();
                    draftsOnly = member.Value.GetBoolean();
                }
                else if (string.Equals(member.Name, "unreadOnly", StringComparison.OrdinalIgnoreCase))
                {
                    if (++unreadCount != 1 || member.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw UnsupportedRaw();
                    unreadOnly = member.Value.GetBoolean();
                }
            }
            if (readOnly && unreadOnly || schema is not (5 or 6 or 7 or CurrentSchemaVersion) && readOnly ||
                schema is (5 or 6 or 7 or CurrentSchemaVersion) && (readCount != 1 || unreadCount != 1) ||
                schema is not (6 or 7 or CurrentSchemaVersion) && draftsOnly || schema is (6 or 7 or CurrentSchemaVersion) && draftsCount != 1 ||
                schema is (7 or CurrentSchemaVersion) && importanceCount != 1 ||
                schema == CurrentSchemaVersion && vipCount != 1)
                throw UnsupportedRaw();
        }
    }

    private static InvalidDataException UnsupportedRaw() =>
        new("The saved-search filter format is unsupported. The original document was retained.");

    private static bool IsSupportedDocument(SavedSearchDocument value) =>
        (value.SchemaVersion is 1 or 2 or 3 or 4 or 5 or 6 or 7 or CurrentSchemaVersion) &&
        value.Searches is not null &&
        value.Searches.All(search =>
            search is not null &&
            !string.IsNullOrWhiteSpace(search.Id) &&
            !string.IsNullOrWhiteSpace(search.Name) &&
            search.SearchText is not null &&
            search.Subject is not null &&
            search.Subject.Length <= MailSearchQuery.MaximumSubjectCharacters &&
            (search.AccountScope is null || value.SchemaVersion is (4 or 5 or 6 or 7 or CurrentSchemaVersion) && search.AccountScope.IsValid()) &&
            (!search.ReadOnly || value.SchemaVersion is (5 or 6 or 7 or CurrentSchemaVersion)) &&
            (!search.DraftsOnly || value.SchemaVersion is (6 or 7 or CurrentSchemaVersion)) &&
            (value.SchemaVersion is (7 or CurrentSchemaVersion)
                ? search.Importance is { } importance && Enum.IsDefined(importance)
                : search.Importance is null) &&
            (value.SchemaVersion == CurrentSchemaVersion ? search.VipContactsOnly is not null : search.VipContactsOnly is null) &&
            !(search.ReadOnly && search.UnreadOnly) &&
            search.From is not null &&
            search.To is not null &&
            search.After is not null &&
            search.Before is not null) &&
        value.Searches.Select(search => search.Id)
            .Distinct(StringComparer.Ordinal).Count() == value.Searches.Count;

    public static IReadOnlyList<SavedSearchDefinition> Normalize(
        IEnumerable<SavedSearchDefinition> searches) =>
        searches
            .Where(search => !string.IsNullOrWhiteSpace(search.Name))
            .Select(search => search with
            {
                Id = string.IsNullOrWhiteSpace(search.Id) ? $"saved-search-{Guid.NewGuid():N}" : search.Id,
                Name = search.Name.Trim(),
                SearchText = search.SearchText.Trim(),
                Subject = NormalizeSubject(search.Subject),
                ReadOnly = NormalizeReadOnly(search.UnreadOnly, search.ReadOnly),
                Importance = NormalizeImportance(search.Importance),
                VipContactsOnly = search.VipContactsOnly ?? false,
                AccountScope = NormalizeAccountScope(search.AccountScope),
                From = search.From.Trim(),
                To = search.To.Trim(),
                After = search.After.Trim(),
                Before = search.Before.Trim()
            })
            .GroupBy(search => search.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();

    private static MailSearchImportance NormalizeImportance(MailSearchImportance? value)
    {
        var selected = value ?? MailSearchImportance.Any;
        _ = MailSearchImportancePolicy.Resolve(selected);
        return selected;
    }

    private static bool NormalizeReadOnly(bool unreadOnly, bool readOnly)
    {
        _ = MailSearchQuery.ResolveReadState(unreadOnly, readOnly);
        return readOnly;
    }

    private static SavedSearchAccountScope? NormalizeAccountScope(SavedSearchAccountScope? value)
    {
        if (value is not null && !value.IsValid())
            throw new ArgumentException("The saved local account scope is incomplete or invalid.", nameof(value));
        return value;
    }

    private static string NormalizeSubject(string value)
    {
        if (value is null || value.Length > MailSearchQuery.MaximumSubjectCharacters)
            throw new ArgumentException("Subject search exceeds its supported text limit.", nameof(value));
        return value.Trim();
    }
}
