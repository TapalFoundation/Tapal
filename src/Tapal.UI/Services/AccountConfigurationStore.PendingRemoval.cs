using System.Text.Json.Serialization;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

/// <summary>A configured account's durable half of an exact account-removal operation.</summary>
public sealed record PendingAccountRemoval(
    string AccountId,
    Guid OperationId,
    string LocalGeneration,
    AccountRemovalSqlMode Mode,
    string ReviewedWriterGeneration,
    string RemovalWriterGeneration,
    string? AccountIncarnationId,
    MicrosoftOAuthPrincipal? MicrosoftPrincipal,
    DateTimeOffset BeganAtUtc,
    GoogleOAuthPrincipal? GooglePrincipal = null,
    PendingRemovalCredentialWitness? CredentialWitness = null)
{
    // Absent on historical pending rows. Preserve their serialized shape and
    // hold recovery instead of reconstructing the original review from today.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewedPrimaryAddress { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MailProviderKind? ReviewedProviderKind { get; init; }
}

/// <summary>
/// The exact configured credential selected when removal was admitted. This
/// records a reference, not ownership of a provider grant or permission to
/// delete any secret-store entry.
/// </summary>
public sealed record PendingRemovalCredentialWitness(
    string ProviderProfileId,
    MailAuthenticationKind AuthenticationKind,
    string CredentialUserName,
    string SecretName)
{
    public static PendingRemovalCredentialWitness FromAccount(StoredImapSmtpAccount account) =>
        new(account.ProviderProfileId, account.AuthenticationKind,
            account.CredentialUserName, account.SecretName);
}

public sealed record PendingAccountRemovalStart(
    string AccountId,
    Guid OperationId,
    string ExpectedLocalGeneration,
    AccountRemovalSqlMode Mode,
    string ExpectedWriterGeneration,
    string? ExpectedAccountIncarnationId,
    MicrosoftOAuthPrincipal? ExpectedMicrosoftPrincipal,
    GoogleOAuthPrincipal? ExpectedGooglePrincipal = null,
    PendingRemovalCredentialWitness? ExpectedCredentialWitness = null,
    string? ExpectedReviewedPrimaryAddress = null,
    MailProviderKind? ExpectedReviewedProviderKind = null);

public enum PendingAccountRemovalConfigurationDeleteStatus
{
    Removed,
    Missing,
    Conflict
}

public sealed partial class AccountConfigurationStore
{
    /// <summary>
    /// Admit a reviewed configured removal without holding the configuration lock
    /// across a SQL call. The retained account writer is the outer lifecycle lock.
    /// </summary>
    public Task<StoredImapSmtpAccount> BeginPendingRemovalIfReviewedAsync(
        PendingAccountRemovalStart request, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => BeginPendingRemovalIfReviewedAsyncProfileDocumentCore1(request, owner, cancellationToken), cancellationToken);

    private async Task<StoredImapSmtpAccount> BeginPendingRemovalIfReviewedAsyncProfileDocumentCore1(
        PendingAccountRemovalStart request, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(owner);
        ValidatePendingRemovalStart(request);
        if (request.ExpectedReviewedPrimaryAddress is null ||
            request.ExpectedReviewedProviderKind is null)
            throw new ArgumentException("An immutable reviewed address and provider kind are required for admission or retry.", nameof(request));
        using var operation = owner.RetainOperation(Writer, request.AccountId);
        var sqlIntent = await ObserveRequiredSqlRemovalIntentAsync(request.AccountId, cancellationToken);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var document = await ReadDocumentUnlockedAsync(cancellationToken);
                RequireNoTerminalReceipt(document, request.AccountId);
                if (document.TerminalRemovalReceipts.Any(receipt => receipt.OperationId == request.OperationId))
                    throw new InvalidOperationException("The removal operation ID already has a terminal configuration receipt.");
                var accounts = document.Accounts.ToList();
                if (accounts.Any(account => account.AccountId != request.AccountId &&
                    account.PendingRemoval?.OperationId == request.OperationId))
                    throw new InvalidOperationException("The removal operation ID is already bound to another account.");
                var index = accounts.FindIndex(account =>
                    string.Equals(account.AccountId, request.AccountId, StringComparison.Ordinal));
                if (index < 0)
                    throw new InvalidOperationException("The reviewed account configuration is missing.");
                var current = accounts[index];
                if (current.PendingRemoval is { } pending)
                {
                    if (!PendingMatchesStart(pending, request) ||
                        !PendingRemovalIsValid(current) ||
                        (sqlIntent is not null && !SqlIntentMatchesStart(sqlIntent, request)))
                        throw new InvalidOperationException("Another removal operation owns this account configuration.");
                    RequireExclusivePendingCredentialSelection(accounts, current);
                    return current;
                }

                if (sqlIntent is not null)
                    throw new InvalidOperationException("The account ID is held by another SQL removal intent.");

                if (current.WriterGeneration != request.ExpectedWriterGeneration ||
                    current.AccountIncarnationId != request.ExpectedAccountIncarnationId ||
                    current.MicrosoftPrincipal != request.ExpectedMicrosoftPrincipal ||
                    current.GooglePrincipal != request.ExpectedGooglePrincipal ||
                    !string.Equals(current.EmailAddress, request.ExpectedReviewedPrimaryAddress,
                        StringComparison.OrdinalIgnoreCase) ||
                    RecognizedRemovalProfileKind(current.ProviderProfileId) !=
                        request.ExpectedReviewedProviderKind ||
                    PendingRemovalCredentialWitness.FromAccount(current) != request.ExpectedCredentialWitness)
                    throw new InvalidOperationException("The account connection changed since removal review.");
                RequireExclusivePendingCredentialSelection(accounts, current);
                var removalGeneration = Guid.NewGuid().ToString("N");
                pending = new PendingAccountRemoval(
                    request.AccountId, request.OperationId, request.ExpectedLocalGeneration,
                    request.Mode, request.ExpectedWriterGeneration, removalGeneration,
                    request.ExpectedAccountIncarnationId, request.ExpectedMicrosoftPrincipal,
                    DateTimeOffset.UtcNow, request.ExpectedGooglePrincipal, request.ExpectedCredentialWitness)
                {
                    ReviewedPrimaryAddress = request.ExpectedReviewedPrimaryAddress,
                    ReviewedProviderKind = request.ExpectedReviewedProviderKind
                };
                var admitted = current with
                {
                    WriterGeneration = removalGeneration,
                    SyncPolicy = (current.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy) with { IsEnabled = false },
                    PendingRemoval = pending,
                    Health = PendingRemovalHoldHealth(current)
                };
                accounts[index] = admitted;
                await WriteDocumentAsync(document, document with { Accounts = accounts }, cancellationToken);
                return admitted;
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<StoredImapSmtpAccount?> ObservePendingRemovalConfigurationAsync(
        string accountId, ProviderAccountWriterLease owner, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ObservePendingRemovalConfigurationAsyncProfileDocumentCore2(accountId, owner, cancellationToken), cancellationToken);

    private async Task<StoredImapSmtpAccount?> ObservePendingRemovalConfigurationAsyncProfileDocumentCore2(
        string accountId, ProviderAccountWriterLease owner, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(owner);
        using var operation = owner.RetainOperation(Writer, accountId);
        return (await ListAsync(cancellationToken)).FirstOrDefault(account =>
            string.Equals(account.AccountId, accountId, StringComparison.Ordinal));
    }

    /// <summary>
    /// Held until the exact operation has sealed SQL/POP, photo and credential
    /// receipts plus an atomic configuration row-deletion receipt. A terminal
    /// SQL stage alone cannot authorize removal of the configured profile.
    /// </summary>
    public Task<PendingAccountRemovalConfigurationDeleteStatus> RemoveIfPendingRemovalAsync(
        PendingAccountRemovalStart request, string expectedRemovalWriterGeneration,
        ProviderAccountWriterLease owner, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RemoveIfPendingRemovalAsyncProfileDocumentCore3(request, expectedRemovalWriterGeneration, owner, cancellationToken), cancellationToken);

    private async Task<PendingAccountRemovalConfigurationDeleteStatus> RemoveIfPendingRemovalAsyncProfileDocumentCore3(
        PendingAccountRemovalStart request, string expectedRemovalWriterGeneration,
        ProviderAccountWriterLease owner, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(owner);
        ValidatePendingRemovalStart(request);
        if (!IsCanonicalNonemptyGuid(expectedRemovalWriterGeneration))
            throw new ArgumentException("The exact removal writer generation is required.", nameof(expectedRemovalWriterGeneration));
        // Keep the former async Task exception shape, including validation
        // failures, without acquiring a writer operation or opening any store.
        await Task.CompletedTask;
        throw new NotSupportedException(
            "Configured account removal is held until sealed SQL/POP, operation-bound photo and credential cleanup, and an atomic configuration deletion receipt are available.");
    }

    private async Task RequireNoSqlRemovalIntentAsync(
        string accountId, CancellationToken cancellationToken)
    {
        if (writerStore is IAccountRemovalSqlIntentStore intents &&
            await intents.ObserveAccountRemovalSqlIntentAsync(accountId, cancellationToken) is not null)
            throw new InvalidOperationException("The account ID is held by a durable SQL removal intent.");
    }

    private async Task<AccountRemovalSqlIntent?> ObserveRequiredSqlRemovalIntentAsync(
        string accountId, CancellationToken cancellationToken)
    {
        if (writerStore is not IAccountRemovalSqlIntentStore intents)
            throw new NotSupportedException("Durable SQL removal-intent admission is unavailable.");
        return await intents.ObserveAccountRemovalSqlIntentAsync(accountId, cancellationToken);
    }

    private static void ValidatePendingRemovalStart(PendingAccountRemovalStart request)
    {
        if (string.IsNullOrWhiteSpace(request.AccountId) || request.AccountId.Length > 4096 ||
            request.AccountId.Any(char.IsControl))
            throw new ArgumentException("A bounded account ID is required.", nameof(request));
        if (request.OperationId == Guid.Empty ||
            !IsCanonicalNonemptyGuid(request.ExpectedLocalGeneration) ||
            !IsCanonicalNonemptyGuid(request.ExpectedWriterGeneration) ||
            !Enum.IsDefined(request.Mode) ||
            (request.ExpectedAccountIncarnationId is not null &&
                !IsCanonicalNonemptyGuid(request.ExpectedAccountIncarnationId)) ||
            (request.ExpectedGooglePrincipal is not null &&
                (request.ExpectedAccountIncarnationId is null || !request.ExpectedGooglePrincipal.IsValid)) ||
            (request.ExpectedReviewedPrimaryAddress is not null &&
                !BoundedCredentialReference(request.ExpectedReviewedPrimaryAddress)) ||
            (request.ExpectedReviewedProviderKind is not null &&
                !Enum.IsDefined(request.ExpectedReviewedProviderKind.Value)) ||
            (request.ExpectedReviewedPrimaryAddress is null) !=
                (request.ExpectedReviewedProviderKind is null) ||
            !CredentialWitnessIsValid(request.ExpectedCredentialWitness))
            throw new ArgumentException("The reviewed removal identity is invalid.", nameof(request));
    }

    private static bool PendingMatchesStart(PendingAccountRemoval pending, PendingAccountRemovalStart request) =>
        pending.AccountId == request.AccountId &&
        pending.OperationId == request.OperationId &&
        pending.LocalGeneration == request.ExpectedLocalGeneration &&
        pending.Mode == request.Mode &&
        pending.ReviewedWriterGeneration == request.ExpectedWriterGeneration &&
        pending.AccountIncarnationId == request.ExpectedAccountIncarnationId &&
        pending.MicrosoftPrincipal == request.ExpectedMicrosoftPrincipal &&
        pending.GooglePrincipal == request.ExpectedGooglePrincipal &&
        pending.CredentialWitness == request.ExpectedCredentialWitness &&
        pending.ReviewedPrimaryAddress is not null &&
        pending.ReviewedProviderKind is not null &&
        string.Equals(pending.ReviewedPrimaryAddress,
            request.ExpectedReviewedPrimaryAddress, StringComparison.Ordinal) &&
        pending.ReviewedProviderKind == request.ExpectedReviewedProviderKind;

    private static bool SqlIntentMatchesStart(AccountRemovalSqlIntent intent, PendingAccountRemovalStart request) =>
        intent.AccountId == request.AccountId && intent.OperationId == request.OperationId &&
        intent.LocalGeneration == request.ExpectedLocalGeneration && intent.Mode == request.Mode;

    private static bool PendingRemovalIsValid(StoredImapSmtpAccount account) =>
        account.PendingRemoval is not { } pending ||
        (pending.AccountId == account.AccountId && pending.OperationId != Guid.Empty &&
         IsCanonicalNonemptyGuid(pending.LocalGeneration) && Enum.IsDefined(pending.Mode) &&
         IsCanonicalNonemptyGuid(pending.ReviewedWriterGeneration) &&
         IsCanonicalNonemptyGuid(pending.RemovalWriterGeneration) &&
         pending.ReviewedWriterGeneration != pending.RemovalWriterGeneration &&
         pending.RemovalWriterGeneration == account.WriterGeneration &&
         pending.AccountIncarnationId == account.AccountIncarnationId &&
         pending.MicrosoftPrincipal == account.MicrosoftPrincipal &&
         pending.GooglePrincipal == account.GooglePrincipal &&
         (pending.CredentialWitness is null ||
          (CredentialWitnessIsValid(pending.CredentialWitness) &&
           pending.CredentialWitness == PendingRemovalCredentialWitness.FromAccount(account))) &&
         ((pending.ReviewedPrimaryAddress is null && pending.ReviewedProviderKind is null) ||
          (pending.ReviewedPrimaryAddress is { } reviewedAddress &&
           BoundedCredentialReference(reviewedAddress) &&
           pending.ReviewedProviderKind is { } reviewedKind &&
           Enum.IsDefined(reviewedKind) &&
           RecognizedRemovalProfileKind(account.ProviderProfileId) == reviewedKind &&
           string.Equals(reviewedAddress, account.EmailAddress,
               StringComparison.OrdinalIgnoreCase) &&
           pending.CredentialWitness is not null)) &&
         !(account.SyncPolicy?.IsEnabled ?? true) && pending.BeganAtUtc.Offset == TimeSpan.Zero);

    private static bool CredentialWitnessIsValid(PendingRemovalCredentialWitness? witness) =>
        witness is not null &&
        BoundedCredentialReference(witness.ProviderProfileId) &&
        Enum.IsDefined(witness.AuthenticationKind) &&
        witness.CredentialUserName is { Length: <= 4096 } &&
        !witness.CredentialUserName.Any(char.IsControl) &&
        BoundedCredentialReference(witness.SecretName);

    private static bool BoundedCredentialReference(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 4096 &&
        value.Trim() == value && !value.Any(char.IsControl);

    private static void RequireExclusivePendingCredentialSelection(
        IReadOnlyList<StoredImapSmtpAccount> accounts, StoredImapSmtpAccount selected)
    {
        // The configuration process lock serializes cooperating account writes
        // through this admission. Different secret names can still hold the
        // same OAuth grant, so this is not a revocation/deletion authorization.
        if (accounts.Any(other => other.AccountId != selected.AccountId &&
            string.Equals(other.SecretName, selected.SecretName, StringComparison.Ordinal)))
            throw new InvalidOperationException(
                "This saved credential is selected by another configured account. Credential retirement is held.");
    }

    private static void RequireAdmittedCredentialSelection(
        IReadOnlyList<StoredImapSmtpAccount> accounts,
        StoredImapSmtpAccount? previous,
        StoredImapSmtpAccount proposed)
    {
        // Preserve the pending-removal reservation even for legacy shared-name
        // rows. A retry cannot mutate another account while removal owns the
        // selected credential reference.
        if (accounts.Any(other => other.AccountId != proposed.AccountId &&
            other.PendingRemoval is not null &&
            string.Equals(other.SecretName, proposed.SecretName, StringComparison.Ordinal)))
            throw new InvalidOperationException(
                "This saved credential is reserved by another account's pending removal operation.");

        // Keep existing legacy selections readable for metadata updates only.
        // A changed connection binds the credential to a new authority even if
        // it reuses the same name. New or changed selections must not bind a
        // credential currently selected by another account. This check runs
        // under the configuration process lock held by SaveAsync/UpdateAsync.
        if (previous is not null && SameWriterConnection(previous, proposed))
            return;
        if (accounts.Any(other => other.AccountId != proposed.AccountId &&
            string.Equals(other.SecretName, proposed.SecretName, StringComparison.Ordinal)))
            throw new InvalidOperationException(
                "This saved credential is already selected by another configured account.");
    }

    private static bool IsCanonicalNonemptyGuid(string? value) =>
        Guid.TryParseExact(value, "N", out var parsed) && parsed != Guid.Empty &&
        parsed.ToString("N") == value;

    private static SyncHealth PendingRemovalHoldHealth(StoredImapSmtpAccount account) => new(
        SyncHealthState.Paused,
        account.Health?.LastSuccessfulSync,
        account.Health?.LastAttemptAt,
        UserAction: "Account removal is pending recovery or completion. Review the removal before reconnecting or syncing.",
        LastError: null,
        NextRetryAt: null,
        RetryStatus: "Account removal is pending; provider sync is held.");
}
