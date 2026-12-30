// SPDX-License-Identifier: Apache-2.0
// Copyright Tapal contributors
using System.Runtime.ExceptionServices;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Core.Lifetime;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // One actual writer, with room for its already-returned predecessor's
    // final notification tail. These are actual encompassing Tasks, not save ACKs.
    private readonly OperationAdmission privacyChoiceWrites = new(2);
    private readonly record struct AcceptedPrivacyChoice(long Input, long Policy,
        bool Remote, bool Attachment, bool Analysis, bool Embeddings);
    private AcceptedPrivacyChoice? acceptedPrivacyChoice, confirmedPrivacyChoice;
    private long privacyAcceptedSourceRevision;
    private readonly record struct PrivacyRetryRequest(AcceptedPrivacyChoice Input, long SourceRevision);
    private PrivacyChoiceWrite? privacyChoiceWrite;
    private PrivacyCloseCapture? privacyOrdinaryClose;
    private bool privacyOrdinaryFrozen, privacyResetCapturing;
    private Exception? privacyChoiceCaptureFailure, privacyChoiceOwnershipFailure, privacyChoiceFirstFailure;
    private Exception? privacyChoiceNotificationFailure;

    private sealed class PrivacyChoiceWrite(AcceptedPrivacyChoice input,
        PersistedOnboardingState fallback, StatusPresentationActorBinding? actor)
    {
        internal readonly AcceptedPrivacyChoice Input = input;
        internal readonly PersistedOnboardingState Fallback = fallback;
        internal readonly StatusPresentationActorBinding? Actor = actor;
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement Settlement = new();
        internal readonly OnboardingStateStore.PrivacyChoiceWriteObservation Observation = new();
        internal Task? FullTask, StoreTask;
        internal bool StoreJoined, SaveReturned, StoreFinished;
        internal Exception? FirstFailure, ReportingFailure, SetupFailure;
        internal bool RetirementKnown => StoreJoined && StoreTask is { IsCompleted: true } &&
            (Settlement.KnownOrdinaryUnbound || Settlement.ManagedWriterRetirementConfirmed);
    }

    private sealed record PrivacyCloseCapture(AcceptedPrivacyChoice? Input,
        PrivacyChoiceWrite? Write, StatusPresentationActorBinding? Actor);

    // Called only after the original setter has actually stored its backing
    // value. This allocation-free DATA survives later policy/callback failure.
    private void RetainAcceptedPrivacyChoice()
    {
        acceptedPrivacyChoice = new(Interlocked.Read(ref privacyChoiceAssignmentRevision), aiPrivacyRevision,
            blockRemoteContent, requireAttachmentConfirmation, isAiEnabled, isLocalEmbeddingsEnabled);
        privacyAcceptedSourceRevision = Interlocked.Read(ref privacyChoiceAssignmentRevision);
        confirmedPrivacyChoice = null;
        privacyChoiceCaptureFailure = null;
        privacyChoiceIsConfirmed = false;
    }

    private void RecordAcceptedPrivacyPolicy(long revision)
    {
        if (acceptedPrivacyChoice is { } input &&
            privacyAcceptedSourceRevision == Interlocked.Read(ref privacyChoiceAssignmentRevision))
            acceptedPrivacyChoice = input with { Policy = revision };
    }

    private void AdvanceEqualPrivacyAssignment(long assignment)
    {
        if (acceptedPrivacyChoice is not { } input || input.Policy != aiPrivacyRevision ||
            input.Remote != blockRemoteContent || input.Attachment != requireAttachmentConfirmation ||
            input.Analysis != isAiEnabled || input.Embeddings != isLocalEmbeddingsEnabled) return;
        // Equal input, or a Changing failure before any new backing store,
        // does not manufacture an accepted value. The exact prior DATA and
        // its receipt survive; only its current source witness advances.
        if (assignment == Interlocked.Read(ref privacyChoiceAssignmentRevision))
            privacyAcceptedSourceRevision = assignment;
    }

    private bool OwnsAcceptedPrivacyChoice(AcceptedPrivacyChoice input) =>
        acceptedPrivacyChoice == input && privacyAcceptedSourceRevision == Interlocked.Read(ref privacyChoiceAssignmentRevision) &&
        input.Policy == aiPrivacyRevision && input.Remote == blockRemoteContent &&
        input.Attachment == requireAttachmentConfirmation && input.Analysis == isAiEnabled &&
        input.Embeddings == isLocalEmbeddingsEnabled;

    private AcceptedPrivacyChoice? CaptureFullPrivacySave(PersistedOnboardingState state, long policy)
    {
        if (acceptedPrivacyChoice is not { } input || !OwnsAcceptedPrivacyChoice(input) ||
            policy != input.Policy || state.PrivacyChoices is not { } choices ||
            choices.BlockRemoteContent != input.Remote || choices.RequireAttachmentConfirmation != input.Attachment ||
            choices.EnableLocalAiAnalysis != input.Analysis || choices.EnableLocalEmbeddings != input.Embeddings ||
            choices.AllowCloudAi) return null;
        return input;
    }

    private void ConfirmFullPrivacySave(AcceptedPrivacyChoice? original)
    {
        if (original is { } input && OwnsAcceptedPrivacyChoice(input)) confirmedPrivacyChoice = input;
    }

    private bool PublishFullPrivacySave(AcceptedPrivacyChoice? original, Func<bool> continuation)
    {
        if (original is not { } input) return continuation();
        var actor = statusPresentationActor;
        var locale = ShellLocalization;
        var language = LocalizationCaptionRevision;
        bool Current() => continuation() && CanPublishPrivacyChoice(actor) &&
            OwnsAcceptedPrivacyChoice(input) && confirmedPrivacyChoice == input &&
            ReferenceEquals(ShellLocalization, locale) && LocalizationCaptionRevision == language;
        if (!Current()) return false;
        if (!SetPrivacyPersistenceStatus(locale["settings.privacy.save-confirmed"].Text, true, Current)) return false;
        NotifyPrivacyChoiceSaveAvailability(Current);
        return Current();
    }

    private bool PrivacyChoicesConfirmed => privacyChoiceCaptureFailure is null &&
        privacyChoiceOwnershipFailure is null &&
        (acceptedPrivacyChoice is null || acceptedPrivacyChoice == confirmedPrivacyChoice);

    public bool CanRetryPrivacyChoices => !privacyOrdinaryFrozen && initialized &&
        CanPublishPrivacyChoice(statusPresentationActor) && !PrivacyChoicesConfirmed &&
        acceptedPrivacyChoice is not null && privacyChoiceOwnershipFailure is null &&
        (privacyChoiceWrite is null || privacyChoiceWrite.StoreFinished && privacyChoiceWrite.RetirementKnown &&
            privacyChoiceWrite.SetupFailure is null);

    private void NotifyPrivacyChoiceSaveAvailability(Func<bool> current)
    {
        if (!current()) return;
        Exception? first = null;
        try { OnPropertyChanged(nameof(CanRetryPrivacyChoices)); }
        catch (Exception error) { first = error; }
        if (current())
        {
            try { RetryPrivacyChoicesCommand.NotifyCanExecuteChanged(); }
            catch (Exception error)
            {
                privacyChoiceNotificationFailure ??= error;
                first ??= error;
            }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private PrivacyRetryRequest? CapturePrivacyRetry()
    {
        if (!CanRetryPrivacyChoices || acceptedPrivacyChoice is not { } input ||
            !OwnsAcceptedPrivacyChoice(input)) return null;
        return new(input, Interlocked.Read(ref privacyChoiceAssignmentRevision));
    }

    [RelayCommand(CanExecute = nameof(CanRetryPrivacyChoices))]
    private Task RetryPrivacyChoicesAsync() => RetryPrivacyChoicesAsync(CapturePrivacyRetry());

    private Task RetryPrivacyChoicesAsync(PrivacyRetryRequest? original)
    {
        if (original is not { } request || !CanRetryPrivacyChoices ||
            request.SourceRevision != Interlocked.Read(ref privacyChoiceAssignmentRevision) ||
            !OwnsAcceptedPrivacyChoice(request.Input))
            return Task.CompletedTask; // Refused; no save/receipt is minted.
        return StartPrivacyChoiceWrite(request.Input) ?? Task.CompletedTask;
    }

    private Task? StartPrivacyChoiceWrite(AcceptedPrivacyChoice input)
    {
        if (privacyOrdinaryFrozen || !CanPublishPrivacyChoice(statusPresentationActor) ||
            !OwnsAcceptedPrivacyChoice(input) || privacyChoiceOwnershipFailure is not null ||
            privacyChoiceWrite is { StoreFinished: false } ||
            privacyChoiceWrite is { } prior && (!prior.RetirementKnown || prior.SetupFailure is not null))
            return null;
        PrivacyChoiceWrite original;
        try { original = new(input, CaptureOnboardingState(), statusPresentationActor); }
        catch (Exception error)
        {
            privacyChoiceCaptureFailure = error;
            privacyChoiceFirstFailure ??= error;
            throw;
        }
        if (!privacyChoiceWrites.TryReserve(out var reservation)) return null;
        privacyChoiceWrite = original;
        try
        {
            // The real async body first waits on Start. Retain/bind its exact
            // full Task before any policy/status callback or store invocation.
            var actual = RunBackgroundOwnedTaskBodyAsync(() => RunPrivacyChoiceWriteAsync(original));
            original.FullTask = actual;
            privacyPersistenceTask = actual;
            reservation.Bind(actual);
        }
        catch (Exception error)
        {
            original.SetupFailure = error;
            privacyChoiceOwnershipFailure ??= error;
            privacyChoiceFirstFailure ??= error;
            // Do not abandon an entered or unreceived async graph.
            throw;
        }
        finally { original.Start.TrySetResult(); }
        return original.FullTask ?? throw new InvalidOperationException("The original privacy Task was not received.");
    }

    private async Task RunPrivacyChoiceWriteAsync(PrivacyChoiceWrite original)
    {
        await original.Start.Task;
        Exception? first = null;
        try
        {
            // All original file/key/writer children and physical retirement
            // remain inside this exact store Task and its original full owner.
            await Task.Run(async () =>
            {
                var actual = onboardingStateStore.SavePrivacyChoicesObservedAsync(original.Fallback,
                    original.Input.Policy, CancellationToken.None, original.Settlement, original.Observation);
                original.StoreTask = actual;
                try { await actual.ConfigureAwait(false); original.SaveReturned = true; }
                finally { original.StoreJoined = true; }
            });
        }
        catch (Exception error)
        {
            first = error;
            original.FirstFailure = error;
            privacyChoiceFirstFailure ??= error;
        }
        finally { original.StoreFinished = true; }
        if (!original.RetirementKnown)
            privacyChoiceOwnershipFailure ??= original.FirstFailure ??
                new InvalidOperationException("The original privacy writer retirement was not received.");
        if (original.SaveReturned && original.RetirementKnown && original.SetupFailure is null &&
            OwnsAcceptedPrivacyChoice(original.Input)) confirmedPrivacyChoice = original.Input;
        var locale = ShellLocalization;
        var language = LocalizationCaptionRevision;
        var availableInput = acceptedPrivacyChoice;
        bool Current() => CanPublishPrivacyChoice(original.Actor) &&
            ReferenceEquals(privacyChoiceWrite, original) && OwnsAcceptedPrivacyChoice(original.Input) &&
            ReferenceEquals(ShellLocalization, locale) && language == LocalizationCaptionRevision;
        bool CurrentAvailability() => CanPublishPrivacyChoice(original.Actor) &&
            ReferenceEquals(privacyChoiceWrite, original) && acceptedPrivacyChoice == availableInput;
        try
        {
            if (Current())
            {
                SetPrivacyPersistenceStatus(locale[original.SaveReturned && original.RetirementKnown
                    ? "settings.privacy.save-confirmed" : "settings.privacy.save-held"].Text,
                    original.SaveReturned && original.RetirementKnown, Current);
            }
        }
        catch (Exception reporting)
        {
            original.ReportingFailure = reporting;
            privacyChoiceFirstFailure ??= reporting;
            first = first is null ? reporting : new AggregateException(first, reporting);
        }
        // Completion may enable Retry for newer retained DATA. That notice
        // carries its own exact DATA/source, never the old save-result grant.
        try { NotifyPrivacyChoiceSaveAvailability(CurrentAvailability); }
        catch (Exception reporting)
        {
            original.ReportingFailure = original.ReportingFailure is null ? reporting :
                new AggregateException(original.ReportingFailure, reporting);
            privacyChoiceFirstFailure ??= reporting;
            first = first is null ? reporting : new AggregateException(first, reporting);
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private bool CanAdmitStartupBlockedPrivacyClose =>
        !initialized && (isMissingEncryptionKeyStartupFailure || startupStorageFailure is not null) &&
        privacyChoiceCaptureFailure is null && privacyChoiceOwnershipFailure is null &&
        privacyChoiceWrite is null;

    internal async Task<bool> PreparePrivacyChoicesOrdinaryDesktopCloseAsync()
    {
        privacyOrdinaryClose = null;
        var actor = statusPresentationActor;
        if (!CanPublishPrivacyChoice(actor)) return false;
        var input = acceptedPrivacyChoice;
        var original = privacyChoiceWrite;
        if (original?.FullTask is { } actual && !actual.IsCompleted)
        {
            RequireIndependentBackgroundOwnedWorkClose();
            try { await actual; }
            catch { /* Same retained result below decides confirmation, never Task status. */ }
        }
        if (!CanPublishPrivacyChoice(actor) || acceptedPrivacyChoice != input ||
            (!PrivacyChoicesConfirmed && !CanAdmitStartupBlockedPrivacyClose))
        { ReportPrivacyChoicesOrdinaryDesktopCloseHeld(); return false; }
        privacyOrdinaryClose = new(input, privacyChoiceWrite, actor);
        return true;
    }

    internal bool TryConsumePrivacyChoicesOrdinaryDesktopClose()
    {
        if (privacyOrdinaryClose is not { } original || !CanPublishPrivacyChoice(original.Actor) ||
            acceptedPrivacyChoice != original.Input || !ReferenceEquals(privacyChoiceWrite, original.Write) ||
            (!PrivacyChoicesConfirmed && !CanAdmitStartupBlockedPrivacyClose)) return false;
        // Reversible original-input freeze, not permanent shared admission.
        // App may still fail before caching its shutdown Task.
        privacyOrdinaryFrozen = true;
        return true;
    }

    internal void ReleasePrivacyChoicesOrdinaryDesktopClose()
    {
        privacyOrdinaryClose = null;
        privacyOrdinaryFrozen = false;
    }

    internal void ReportPrivacyChoicesOrdinaryDesktopCloseHeld()
    {
        var actor = statusPresentationActor;
        var input = acceptedPrivacyChoice;
        var assignment = Interlocked.Read(ref privacyChoiceAssignmentRevision);
        var policy = aiPrivacyRevision;
        var original = privacyChoiceWrite;
        var locale = ShellLocalization;
        var language = LocalizationCaptionRevision;
        var prior = Interlocked.Read(ref forwardStatusAssignmentVersion);
        bool Current() => CanPublishPrivacyChoice(actor) && acceptedPrivacyChoice == input &&
            assignment == Interlocked.Read(ref privacyChoiceAssignmentRevision) && policy == aiPrivacyRevision &&
            ReferenceEquals(privacyChoiceWrite, original) && ReferenceEquals(ShellLocalization, locale) &&
            language == LocalizationCaptionRevision;
        if (!Current() || Interlocked.Read(ref forwardStatusAssignmentVersion) != prior) return;
        var text = locale["settings.privacy.close-held"].Text;
        if (!Current() || Interlocked.Read(ref forwardStatusAssignmentVersion) != prior) return;
        var expected = unchecked(prior + 1);
        _ = SetStatusText(text, version => version == expected && Current());
    }

    private async Task ClosePrivacyChoiceWritesAsync()
    {
        var original = privacyChoiceWrite;
        var actual = original?.FullTask;
        await privacyChoiceWrites.CloseAdmission().ConfigureAwait(false);
        if (actual is not null)
        {
            try { await actual.ConfigureAwait(false); }
            catch when (original is { RetirementKnown: true } && PrivacyChoicesConfirmed)
            {
                // A later same-input ORIGINAL full Save may have supplied the
                // missing receipt. Keep this run's raw FIRST diagnostic; a
                // known returned logical failure is not physical uncertainty.
            }
        }
        if (privacyChoiceOwnershipFailure is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
