using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.Providers.Gmail;

public sealed partial class GmailSyncService
{
    // Bind the exact HTTP observation to its mapped local row before the
    // current selected writer submits an atomic summary/category page.
    private static GmailCategoryMetadataProof? TryCreateCategoryProof(
        GmailAccountSettings currentPageSettings,
        GmailMessageSummary exactHttpSummary,
        MailMessageSummary mappedSummary)
    {
        ArgumentNullException.ThrowIfNull(currentPageSettings);
        ArgumentNullException.ThrowIfNull(exactHttpSummary);
        ArgumentNullException.ThrowIfNull(mappedSummary);
        var observed = GmailCategoryMetadataObservations.ForExactSummary(exactHttpSummary);
        if (observed?.RequestScope is not { } scope || observed.HistoryId is null ||
            currentPageSettings.GooglePrincipal is not { IsValid: true } principal ||
            !string.Equals(scope.AccountId, currentPageSettings.AccountId, StringComparison.Ordinal) ||
            !string.Equals(scope.AccountIncarnationId, currentPageSettings.AccountIncarnationId, StringComparison.Ordinal) ||
            !string.Equals(scope.WriterGeneration, currentPageSettings.WriterGeneration, StringComparison.Ordinal) ||
            !string.Equals(scope.CredentialSecretName, currentPageSettings.CredentialSecretName, StringComparison.Ordinal) ||
            !string.Equals(scope.EmailAddress, currentPageSettings.EmailAddress, StringComparison.Ordinal) ||
            !string.Equals(scope.PrincipalIssuer, principal.Issuer, StringComparison.Ordinal) ||
            !string.Equals(scope.PrincipalSubject, principal.Subject, StringComparison.Ordinal) ||
            !string.Equals(scope.ProviderMessageId, observed.ResponseProviderMessageId, StringComparison.Ordinal) ||
            !string.Equals(scope.ProviderMessageId, exactHttpSummary.Id, StringComparison.Ordinal) ||
            !string.Equals(scope.ProviderMessageId, mappedSummary.ProviderMessageId, StringComparison.Ordinal) ||
            !string.Equals(scope.AccountId, mappedSummary.AccountId, StringComparison.Ordinal) ||
            !string.Equals(MessageId(currentPageSettings, scope.ProviderMessageId),
                mappedSummary.Id, StringComparison.Ordinal))
            return null;

        // Strings are immutable and the category came from the private HTTP
        // observation. Never derive it from the public summary's mutable labels.
        return GmailCategoryMetadataProof.TryCreate(
            scope.AccountId, scope.AccountIncarnationId, scope.WriterGeneration,
            scope.CredentialSecretName, scope.EmailAddress,
            scope.PrincipalIssuer, scope.PrincipalSubject,
            scope.ProviderMessageId, observed.ResponseProviderMessageId,
            mappedSummary.Id, observed.HistoryId, observed.CandidateCategoryId,
            observed.HasExplicitLabelIds);
    }
}
