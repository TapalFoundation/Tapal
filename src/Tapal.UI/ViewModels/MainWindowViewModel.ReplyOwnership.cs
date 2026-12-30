using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed record ReplyPreparationAdmission(
        long Attempt,
        MailReaderAdmissionWitness ReaderAdmission,
        VerifiedMailReaderReceipt Reader,
        MessageDetailViewModel Detail,
        DateTimeOffset SourceDate,
        bool SourceHasKnownDate,
        AccountNodeViewModel OriginalAccount,
        string OriginalAccountIncarnationId,
        ComposerIdentityViewModel? SelectedIdentityAtAdmission,
        long SelectedIdentityIntent,
        ComposerIdentityViewModel Identity,
        string From,
        string[] OwnAddresses,
        long ForwardVersion,
        long ComposerEditRevision,
        long RecoveryEpoch,
        string RecoveryId,
        long ComposerOpenIntent,
        bool ComposerWasOpen,
        long StatusVersion,
        AiDraftApprovalAttempt? AiApproval = null);

    private sealed record PreparedReplyDraft(
        string From, string To, string Cc, string Subject, string Body);

    private long replyPreparationIntentRevision;
    private int replyPreparationMutationDepth;
    private long isComposerOpenIntentRevision;
    private string? replyPreparationHeldRecoveryId;

    private bool IsReplyPreparationNotificationHeld =>
        string.Equals(replyPreparationHeldRecoveryId, composerRecoveryId,
            StringComparison.Ordinal);

    // The ordinary property remains bindable. An explicit equal choice still
    // retires an older Reply whose open transition is paused in a callback.
    public bool IsComposerOpen
    {
        get => isComposerOpen;
        set => _ = TrySetIsComposerOpenOwned(value, static () => true);
    }

    private bool TrySetIsComposerOpenOwned(bool value, Func<bool> owns)
    {
        ArgumentNullException.ThrowIfNull(owns);
        var intent = Interlocked.Increment(ref isComposerOpenIntentRevision);
        bool Current() => intent == Interlocked.Read(ref isComposerOpenIntentRevision) && owns();
        if (!Current()) return false;
        if (isComposerOpen == value) return Current();
        OnPropertyChanging(nameof(IsComposerOpen));
        if (!Current()) return false;
        isComposerOpen = value;
        Exception? firstFailure = null;
        try { OnIsComposerOpenChanged(value); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            firstFailure = error;
        }
        // A same-value nested choice emits no event of its own. The stored
        // current value still owes its raw field notification, even if the
        // old command's intent was superseded inside the derived hook.
        if (isComposerOpen == value)
        {
            try { OnPropertyChanged(nameof(IsComposerOpen)); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                firstFailure ??= error;
            }
        }
        if (firstFailure is not null) ExceptionDispatchInfo.Capture(firstFailure).Throw();
        return Current() && isComposerOpen == value;
    }

    private ReplyPreparationAdmission? CaptureReplyPreparation(
        long attempt, long forwardVersion, long statusVersion,
        out string? heldReason, string action = "Reply",
        AiDraftApprovalAttempt? aiApproval = null)
    {
        heldReason = null;
        if (disposed || mailContentActorHandoffUnavailable ||
            statusPresentationActor is { IsCurrentActor: false } ||
            CaptureCurrentVerifiedMailReader() is not
                { Completion.Kind: MailReaderCompletionKind.VerifiedContent } reader ||
            reader.Completion.Row is null ||
            string.IsNullOrWhiteSpace(reader.Completion.Row.Summary.LocalIncarnationToken) ||
            !ReferenceEquals(reader.Completion.VerifiedDetail, SelectedMessageDetail))
        {
            heldReason = $"{action} held. Refresh and verify the original message before preparing a draft.";
            return null;
        }

        var row = reader.Completion.Row;
        var matchingAccounts = Accounts.Where(account =>
                !account.IsUnified &&
                string.Equals(account.Id, row.AccountId, StringComparison.Ordinal))
            .Take(2).ToArray();
        if (matchingAccounts.Length != 1 ||
            string.IsNullOrWhiteSpace(matchingAccounts[0].AccountIncarnationId))
        {
            heldReason = $"{action} held. Verify the original account before choosing its sending identity; your current draft was kept.";
            return null;
        }
        var originalAccount = matchingAccounts[0];
        var originalIncarnation = originalAccount.AccountIncarnationId!;
        var accountIdentity = SelectedComposerIdentity is { CanSend: true } current &&
            string.Equals(current.AccountId, row.AccountId,
                StringComparison.Ordinal) &&
            string.Equals(current.AccountIncarnationId, originalIncarnation,
                StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(current.EmailAddress)
                ? current
                : ComposerIdentities.FirstOrDefault(identity =>
                    identity.CanSend && string.Equals(identity.AccountId,
                        row.AccountId, StringComparison.Ordinal) &&
                    string.Equals(identity.AccountIncarnationId,
                        originalIncarnation, StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(identity.EmailAddress));
        if (accountIdentity is null)
        {
            heldReason = $"{action} held. Add a send-capable identity for the original message's account; the current draft was kept.";
            return null;
        }
        if (!IsComposerEditable || composerRecoveryConflict ||
            pendingComposerSendIntent is not null || IsComposerSendReviewOpen ||
            forwardComposerMutationExpectation is not null)
        {
            heldReason = $"{action} held. Review the current composer or its recovery state before preparing a new draft.";
            return null;
        }

        var self = Accounts.Select(account => MailAddressIdentity.Normalize(account.Address))
            .Concat(ComposerIdentities.Select(identity =>
                MailAddressIdentity.Normalize(identity.EmailAddress)))
            .Append(MailAddressIdentity.Normalize(accountIdentity.EmailAddress))
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var admission = new ReplyPreparationAdmission(
            attempt, CaptureMailReaderAdmissionWitness(), reader,
            SelectedMessageDetail, row.Summary.Date, row.Summary.HasKnownDate,
            originalAccount, originalIncarnation,
            SelectedComposerIdentity,
            Interlocked.Read(ref selectedComposerIdentityIntentRevision),
            accountIdentity, accountIdentity.EmailAddress,
            self, forwardVersion, Composer.EditRevision, composerRecoveryEpoch,
            composerRecoveryId, Interlocked.Read(ref isComposerOpenIntentRevision),
            IsComposerOpen, statusVersion, aiApproval);
        if (OwnsReplyPreparationBeforeReset(admission)) return admission;
        heldReason = $"{action} held because the original message or current draft changed before preparation began.";
        return null;
    }

    private bool OwnsReplyOriginalAccount(ReplyPreparationAdmission admission)
    {
        // The account list is public and callback-observable. Preserve the
        // unique original-node proof after every publication callback, not
        // just before the local read began.
        var matches = Accounts.Where(account => !account.IsUnified &&
                string.Equals(account.Id,
                    admission.ReaderAdmission.RowAccountId, StringComparison.Ordinal))
            .Take(2).ToArray();
        return matches.Length == 1 &&
            ReferenceEquals(matches[0], admission.OriginalAccount) &&
            string.Equals(matches[0].AccountIncarnationId,
                admission.OriginalAccountIncarnationId, StringComparison.Ordinal);
    }

    private bool OwnsReplyPreparationSource(ReplyPreparationAdmission admission) =>
        !disposed && !mailContentActorHandoffUnavailable &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        Interlocked.Read(ref replyPreparationIntentRevision) == admission.Attempt &&
        Interlocked.Read(ref forwardPreparationVersion) == admission.ForwardVersion &&
        (admission.AiApproval is null ||
            (OwnsAiDraftApproval(admission.AiApproval) &&
             MatchesAiDraftApprovalSource(admission.AiApproval.Approval, admission))) &&
        OwnsMailReaderAdmissionWitness(admission.ReaderAdmission) &&
        ReferenceEquals(CaptureCurrentVerifiedMailReader(), admission.Reader) &&
        ReferenceEquals(SelectedMessageDetail, admission.Detail) &&
        ReferenceEquals(admission.Reader.Completion.VerifiedDetail, admission.Detail) &&
        OwnsReplyOriginalAccount(admission) &&
        ComposerIdentities.Contains(admission.Identity) &&
        admission.Identity.CanSend &&
        string.Equals(admission.Identity.AccountId,
            admission.OriginalAccount.Id, StringComparison.Ordinal) &&
        string.Equals(admission.Identity.AccountIncarnationId,
            admission.OriginalAccountIncarnationId, StringComparison.Ordinal) &&
        string.Equals(admission.Identity.EmailAddress, admission.From,
            StringComparison.Ordinal);

    private bool OwnsReplyPreparationBeforeReset(ReplyPreparationAdmission admission) =>
        OwnsReplyPreparationSource(admission) && IsComposerEditable &&
        !composerRecoveryConflict && pendingComposerSendIntent is null &&
        !IsComposerSendReviewOpen &&
        Composer.EditRevision == admission.ComposerEditRevision &&
        composerRecoveryEpoch == admission.RecoveryEpoch &&
        composerRecoveryId == admission.RecoveryId &&
        ReferenceEquals(SelectedComposerIdentity,
            admission.SelectedIdentityAtAdmission) &&
        Interlocked.Read(ref selectedComposerIdentityIntentRevision) ==
            admission.SelectedIdentityIntent &&
        Interlocked.Read(ref isComposerOpenIntentRevision) ==
            admission.ComposerOpenIntent &&
        IsComposerOpen == admission.ComposerWasOpen;

    private async Task PrepareReplyFromVerifiedReaderAsync(
        bool replyAll, AiDraftApprovalAttempt? aiApproval = null)
    {
        if (disposed || statusPresentationActor is { IsCurrentActor: false } ||
            (aiApproval is not null && !OwnsAiDraftApproval(aiApproval))) return;
        var attempt = Interlocked.Increment(ref replyPreparationIntentRevision);
        var forwardVersion = Interlocked.Increment(ref forwardPreparationVersion);
        var statusVersion = Interlocked.Read(ref forwardStatusAssignmentVersion);
        replyPreparationProducers.RevokeCurrent();
        var admission = CaptureReplyPreparation(
            attempt, forwardVersion, statusVersion, out var heldReason,
            action: aiApproval is null ? "Reply" : "Assistant draft",
            aiApproval: aiApproval);
        if (admission is null)
        {
            if (heldReason is not null && !disposed &&
                Interlocked.Read(ref replyPreparationIntentRevision) == attempt &&
                Interlocked.Read(ref forwardStatusAssignmentVersion) == statusVersion)
                _ = SetStatusText(heldReason,
                    version => version == statusVersion + 1 &&
                        Interlocked.Read(ref replyPreparationIntentRevision) == attempt &&
                        Interlocked.Read(ref forwardPreparationVersion) == forwardVersion &&
                        (aiApproval is null || OwnsAiDraftApproval(aiApproval)));
            return;
        }
        var start = replyPreparationProducers.TryStartLatest(
            flight => RunReplyPreparationAsync(admission, replyAll, flight));
        if (start.Admission != FilesPageProducerAdmission.Accepted ||
            start.Producer is null)
        {
            if (OwnsReplyPreparationBeforeReset(admission) &&
                Interlocked.Read(ref forwardStatusAssignmentVersion) == statusVersion)
                _ = SetStatusText("Reply held while earlier message reads settle. Try again; your current draft was kept.",
                    version => version == statusVersion + 1 &&
                        OwnsReplyPreparationBeforeReset(admission));
            return;
        }
        await start.Producer.ConfigureAwait(false);
    }

    private async Task RunReplyPreparationAsync(
        ReplyPreparationAdmission admission, bool replyAll,
        FilesPageProducerCoordinator.Flight flight)
    {
        if (!flight.IsCurrent || admission.ReaderAdmission.RowMessageId is not { } messageId)
            return;
        MailMessage? message;
        try
        {
            message = await queryService.ReadMessageAsync(messageId, flight.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (flight.Token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Reply read held: {error.GetType().Name}");
            await ReportReplyPreparationHoldAsync(
                admission, flight,
                "Reply held because the original message could not be read. Your draft was kept.")
                .ConfigureAwait(false);
            return;
        }
        if (!flight.IsCurrent || message is null || !message.HasUsableProjection ||
            !string.Equals(message.Summary.AccountId,
                admission.ReaderAdmission.RowAccountId, StringComparison.Ordinal) ||
            !string.Equals(message.Summary.Id,
                admission.ReaderAdmission.RowMessageId, StringComparison.Ordinal) ||
            !string.Equals(message.Summary.LocalIncarnationToken,
                admission.ReaderAdmission.RowLocalIncarnationToken,
                StringComparison.Ordinal) ||
            !MatchesReplyReaderSource(message, admission))
        {
            await ReportReplyPreparationHoldAsync(
                admission, flight,
                "Reply held because the original message content changed or is unavailable. Your draft was kept.")
                .ConfigureAwait(false);
            return;
        }

        PreparedReplyDraft? prepared;
        try { prepared = PrepareReplyDraft(message, admission, replyAll); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Reply draft preflight held: {error.GetType().Name}");
            prepared = null;
        }
        if (prepared is null)
        {
            await ReportReplyPreparationHoldAsync(
                admission, flight,
                "Reply held because the original content or resulting draft did not pass local review. Your draft was kept.")
                .ConfigureAwait(false);
            return;
        }
        Task? recoverySave = null;
        Exception? publicationFailure = null;
        Exception? recoveryFailure = null;
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(
                () => admission.AiApproval is null
                    ? ApplyPreparedReplyOnActor(admission, prepared, flight, replyAll,
                        save => recoverySave = save)
                    : ApplyAiApprovedReplyOnActor(admission, prepared, flight,
                        save => recoverySave = save),
                flight.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // The actor may already have started the original recovery Task.
            // Retain the genuine publication failure, then join that Task even
            // after cancellation or a disposition-notification failure.
            publicationFailure = error;
        }
        try
        {
            if (recoverySave is not null)
                await recoverySave.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            recoveryFailure = error;
        }
        var firstFailure = publicationFailure ?? recoveryFailure;
        if (firstFailure is not null &&
            (publicationFailure is OutOfMemoryException || recoveryFailure is OutOfMemoryException))
            ExceptionDispatchInfo.Capture(firstFailure).Throw();
        if (publicationFailure is not null &&
            !(publicationFailure is OperationCanceledException && flight.Token.IsCancellationRequested))
            Debug.WriteLine($"Reply publication held: {publicationFailure.GetType().Name}");
        if (recoveryFailure is not null)
            Debug.WriteLine($"Reply recovery held: {recoveryFailure.GetType().Name}");
    }

    private static bool MatchesReplyReaderSource(
        MailMessage message, ReplyPreparationAdmission admission)
    {
        var summary = message.Summary;
        var detail = admission.Detail;
        if (!string.Equals(summary.From, detail.From, StringComparison.Ordinal) ||
            !string.Equals(summary.Subject, detail.Subject, StringComparison.Ordinal) ||
            summary.Date != admission.SourceDate ||
            summary.HasKnownDate != admission.SourceHasKnownDate ||
            !string.Equals(string.Join(", ", summary.To), detail.To,
                StringComparison.Ordinal) ||
            !string.Equals(string.Join(", ", summary.Cc), detail.Cc,
                StringComparison.Ordinal) ||
            !string.Equals(message.PlainTextBody, detail.PlainTextBody,
                StringComparison.Ordinal)) return false;
        if (!string.IsNullOrWhiteSpace(message.PlainTextBody)) return true;
        return !detail.HtmlDisplayLimited &&
            SafeHtmlRenderer.TryToSafeDisplayText(message.HtmlBody,
                out var currentSafeHtml) &&
            string.Equals(currentSafeHtml, detail.SafeHtmlText,
                StringComparison.Ordinal);
    }

    private static PreparedReplyDraft? PrepareReplyDraft(
        MailMessage message, ReplyPreparationAdmission admission, bool replyAll)
    {
        var summary = message.Summary;
        var body = message.PlainTextBody;
        if (admission.AiApproval is { } approval &&
            !MatchesReplyReaderSource(message, approval.Approval.Source.Original))
            return null;
        if (string.IsNullOrWhiteSpace(body) &&
            !SafeHtmlRenderer.TryToSafeDisplayText(message.HtmlBody, out body))
            return null;
        if (summary.From.Length > DraftRequestCapture.MaximumOrdinaryCharacters ||
            summary.Subject.Length > DraftRequestCapture.MaximumOrdinaryCharacters - 4 ||
            body.Length > DraftRequestCapture.MaximumTextCharacters -
                Math.Min(summary.From.Length + 128,
                    DraftRequestCapture.MaximumTextCharacters))
            return null;
        var date = summary.HasKnownDate
            ? summary.Date.LocalDateTime.ToString("g") : "an unknown date";
        var to = summary.From;
        var cc = string.Empty;
        if (replyAll)
        {
            var seen = admission.OwnAddresses.ToHashSet(StringComparer.OrdinalIgnoreCase);
            string[] NewRecipients(IEnumerable<string> addresses) => addresses
                .Select(MailAddressIdentity.Normalize)
                .Where(address => !string.IsNullOrWhiteSpace(address) && seen.Add(address))
                .ToArray();
            to = string.Join(", ", NewRecipients(new[] { summary.From }.Concat(summary.To)));
            cc = string.Join(", ", NewRecipients(summary.Cc));
        }
        var subject = admission.AiApproval?.Approval.Subject ??
            PrefixSubject("Re:", summary.Subject);
        var quotedBody = admission.AiApproval?.Approval.Body ??
            $"\n\nOn {date}, {summary.From} wrote:\n{body}";
        if (to.Length > DraftRequestCapture.MaximumOrdinaryCharacters ||
            cc.Length > DraftRequestCapture.MaximumOrdinaryCharacters ||
            subject.Length > DraftRequestCapture.MaximumOrdinaryCharacters ||
            quotedBody.Length > DraftRequestCapture.MaximumTextCharacters ||
            (long)admission.From.Length + to.Length + cc.Length +
                subject.Length + quotedBody.Length >
                    DraftRequestCapture.MaximumTextCharacters)
            return null;
        var preview = new ComposeDraftViewModel
        {
            From = admission.From, To = to, Cc = cc,
            Subject = subject, Body = quotedBody
        };
        using var checkedDraft = ComposerDraftSaveCapture.Capture(
            preview, CancellationToken.None);
        return new(admission.From, to, cc, subject, quotedBody);
    }

    private async Task ReportReplyPreparationHoldAsync(
        ReplyPreparationAdmission admission,
        FilesPageProducerCoordinator.Flight flight, string detail)
    {
        if (!flight.IsCurrent) return;
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!flight.IsCurrent ||
                    !OwnsReplyPreparationBeforeReset(admission) ||
                    Interlocked.Read(ref forwardStatusAssignmentVersion) !=
                        admission.StatusVersion) return false;
                return SetStatusText(detail, version =>
                    version == admission.StatusVersion + 1 &&
                    flight.IsCurrent &&
                    OwnsReplyPreparationBeforeReset(admission));
            }, flight.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Reply hold notice unavailable: {error.GetType().Name}");
        }
    }

    private bool ApplyPreparedReplyOnActor(
        ReplyPreparationAdmission admission, PreparedReplyDraft prepared,
        FilesPageProducerCoordinator.Flight flight, bool replyAll,
        Action<Task> retainRecoverySave,
        Action<Func<bool>>? retainCompletedOwnership = null)
    {
        if (!flight.IsCurrent || !OwnsReplyPreparationBeforeReset(admission))
            return false;
        var resetStarted = false;
        var draftComplete = false;
        var resetEpoch = 0L;
        string? resetId = null;
        var noticeVersion = 0L;
        var expectedEdit = 0L;
        var expectedOpenIntent = admission.ComposerOpenIntent;
        var expectedIdentity = admission.SelectedIdentityAtAdmission;
        var expectedIdentityIntent = admission.SelectedIdentityIntent;
        var suppression = 0L;
        string? readyHeadline = null;
        var readyHeadlineVersion = 0L;
        bool SameDraft() => !disposed &&
            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
            resetId is not null && composerRecoveryEpoch == resetEpoch &&
            composerRecoveryId == resetId;
        bool OwnsDraft() => SameDraft() && flight.IsCurrent &&
            OwnsReplyPreparationSource(admission) &&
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
            // A field event can fault after storage but before all bindings
            // observe it. Preserve recovery writes, yet refuse Send until a
            // distinct new-draft identity replaces this partial editor.
            replyPreparationHeldRecoveryId = resetId;
            var predecessorRetained =
                composerReplacementPredecessor is { IsRetired: false } ||
                uncertainComposerSubmission is not null;
            // A partial replacement must not CAS over the previous complete
            // recovery. With no prior active record, its own editor can be
            // saved by the joined recovery producer below.
            if (predecessorRetained) composerRecoveryConflict = true;
            try { NotifyComposerSubmissionChanged(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Partial reply eligibility held: {error.GetType().Name}");
            }
            try
            {
                _ = TrySetComposerRecoveryStatusOwned(
                    predecessorRetained
                        ? "Reply setup stopped after changing this draft. It cannot be sent. The previous recovery was kept; restore or discard that record before continuing."
                        : "Reply setup stopped after changing this draft. It cannot be sent; review it and start a new draft. Local recovery will attempt to retain this partial editor.",
                    noticeVersion, SameDraft);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Partial reply notice held: {error.GetType().Name}");
            }
            if (readyHeadline is not null &&
                Interlocked.Read(ref forwardStatusAssignmentVersion) ==
                    readyHeadlineVersion &&
                string.Equals(StatusText, readyHeadline, StringComparison.Ordinal))
            {
                try
                {
                    _ = SetStatusText("Reply draft changed during setup; review it before sending",
                        version => version == readyHeadlineVersion + 1 &&
                            SameDraft());
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    Debug.WriteLine($"Partial reply headline held: {error.GetType().Name}");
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
        try
        {
            Interlocked.Increment(ref replyPreparationMutationDepth);
            // The editor can already contain recipients when its Open or
            // first field callback runs. Every send/save admission must be
            // held until all five fields and their notifications settle.
            NotifyComposerSubmissionChanged();
            // An equal-value editor choice in the eligibility callback still
            // advances V5 EditRevision. The reset's phase owner must not be
            // allowed to reinterpret that newer intent as its own clear.
            if (!OwnsReplyPreparationBeforeReset(admission)) return false;
            bool OwnsResetCaller() => flight.IsCurrent &&
                OwnsReplyPreparationSource(admission) && IsComposerEditable &&
                !composerRecoveryConflict && pendingComposerSendIntent is null &&
                !IsComposerSendReviewOpen &&
                ReferenceEquals(SelectedComposerIdentity,
                    admission.SelectedIdentityAtAdmission) &&
                Interlocked.Read(ref selectedComposerIdentityIntentRevision) ==
                    admission.SelectedIdentityIntent &&
                Interlocked.Read(ref isComposerOpenIntentRevision) ==
                    admission.ComposerOpenIntent;
            var resetExpectation =
                ForwardComposerMutationExpectation.Reset(Composer);
            if (forwardComposerMutationExpectation is not null) return false;
            forwardComposerMutationExpectation = resetExpectation;
            // No callback occurs between this reservation and V5 Reset. A
            // newer ComposeNew from the eligibility notification above does
            // not become this Reply's partial-draft identity in finally.
            resetStarted = true;
            bool resetSucceeded;
            try { resetSucceeded = ResetComposerForNewDraft(OwnsResetCaller); }
            finally
            {
                if (ReferenceEquals(forwardComposerMutationExpectation,
                        resetExpectation)) forwardComposerMutationExpectation = null;
            }
            if (!resetSucceeded) return false;
            resetEpoch = composerRecoveryEpoch;
            resetId = composerRecoveryId;
            noticeVersion = Interlocked.Read(ref composerRecoveryStatusAssignmentVersion);
            expectedEdit = Composer.EditRevision;
            if (resetEpoch != admission.RecoveryEpoch + 1 ||
                !OwnsDraft() || Composer.Attachments.Count != 0 ||
                Composer.To.Length != 0 || Composer.Cc.Length != 0 ||
                Composer.Bcc.Length != 0 || Composer.Subject.Length != 0 ||
                Composer.Body.Length != 0)
                return false;
            suppression = BeginComposerRecoverySaveSuppression();
            // Reset removed the old body's inserted signature. An identity
            // change for this new Reply must not splice old signature bytes
            // into the newly prepared quote; From is set by the owned field
            // step below after selection is verified.
            if (!OwnsDraft()) return false;
            composerInsertedSignature = null;
            var identityExpectation =
                ForwardComposerMutationExpectation.SelectIdentity(admission.Identity);
            if (forwardComposerMutationExpectation is not null) return false;
            forwardComposerMutationExpectation = identityExpectation;
            var nextIdentityIntent = checked(expectedIdentityIntent + 1);
            bool OwnsIdentityTransition() => SameDraft() && flight.IsCurrent &&
                OwnsReplyPreparationSource(admission) &&
                IsComposerEditable && !composerRecoveryConflict &&
                pendingComposerSendIntent is null && !IsComposerSendReviewOpen &&
                Composer.EditRevision == expectedEdit &&
                Interlocked.Read(ref selectedComposerIdentityIntentRevision) ==
                    nextIdentityIntent &&
                (ReferenceEquals(SelectedComposerIdentity, expectedIdentity) ||
                 ReferenceEquals(SelectedComposerIdentity, admission.Identity)) &&
                Interlocked.Read(ref isComposerOpenIntentRevision) ==
                    expectedOpenIntent;
            bool identitySelected;
            try
            {
                identitySelected = TrySetSelectedComposerIdentityOwned(
                    admission.Identity, OwnsIdentityTransition,
                    deferFromToCaller: true);
            }
            finally
            {
                if (ReferenceEquals(forwardComposerMutationExpectation,
                        identityExpectation))
                    forwardComposerMutationExpectation = null;
            }
            if (!identitySelected) return false;
            expectedIdentity = admission.Identity;
            expectedIdentityIntent = nextIdentityIntent;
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
            if (!OwnsDraft() || !IsComposerOpen) return false;
            if (!SetText(nameof(ComposeDraftViewModel.From), prepared.From,
                    Composer.TrySetFromOwned) ||
                !SetText(nameof(ComposeDraftViewModel.To), prepared.To,
                    Composer.TrySetToOwned) ||
                !SetText(nameof(ComposeDraftViewModel.Cc), prepared.Cc,
                    Composer.TrySetCcOwned) ||
                !SetText(nameof(ComposeDraftViewModel.Subject), prepared.Subject,
                    Composer.TrySetSubjectOwned) ||
                !SetText(nameof(ComposeDraftViewModel.Body), prepared.Body,
                    Composer.TrySetBodyOwned))
                return false;
            if (!OwnsDraft() || !IsComposerOpen ||
                !string.Equals(Composer.From, prepared.From, StringComparison.Ordinal) ||
                !string.Equals(Composer.To, prepared.To, StringComparison.Ordinal) ||
                !string.Equals(Composer.Cc, prepared.Cc, StringComparison.Ordinal) ||
                !string.Equals(Composer.Subject, prepared.Subject, StringComparison.Ordinal) ||
                !string.Equals(Composer.Body, prepared.Body, StringComparison.Ordinal))
                return false;
            if (!ApplyPreparedComposerRecipientDefaults(admission.Identity, OwnsDraft, SetText,
                    () => expectedEdit = checked(expectedEdit + 1))) return false;
            readyHeadline = replyAll ? "Reply all draft ready" : "Reply draft ready";
            readyHeadlineVersion = admission.StatusVersion + 1;
            if (Interlocked.Read(ref forwardStatusAssignmentVersion) ==
                admission.StatusVersion)
                _ = SetStatusText(readyHeadline,
                    version => version == admission.StatusVersion + 1 &&
                        OwnsDraft());
            draftComplete = OwnsDraft();
            if (draftComplete) retainCompletedOwnership?.Invoke(OwnsDraft);
            return draftComplete;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Reply draft publication held: {error.GetType().Name}");
            return false;
        }
        finally
        {
            if (suppression != 0) EndComposerRecoverySaveSuppression(suppression);
            // V5 Reset can return false after it has already advanced the
            // recovery identity. Retain that exact partial draft as held too;
            // its own reset warning may have been interrupted by a callback.
            if (resetStarted && resetId is null &&
                composerRecoveryEpoch == admission.RecoveryEpoch + 1)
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
                Debug.WriteLine($"Reply eligibility completion held: {error.GetType().Name}");
                if (SameDraft())
                {
                    replyPreparationHeldRecoveryId = resetId;
                    try
                    {
                        _ = TrySetComposerRecoveryStatusOwned(
                            "Reply draft setup finished, but its send eligibility could not be published. Start a new draft before sending this one.",
                            completionNoticeVersion, SameDraft);
                        NotifyComposerSubmissionChanged();
                    }
                    catch (Exception replayError) when (
                        replayError is not OutOfMemoryException)
                    {
                        Debug.WriteLine($"Reply eligibility replay held: {replayError.GetType().Name}");
                    }
                }
            }
            if (resetId is not null && SameDraft())
                retainRecoverySave(PersistComposerRecoveryAsync(CancellationToken.None));
        }
    }
}
