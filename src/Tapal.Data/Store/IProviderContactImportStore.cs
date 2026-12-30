using Tapal.Core.Domain;

namespace Tapal.Data.Store;

/// <summary>Admits a complete provider observation without replacing locally edited cards.</summary>
public interface IProviderContactImportStore
{
    Task<GmailContactImportResult> ImportMissingGmailContactsAsync(
        GmailContactImportScope scope,
        IReadOnlyList<Contact> contacts,
        CancellationToken cancellationToken);
}

public sealed record GmailContactImportScope(
    string AccountId,
    string EmailAddress,
    string AccountIncarnationId,
    string Issuer,
    string Subject);

public sealed record GmailContactImportResult(int Inserted, int AlreadyPresent);
