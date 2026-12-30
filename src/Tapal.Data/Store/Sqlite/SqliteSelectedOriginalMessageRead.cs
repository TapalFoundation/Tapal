using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<MailMessage?> ReadOriginalSelectedMessageAsync(
        SelectedOriginalMessageSource source, string contentWitness,
        CancellationToken cancellationToken) =>
        (await ReadOriginalSelectedMessageCoreAsync(source, contentWitness, null, cancellationToken)).Message;

    public async Task<SelectedOriginalMessageBoundedReadResult> ReadOriginalSelectedMessageBoundedAsync(
        SelectedOriginalMessageBoundedReadRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Source is null || request.Limits is null || !request.Limits.IsWithinSupportedBounds)
            return new(SelectedOriginalMessageBoundedReadStatus.Unavailable, null, null, null, null);
        var actual = await ReadOriginalSelectedMessageCoreAsync(
            request.Source, request.ContentWitness, request, cancellationToken);
        return actual.Status == SelectedOriginalMessageBoundedReadStatus.Complete
            ? new(actual.Status, actual.Message, actual.Epoch, request.ContentWitness, request.RawPointerWitness)
            : new(actual.Status, null, null, null, null);
    }

    private async Task<(MailMessage? Message, SelectedOriginalMessageBoundedReadStatus Status, string? Epoch)>
        ReadOriginalSelectedMessageCoreAsync(SelectedOriginalMessageSource source, string contentWitness,
            SelectedOriginalMessageBoundedReadRequest? bounded, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        // Account normalization/identity, encoding, hash and count-formatting
        // destinations are charged even when the bounded request is refused.
        var admission = bounded is null ? null : new SelectedOriginalContentAdmission(bounded.Limits);
        if (admission is not null && !admission.Charge(32, 4096))
            return (null, SelectedOriginalMessageBoundedReadStatus.LimitExceeded, null);
        if (!IsValidSelectedOriginalMessageSource(source) ||
            !IsValidSelectedRawPointerWitness(contentWitness))
            return (null, SelectedOriginalMessageBoundedReadStatus.SourceChanged, null);
        if (bounded is not null && (!IsValidSelectedRawPointerWitness(bounded.RawPointerWitness) ||
                !IsLowerHex(bounded.ExpectedDatabaseEpoch, 32)))
            return (null, SelectedOriginalMessageBoundedReadStatus.Unavailable, null);
        if (bounded is not null && options.RequiredExistingProfile is { } selected &&
            !string.Equals(selected.DatabaseEpoch, bounded.ExpectedDatabaseEpoch, StringComparison.Ordinal))
            return (null, SelectedOriginalMessageBoundedReadStatus.SourceChanged, null);
        // This route consumes an already-established reader. Never initialize
        // storage or reinterpret missing lifetimes as an ordinary ID read.
        if (!initialized) throw new InvalidOperationException("The original reader is not initialized.");
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            var connection = await OpenRetentionPreviewConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                MailMessage? result; string? observedEpoch = null;
                {
                    var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                    using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                    try
                    {
                        if (!await MatchesSelectedOriginalMessageSourceAsync(connection, transaction,
                                source, cancellationToken))
                            return (null, SelectedOriginalMessageBoundedReadStatus.SourceChanged, null);
                        if (bounded is not null)
                        {
                            var identity = await ReadOriginalObservationIdentityAsync(connection, transaction, cancellationToken);
                            if (identity is null)
                                return (null, SelectedOriginalMessageBoundedReadStatus.Unavailable, null);
                            if (!string.Equals(identity.Value.Epoch, bounded.ExpectedDatabaseEpoch, StringComparison.Ordinal))
                                return (null, SelectedOriginalMessageBoundedReadStatus.SourceChanged, null);
                            observedEpoch = identity.Value.Epoch;
                            var admitted = await AdmitSelectedOriginalContentAsync(
                                connection, transaction, source, admission!, cancellationToken);
                            if (admitted != SelectedOriginalMessageBoundedReadStatus.Complete)
                                return (null, admitted, null);
                            var rawKey = await ReadSelectedRawStorageKeyAsync(connection, transaction,
                                source.AccountId, source.MessageId, cancellationToken);
                            if (rawKey is null || !string.Equals(FingerprintSelectedRawPointer(rawKey),
                                    bounded.RawPointerWitness, StringComparison.Ordinal))
                                return (null, SelectedOriginalMessageBoundedReadStatus.SourceChanged, null);
                        }
                        var summary = await ReadSummaryAsync(connection, source.MessageId, cancellationToken, transaction);
                        if (summary is null || !string.Equals(summary.AccountId, source.AccountId, StringComparison.Ordinal) ||
                            !string.Equals(summary.LocalIncarnationToken, source.MessageLocalIncarnationToken,
                                StringComparison.Ordinal))
                            return (null, SelectedOriginalMessageBoundedReadStatus.SourceChanged, null);
                        result = await ReadMessageInTransactionAsync(connection, transaction, summary, cancellationToken);
                        if (result is null || !string.Equals(
                                SelectedOriginalMessageContentWitness.Create(result), contentWitness,
                                StringComparison.Ordinal))
                            return (null, SelectedOriginalMessageBoundedReadStatus.SourceChanged, null);
                        await transaction.CommitAsync(cancellationToken);
                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                }
                return (result, SelectedOriginalMessageBoundedReadStatus.Complete, observedEpoch);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static bool IsValidSelectedOriginalMessageSource(SelectedOriginalMessageSource source) =>
        IsExactMailSourceLifetimeId(source.AccountId) &&
        IsExactMailSourceLifetimeId(source.MessageId) &&
        !LegacySampleMailboxIdentity.IsReservedAccountId(source.AccountId) &&
        IsCanonicalMailSourceAccountIncarnation(source.AccountIncarnationId) &&
        IsValidMessageIncarnation(source.MessageLocalIncarnationToken);

    private static async Task<bool> MatchesSelectedOriginalMessageSourceAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        SelectedOriginalMessageSource source, CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, """
            SELECT EXISTS(
              SELECT 1 FROM messages AS message
              JOIN accounts AS account ON account.id COLLATE BINARY = message.account_id
              JOIN message_row_incarnations AS incarnation
                ON incarnation.message_id COLLATE BINARY = message.id
              WHERE typeof(message.id) = 'text'
                AND message.id COLLATE BINARY = $messageId
                AND typeof(message.account_id) = 'text'
                AND message.account_id COLLATE BINARY = $accountId
                AND typeof(account.id) = 'text'
                AND account.id COLLATE BINARY = $accountId
                AND typeof(account.account_incarnation_id) = 'text'
                AND account.account_incarnation_id COLLATE BINARY = $accountIncarnation
                AND typeof(incarnation.message_id) = 'text'
                AND incarnation.message_id COLLATE BINARY = $messageId
                AND typeof(incarnation.incarnation) = 'text'
                AND incarnation.incarnation COLLATE BINARY = $messageIncarnation);
            """, transaction);
        await using var profilePhysical4 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$messageId", source.MessageId);
            AddParameter(command, "$accountId", source.AccountId);
            AddParameter(command, "$accountIncarnation", source.AccountIncarnationId);
            AddParameter(command, "$messageIncarnation", source.MessageLocalIncarnationToken);
            return await command.ExecuteScalarAsync(cancellationToken) is long result && result == 1;

        }
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }
}
