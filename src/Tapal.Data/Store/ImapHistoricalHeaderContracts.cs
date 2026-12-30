// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store;

// Prepaid original transaction evidence. These slots describe actual catches;
// they neither retire a resource nor authorize another write.
public sealed class ImapHistoryTransactionObservation
{
    private readonly Exception?[] retirement = new Exception?[4];
    public IReadOnlyList<Exception?> RetirementFailures { get; }
    public bool Invoked { get; internal set; }
    public bool CommitAttempted { get; internal set; }
    public bool CommitReturned { get; internal set; }
    public ImapHistoryWriteResult? CommittedResult { get; internal set; }
    public Exception? OriginalFailure { get; internal set; }
    public ImapHistoryTransactionObservation() => RetirementFailures = Array.AsReadOnly(retirement);
    internal void RecordRetirement(int index, Exception error) => retirement[index] ??= error;
}

public sealed class ImapHistoryAcknowledgedCleanupException : Exception
{
    public ImapHistoryWriteResult Acknowledged { get; }
    public IReadOnlyList<Exception> CleanupFailures { get; }
    public ImapHistoryAcknowledgedCleanupException(ImapHistoryWriteResult result, IReadOnlyList<Exception> failures)
        : base("The historical-header transaction committed, but original cleanup remains unresolved.",
            new AggregateException(failures))
    { Acknowledged = result; CleanupFailures = Array.AsReadOnly(failures.ToArray()); }
}

public sealed class ImapHistoryCommitUncertainException : Exception
{
    public ImapHistoryRequestIdentity Request { get; }
    public ImapHistoryTransactionObservation OriginalTransaction { get; }
    public ImapHistoryCommitUncertainException(ImapHistoryRequestIdentity request, Exception first, ImapHistoryTransactionObservation original)
        : base("The historical-header commit return is unknown. Do not repeat this interval until its original result is reviewed.", first)
    { Request = request; OriginalTransaction = original; }
}

public interface IImapHistoricalHeaderStore
{
    Task<ImapHistorySource> CaptureHistoricalHeaderSourceAsync(string accountId, string accountIncarnation,
        string localFolderId, string folderProviderPath, string writerGeneration,
        ProviderAccountWriterLease originalOwner, ImapHistoryTransactionObservation originalTransaction, CancellationToken token);
    Task<ImapHistoryWriteResult> CreateHistoricalHeaderSessionAsync(ImapHistorySource originalSource,
        string originalSessionId, ProviderAccountWriterLease originalOwner, ImapHistoryTransactionObservation originalTransaction, CancellationToken token);
    Task<IReadOnlyList<ImapHistorySession>> ListHistoricalHeaderSessionsAsync(string accountId,
        string accountIncarnation, string localFolderId, string folderProviderPath, ImapHistoryTransactionObservation originalTransaction, CancellationToken token);
    Task<ImapHistoryWriteResult> CommitHistoricalHeaderPageAsync(ImapHistorySession originalSession,
        string originalPageId, uint uidValidity, uint highWaterExclusive, uint throughUid,
        IReadOnlyList<ProviderMessageSnapshot> originalSnapshots,
        ProviderAccountWriterLease originalOwner, ImapHistoryTransactionObservation originalTransaction, CancellationToken token);
    Task<ImapHistoryWriteResult> PauseHistoricalHeaderSessionAsync(ImapHistorySession originalSession,
        ProviderAccountWriterLease originalOwner, ImapHistoryTransactionObservation originalTransaction, CancellationToken token);
    // Same-session local observation of one actual returned page. A changed
    // account, route or row holds the whole page before UI publication.
    Task<PageResult<MailMessageSummary>?> ReadExactAppliedPageAsync(ImapHistoryWriteResult original,
        ImapHistoryTransactionObservation originalTransaction, CancellationToken token);
}

