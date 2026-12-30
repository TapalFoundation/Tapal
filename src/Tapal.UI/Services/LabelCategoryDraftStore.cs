using System.Text.Json;
using System.Runtime.CompilerServices;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Services;

// Only exact account lifetimes may own editor text. A missing or inaccessible
// private document is never reconstructed from a same-ID current account.
public sealed record LabelCategoryDraftValue(
    string AccountId,
    string AccountIncarnationId,
    string AccountName,
    string? TargetLabelId,
    string Name,
    string Color,
    string ProviderPath,
    long Revision,
    bool Dirty);

internal sealed record LabelCategoryDraftDocument(
    int SchemaVersion,
    IReadOnlyList<LabelCategoryDraftValue> Drafts);

internal sealed class LabelCategoryDraftStore
{
    private static readonly ConditionalWeakTable<IPlatformServices, ConfiguredOwner> configuredOwners = new();
    private static readonly object configurationGate = new();
    private sealed record ConfiguredOwner(LabelCategoryDraftStore Store, IProfileMutationParticipant Participant);

    internal static ProfileDocumentOwnerBinding ConfigureActualOwner(IPlatformServices platform,
        ProfileMutationDomain domain, ProfileDocumentMutationBindings bindings)
    {
        lock (configurationGate)
        {
            if (configuredOwners.TryGetValue(platform, out _))
                throw new InvalidOperationException("The actual platform already owns its label draft store.");
            var actual = new LabelCategoryDraftStore(platform); // pure constructor
            var participant = domain.BindParticipant(actual, ProfileMutationFamily.PrivateDocument);
            bindings.BindOwner(actual, participant);
            configuredOwners.Add(platform, new ConfiguredOwner(actual, participant));
            return new ProfileDocumentOwnerBinding(actual, participant);
        }
    }

    internal static LabelCategoryDraftStore GetConfiguredOrCreate(IPlatformServices platform)
    {
        lock (configurationGate)
            return configuredOwners.TryGetValue(platform, out var configured)
                ? configured.Store : new LabelCategoryDraftStore(platform);
        // The weak exact-platform entry remains after close: an old Main still
        // obtains the old closed participant, never an unbound replacement.
    }

    internal const int MaximumDrafts = 64;
    private const int MaximumDocumentBytes = 256 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly EncryptedPrivateJsonFileStore file;

    internal LabelCategoryDraftStore(IPlatformServices platform)
    {
        file = new EncryptedPrivateJsonFileStore(
            platform,
            Path.Combine(platform.Paths.ConfigDirectory, "tapal-label-category-drafts.json"),
            "tapal.label-category-drafts.key.v1",
            "Tapal.LabelCategoryDrafts.v1",
            actualProfileOwner: this);
    }

    internal Task<IReadOnlyList<LabelCategoryDraftValue>> LoadAsync(CancellationToken token)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => LoadAsyncProfileDocumentCore1(token), token);

    private async Task<IReadOnlyList<LabelCategoryDraftValue>> LoadAsyncProfileDocumentCore1(CancellationToken token)
    {
        var document = await file.LoadAsync(
            AppJsonSerializer.TypeInfo<LabelCategoryDraftDocument>(JsonOptions),
            ValidDocument, legacyMigration: null, cancellationToken: token,
            maximumFileBytes: MaximumDocumentBytes);
        return document?.Drafts.ToArray() ?? [];
    }

    internal Task SaveAsync(IReadOnlyList<LabelCategoryDraftValue> drafts, CancellationToken token)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore2(drafts, token), token);

    private Task SaveAsyncProfileDocumentCore2(IReadOnlyList<LabelCategoryDraftValue> drafts, CancellationToken token)
    {
        var document = new LabelCategoryDraftDocument(1, drafts.ToArray());
        if (!ValidDocument(document))
            throw new InvalidDataException("The label draft document exceeds its supported bounds.");
        return file.SaveAsync(document,
            AppJsonSerializer.TypeInfo<LabelCategoryDraftDocument>(JsonOptions),
            token, maximumFileBytes: MaximumDocumentBytes);
    }

    private static bool ValidDocument(LabelCategoryDraftDocument? document)
    {
        if (document is not { SchemaVersion: 1, Drafts: not null } ||
            document.Drafts.Count > MaximumDrafts) return false;
        var keys = new HashSet<(string, string)>();
        foreach (var draft in document.Drafts)
        {
            if (draft is null || draft.Revision < 0 ||
                !Valid(draft.AccountId, 512, allowEmpty: false) ||
                !Guid.TryParseExact(draft.AccountIncarnationId, "N", out var incarnation) ||
                incarnation == Guid.Empty ||
                !string.Equals(incarnation.ToString("N"), draft.AccountIncarnationId,
                    StringComparison.Ordinal) ||
                !Valid(draft.AccountName, 512, allowEmpty: false) ||
                !Valid(draft.TargetLabelId, 512) ||
                draft.Name is null || draft.Color is null || draft.ProviderPath is null ||
                !Valid(draft.Name, 256) || !Valid(draft.Color, 32) ||
                !Valid(draft.ProviderPath, 2048) ||
                !keys.Add((draft.AccountId, draft.AccountIncarnationId))) return false;
        }
        return true;
    }

    private static bool Valid(string? value, int max, bool allowEmpty = true) =>
        value is null ? allowEmpty : value.Length <= max && (allowEmpty || !string.IsNullOrWhiteSpace(value));
}
