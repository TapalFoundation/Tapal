// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal enum ManagedCopyAction { Resume, Keep, Discard }
    internal bool CanEnterManagedCopyAction(ManagedCopyAction action, ComposerPreservedCopyViewModel copy) => action switch
    {
        ManagedCopyAction.Resume => CanResumeComposerPreservedCopy(copy),
        ManagedCopyAction.Keep => CanKeepCurrentComposerInput(copy),
        ManagedCopyAction.Discard => CanDiscardComposerPreservedCopy(copy),
        _ => false
    };
    internal Task StartManagedCopyAction(ManagedCopyAction action, ComposerPreservedCopyViewModel copy) =>
        StartComposerPreservedAction(action switch
        {
            ManagedCopyAction.Resume => ComposerPreservedAction.ResumeCopy,
            ManagedCopyAction.Keep => ComposerPreservedAction.KeepCurrent,
            ManagedCopyAction.Discard => ComposerPreservedAction.DiscardCopy,
            _ => throw ComposerPreservedHeld()
        }, copy);

    private ComposerRecoveryService.PreservedInputCheck? composerPreservedObservation;
    private IReadOnlyList<ComposerPreservedCopyViewModel> composerPreservedCopies = [];
    private ComposerPreservedInputChoice? composerManagedChoice;
    public IReadOnlyList<ComposerPreservedCopyViewModel> ComposerPreservedCopies => composerPreservedCopies;
    public bool HasManagedComposerCopies => composerPreservedCopies.Count != 0;
    private bool CanManageObservedComposerInputs => CanEnterComposerPreservedInput &&
        composerPreservedCheck is { ManagedAction: null, PublicationTask: null } && composerPreservedObservation is not null &&
        (composerManagedChoice is null || !ReferenceEquals(composerManagedChoice.ManagedCheck, composerPreservedCheck)) &&
        uncertainComposerSubmission is null && Volatile.Read(ref replyPreparationMutationDepth) == 0 &&
        forwardComposerMutationExpectation is null;
    public bool CanUpgradePreservedComposerInputs => CanManageObservedComposerInputs &&
        composerPreservedObservation is { Archive: ComposerPreservedInputArchive.Legacy, Disposition:
            ComposerRecoveryService.PreservedInputCheckDisposition.PairVerified or
            ComposerRecoveryService.PreservedInputCheckDisposition.ArchiveOnly };
    public bool CanContinuePreservedComposerAction => CanManageObservedComposerInputs &&
        composerPreservedObservation!.Disposition is
            ComposerRecoveryService.PreservedInputCheckDisposition.StagedOnly or
            ComposerRecoveryService.PreservedInputCheckDisposition.ManagedStagedExpected or
            ComposerRecoveryService.PreservedInputCheckDisposition.ManagedStagedTarget;
    public bool CanUseObservedComposerRecovery => CanManageObservedComposerInputs && IsComposerEditable &&
        !IsComposerRecoverySaveSuppressed && uncertainComposerSubmission is null &&
        composerPreservedObservation is { Disposition: ComposerRecoveryService.PreservedInputCheckDisposition.ManagedReady,
            Main: { IsRetired: false, PreparedDraft: null, PreparedSend: null, PreparedScheduledSend: null } };

    [RelayCommand(CanExecute = nameof(CanUpgradePreservedComposerInputs), FlowExceptionsToTaskScheduler = true)]
    private Task UpgradePreservedComposerInputsAsync() => StartComposerPreservedAction(ComposerPreservedAction.Upgrade);
    [RelayCommand(CanExecute = nameof(CanContinuePreservedComposerAction), FlowExceptionsToTaskScheduler = true)]
    private Task ContinuePreservedComposerActionAsync() => StartComposerPreservedAction(ComposerPreservedAction.ContinueManaged);
    [RelayCommand(CanExecute = nameof(CanUseObservedComposerRecovery), FlowExceptionsToTaskScheduler = true)]
    private Task UseObservedComposerRecoveryAsync() => StartComposerPreservedAction(ComposerPreservedAction.UseObservedMain);

    private bool OwnsComposerPreservedCopy(ComposerPreservedCopyViewModel copy) => CanManageObservedComposerInputs &&
        ReferenceEquals(copy.OriginalCheck, composerPreservedCheck) && composerPreservedCopies.Any(item => ReferenceEquals(item, copy)) &&
        composerPreservedObservation!.Disposition is
            ComposerRecoveryService.PreservedInputCheckDisposition.ManagedReady or
            ComposerRecoveryService.PreservedInputCheckDisposition.ArchiveOnly;
    private bool CanResumeComposerPreservedCopy(ComposerPreservedCopyViewModel copy) => OwnsComposerPreservedCopy(copy) &&
        copy.IsActive && IsComposerEditable && !IsComposerRecoverySaveSuppressed && uncertainComposerSubmission is null;
    private bool CanKeepCurrentComposerInput(ComposerPreservedCopyViewModel copy) => OwnsComposerPreservedCopy(copy) &&
        !copy.IsActive && IsComposerEditable && !IsComposerRecoverySaveSuppressed && uncertainComposerSubmission is null;
    private bool CanDiscardComposerPreservedCopy(ComposerPreservedCopyViewModel copy) => OwnsComposerPreservedCopy(copy) && copy.IsActive;

    private void PublishComposerPreservedObservation(ComposerRecoveryService.PreservedInputCheckOperation check,
        ComposerRecoveryService.PreservedInputCheck observation, Func<bool> current)
    {
        if (!current() || !ReferenceEquals(composerPreservedCheck, check)) return;
        var next = new List<ComposerPreservedCopyViewModel>(2);
        if (observation.Archive is ComposerPreservedInputArchive.Managed archive)
        {
            for (var index = 0; index != 2; index++)
            {
                var slot = ComposerPreservedInputArchiveWire.GetSlot(archive, index);
                var token = new ComposerPreservedInputSlotToken(index, slot.Generation, slot.SnapshotSha256);
                if (slot.State == ComposerPreservedInputSlotState.Retired)
                    next.Add(new(this, check, token, null));
                else
                {
                    using var capture = check.CaptureManagedCopyForReview(token, CancellationToken.None);
                    try { next.Add(new(this, check, token, capture.Snapshot)); }
                    catch (Exception body) { capture.RecordBodyFailure(body); throw; }
                }
                if (!current() || !ReferenceEquals(composerPreservedCheck, check)) return;
            }
        }
        if (!current() || !ReferenceEquals(composerPreservedCheck, check)) return;
        // All bounded parsing/attachment retirement completes before publishing
        // the inert review metadata. No attachment byte owner goes in this list.
        composerPreservedObservation = observation;
        composerPreservedCopies = next.ToArray();
        NotifyComposerPreservedInputChanged(current);
    }

    private void InvalidateComposerPreservedObservation(Func<bool> current)
    {
        composerPreservedObservation = null;
        composerPreservedCopies = [];
        if (current()) NotifyComposerPreservedInputChanged(current);
    }

    private bool NotifyComposerPreservedCopyCaptions(Func<bool> current)
    {
        var originals = composerPreservedCopies;
        bool Owns() => current() && ReferenceEquals(composerPreservedCopies, originals);
        foreach (var copy in originals)
        {
            if (!Owns()) return false;
            copy.NotifyCaptions(Owns);
        }
        return Owns();
    }

    private bool PrepareManagedComposerInput(ComposerPreservedAction action, ComposerPreservedCopyViewModel? copy,
        out ComposerPreservedInputChoice choice)
    {
        var check = composerPreservedCheck ?? throw ComposerPreservedHeld();
        var observation = composerPreservedObservation ?? throw ComposerPreservedHeld();
        var attempt = Interlocked.Increment(ref composerRestoreAttemptVersion);
        var forward = Interlocked.Increment(ref forwardPreparationVersion);
        choice = CaptureComposerPreservedChoice(attempt, forward, requireRecovery: false,
            requireEditor: action is ComposerPreservedAction.ResumeCopy or ComposerPreservedAction.KeepCurrent or
                ComposerPreservedAction.UseObservedMain);
        composerManagedChoice = choice; // Before every capture/producer factory.
        choice.ManagedCheck = check;
        if (action == ComposerPreservedAction.ResumeCopy)
        {
            // Classify capacity before touching the save hold or consuming the
            // Check's action. This exact raw capture remains owned until the
            // admitted UI task confirms its actual unreceived-output close.
            choice.Capture = BuildComposerRecoverySnapshot(includeEmpty: true) ?? throw ComposerPreservedHeld();
            if (!choice.SourceCurrent()) throw ComposerPreservedHeld();
            if (!check.HasManagedResumeCapacity(copy?.Token ?? throw ComposerPreservedHeld(),
                    choice.Capture.Snapshot, CancellationToken.None))
            {
                choice.CapacityHeld = true;
                return true;
            }
        }
        if (!choice.SetSaveHold(true)) throw ComposerPreservedHeld();
        NotifyComposerSubmissionChanged(choice.SourceCurrent);
        if (!choice.SourceCurrent()) throw ComposerPreservedHeld();
        if (choice.Capture is null && IsComposerEditable && !IsComposerRecoverySaveSuppressed)
            choice.Capture = BuildComposerRecoverySnapshot(includeEmpty: true);
        if (!choice.SourceCurrent()) throw ComposerPreservedHeld();
        if (action == ComposerPreservedAction.UseObservedMain)
        {
            if (choice.Capture is null || observation.Main is not { } main ||
                observation.Archive is not { } archive ||
                !ComposerRecoveryCodec.SameUnpreparedEnteredInput(main, choice.Capture.Snapshot) &&
                !ComposerRecoveryCodec.ManagedArchiveContainsSnapshot(archive, choice.Capture.Snapshot,
                    CancellationToken.None, enteredInputOnly: true)) throw ComposerPreservedHeld();
            choice.EditorReview = check.ReserveManagedEditorReview(choice.Capture.Snapshot, CancellationToken.None);
            return true;
        }
        if (action == ComposerPreservedAction.ContinueManaged)
        {
            if (observation.Disposition == ComposerRecoveryService.PreservedInputCheckDisposition.StagedOnly)
                return true; // Existing exact ref1 publication, never selection.
            choice.ManagedAction = check.ReserveManagedContinuation(CancellationToken.None);
            return true;
        }
        var intent = action switch
        {
            ComposerPreservedAction.Upgrade => ComposerManagedInputIntent.UpgradeLegacy,
            ComposerPreservedAction.DiscardCopy => ComposerManagedInputIntent.RetireCopy,
            ComposerPreservedAction.KeepCurrent => ComposerManagedInputIntent.KeepCurrent,
            ComposerPreservedAction.ResumeCopy => ComposerManagedInputIntent.ResumeCopy,
            _ => throw ComposerPreservedHeld()
        };
        choice.ManagedAction = check.ReserveManagedAction(intent, copy?.Token,
            action is ComposerPreservedAction.KeepCurrent or ComposerPreservedAction.ResumeCopy
                ? choice.Capture?.Snapshot ?? throw ComposerPreservedHeld() : null, CancellationToken.None);
        return true;
    }

    private async Task RunManagedComposerInputAsync(ComposerPreservedAction action, ComposerPreservedInputChoice choice,
        Func<bool> publicationCurrent)
    {
        // The encompassing actual action finally joins this private capture's
        // full close even when entry, gate setup or publication was refused.
        // No service action, save-hold mutation or durable producer exists.
        if (choice.CapacityHeld) return;
        if (!ReferenceEquals(composerManagedChoice, choice) || !choice.SourceCurrent() ||
            !ReferenceEquals(composerPreservedCheck, choice.ManagedCheck)) throw ComposerPreservedHeld();
        if (action == ComposerPreservedAction.ContinueManaged && choice.ManagedAction is null)
        {
            choice.ActualPublication = choice.ManagedCheck!.PublishStagedAsync(CancellationToken.None);
            await choice.ActualPublication; // Complete original task, not a planned receipt.
            InvalidateComposerPreservedObservation(publicationCurrent);
            PublishComposerPreservedStatus("composer.preserved.published", publicationCurrent);
            return;
        }
        ComposerRecoverySnapshot main;
        if (action == ComposerPreservedAction.UseObservedMain)
        {
            var review = choice.EditorReview ?? throw ComposerPreservedHeld();
            choice.ActualEditorReview = review.StartAsync(CancellationToken.None);
            main = await choice.ActualEditorReview;
        }
        else
        {
            var operation = choice.ManagedAction ?? throw ComposerPreservedHeld();
            choice.ActualManaged = operation.StartAsync(CancellationToken.None);
            choice.KnownManaged = await choice.ActualManaged;
            main = choice.KnownManaged.Main; // Real known result before UI callbacks.
            if (choice.KnownManaged.Intent == ComposerManagedInputIntent.UpgradeLegacy && composerPreservedChoice is { } legacy)
            {
                try { if (legacy.Operation is { } original) await original.DisposeAsync(); }
                catch (Exception cleanup) { composerPreservedRetirementFailure ??= cleanup; throw; }
                if (ReferenceEquals(composerPreservedChoice, legacy)) composerPreservedChoice = null;
            }
        }
        InvalidateComposerPreservedObservation(publicationCurrent);
        // A stale choice must never replace the newer editor C. The save hold
        // was installed before the producer, and all known commits stay in the
        // retained original action even when this publication is refused.
        if (!choice.SourceCurrent() || !choice.ReceiveManagedMain(main)) return;
        // Continue completes only its earlier captured transition. It never
        // grants replacement of today's C, which may not be durably covered.
        // Applying saved recovery remains a separate fresh coverage choice.
        var resume = action is ComposerPreservedAction.UseObservedMain or ComposerPreservedAction.ResumeCopy;
        if (resume)
        {
            var application = new ComposerRecoveryEditorApplication(choice.SourceCurrent, choice.ContextCurrent);
            if (!ApplyUnpreparedComposerRecoveryToEditor(main, choice.RestoreAttempt(), application) ||
                application.EditorCurrent is not { } editorCurrent || !editorCurrent())
            {
                PublishComposerPreservedStatus("composer.preserved.editor-held", publicationCurrent);
                return;
            }
            if (!TrySetComposerRecoveryConflictOwned(false, editorCurrent)) return;
            // Visibility uses the exact completed editor continuation, whose
            // own field/open/identity intents remain current across callbacks.
            if (!TrySetHasComposerRecoveryOwned(true, editorCurrent) || !editorCurrent()) return;
            NotifyComposerSubmissionChanged(editorCurrent);
            PublishComposerPreservedStatus("composer.preserved.resumed", () => publicationCurrent() && editorCurrent());
        }
        else
        {
            // Keep/retire/upgrade never replace raw fields. Ordinary saves may
            // resume only if the full returned main is exactly this input.
            if (choice.Capture is { } capture && ComposerRecoveryCodec.SameUnpreparedEnteredInput(main, capture.Snapshot))
            {
                if (choice.SetSaveHold(false) && choice.SourceCurrent())
                    NotifyComposerSubmissionChanged(choice.SourceCurrent);
            }
            PublishComposerPreservedStatus("composer.preserved.managed", () => publicationCurrent() && choice.SourceCurrent());
        }
    }
}

public sealed class ComposerPreservedCopyViewModel : ViewModelBase
{
    private readonly MainWindowViewModel owner;
    internal ComposerRecoveryService.PreservedInputCheckOperation OriginalCheck { get; }
    internal ComposerPreservedInputSlotToken Token { get; }
    private bool discardReview;
    public bool IsActive { get; }
    public string From { get; }
    public string To { get; }
    public string Cc { get; }
    public string Bcc { get; }
    public string Subject { get; }
    public string Body { get; }
    public string Attachments { get; }
    public DateTimeOffset? UpdatedAtUtc { get; }
    public string Title => IsActive ? string.IsNullOrWhiteSpace(Subject)
        ? owner.ShellLocalization["composer.preserved.untitled"].Text : Subject
        : owner.ShellLocalization["composer.preserved.empty-slot"].Text;
    public string When => UpdatedAtUtc?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? string.Empty;
    public string CopyLabel => owner.ShellLocalization["composer.preserved.copy"].Text + " " +
        (Token.Slot + 1).ToString(CultureInfo.CurrentCulture) + " · " + When;
    public string Envelope => string.Join(Environment.NewLine, new[]
    {
        owner.ShellLocalization["composer.preserved.from"].Text + ": " + From,
        owner.ShellLocalization["composer.preserved.to"].Text + ": " + To,
        owner.ShellLocalization["composer.preserved.cc"].Text + ": " + Cc,
        owner.ShellLocalization["composer.preserved.bcc"].Text + ": " + Bcc
    });
    public string ResumeLabel => owner.ShellLocalization["composer.preserved.resume"].Text;
    public string KeepLabel => owner.ShellLocalization["composer.preserved.keep-current"].Text;
    public string DiscardLabel => owner.ShellLocalization["composer.preserved.discard-copy"].Text;
    public string ConfirmLabel => owner.ShellLocalization["composer.preserved.confirm-discard"].Text;
    public string CancelLabel => owner.ShellLocalization["composer.preserved.cancel-discard"].Text;
    public string DiscardHelp => owner.ShellLocalization["composer.preserved.discard-help"].Text;
    public bool IsDiscardReview => discardReview;
    public IAsyncRelayCommand ResumeCommand { get; }
    public IAsyncRelayCommand KeepCommand { get; }
    public IRelayCommand ReviewDiscardCommand { get; }
    public IAsyncRelayCommand ConfirmDiscardCommand { get; }
    public IRelayCommand CancelDiscardCommand { get; }

    internal ComposerPreservedCopyViewModel(MainWindowViewModel owner,
        ComposerRecoveryService.PreservedInputCheckOperation check, ComposerPreservedInputSlotToken token,
        ComposerRecoverySnapshot? snapshot)
    {
        this.owner = owner; OriginalCheck = check; Token = token;
        IsActive = snapshot is not null;
        From = snapshot?.From ?? string.Empty; To = snapshot?.To ?? string.Empty;
        Cc = snapshot?.Cc ?? string.Empty; Bcc = snapshot?.Bcc ?? string.Empty;
        Subject = snapshot?.Subject ?? string.Empty; Body = snapshot?.Body ?? string.Empty;
        UpdatedAtUtc = snapshot?.UpdatedAtUtc;
        Attachments = snapshot is null ? string.Empty : string.Join(Environment.NewLine,
            snapshot.Attachments.Select(item => item.FileName + " (" + item.Content.Length.ToString(CultureInfo.CurrentCulture) + " B)"));
        ResumeCommand = new AsyncRelayCommand(() => owner.StartManagedCopyAction(MainWindowViewModel.ManagedCopyAction.Resume, this),
            () => owner.CanEnterManagedCopyAction(MainWindowViewModel.ManagedCopyAction.Resume, this),
            AsyncRelayCommandOptions.FlowExceptionsToTaskScheduler);
        KeepCommand = new AsyncRelayCommand(() => owner.StartManagedCopyAction(MainWindowViewModel.ManagedCopyAction.Keep, this),
            () => owner.CanEnterManagedCopyAction(MainWindowViewModel.ManagedCopyAction.Keep, this),
            AsyncRelayCommandOptions.FlowExceptionsToTaskScheduler);
        ConfirmDiscardCommand = new AsyncRelayCommand(() => owner.StartManagedCopyAction(MainWindowViewModel.ManagedCopyAction.Discard, this),
            () => discardReview && owner.CanEnterManagedCopyAction(MainWindowViewModel.ManagedCopyAction.Discard, this),
            AsyncRelayCommandOptions.FlowExceptionsToTaskScheduler);
        ReviewDiscardCommand = new RelayCommand(() =>
        {
            if (owner.CanEnterManagedCopyAction(MainWindowViewModel.ManagedCopyAction.Discard, this))
            { SetProperty(ref discardReview, true, nameof(IsDiscardReview)); ConfirmDiscardCommand.NotifyCanExecuteChanged(); }
        }, () => owner.CanEnterManagedCopyAction(MainWindowViewModel.ManagedCopyAction.Discard, this));
        CancelDiscardCommand = new RelayCommand(() =>
        { SetProperty(ref discardReview, false, nameof(IsDiscardReview)); ConfirmDiscardCommand.NotifyCanExecuteChanged(); });
    }

    internal void NotifyActions(Func<bool> current)
    {
        if (!current()) return;
        ResumeCommand.NotifyCanExecuteChanged();
        if (!current()) return;
        KeepCommand.NotifyCanExecuteChanged();
        if (!current()) return;
        ReviewDiscardCommand.NotifyCanExecuteChanged();
        if (!current()) return;
        ConfirmDiscardCommand.NotifyCanExecuteChanged();
    }
    internal void NotifyCaptions(Func<bool> current)
    {
        foreach (var name in new[] { nameof(Title), nameof(When), nameof(ResumeLabel), nameof(KeepLabel), nameof(DiscardLabel),
            nameof(ConfirmLabel), nameof(CancelLabel), nameof(DiscardHelp), nameof(CopyLabel), nameof(Envelope) })
        { if (!current()) return; OnPropertyChanged(name); }
    }
}
