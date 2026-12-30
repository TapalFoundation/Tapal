using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly ComposerTemplateMetadataUnfinishedWorkService? composerTemplateMetadataUnfinishedWorkService;
    private readonly List<FormRecoverySession<ComposerTemplateMetadataUnfinishedInput>> composerTemplateMetadataRetiredSessions = new();
    private readonly List<OriginalComposerTemplateMetadataRecoveryOperation> composerTemplateMetadataRecoveryOperations = new();
    private readonly List<Task> composerTemplateMetadataRecoveryObservers = new();
    private Task? composerTemplateMetadataFullRecoveryTask;
    private FormRecoverySession<ComposerTemplateMetadataUnfinishedInput>.Reservation<DocumentReadOutcome<FormRecoveryPayload<ComposerTemplateMetadataUnfinishedInput>>>? composerTemplateMetadataReadFrame;
    private IObservedDocumentState<FormRecoveryPayload<ComposerTemplateMetadataUnfinishedInput>>? composerTemplateMetadataBoundCheckpoint;
    private string composerTemplateMetadataRecoveryStatusKey = "";
    private ComposerTemplateMetadataOrdinaryCloseCapture? composerTemplateMetadataOrdinaryCloseCapture;

    private sealed class OriginalComposerTemplateMetadataRecoveryOperation(object frame, object operation)
    {
        internal readonly object Frame = frame, Operation = operation;
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement Settlement = new();
        internal Task? ActualFullTask;
        internal Exception? FirstFailure, ReportingFailure;
    }

    private sealed record ComposerTemplateMetadataOrdinaryCloseCapture(
        FormRecoverySnapshot<ComposerTemplateMetadataUnfinishedInput>? Snapshot, long Context,
        long SelectionIntent, long NameIntent, long SelectionAssignment, long NameAssignment);

    private bool CanPresentComposerTemplateMetadataRecovery => IsComposerTemplateMetadataActor &&
        !composerTemplateMetadataRecoveryClosed && statusPresentationActor?.IsHeadless != true;

    private bool HasPendingComposerTemplateMetadataEffectOwners => composerTemplateMetadataRawIngressDepth != 0 ||
        composerTemplateMetadataBookkeepingFailure is not null || composerTemplateMetadataFirstUnarchivedFact is not null ||
        composerTemplateMetadataOriginalActions.Any(action => action.HasUnsettledEffectOwner || action.BookkeepingFailure is not null) ||
        composerTemplateMetadataRecoveryOperations.Any(owner => owner.ActualFullTask is { IsCompleted: false } ||
            owner.Settlement.ActualWriter is not null && !owner.Settlement.ManagedWriterRetirementConfirmed || owner.ReportingFailure is not null);

    private bool HasPendingComposerTemplateMetadataCloseOwners => HasPendingComposerTemplateMetadataEffectOwners ||
        composerTemplateMetadataOriginalActions.Any(action => action.HasUnsettledOriginalOwner) ||
        composerTemplateMetadataFullRecoveryTask is { IsCompleted: false } ||
        composerTemplateMetadataRecoveryObservers.Any(task => !task.IsCompleted);

    public bool IsComposerTemplateMetadataRecoveryConfigured =>
        composerTemplateMetadataUnfinishedWorkService?.IsConfiguredForCurrentProfile == true;
    private bool HasHeldComposerTemplateMetadataRecoveryWork => composerTemplateSourceNeedsReview ||
        composerTemplateMetadataImportedBookkeepingHeld || composerTemplateMetadataBookkeepingFailure is not null ||
        composerTemplateMetadataFirstUnarchivedFact is not null || composerTemplateMetadataHistoricalRetainedRawIngress.Count != 0 ||
        composerTemplateMetadataHistoricalRawIngress.Any(ingress => !ingress.ReturnObserved || ingress.FailedUnknown) ||
        composerTemplateMetadataHistoricalActions.Any(action => !ComposerTemplateMetadataUnfinishedWorkContract.HistoricalActionMayBeDiscarded(action)) ||
        composerTemplateMetadataOriginalFacts.OfType<ComposerTemplateMetadataOriginalRawIngress>().Any(original =>
            original.OriginalCallbackFailure is not null || original.Current.FailedUnknown ||
            !original.OriginalIngressActive && !original.Current.ReturnObserved) ||
        composerTemplateMetadataOriginalActions.Any(action => action.OriginalCoreFailure is not null || action.OriginalLowerFailure is not null ||
            action.FullFailure is not null || action.CallbackFailure is not null || action.BookkeepingFailure is not null ||
            action.FirstUnarchivedFailure is not null || action.ActualFullTask is { IsCompleted: true } &&
            action.OriginalSettlement.ActualWriter is not null && !action.OriginalSettlement.ManagedWriterRetirementConfirmed) ||
        composerTemplateMetadataRecoveryOperations.Any(owner => owner.FirstFailure is not null || owner.ReportingFailure is not null ||
            owner.ActualFullTask is { IsCompleted: true } && owner.Settlement.ActualWriter is not null &&
            !owner.Settlement.ManagedWriterRetirementConfirmed);
    public bool HasComposerTemplateMetadataRecoveryWork => composerTemplateMetadataRawDirty ||
        composerTemplateMetadataRecoveryBusy || composerTemplateMetadataRawIngressDepth != 0 ||
        composerTemplateMetadataResumedSelection is not null || composerTemplateMetadataBoundCheckpoint is not null ||
        composerTemplateMetadataReadFrame?.ActualKnownOutcome?.Observation?.Record.State == VersionedDocumentState.Active ||
        composerTemplateMetadataOriginalFacts.OfType<ComposerTemplateMetadataOriginalRawIngress>().Any(original => original.OriginalIngressActive) ||
        composerTemplateMetadataOriginalActions.Any(action => action.OriginalSubmission is not null && !action.FullReturnObserved) ||
        HasHeldComposerTemplateMetadataRecoveryWork;
    public string ComposerTemplateMetadataRecoveryStatus => TemplateMetadataRecoveryText(
        composerTemplateMetadataRecoveryStatusKey.Length != 0 ? composerTemplateMetadataRecoveryStatusKey :
        IsComposerTemplateMetadataRecoveryConfigured && !HasHeldComposerTemplateMetadataRecoveryWork ? "ready" : "held");
    public string ComposerTemplateMetadataCheckLabel => ShellLocalization["settings.unfinished-work.action.check"].Text;
    public string ComposerTemplateMetadataKeepLabel => ShellLocalization["settings.unfinished-work.action.keep"].Text;
    public string ComposerTemplateMetadataResumeLabel => ShellLocalization["settings.unfinished-work.action.resume"].Text;
    public string ComposerTemplateMetadataDiscardLabel => ShellLocalization["settings.unfinished-work.action.discard"].Text;
    public string ComposerTemplateMetadataRecoveryHelpText => TemplateMetadataRecoveryText("help");
    private string TemplateMetadataRecoveryText(string key) => ShellLocalization["settings.template-metadata-recovery." + key].Text;
    private string ComposerTemplateMetadataRecoveredSelectionLabel => composerTemplateMetadataResumedSelection?.Row is { } row
        ? ShellLocalization.Format("settings.template-metadata-recovery.selection-review", [row.Name]).Text
        : TemplateMetadataRecoveryText("selection-empty");

    private bool CanCheckComposerTemplateMetadataDraft => CanPresentComposerTemplateMetadataRecovery &&
        !composerTemplateMetadataRecoveryBusy && !HasPendingComposerTemplateMetadataEffectOwners &&
        composerTemplateMetadataFullRecoveryTask is not { IsCompleted: false } && IsComposerTemplateMetadataRecoveryConfigured;
    private bool CanKeepComposerTemplateMetadataDraft => CanCheckComposerTemplateMetadataDraft && composerTemplateMetadataRawDirty;
    private bool CanResumeComposerTemplateMetadataDraft => CanCheckComposerTemplateMetadataDraft && !composerTemplateMetadataRawDirty &&
        composerTemplateMetadataOriginalActions.All(action => action.OriginalSubmission is null ||
            !ReferenceEquals(action.OriginalSession, composerTemplateMetadataRecovery));
    private bool CanDiscardComposerTemplateMetadataDraft => CanKeepComposerTemplateMetadataDraft &&
        !composerTemplateMetadataImportedBookkeepingHeld &&
        composerTemplateMetadataHistoricalRetainedRawIngress.Count == 0 &&
        composerTemplateMetadataOriginalFacts.OfType<ComposerTemplateMetadataOriginalRawIngress>().All(original =>
            !original.OriginalIngressActive && original.OriginalCallbackFailure is null && !original.Current.FailedUnknown) &&
        composerTemplateMetadataHistoricalRawIngress.All(ingress => ingress.ReturnObserved && !ingress.FailedUnknown) &&
        composerTemplateMetadataRawRequests.Values.All(ingress => !ingress.OriginalIngressActive &&
            ingress.Current.ReturnObserved && !ingress.Current.FailedUnknown && ingress.OriginalCallbackFailure is null) &&
        composerTemplateMetadataHistoricalActions.All(ComposerTemplateMetadataUnfinishedWorkContract.HistoricalActionMayBeDiscarded) &&
        composerTemplateMetadataOriginalActions.Skip(composerTemplateMetadataIncludedLiveActionsStart)
            .All(action => ComposerTemplateMetadataUnfinishedWorkContract.HistoricalActionMayBeDiscarded(action.Describe()));

    private Task StartComposerTemplateMetadataRecovery(
        Func<FormRecoverySession<ComposerTemplateMetadataUnfinishedInput>, Func<bool>, Task> body)
    {
        if (!CanCheckComposerTemplateMetadataDraft) return Task.CompletedTask;
        if (composerTemplateMetadataRecovery is null) AcceptComposerTemplateMetadataInput();
        var session = composerTemplateMetadataRecovery!;
        var snapshot = session.Current;
        var context = composerTemplateMetadataContext;
        var actor = statusPresentationActor;
        var selection = Volatile.Read(ref composerTemplateSelectionIntentRevision);
        var name = Volatile.Read(ref composerTemplateNameIntentRevision);
        var selectionAssignment = Volatile.Read(ref composerTemplateSelectionAssignmentRevision);
        var nameAssignment = Volatile.Read(ref composerTemplateNameAssignmentRevision);
        composerTemplateMetadataRecoveryBusy = true;
        composerTemplateMetadataOrdinaryCloseCapture = null;
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunAsync();
        composerTemplateMetadataFullRecoveryTask = actual;
        try
        {
            RetainComposerTemplateMetadataFact(actual);
            var observer = ObserveRecoveryCompletionAsync(actual);
            composerTemplateMetadataRecoveryObservers.Add(observer);
            RetainComposerTemplateMetadataFact(observer);
            _ = NotifyComposerTemplateMetadataRecovery(); // Only after encompassing Task custody.
        }
        catch (Exception error)
        {
            composerTemplateMetadataBookkeepingFailure ??= error;
            start.TrySetException(error);
            throw;
        }
        start.TrySetResult(true);
        return actual;

        async Task RunAsync()
        {
            try
            {
                await start.Task;
                var ui = InvokeBackgroundOwnedUiTaskAsync(async () =>
                {
                    bool Current() => CanPresentComposerTemplateMetadataRecovery && composerTemplateMetadataRawIngressDepth == 0 &&
                        composerTemplateMetadataBookkeepingFailure is null && context == composerTemplateMetadataContext &&
                        ReferenceEquals(actor, statusPresentationActor) && selection == Volatile.Read(ref composerTemplateSelectionIntentRevision) &&
                        name == Volatile.Read(ref composerTemplateNameIntentRevision) &&
                        selectionAssignment == Volatile.Read(ref composerTemplateSelectionAssignmentRevision) &&
                        nameAssignment == Volatile.Read(ref composerTemplateNameAssignmentRevision) &&
                        ReferenceEquals(session, composerTemplateMetadataRecovery) && ReferenceEquals(snapshot, session.Current);
                    if (Current()) await body(session, Current);
                });
                await AwaitRetainedComposerTemplateMetadataTaskAsync(ui);
            }
            catch (Exception error) { composerTemplateMetadataBookkeepingFailure ??= error; throw; }
            finally { composerTemplateMetadataRecoveryBusy = false; composerTemplateMetadataOrdinaryCloseCapture = null; }
        }
    }

    private async Task ObserveRecoveryCompletionAsync(Task actual)
    {
        try { await actual; }
        catch (Exception failure) { RetainComposerTemplateMetadataFact(failure); }
        if (statusPresentationActor is { IsHeadless: true }) return;
        try
        {
            var ui = InvokeBackgroundOwnedUiTaskAsync(() =>
            {
                if (CanPresentComposerTemplateMetadataRecovery) _ = NotifyComposerTemplateMetadataRecovery();
                return Task.CompletedTask;
            });
            await AwaitRetainedComposerTemplateMetadataTaskAsync(ui);
        }
        catch (Exception reporting)
        { composerTemplateMetadataBookkeepingFailure ??= reporting; RetainComposerTemplateMetadataFact(reporting); throw; }
    }

    private async Task<FormRecoverySession<ComposerTemplateMetadataUnfinishedInput>.Completion<TResult>>
        RunComposerTemplateMetadataRecoveryOperation<TResult>(FormRecoverySession<ComposerTemplateMetadataUnfinishedInput> session,
        FormRecoverySession<ComposerTemplateMetadataUnfinishedInput>.Reservation<TResult> frame) where TResult : class
    {
        RetainComposerTemplateMetadataFact(frame);
        if (frame.OriginalOperation is not { } operation) return session.Inspect(frame);
        var original = new OriginalComposerTemplateMetadataRecoveryOperation(frame, operation);
        RetainComposerTemplateMetadataFact(original);
        composerTemplateMetadataRecoveryOperations.Add(original);
        try
        {
            var actual = ProfileDocumentMutationOwnership.RunConditionalDocumentOperationAsync(
                composerTemplateMetadataUnfinishedWorkService, operation, original.Settlement);
            original.ActualFullTask = actual;
            await AwaitRetainedComposerTemplateMetadataTaskAsync(actual,
                error => original.FirstFailure ??= error);
            if (original.Settlement.ActualOriginalOperationTask is not Task<TResult> actualStart)
                throw new InvalidOperationException("The original template metadata Start Task is missing.");
            session.RetainStartTask(frame, actualStart);
            if (!original.Settlement.ManagedWriterRetirementConfirmed)
                throw new InvalidOperationException("The original template metadata managed retirement remains unconfirmed.");
            return session.Inspect(frame);
        }
        catch (Exception error)
        {
            original.FirstFailure ??= error;
            try
            {
                if (original.Settlement.ActualOriginalOperationTask is Task<TResult> actualStart) session.RetainStartTask(frame, actualStart);
                session.RecordReservationFailure(frame, original, error);
            }
            catch (Exception reporting) { original.ReportingFailure ??= reporting; composerTemplateMetadataBookkeepingFailure ??= reporting; }
            throw;
        }
    }

    private async Task<bool> ReadComposerTemplateMetadataCheckpoint(
        FormRecoverySession<ComposerTemplateMetadataUnfinishedInput> session, Func<bool> current)
    {
        composerTemplateMetadataReadFrame = session.ReserveRead();
        RetainComposerTemplateMetadataFact(composerTemplateMetadataReadFrame);
        var result = await RunComposerTemplateMetadataRecoveryOperation(session, composerTemplateMetadataReadFrame);
        return current() && result.Disposition == FormRecoveryCompletion.CurrentObservation;
    }

    private bool MatchesComposerTemplateMetadataBoundCheckpoint(
        IObservedDocumentState<FormRecoveryPayload<ComposerTemplateMetadataUnfinishedInput>>? observed) =>
        observed is not null && composerTemplateMetadataBoundCheckpoint is { } bound &&
        ReferenceEquals(observed.OriginalIssuer, bound.OriginalIssuer) && ReferenceEquals(observed.OriginalGeneration, bound.OriginalGeneration) &&
        observed.Record.State == bound.Record.State && observed.Record.RecordIdentity == bound.Record.RecordIdentity &&
        observed.Record.Revision == bound.Record.Revision && observed.Record.ImmutablePayload is { } payload &&
        bound.Record.ImmutablePayload is { } original && ComposerTemplateMetadataUnfinishedWorkDocumentCodec.EquivalentPayload(payload, original);

    private async Task KeepComposerTemplateMetadataCheckpoint(
        FormRecoverySession<ComposerTemplateMetadataUnfinishedInput> session, Func<bool> current)
    {
        if (!await ReadComposerTemplateMetadataCheckpoint(session, current) || !current()) return;
        var observed = composerTemplateMetadataReadFrame?.ActualKnownOutcome?.Observation;
        if (composerTemplateMetadataBoundCheckpoint is not null && !MatchesComposerTemplateMetadataBoundCheckpoint(observed) ||
            composerTemplateMetadataBoundCheckpoint is null && observed?.Record.State == VersionedDocumentState.Active) return;
        var identity = composerTemplateMetadataBoundCheckpoint?.Record.RecordIdentity ?? Guid.NewGuid().ToString("N");
        var frame = session.ReserveKeep(identity);
        RetainComposerTemplateMetadataFact(frame);
        var result = await RunComposerTemplateMetadataRecoveryOperation(session, frame);
        if (!current() || result.Disposition != FormRecoveryCompletion.CurrentCheckpoint || !session.HasCurrentCheckpoint) return;
        composerTemplateMetadataBoundCheckpoint = frame.ActualKnownOutcome?.PublishedAndVerified;
        composerTemplateMetadataRecoveryStatusKey = "kept";
    }

    [RelayCommand(CanExecute = nameof(CanCheckComposerTemplateMetadataDraft))]
    private Task CheckComposerTemplateMetadataDraftAsync() => !CanCheckComposerTemplateMetadataDraft ? Task.CompletedTask :
        StartComposerTemplateMetadataRecovery(async (session, current) =>
        {
            if (!await ReadComposerTemplateMetadataCheckpoint(session, current) || !current()) return;
            composerTemplateMetadataRecoveryStatusKey = composerTemplateMetadataReadFrame?.ActualKnownOutcome?.Observation?.Record.State ==
                VersionedDocumentState.Active ? "found" : "empty";
        });

    [RelayCommand(CanExecute = nameof(CanKeepComposerTemplateMetadataDraft))]
    private Task KeepComposerTemplateMetadataDraftAsync() => !CanKeepComposerTemplateMetadataDraft ? Task.CompletedTask :
        StartComposerTemplateMetadataRecovery(KeepComposerTemplateMetadataCheckpoint);

    [RelayCommand(CanExecute = nameof(CanResumeComposerTemplateMetadataDraft))]
    private Task ResumeComposerTemplateMetadataDraftAsync() => !CanResumeComposerTemplateMetadataDraft ? Task.CompletedTask :
        StartComposerTemplateMetadataRecovery(async (session, current) =>
        {
            if (!await ReadComposerTemplateMetadataCheckpoint(session, current) || !current() ||
                composerTemplateMetadataReadFrame?.ActualKnownOutcome?.Observation is not { } observed ||
                observed.Record is not { State: VersionedDocumentState.Active, ImmutablePayload: { } payload }) return;
            var copied = ComposerTemplateMetadataUnfinishedWorkContract.Capture(payload);
            RetainComposerTemplateMetadataFact(copied); // Entire original imported payload before local projection.
            var input = copied.ImmutableRawInput;
            var actionLabel = Math.Max(composerTemplateMetadataActionOrdinal,
                input.Actions.Select(action => action.HistoricalOrdinal).DefaultIfEmpty(0).Max());
            var rawLabel = Math.Max(composerTemplateMetadataIngressOrdinal,
                input.RawIngress.Concat(input.RetainedRawIngress).Select(ingress => ingress.HistoricalOrdinal).DefaultIfEmpty(0).Max());
            _ = checked(actionLabel + 1); _ = checked(rawLabel + 1);
            var projection = PrepareComposerTemplateMetadataRawProjection(input.Raw, allowOriginalBaselineRow: false);
            if (!current() || !session.Resume(composerTemplateMetadataReadFrame)) return;
            composerTemplateMetadataHistoricalActions = input.Actions;
            composerTemplateMetadataIncludedLiveActionsStart = composerTemplateMetadataOriginalActions.Count;
            composerTemplateMetadataHistoricalRawIngress = input.RawIngress;
            composerTemplateMetadataHistoricalRetainedRawIngress = input.RetainedRawIngress;
            composerTemplateMetadataRawRequests.Clear();
            composerTemplateMetadataActionOrdinal = actionLabel;
            composerTemplateMetadataIngressOrdinal = rawLabel;
            composerTemplateMetadataOriginalRaw = input.OriginalRaw;
            composerTemplateMetadataOriginalSelectedSource = null; // Imported descriptors never recreate a trusted row.
            composerTemplateMetadataOriginalCatalog = input.OriginalCatalog;
            composerTemplateMetadataLatestCatalog = input.LatestCatalog;
            composerTemplateMetadataImportedBookkeepingHeld = input.BookkeepingHeld;
            composerTemplateMetadataBoundCheckpoint = observed;
            composerTemplateMetadataRawDirty = true;
            composerTemplateMetadataRecoveryStatusKey = input.BookkeepingHeld || input.RetainedRawIngress.Count != 0 ||
                input.RawIngress.Any(ingress => !ingress.ReturnObserved || ingress.FailedUnknown) ||
                input.Actions.Any(action => !ComposerTemplateMetadataUnfinishedWorkContract.HistoricalActionMayBeDiscarded(action))
                ? "history-held" : "resumed";
            _ = ApplyComposerTemplateMetadataRawProjection(projection);
        });

    [RelayCommand(CanExecute = nameof(CanDiscardComposerTemplateMetadataDraft))]
    private Task DiscardComposerTemplateMetadataDraftAsync() => !CanDiscardComposerTemplateMetadataDraft ? Task.CompletedTask :
        StartComposerTemplateMetadataRecovery(async (session, current) =>
        {
            if (!await ReadComposerTemplateMetadataCheckpoint(session, current) || !current()) return;
            var observed = composerTemplateMetadataReadFrame?.ActualKnownOutcome?.Observation;
            if (composerTemplateMetadataBoundCheckpoint is null && observed?.Record.State == VersionedDocumentState.Active ||
                composerTemplateMetadataBoundCheckpoint is not null && !MatchesComposerTemplateMetadataBoundCheckpoint(observed)) return;
            var baseline = composerTemplateMetadataOriginalRaw ?? CaptureComposerTemplateMetadataRaw();
            var projection = PrepareComposerTemplateMetadataRawProjection(baseline, allowOriginalBaselineRow: true);
            if (composerTemplateMetadataBoundCheckpoint is not null)
            {
                var frame = session.ReserveDiscard();
                RetainComposerTemplateMetadataFact(frame);
                var result = await RunComposerTemplateMetadataRecoveryOperation(session, frame);
                if (!current() || result.Disposition != FormRecoveryCompletion.CurrentRetirement) return;
            }
            if (!current()) return;
            // Explicit metadata discard restores the captured metadata baseline;
            // it reads/writes no template and rolls back no prior domain action.
            composerTemplateMetadataBoundCheckpoint = null;
            composerTemplateMetadataReadFrame = null; // The retired observation remains in original custody; it is no longer the current UI pointer.
            composerTemplateMetadataHistoricalActions = Array.Empty<ComposerTemplateMetadataActionObservation>();
            composerTemplateMetadataIncludedLiveActionsStart = composerTemplateMetadataOriginalActions.Count;
            composerTemplateMetadataHistoricalRawIngress = Array.Empty<ComposerTemplateMetadataRawIngress>();
            composerTemplateMetadataHistoricalRetainedRawIngress = Array.Empty<ComposerTemplateMetadataRawIngress>();
            composerTemplateMetadataRawRequests.Clear();
            composerTemplateMetadataImportedBookkeepingHeld = false;
            composerTemplateMetadataRawDirty = false;
            composerTemplateMetadataOriginalRaw = baseline;
            if (composerTemplateMetadataRecovery is { } previous)
            {
                RetainComposerTemplateMetadataFact(previous);
                composerTemplateMetadataRetiredSessions.Add(previous);
                previous.CloseInput();
            }
            composerTemplateMetadataRecovery = null;
            composerTemplateMetadataRecoveryStatusKey = "discarded";
            _ = ApplyComposerTemplateMetadataRawProjection(projection);
        });

    private sealed record ComposerTemplateMetadataRawProjection(
        string? Name, ComposerTemplateViewModel? LiveOriginalRow, ComposerTemplateMetadataSelection? DescribedSelection,
        long SelectionIntent, long NameIntent, long SelectionAssignment, long NameAssignment, long Context);

    private ComposerTemplateMetadataRawProjection PrepareComposerTemplateMetadataRawProjection(
        ComposerTemplateMetadataRaw raw, bool allowOriginalBaselineRow)
    {
        var live = allowOriginalBaselineRow && composerTemplateMetadataOriginalSelectedSource is { } original &&
            IsCurrentComposerTemplateRow(original) && DescribeOriginalTemplateMetadataSelection(original).Row == raw.Selection.Row ? original : null;
        return new(raw.Name, live, live is not null || raw.Selection.Row is null ? null :
            raw.Selection with { Kind = ComposerTemplateMetadataSourceKind.DetachedForReview },
            checked(Volatile.Read(ref composerTemplateSelectionIntentRevision) + 1),
            checked(Volatile.Read(ref composerTemplateNameIntentRevision) + 1),
            checked(Volatile.Read(ref composerTemplateSelectionAssignmentRevision) + 1),
            checked(Volatile.Read(ref composerTemplateNameAssignmentRevision) + 1), checked(composerTemplateMetadataContext + 1));
    }

    private bool ApplyComposerTemplateMetadataRawProjection(ComposerTemplateMetadataRawProjection projection)
    {
        if (!CanPresentComposerTemplateMetadataRecovery || composerTemplateMetadataRawIngressDepth != 0) return false;
        // All backed metadata commits precede observer calls. No List/Save/Delete,
        // Insert, Composer field, content revision or attachment is changed here.
        composerTemplateName = projection.Name!;
        selectedComposerTemplate = projection.LiveOriginalRow;
        composerTemplateMetadataResumedSelection = projection.DescribedSelection;
        Interlocked.Exchange(ref composerTemplateSelectionIntentRevision, projection.SelectionIntent);
        Interlocked.Exchange(ref composerTemplateNameIntentRevision, projection.NameIntent);
        Interlocked.Exchange(ref composerTemplateSelectionAssignmentRevision, projection.SelectionAssignment);
        Interlocked.Exchange(ref composerTemplateNameAssignmentRevision, projection.NameAssignment);
        composerTemplateMetadataContext = projection.Context;
        composerTemplateMetadataOrdinaryCloseCapture = null;
        AcceptComposerTemplateMetadataInput();
        var snapshot = composerTemplateMetadataRecovery!.Current;
        bool Current() => CanPresentComposerTemplateMetadataRecovery && projection.Context == composerTemplateMetadataContext &&
            projection.SelectionIntent == Volatile.Read(ref composerTemplateSelectionIntentRevision) &&
            projection.NameIntent == Volatile.Read(ref composerTemplateNameIntentRevision) && ReferenceEquals(snapshot, composerTemplateMetadataRecovery.Current);
        foreach (var name in new[] { nameof(ComposerTemplateName), nameof(SelectedComposerTemplate), nameof(ComposerTemplatePickerLabel) })
        {
            if (!Current()) return false;
            OnPropertyChanged(name);
        }
        return Current() && NotifyComposerTemplateMetadataRecovery(Current);
    }

    internal async Task<bool> PrepareComposerTemplateMetadataOrdinaryDesktopCloseAsync()
    {
        composerTemplateMetadataOrdinaryCloseCapture = null;
        if (!CanPresentComposerTemplateMetadataRecovery || HasPendingComposerTemplateMetadataCloseOwners || composerTemplateMetadataRecoveryBusy) return false;
        if (composerTemplateMetadataRawDirty && composerTemplateMetadataRecovery?.HasCurrentCheckpoint != true)
        {
            if (!CanKeepComposerTemplateMetadataDraft) return false;
            await StartComposerTemplateMetadataRecovery(KeepComposerTemplateMetadataCheckpoint);
            var observers = composerTemplateMetadataRecoveryObservers.Where(task => !task.IsCompleted).ToArray();
            if (observers.Length != 0) await Task.WhenAll(observers);
        }
        if (!CanPresentComposerTemplateMetadataRecovery || HasPendingComposerTemplateMetadataCloseOwners || composerTemplateMetadataRecoveryBusy ||
            composerTemplateMetadataRawDirty && composerTemplateMetadataRecovery?.HasCurrentCheckpoint != true) return false;
        composerTemplateMetadataOrdinaryCloseCapture = new(composerTemplateMetadataRecovery?.Current, composerTemplateMetadataContext,
            Volatile.Read(ref composerTemplateSelectionIntentRevision), Volatile.Read(ref composerTemplateNameIntentRevision),
            Volatile.Read(ref composerTemplateSelectionAssignmentRevision), Volatile.Read(ref composerTemplateNameAssignmentRevision));
        return true;
    }

    internal bool TryConsumeComposerTemplateMetadataOrdinaryDesktopClose() =>
        composerTemplateMetadataOrdinaryCloseCapture is { } original && CanPresentComposerTemplateMetadataRecovery &&
        !HasPendingComposerTemplateMetadataCloseOwners && !composerTemplateMetadataRecoveryBusy &&
        ReferenceEquals(original.Snapshot, composerTemplateMetadataRecovery?.Current) && original.Context == composerTemplateMetadataContext &&
        original.SelectionIntent == Volatile.Read(ref composerTemplateSelectionIntentRevision) && original.NameIntent == Volatile.Read(ref composerTemplateNameIntentRevision) &&
        original.SelectionAssignment == Volatile.Read(ref composerTemplateSelectionAssignmentRevision) &&
        original.NameAssignment == Volatile.Read(ref composerTemplateNameAssignmentRevision) &&
        (!composerTemplateMetadataRawDirty || composerTemplateMetadataRecovery?.HasCurrentCheckpoint == true);
    internal void ReleaseComposerTemplateMetadataOrdinaryDesktopClose() => composerTemplateMetadataOrdinaryCloseCapture = null;

    private Task CloseComposerTemplateMetadataRecoveryOwnership()
    {
        composerTemplateMetadataRecoveryClosed = true;
        composerTemplateMetadataRecovery?.CloseInput();
        foreach (var session in composerTemplateMetadataRetiredSessions) session.CloseInput();
        var suppressedHandledPrivateTasks = new HashSet<Task>(ReferenceEqualityComparer.Instance);
        foreach (var original in composerTemplateMetadataOriginalActions)
        {
            if (original.ActualFullTask is { IsCompletedSuccessfully: true } &&
                (original.OriginalLowerFailure ?? original.OriginalCoreFailure) is { } handled &&
                IsPrivateDocumentFailure(handled))
            {
                foreach (var candidate in new Task?[]
                    { original.ActualLowerTask, original.ActualCoreTask,
                      original.OriginalSettlement.ActualOriginalOperationTask,
                      original.OriginalSettlement.ActualActivationTask,
                      original.OriginalSettlement.ActualProducerTask,
                      original.OriginalSettlement.ActualDrainTask })
                {
                    if (candidate is { IsFaulted: true })
                        suppressedHandledPrivateTasks.Add(candidate);
                }
            }
        }
        var actual = composerTemplateMetadataOriginalActions.SelectMany(original => new Task?[]
            { original.ActualFullTask, original.ActualLowerTask,
              original.ActualCoreTask, original.ActualHostBodyTask,
              original.ActualProductActionTask, original.ActualUiInvocationTask, original.ActualFinalUiTask, original.ActualCompletionObserver,
              original.OriginalSettlement.ActualActivationTask,
              original.OriginalSettlement.ActualProducerTask,
              original.OriginalSettlement.ActualDrainTask,
              original.OriginalSettlement.ActualWriter?.Settlement })
            .Concat(composerTemplateMetadataRecoveryOperations.SelectMany(original => new Task?[]
            { original.ActualFullTask, original.Settlement.ActualOriginalOperationTask, original.Settlement.ActualActivationTask,
              original.Settlement.ActualProducerTask, original.Settlement.ActualDrainTask, original.Settlement.ActualWriter?.Settlement }))
            .Concat(composerTemplateMetadataRecoveryObservers)
            .Concat(composerTemplateMetadataOriginalFacts.OfType<Task>())
            .Concat(new Task?[] { composerTemplateMetadataFullRecoveryTask, composerTemplateMetadataFirstUnarchivedFact as Task })
            .Where(task => task is not null).Select(task => task!)
            .Where(task => !suppressedHandledPrivateTasks.Contains(task)).Distinct().ToArray();
        // Encompassing originals already own the one actual Dispose ValueTask;
        // do not consume it twice or synthesize another disposal/native owner.
        return Task.WhenAll(actual);
    }

    private bool NotifyComposerTemplateMetadataRecovery(Func<bool>? continuation = null)
    {
        var context = composerTemplateMetadataContext; var language = LocalizationCaptionRevision;
        bool Current() => continuation?.Invoke() != false && CanPresentComposerTemplateMetadataRecovery &&
            context == composerTemplateMetadataContext && language == LocalizationCaptionRevision;
        foreach (var name in new[] { nameof(IsComposerTemplateMetadataRecoveryConfigured), nameof(HasComposerTemplateMetadataRecoveryWork),
            nameof(ComposerTemplateMetadataRecoveryStatus),
            nameof(ComposerTemplateMetadataCheckLabel), nameof(ComposerTemplateMetadataKeepLabel), nameof(ComposerTemplateMetadataResumeLabel),
            nameof(ComposerTemplateMetadataDiscardLabel), nameof(ComposerTemplateMetadataRecoveryHelpText), nameof(ComposerTemplatePickerLabel) })
        {
            if (!Current()) return false;
            OnPropertyChanged(name);
        }
        foreach (var command in new[] { CheckComposerTemplateMetadataDraftCommand, KeepComposerTemplateMetadataDraftCommand,
            ResumeComposerTemplateMetadataDraftCommand, DiscardComposerTemplateMetadataDraftCommand })
        {
            if (!Current()) return false;
            command.NotifyCanExecuteChanged();
        }
        return Current() && NotifyComposerTemplateMetadataCommands(Current);
    }
}
