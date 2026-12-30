using System.Text.Json;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public enum HeldRestoredConfigurationStatus
{
    Observed,
    Missing,
    NotHeld,
    GenerationUnavailable,
    Ambiguous,
    Unsupported,
    Stale
}

public sealed partial class AccountConfigurationStore
{
    private const int MaximumRestoredObservationSnapshotBytes = 8 * 1024 * 1024;

    // This is a detached comparison input, not a release token or provider
    // identity. The same retained account owner is required for comparison.
    public sealed class HeldRestoredConfigurationSnapshot
    {
        private readonly AccountConfigurationStore source;
        private readonly ProviderAccountWriterLease owner;
        private readonly byte[] canonicalAccount;

        internal HeldRestoredConfigurationSnapshot(AccountConfigurationStore source,
            ProviderAccountWriterLease owner, StoredImapSmtpAccount account, byte[] canonicalAccount,
            bool hasExactLegacyReconnectMarker)
        {
            this.source = source;
            this.owner = owner;
            this.canonicalAccount = canonicalAccount;
            AccountId = account.AccountId;
            WriterGeneration = account.WriterGeneration!;
            PersistedVerificationHold = account.RequiresConnectionVerification;
            ExactLegacyReconnectMarker = hasExactLegacyReconnectMarker;
        }

        public string AccountId { get; }
        public string WriterGeneration { get; }
        public bool PersistedVerificationHold { get; }
        public bool ExactLegacyReconnectMarker { get; }

        // A caller may inspect or mutate this copy; it cannot change the
        // private bytes used to compare the persisted configuration.
        public StoredImapSmtpAccount CopyConfiguration() =>
            JsonSerializer.Deserialize(canonicalAccount,
                AppJsonSerializer.TypeInfo<StoredImapSmtpAccount[]>(JsonOptions))?.Single()
            ?? throw new InvalidDataException("The held configuration snapshot is invalid.");

        internal bool IsBoundTo(AccountConfigurationStore candidate, ProviderAccountWriterLease lease) =>
            ReferenceEquals(source, candidate) && ReferenceEquals(owner, lease);

        internal bool Matches(ReadOnlySpan<byte> current) =>
            canonicalAccount.AsSpan().SequenceEqual(current);
    }

    public sealed record HeldRestoredConfigurationObservation(
        HeldRestoredConfigurationStatus Status,
        HeldRestoredConfigurationSnapshot? Snapshot);

    public Task<HeldRestoredConfigurationObservation> ObserveHeldRestoredConfigurationAsync(
        string accountId, ProviderAccountWriterLease owner, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ObserveHeldRestoredConfigurationAsyncProfileDocumentCore1(accountId, owner, cancellationToken), cancellationToken);

    private async Task<HeldRestoredConfigurationObservation> ObserveHeldRestoredConfigurationAsyncProfileDocumentCore1(
        string accountId, ProviderAccountWriterLease owner, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(owner);
        ProviderAccountWriter writer;
        try { writer = Writer; }
        catch (NotSupportedException)
        {
            return new(HeldRestoredConfigurationStatus.Unsupported, null);
        }

        using var operation = owner.RetainOperation(writer, accountId);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                StoredImapSmtpAccount[]? accounts;
                try { accounts = await ReadPersistedForRestoredObservationAsync(cancellationToken); }
                catch (InvalidDataException)
                {
                    return new(HeldRestoredConfigurationStatus.Ambiguous, null);
                }

                if (accounts is null) return new(HeldRestoredConfigurationStatus.Missing, null);
                var matches = accounts.Where(account =>
                    string.Equals(account.AccountId, accountId, StringComparison.Ordinal)).Take(2).ToArray();
                if (matches.Length == 0) return new(HeldRestoredConfigurationStatus.Missing, null);
                if (matches.Length != 1) return new(HeldRestoredConfigurationStatus.Ambiguous, null);
                var account = matches[0];
                var legacyMarker = HasExactLegacyReconnectMarker(account);
                if (!account.RequiresConnectionVerification && !legacyMarker)
                    return new(HeldRestoredConfigurationStatus.NotHeld, null);
                if (!Guid.TryParseExact(account.WriterGeneration, "N", out _))
                    return new(HeldRestoredConfigurationStatus.GenerationUnavailable, null);

                byte[] canonical;
                try { canonical = SerializeRestoredObservationAccount(account); }
                catch (InvalidDataException)
                {
                    return new(HeldRestoredConfigurationStatus.Ambiguous, null);
                }
                return new(HeldRestoredConfigurationStatus.Observed,
                    new HeldRestoredConfigurationSnapshot(this, owner, account, canonical, legacyMarker));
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

    public Task<HeldRestoredConfigurationStatus> CompareHeldRestoredConfigurationAsync(
        HeldRestoredConfigurationSnapshot snapshot, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => CompareHeldRestoredConfigurationAsyncProfileDocumentCore2(snapshot, owner, cancellationToken), cancellationToken);

    private async Task<HeldRestoredConfigurationStatus> CompareHeldRestoredConfigurationAsyncProfileDocumentCore2(
        HeldRestoredConfigurationSnapshot snapshot, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(owner);
        if (!snapshot.IsBoundTo(this, owner)) return HeldRestoredConfigurationStatus.Stale;
        ProviderAccountWriter writer;
        try { writer = Writer; }
        catch (NotSupportedException)
        {
            return HeldRestoredConfigurationStatus.Unsupported;
        }

        using var operation = owner.RetainOperation(writer, snapshot.AccountId);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                StoredImapSmtpAccount[]? accounts;
                try { accounts = await ReadPersistedForRestoredObservationAsync(cancellationToken); }
                catch (InvalidDataException)
                {
                    return HeldRestoredConfigurationStatus.Ambiguous;
                }

                if (accounts is null) return HeldRestoredConfigurationStatus.Missing;
                var matches = accounts.Where(account =>
                    string.Equals(account.AccountId, snapshot.AccountId, StringComparison.Ordinal)).Take(2).ToArray();
                if (matches.Length == 0) return HeldRestoredConfigurationStatus.Missing;
                if (matches.Length != 1) return HeldRestoredConfigurationStatus.Ambiguous;
                var current = matches[0];
                var legacyMarker = HasExactLegacyReconnectMarker(current);
                if (!current.RequiresConnectionVerification && !legacyMarker)
                    return HeldRestoredConfigurationStatus.NotHeld;
                if (!Guid.TryParseExact(current.WriterGeneration, "N", out _))
                    return HeldRestoredConfigurationStatus.GenerationUnavailable;
                if (current.WriterGeneration != snapshot.WriterGeneration ||
                    current.RequiresConnectionVerification != snapshot.PersistedVerificationHold ||
                    legacyMarker != snapshot.ExactLegacyReconnectMarker)
                    return HeldRestoredConfigurationStatus.Stale;

                try
                {
                    var canonical = SerializeRestoredObservationAccount(current);
                    return snapshot.Matches(canonical)
                        ? HeldRestoredConfigurationStatus.Observed
                        : HeldRestoredConfigurationStatus.Stale;
                }
                catch (InvalidDataException)
                {
                    return HeldRestoredConfigurationStatus.Ambiguous;
                }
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

    private async Task<StoredImapSmtpAccount[]?> ReadPersistedForRestoredObservationAsync(
        CancellationToken cancellationToken) =>
        (await accountArrayDocumentOwner.ReadForRestoredObservationAsync(cancellationToken))?.Document.Accounts.ToArray();

    private static bool HasExactLegacyReconnectMarker(StoredImapSmtpAccount account) =>
        account.SecretName == AccountSettingsBackupService.RestoredSecretName(
            account.AccountId, account.AuthenticationKind);

    private static byte[] SerializeRestoredObservationAccount(StoredImapSmtpAccount account)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes([account],
            AppJsonSerializer.TypeInfo<StoredImapSmtpAccount[]>(JsonOptions));
        if (bytes.Length <= MaximumRestoredObservationSnapshotBytes) return bytes;
        throw new InvalidDataException("The held account configuration exceeds the observation limit.");
    }
}
