using Tapal.Data.Store;

namespace Tapal.App.Services;

/// <summary>
/// The caller's retained identity for one already reviewed configured-removal
/// operation. This is not a fresh preview or permission to admit a new operation.
/// </summary>
public sealed record ConfiguredAccountRemovalRecoveryRequest(
    PendingAccountRemovalStart Start,
    string ExpectedRemovalWriterGeneration,
    AccountRemovalSqlReviewedIdentity ReviewedSqlIdentity);

/// <summary>
/// Three independent observations. Even matching components do not establish
/// credential, photo, provider, or terminal account-removal completion.
/// </summary>
public sealed record ConfiguredAccountRemovalRecoveryObservation(
    string AccountId,
    Guid OperationId,
    string LocalGeneration,
    AccountRemovalConfigurationObservation Configuration,
    AccountRemovalSqlEvidenceObservation Sql,
    ContactMergeRemovalObservation PrivateDecision);

public sealed partial class AccountSetupService
{
    /// <summary>
    /// Observe one exact configured-removal operation without resuming it. The
    /// retained account writer is outermost; configuration, SQL, and private
    /// document locks are acquired separately. This is not an atomic snapshot,
    /// a fresh admission, or a terminal-removal decision. SQL observation may
    /// initialize/migrate the local store before reading its removal evidence.
    /// </summary>
    public async Task<ConfiguredAccountRemovalRecoveryObservation>
        ObserveConfiguredAccountRemovalRecoveryAsync(
            ConfiguredAccountRemovalRecoveryRequest request,
            CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Start);
        ArgumentNullException.ThrowIfNull(request.ReviewedSqlIdentity);
        var start = request.Start;
        var reviewed = request.ReviewedSqlIdentity;
        if (string.IsNullOrWhiteSpace(start.AccountId) || start.AccountId.Length > 4096 ||
            start.AccountId.Trim() != start.AccountId || start.AccountId.Any(char.IsControl) ||
            start.OperationId == Guid.Empty || !ExactRemovalGeneration(start.ExpectedLocalGeneration) ||
            !ExactRemovalGeneration(start.ExpectedWriterGeneration) ||
            !ExactRemovalGeneration(request.ExpectedRemovalWriterGeneration) ||
            start.ExpectedWriterGeneration == request.ExpectedRemovalWriterGeneration ||
            !Enum.IsDefined(start.Mode) ||
            string.IsNullOrWhiteSpace(reviewed.PrimaryAddress) ||
            reviewed.PrimaryAddress.Length > 4096 ||
            reviewed.PrimaryAddress.Trim() != reviewed.PrimaryAddress ||
            reviewed.PrimaryAddress.Any(char.IsControl) ||
            !Enum.IsDefined(reviewed.ProviderKind) ||
            start.ExpectedReviewedPrimaryAddress is null ||
            start.ExpectedReviewedProviderKind is null ||
            !string.Equals(start.ExpectedReviewedPrimaryAddress,
                reviewed.PrimaryAddress, StringComparison.Ordinal) ||
            start.ExpectedReviewedProviderKind != reviewed.ProviderKind ||
            reviewed.AccountIncarnationId != start.ExpectedAccountIncarnationId)
            throw new ArgumentException("An exact configured-removal recovery identity is required.", nameof(request));

        if (localMailStore is not IAccountRemovalSqlEvidenceStore sqlEvidenceStore ||
            localMailStore is not IProviderAccountWriterStore writerStore ||
            !ReferenceEquals(writerStore.AccountWriter, configurationStore.Writer) ||
            contactMergeResolutionStore is null)
            throw new NotSupportedException("Exact configured-removal recovery observation is unavailable in this build.");

        await using var owner = await configurationStore.AcquireAccountSyncLeaseAsync(
            start.AccountId, cancellationToken);
        var configuration = await configurationStore.ObserveConfiguredRemovalRecoveryAsync(
            start, request.ExpectedRemovalWriterGeneration, reviewed.PrimaryAddress,
            reviewed.ProviderKind, owner, cancellationToken);
        if (configuration.AccountId != start.AccountId || configuration.OperationId != start.OperationId)
            throw new InvalidDataException("The configuration observation does not match the requested removal operation.");

        var sql = await sqlEvidenceStore.ObserveAccountRemovalSqlEvidenceAsync(
            new AccountRemovalSqlIntentStart(start.AccountId, start.OperationId,
                start.ExpectedLocalGeneration, start.Mode, reviewed), cancellationToken);
        if (sql is null || sql.AccountId != start.AccountId || sql.OperationId != start.OperationId ||
            sql.LocalGeneration != start.ExpectedLocalGeneration || sql.Mode != start.Mode ||
            sql.ReviewedIdentity != reviewed)
            throw new InvalidDataException("The SQL observation does not match the requested removal operation.");

        var privateDecision = await contactMergeResolutionStore.ObserveSourceAccountRemovalReceiptAsync(
            start.AccountId, start.OperationId, start.ExpectedLocalGeneration, cancellationToken);
        if (privateDecision.AccountId != start.AccountId ||
            privateDecision.OperationId != start.OperationId ||
            privateDecision.LocalGeneration != start.ExpectedLocalGeneration)
            throw new InvalidDataException("The private observation does not match the requested removal operation.");

        return new ConfiguredAccountRemovalRecoveryObservation(start.AccountId, start.OperationId,
            start.ExpectedLocalGeneration, configuration, sql, privateDecision);
    }

    private static bool ExactRemovalGeneration(string? generation) =>
        generation is { Length: 32 } &&
        Guid.TryParseExact(generation, "N", out var parsed) &&
        parsed != Guid.Empty && parsed.ToString("N") == generation;
}
