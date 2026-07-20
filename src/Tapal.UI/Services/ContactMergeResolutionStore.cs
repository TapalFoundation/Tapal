using System.Text.Json;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record ContactMergeResolution(
    string ResolutionKey,
    IReadOnlyList<string> ContactIds,
    IReadOnlyList<string> ProviderLinkIds,
    IReadOnlyList<string> EmailAddresses,
    DateTimeOffset CreatedAtUtc,
    string Note,
    IReadOnlyList<string>? SourceAccountIds = null);

public sealed record ContactMergeResolutionDocument(
    int SchemaVersion,
    IReadOnlyList<ContactMergeResolution> Resolutions);

public sealed class ContactMergeResolutionStore
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly EncryptedPrivateJsonFileStore fileStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public ContactMergeResolutionStore(IPlatformServices platformServices)
    {
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            Path.Combine(platformServices.Paths.ConfigDirectory, "contact-merge-resolutions.json"),
            "tapal.contact-merge-resolutions.key.v1",
            "Tapal.ContactMergeResolutions.v1");
    }

    public async Task<IReadOnlyList<ContactMergeResolution>> ListAsync(CancellationToken cancellationToken)
    {
        var document = await fileStore.LoadAsync<ContactMergeResolutionDocument>(
            AppJsonSerializer.TypeInfo<ContactMergeResolutionDocument>(JsonOptions),
            candidate => candidate.SchemaVersion == CurrentSchemaVersion && candidate.Resolutions is not null,
            cancellationToken);
        return document?.SchemaVersion == CurrentSchemaVersion
            ? document.Resolutions
            : [];
    }

    public async Task<ContactMergeResolution> KeepSeparateAsync(
        string resolutionKey,
        IReadOnlyList<Contact> contacts,
        string note,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(resolutionKey))
        {
            throw new InvalidOperationException("A contact merge resolution key is required.");
        }

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var resolution = new ContactMergeResolution(
            resolutionKey,
            contacts
                .Select(contact => contact.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToArray(),
            contacts
                .Select(contact => contact.ExternalUid?.Trim())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToArray(),
            contacts
                .SelectMany(contact => contact.EmailAddresses)
                .Select(email => email.Trim())
                .Where(email => email.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(email => email, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            DateTimeOffset.UtcNow,
            note.Trim(),
            contacts
                .Select(contact => contact.SourceAccountId?.Trim())
                .Where(accountId => !string.IsNullOrWhiteSpace(accountId))
                .Select(accountId => accountId!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(accountId => accountId, StringComparer.OrdinalIgnoreCase)
                .ToArray());

            var existing = await ListAsync(cancellationToken);
            var resolutions = existing
                .Where(item => !string.Equals(item.ResolutionKey, resolution.ResolutionKey, StringComparison.Ordinal))
                .Append(resolution)
                .OrderBy(item => item.CreatedAtUtc)
                .ToArray();

            await WriteAsync(new ContactMergeResolutionDocument(CurrentSchemaVersion, resolutions), cancellationToken);
            return resolution;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<int> RemoveSourceAccountAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var existing = await ListAsync(cancellationToken);
            var retained = existing
                .Where(resolution => !(resolution.SourceAccountIds ?? []).Contains(
                    accountId,
                    StringComparer.OrdinalIgnoreCase))
                .ToArray();
            var removedCount = existing.Count - retained.Length;
            if (removedCount > 0)
            {
                await WriteAsync(
                    new ContactMergeResolutionDocument(CurrentSchemaVersion, retained),
                    cancellationToken);
            }

            return removedCount;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task WriteAsync(
        ContactMergeResolutionDocument document,
        CancellationToken cancellationToken)
    {
        await fileStore.SaveAsync(
            document,
            AppJsonSerializer.TypeInfo<ContactMergeResolutionDocument>(JsonOptions),
            cancellationToken);
    }
}
