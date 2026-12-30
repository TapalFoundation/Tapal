using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store;

/// <summary>Selection check supplied by the store's bound encrypted-account issuer.</summary>
public interface IGmailCategoryCurrentIssuer : IQueueCreationIdentityIssuer
{
    Task RequireSameCurrentGmailCategoryAsync(QueueCreationIdentity expected,
        string selectedSecretName, string selectedWriterGeneration,
        ProviderAccountWriterLease owner, CancellationToken cancellationToken);
}

// Only the Data and Gmail assemblies can submit parser-issued metadata proof.
// False means no category authority was admitted and no summary effect began.
internal interface IGmailCategorySummaryPageStore
{
    Task<bool> TryUpsertGmailCategorySummaryPageAsync(
        QueueCreationIdentity selected, string selectedSecretName,
        string selectedWriterGeneration, IQueueCreationIdentityIssuer issuer,
        ProviderAccountWriterLease owner, IReadOnlyList<MailMessageSummary> summaries,
        IReadOnlyList<GmailCategoryMetadataProof?> proofs, CancellationToken cancellationToken);
}
