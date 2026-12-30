using CommunityToolkit.Mvvm.Input;
using System.Globalization;

namespace Tapal.App.ViewModels;

/// <summary>A read-only copy of one original native mail action. It grants no retry authority.</summary>
public sealed class NativeMailOutcomeReviewItem
{
    internal NativeMailOutcomeReviewItem(long outcomeId, long attemptId, string title, string context,
        string observation, string detail, bool acknowledged)
    {
        OutcomeId = outcomeId;
        AttemptId = attemptId;
        Title = title;
        Context = context;
        Observation = observation;
        Detail = detail;
        IsAcknowledged = acknowledged;
    }

    public long OutcomeId { get; }
    public long AttemptId { get; }
    public string Title { get; }
    public string Context { get; }
    public string Observation { get; }
    public string Detail { get; }
    public bool IsAcknowledged { get; }
    public string ReceiptStateLabel => IsAcknowledged
        ? "Original receipt kept in this session"
        : "Original result requires review";
}

public sealed partial class MainWindowViewModel
{
    private const int MaximumNativeMailActiveOutcomes = 32;
    private const int MaximumNativeMailOutcomeObservers = 32;
    private const int MaximumNativeMailKeptOutcomes = 128;
    private const int MaximumNativeMailOutcomeTargetFacts = 4096;
    private const int MaximumNativeMailOutcomeTargetsPerAttempt = 64;
    private const int MaximumNativeMailSameFactsNotificationAttempts = 3;

    private sealed record NativeMailOutcomeTargetFact(
        string AccountId, string MessageId, string LocalIncarnationToken,
        long SummaryRevision);

    private sealed record NativeMailOutcomeOrigin(
        string? AccountId, string? AccountIncarnation, string? MessageId,
        string? LocalIncarnation, long SummaryRevision,
        IReadOnlyList<NativeMailOutcomeTargetFact> Targets,
        string DisplayContext);

    private sealed record NativeMailOutcomeAcknowledgmentReceipt(
        long OutcomeId, long AttemptId, long ReviewedSnapshotRevision,
        long ReviewIntent, DateTimeOffset AcknowledgedAt);

    private sealed record NativeMailOutcomeFact(
        long OutcomeId, long AttemptId, string Action, bool Rules, NativeMailOutcomeOrigin Origin,
        DateTimeOffset StartedAt, DateTimeOffset? ObservedAt, bool MayHaveStarted,
        bool Settled,
        NativeMailAttemptResult? Generic, NativeRulesAttemptResult? Rule,
        string? ObservationFaultType,
        NativeMailOutcomeAcknowledgmentReceipt? Acknowledgment);

    private sealed class NativeMailOutcomeEntry(
        long outcomeId, long attemptId, string action, bool rules,
        NativeMailOutcomeOrigin origin)
    {
        internal long OutcomeId { get; } = outcomeId;
        internal long AttemptId { get; } = attemptId;
        internal string Action { get; } = action;
        internal bool Rules { get; } = rules;
        internal NativeMailOutcomeOrigin Origin { get; } = origin;
        internal DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        internal DateTimeOffset? ObservedAt { get; set; }
        internal TaskCompletionSource<Task?> RunnerReady { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? Runner { get; set; }
        internal Task? Observer { get; set; }
        internal Task<NativeMailAttemptResult>? GenericCompletion { get; set; }
        internal Task<NativeRulesAttemptResult>? RulesCompletion { get; set; }
        internal NativeMailAttemptResult? Generic { get; set; }
        internal NativeRulesAttemptResult? Rule { get; set; }
        internal string? ObservationFaultType { get; set; }
        internal bool MayHaveStarted { get; set; }
        internal bool Settled { get; set; }
    }

    private sealed record NativeMailOutcomeRow(
        NativeMailOutcomeReviewItem Item, NativeMailOutcomeEntry? Active,
        NativeMailOutcomeFact? Kept);

    private sealed record NativeMailOutcomeSnapshot(
        long Revision, IReadOnlyList<NativeMailOutcomeRow> Rows,
        IReadOnlyList<NativeMailOutcomeReviewItem> Items)
    {
        internal static NativeMailOutcomeSnapshot Empty { get; } = new(0,
            Array.Empty<NativeMailOutcomeRow>(),
            Array.Empty<NativeMailOutcomeReviewItem>());
    }

    private readonly List<NativeMailOutcomeEntry> nativeMailOutcomeActive = [];
    private readonly List<NativeMailOutcomeFact> nativeMailOutcomeKept = [];
    private readonly HashSet<Task> nativeMailOutcomeWorkers = [];
    private bool nativeMailOutcomeWorkerCapacityHeld;
    private long nativeMailOutcomeWorkerCapacityHeldAdmissionId;
    private long nativeMailOutcomeLatestAdmissionId;
    private bool nativeMailOutcomeFeedbackAdmissionHeld;
    private string? nativeMailOutcomeFeedbackAdmissionCopy;
    private readonly AsyncLocal<long?> nativeMailOutcomeNotificationOrigin = new();
    private int nativeMailOutcomeNotificationDepth;
    private bool IsPublishingNativeMailOutcome =>
        Volatile.Read(ref nativeMailOutcomeNotificationDepth) != 0 ||
        nativeMailOutcomeNotificationOrigin.Value is not null;
    private int nativeMailOutcomeTargetFactCount;
    private long nativeMailOutcomeId;
    private long nativeMailOutcomeRevision;
    private long nativeMailOutcomeAnnouncedRevision;
    private long nativeMailOutcomeNotificationAttemptRevision = -1;
    private int nativeMailOutcomeNotificationAttempts;
    private long nativeMailOutcomeReviewIntent;
    private long nativeMailOutcomeReviewedIntent;
    private bool nativeMailOutcomeNotificationHeld;
    private string? nativeMailOutcomeAdmissionHeld;
    private string? nativeMailOutcomeNotificationFault;
    private NativeMailOutcomeSnapshot nativeMailOutcomeSnapshot = NativeMailOutcomeSnapshot.Empty;
    private NativeMailOutcomeRow? nativeMailOutcomeReviewed;

    public IReadOnlyList<NativeMailOutcomeReviewItem> NativeMailOutcomeReviewItems =>
        nativeMailOutcomeSnapshot.Items;

    public bool HasReviewedNativeMailOutcome => nativeMailOutcomeReviewed is not null;
    public string ReviewedNativeMailOutcomeTitle =>
        nativeMailOutcomeReviewed?.Item.Title ?? string.Empty;
    public string ReviewedNativeMailOutcomeDetail =>
        nativeMailOutcomeReviewed?.Item.Detail ?? string.Empty;

    public string NativeMailOutcomeReviewStatus
    {
        get
        {
            lock (nativeMailQueueGate)
            {
                var pending = nativeMailOutcomeActive.Count;
                var kept = nativeMailOutcomeKept.Count;
                var status = $"{pending} original native mail action(s) need review; " +
                    $"{kept} receipt(s) kept in this session. Review never runs an action again. " +
                    $"Remaining active slots: {MaximumNativeMailActiveOutcomes - pending}; " +
                    $"kept-session slots: {MaximumNativeMailKeptOutcomes - kept}; " +
                    $"target facts: {MaximumNativeMailOutcomeTargetFacts - nativeMailOutcomeTargetFactCount}.";
                if (kept >= MaximumNativeMailKeptOutcomes ||
                    nativeMailOutcomeTargetFactCount >= MaximumNativeMailOutcomeTargetFacts)
                    status += " Session custody is full; no original result was silently removed.";
                if (nativeMailOutcomeAdmissionHeld is { } held) status += " " + held;
                if (nativeMailOutcomeFeedbackAdmissionCopy is { } feedback)
                    status += " " + feedback;
                if (nativeMailOutcomeNotificationHeld)
                    status += nativeMailOutcomeNotificationAttemptRevision == nativeMailOutcomeRevision &&
                        nativeMailOutcomeNotificationAttempts >= MaximumNativeMailSameFactsNotificationAttempts
                        ? " Result notification is held after bounded same-result replay attempts. " +
                          "The original receipt remains retained until source state changes."
                        : " Result notification is held. Refresh results to replay the current view.";
                if (nativeMailOutcomeNotificationHeld)
                    status +=
                        (nativeMailOutcomeNotificationFault is { } fault ? " " + fault : string.Empty);
                return status;
            }
        }
    }

    private static string BoundedNativeMailOutcomeText(string? value, int maximum = 160)
    {
        if (string.IsNullOrWhiteSpace(value)) return "(Unavailable)";
        var length = Math.Min(value.Length, maximum);
        if (length < value.Length && length > 0 && char.IsHighSurrogate(value[length - 1])) length--;
        return value[..length] + (length < value.Length ? "…" : string.Empty);
    }

    private NativeMailOutcomeOrigin CaptureNativeMailOutcomeOrigin(
        bool rules, NativeMessageActionWitness? messageWitness)
    {
        if (rules)
            return new(selectedAccount?.Id, selectedAccount?.AccountIncarnationId,
                null, null, -1,
                Array.Empty<NativeMailOutcomeTargetFact>(),
                "Rules action; there is no single message target. " +
                "Selected account at activation: " +
                BoundedNativeMailOutcomeText(selectedAccount?.Name) +
                ". This is context, not a Rules effect scope guarantee.");
        if (messageWitness is { } witness)
            return new(witness.AccountId, witness.Account?.AccountIncarnationId,
                witness.MessageId, witness.LocalIncarnationToken,
                witness.RowSummaryRevision,
                Array.AsReadOnly(witness.TargetRows.Select(target =>
                    new NativeMailOutcomeTargetFact(target.AccountId, target.MessageId,
                        target.LocalIncarnationToken, target.SummaryRevision)).ToArray()),
                "Original account " + BoundedNativeMailOutcomeText(witness.Account?.Name) +
                    "; subject " +
                    BoundedNativeMailOutcomeText(witness.Row.Summary.Subject) +
                    $"; {witness.TargetRows.Length} original target(s)." );
        // Other native commands have no verified one-message action witness.
        // Capture selection for review only, never as effect or retry authority.
        return new(selectedAccount?.Id, selectedAccount?.AccountIncarnationId,
            selectedMessage?.Id, selectedMessage?.Summary.LocalIncarnationToken,
            selectedMessage?.SummaryRevision ?? -1,
            Array.Empty<NativeMailOutcomeTargetFact>(),
            selectedMessage is null ? "No single message target was captured." :
                "Selection at activation: account " +
                BoundedNativeMailOutcomeText(selectedAccount?.Name) +
                "; subject " +
                BoundedNativeMailOutcomeText(selectedMessage.Summary.Subject) +
                ". The handler may use a different scope.");
    }

    private NativeMailOutcomeEntry? TryReserveNativeMailOutcome(
        long attemptId, string action, bool rules,
        Task<NativeMailAttemptResult>? generic,
        Task<NativeRulesAttemptResult>? rule,
        NativeMessageActionWitness? messageWitness = null)
    {
        var outcomeId = Interlocked.Increment(ref nativeMailOutcomeId);
        var attempted = "Original result " + outcomeId + ": " +
            (rules ? "Rules" : "Mail") + " attempt " + attemptId +
            " (" + BoundedNativeMailOutcomeText(action, 96) + ")";
        // Notification observers cannot convert a result publication into an
        // unreviewed new native action in the same callback stack.
        if (IsPublishingNativeMailOutcome)
        {
            // One exact feedback refusal is announced on a later user Refresh.
            // The inherited observer callback cannot recursively publish it,
            // and replay of the same visible facts does not advance revision
            // again. A delayed callback from an older snapshot has no grant.
            lock (nativeMailQueueGate)
            {
                var feedbackOrigin = nativeMailOutcomeNotificationOrigin.Value;
                if (!nativeMailQueueClosed && !disposed &&
                    !nativeMailOutcomeFeedbackAdmissionHeld &&
                    nativeMailOutcomeSnapshot.Revision == nativeMailOutcomeRevision &&
                    (feedbackOrigin is null || feedbackOrigin == nativeMailOutcomeRevision))
                {
                    nativeMailOutcomeFeedbackAdmissionHeld = true;
                    nativeMailOutcomeFeedbackAdmissionCopy = attempted +
                        ": result-notification feedback cannot start a new native action. " +
                        "No action started; Refresh results to review this refusal.";
                    checked { nativeMailOutcomeRevision++; }
                    nativeMailOutcomeNotificationHeld = true;
                }
            }
            return null;
        }
        // A worker-thread native callback cannot sample live selection and
        // retarget an outcome to whichever account is current later.
        if (!CanStartNativeMailWork())
        {
            lock (nativeMailQueueGate)
            {
                nativeMailOutcomeLatestAdmissionId = outcomeId;
                nativeMailOutcomeWorkerCapacityHeld = false;
                nativeMailOutcomeWorkerCapacityHeldAdmissionId = 0;
                nativeMailOutcomeFeedbackAdmissionHeld = false;
                nativeMailOutcomeFeedbackAdmissionCopy = null;
                nativeMailOutcomeAdmissionHeld =
                    attempted + ": actor admission is unavailable; no new action started.";
                checked { nativeMailOutcomeRevision++; }
                nativeMailOutcomeNotificationHeld = true;
            }
            return null;
        }
        if (messageWitness is { } originalMessage &&
            originalMessage.TargetRows.Length > MaximumNativeMailOutcomeTargetsPerAttempt)
        {
            lock (nativeMailQueueGate)
            {
                nativeMailOutcomeLatestAdmissionId = outcomeId;
                nativeMailOutcomeWorkerCapacityHeld = false;
                nativeMailOutcomeWorkerCapacityHeldAdmissionId = 0;
                nativeMailOutcomeFeedbackAdmissionHeld = false;
                nativeMailOutcomeFeedbackAdmissionCopy = null;
                nativeMailOutcomeAdmissionHeld =
                    attempted + ": original target cohort exceeds the bounded review receipt; no new action started.";
                checked { nativeMailOutcomeRevision++; }
                nativeMailOutcomeNotificationHeld = true;
            }
            return null;
        }
        // Capture immutable origin before callback-capable native status, queue
        // admission or actor handoff. No source is borrowed from a later view.
        var origin = CaptureNativeMailOutcomeOrigin(rules, messageWitness);
        var targetFacts = Math.Max(1, origin.Targets.Count);
        lock (nativeMailQueueGate)
        {
            nativeMailOutcomeLatestAdmissionId = outcomeId;
            nativeMailOutcomeFeedbackAdmissionHeld = false;
            nativeMailOutcomeFeedbackAdmissionCopy = null;
            if (nativeMailQueueClosed || disposed ||
                nativeMailOutcomeWorkers.Count >= MaximumNativeMailOutcomeObservers ||
                nativeMailOutcomeActive.Count >= MaximumNativeMailActiveOutcomes ||
                nativeMailOutcomeKept.Count >= MaximumNativeMailKeptOutcomes ||
                origin.Targets.Count > MaximumNativeMailOutcomeTargetsPerAttempt ||
                targetFacts > MaximumNativeMailOutcomeTargetFacts - nativeMailOutcomeTargetFactCount)
            {
                nativeMailOutcomeAdmissionHeld = nativeMailQueueClosed || disposed
                    ? attempted + ": native mail review is closed; no new action started."
                    : nativeMailOutcomeWorkers.Count >= MaximumNativeMailOutcomeObservers
                        ? attempted + ": original result observers are settling. " +
                          "No new action started; refresh results after an observer retires."
                    : nativeMailOutcomeActive.Count >= MaximumNativeMailActiveOutcomes
                        ? attempted + ": working slots are full. Review and keep settled originals before another action."
                        : attempted + ": session custody is full; no new action started and no original receipt was evicted.";
                checked { nativeMailOutcomeRevision++; }
                nativeMailOutcomeNotificationHeld = true;
                nativeMailOutcomeWorkerCapacityHeld =
                    nativeMailOutcomeWorkers.Count >= MaximumNativeMailOutcomeObservers;
                nativeMailOutcomeWorkerCapacityHeldAdmissionId =
                    nativeMailOutcomeWorkerCapacityHeld ? outcomeId : 0;
                return null;
            }
            var entry = new NativeMailOutcomeEntry(outcomeId, attemptId, action, rules, origin)
            {
                GenericCompletion = generic,
                RulesCompletion = rule
            };
            nativeMailOutcomeActive.Add(entry);
            nativeMailOutcomeTargetFactCount += targetFacts;
            nativeMailOutcomeAdmissionHeld = null;
            nativeMailOutcomeWorkerCapacityHeld = false;
            nativeMailOutcomeWorkerCapacityHeldAdmissionId = 0;
            checked { nativeMailOutcomeRevision++; }
            nativeMailOutcomeNotificationHeld = true;
            // The observer's first await is RunnerReady. Retain its actual
            // Task before any status observer or action can run.
            var observer = ObserveNativeMailOutcomeAsync(entry);
            entry.Observer = observer;
            nativeMailOutcomeWorkers.Add(observer);
            _ = observer.ContinueWith(static (task, state) =>
            {
                var owner = (MainWindowViewModel)state!;
                if (task.IsFaulted) _ = task.Exception;
                lock (owner.nativeMailQueueGate)
                {
                    if (!owner.nativeMailOutcomeWorkers.Remove(task)) return;
                    if (!owner.nativeMailOutcomeWorkerCapacityHeld ||
                        owner.nativeMailOutcomeLatestAdmissionId !=
                            owner.nativeMailOutcomeWorkerCapacityHeldAdmissionId ||
                        owner.nativeMailOutcomeWorkers.Count >= MaximumNativeMailOutcomeObservers ||
                        owner.nativeMailQueueClosed || owner.disposed) return;
                    owner.nativeMailOutcomeWorkerCapacityHeld = false;
                    owner.nativeMailOutcomeAdmissionHeld =
                        "An original result observer retired. Refresh results to review the current slots; " +
                        "no prior outcome was discarded.";
                    checked { owner.nativeMailOutcomeRevision++; }
                    owner.nativeMailOutcomeNotificationHeld = true;
                }
            }, this, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return entry;
        }
    }

    private static void AttachNativeMailOutcomeRunner(
        NativeMailOutcomeEntry? entry, Task? runner)
    {
        if (entry is null) return;
        entry.Runner = runner;
        entry.RunnerReady.TrySetResult(runner);
    }

    private bool TryRecordNativeMailOutcomeMayStart(NativeMailOutcomeEntry entry)
    {
        lock (nativeMailQueueGate)
        {
            if (nativeMailQueueClosed || disposed ||
                !nativeMailOutcomeActive.Contains(entry)) return false;
            entry.MayHaveStarted = true;
            checked { nativeMailOutcomeRevision++; }
            nativeMailOutcomeNotificationHeld = true;
            return true;
        }
    }

    private async Task ObserveNativeMailOutcomeAsync(NativeMailOutcomeEntry entry)
    {
        Task? runner = null;
        string? runnerFault = null;
        try
        {
            runner = await entry.RunnerReady.Task.ConfigureAwait(false);
            if (runner is not null)
            {
                try { await runner.ConfigureAwait(false); }
                catch (Exception error) { runnerFault = error.GetType().Name; }
            }
            NativeMailAttemptResult? generic = null;
            NativeRulesAttemptResult? rules = null;
            string? observationFault = runnerFault;
            if (entry.GenericCompletion is { } genericTask)
            {
                if (genericTask.IsCompletedSuccessfully) generic = genericTask.Result;
                else
                {
                    if (genericTask.IsFaulted) _ = genericTask.Exception;
                    observationFault ??= genericTask.Exception?.GetBaseException().GetType().Name ??
                        "UnsettledGenericResult";
                    generic = new(entry.AttemptId, entry.Action,
                        NativeMailAttemptDisposition.UnconfirmedAfterStart, true,
                        observationFault);
                }
            }
            if (entry.RulesCompletion is { } ruleTask)
            {
                if (ruleTask.IsCompletedSuccessfully) rules = ruleTask.Result;
                else
                {
                    var fault = ruleTask.Exception?.GetBaseException();
                    if (ruleTask.IsFaulted) _ = ruleTask.Exception;
                    observationFault ??= fault?.GetType().Name ?? "UnsettledRulesResult";
                    rules = fault is StatusPresentationAffinityException affinity &&
                        affinity.RulesObservation is { } retained ? retained :
                        new NativeRulesAttemptResult(entry.AttemptId, entry.Action,
                            NativeRulesAttemptDisposition.PresentationUnconfirmed,
                            ReviewRequired: true);
                }
            }
            lock (nativeMailQueueGate)
            {
                entry.Generic = generic;
                entry.Rule = rules;
                entry.ObservationFaultType = observationFault;
                entry.ObservedAt = DateTimeOffset.UtcNow;
                entry.Settled = true;
                checked { nativeMailOutcomeRevision++; }
                nativeMailOutcomeNotificationHeld = true;
            }
            // The real observer owns this accepted actor publication through
            // settlement. Close joins the observer and the shared publisher.
            if (!Volatile.Read(ref nativeMailQueueClosed) && !disposed)
            {
                try
                {
                    await PublishMailContentRefreshProjectionAsync(
                        TryPublishNativeMailOutcomeSnapshotOnActor,
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    lock (nativeMailQueueGate) nativeMailOutcomeNotificationHeld = true;
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            lock (nativeMailQueueGate)
            {
                entry.ObservationFaultType = error.GetType().Name;
                entry.ObservedAt = DateTimeOffset.UtcNow;
                entry.Settled = entry.RunnerReady.Task.IsCompletedSuccessfully &&
                    (runner?.IsCompleted ?? true);
                checked { nativeMailOutcomeRevision++; }
                nativeMailOutcomeNotificationHeld = true;
            }
        }
    }

    private static NativeMailOutcomeFact CaptureNativeMailOutcomeFact(
        NativeMailOutcomeEntry entry,
        NativeMailOutcomeAcknowledgmentReceipt? acknowledgment = null) => new(
        entry.OutcomeId, entry.AttemptId, entry.Action, entry.Rules, entry.Origin,
        entry.StartedAt, entry.ObservedAt, entry.MayHaveStarted, entry.Settled,
        entry.Generic, entry.Rule, entry.ObservationFaultType, acknowledgment);

    private static string DescribeNativeMailResultObservation(NativeMailOutcomeFact fact)
    {
        if (!fact.Settled) return "Still settling";
        if (fact.Rules)
            return fact.Rule?.Disposition switch
            {
                NativeRulesAttemptDisposition.Held => "Held before the Rules handler",
                NativeRulesAttemptDisposition.AdmissionFaulted => "Rules admission faulted",
                NativeRulesAttemptDisposition.HandlerReturned => "Rules handler returned",
                NativeRulesAttemptDisposition.HandlerFaulted => "Rules handler faulted",
                NativeRulesAttemptDisposition.PresentationUnconfirmed =>
                    "Rules presentation unconfirmed",
                _ => "Rules outcome unconfirmed"
            };
        return fact.Generic?.Disposition switch
        {
            NativeMailAttemptDisposition.HeldBeforeStart => "Held before the handler",
            NativeMailAttemptDisposition.HandlerReturned => "Mail handler returned",
            NativeMailAttemptDisposition.InterruptedAfterStart => "Interrupted after start",
            NativeMailAttemptDisposition.UnconfirmedAfterStart => "Outcome unconfirmed after start",
            _ => "Mail outcome unconfirmed"
        };
    }

    private static NativeMailOutcomeReviewItem CreateNativeMailOutcomeItem(
        NativeMailOutcomeFact fact)
    {
        var disposition = DescribeNativeMailResultObservation(fact);
        var knownNoStart = !fact.MayHaveStarted && (fact.Rules
            ? fact.Rule?.Disposition == NativeRulesAttemptDisposition.Held
            : fact.Generic?.Disposition == NativeMailAttemptDisposition.HeldBeforeStart);
        var rulesAdmissionFaulted = !fact.MayHaveStarted && fact.Rules &&
            fact.Rule?.Disposition == NativeRulesAttemptDisposition.AdmissionFaulted;
        var handlerReturned = fact.Rules
            ? fact.Rule?.Disposition == NativeRulesAttemptDisposition.HandlerReturned
            : fact.Generic?.Disposition == NativeMailAttemptDisposition.HandlerReturned;
        var explanation = !fact.Settled
            ? fact.MayHaveStarted
                ? "The original runner is still settling after handler admission; no result can be acknowledged yet."
                : "The original runner is still waiting or held; no result can be acknowledged yet."
            : knownNoStart
                ? "The native wrapper held this action before its handler started."
                : rulesAdmissionFaulted
                ? "Rules admission faulted before its handler started; no rule action started."
                : handlerReturned
                ? fact.Rules
                    ? "The native handler Task returned. The separate Rules owner observation below is the local action-specific evidence; handler return alone does not prove it."
                    : "The native handler Task returned. This does not prove any local write, provider delivery, operating-system effect or later view update."
                : "The handler or its presentation may have started; its complete effect is not established by this wrapper. Review the original source before any new attempt.";
        var detail = explanation +
            (fact.Rules && fact.Rule is { } rule
                ? " Rules owner observation: " + DescribeNativeRulesDomainOutcome(rule) +
                    $"; items {rule.ItemCount}, skipped {rule.SkippedCount}, held {rule.HeldCount}." +
                    " This does not establish provider delivery or later view state."
                : string.Empty) +
            " Reviewing or acknowledging this receipt never runs the action again." +
            (fact.ObservationFaultType is { } fault ? " Observation fault: " + fault + "." : string.Empty);
        return new(fact.OutcomeId, fact.AttemptId,
            $"Original result {fact.OutcomeId}: {(fact.Rules ? "Rules" : "Mail")} " +
            $"attempt {fact.AttemptId}: {fact.Action} · " +
            fact.StartedAt.ToLocalTime().ToString("MMM d, HH:mm", CultureInfo.CurrentCulture),
            fact.Origin.DisplayContext, disposition, detail,
            fact.Acknowledgment is not null);
    }

    private NativeMailOutcomeSnapshot CaptureNativeMailOutcomeSnapshotUnderGate()
    {
        var rows = new List<NativeMailOutcomeRow>();
        foreach (var entry in nativeMailOutcomeActive)
        {
            var fact = CaptureNativeMailOutcomeFact(entry);
            rows.Add(new(CreateNativeMailOutcomeItem(fact), entry, null));
        }
        foreach (var fact in nativeMailOutcomeKept)
            rows.Add(new(CreateNativeMailOutcomeItem(fact), null, fact));
        var frozen = Array.AsReadOnly(rows.ToArray());
        return new(nativeMailOutcomeRevision, frozen,
            Array.AsReadOnly(frozen.Select(row => row.Item).ToArray()));
    }

    private bool OwnsNativeMailOutcomeSnapshot(NativeMailOutcomeSnapshot snapshot)
    {
        lock (nativeMailQueueGate)
            return !nativeMailQueueClosed && !disposed &&
                statusPresentationActor is { IsCurrentActor: true } &&
                ReferenceEquals(nativeMailOutcomeSnapshot, snapshot) &&
                nativeMailOutcomeRevision == snapshot.Revision;
    }

    private bool TryPublishNativeMailOutcomeSnapshotOnActor()
    {
        if (IsPublishingNativeMailOutcome || !CanStartNativeMailWork()) return false;
        NativeMailOutcomeSnapshot snapshot;
        lock (nativeMailQueueGate)
        {
            if (nativeMailQueueClosed || disposed) return false;
            if (!nativeMailOutcomeNotificationHeld &&
                nativeMailOutcomeAnnouncedRevision == nativeMailOutcomeRevision)
                return true;
            if (nativeMailOutcomeNotificationAttemptRevision != nativeMailOutcomeRevision)
            {
                nativeMailOutcomeNotificationAttemptRevision = nativeMailOutcomeRevision;
                nativeMailOutcomeNotificationAttempts = 0;
            }
            if (nativeMailOutcomeNotificationAttempts >=
                MaximumNativeMailSameFactsNotificationAttempts)
            {
                nativeMailOutcomeNotificationHeld = true;
                nativeMailOutcomeNotificationFault =
                    "Repeated notification attempts were held for this unchanged result. " +
                    "The original outcome remains retained for source review.";
                return false;
            }
            nativeMailOutcomeNotificationAttempts++;
            snapshot = CaptureNativeMailOutcomeSnapshotUnderGate();
            nativeMailOutcomeSnapshot = snapshot;
            nativeMailOutcomeReviewed = null;
            nativeMailOutcomeReviewedIntent = 0;
            checked { nativeMailOutcomeReviewIntent++; }
        }
        var previousOrigin = nativeMailOutcomeNotificationOrigin.Value;
        nativeMailOutcomeNotificationOrigin.Value = snapshot.Revision;
        Interlocked.Increment(ref nativeMailOutcomeNotificationDepth);
        try
        {
            foreach (var property in new[] { nameof(NativeMailOutcomeReviewItems),
                nameof(NativeMailOutcomeReviewStatus), nameof(HasReviewedNativeMailOutcome),
                nameof(ReviewedNativeMailOutcomeTitle), nameof(ReviewedNativeMailOutcomeDetail) })
            {
                if (!OwnsNativeMailOutcomeSnapshot(snapshot)) return false;
                OnPropertyChanged(property);
            }
            if (!OwnsNativeMailOutcomeSnapshot(snapshot)) return false;
            lock (nativeMailQueueGate)
            {
                if (!ReferenceEquals(nativeMailOutcomeSnapshot, snapshot) ||
                    nativeMailOutcomeRevision != snapshot.Revision) return false;
                nativeMailOutcomeAnnouncedRevision = snapshot.Revision;
                nativeMailOutcomeNotificationHeld = false;
                nativeMailOutcomeNotificationFault = null;
            }
            AcknowledgeReviewedNativeMailOutcomeCommand.NotifyCanExecuteChanged();
            return OwnsNativeMailOutcomeSnapshot(snapshot);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            lock (nativeMailQueueGate)
                if (ReferenceEquals(nativeMailOutcomeSnapshot, snapshot))
                {
                    nativeMailOutcomeNotificationFault = "Result notification fault (" +
                        error.GetType().Name + ").";
                    nativeMailOutcomeNotificationHeld = true;
                    nativeMailOutcomeAnnouncedRevision = 0;
                }
            return false;
        }
        finally
        {
            Interlocked.Decrement(ref nativeMailOutcomeNotificationDepth);
            nativeMailOutcomeNotificationOrigin.Value = previousOrigin;
        }
    }

    [RelayCommand]
    private void RefreshNativeMailOutcomes()
    {
        if (IsPublishingNativeMailOutcome ||
            !CanStartNativeMailWork()) return;
        _ = TryPublishNativeMailOutcomeSnapshotOnActor();
    }

    [RelayCommand]
    private void ReviewNativeMailOutcome(NativeMailOutcomeReviewItem? item)
    {
        if (item is null || IsPublishingNativeMailOutcome ||
            !CanStartNativeMailWork()) return;
        NativeMailOutcomeSnapshot snapshot;
        long intent;
        lock (nativeMailQueueGate)
        {
            snapshot = nativeMailOutcomeSnapshot;
            if (nativeMailOutcomeNotificationHeld ||
                nativeMailOutcomeAnnouncedRevision != snapshot.Revision ||
                nativeMailOutcomeRevision != snapshot.Revision) return;
            var selectedRow = snapshot.Rows.SingleOrDefault(candidate =>
                ReferenceEquals(candidate.Item, item));
            if (selectedRow is null) return;
            if (ReferenceEquals(nativeMailOutcomeReviewed, selectedRow) &&
                nativeMailOutcomeReviewedIntent == nativeMailOutcomeReviewIntent) return;
            nativeMailOutcomeReviewed = selectedRow;
            nativeMailOutcomeReviewedIntent = 0;
            intent = checked(++nativeMailOutcomeReviewIntent);
        }
        var previousOrigin = nativeMailOutcomeNotificationOrigin.Value;
        nativeMailOutcomeNotificationOrigin.Value = snapshot.Revision;
        Interlocked.Increment(ref nativeMailOutcomeNotificationDepth);
        bool Owns()
        {
            lock (nativeMailQueueGate)
                return OwnsNativeMailOutcomeSnapshot(snapshot) &&
                    intent == nativeMailOutcomeReviewIntent &&
                    ReferenceEquals(nativeMailOutcomeReviewed?.Item, item);
        }
        try
        {
            foreach (var property in new[] { nameof(HasReviewedNativeMailOutcome),
                nameof(ReviewedNativeMailOutcomeTitle), nameof(ReviewedNativeMailOutcomeDetail) })
            {
                if (!Owns()) return;
                OnPropertyChanged(property);
            }
            if (!Owns()) return;
            lock (nativeMailQueueGate)
                if (Owns())
                {
                    nativeMailOutcomeReviewedIntent = intent;
                    nativeMailOutcomeNotificationFault = null;
                }
            AcknowledgeReviewedNativeMailOutcomeCommand.NotifyCanExecuteChanged();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            lock (nativeMailQueueGate)
                if (Owns())
                {
                    nativeMailOutcomeReviewedIntent = 0;
                    nativeMailOutcomeNotificationHeld = true;
                    nativeMailOutcomeNotificationFault = "Review notification fault (" +
                        error.GetType().Name + "). Refresh and review again.";
                }
        }
        finally
        {
            Interlocked.Decrement(ref nativeMailOutcomeNotificationDepth);
            nativeMailOutcomeNotificationOrigin.Value = previousOrigin;
        }
    }

    private bool CanAcknowledgeReviewedNativeMailOutcome()
    {
        lock (nativeMailQueueGate)
        {
            var row = nativeMailOutcomeReviewed;
            return !nativeMailQueueClosed && !disposed &&
                statusPresentationActor is { IsCurrentActor: true } &&
                !nativeMailOutcomeNotificationHeld && row is { Active: { } entry } &&
                nativeMailOutcomeReviewedIntent == nativeMailOutcomeReviewIntent &&
                nativeMailOutcomeAnnouncedRevision == nativeMailOutcomeRevision &&
                nativeMailOutcomeSnapshot.Revision == nativeMailOutcomeRevision &&
                nativeMailOutcomeSnapshot.Rows.Any(current => ReferenceEquals(current, row)) &&
                entry.Settled && (entry.Runner?.IsCompleted ?? true) &&
                nativeMailOutcomeKept.Count < MaximumNativeMailKeptOutcomes &&
                nativeMailOutcomeActive.Contains(entry);
        }
    }

    [RelayCommand(CanExecute = nameof(CanAcknowledgeReviewedNativeMailOutcome))]
    private void AcknowledgeReviewedNativeMailOutcome()
    {
        if (IsPublishingNativeMailOutcome) return;
        lock (nativeMailQueueGate)
        {
            if (!CanAcknowledgeReviewedNativeMailOutcome()) return;
            var entry = nativeMailOutcomeReviewed!.Active!;
            // Acknowledgment transfers original private facts first. It never
            // turns an unknown effect into success or grants a new attempt.
            var acknowledgment = new NativeMailOutcomeAcknowledgmentReceipt(
                entry.OutcomeId, entry.AttemptId, nativeMailOutcomeSnapshot.Revision,
                nativeMailOutcomeReviewIntent, DateTimeOffset.UtcNow);
            nativeMailOutcomeKept.Add(CaptureNativeMailOutcomeFact(entry, acknowledgment));
            nativeMailOutcomeActive.Remove(entry);
            nativeMailOutcomeReviewed = null;
            nativeMailOutcomeReviewedIntent = 0;
            checked { nativeMailOutcomeReviewIntent++; nativeMailOutcomeRevision++; }
            nativeMailOutcomeNotificationHeld = true;
        }
        _ = TryPublishNativeMailOutcomeSnapshotOnActor();
    }
}
