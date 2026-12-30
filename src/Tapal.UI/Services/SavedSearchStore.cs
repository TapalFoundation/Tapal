using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Tapal.Application.Features.Mail.SavedSearches;
using Tapal.Application.Persistence;
using Tapal.Data.Store.Documents;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed class SavedSearchStore : ISavedSearchService
{
    public const int CurrentSchemaVersion = SavedSearchService.CurrentSchemaVersion;

    public static PreferenceContract<SavedSearchDefinition[]> Contract { get; } =
        new(
            "saved-smart-mailboxes",
            [],
            PreferenceScope.Workspace,
            PreferenceCommitMode.ExplicitApply,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.Redacted,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Saved smart mailboxes changed",
            PreferenceDataKind.UserAuthoredCollection);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly SavedSearchService service;

    public SavedSearchStore(IPlatformServices platformServices)
        : this(platformServices, static (storage, jsonTypeInfo) =>
            PrivateJsonDocumentStore<SavedSearchDocument>.Create(
                storage, jsonTypeInfo, SavedSearchService.ValidateRawDocument))
    {
    }

    public SavedSearchStore(
        IPlatformServices platformServices,
        Func<EncryptedPrivateJsonStorage, JsonTypeInfo<SavedSearchDocument>,
            IPrivateJsonDocumentStore<SavedSearchDocument>> createDocumentStore)
    {
        ArgumentNullException.ThrowIfNull(createDocumentStore);
        DefaultPath = Path.Combine(platformServices.Paths.ConfigDirectory, SavedSearchService.DocumentFileName);
        var fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            DefaultPath,
            SavedSearchService.EncryptionKeyName,
            SavedSearchService.EncryptionPurpose,
            actualProfileOwner: this);
        service = new SavedSearchService(
            createDocumentStore(fileStore.Storage, AppJsonSerializer.TypeInfo<SavedSearchDocument>(JsonOptions)),
            SaveAsync);
    }

    public string DefaultPath { get; }

    public Task<IReadOnlyList<SavedSearchDefinition>> LoadAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => service.LoadAsync(cancellationToken), cancellationToken);

    public Task SaveAsync(
        IReadOnlyList<SavedSearchDefinition> searches,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(searches);
        var snapshot = Array.AsReadOnly(searches.ToArray());
        return ProfileDocumentMutationOwnership.RunAsync(this,
            () => service.SaveAsync(snapshot, cancellationToken), cancellationToken);
    }

    public static IReadOnlyList<SavedSearchDefinition> Normalize(
        IEnumerable<SavedSearchDefinition> searches) => SavedSearchService.Normalize(searches);
}
