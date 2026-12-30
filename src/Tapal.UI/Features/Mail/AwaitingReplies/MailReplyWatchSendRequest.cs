// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

// Presentation of one genuine persisted row, never a substituted Gmail row or
// a provider/restore permission. The exact originals remain available for CAS.
public sealed record MailReplyWatchSendRequest
{
    internal MailReplyWatchPendingSent? Legacy { get; }
    internal TrackedSendIntent? Tracked { get; }
    private MailReplyWatchSendRequest(MailReplyWatchPendingSent? legacy, TrackedSendIntent? tracked)
    { Legacy = legacy; Tracked = tracked; }
    internal static MailReplyWatchSendRequest From(MailReplyWatchPendingSent value) =>
        MailReplyWatchPendingSentInput.Valid(value) ? new(value, null) : throw Invalid();
    internal static MailReplyWatchSendRequest From(TrackedSendIntent value) =>
        TrackedSendIntentInput.Valid(value) ? new(null, value) : throw Invalid();
    public string OperationId => Legacy?.OperationId ?? OriginalTracked.OperationId;
    public string Version => Legacy?.Version ?? OriginalTracked.CriticalRevision + OriginalTracked.WatchRevision;
    public string WatchId => Legacy?.WatchId ?? OriginalTracked.WatchId;
    public QueueCreationIdentity CreationIdentity => Legacy?.CreationIdentity ?? OriginalTracked.CreationIdentity;
    public DateTimeOffset RequestedAtUtc => Legacy?.RequestedAtUtc ?? OriginalTracked.RequestedAtUtc;
    public MailReplyWatchPendingSentState State => Legacy is { } legacy ? legacy.State : (OriginalTracked.WatchState switch
    {
        TrackedSendWatchState.Stopped => MailReplyWatchPendingSentState.Stopped,
        TrackedSendWatchState.Cancelled => MailReplyWatchPendingSentState.Cancelled,
        TrackedSendWatchState.Activated => MailReplyWatchPendingSentState.Activated,
        TrackedSendWatchState.ManualReview => MailReplyWatchPendingSentState.ManualReview,
        _ => OriginalTracked.Graph?.State switch
        {
            null => OriginalTracked.GmailResponseMessageId is null
                ? MailReplyWatchPendingSentState.Prepared : MailReplyWatchPendingSentState.ResponseObserved,
            GraphTrackedSendPhaseState.Prepared => MailReplyWatchPendingSentState.Prepared,
            GraphTrackedSendPhaseState.SendAccepted or GraphTrackedSendPhaseState.SentObserved => MailReplyWatchPendingSentState.ResponseObserved,
            _ => MailReplyWatchPendingSentState.ManualReview
        }
    });
    public bool IsTerminalHistory => State is MailReplyWatchPendingSentState.Stopped or
        MailReplyWatchPendingSentState.Activated or MailReplyWatchPendingSentState.Cancelled;
    // Presentation can offer deliberate removal. Only the original DATA owner
    // and exact SQL/Doc11/Doc24 protocol can admit a Graph deletion.
    public bool CanRemoveHistory => Legacy is not null ? IsTerminalHistory :
        OriginalTracked.CreationIdentity.ProviderKind == MailProviderKind.Gmail &&
            OriginalTracked.WatchState == TrackedSendWatchState.Activated ||
        Tracked is { } graph && TrackedSendHistoryRemovalPolicy.HasPotential(graph);
    public bool CriticalHistoryRetained => Tracked is not null && IsTerminalHistory && !CanRemoveHistory;
    private TrackedSendIntent OriginalTracked => Tracked ?? throw Invalid();
    private static InvalidDataException Invalid() => new("The original sending history is unavailable.");
}
