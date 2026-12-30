using Tapal.App.Services;

namespace Tapal.App.ViewModels;

// Retains typed committed-effect receipts and submits actor-owned Rules, Undo,
// and audit publications under the active Apply operation lease.
internal sealed record MailRulesApplyCommittedEffectReceipt(
    long OperationId, long ObservationRevision,
    int AcknowledgedActionCount, int SkippedActionCount,
    int HeldQueueActionCount, int HeldImportedRuleCount,
    bool NextActionOutcomeUnconfirmed, bool MailboxViewConfirmed);

public sealed partial class MainWindowViewModel
{
    private readonly object mailRulesApplyOperationGate = new();
    private readonly Dictionary<long, MailRulesApplyOperationLease> activeMailRulesApplyOperations = new();
    private ActorResultPublicationHandoff? mailRulesApplyResultHandoff;
    private Task? mailRulesApplyCloseTask;
    private bool mailRulesApplyAdmissionClosed;
    private long nextMailRulesApplyOperationId;
    private readonly MailRulesApplyResultLedger mailRulesApplyResultLedger = new();

    internal MailRulesApplyCommittedEffectReceipt? LastMailRulesApplyCommittedEffectReceipt =>
        mailRulesApplyResultLedger.ReadLatestReceipt();

    private bool HasActiveMailRulesApplyOperation()
    {
        lock (mailRulesApplyOperationGate) return activeMailRulesApplyOperations.Count > 0;
    }

    private MailRulesApplyResultSnapshot? ReadMailRulesApplyResult(long operationId) =>
        mailRulesApplyResultLedger.Read(operationId);

    private void RetainMailRulesApplyCommittedEffectReceipt(
        MailRulesApplyOperationLease operation,
        MailRulesApplyCommittedEffectReceipt receipt,
        IReadOnlyList<MailRulesApplyPublicationFact>? newPublicationFacts = null)
    {
        lock (mailRulesApplyOperationGate)
        {
            if (activeMailRulesApplyOperations.TryGetValue(operation.Id, out var active) &&
                ReferenceEquals(active, operation) && operation.Id == receipt.OperationId)
                mailRulesApplyResultLedger.Retain(receipt, newPublicationFacts);
        }
    }

    private sealed class MailRulesApplyOperationLease(
        MainWindowViewModel viewModel, long id) : IDisposable
    {
        private MainWindowViewModel? owner = viewModel;
        internal long Id { get; } = id;
        internal MailRulesApplyResultLedger.OriginalPreparationReservation? OriginalPreparation { get; set; }
        internal TaskCompletionSource<bool> Settlement { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose()
        {
            var previous = Interlocked.Exchange(ref owner, null);
            if (previous is null) return;
            lock (previous.mailRulesApplyOperationGate)
            {
                if (previous.activeMailRulesApplyOperations.TryGetValue(Id, out var active) &&
                    ReferenceEquals(active, this))
                    previous.activeMailRulesApplyOperations.Remove(Id);
                // Callback-free no-effect preparation storage retires before the
                // existing producer settlement. Ordinary Apply has no reservation.
                try { OriginalPreparation?.Dispose(); }
                finally { Settlement.TrySetResult(true); }
            }
        }
    }

    private MailRulesApplyOperationLease BeginMailRulesApplyOperation()
    {
        lock (mailRulesApplyOperationGate)
        {
            // Both callers have reserved the shared Rules gate before this
            // point. A rejected busy intent cannot acquire an Apply ID.
            if (mailRulesApplyAdmissionClosed || Volatile.Read(ref disposed))
                throw new ObjectDisposedException(nameof(MainWindowViewModel));
            if (statusPresentationActor is { IsCurrentActor: false })
                throw new StatusPresentationAffinityException();
            // Dedicated to Apply committed-effect and M1 hold publications.
            if (mailRulesApplyResultHandoff is null)
            {
                if (statusPresentationActor is { IsHeadless: false } live)
                    mailRulesApplyResultHandoff = ActorResultPublicationHandoff.ForCurrentLiveActor(live);
                else if (mcpHeadlessHost is not null)
                    mailRulesApplyResultHandoff = ActorResultPublicationHandoff.ForHeadlessHost(mcpHeadlessHost);
            }

            var operation = new MailRulesApplyOperationLease(
                this, checked(++nextMailRulesApplyOperationId));
            activeMailRulesApplyOperations.Add(operation.Id, operation);
            return operation;
        }
    }

    private Task CloseMailRulesApplyOwnership()
    {
        lock (mailRulesApplyOperationGate)
        {
            if (mailRulesApplyCloseTask is not null) return mailRulesApplyCloseTask;
            mailRulesApplyAdmissionClosed = true;
            var producer = Task.WhenAll(activeMailRulesApplyOperations.Values.Select(
                operation => operation.Settlement.Task));
            var publication = mailRulesApplyResultHandoff?.Completion ?? Task.CompletedTask;
            Task closeAttempt = Task.CompletedTask;
            try { publication = mailRulesApplyResultHandoff?.CloseAdmission() ?? publication; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                closeAttempt = Task.FromException(error);
            }
            return mailRulesApplyCloseTask = Task.WhenAll(producer, publication, closeAttempt);
        }
    }

    private Task CaptureFaultedMailRulesApplyCloseJoin(Exception error)
    {
        lock (mailRulesApplyOperationGate)
        {
            mailRulesApplyAdmissionClosed = true;
            return Task.WhenAll(
                Task.WhenAll(activeMailRulesApplyOperations.Values.Select(
                    operation => operation.Settlement.Task)),
                mailRulesApplyResultHandoff?.Completion ?? Task.CompletedTask,
                Task.FromException(error));
        }
    }
}
