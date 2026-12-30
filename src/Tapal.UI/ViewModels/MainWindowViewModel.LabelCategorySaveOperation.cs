using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

// A save observation is a value snapshot. Acknowledged describes only the
// local-store write; a later refresh/actor failure cannot retract that fact.
internal sealed record LabelCategorySaveEffectObservation(
    long OperationId,
    long ObservationRevision,
    string AccountId,
    string AccountIncarnationId,
    string AccountName,
    string LabelId,
    string LabelName,
    string? Color,
    string? ProviderPath,
    LabelCategorySaveWriteObservation WriteObservation,
    OriginalAccountLabelSaveDisposition? StoreDisposition,
    bool ViewConfirmed,
    string? FailureType)
{
    internal bool EffectAcknowledged =>
        WriteObservation == LabelCategorySaveWriteObservation.Acknowledged;
}

internal enum LabelCategorySaveWriteObservation
{
    HeldBeforeWrite,
    Acknowledged,
    Unconfirmed
}

public sealed partial class MainWindowViewModel
{
    private readonly object labelCategorySaveOperationGate = new();
    private LabelCategorySaveOperationLease? activeLabelCategorySaveOperation;
    private ActorResultPublicationHandoff? labelCategorySaveResultHandoff;
    private Task? labelCategorySaveCloseTask;
    private bool labelCategorySaveAdmissionClosed;
    private long nextLabelCategorySaveOperationId;
    private long nextLabelCategorySaveObservationRevision;
    private LabelCategorySaveEffectObservation? labelCategorySaveEffectObservation;

    internal LabelCategorySaveEffectObservation? LastLabelCategorySaveEffectObservation =>
        Volatile.Read(ref labelCategorySaveEffectObservation);

    private sealed class LabelCategorySaveOperationLease(
        MainWindowViewModel viewModel,
        long id,
        long userIntentRevision,
        MailLabel label,
        string accountIncarnationId,
        string accountName,
        AccountNodeViewModel? selectedAccount,
        long selectedAccountSetterRevision,
        long selectedAccountSelectionIntentRevision,
        long viewGeneration, long loadGeneration) : IDisposable
    {
        private MainWindowViewModel? owner = viewModel;
        private readonly CancellationTokenSource cancellation = new();

        internal long Id { get; } = id;
        internal long UserIntentRevision { get; } = userIntentRevision;
        internal AccountNodeViewModel? SelectedAccount { get; } = selectedAccount;
        internal long SelectedAccountSetterRevision { get; } = selectedAccountSetterRevision;
        internal long SelectedAccountSelectionIntentRevision { get; } =
            selectedAccountSelectionIntentRevision;
        internal long ViewGeneration { get; } = viewGeneration;
        internal long LoadGeneration { get; } = loadGeneration;
        internal string AccountId { get; } = label.AccountId;
        internal string AccountIncarnationId { get; } = accountIncarnationId;
        internal string AccountName { get; } = accountName;
        internal string LabelId { get; } = label.Id;
        internal string LabelName { get; } = label.Name;
        internal string? Color { get; } = label.Color;
        internal string? ProviderPath { get; } = label.ProviderPath;
        internal TaskCompletionSource<bool> Settlement { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationToken Token => cancellation.Token;

        internal void Cancel()
        {
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            var previous = Interlocked.Exchange(ref owner, null);
            if (previous is null) return;
            lock (previous.labelCategorySaveOperationGate)
            {
                if (ReferenceEquals(previous.activeLabelCategorySaveOperation, this))
                    previous.activeLabelCategorySaveOperation = null;
                Settlement.TrySetResult(true);
            }
            cancellation.Dispose();
        }
    }

    // One active producer is the bound. A rejected concurrent Save receives no
    // operation identity, so it cannot supersede an acknowledged first Save.
    // The lease must cover the entire future async Save body, including its
    // submission of any completed result to the dedicated actor handoff.
    private LabelCategorySaveOperationLease? TryBeginLabelCategorySaveOperation(
        MailLabel label, string accountIncarnationId, string accountName)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(accountIncarnationId);
        ArgumentNullException.ThrowIfNull(accountName);
        lock (labelCategorySaveOperationGate)
        {
            if (labelCategorySaveAdmissionClosed || Volatile.Read(ref disposed))
                throw new ObjectDisposedException(nameof(MainWindowViewModel));
            if (statusPresentationActor is { IsCurrentActor: false })
                throw new StatusPresentationAffinityException();
            // One retained original outcome is the capacity bound. A later
            // Save cannot replace an acknowledged or uncertain effect until
            // an explicit user acknowledgment releases that review slot.
            if (activeLabelCategorySaveOperation is not null ||
                labelCategorySaveEffectObservation is not null ||
                labelCategorySaveOutcomeNotificationHeld) return null;
            var accountRevision = Volatile.Read(ref selectedAccountSetterRevision);
            var selectionIntent = Volatile.Read(ref selectedAccountSelectionIntentRevision);
            var selected = SelectedAccount;
            if (accountRevision != Volatile.Read(ref selectedAccountSetterRevision) ||
                selectionIntent != Volatile.Read(ref selectedAccountSelectionIntentRevision))
                return null;

            if (labelCategorySaveResultHandoff is null)
            {
                if (statusPresentationActor is { IsHeadless: false } live)
                    labelCategorySaveResultHandoff =
                        ActorResultPublicationHandoff.ForCurrentLiveActor(live);
                else if (statusPresentationActor is { IsHeadless: true })
                    labelCategorySaveResultHandoff = mcpHeadlessHost is { } host
                        ? ActorResultPublicationHandoff.ForHeadlessHost(host)
                        : throw new InvalidOperationException(
                            "A bound headless label save requires its result actor host.");
                // An unbound design instance has no publication actor to join.
            }

            var operation = new LabelCategorySaveOperationLease(
                this, checked(++nextLabelCategorySaveOperationId),
                Interlocked.Read(ref labelCategoryManagerUserIntentRevision), label,
                accountIncarnationId, accountName, selected, accountRevision,
                selectionIntent, mailViewGeneration,
                mailWorkspaceSession.LoadGeneration);
            activeLabelCategorySaveOperation = operation;
            return operation;
        }
    }

    // Called by the future Save only after the store call has returned or
    // thrown. Preserve the first acknowledged write against a later view
    // failure; the latest observation remains available after actor loss.
    private LabelCategorySaveEffectObservation? ObserveLabelCategorySaveEffect(
        LabelCategorySaveOperationLease operation,
        LabelCategorySaveWriteObservation writeObservation,
        OriginalAccountLabelSaveDisposition? storeDisposition,
        bool viewConfirmed,
        string? failureType = null)
    {
        if (viewConfirmed && writeObservation != LabelCategorySaveWriteObservation.Acknowledged)
            throw new ArgumentException("A view cannot confirm an unacknowledged save.");
        lock (labelCategorySaveOperationGate)
        {
            if (!ReferenceEquals(activeLabelCategorySaveOperation, operation)) return null;
            var previous = labelCategorySaveEffectObservation;
            if (previous?.OperationId == operation.Id &&
                previous.EffectAcknowledged &&
                writeObservation != LabelCategorySaveWriteObservation.Acknowledged)
                throw new InvalidOperationException("An acknowledged save cannot become unconfirmed.");
            if (previous?.OperationId == operation.Id &&
                previous.ViewConfirmed && !viewConfirmed)
                throw new InvalidOperationException("A confirmed view cannot become unconfirmed.");
            var observation = new LabelCategorySaveEffectObservation(
                operation.Id, checked(++nextLabelCategorySaveObservationRevision),
                operation.AccountId, operation.AccountIncarnationId,
                operation.AccountName, operation.LabelId,
                operation.LabelName, operation.Color, operation.ProviderPath,
                writeObservation, storeDisposition, viewConfirmed, failureType);
            Volatile.Write(ref labelCategorySaveEffectObservation, observation);
            return observation;
        }
    }

    private Task CloseLabelCategorySaveOwnership()
    {
        LabelCategorySaveOperationLease? active;
        Task closing;
        lock (labelCategorySaveOperationGate)
        {
            if (labelCategorySaveCloseTask is not null) return labelCategorySaveCloseTask;
            labelCategorySaveAdmissionClosed = true;
            active = activeLabelCategorySaveOperation;
            var producer = active?.Settlement.Task ?? Task.CompletedTask;
            var publication = labelCategorySaveResultHandoff?.Completion ?? Task.CompletedTask;
            var drafts = CloseLabelCategoryDraftOwnershipAsync();
            Task closeAttempt = Task.CompletedTask;
            try { publication = labelCategorySaveResultHandoff?.CloseAdmission() ?? publication; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                closeAttempt = Task.FromException(error);
            }
            closing = labelCategorySaveCloseTask =
                Task.WhenAll(producer, publication, drafts, closeAttempt);
        }
        // Cancellation callbacks may run arbitrary code. Do not issue them
        // while holding the source/admission gate; the real effect still joins.
        try { active?.Cancel(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            lock (labelCategorySaveOperationGate)
                closing = labelCategorySaveCloseTask =
                    Task.WhenAll(closing, Task.FromException(error));
        }
        return closing;
    }

    private Task CaptureFaultedLabelCategorySaveCloseJoin(Exception error)
    {
        lock (labelCategorySaveOperationGate)
        {
            labelCategorySaveAdmissionClosed = true;
            return Task.WhenAll(
                activeLabelCategorySaveOperation?.Settlement.Task ?? Task.CompletedTask,
                labelCategorySaveResultHandoff?.Completion ?? Task.CompletedTask,
                CloseLabelCategoryDraftOwnershipAsync(),
                Task.FromException(error));
        }
    }
}
