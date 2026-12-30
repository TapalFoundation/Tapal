using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

// Future Apply effect observations must copy these immutable facts before
// any callback-capable Undo or audit publication. An audit timestamp is the
// event observation time, not the later actor-handoff time.
internal abstract record MailRulesApplyPublicationFact;
internal sealed record MailRulesApplyUndoPublicationFact(UndoMove Move)
    : MailRulesApplyPublicationFact;
// Emitted only from actual complete original ACK receipts and their exact
// captured roster. Pending publication is not an armed legacy UndoMove.
internal sealed record MailRulesApplyOriginalUndoPublicationFact(
    string ExecutionId, string RuleId, string AccountId, string AccountIncarnationId,
    string MessageId, string MessageLocalIncarnationToken, string PreviousFolderId,
    string PreviousPlacementGeneration, string CommittedPlacementGeneration,
    string DestinationFolderId, QueueCreationIdentity? CreationIdentity,
    string? OperationId, MessageOperationKind? OperationKind) : MailRulesApplyPublicationFact;

internal sealed record MailRulesApplyAuditPublicationFact : MailRulesApplyPublicationFact
{
    internal const int MaximumActorUtf8Bytes = 64;
    internal const int MaximumActionUtf8Bytes = 128;
    internal const int MaximumTargetUtf8Bytes = 512;
    private const string TruncationMarker = "…";
    private const int TruncationMarkerUtf8Bytes = 3;

    private MailRulesApplyAuditPublicationFact(
        DateTimeOffset observedAt, string actor, string action, string target)
    {
        ObservedAt = observedAt;
        Actor = actor;
        Action = action;
        Target = target;
    }

    internal DateTimeOffset ObservedAt { get; }
    internal string Actor { get; }
    internal string Action { get; }
    internal string Target { get; }

    // Never refuse or defer an acknowledged effect because diagnostic text is
    // long. The factory bounds each field before the fact can enter Retain.
    internal static MailRulesApplyAuditPublicationFact Create(
        DateTimeOffset observedAt, string? actor, string? action, string? target) =>
        new(observedAt,
            BoundUtf8(actor, MaximumActorUtf8Bytes),
            BoundUtf8(action, MaximumActionUtf8Bytes),
            BoundUtf8(target, MaximumTargetUtf8Bytes));

    private static string BoundUtf8(string? value, int maximumBytes)
    {
        var source = value ?? string.Empty;
        var usedBytes = 0;
        var index = 0;
        var prefixEnd = 0;
        var prefixLimit = maximumBytes - TruncationMarkerUtf8Bytes;
        // Scan only the bounded prefix; never allocate a byte array sized to
        // an untrusted diagnostic string after a SQL receipt was acknowledged.
        while (index < source.Length)
        {
            var status = System.Text.Rune.DecodeFromUtf16(
                source.AsSpan(index), out var rune, out var consumed);
            if (status != System.Buffers.OperationStatus.Done)
            {
                rune = System.Text.Rune.ReplacementChar;
                consumed = 1;
            }
            if (usedBytes + rune.Utf8SequenceLength > maximumBytes) break;
            usedBytes += rune.Utf8SequenceLength;
            index += consumed;
            if (usedBytes <= prefixLimit) prefixEnd = index;
        }
        return index == source.Length
            ? source
            : source[..prefixEnd] + TruncationMarker;
    }
}

internal enum MailRulesApplyPublicationProgressKind
{
    Pending,
    Claimed,
    Committed,
    Unconfirmed
}

internal sealed record MailRulesApplyPublicationProgress(
    long Sequence, MailRulesApplyPublicationFact Fact,
    MailRulesApplyPublicationProgressKind Kind);
internal sealed record MailRulesApplyResultSnapshot(
    MailRulesApplyCommittedEffectReceipt Receipt,
    IReadOnlyList<MailRulesApplyPublicationProgress> Publications,
    bool ProducerSettled, bool ResultObserved);

// Mutable storage is private. Append and one-shot progress changes are O(k)
// for k new facts; Read alone makes an immutable O(n) snapshot. No newer
// admission can evict a prior committed receipt: capacity is reserved before
// effects, and an unobserved result holds its slot until safe retirement.
internal sealed partial class MailRulesApplyResultLedger
{
    internal const int MaximumRetainedOperations = 64;
    internal const int MaximumFactsPerOperation = 4096;
    internal const int MaximumRetainedFactSlots = 8192;

    private sealed class Entry
    {
        internal MailRulesApplyCommittedEffectReceipt? Receipt;
        internal OriginalCaptureOutcomeSlot? OriginalCapture;
        internal OriginalEffectOutcomeSlot? OriginalEffect;
        internal OriginalUndoOutcomeSlot? OriginalUndo;
        internal readonly List<MailRulesApplyPublicationFact> Facts = [];
        internal readonly List<MailRulesApplyPublicationProgressKind> Progress = [];
        internal int ReservedFactSlots;
        internal OriginalPreparationReservation? OriginalPreparation;
        internal bool ProducerSettled;
        internal long ObservedRevision;
    }

    private readonly object gate = new();
    private readonly Dictionary<long, Entry> byOperation = new();
    // Includes both appended facts and unused reserved slots.
    private int retainedFactSlots;

    // This reservation belongs to the existing Apply lease and the data-only
    // original-caller stage. It cannot be reused as a committed-effect receipt.
    // The future coupled effect consumer must retain and settle the reservation
    // through its actual writer/result/End path before activating that route.
    internal sealed class OriginalPreparationReservation : IDisposable
    {
        private MailRulesApplyResultLedger? owner;
        internal long OperationId { get; }
        private int completeBudgetDecided;
        private int completeBudgetReserved;
        private int requestedFactSlots;
        internal bool CompleteBudgetReserved => Volatile.Read(ref completeBudgetReserved) != 0;
        internal int RequestedFactSlots => Volatile.Read(ref requestedFactSlots);
        internal bool IsActive => Volatile.Read(ref owner) is not null;

        internal OriginalPreparationReservation(MailRulesApplyResultLedger ledger, long operationId)
        { owner = ledger; OperationId = operationId; }

        // One whole decision. A refused aggregate cannot retry a smaller prefix.
        internal bool TryReserveCompleteFactBudget(int count)
        {
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            var current = Volatile.Read(ref owner);
            return current is not null && current.TryReserveCompletePreparationBudget(this, count);
        }

        internal bool TryDecideBudget(int count)
        {
            if (Interlocked.CompareExchange(ref completeBudgetDecided, 1, 0) != 0) return false;
            Volatile.Write(ref requestedFactSlots, count);
            return true;
        }
        internal void MarkCompleteBudgetReserved() => Volatile.Write(ref completeBudgetReserved, 1);

        // These distinct slots are allocated and retained before actual writer
        // launch. Neither preparation nor the captured/no-effect slot can mint
        // a committed-effect receipt, Undo fact or retry permission.
        internal OriginalCaptureOutcomeSlot? TransferToOriginalCapture(
            string executionId, RuleOriginalEncodedPreviewCapture capture) =>
            Volatile.Read(ref owner)?.TransferToOriginalCapture(this, executionId, capture);

        internal OriginalEffectOutcomeSlot? TransferToOriginalEffect(
            RuleOriginalApplyRequest request, RuleOriginalEncodedRoster roster) =>
            Volatile.Read(ref owner)?.TransferToOriginalEffect(this, request, roster);

        internal OriginalUndoOutcomeSlot? TransferToOriginalUndo(RuleOriginalEncodedUndo undo) =>
            Volatile.Read(ref owner)?.TransferToOriginalUndo(this, undo);

        public void Dispose()
        {
            var current = Volatile.Read(ref owner);
            if (current is null) return;
            current.ReleaseNoEffectPreparation(this);
            Interlocked.CompareExchange(ref owner, null, current);
        }
    }

    internal OriginalPreparationReservation? TryReserveOriginalPreparation(long operationId)
    {
        if (operationId <= 0) throw new ArgumentOutOfRangeException(nameof(operationId));
        lock (gate)
        {
            if (byOperation.ContainsKey(operationId) || byOperation.Count >= MaximumRetainedOperations)
                return null;
            // Allocate both objects before insertion; no source callback occurs.
            var reservation = new OriginalPreparationReservation(this, operationId);
            var entry = new Entry { OriginalPreparation = reservation };
            byOperation.Add(operationId, entry);
            return reservation;
        }
    }

    private bool TryReserveCompletePreparationBudget(OriginalPreparationReservation reservation, int count)
    {
        lock (gate)
        {
            if (!byOperation.TryGetValue(reservation.OperationId, out var entry) ||
                !ReferenceEquals(entry.OriginalPreparation, reservation) || entry.Receipt is not null ||
                entry.Facts.Count != 0 || entry.Progress.Count != 0 || entry.ProducerSettled ||
                !reservation.TryDecideBudget(count) || count > MaximumFactsPerOperation ||
                count > MaximumRetainedFactSlots - retainedFactSlots) return false;
            // Reserve actual private list storage for the complete budget before
            // any later effect; a partial list allocation never grants authority.
            entry.Facts.EnsureCapacity(count);
            entry.Progress.EnsureCapacity(count);
            entry.ReservedFactSlots = count;
            retainedFactSlots += count;
            reservation.MarkCompleteBudgetReserved();
            return true;
        }
    }

    private void ReleaseNoEffectPreparation(OriginalPreparationReservation reservation)
    {
        lock (gate)
        {
            if (!byOperation.TryGetValue(reservation.OperationId, out var entry)) return;
            if (!ReferenceEquals(entry.OriginalPreparation, reservation))
                throw new InvalidOperationException("Original preparation ownership changed.");
            if (entry.OriginalCapture is not null || entry.OriginalEffect is not null || entry.OriginalUndo is not null)
            {
                // Apply retirement releases this preparation owner only. Exact
                // original outcome/storage and its complete reserved budget stay
                // readable until explicit settled-result observation/retirement.
                entry.OriginalPreparation = null;
                return;
            }
            if (entry.Receipt is not null || entry.Facts.Count != 0 || entry.Progress.Count != 0 || entry.ProducerSettled)
                throw new InvalidOperationException("Original data-only release cannot retire an effect result.");
            retainedFactSlots -= entry.ReservedFactSlots;
            byOperation.Remove(reservation.OperationId);
        }
    }

    // A future producer must reserve its operation before the first SQL/queue
    // effect. A full ledger holds admission instead of discarding old results.
    internal bool TryReserveOperation(long operationId)
    {
        if (operationId <= 0) throw new ArgumentOutOfRangeException(nameof(operationId));
        lock (gate)
        {
            if (byOperation.ContainsKey(operationId)) return true;
            if (byOperation.Count >= MaximumRetainedOperations) return false;
            byOperation.Add(operationId, new Entry());
            return true;
        }
    }

    // Reserve each group's worst-case facts before that group's SQL effect.
    // An unreserved post-commit append is a programmer error, never an
    // ordinary capacity refusal after an acknowledged transaction.
    internal bool TryReserveFactSlots(long operationId, int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        lock (gate)
        {
            if (!byOperation.TryGetValue(operationId, out var entry) ||
                entry.ProducerSettled ||
                count > MaximumFactsPerOperation - entry.Facts.Count - entry.ReservedFactSlots ||
                count > MaximumRetainedFactSlots - retainedFactSlots)
                return false;
            entry.ReservedFactSlots += count;
            retainedFactSlots += count;
            return true;
        }
    }

    internal void ReleaseUnusedFactSlots(long operationId, int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        lock (gate)
        {
            if (!byOperation.TryGetValue(operationId, out var entry) ||
                count > entry.ReservedFactSlots)
                throw new InvalidOperationException("Mail Rules Apply fact reservation was not owned.");
            entry.ReservedFactSlots -= count;
            retainedFactSlots -= count;
            InvalidateOriginalEffectObservation(entry);
        }
    }

    internal MailRulesApplyCommittedEffectReceipt Retain(
        MailRulesApplyCommittedEffectReceipt receipt,
        IReadOnlyList<MailRulesApplyPublicationFact>? newFacts)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.OperationId <= 0 || receipt.ObservationRevision <= 0)
            throw new ArgumentOutOfRangeException(nameof(receipt));
        var facts = newFacts?.ToArray() ?? [];
        foreach (var fact in facts) ArgumentNullException.ThrowIfNull(fact);
        lock (gate)
        {
            if (!byOperation.TryGetValue(receipt.OperationId, out var entry) || entry.OriginalCapture is not null || entry.OriginalUndo is not null ||
                entry.OriginalEffect is { KnownResult: not { Disposition: RuleOriginalApplyDisposition.AcknowledgedLocal } } ||
                entry.ProducerSettled)
                throw new InvalidOperationException("Mail Rules Apply result was not reserved before effects.");
            var prior = entry.Receipt;
            if (prior is not null && receipt.ObservationRevision <= prior.ObservationRevision)
            {
                if (facts.Length > 0 || receipt.ObservationRevision < prior.ObservationRevision)
                    throw new InvalidOperationException("Mail Rules Apply observation revision did not advance.");
                return prior;
            }
            if (facts.Length > entry.ReservedFactSlots)
                throw new InvalidOperationException("Mail Rules Apply publication facts exceeded pre-effect reservation.");
            _ = checked(entry.Facts.Count + facts.Length);
            if (prior is not null)
                receipt = receipt with
                {
                    AcknowledgedActionCount = Math.Max(
                        prior.AcknowledgedActionCount, receipt.AcknowledgedActionCount),
                    SkippedActionCount = Math.Max(prior.SkippedActionCount, receipt.SkippedActionCount),
                    HeldQueueActionCount = Math.Max(
                        prior.HeldQueueActionCount, receipt.HeldQueueActionCount),
                    HeldImportedRuleCount = Math.Max(
                        prior.HeldImportedRuleCount, receipt.HeldImportedRuleCount),
                    NextActionOutcomeUnconfirmed =
                        prior.NextActionOutcomeUnconfirmed || receipt.NextActionOutcomeUnconfirmed,
                    MailboxViewConfirmed = prior.MailboxViewConfirmed || receipt.MailboxViewConfirmed
                };
            // Reserve both private lists before mutating either one; an
            // allocation failure cannot leave a half-appended fact/progress pair.
            entry.Facts.EnsureCapacity(checked(entry.Facts.Count + facts.Length));
            entry.Progress.EnsureCapacity(checked(entry.Progress.Count + facts.Length));
            entry.Facts.AddRange(facts);
            for (var index = 0; index < facts.Length; index++)
                entry.Progress.Add(MailRulesApplyPublicationProgressKind.Pending);
            entry.ReservedFactSlots -= facts.Length;
            entry.Receipt = receipt;
            entry.ObservedRevision = 0;
            InvalidateOriginalEffectObservation(entry);
            return receipt;
        }
    }

    internal MailRulesApplyResultSnapshot? Read(long operationId)
    {
        lock (gate)
        {
            if (!byOperation.TryGetValue(operationId, out var entry) ||
                entry.Receipt is not { } receipt) return null;
            var progress = new MailRulesApplyPublicationProgress[entry.Facts.Count];
            for (var index = 0; index < progress.Length; index++)
                progress[index] = new MailRulesApplyPublicationProgress(
                    (long)index + 1, entry.Facts[index], entry.Progress[index]);
            return new MailRulesApplyResultSnapshot(receipt,
                Array.AsReadOnly(progress), entry.ProducerSettled,
                entry.ObservedRevision == receipt.ObservationRevision);
        }
    }

    internal MailRulesApplyCommittedEffectReceipt? ReadLatestReceipt()
    {
        lock (gate)
        {
            MailRulesApplyCommittedEffectReceipt? latest = null;
            foreach (var entry in byOperation.Values)
                if (entry.Receipt is { } receipt &&
                    (latest is null || latest.OperationId < receipt.OperationId))
                    latest = receipt;
            return latest;
        }
    }

    internal bool TryClaim(long operationId, long sequence,
        out MailRulesApplyPublicationFact? fact)
    {
        lock (gate)
        {
            fact = null;
            var entry = FindFact(operationId, sequence, out var index);
            if (entry is null ||
                entry.Progress[index] != MailRulesApplyPublicationProgressKind.Pending)
                return false;
            entry.Progress[index] = MailRulesApplyPublicationProgressKind.Claimed;
            InvalidateOriginalEffectObservation(entry);
            fact = entry.Facts[index];
            return true;
        }
    }

    internal bool Complete(long operationId, long sequence, bool committed)
    {
        lock (gate)
        {
            var entry = FindFact(operationId, sequence, out var index);
            if (entry is null ||
                entry.Progress[index] != MailRulesApplyPublicationProgressKind.Claimed)
                return false;
            entry.Progress[index] = committed
                ? MailRulesApplyPublicationProgressKind.Committed
                : MailRulesApplyPublicationProgressKind.Unconfirmed;
            InvalidateOriginalEffectObservation(entry);
            return true;
        }
    }

    private static void InvalidateOriginalEffectObservation(Entry entry)
    {
        if (entry.OriginalUndo is { } undo) { undo.ObservedRevision = 0; undo.Revision = checked(undo.Revision + 1); }
        if (entry.OriginalEffect is { } original)
        { original.ObservedRevision = 0; original.Revision = checked(original.Revision + 1); }
    }

    private Entry? FindFact(long operationId, long sequence, out int index)
    {
        index = -1;
        if (!byOperation.TryGetValue(operationId, out var entry) ||
            sequence <= 0 || sequence > entry.Facts.Count) return null;
        index = checked((int)sequence - 1);
        return entry;
    }

    internal bool MarkProducerSettled(long operationId)
    {
        lock (gate)
        {
            if (!byOperation.TryGetValue(operationId, out var entry) ||
                entry.ProducerSettled || entry.ReservedFactSlots != 0) return false;
            entry.ProducerSettled = true;
            return true;
        }
    }

    // Caller must establish actual ordinary-UI or equivalent receipt readback
    // before recording observation; a handoff Completed result alone is not it.
    internal bool MarkResultObserved(long operationId, long observationRevision)
    {
        lock (gate)
        {
            if (!byOperation.TryGetValue(operationId, out var entry) ||
                entry.Receipt?.ObservationRevision != observationRevision)
                return false;
            entry.ObservedRevision = observationRevision;
            return true;
        }
    }

    internal bool TryRetireObserved(long operationId)
    {
        lock (gate)
        {
            if (!byOperation.TryGetValue(operationId, out var entry) ||
                entry.OriginalUndo is not null || !entry.ProducerSettled || entry.Receipt is not { } receipt ||
                entry.ObservedRevision != receipt.ObservationRevision ||
                entry.ReservedFactSlots != 0 ||
                entry.OriginalPreparation is not null ||
                entry.OriginalEffect is { } original && (!original.OwnersSettled || !original.ActualCallerProducerComplete ||
                    original.ObservedRevision != original.Revision) ||
                entry.Progress.Any(kind => kind != MailRulesApplyPublicationProgressKind.Committed))
                return false;
            retainedFactSlots -= entry.Facts.Count;
            byOperation.Remove(operationId);
            return true;
        }
    }

    // Retained prelaunch original results. Assign actual known SQL result first,
    // before any validation, result construction or observable callback. These
    // private caller-only methods never manufacture truth from an exception or
    // nominal field equality. The actual command caller supplies typed results.
    internal sealed class OriginalCaptureOutcomeSlot
    {
        private readonly MailRulesApplyResultLedger owner;
        internal OriginalCaptureOutcomeSlot(MailRulesApplyResultLedger owner, long operationId,
            string executionId, RuleOriginalEncodedPreviewCapture capture)
        { this.owner = owner; OperationId = operationId; ExecutionId = executionId; Capture = capture; }
        internal long OperationId { get; }
        internal string ExecutionId { get; }
        internal RuleOriginalEncodedPreviewCapture Capture { get; }
        internal RuleOriginalPreviewCaptureResult? KnownResult;
        internal bool PhysicalInvocationStarted;
        internal bool NotInvokedKnown;
        internal bool ActualCallerProducerComplete;
        internal void MarkPhysicalInvocationStarted()
        {
            lock (owner.gate)
            {
                if (PhysicalInvocationStarted || NotInvokedKnown || OwnersSettled)
                    throw new InvalidOperationException("The exact original invocation is already decided.");
                PhysicalInvocationStarted = true;
            }
        }
        // The actual source caller invokes this only after its admitted callback
        // route has settled and the physical invocation was never entered. It
        // cannot convert an entered/unknown writer into a no-call receipt.
        internal void MarkNotInvokedBeforePhysicalAdmission()
        {
            lock (owner.gate)
            {
                if (PhysicalInvocationStarted || KnownResult is not null)
                    throw new InvalidOperationException("Entered original invocation cannot be marked not invoked.");
                NotInvokedKnown = true;
            }
        }
        internal void MarkActualCallerProducerComplete()
        { lock (owner.gate) ActualCallerProducerComplete = true; }

        internal Exception? FirstFailure;
        internal bool OwnersSettled;
        internal long Revision = 1;
        internal long ObservedRevision;
        internal void RetainActualKnown(RuleOriginalPreviewCaptureResult actualKnown)
        {
            ArgumentNullException.ThrowIfNull(actualKnown);
            lock (owner.gate)
            {
                if (KnownResult is not null) throw new InvalidOperationException("The original outcome is already retained.");
                KnownResult = actualKnown;
                Revision = checked(Revision + 1); ObservedRevision = 0;
            }
        }
        internal void RecordFirstFailure(Exception error)
        { ArgumentNullException.ThrowIfNull(error); lock (owner.gate) { FirstFailure ??= error; ObservedRevision = 0; Revision = checked(Revision + 1); } }
        internal void MarkOwnersSettled(Exception? firstFailure = null)
        {
            lock (owner.gate)
            {
                FirstFailure ??= firstFailure;
                if (!OwnersSettled) { OwnersSettled = true; Revision = checked(Revision + 1); }
                ObservedRevision = 0;
            }
        }
    }

    internal sealed class OriginalEffectOutcomeSlot
    {
        private readonly MailRulesApplyResultLedger owner;
        internal OriginalEffectOutcomeSlot(MailRulesApplyResultLedger owner, long operationId,
            RuleOriginalApplyRequest request, RuleOriginalEncodedRoster roster)
        { this.owner = owner; OperationId = operationId; Request = request; Roster = roster; }
        internal long OperationId { get; }
        internal RuleOriginalApplyRequest Request { get; }
        internal RuleOriginalEncodedRoster Roster { get; }
        internal RuleOriginalApplyResult? KnownResult;
        internal bool ActualEndProducerJoined;
        internal bool EndAcknowledged;
        internal bool AllOwnerRetirementsAttempted;
        internal bool OwnerRetirementFailed;
        private bool closeObservationRetained;
        // The actual caller supplies its returned exact M1 settlement. These
        // observations never establish SQL truth, arm Undo or acknowledge a
        // terminal native stage. Attempted cleanup remains distinct from success.
        internal void RecordOriginalM1Close(bool actualEndProducerJoined, bool endAcknowledged,
            bool allOwnerRetirementsAttempted, bool ownerRetirementFailed)
        {
            lock (owner.gate)
            {
                if (closeObservationRetained) throw new InvalidOperationException("Original M1 settlement was already retained.");
                ActualEndProducerJoined = actualEndProducerJoined;
                EndAcknowledged = endAcknowledged;
                AllOwnerRetirementsAttempted = allOwnerRetirementsAttempted;
                OwnerRetirementFailed = ownerRetirementFailed;
                closeObservationRetained = true;
                Revision = checked(Revision + 1); ObservedRevision = 0;
            }
        }

        internal bool PhysicalInvocationStarted;
        internal bool NotInvokedKnown;
        internal bool ActualCallerProducerComplete;
        internal void MarkPhysicalInvocationStarted()
        {
            lock (owner.gate)
            {
                if (PhysicalInvocationStarted || NotInvokedKnown || OwnersSettled)
                    throw new InvalidOperationException("The exact original invocation is already decided.");
                PhysicalInvocationStarted = true;
            }
        }
        // The actual source caller invokes this only after its admitted callback
        // route has settled and the physical invocation was never entered. It
        // cannot convert an entered/unknown writer into a no-call receipt.
        internal void MarkNotInvokedBeforePhysicalAdmission()
        {
            lock (owner.gate)
            {
                if (PhysicalInvocationStarted || KnownResult is not null)
                    throw new InvalidOperationException("Entered original invocation cannot be marked not invoked.");
                NotInvokedKnown = true;
            }
        }
        internal void MarkActualCallerProducerComplete()
        { lock (owner.gate) ActualCallerProducerComplete = true; }

        internal Exception? FirstFailure;
        internal bool OwnersSettled;
        internal long Revision = 1;
        internal long ObservedRevision;
        internal void RetainActualKnown(RuleOriginalApplyResult actualKnown)
        {
            ArgumentNullException.ThrowIfNull(actualKnown);
            lock (owner.gate)
            {
                if (KnownResult is not null) throw new InvalidOperationException("The original outcome is already retained.");
                KnownResult = actualKnown; // Before any later fallible work.
                Revision = checked(Revision + 1); ObservedRevision = 0;
            }
        }
        internal void RecordFirstFailure(Exception error)
        { ArgumentNullException.ThrowIfNull(error); lock (owner.gate) { FirstFailure ??= error; ObservedRevision = 0; Revision = checked(Revision + 1); } }
        internal void MarkOwnersSettled(Exception? firstFailure = null)
        {
            lock (owner.gate)
            {
                FirstFailure ??= firstFailure;
                if (!OwnersSettled) { OwnersSettled = true; Revision = checked(Revision + 1); }
                ObservedRevision = 0;
            }
        }
    }

    private bool OwnsOriginalTransfer(OriginalPreparationReservation reservation, out Entry? entry)
    {
        entry = byOperation.GetValueOrDefault(reservation.OperationId);
        return entry is not null && ReferenceEquals(entry.OriginalPreparation, reservation) &&
            reservation.IsActive && reservation.CompleteBudgetReserved && entry.Receipt is null &&
            entry.OriginalCapture is null && entry.OriginalEffect is null && entry.OriginalUndo is null && !entry.ProducerSettled &&
            entry.Facts.Count == 0 && entry.Progress.Count == 0;
    }
    private OriginalCaptureOutcomeSlot? TransferToOriginalCapture(OriginalPreparationReservation reservation,
        string executionId, RuleOriginalEncodedPreviewCapture capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        if (string.IsNullOrEmpty(executionId)) throw new ArgumentException(nameof(executionId));
        lock (gate)
        {
            if (!OwnsOriginalTransfer(reservation, out var entry)) return null;
            var slot = new OriginalCaptureOutcomeSlot(this, reservation.OperationId, executionId, capture);
            entry!.OriginalCapture = slot;
            return slot;
        }
    }
    private OriginalEffectOutcomeSlot? TransferToOriginalEffect(OriginalPreparationReservation reservation,
        RuleOriginalApplyRequest request, RuleOriginalEncodedRoster roster)
    {
        ArgumentNullException.ThrowIfNull(request); ArgumentNullException.ThrowIfNull(roster);
        if (request.ExpectedRosterSha256 != roster.Sha256 || request.ExpectedDocumentGeneration != roster.Identity.DocumentGeneration ||
            request.ExpectedDocumentFingerprint != roster.Identity.DocumentFingerprint ||
            request.ExpectedAccountIncarnationId != roster.Identity.AccountIncarnationId ||
            request.CompletePreviewGroupCount != roster.GroupCount) throw new InvalidOperationException("Original source storage is inconsistent.");
        lock (gate)
        {
            if (!OwnsOriginalTransfer(reservation, out var entry)) return null;
            var slot = new OriginalEffectOutcomeSlot(this, reservation.OperationId, request, roster);
            entry!.OriginalEffect = slot;
            return slot;
        }
    }

    internal OriginalCaptureOutcomeSlot? GetOriginalCaptureSlot(long operationId)
    { lock (gate) return byOperation.GetValueOrDefault(operationId)?.OriginalCapture; }

    internal OriginalCaptureResultSnapshot? ReadOriginalCapture(long operationId)
    {
        lock (gate)
        {
            if (byOperation.GetValueOrDefault(operationId)?.OriginalCapture is not { } slot) return null;
            return Snapshot(slot);
        }
    }
    internal IReadOnlyList<OriginalCaptureResultSnapshot> ReadOriginalCaptures()
    {
        lock (gate) return Array.AsReadOnly(byOperation.Values.Select(entry => entry.OriginalCapture)
            .OfType<OriginalCaptureOutcomeSlot>().OrderBy(slot => slot.OperationId).Select(Snapshot).ToArray());
    }
    private static OriginalCaptureResultSnapshot Snapshot(OriginalCaptureOutcomeSlot slot) => new(
        slot.OperationId, slot.Revision, slot.ExecutionId, slot.Capture, slot.KnownResult, slot.FirstFailure,
        slot.OwnersSettled, slot.ObservedRevision == slot.Revision,
        slot.PhysicalInvocationStarted, slot.NotInvokedKnown, slot.ActualCallerProducerComplete);
    internal OriginalEffectResultSnapshot? ReadOriginalEffect(long operationId)
    {
        lock (gate)
        {
            if (byOperation.GetValueOrDefault(operationId)?.OriginalEffect is not { } slot) return null;
            return new(slot.OperationId, slot.Revision, slot.Request, slot.Roster,
                slot.KnownResult, slot.FirstFailure, slot.OwnersSettled, slot.ObservedRevision == slot.Revision,
                slot.PhysicalInvocationStarted, slot.NotInvokedKnown, slot.ActualCallerProducerComplete,
                slot.ActualEndProducerJoined, slot.EndAcknowledged, slot.AllOwnerRetirementsAttempted, slot.OwnerRetirementFailed);
        }
    }
    private static bool AreAuditPublicationsSettledLocked(Entry entry)
    {
        for (var i = 0; i < entry.Facts.Count; i++)
            if (entry.Facts[i] is MailRulesApplyAuditPublicationFact &&
                entry.Progress[i] != MailRulesApplyPublicationProgressKind.Committed)
                return false;
        return true;
    }

    internal bool AreOriginalEffectPublicationsSettled(long operationId)
    {
        lock (gate) return byOperation.GetValueOrDefault(operationId) is { OriginalEffect: not null } entry &&
            entry.ReservedFactSlots == 0 && AreAuditPublicationsSettledLocked(entry);
    }

    internal bool MarkOriginalEffectObserved(long operationId, long revision)
    {
        lock (gate)
        {
            if (!byOperation.TryGetValue(operationId, out var entry) || entry.OriginalEffect is not { } slot ||
                !slot.OwnersSettled || !slot.ActualCallerProducerComplete || slot.KnownResult is null || slot.Revision != revision) return false;
            slot.ObservedRevision = revision;
            if (entry.Receipt is { } receipt && entry.ProducerSettled)
                entry.ObservedRevision = receipt.ObservationRevision;
            return true;
        }
    }
    internal bool HoldOriginalEffectObservation(long operationId, long revision)
    {
        lock (gate)
        {
            if (!byOperation.TryGetValue(operationId, out var entry) || entry.OriginalEffect is not { } slot || slot.Revision != revision) return false;
            slot.ObservedRevision = 0;
            entry.ObservedRevision = 0;
            return true;
        }
    }
    internal bool TryRetireObservedOriginalEffect(long operationId, long revision)
    {
        lock (gate)
        {
            if (!byOperation.TryGetValue(operationId, out var entry) || entry.OriginalEffect is not { } slot ||
                entry.OriginalPreparation is not null || !slot.OwnersSettled || !slot.ActualCallerProducerComplete || slot.KnownResult is null ||
                slot.Revision != revision || slot.ObservedRevision != revision || entry.ReservedFactSlots != 0 ||
                !AreAuditPublicationsSettledLocked(entry) ||
                entry.Receipt is { } receipt && (!entry.ProducerSettled || entry.ObservedRevision != receipt.ObservationRevision))
                return false;
            // Historical SQL/native/marker original data remains immutable.
            retainedFactSlots -= entry.Facts.Count; byOperation.Remove(operationId); return true;
        }
    }

    internal IReadOnlyList<OriginalEffectResultSnapshot> ReadOriginalEffects()
    {
        lock (gate) return Array.AsReadOnly(byOperation.Values.Select(entry => entry.OriginalEffect)
            .OfType<OriginalEffectOutcomeSlot>().OrderBy(slot => slot.OperationId).Select(slot =>
                new OriginalEffectResultSnapshot(slot.OperationId, slot.Revision, slot.Request, slot.Roster,
                    slot.KnownResult, slot.FirstFailure, slot.OwnersSettled, slot.ObservedRevision == slot.Revision,
                    slot.PhysicalInvocationStarted, slot.NotInvokedKnown, slot.ActualCallerProducerComplete,
                    slot.ActualEndProducerJoined, slot.EndAcknowledged, slot.AllOwnerRetirementsAttempted, slot.OwnerRetirementFailed)).ToArray());
    }

    // Requires an explicit exact ordinary/equivalent accessible result readback;
    // task/handoff completion alone does not call this private consumer seam.
    internal bool MarkOriginalCaptureObserved(long operationId, long revision)
    {
        lock (gate)
        {
            if (byOperation.GetValueOrDefault(operationId)?.OriginalCapture is not { } slot ||
                !slot.OwnersSettled || !slot.ActualCallerProducerComplete || slot.KnownResult is null || slot.Revision != revision) return false;
            slot.ObservedRevision = revision; return true;
        }
    }
    internal bool HoldOriginalCaptureObservation(long operationId, long revision)
    {
        lock (gate)
        {
            if (byOperation.GetValueOrDefault(operationId)?.OriginalCapture is not { } slot || slot.Revision != revision) return false;
            slot.ObservedRevision = 0; return true;
        }
    }
    internal bool TryRetireObservedOriginalCapture(long operationId, long revision)
    {
        lock (gate)
        {
            if (!byOperation.TryGetValue(operationId, out var entry) || entry.OriginalCapture is not { } slot ||
                entry.OriginalPreparation is not null || !slot.OwnersSettled || !slot.ActualCallerProducerComplete || slot.KnownResult is null ||
                slot.Revision != revision || slot.ObservedRevision != revision || entry.Receipt is not null ||
                entry.Facts.Count != 0 || entry.Progress.Count != 0) return false;
            // Only private presentation capacity is retired. Actual immutable
            // SQL/native/full-marker history and original ID are never deleted.
            retainedFactSlots -= entry.ReservedFactSlots; byOperation.Remove(operationId); return true;
        }
    }

}

internal sealed record OriginalCaptureResultSnapshot(long OperationId, long Revision, string ExecutionId,
    RuleOriginalEncodedPreviewCapture Capture, RuleOriginalPreviewCaptureResult? KnownResult,
    Exception? FirstFailure, bool OwnersSettled, bool ResultObserved,
    bool PhysicalInvocationStarted, bool NotInvokedKnown, bool ActualCallerProducerComplete);
internal sealed record OriginalEffectResultSnapshot(long OperationId, long Revision, RuleOriginalApplyRequest Request,
    RuleOriginalEncodedRoster Roster, RuleOriginalApplyResult? KnownResult, Exception? FirstFailure, bool OwnersSettled, bool ResultObserved,
    bool PhysicalInvocationStarted, bool NotInvokedKnown, bool ActualCallerProducerComplete, bool ActualEndProducerJoined, bool EndAcknowledged,
    bool AllOwnerRetirementsAttempted, bool OwnerRetirementFailed);
