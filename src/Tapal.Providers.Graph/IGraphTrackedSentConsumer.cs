// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;

namespace Tapal.Providers.Graph;

// Only original normal selected-account sync calls this product consumer.
public interface IGraphTrackedSentConsumer
{
    bool IsEnabled { get; }
    Task ObserveTrackedSentAsync(QueueCreationIdentity originalAccount,
        Func<TrackedSendIntent, Action<GraphTrackedSentReadOutcome>, CancellationToken,
            Task<GraphTrackedSentReadOutcome>> originalRead,
        Func<CancellationToken, Task<bool>> originalCurrent, CancellationToken cancellationToken);
}

// Exact data from the sealed actual adapter; never a source/effect grant.
public sealed class GraphTrackedSentIdentity
{
    public string ImmutableId { get; }
    public string RestId { get; }
    public string SentFolderId { get; }
    public string InternetMessageId { get; }
    internal GraphTrackedSentIdentity(string immutableId, string restId, string sentFolderId, string internetMessageId)
    { ImmutableId = immutableId; RestId = restId; SentFolderId = sentFolderId; InternetMessageId = internetMessageId; }
}

public enum GraphTrackedSentReadDisposition { NotIssued, Issued }
public enum GraphTrackedSentReadRetirement { NotIssued, Pending, Retired, Held }

// Internal facts are produced only by the original sealed HTTP adapter. The
// outcome keeps this SAME graph even when its outer account scope later fails.
internal interface IGraphTrackedSentReadFacts
{
    Task<GraphTrackedSentReadOutcome>? ActualTask { get; }
    GraphTrackedSentReadRetirement Retirement { get; }
    GraphTrackedSentIdentity? Candidate { get; }
    int? HttpStatus { get; }
    Exception? FirstFailure { get; }
    Exception? RetirementFailure { get; }
}

public sealed class GraphTrackedSentReadOutcome
{
    private readonly IGraphTrackedSentReadFacts? facts;
    private bool sourceUnavailable;
    public string OriginalOperationId { get; }
    public QueueCreationIdentity OriginalAccount { get; }
    public GraphTrackedSentReadDisposition Disposition => facts is null
        ? GraphTrackedSentReadDisposition.NotIssued : GraphTrackedSentReadDisposition.Issued;
    public GraphTrackedSentReadRetirement Retirement => facts?.Retirement ?? GraphTrackedSentReadRetirement.NotIssued;
    public Task<GraphTrackedSentReadOutcome>? ActualLowerTask => facts?.ActualTask;
    public bool HasRetirementDebt => facts is not null && Retirement != GraphTrackedSentReadRetirement.Retired;
    public bool SourceUnavailable => sourceUnavailable;
    public GraphTrackedSentIdentity? Identity => !sourceUnavailable &&
        Retirement == GraphTrackedSentReadRetirement.Retired ? facts?.Candidate : null;
    public int? HttpStatus => facts?.HttpStatus;
    public Exception? Failure => facts?.FirstFailure;
    public Exception? RetirementFailure => facts?.RetirementFailure;
    internal GraphTrackedSentReadOutcome(string operationId, QueueCreationIdentity account,
        IGraphTrackedSentReadFacts? originalFacts = null)
    { OriginalOperationId = operationId; OriginalAccount = account; facts = originalFacts; }
    internal void RefuseSource() => sourceUnavailable = true; // Refusal only, no grant.
}
