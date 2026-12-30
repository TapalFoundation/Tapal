using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

// App-specific original template actions. The shared FormRecoverySession owns
// memory correspondence; original service/participant/Composer own effects.
public sealed partial class MainWindowViewModel
{
    private bool CanEnterComposerTemplateMetadataChild(ComposerTemplateMetadataOriginalAction parent) =>
        IsComposerTemplateMetadataActor && !composerTemplateMetadataRecoveryClosed &&
        !composerTemplateMetadataRecoveryBusy && composerTemplateMetadataRawIngressDepth == 0 &&
        composerTemplateMetadataBookkeepingFailure is null &&
        composerTemplateMetadataOriginalActions.Contains(parent) && parent.BodyEntered &&
        parent.Kind is ComposerTemplateMetadataActionKind.Save or ComposerTemplateMetadataActionKind.Delete &&
        parent.ActualFullTask is { IsCompleted: false } &&
        ReferenceEquals(parent.OriginalPresentationActor, statusPresentationActor) &&
        composerTemplateMetadataOriginalActions.All(action => ReferenceEquals(action, parent) || !action.HasUnsettledEffectOwner);

    private Task<T> TrackComposerTemplateMetadataOriginalAction<T>(ComposerTemplateMetadataActionKind kind,
        ComposerTemplateMetadataInput input, Func<ComposerTemplateMetadataOriginalAction, Task<T>> originalBody,
        ComposerTemplateMetadataOriginalAction? parent = null)
    {
        if (!(parent is null ? kind == ComposerTemplateMetadataActionKind.Reload ? CanEnterComposerTemplateMetadataAction :
            CanUseComposerTemplateMetadataCommands : CanEnterComposerTemplateMetadataChild(parent)))
            return Task.FromResult(default(T)!);

        var raw = CaptureComposerTemplateMetadataRaw();
        var source = selectedComposerTemplate;
        var stamp = kind == ComposerTemplateMetadataActionKind.Save ? composerPublicationSession.CaptureStamp() : (ComposerPublicationStamp?)null;
        var subject = kind == ComposerTemplateMetadataActionKind.Save ? Composer.Subject : null;
        var body = kind == ComposerTemplateMetadataActionKind.Save ? Composer.Body : null;
        var content = stamp is { } origin ? new ComposerTemplateMetadataContentOrigin(
            origin.RecoveryId, origin.RecoveryEpoch, origin.ContentRevision, subject?.Length ?? 0, body?.Length ?? 0) : null;
        var ordinal = checked(composerTemplateMetadataActionOrdinal + 1);
        var requestedId = kind == ComposerTemplateMetadataActionKind.Save
            ? source is { IsBuiltIn: false } ? source.Id : null
            : kind == ComposerTemplateMetadataActionKind.Delete ? source?.Id : null;
        var requestedName = kind == ComposerTemplateMetadataActionKind.Save ? raw.Name :
            kind == ComposerTemplateMetadataActionKind.Delete ? source?.Name : null;
        var pending = new ComposerTemplateMetadataActionObservation(ordinal, parent?.HistoricalOrdinal, kind,
            raw, requestedId, requestedName, content, false, false, false, false, false, null,
            new(ComposerTemplateMetadataCatalogKind.Unobserved, Array.Empty<ComposerTemplateMetadataRow>()),
            ComposerTemplateMetadataReadbackKind.Unobserved, false, false, false, false);
        var currentInput = CaptureComposerTemplateMetadataUnfinishedInput();
        var prospective = currentInput with
        { Actions = Array.AsReadOnly(currentInput.Actions.Append(pending).ToArray()) };
        var snapshot = composerTemplateMetadataRecovery?.Current;
        var captureFrame = parent is not null || kind != ComposerTemplateMetadataActionKind.Reload || composerTemplateMetadataRawDirty;
        var nextInput = snapshot is null ? 1 : checked(snapshot.InputVersion + 1);
        var nextSubmission = captureFrame ? snapshot is null ? 1 : checked(snapshot.SubmissionVersion + 1) : snapshot?.SubmissionVersion ?? 0;
        var framed = composerTemplateMetadataOriginalActions.Count(action =>
            ReferenceEquals(action.OriginalSession, composerTemplateMetadataRecovery) && action.OriginalSubmission is not null);
        var sharedOrdinal = checked((long)framed + 1);
        var priorSubmissions = snapshot?.ImmutablePayload.Submissions ?? Array.Empty<FormSubmittedInput<ComposerTemplateMetadataUnfinishedInput>>();
        var submissions = captureFrame ? priorSubmissions
            .Append(new FormSubmittedInput<ComposerTemplateMetadataUnfinishedInput>(prospective, nextInput, sharedOrdinal,
                FormSubmissionDescription.Unknown)).ToArray() : priorSubmissions.ToArray();
        try
        {
            ComposerTemplateMetadataUnfinishedWorkDocumentCodec.PreflightCompleteProspectivePayload(
                new(prospective, nextInput, nextSubmission, Array.AsReadOnly(submissions)));
        }
        catch (Exception error)
        {
            RetainComposerTemplateMetadataFact(pending); // Rejected description, never a admitted receiver/producer.
            composerTemplateMetadataBookkeepingFailure ??= error;
            throw;
        }

        var original = new ComposerTemplateMetadataOriginalAction(ordinal, parent?.HistoricalOrdinal, kind,
            raw, requestedId, requestedName, content)
        {
            ActualSelectedSource = source, ActualSubmittedSubject = subject, ActualSubmittedBody = body,
            ActualComposerStamp = stamp, OriginalContext = composerTemplateMetadataContext,
            OriginalPresentationActor = statusPresentationActor, ProjectName = input.ProjectName,
            SelectionIntent = input.Selection, NameIntent = input.Name,
            SelectionAssignment = composerTemplateSelectionAssignmentRevision,
            NameAssignment = composerTemplateNameAssignmentRevision
        };
        RetainComposerTemplateMetadataFact(original);
        composerTemplateMetadataOriginalActions.Add(original);
        composerTemplateMetadataActionOrdinal = ordinal;
        if (kind is ComposerTemplateMetadataActionKind.Save or ComposerTemplateMetadataActionKind.Delete)
        {
            if (!composerTemplateMetadataRawDirty)
            {
                composerTemplateMetadataOriginalRaw = raw;
                composerTemplateMetadataOriginalSelectedSource = source;
                composerTemplateMetadataOriginalCatalog = composerTemplateMetadataLatestCatalog;
            }
            composerTemplateMetadataRawDirty = true;
        }
        try
        {
            AcceptComposerTemplateMetadataInput();
            original.OriginalSession = composerTemplateMetadataRecovery;
            if (captureFrame) original.OriginalSubmission = original.OriginalSession!.CaptureSubmission(original);
        }
        catch (Exception error)
        {
            original.BookkeepingFailure ??= error;
            composerTemplateMetadataBookkeepingFailure ??= error;
            throw;
        }

        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunAsync();
        original.ActualFullTask = actual;
        try
        {
            RetainComposerTemplateMetadataFact(actual);
            if (original.OriginalSubmission is not null) original.OriginalSession!.RetainActionTask(original.OriginalSubmission, actual);
            var observer = ObserveCompletionAsync();
            original.ActualCompletionObserver = observer;
            RetainComposerTemplateMetadataFact(observer);
            _ = NotifyComposerTemplateMetadataRecovery(); // Callback is inside the retained original Task barrier.
        }
        catch (Exception error)
        {
            original.BookkeepingFailure ??= error;
            composerTemplateMetadataBookkeepingFailure ??= error;
            start.TrySetException(error);
            throw;
        }
        start.TrySetResult(true);
        return actual;

        async Task<T> RunAsync()
        {
            Exception? first = null;
            try
            {
                await start.Task;
                T returned = default!;
                var ui = InvokeBackgroundOwnedUiTaskAsync(async () =>
                {
                    if (!OwnsComposerTemplateMetadataOriginalEntry(original, parent))
                    { original.RefusedBeforeProducer = true; return; }
                    original.BodyEntered = true;
                    var bodyTask = originalBody(original);
                    original.ActualHostBodyTask = bodyTask;
                    await AwaitRetainedComposerTemplateMetadataTaskAsync(bodyTask, original.RetainFailure);
                    returned = await bodyTask;
                });
                original.ActualUiInvocationTask = ui;
                await AwaitRetainedComposerTemplateMetadataTaskAsync(ui, original.RetainFailure);
                original.FullReturnObserved = true;
                if (original.OriginalSubmission is not null) original.OriginalSession!.ObserveActionReturn(original.OriginalSubmission, returned);
                return returned;
            }
            catch (Exception error)
            {
                first = error;
                original.FullFailure ??= error;
                try { original.RetainFailure(error); }
                catch (Exception reporting) { original.BookkeepingFailure ??= reporting; }
                try { if (original.OriginalSubmission is not null) original.OriginalSession!.RecordActionFailure(original.OriginalSubmission, original, error); }
                catch (Exception reporting)
                { original.BookkeepingFailure ??= reporting; composerTemplateMetadataBookkeepingFailure ??= reporting; }
                throw;
            }
            finally
            {
                try
                {
                    var final = InvokeBackgroundOwnedUiTaskAsync(() =>
                    {
                        if (!composerTemplateMetadataRecoveryClosed && ReferenceEquals(original.OriginalSession, composerTemplateMetadataRecovery))
                            AcceptComposerTemplateMetadataInput();
                        return Task.CompletedTask;
                    });
                    original.ActualFinalUiTask = final;
                    await AwaitRetainedComposerTemplateMetadataTaskAsync(final, original.RetainFailure);
                }
                catch (Exception reporting)
                {
                    original.BookkeepingFailure ??= reporting;
                    composerTemplateMetadataBookkeepingFailure ??= reporting;
                    try { if (original.OriginalSubmission is not null) original.OriginalSession!.RecordActionFailure(original.OriginalSubmission, original, reporting); }
                    catch (Exception secondary) { original.BookkeepingFailure ??= secondary; }
                    if (first is null) throw;
                }
            }
        }

        async Task ObserveCompletionAsync()
        {
            try { await actual; }
            catch (Exception failure) { RetainComposerTemplateMetadataFact(failure); }
            if (statusPresentationActor is { IsHeadless: true }) return;
            try
            {
                var ui = InvokeBackgroundOwnedUiTaskAsync(() =>
                {
                    if (IsComposerTemplateMetadataActor && !composerTemplateMetadataRecoveryClosed)
                        _ = NotifyComposerTemplateMetadataRecovery();
                    return Task.CompletedTask;
                });
                await AwaitRetainedComposerTemplateMetadataTaskAsync(ui, original.RetainFailure);
            }
            catch (Exception reporting)
            {
                original.CallbackFailure ??= reporting;
                composerTemplateMetadataBookkeepingFailure ??= reporting;
                try { original.RetainFailure(reporting); }
                catch (Exception secondary) { original.BookkeepingFailure ??= secondary; }
                throw;
            }
        }
    }

    private bool OwnsComposerTemplateMetadataOriginalEntry(ComposerTemplateMetadataOriginalAction original,
        ComposerTemplateMetadataOriginalAction? parent) =>
        IsComposerTemplateMetadataActor && !composerTemplateMetadataRecoveryClosed &&
        !composerTemplateMetadataRecoveryBusy && composerTemplateMetadataRawIngressDepth == 0 &&
        composerTemplateMetadataBookkeepingFailure is null &&
        ReferenceEquals(original.OriginalPresentationActor, statusPresentationActor) &&
        (parent is not null || original.OriginalContext == composerTemplateMetadataContext &&
            original.SelectionIntent == Volatile.Read(ref composerTemplateSelectionIntentRevision) &&
            original.NameIntent == Volatile.Read(ref composerTemplateNameIntentRevision) &&
            original.SelectionAssignment == Volatile.Read(ref composerTemplateSelectionAssignmentRevision) &&
            original.NameAssignment == Volatile.Read(ref composerTemplateNameAssignmentRevision)) &&
        (original.ActualComposerStamp is not { } stamp || composerPublicationSession.IsCurrent(stamp));

    // Join this already-created original Task even if its bookkeeping fails.
    // This is a Template-specific await seam, not a new action/graph controller.
    // Its actual product, lower or UI owner remains the only effect owner.
    private async Task AwaitRetainedComposerTemplateMetadataTaskAsync(
        Task actual, Action<Exception>? observeFailure = null, Action? observeReturn = null)
    {
        Exception? first = null;
        try { RetainComposerTemplateMetadataFact(actual); }
        catch (Exception error) { first = error; Observe(error); }
        try { await actual; observeReturn?.Invoke(); }
        catch (Exception error) { first ??= error; Observe(error); }
        if (first is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();

        void Observe(Exception error)
        {
            try
            {
                if (observeFailure is not null) observeFailure(error);
                else RetainComposerTemplateMetadataFact(error);
            }
            catch (Exception reporting) { composerTemplateMetadataBookkeepingFailure ??= reporting; }
        }
    }

    private async Task<T> AwaitComposerTemplateMetadataLowerAsync<T>(ComposerTemplateMetadataOriginalAction original,
        Func<Task<T>> actualServiceEntry)
    {
        try
        {
            var actual = actualServiceEntry();
            original.ActualLowerTask = actual;
            await AwaitRetainedComposerTemplateMetadataTaskAsync(actual, original.RetainFailure,
                () => original.OriginalLowerReturned = true);
            var returned = await actual;
            return returned;
        }
        catch (Exception error)
        {
            original.OriginalLowerFailure ??= error;
            try { original.RetainFailure(error); }
            catch (Exception reporting) { original.BookkeepingFailure ??= reporting; }
            throw;
        }
    }

    private async Task AwaitComposerTemplateMetadataLowerAsync(ComposerTemplateMetadataOriginalAction original,
        Func<Task> actualServiceEntry)
    {
        try
        {
            var actual = actualServiceEntry();
            original.ActualLowerTask = actual;
            await AwaitRetainedComposerTemplateMetadataTaskAsync(actual, original.RetainFailure,
                () => original.OriginalLowerReturned = true);
        }
        catch (Exception error)
        {
            original.OriginalLowerFailure ??= error;
            try { original.RetainFailure(error); }
            catch (Exception reporting) { original.BookkeepingFailure ??= reporting; }
            throw;
        }
    }
}
