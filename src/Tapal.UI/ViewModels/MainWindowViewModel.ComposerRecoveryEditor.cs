// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Security.Cryptography;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed class ComposerRecoveryEditorApplication(Func<bool> beforeMutation, Func<bool> contextCurrent)
    {
        internal Func<bool> BeforeMutation { get; } = beforeMutation;
        internal Func<bool> ContextCurrent { get; } = contextCurrent;
        internal Func<bool>? EditorCurrent { get; set; }
    }

    // The original unprepared Restore body is shared by ordinary restoration
    // and the separately chosen, durably completed managed Resume. The latter
    // requires every attachment and checks exact owned field/identity/open
    // intents; the original caller retains its default behavior and tails.
    private bool ApplyUnpreparedComposerRecoveryToEditor(ComposerRecoverySnapshot recovery,
        long restoreAttempt, ComposerRecoveryEditorApplication? managed = null)
    {
        if (managed?.BeforeMutation() == false) return false;
        if (recovery.Attachments is null || recovery.Attachments.Count > DraftRequestCapture.MaximumAttachments)
        {
            const string oversizedCopy =
                "Recovered attachments exceed the draft limit. The original recovery record was kept for review.";
            var preHeadline = Interlocked.Read(ref forwardStatusAssignmentVersion);
            ComposerRecoveryStatus = oversizedCopy;
            _ = SetStatusText(oversizedCopy, assignment =>
                assignment == preHeadline + 1 &&
                restoreAttempt == Interlocked.Read(ref composerRestoreAttemptVersion) &&
                !disposed);
            return false;
        }

        // Preflight before clearing the editor. Recovery keeps its own arrays;
        // these bounded copies become composer-owned only after insertion.
        var preparedAttachments = new List<ComposerAttachmentViewModel>(recovery.Attachments.Count);
        var selectedEpoch = composerRecoveryEpoch;
        var selectedRecoveryId = composerRecoveryId;
        var selectedRecoveryState = composerRecoveryState;
        var attachmentOwner = Composer.Attachments;
        var acceptedAttachmentBytes = 0;
        var blockedAttachments = 0;
        var mutationStarted = false;
        var mutationCompleted = false;
        var committedEpoch = 0L;
        var committedRecoveryId = string.Empty;
        var ownedForwardVersion = 0L;
        var statusAssignmentsBeforeMutation = 0L;
        var expectedEdit = Composer.EditRevision;
        var expectedIdentityIntent = Interlocked.Read(ref selectedComposerIdentityIntentRevision);
        var expectedOpenIntent = Interlocked.Read(ref isComposerOpenIntentRevision);
        // A partial editor must never autosave over the sole complete
        // authenticated recovery simply because its restore lost a callback.
        bool OwnsRestoredIdentity() => committedEpoch != 0 && !disposed &&
            committedEpoch == composerRecoveryEpoch && committedRecoveryId == composerRecoveryId;
        bool OwnsEditor() => restoreAttempt == Interlocked.Read(ref composerRestoreAttemptVersion) &&
            OwnsRestoredIdentity() &&
            ReferenceEquals(pendingComposerRecoverySnapshot, recovery) &&
            ReferenceEquals(composerRecoveryState, selectedRecoveryState) && IsComposerEditable &&
            (managed is null || managed.ContextCurrent() && Composer.EditRevision == expectedEdit &&
                Interlocked.Read(ref selectedComposerIdentityIntentRevision) == expectedIdentityIntent &&
                Interlocked.Read(ref isComposerOpenIntentRevision) == expectedOpenIntent);
        bool IsCurrentRestore() => OwnsEditor() &&
            ownedForwardVersion == Interlocked.Read(ref forwardPreparationVersion) &&
            statusAssignmentsBeforeMutation == Interlocked.Read(ref forwardStatusAssignmentVersion);
        bool ApplyRestoreMutation(ForwardComposerMutationExpectation expectation, Action mutation, int ownedEditorEdits = 0)
        {
            if (!IsCurrentRestore() || forwardComposerMutationExpectation is not null) return false;
            if (managed is not null) expectedEdit = unchecked(expectedEdit + ownedEditorEdits);
            forwardComposerMutationExpectation = expectation;
            try { mutation(); }
            finally
            {
                if (ReferenceEquals(forwardComposerMutationExpectation, expectation))
                    forwardComposerMutationExpectation = null;
            }
            return IsCurrentRestore();
        }
        bool ApplyRestoreField(string property, string value) => ApplyRestoreMutation(
            ForwardComposerMutationExpectation.Field(property, value),
            () => _ = Composer.TrySetRecoveryField(property, value, managed is null ? null : IsCurrentRestore), 1);
        bool ApplyRestoreIdentity(ComposerIdentityViewModel? value) => ApplyRestoreMutation(
            ForwardComposerMutationExpectation.SelectIdentity(value), () =>
            {
                if (managed is null) SelectedComposerIdentity = value;
                else
                {
                    expectedIdentityIntent = unchecked(expectedIdentityIntent + 1);
                    _ = TrySetSelectedComposerIdentityOwned(value, IsCurrentRestore, deferFromToCaller: true);
                }
            });
        bool ApplyRestoreOpen() => ApplyRestoreMutation(ForwardComposerMutationExpectation.Open(), () =>
        {
            if (managed is null) IsComposerOpen = true;
            else
            {
                expectedOpenIntent = unchecked(expectedOpenIntent + 1);
                _ = TrySetIsComposerOpenOwned(true, IsCurrentRestore);
            }
        });
        try
        {
            using (var attachmentRead = ComposerRecoveryAttachmentOutput.BorrowActualBytes(recovery))
            {
                try
                {
                    foreach (var attachment in recovery.Attachments)
                    {
                        if (attachment is null || attachment.Content is null ||
                            attachment.Content.Length > DraftRequestCapture.MaximumAttachmentBytes ||
                            attachment.Content.Length > DraftRequestCapture.MaximumAggregateAttachmentBytes - acceptedAttachmentBytes ||
                            !TryInspectComposerAttachment(
                                attachment.FileName,
                                attachment.ContentType,
                                attachment.Content,
                                out _))
                        {
                            // Managed Resume may hold the only full selected
                            // copy in main. Refuse before touching the editor;
                            // never silently strip any of those original bytes.
                            if (managed is not null) throw ComposerPreservedHeld();
                            blockedAttachments++;
                            continue;
                        }

                        var editorBytes = new byte[attachment.Content.Length];
                        try
                        {
                            attachment.Content.AsSpan().CopyTo(editorBytes);
                            preparedAttachments.Add(new ComposerAttachmentViewModel(
                                attachment.FileName,
                                attachment.ContentType,
                                editorBytes,
                                RemoveComposerAttachment));
                            acceptedAttachmentBytes += editorBytes.Length;
                        }
                        catch
                        {
                            CryptographicOperations.ZeroMemory(editorBytes);
                            throw;
                        }
                    }
                }
                catch (Exception error) { attachmentRead?.RecordBodyFailure(error); throw; }
            }

            if (managed?.BeforeMutation() == false || !IsComposerEditable || selectedEpoch != composerRecoveryEpoch ||
                selectedRecoveryId != composerRecoveryId ||
                !ReferenceEquals(pendingComposerRecoverySnapshot, recovery) ||
                !ReferenceEquals(composerRecoveryState, selectedRecoveryState) ||
                restoreAttempt != Interlocked.Read(ref composerRestoreAttemptVersion)) return false;

            // The managed owner releases its save hold only after the complete
            // returned editor continuation is still current. Partial restores
            // and callback losses retain the complete durable main.
            if (managed is null) composerRecoveryConflict = false;
            else if (!composerRecoveryConflict || !managed.BeforeMutation()) return false;
            composerRecoveryId = recovery.RecoveryId!;
            committedRecoveryId = composerRecoveryId;
            committedEpoch = composerPublicationSession.AdvanceRecoveryEpoch();
            ownedForwardVersion = Interlocked.Increment(ref forwardPreparationVersion);
            statusAssignmentsBeforeMutation = Interlocked.Read(ref forwardStatusAssignmentVersion);
            var suppression = BeginComposerRecoverySaveSuppression();
            if (managed is not null) Interlocked.Increment(ref replyPreparationMutationDepth);
            try
            {
                // The old editor's signature marker must never classify a
                // recovered body suffix as a signature to replace.
                composerInsertedSignature = null;
                mutationStarted = true;
                if (!ApplyRestoreField(nameof(ComposeDraftViewModel.To), string.Empty) ||
                    !ApplyRestoreField(nameof(ComposeDraftViewModel.Cc), string.Empty) ||
                    !ApplyRestoreField(nameof(ComposeDraftViewModel.Bcc), string.Empty) ||
                    !ApplyRestoreField(nameof(ComposeDraftViewModel.Subject), string.Empty) ||
                    !ApplyRestoreField(nameof(ComposeDraftViewModel.Body), string.Empty) ||
                    !ApplyRestoreMutation(ForwardComposerMutationExpectation.ClearAttachments(),
                        () => attachmentOwner.Clear(), 1)) return false;
                // An unmatched recovered sender remains visible but cannot be
                // sent until the user deliberately chooses a valid identity.
                var recoveredIdentity = FindRecoveredComposerIdentity(recovery.From, recovery.RecipientDefaults);
                if (!ApplyRestoreIdentity(recoveredIdentity) ||
                    !ApplyRestoreField(nameof(ComposeDraftViewModel.From), recovery.From) ||
                    !ApplyRestoreField(nameof(ComposeDraftViewModel.To), recovery.To) ||
                    !ApplyRestoreField(nameof(ComposeDraftViewModel.Cc), recovery.Cc) ||
                    !ApplyRestoreField(nameof(ComposeDraftViewModel.Bcc), recovery.Bcc) ||
                    !ApplyRestoreField(nameof(ComposeDraftViewModel.Subject), recovery.Subject) ||
                    !ApplyRestoreField(nameof(ComposeDraftViewModel.Body), recovery.Body)) return false;
                var restoredDefaults = (recovery.RecipientDefaults ??
                    ComposerRecipientDefaultsState.Unproven(recovery.Cc, recovery.Bcc)) with { RequiresReview = true };
                if (!ApplyRestoreMutation(ForwardComposerMutationExpectation.RecipientDefaults(restoredDefaults),
                        () => _ = Composer.TrySetRecipientDefaultsOwned(restoredDefaults, IsCurrentRestore), 1)) return false;
                foreach (var attachment in preparedAttachments)
                    if (!ApplyRestoreMutation(
                            ForwardComposerMutationExpectation.AddAttachment(attachment, attachmentOwner.Count + 1),
                            () => attachmentOwner.Add(attachment), 1)) return false;
                if (Composer.From != recovery.From || Composer.To != recovery.To ||
                    Composer.Cc != recovery.Cc || Composer.Bcc != recovery.Bcc ||
                    Composer.Subject != recovery.Subject || Composer.Body != recovery.Body ||
                    !preparedAttachments.All(attachmentOwner.Contains) ||
                    !ApplyRestoreOpen()) return false;
                mutationCompleted = true;
            }
            finally
            {
                try { EndComposerRecoverySaveSuppression(suppression); }
                finally { if (managed is not null) Interlocked.Decrement(ref replyPreparationMutationDepth); }
            }
        }
        finally
        {
            if (mutationStarted && !mutationCompleted && OwnsRestoredIdentity())
            {
                // Keep the original record as the authority. A later ordinary
                // edit must not CAS this partial editor over its full bytes.
                if (managed is null) composerRecoveryConflict = true;
                else _ = TrySetComposerRecoveryConflictOwned(true, OwnsRestoredIdentity);
            }
            // Add can throw after a collection callback inserts the item. Only
            // copies absent from the editor are unadopted and safe to clear.
            foreach (var attachment in preparedAttachments)
                if (!attachmentOwner.Contains(attachment))
                    CryptographicOperations.ZeroMemory(attachment.Content);
            if (mutationStarted && !mutationCompleted && OwnsRestoredIdentity())
                NotifyComposerSubmissionChanged();
            if (mutationStarted && !mutationCompleted && OwnsEditor() &&
                statusAssignmentsBeforeMutation == Interlocked.Read(ref forwardStatusAssignmentVersion))
            {
                var recoveryNoticeBefore = Interlocked.Read(ref composerRecoveryStatusAssignmentVersion);
                ComposerRecoveryStatus = "Recovery restore stopped after changing this draft. Review its contents and recovery before continuing.";
                if (OwnsEditor() &&
                    Interlocked.Read(ref composerRecoveryStatusAssignmentVersion) == recoveryNoticeBefore + 1 &&
                    statusAssignmentsBeforeMutation == Interlocked.Read(ref forwardStatusAssignmentVersion))
                    _ = SetStatusText("Recovery restore stopped; review this draft", assignment =>
                        assignment == statusAssignmentsBeforeMutation + 1 &&
                        OwnsEditor() &&
                        Interlocked.Read(ref composerRecoveryStatusAssignmentVersion) == recoveryNoticeBefore + 1);
            }
        }

        if (!mutationCompleted || !IsCurrentRestore()) return false;
        if (managed is not null)
        {
            // No second refresh, identity rotation, implicit save, provider
            // action or unjoined suggestion task follows this exact result.
            managed.EditorCurrent = IsCurrentRestore;
            return true;
        }
        var restoredStamp = composerPublicationSession.CaptureStamp();
        if (blockedAttachments != 0)
            AddAudit("TAPAL", "Recovered attachment blocked", "Recovered attachments rejected by safety review");
        if (!IsCurrentRestore() || !composerPublicationSession.IsCurrent(restoredStamp)) return false;
        var successNoticeBefore = Interlocked.Read(ref composerRecoveryStatusAssignmentVersion);
        ComposerRecoveryStatus = composerRecoveredFromSendCollision
            ? "Restored this draft with a new ID. An outgoing operation may contain the same message; review outgoing mail before sending."
            : blockedAttachments == 0
                ? $"Restored unsent draft from {recovery.UpdatedAtUtc.ToLocalTime():MMM d, HH:mm}."
                : $"Restored unsent draft from {recovery.UpdatedAtUtc.ToLocalTime():MMM d, HH:mm}; {CountPhrase(blockedAttachments, "blocked attachment was", "blocked attachments were")} removed.";
        if (!IsCurrentRestore() || !composerPublicationSession.IsCurrent(restoredStamp) ||
            Interlocked.Read(ref composerRecoveryStatusAssignmentVersion) != successNoticeBefore + 1) return false;
        var restoredHeadline = composerRecoveredFromSendCollision
            ? "Recovered draft needs outgoing-mail review"
            : blockedAttachments == 0
                ? "Recovered unsent draft"
                : "Recovered draft with blocked attachments removed";
        if (!SetStatusText(restoredHeadline, assignment =>
                assignment == statusAssignmentsBeforeMutation + 1 &&
                OwnsEditor() &&
                ownedForwardVersion == Interlocked.Read(ref forwardPreparationVersion) &&
                composerPublicationSession.IsCurrent(restoredStamp) &&
                Interlocked.Read(ref composerRecoveryStatusAssignmentVersion) == successNoticeBefore + 1)) return false;
        if (!OwnsEditor() || ownedForwardVersion != Interlocked.Read(ref forwardPreparationVersion) ||
            !composerPublicationSession.IsCurrent(restoredStamp) ||
            Interlocked.Read(ref composerRecoveryStatusAssignmentVersion) != successNoticeBefore + 1 ||
            Interlocked.Read(ref forwardStatusAssignmentVersion) != statusAssignmentsBeforeMutation + 1) return false;
        AddAudit("TAPAL", "Composer draft restored", "One unsent draft restored");
        if (!OwnsEditor() || ownedForwardVersion != Interlocked.Read(ref forwardPreparationVersion) ||
            !composerPublicationSession.IsCurrent(restoredStamp)) return false;
        NotifyComposerReadinessChanged();
        if (!OwnsEditor() || ownedForwardVersion != Interlocked.Read(ref forwardPreparationVersion) ||
            !composerPublicationSession.IsCurrent(restoredStamp)) return false;
        _ = RefreshRecipientSuggestionsAsync(
            CancellationToken.None,
            () => OwnsRestoredIdentity() && IsComposerEditable &&
                  restoreAttempt == Interlocked.Read(ref composerRestoreAttemptVersion));
        if (!OwnsEditor() || ownedForwardVersion != Interlocked.Read(ref forwardPreparationVersion) ||
            !composerPublicationSession.IsCurrent(restoredStamp)) return false;
        _ = PersistComposerRecoveryAsync(CancellationToken.None);
        return true;
    }
}
