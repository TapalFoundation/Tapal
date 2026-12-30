using CommunityToolkit.Mvvm.Input;
using System.Globalization;
using System.Text;
using Tapal.App.Services;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

/// <summary>A read-only session receipt. Copies do not authorize an acknowledgment or mail action.</summary>
public sealed class LocalMailChangeOutcomeItem
{
    internal LocalMailChangeOutcomeItem(string title, string timeLabel, string summary,
        string detail, bool kept)
    {
        Title = title;
        TimeLabel = timeLabel;
        Summary = summary;
        Detail = detail;
        IsKept = kept;
    }

    public string Title { get; }
    public string TimeLabel { get; }
    public string Summary { get; }
    public string Detail { get; }
    public bool IsKept { get; }
    public string ReceiptStateLabel => IsKept ? "Receipt kept in this session" : "Review required";
}

public sealed partial class MainWindowViewModel
{
    private const int LocalMailOutcomeMaximumKept = 128;
    private const int LocalMailOutcomeMaximumActionFacts = 4096;
    private readonly List<LocalMailOutcomeArchiveEntry> localMailOutcomeArchive = [];
    private int localMailOutcomeKeptActionFacts;
    private long localMailOutcomeRevision;
    private long localMailOutcomeRequestRevision;
    private long localMailOutcomeReviewIntent;
    private bool localMailOutcomeWorker;
    private Task? localMailOutcomeWorkerTask;
    private ActorResultPublicationHandoff? localMailOutcomePublication;
    private readonly AsyncLocal<long?> localMailOutcomeNotificationFeedback = new();
    private string? localMailOutcomeHeldReason;
    private LocalMailOutcomeSnapshot localMailOutcomeSnapshot = LocalMailOutcomeSnapshot.Empty;
    private LocalMailOutcomeRow? localMailOutcomeReviewed;
    private LocalMailOutcomeReviewPublication? localMailOutcomeReviewPublication;
    private LocalMailOutcomeReviewReceipt? localMailOutcomeReviewReceipt;
    private string? localMailOutcomeReviewHeldReason;

    private sealed class LocalMailOutcomeReviewPublication(
        LocalMailOutcomeSnapshot snapshot, LocalMailOutcomeRow row, long intent)
    {
        internal LocalMailOutcomeSnapshot Snapshot { get; } = snapshot;
        internal LocalMailOutcomeRow Row { get; } = row;
        internal long Intent { get; } = intent;
        internal bool DetailsDelivered { get; set; }
        internal bool EligibilityAdvertised { get; set; }
        internal string? FaultType { get; set; }
    }

    // Issued only after exact detail and eligibility callback fanout returns
    // successfully on the bound actor. A selected row alone is not this receipt.
    private sealed record LocalMailOutcomeReviewReceipt(LocalMailOutcomeReviewPublication Publication);

    // Each entry owns the original immutable facts, not the producer's delegate,
    // service task, or mutable session/selection. Unknown remains unknown.
    private sealed record LocalMailOutcomeArchiveEntry(
        HistoricalMutationEffectSource? Source, HistoricalMutationEffectState State,
        object? Result, DateTimeOffset StartedAt, DateTimeOffset? ObservedAt,
        string? FaultType, HistoricalMutationReceipt? Admission,
        HistoricalMutationReceipt? Entry, HistoricalMutationReceipt? Close,
        string? BodyFaultType, bool Interrupted, IReadOnlyList<int> PublishedRuleUndoReceipts,
        int ActionFacts);

    private sealed record LocalMailOutcomeRow(
        LocalMailChangeOutcomeItem Item, HistoricalMutationFlight? Flight,
        HistoricalMutationEffect? Effect, LocalMailOutcomeArchiveEntry? Kept);

    private sealed record LocalMailOutcomeSnapshot(long Revision, IReadOnlyList<LocalMailOutcomeRow> Rows,
        IReadOnlyList<LocalMailChangeOutcomeItem> Items)
    {
        internal static LocalMailOutcomeSnapshot Empty { get; } = new(0,
            Array.Empty<LocalMailOutcomeRow>(), Array.Empty<LocalMailChangeOutcomeItem>());
    }

    public IReadOnlyList<LocalMailChangeOutcomeItem> LocalMailChangeOutcomes => localMailOutcomeSnapshot.Items;
    public string LocalMailChangeStatus
    {
        get
        {
            lock (historicalOwnershipGate)
            {
                var retained = historicalMutationInterruptedResults.Count;
                var status = $"{retained} original change group(s) need review; {localMailOutcomeArchive.Count} receipt(s) kept in this session. " +
                    "Review original, then Keep receipt to release a settled group's working slot. Kept receipts still retain recovery and Undo needs. " +
                    "Refresh rechecks this list; it does not repeat mail changes.";
                status += $" Remaining receipt capacity: {LocalMailOutcomeMaximumKept - localMailOutcomeArchive.Count}; action facts: {LocalMailOutcomeMaximumActionFacts - localMailOutcomeKeptActionFacts}. An outcome that does not fit stays retained.";
                if (localMailOutcomeHeldReason is { } reason)
                    status += $" List update held ({reason}). Refresh explicitly when the app is available.";
                if (localMailOutcomeReviewHeldReason is { } reviewReason)
                    status += $" Review update held ({reviewReason}). Choose Review original again; Keep stays unavailable until that review finishes.";
                if (localMailOutcomeArchive.Count >= LocalMailOutcomeMaximumKept ||
                    localMailOutcomeKeptActionFacts >= LocalMailOutcomeMaximumActionFacts)
                    status += " Receipt storage is full. No unresolved receipt was removed.";
                return status;
            }
        }
    }
    public bool HasReviewedLocalMailChange => localMailOutcomeReviewed is not null;
    public string ReviewedLocalMailChangeTitle => localMailOutcomeReviewed?.Item.Title ?? string.Empty;
    public string ReviewedLocalMailChangeDetail => localMailOutcomeReviewed?.Item.Detail ?? string.Empty;
    public bool CanKeepReviewedLocalMailChange
    {
        get
        {
            lock (historicalOwnershipGate)
                return CanKeepLocalMailOutcomeUnderGate(localMailOutcomeReviewed, requireConfirmedReview: false);
        }
    }

    private static string BoundedOriginalMailOutcomeSubject(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject)) return "(No subject)";
        var length = Math.Min(subject.Length, 256);
        if (length < subject.Length && length > 0 && char.IsHighSurrogate(subject[length - 1])) length--;
        return subject[..length] + (length < subject.Length ? "…" : string.Empty);
    }

    private string CaptureOriginalMailOutcomeAccountLabel(string accountId) =>
        BoundedOriginalMailOutcomeSubject(Accounts.FirstOrDefault(account =>
            string.Equals(account.Id, accountId, StringComparison.Ordinal))?.Name ?? "Original account");

    private bool HasUnresolvedOriginalRuleSourceUnderGate(HistoricalMutationEffectSource source)
    {
        bool Same(HistoricalMutationEffectSource? original) => original is { Kind: "Rules" } &&
            string.Equals(original.AccountId, source.AccountId, StringComparison.Ordinal) &&
            string.Equals(original.MessageId, source.MessageId, StringComparison.Ordinal);
        return historicalMutationFlights.Concat(historicalMutationInterruptedResults.Values)
            .SelectMany(flight => flight.Effects).Any(effect =>
                (effect.State is HistoricalMutationEffectState.Invoked or HistoricalMutationEffectState.Unconfirmed) && Same(effect.Source)) ||
            localMailOutcomeArchive.Any(entry => entry.State == HistoricalMutationEffectState.Unconfirmed && Same(entry.Source));
    }

    private void AdvanceLocalMailOutcomeRevisionUnderGate()
    {
        checked { localMailOutcomeRevision++; localMailOutcomeRequestRevision++; }
        if (!historicalOwnershipClosed && !disposed && !localMailOutcomeWorker)
            StartLocalMailOutcomeWorkerUnderGate();
    }

    private void StartLocalMailOutcomeWorkerUnderGate()
    {
        if (historicalOwnershipClosed || disposed || localMailOutcomeWorker) return;
        localMailOutcomeWorker = true;
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The real task is retained before releasing its first await. Nothing
        // callback-capable occurs while only a nominal completion exists.
        var producer = RunLocalMailOutcomeWorkerAsync(start.Task);
        localMailOutcomeWorkerTask = producer;
        _ = producer.ContinueWith(RetireLocalMailOutcomeWorker,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        start.TrySetResult(true);
    }

    private async Task RunLocalMailOutcomeWorkerAsync(Task start)
    {
        await start.ConfigureAwait(false);
        long request = 0;
        try
        {
            while (true)
            {
                lock (historicalOwnershipGate)
                {
                    if (historicalOwnershipClosed || disposed) return;
                    request = localMailOutcomeRequestRevision;
                }
                StatusActorSubmission submission;
                try
                {
                    submission = localMailOutcomePublication?.TrySubmit(PublishLocalMailOutcomeSnapshot) ??
                        new(StatusActorAdmission.Closed, null);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    HoldLocalMailOutcomeDelivery(request, $"ActorFault:{error.GetType().Name}");
                    return;
                }
                if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
                    HoldLocalMailOutcomeDelivery(request, submission.Receipt is null &&
                        submission.Admission == StatusActorAdmission.Accepted ? "MissingReceipt" : submission.Admission.ToString());
                else
                {
                    var outcome = await submission.Receipt.Settlement.ConfigureAwait(false);
                    if (outcome != StatusActorTurnOutcome.Completed)
                        HoldLocalMailOutcomeDelivery(request, outcome.ToString());
                }
                lock (historicalOwnershipGate)
                {
                    // Same-revision observer feedback does not increment this
                    // slot. Only a real later refresh or new private facts may
                    // admit a successor. Busy/Closed never auto-rescans.
                    if (historicalOwnershipClosed || disposed || request == localMailOutcomeRequestRevision) return;
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            HoldLocalMailOutcomeDelivery(request, $"ActorFault:{error.GetType().Name}");
        }
        finally
        {
            lock (historicalOwnershipGate) localMailOutcomeWorkerSettledRequest = request;
        }
    }

    private long localMailOutcomeWorkerSettledRequest;
    private void RetireLocalMailOutcomeWorker(Task producer)
    {
        if (producer.IsFaulted) _ = producer.Exception;
        lock (historicalOwnershipGate)
        {
            // This callback runs only after the real worker settled. A newest
            // request arriving at the final boundary gets one successor, never
            // a concurrent replacement of an unfinished actual worker.
            localMailOutcomeWorker = false;
            if (!historicalOwnershipClosed && !disposed &&
                localMailOutcomeWorkerSettledRequest != localMailOutcomeRequestRevision)
                StartLocalMailOutcomeWorkerUnderGate();
            CompleteHistoricalOwnershipDrainUnderGate();
        }
    }

    private void HoldLocalMailOutcomeDelivery(long request, string reason)
    {
        lock (historicalOwnershipGate)
            if (request == localMailOutcomeRequestRevision) localMailOutcomeHeldReason = reason;
    }

    private void PublishLocalMailOutcomeSnapshot()
    {
        if (!IsHistoricalOwnershipActor) return;
        LocalMailOutcomeSnapshot snapshot;
        lock (historicalOwnershipGate)
        {
            if (historicalOwnershipClosed || disposed) return;
            snapshot = CaptureLocalMailOutcomeSnapshotUnderGate();
            localMailOutcomeSnapshot = snapshot;
            localMailOutcomeReviewed = null;
            localMailOutcomeReviewPublication = null;
            localMailOutcomeReviewReceipt = null;
            localMailOutcomeReviewHeldReason = null;
            checked { localMailOutcomeReviewIntent++; }
            localMailOutcomeHeldReason = null;
        }
        NotifyLocalMailOutcomeSnapshot(snapshot);
    }

    private LocalMailOutcomeSnapshot CaptureLocalMailOutcomeSnapshotUnderGate()
    {
        var rows = new List<LocalMailOutcomeRow>();
        foreach (var flight in historicalMutationInterruptedResults.Values.OrderBy(flight => flight.Id))
            foreach (var effect in flight.Effects.Where(effect => !effect.Kept))
            {
                var facts = CaptureLocalMailOutcomeFacts(flight, effect);
                rows.Add(new(CreateLocalMailOutcomeItem(facts, kept: false), flight, effect, null));
            }
        foreach (var kept in localMailOutcomeArchive)
            rows.Add(new(CreateLocalMailOutcomeItem(kept, kept: true), null, null, kept));
        var frozen = Array.AsReadOnly(rows.ToArray());
        return new(localMailOutcomeRevision, frozen,
            Array.AsReadOnly(frozen.Select(row => row.Item).ToArray()));
    }

    private static LocalMailOutcomeArchiveEntry CaptureLocalMailOutcomeFacts(
        HistoricalMutationFlight flight, HistoricalMutationEffect effect) => new(
            effect.Source, effect.State, effect.OwnedResult, effect.StartedAt, effect.ObservedAt,
            effect.FaultType, effect.Admission, flight.Entry, flight.Close, flight.BodyFaultType, flight.Interrupted,
            Array.AsReadOnly(effect.PublishedRuleUndoReceipts.OrderBy(index => index).ToArray()),
            LocalMailOutcomeActionFacts(effect));

    private static int LocalMailOutcomeActionFacts(HistoricalMutationEffect effect) => Math.Max(1,
        Math.Max(effect.OwnedResult is RuleApplyResult rules ? rules.Receipts.Count : 0,
            effect.Source?.RulePlan?.Actions.Count ?? 0));

    private static LocalMailChangeOutcomeItem CreateLocalMailOutcomeItem(
        LocalMailOutcomeArchiveEntry facts, bool kept)
    {
        var source = facts.Source;
        var kind = source?.Kind == "Draft" ? "Original draft save" : source?.Kind == "Rules" ? "Original rule change" : "Original local mail change";
        var summary = facts.State switch
        {
            HistoricalMutationEffectState.NotInvoked => "This exact command was not called. Earlier changes in its group may have completed.",
            HistoricalMutationEffectState.Unconfirmed => "The command was called; its original outcome is unconfirmed. Keeping this receipt does not resolve it or permit a new rule attempt for this source.",
            HistoricalMutationEffectState.Acknowledged when facts.Result is DraftPublicationResult draft => draft.Kind switch
            {
                DraftPublicationWriteKind.Committed or DraftPublicationWriteKind.AlreadyCommitted => "The original draft and initial queue insertion were acknowledged locally. Provider delivery is separate.",
                _ => $"Original draft result: {draft.Kind}. Its original recovery request remains separate."
            },
            HistoricalMutationEffectState.Acknowledged when facts.Result is RuleApplyResult rules => rules.Disposition == RuleApplyDisposition.Applied
                ? $"{rules.Receipts.Count} original rule action(s) were acknowledged locally. Provider delivery is separate."
                : $"Original rule result: {rules.Disposition}; this is not an acknowledged local change.",
            _ => "No complete original acknowledgment is available. Review is required."
        };
        var detail = new StringBuilder(summary);
        detail.Append("\nThis is a captured session receipt. Reviewing or keeping it does not change the mailbox, retry a command, or prove the current selected message is the original.");
        if (source?.Kind == "Draft")
            detail.Append("\nUse the existing original draft Check status / Continue controls for its retained recovery request. Keeping this receipt does not retire content or the recovery marker.");
        if (facts.Result is RuleApplyResult ruleResult)
        {
            var queued = ruleResult.Receipts.Count(receipt => receipt.OperationId is not null);
            var undoRequired = ruleResult.Receipts.Select((receipt, index) => (receipt, index)).Count(item =>
                item.receipt.Kind == RuleApplyActionKind.MoveToFolder && item.receipt.PreviousFolderId is not null &&
                !facts.PublishedRuleUndoReceipts.Contains(item.index));
            detail.Append(CultureInfo.InvariantCulture, $"\nOriginal provider work queued: {queued}. Original move Undo fact(s) not published: {undoRequired}. Kept facts are preserved; no Undo entry is automatically duplicated.");
        }
        if (facts.State == HistoricalMutationEffectState.Unconfirmed && source?.Kind == "Rules")
            detail.Append("\nA fresh rule attempt for this original account/message remains held. An authoritative original execution journal is required to reconcile uncertainty; current mailbox appearance cannot prove what happened.");
        if (facts.Close is { } close && close.Kind is not (HistoricalMutationReceiptKind.Completed or HistoricalMutationReceiptKind.NonvisualLegacy))
            detail.Append(CultureInfo.InvariantCulture, $"\nDiagnostic completion held: {close.Kind}. This does not erase an acknowledged local effect.");
        if (facts.Admission is { } admission && facts.State == HistoricalMutationEffectState.NotInvoked)
            detail.Append(CultureInfo.InvariantCulture, $"\nOriginal command admission: {admission.Kind}.");
        if (facts.Interrupted)
            detail.Append("\nThe original group's cleanup or presentation was interrupted. Keeping its receipt preserves the outcome; it does not finish that follow-up.");
        if (source?.AccountLabel is { } accountLabel)
            detail.Append("\nCaptured original account: " + accountLabel + ". This label does not identify a current replacement account.");
        if (source?.RulePlan is { } plan)
            detail.Append("\nCaptured original folder: " + BoundedOriginalMailOutcomeSubject(plan.ExpectedSourceFolder.Name) + ". The complete original action plan remains retained privately.");
        if (facts.BodyFaultType is { } bodyFault) detail.Append("\nLocal follow-up or cleanup needs review (" + bodyFault + ").");
        if (facts.FaultType is { } fault) detail.Append("\nOriginal call requires review (" + fault + ").");
        detail.Append("\nReceipts kept here survive within this app session. They are not a durable restart journal or a new permission to write.");
        var at = facts.ObservedAt ?? facts.StartedAt;
        return new(kind + ": " + (source?.Subject ?? "(Original context unavailable)"),
            at.ToLocalTime().ToString("MMM d, HH:mm", CultureInfo.CurrentCulture), summary, detail.ToString(), kept);
    }

    private bool OwnsLocalMailOutcomeSnapshot(LocalMailOutcomeSnapshot snapshot)
    {
        lock (historicalOwnershipGate)
            return IsHistoricalOwnershipActor && !historicalOwnershipClosed && !disposed &&
                ReferenceEquals(localMailOutcomeSnapshot, snapshot) && snapshot.Revision == localMailOutcomeRevision;
    }

    private void NotifyLocalMailOutcomeSnapshot(LocalMailOutcomeSnapshot snapshot)
    {
        var previous = localMailOutcomeNotificationFeedback.Value;
        localMailOutcomeNotificationFeedback.Value = snapshot.Revision;
        try
        {
            foreach (var property in new[] { nameof(LocalMailChangeOutcomes), nameof(LocalMailChangeStatus),
                nameof(HasReviewedLocalMailChange), nameof(ReviewedLocalMailChangeTitle),
                nameof(ReviewedLocalMailChangeDetail), nameof(CanKeepReviewedLocalMailChange) })
            {
                if (!OwnsLocalMailOutcomeSnapshot(snapshot)) return;
                OnPropertyChanged(property);
            }
            if (OwnsLocalMailOutcomeSnapshot(snapshot)) KeepLocalMailChangeReceiptCommand.NotifyCanExecuteChanged();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            lock (historicalOwnershipGate)
                if (ReferenceEquals(localMailOutcomeSnapshot, snapshot) && snapshot.Revision == localMailOutcomeRevision)
                    localMailOutcomeHeldReason = "NotificationFault:" + error.GetType().Name;
        }
        finally { localMailOutcomeNotificationFeedback.Value = previous; }
    }

    [RelayCommand]
    private void RefreshLocalMailChangeOutcomes()
    {
        lock (historicalOwnershipGate)
        {
            // This notification-local route cannot create a same-facts loop,
            // even when an observer inherits this async context later.
            if (localMailOutcomeNotificationFeedback.Value is not null) return;
            if (historicalOwnershipClosed || disposed) { localMailOutcomeHeldReason = "Closed"; return; }
            checked { localMailOutcomeRequestRevision++; }
            if (!localMailOutcomeWorker) StartLocalMailOutcomeWorkerUnderGate();
        }
    }

    [RelayCommand]
    private void ReviewLocalMailChange(LocalMailChangeOutcomeItem? item)
    {
        if (!IsHistoricalOwnershipActor || item is null || localMailOutcomeNotificationFeedback.Value is not null) return;
        LocalMailOutcomeReviewPublication publication;
        lock (historicalOwnershipGate)
        {
            var intent = checked(++localMailOutcomeReviewIntent);
            // Even an equal new choice supersedes the previous receipt before
            // any callback. A foreign or stale row cannot authorize a review.
            localMailOutcomeReviewReceipt = null;
            localMailOutcomeReviewPublication = null;
            localMailOutcomeReviewHeldReason = null;
            var snapshot = localMailOutcomeSnapshot;
            if (historicalOwnershipClosed || disposed || snapshot.Revision != localMailOutcomeRevision) return;
            var row = snapshot.Rows.SingleOrDefault(row => ReferenceEquals(row.Item, item));
            if (row is null) return;
            localMailOutcomeReviewed = row;
            publication = new(snapshot, row, intent);
            localMailOutcomeReviewPublication = publication;
        }
        NotifyLocalMailOutcomeReview(publication);
    }

    private bool OwnsLocalMailOutcomeReviewUnderGate(LocalMailOutcomeReviewPublication publication) =>
        OwnsLocalMailOutcomeSnapshot(publication.Snapshot) &&
        publication.Intent == localMailOutcomeReviewIntent &&
        ReferenceEquals(localMailOutcomeReviewPublication, publication) &&
        ReferenceEquals(localMailOutcomeReviewed, publication.Row);

    private void NotifyLocalMailOutcomeReview(LocalMailOutcomeReviewPublication publication)
    {
        bool Owns()
        {
            lock (historicalOwnershipGate) return OwnsLocalMailOutcomeReviewUnderGate(publication);
        }
        var previous = localMailOutcomeNotificationFeedback.Value;
        localMailOutcomeNotificationFeedback.Value = publication.Snapshot.Revision;
        try
        {
            foreach (var property in new[] { nameof(HasReviewedLocalMailChange), nameof(ReviewedLocalMailChangeTitle),
                nameof(ReviewedLocalMailChangeDetail) })
            {
                if (!Owns()) return;
                OnPropertyChanged(property);
                if (!Owns()) return;
            }
            lock (historicalOwnershipGate)
            {
                if (!OwnsLocalMailOutcomeReviewUnderGate(publication)) return;
                publication.DetailsDelivered = true;
                publication.EligibilityAdvertised = true;
            }
            // Binding may read the provisional eligibility during this fanout,
            // but Keep requires the confirmed receipt issued only after both
            // callbacks return. Feedback cannot acknowledge on the user's behalf.
            OnPropertyChanged(nameof(CanKeepReviewedLocalMailChange));
            if (!Owns()) return;
            KeepLocalMailChangeReceiptCommand.NotifyCanExecuteChanged();
            if (!Owns()) return;
            lock (historicalOwnershipGate)
            {
                if (!OwnsLocalMailOutcomeReviewUnderGate(publication) || publication.FaultType is not null) return;
                localMailOutcomeReviewReceipt = new(publication);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            lock (historicalOwnershipGate)
            {
                if (!OwnsLocalMailOutcomeReviewUnderGate(publication)) return;
                publication.FaultType = error.GetType().Name;
                publication.EligibilityAdvertised = false;
                localMailOutcomeReviewReceipt = null;
                localMailOutcomeReviewHeldReason = "NotificationFault:" + publication.FaultType;
            }
            // One bounded eligible-to-held retraction. A throwing observer does
            // not cause recursion, rescan, transfer, or erase a newer review.
            try { if (Owns()) OnPropertyChanged(nameof(CanKeepReviewedLocalMailChange)); }
            catch (Exception retryError) when (retryError is not OutOfMemoryException) { }
            try { if (Owns()) KeepLocalMailChangeReceiptCommand.NotifyCanExecuteChanged(); }
            catch (Exception retryError) when (retryError is not OutOfMemoryException) { }
        }
        finally { localMailOutcomeNotificationFeedback.Value = previous; }
    }

    private bool CanKeepLocalMailOutcomeUnderGate(LocalMailOutcomeRow? row, bool requireConfirmedReview = true)
    {
        if (localMailOutcomeReviewPublication is not { } publication ||
            !OwnsLocalMailOutcomeReviewUnderGate(publication) || !ReferenceEquals(publication.Row, row) ||
            !publication.DetailsDelivered || !publication.EligibilityAdvertised || publication.FaultType is not null ||
            (requireConfirmedReview && (localMailOutcomeReviewReceipt is not { } receipt ||
                !ReferenceEquals(receipt.Publication, publication)))) return false;
        if (historicalOwnershipClosed || disposed || !IsHistoricalOwnershipActor || row is null ||
            row.Kept is not null || row.Flight is not { } flight || row.Effect is not { } effect || effect.Kept ||
            localMailOutcomeSnapshot.Revision != localMailOutcomeRevision ||
            !localMailOutcomeSnapshot.Rows.Any(originalRow => ReferenceEquals(originalRow, row)) ||
            !flight.Effects.Any(originalEffect => ReferenceEquals(originalEffect, effect)) ||
            !historicalMutationInterruptedResults.TryGetValue(flight.Id, out var original) || !ReferenceEquals(original, flight) ||
            flight.Active || flight.Producer is not { IsCompleted: true } || flight.Body is { IsCompleted: false } ||
            !flight.End.Task.IsCompleted || !flight.Retirement.Task.IsCompleted ||
            flight.Effects.Any(item => item.Producer is { IsCompleted: false } || item.ServiceTask is { IsCompleted: false })) return false;
        return localMailOutcomeArchive.Count < LocalMailOutcomeMaximumKept &&
            LocalMailOutcomeActionFacts(effect) <= LocalMailOutcomeMaximumActionFacts - localMailOutcomeKeptActionFacts;
    }

    [RelayCommand(CanExecute = nameof(CanKeepReviewedLocalMailChange))]
    private void KeepLocalMailChangeReceipt()
    {
        // Observer feedback cannot acknowledge a receipt on the user's behalf.
        // A genuine later command arrives outside this notification context.
        if (localMailOutcomeNotificationFeedback.Value is not null) return;
        lock (historicalOwnershipGate)
        {
            if (!CanKeepLocalMailOutcomeUnderGate(localMailOutcomeReviewed)) return;
            var row = localMailOutcomeReviewed!;
            var flight = row.Flight!;
            var effect = row.Effect!;
            // No callback or await splits custody transfer from exact admission
            // removal. UI acknowledgment is not a resolution of an unknown write.
            var retained = CaptureLocalMailOutcomeFacts(flight, effect);
            localMailOutcomeArchive.Add(retained);
            localMailOutcomeKeptActionFacts += retained.ActionFacts;
            effect.Kept = true;
            if (flight.Effects.All(item => item.Kept))
                historicalMutationInterruptedResults.Remove(flight.Id);
            localMailOutcomeReviewed = null;
            localMailOutcomeReviewPublication = null;
            localMailOutcomeReviewReceipt = null;
            localMailOutcomeReviewHeldReason = null;
            checked { localMailOutcomeReviewIntent++; }
            AdvanceLocalMailOutcomeRevisionUnderGate();
        }
    }
}
