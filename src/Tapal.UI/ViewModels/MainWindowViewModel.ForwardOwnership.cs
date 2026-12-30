using System.Diagnostics;
using System.Security.Cryptography;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Core.Security;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed record ForwardPreparationAdmission(
        ReplyPreparationAdmission Source,
        AttachmentMetadata[] OriginalAttachments);

    private sealed record PreparedForwardText(string From, string Subject, string Body);

    private sealed class PreparedForwardAttachment(ComposerAttachmentViewModel item)
    {
        internal ComposerAttachmentViewModel Item { get; } = item;
        // Once Add is attempted, a callback may observe/copy the buffer even
        // if it removes the row or throws before Add returns. Only untouched
        // private preparation buffers may be zeroed by this producer.
        internal bool ContentMayHaveEscaped { get; set; }
    }

    private bool OwnsForwardPreparationSource(ForwardPreparationAdmission admission)
    {
        if (!OwnsReplyPreparationSource(admission.Source) ||
            admission.Source.Detail.Attachments.Count !=
                admission.OriginalAttachments.Length) return false;
        for (var index = 0; index < admission.OriginalAttachments.Length; index++)
            if (admission.Source.Detail.Attachments[index] is not
                    { Attachment: { } current } ||
                !ReferenceEquals(current,
                    admission.OriginalAttachments[index])) return false;
        return true;
    }

    private bool OwnsForwardPreparationBeforeReset(ForwardPreparationAdmission admission) =>
        OwnsForwardPreparationSource(admission) &&
        OwnsReplyPreparationBeforeReset(admission.Source);

    private async Task PrepareForwardFromVerifiedReaderAsync(
        CancellationToken cancellationToken)
    {
        if (disposed || cancellationToken.IsCancellationRequested ||
            statusPresentationActor is { IsCurrentActor: false }) return;
        // Reply and Forward share the original-message draft intent and finite
        // producer. Either user action retires the other's pending local read.
        var attempt = Interlocked.Increment(ref replyPreparationIntentRevision);
        var forwardVersion = Interlocked.Increment(ref forwardPreparationVersion);
        var statusVersion = Interlocked.Read(ref forwardStatusAssignmentVersion);
        replyPreparationProducers.RevokeCurrent();
        var source = CaptureReplyPreparation(
            attempt, forwardVersion, statusVersion, out var heldReason, "Forward");
        if (source is null)
        {
            if (heldReason is not null && !disposed &&
                Interlocked.Read(ref replyPreparationIntentRevision) == attempt &&
                Interlocked.Read(ref forwardPreparationVersion) == forwardVersion &&
                Interlocked.Read(ref forwardStatusAssignmentVersion) == statusVersion)
                _ = SetStatusText(heldReason,
                    version => version == statusVersion + 1 &&
                        Interlocked.Read(ref replyPreparationIntentRevision) == attempt &&
                        Interlocked.Read(ref forwardPreparationVersion) == forwardVersion);
            return;
        }
        if (source.Detail.Attachments.Count >
            DraftRequestCapture.MaximumAttachments)
        {
            ReportForwardAdmissionHold(source, statusVersion,
                "Forward held because the original message exceeds one draft's attachment count. Your current draft was kept.");
            return;
        }
        // The verified detail is actor-owned here. Its exact attachment rows
        // are observed before any query or callback can reinterpret the source.
        var attachments = new AttachmentMetadata[source.Detail.Attachments.Count];
        for (var index = 0; index < attachments.Length; index++)
        {
            if (source.Detail.Attachments[index] is not
                { Attachment: { } metadata })
            {
                ReportForwardAdmissionHold(source, statusVersion,
                    "Forward held because the original attachment list is incomplete. Your current draft was kept.");
                return;
            }
            if (!IsOriginalForwardAttachmentRowToken(
                    metadata.AttachmentRowIncarnationToken))
            {
                ReportForwardAdmissionHold(source, statusVersion,
                    "Forward held because the original attachment lifetime cannot be verified. Refresh the reader; your current draft was kept.");
                return;
            }
            attachments[index] = metadata;
        }
        var admission = new ForwardPreparationAdmission(source, attachments);
        if (!OwnsForwardPreparationBeforeReset(admission)) return;
        var start = replyPreparationProducers.TryStartLatest(
            flight => RunForwardPreparationAsync(admission, flight,
                cancellationToken));
        if (start.Admission != FilesPageProducerAdmission.Accepted ||
            start.Producer is null)
        {
            ReportForwardAdmissionHold(source, statusVersion,
                "Forward held while earlier message reads settle. Try again; your current draft was kept.");
            return;
        }
        await start.Producer.ConfigureAwait(false);
    }

    private void ReportForwardAdmissionHold(
        ReplyPreparationAdmission source, long statusVersion, string detail)
    {
        if (OwnsReplyPreparationBeforeReset(source) &&
            Interlocked.Read(ref forwardStatusAssignmentVersion) == statusVersion)
            _ = SetStatusText(detail, version =>
                version == statusVersion + 1 &&
                OwnsReplyPreparationBeforeReset(source));
    }

    private async Task ReportForwardReadHoldAsync(
        ForwardPreparationAdmission admission,
        FilesPageProducerCoordinator.Flight flight, string detail)
    {
        if (!flight.IsCurrent) return;
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!flight.IsCurrent ||
                    !OwnsForwardPreparationBeforeReset(admission) ||
                    Interlocked.Read(ref forwardStatusAssignmentVersion) !=
                        admission.Source.StatusVersion) return false;
                return SetStatusText(detail, version =>
                    version == admission.Source.StatusVersion + 1 &&
                    flight.IsCurrent &&
                    OwnsForwardPreparationBeforeReset(admission));
            }, flight.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Forward hold notice unavailable: {error.GetType().Name}");
        }
    }

    private async Task RunForwardPreparationAsync(
        ForwardPreparationAdmission admission,
        FilesPageProducerCoordinator.Flight flight,
        CancellationToken cancellationToken)
    {
        using var cancellation = cancellationToken.Register(
            () => replyPreparationProducers.RevokeCurrentIf(flight));
        var preparedAttachments = new List<PreparedForwardAttachment>();
        Task? recoverySave = null;
        try
        {
            if (!flight.IsCurrent ||
                admission.Source.ReaderAdmission.RowMessageId is not { } messageId)
                return;
            var message = await queryService.ReadMessageAsync(messageId, flight.Token)
                .ConfigureAwait(false);
            if (!flight.IsCurrent) return;
            if (message is null || !message.HasUsableProjection ||
                !string.Equals(message.Summary.AccountId,
                    admission.Source.ReaderAdmission.RowAccountId,
                    StringComparison.Ordinal) ||
                !string.Equals(message.Summary.Id,
                    admission.Source.ReaderAdmission.RowMessageId,
                    StringComparison.Ordinal) ||
                !string.Equals(message.Summary.LocalIncarnationToken,
                    admission.Source.ReaderAdmission.RowLocalIncarnationToken,
                    StringComparison.Ordinal) ||
                !MatchesReplyReaderSource(message, admission.Source) ||
                !MatchesOriginalForwardAttachments(message, admission))
            {
                await ReportForwardReadHoldAsync(admission, flight,
                    "Forward held because the original message or attachments changed. Your current draft was kept.")
                    .ConfigureAwait(false);
                return;
            }
            if (!TryPrepareForwardText(message, admission, out var prepared,
                    out var heldReason))
            {
                await ReportForwardReadHoldAsync(admission, flight, heldReason)
                    .ConfigureAwait(false);
                return;
            }
            var actualBytes = 0L;
            foreach (var attachment in admission.OriginalAttachments)
            {
                var bytes = await localStore.ReadAttachmentBytesForOriginalMessageAsync(
                    attachment,
                    admission.Source.ReaderAdmission.RowMessageId!,
                    admission.Source.ReaderAdmission.RowAccountId!,
                    admission.Source.OriginalAccountIncarnationId,
                    admission.Source.ReaderAdmission.RowLocalIncarnationToken!,
                    DraftRequestCapture.MaximumAttachmentBytes,
                    flight.Token).ConfigureAwait(false);
                if (bytes is null)
                {
                    await ReportForwardReadHoldAsync(admission, flight,
                        $"Forward held because {attachment.FileName} is unavailable locally. Your current draft was kept.")
                        .ConfigureAwait(false);
                    return;
                }
                try
                {
                    if (!flight.IsCurrent) return;
                    if (bytes.LongLength > DraftRequestCapture.MaximumAttachmentBytes ||
                        bytes.LongLength >
                            DraftRequestCapture.MaximumAggregateAttachmentBytes - actualBytes ||
                        bytes.LongLength != attachment.SizeBytes ||
                        !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)),
                            attachment.ContentHash,
                            StringComparison.OrdinalIgnoreCase) ||
                        !TryInspectComposerAttachment(attachment.FileName,
                            attachment.ContentType, bytes, out _))
                    {
                        await ReportForwardReadHoldAsync(admission, flight,
                            $"Forward held because {attachment.FileName} failed the local byte or safety check. Your current draft was kept.")
                            .ConfigureAwait(false);
                        return;
                    }
                    var item = new ComposerAttachmentViewModel(
                        attachment.FileName, attachment.ContentType, bytes,
                        RemoveComposerAttachment);
                    preparedAttachments.Add(new PreparedForwardAttachment(item));
                    actualBytes += bytes.LongLength;
                    bytes = null; // The prepared item now owns this buffer.
                }
                finally
                {
                    if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
                }
            }
            if (!flight.IsCurrent) return;
            _ = await PublishMailContentRefreshProjectionAsync(() =>
                ApplyPreparedForwardOnActor(admission, prepared!,
                    preparedAttachments, flight,
                    save => recoverySave = save), flight.Token)
                .ConfigureAwait(false);
            if (recoverySave is not null)
                await recoverySave.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (flight.Token.IsCancellationRequested ||
            cancellationToken.IsCancellationRequested)
        {
            // The actor records any already-mutated partial draft.
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Forward preparation held: {error.GetType().Name}");
            await ReportForwardReadHoldAsync(admission, flight,
                "Forward held because the original content or attachment bytes could not be read. Your current draft was kept.")
                .ConfigureAwait(false);
        }
        finally
        {
            foreach (var attachment in preparedAttachments)
                if (!attachment.ContentMayHaveEscaped)
                    CryptographicOperations.ZeroMemory(attachment.Item.Content);
        }
    }

    private static bool MatchesOriginalForwardAttachments(
        MailMessage message, ForwardPreparationAdmission admission)
    {
        var original = admission.OriginalAttachments;
        if ((message.Summary.HasAttachments && original.Length == 0) ||
            message.Attachments.Count != original.Length) return false;
        for (var index = 0; index < original.Length; index++)
            if (original[index] is null || message.Attachments[index] is null ||
                !Equals(message.Attachments[index], original[index])) return false;
        return true;
    }

    private static bool IsDraftAttachmentReference(string? value)
    {
        if (value is null || value.Length == 0 ||
            value.Length > DraftRequestCapture.MaximumReferenceCharacters ||
            string.IsNullOrWhiteSpace(value)) return false;
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsLowSurrogate(value[index])) return false;
            if (char.IsHighSurrogate(value[index]) &&
                (++index >= value.Length || !char.IsLowSurrogate(value[index])))
                return false;
        }
        return true;
    }

    private static bool IsOriginalForwardAttachmentRowToken(string? token) =>
        token is { Length: 32 } && token.All(static character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool TryPrepareForwardText(
        MailMessage message, ForwardPreparationAdmission admission,
        out PreparedForwardText? prepared, out string heldReason)
    {
        prepared = null;
        heldReason = "Forward held because original content exceeded local draft limits. Your current draft was kept.";
        var metadataBytes = 0L;
        var referenceCharacters = 0L;
        foreach (var attachment in admission.OriginalAttachments)
        {
            if (!IsDraftAttachmentReference(attachment.FileName) ||
                !IsDraftAttachmentReference(attachment.ContentType) ||
                AttachmentOpenPolicy.HighProfileDefault.Evaluate(attachment) !=
                    AttachmentOpenDecision.AllowWithConfirmation ||
                attachment.SizeBytes < 0 ||
                attachment.SizeBytes > DraftRequestCapture.MaximumAttachmentBytes ||
                attachment.SizeBytes >
                    DraftRequestCapture.MaximumAggregateAttachmentBytes - metadataBytes)
            {
                heldReason = $"Forward held because {attachment.FileName} exceeds the local metadata or safety rules. Your current draft was kept.";
                return false;
            }
            metadataBytes += attachment.SizeBytes;
            referenceCharacters += attachment.FileName.Length + attachment.ContentType.Length;
        }
        var body = message.PlainTextBody;
        if (string.IsNullOrWhiteSpace(body) &&
            !SafeHtmlRenderer.TryToSafeDisplayText(message.HtmlBody, out body))
        {
            heldReason = "Forward held because the original HTML cannot be quoted safely. Your current draft was kept.";
            return false;
        }
        var originalSubject = message.Summary.Subject;
        var originalFrom = message.Summary.From;
        var from = admission.Source.From;
        var subjectCharacters = (long)originalSubject.Length +
            (originalSubject.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase)
                ? 0 : "Fwd: ".Length);
        var bodyCharacters = (long)"\n\nForwarded message:\nFrom: ".Length +
            originalFrom.Length + "\nSubject: ".Length + originalSubject.Length +
            "\n\n".Length + body.Length;
        if (subjectCharacters > DraftRequestCapture.MaximumOrdinaryCharacters ||
            from.Length > DraftRequestCapture.MaximumOrdinaryCharacters ||
            bodyCharacters > DraftRequestCapture.MaximumTextCharacters ||
            (long)from.Length + subjectCharacters + bodyCharacters +
                referenceCharacters + 32 > DraftRequestCapture.MaximumTextCharacters)
            return false;
        var subject = PrefixSubject("Fwd:", originalSubject);
        var quoted = $"\n\nForwarded message:\nFrom: {originalFrom}\nSubject: {originalSubject}\n\n{body}";
        var preview = new ComposeDraftViewModel
        {
            From = from, Subject = subject, Body = quoted
        };
        foreach (var attachment in admission.OriginalAttachments)
            preview.Attachments.Add(new ComposerAttachmentViewModel(
                attachment.FileName, attachment.ContentType, []));
        try
        {
            using var captured = ComposerDraftSaveCapture.Capture(
                preview, CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        prepared = new PreparedForwardText(from, subject, quoted);
        return true;
    }

    private bool ApplyPreparedForwardOnActor(
        ForwardPreparationAdmission admission, PreparedForwardText prepared,
        IReadOnlyList<PreparedForwardAttachment> attachments,
        FilesPageProducerCoordinator.Flight flight,
        Action<Task> retainRecoverySave)
    {
        if (!flight.IsCurrent || !OwnsForwardPreparationBeforeReset(admission))
            return false;
        var source = admission.Source;
        var resetStarted = false;
        var draftComplete = false;
        var resetEpoch = 0L;
        string? resetId = null;
        var noticeVersion = 0L;
        var expectedEdit = 0L;
        var expectedOpenIntent = source.ComposerOpenIntent;
        var expectedIdentity = source.SelectedIdentityAtAdmission;
        var expectedIdentityIntent = source.SelectedIdentityIntent;
        var suppression = 0L;
        string? readyHeadline = null;
        var readyHeadlineVersion = 0L;
        bool SameDraft() => !disposed &&
            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
            resetId is not null && composerRecoveryEpoch == resetEpoch &&
            composerRecoveryId == resetId;
        bool OwnsDraft() => SameDraft() && flight.IsCurrent &&
            OwnsForwardPreparationSource(admission) &&
            IsComposerEditable && !composerRecoveryConflict &&
            pendingComposerSendIntent is null && !IsComposerSendReviewOpen &&
            Composer.EditRevision == expectedEdit &&
            ReferenceEquals(SelectedComposerIdentity, expectedIdentity) &&
            Interlocked.Read(ref selectedComposerIdentityIntentRevision) ==
                expectedIdentityIntent &&
            Interlocked.Read(ref isComposerOpenIntentRevision) == expectedOpenIntent;
        void ReportPartial()
        {
            if (!resetStarted || draftComplete || !SameDraft()) return;
            replyPreparationHeldRecoveryId = resetId;
            var predecessorRetained =
                composerReplacementPredecessor is { IsRetired: false } ||
                uncertainComposerSubmission is not null;
            if (predecessorRetained) composerRecoveryConflict = true;
            try { NotifyComposerSubmissionChanged(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Partial forward eligibility held: {error.GetType().Name}");
            }
            try
            {
                _ = TrySetComposerRecoveryStatusOwned(
                    predecessorRetained
                        ? "Forward setup stopped after changing this draft. It cannot be sent. The previous recovery was kept; restore or discard that record before continuing."
                        : "Forward setup stopped after changing this draft. It cannot be sent; review it and start a new draft. Local recovery will attempt to retain this partial editor.",
                    noticeVersion, SameDraft);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Partial forward notice held: {error.GetType().Name}");
            }
            if (readyHeadline is not null &&
                Interlocked.Read(ref forwardStatusAssignmentVersion) ==
                    readyHeadlineVersion &&
                string.Equals(StatusText, readyHeadline, StringComparison.Ordinal))
            {
                try
                {
                    _ = SetStatusText(
                        "Forward draft changed during setup; review it before sending",
                        version => version == readyHeadlineVersion + 1 &&
                            SameDraft());
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    Debug.WriteLine($"Partial forward headline held: {error.GetType().Name}");
                }
            }
        }
        bool SetText(string property, string value,
            Func<string, Func<bool>, bool> setter)
        {
            if (!OwnsDraft() || forwardComposerMutationExpectation is not null)
                return false;
            expectedEdit = checked(expectedEdit + 1);
            var expectation = ForwardComposerMutationExpectation.Field(property, value);
            forwardComposerMutationExpectation = expectation;
            try { return setter(value, OwnsDraft) && OwnsDraft(); }
            finally
            {
                if (ReferenceEquals(forwardComposerMutationExpectation, expectation))
                    forwardComposerMutationExpectation = null;
            }
        }
        bool AddAttachment(PreparedForwardAttachment attachment)
        {
            if (!OwnsDraft() || forwardComposerMutationExpectation is not null)
                return false;
            var item = attachment.Item;
            var expectedCount = Composer.Attachments.Count + 1;
            expectedEdit = checked(expectedEdit + 1);
            var expectation = ForwardComposerMutationExpectation.AddAttachment(
                item, expectedCount);
            forwardComposerMutationExpectation = expectation;
            attachment.ContentMayHaveEscaped = true;
            try { Composer.Attachments.Add(item); }
            finally
            {
                if (ReferenceEquals(forwardComposerMutationExpectation, expectation))
                    forwardComposerMutationExpectation = null;
            }
            return Composer.Attachments.Contains(item) && OwnsDraft() &&
                Composer.Attachments.Count == expectedCount;
        }
        try
        {
            Interlocked.Increment(ref replyPreparationMutationDepth);
            NotifyComposerSubmissionChanged();
            if (!OwnsForwardPreparationBeforeReset(admission)) return false;
            bool OwnsResetCaller() => flight.IsCurrent &&
                OwnsForwardPreparationSource(admission) && IsComposerEditable &&
                !composerRecoveryConflict && pendingComposerSendIntent is null &&
                !IsComposerSendReviewOpen &&
                ReferenceEquals(SelectedComposerIdentity,
                    source.SelectedIdentityAtAdmission) &&
                Interlocked.Read(ref selectedComposerIdentityIntentRevision) ==
                    source.SelectedIdentityIntent &&
                Interlocked.Read(ref isComposerOpenIntentRevision) ==
                    source.ComposerOpenIntent;
            var resetExpectation =
                ForwardComposerMutationExpectation.Reset(Composer);
            if (forwardComposerMutationExpectation is not null) return false;
            forwardComposerMutationExpectation = resetExpectation;
            resetStarted = true;
            bool resetSucceeded;
            try { resetSucceeded = ResetComposerForNewDraft(OwnsResetCaller); }
            finally
            {
                if (ReferenceEquals(forwardComposerMutationExpectation,
                        resetExpectation))
                    forwardComposerMutationExpectation = null;
            }
            if (!resetSucceeded) return false;
            resetEpoch = composerRecoveryEpoch;
            resetId = composerRecoveryId;
            noticeVersion = Interlocked.Read(
                ref composerRecoveryStatusAssignmentVersion);
            expectedEdit = Composer.EditRevision;
            if (resetEpoch != source.RecoveryEpoch + 1 || !OwnsDraft() ||
                Composer.Attachments.Count != 0 || Composer.To.Length != 0 ||
                Composer.Cc.Length != 0 || Composer.Bcc.Length != 0 ||
                Composer.Subject.Length != 0 || Composer.Body.Length != 0)
                return false;
            suppression = BeginComposerRecoverySaveSuppression();
            if (!OwnsDraft()) return false;
            composerInsertedSignature = null;
            var identityExpectation =
                ForwardComposerMutationExpectation.SelectIdentity(source.Identity);
            if (forwardComposerMutationExpectation is not null) return false;
            forwardComposerMutationExpectation = identityExpectation;
            var nextIdentityIntent = checked(expectedIdentityIntent + 1);
            bool OwnsIdentityTransition() => SameDraft() && flight.IsCurrent &&
                OwnsForwardPreparationSource(admission) &&
                IsComposerEditable && !composerRecoveryConflict &&
                pendingComposerSendIntent is null && !IsComposerSendReviewOpen &&
                Composer.EditRevision == expectedEdit &&
                Interlocked.Read(ref selectedComposerIdentityIntentRevision) ==
                    nextIdentityIntent &&
                (ReferenceEquals(SelectedComposerIdentity, expectedIdentity) ||
                 ReferenceEquals(SelectedComposerIdentity, source.Identity)) &&
                Interlocked.Read(ref isComposerOpenIntentRevision) ==
                    expectedOpenIntent;
            bool identitySelected;
            try
            {
                identitySelected = TrySetSelectedComposerIdentityOwned(
                    source.Identity, OwnsIdentityTransition,
                    deferFromToCaller: true);
            }
            finally
            {
                if (ReferenceEquals(forwardComposerMutationExpectation,
                        identityExpectation))
                    forwardComposerMutationExpectation = null;
            }
            if (!identitySelected) return false;
            expectedIdentity = source.Identity;
            expectedIdentityIntent = nextIdentityIntent;
            if (!OwnsDraft() ||
                !SetText(nameof(ComposeDraftViewModel.From), prepared.From,
                    Composer.TrySetFromOwned) ||
                !SetText(nameof(ComposeDraftViewModel.Subject), prepared.Subject,
                    Composer.TrySetSubjectOwned) ||
                !SetText(nameof(ComposeDraftViewModel.Body), prepared.Body,
                    Composer.TrySetBodyOwned))
                return false;
            foreach (var attachment in attachments)
                if (!AddAttachment(attachment)) return false;
            if (!OwnsDraft()) return false;
            var largeCount = attachments.Count(item => item.Item.IsLarge);
            if (!TrySetComposerAttachmentSafetyNoticeOwned(
                    BuildComposerAttachmentSafetyNotice(largeCount, 0, 0, 0),
                    OwnsDraft)) return false;
            if (!OwnsDraft()) return false;
            var openExpectation = ForwardComposerMutationExpectation.Open();
            if (forwardComposerMutationExpectation is not null) return false;
            forwardComposerMutationExpectation = openExpectation;
            expectedOpenIntent = checked(expectedOpenIntent + 1);
            try
            {
                if (!TrySetIsComposerOpenOwned(true, OwnsDraft)) return false;
            }
            finally
            {
                if (ReferenceEquals(forwardComposerMutationExpectation,
                        openExpectation)) forwardComposerMutationExpectation = null;
            }
            if (!OwnsDraft() || !IsComposerOpen ||
                !string.Equals(Composer.From, prepared.From,
                    StringComparison.Ordinal) ||
                !string.Equals(Composer.Subject, prepared.Subject,
                    StringComparison.Ordinal) ||
                !string.Equals(Composer.Body, prepared.Body,
                    StringComparison.Ordinal) ||
                Composer.To.Length != 0 || Composer.Cc.Length != 0 ||
                Composer.Bcc.Length != 0 ||
                Composer.Attachments.Count != attachments.Count ||
                attachments.Any(item => !Composer.Attachments.Contains(item.Item)))
                return false;
            if (!ApplyPreparedComposerRecipientDefaults(source.Identity, OwnsDraft, SetText,
                    () => expectedEdit = checked(expectedEdit + 1))) return false;
            readyHeadline = "Forward draft ready";
            readyHeadlineVersion = source.StatusVersion + 1;
            if (Interlocked.Read(ref forwardStatusAssignmentVersion) ==
                source.StatusVersion)
                _ = SetStatusText(readyHeadline,
                    version => version == source.StatusVersion + 1 &&
                        OwnsDraft());
            draftComplete = OwnsDraft();
            return draftComplete;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Forward draft publication held: {error.GetType().Name}");
            return false;
        }
        finally
        {
            if (suppression != 0) EndComposerRecoverySaveSuppression(suppression);
            if (resetStarted && resetId is null &&
                composerRecoveryEpoch == source.RecoveryEpoch + 1)
            {
                resetEpoch = composerRecoveryEpoch;
                resetId = composerRecoveryId;
                noticeVersion = Interlocked.Read(
                    ref composerRecoveryStatusAssignmentVersion);
            }
            ReportPartial();
            Interlocked.Decrement(ref replyPreparationMutationDepth);
            var completionNoticeVersion = Interlocked.Read(
                ref composerRecoveryStatusAssignmentVersion);
            try { NotifyComposerSubmissionChanged(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Forward eligibility completion held: {error.GetType().Name}");
                if (SameDraft())
                {
                    replyPreparationHeldRecoveryId = resetId;
                    try
                    {
                        _ = TrySetComposerRecoveryStatusOwned(
                            "Forward draft setup finished, but send eligibility could not be published. Start a new draft before sending this one.",
                            completionNoticeVersion, SameDraft);
                        NotifyComposerSubmissionChanged();
                    }
                    catch (Exception replayError) when (
                        replayError is not OutOfMemoryException)
                    {
                        Debug.WriteLine($"Forward eligibility replay held: {replayError.GetType().Name}");
                    }
                }
            }
            if (resetId is not null && SameDraft())
                retainRecoverySave(PersistComposerRecoveryAsync(
                    CancellationToken.None));
        }
    }
}
