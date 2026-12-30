using CommunityToolkit.Mvvm.Input;
using System.Globalization;
using System.Text;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // One original intent survives persistence, publication and cleanup uncertainty.
    // A new editor or a fresh ID is never a retry of this request.
    private sealed class ComposerDraftPublicationSession(
        ComposerRecoverySnapshot marker, ComposerRecoverySnapshot? expected, bool mayPrepare,
        IDraftPublicationCreationSelection? selection = null)
    {
        internal ComposerRecoverySnapshot Marker { get; set; } = marker;
        internal IDraftPublicationCreationSelection? Selection { get; } = selection;
        internal ComposerRecoverySnapshot? Expected { get; } = expected;
        internal bool MayPrepare { get; } = mayPrepare;
        internal DraftPublicationIdentity? BoundIdentity { get; set; }
        internal DraftPublicationResult? Acknowledgement { get; set; }
        internal bool CancellationAcknowledged { get; set; }
    }

    // This receipt belongs to the existing draft command. It does not admit
    // persistence or a second refresh, and never adopts a later caller's intent.
    private sealed class DraftPublicationPresentationOwner(
        StatusPresentationActorBinding? actor, SelectedAccountFlight account,
        long accountIntent, ComposerPublicationStamp stamp, long editorRevision,
        ComposerIdentityViewModel? identity, long identityIntent,
        long headlineRevision, long noticeRevision,
        ComposerDraftPublicationSession? session)
    {
        internal readonly StatusPresentationActorBinding? Actor = actor;
        internal readonly SelectedAccountFlight Account = account;
        internal readonly long AccountIntent = accountIntent;
        internal ComposerPublicationStamp Stamp = stamp;
        internal readonly long EditorRevision = editorRevision;
        internal readonly ComposerIdentityViewModel? Identity = identity;
        internal readonly long IdentityIntent = identityIntent;
        internal long HeadlineRevision = headlineRevision;
        internal long NoticeRevision = noticeRevision;
        internal ComposerDraftPublicationSession? Session = session;
        internal bool Retired;
        internal bool PresentationHeld;
    }

    private DraftPublicationPresentationOwner CaptureDraftPublicationPresentation(
        ComposerDraftPublicationSession? session = null)
    {
        if (statusPresentationActor is { IsCurrentActor: false })
            throw new StatusPresentationAffinityException();
        return new(statusPresentationActor, CaptureSelectedAccountFlight(),
            selectedAccountSelectionIntentRevision, composerPublicationSession.CaptureStamp(),
            Composer.EditRevision, selectedComposerIdentity, selectedComposerIdentityIntentRevision,
            Interlocked.Read(ref forwardStatusAssignmentVersion),
            Interlocked.Read(ref composerRecoveryStatusAssignmentVersion), session);
    }

    private bool OwnsOriginalDraftRecovery(DraftPublicationPresentationOwner owner) =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        ReferenceEquals(statusPresentationActor, owner.Actor) &&
        (owner.Actor is null || owner.Actor.IsCurrentActor) &&
        composerPublicationSession.IsCurrent(owner.Stamp) &&
        Composer.EditRevision == owner.EditorRevision &&
        ReferenceEquals(selectedComposerIdentity, owner.Identity) &&
        selectedComposerIdentityIntentRevision == owner.IdentityIntent &&
        ReferenceEquals(composerDraftPublication, owner.Retired ? null : owner.Session);

    private bool OwnsOriginalDraftPresentation(DraftPublicationPresentationOwner owner) =>
        !owner.PresentationHeld && OwnsOriginalDraftRecovery(owner) &&
        OwnsSelectedAccountFlight(owner.Account) &&
        selectedAccountSelectionIntentRevision == owner.AccountIntent;

    private bool TrySetOriginalDraftHeadline(
        DraftPublicationPresentationOwner owner, string text)
    {
        var previous = owner.HeadlineRevision;
        var proposed = unchecked(previous + 1);
        var admitted = false;
        bool Owns(long assignment)
        {
            if (assignment != proposed || !OwnsOriginalDraftPresentation(owner)) return false;
            var current = Interlocked.Read(ref forwardStatusAssignmentVersion);
            if (current == proposed) admitted = true;
            else if (current != previous || admitted) return false;
            return true;
        }
        if (Interlocked.Read(ref forwardStatusAssignmentVersion) != previous) return false;
        try { return SetStatusText(text, Owns); }
        finally { if (admitted) owner.HeadlineRevision = proposed; }
    }

    private bool TrySetOriginalDraftNotice(
        DraftPublicationPresentationOwner owner, string text)
    {
        var previous = owner.NoticeRevision;
        var proposed = unchecked(previous + 1);
        var initialProbe = true;
        var admitted = false;
        bool Owns()
        {
            if (!OwnsOriginalDraftPresentation(owner)) return false;
            var current = Interlocked.Read(ref composerRecoveryStatusAssignmentVersion);
            if (initialProbe)
            {
                initialProbe = false;
                return current == previous;
            }
            if (current == proposed) admitted = true;
            else if (current != previous || admitted) return false;
            return true;
        }
        try { return TrySetComposerRecoveryStatusOwned(text, previous, Owns); }
        finally { if (admitted) owner.NoticeRevision = proposed; }
    }

    private async Task<bool> PresentDraftPublicationOwnedAsync(
        DraftPublicationPresentationOwner owner, string text, bool headlineOnly = false)
    {
        try
        {
            return await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!OwnsOriginalDraftPresentation(owner)) return false;
                if (!headlineOnly)
                {
                    // Retain only this exact marker before observable fields.
                    if (!owner.Retired && owner.Session is { } session)
                        pendingComposerRecoverySnapshot = session.Marker;
                    if (!TrySetHasComposerRecoveryOwned(!owner.Retired,
                            () => OwnsOriginalDraftPresentation(owner))) return false;
                    if (!TrySetOriginalDraftNotice(owner, text)) return false;
                    if (!TrySetComposerRecoveryUpdatedAtUtcOwned(owner.Retired
                            ? null : owner.Session?.Marker.UpdatedAtUtc,
                            () => OwnsOriginalDraftPresentation(owner))) return false;
                }
                return TrySetOriginalDraftHeadline(owner, text);
            }, CancellationToken.None);
        }
        catch
        {
            // A callback fault is not permission to retry an uncertain field
            // publication or to relabel a newer draft in the outer catch.
            owner.PresentationHeld = true;
            throw;
        }
    }

    private Task<bool> NotifyOriginalDraftPublicationAsync(
        DraftPublicationPresentationOwner owner) =>
        PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!OwnsOriginalDraftRecovery(owner)) return false;
            NotifyDraftPublicationChanged(() => OwnsOriginalDraftRecovery(owner));
            return OwnsOriginalDraftRecovery(owner);
        }, CancellationToken.None);

    private async Task<bool> FinishOriginalDraftPublicationCommandAsync(
        DraftPublicationPresentationOwner owner)
    {
        try
        {
            return await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!ReferenceEquals(statusPresentationActor, owner.Actor) ||
                    (owner.Actor is not null && !owner.Actor.IsCurrentActor)) return false;
                // The original Busy gate excluded another admitted draft command.
                // Release it before notifying; a callback may then admit B,
                // which stops the remainder of this older notification.
                composerDraftPublicationBusy = false;
                if (!OwnsOriginalDraftRecovery(owner)) return false;
                bool Current() => !composerDraftPublicationBusy && OwnsOriginalDraftRecovery(owner);
                NotifyDraftPublicationChanged(Current);
                return Current();
            }, CancellationToken.None);
        }
        catch (Exception error)
        {
            ReportDraftPublicationPresentationHold(error);
            return false;
        }
    }

    private static void ReportDraftPublicationPresentationHold(Exception error)
    {
        try { System.Diagnostics.Debug.WriteLine($"Draft presentation held: {error.GetType().Name}"); }
        catch (Exception diagnosticError) when (diagnosticError is not OutOfMemoryException) { }
    }

    private ComposerDraftPublicationSession? composerDraftPublication;
    private volatile bool composerDraftPublicationBusy;
    private bool isPreparedDraftReviewOpen;
    private string preparedDraftReviewText = string.Empty;
    private ComposerRecoverySnapshot? preparedDraftReviewMarker;
    public bool IsPreparedDraftReviewOpen
    {
        get => isPreparedDraftReviewOpen;
        private set => SetProperty(ref isPreparedDraftReviewOpen, value);
    }
    public string PreparedDraftReviewText
    {
        get => preparedDraftReviewText;
        private set => SetProperty(ref preparedDraftReviewText, value);
    }
    public bool HasPreparedDraftRecovery => composerDraftPublication is not null ||
        composerRecoveryState is { IsRetired: false, PreparedDraft: not null } ||
        pendingComposerRecoverySnapshot is { IsRetired: false, PreparedDraft: not null };
    public bool CanReviewDraftPublication => !disposed && !composerDraftPublicationBusy && !composerPreparingSend && HasPreparedDraftRecovery;
    public bool CanContinueDraftPublication => AllowsAppEffect(TapalAppEffect.ProviderMailChanges) && CanReviewDraftPublication;
    private bool IsDraftPublicationLocked => composerDraftPublicationBusy || HasPreparedDraftRecovery;
    public string DraftPublicationReviewSummary
    {
        get
        {
            var marker = composerDraftPublication?.Marker ??
                (composerRecoveryState is { IsRetired: false, PreparedDraft: not null } current ? current : pendingComposerRecoverySnapshot);
            if (marker?.PreparedDraft is not { } original) return string.Empty;
            var length = Math.Min(marker.Subject.Length, 160);
            if (length > 0 && length < marker.Subject.Length && char.IsHighSurrogate(marker.Subject[length - 1])) length--;
            var subject = length == 0 ? "(No subject)" : marker.Subject[..length] + (length < marker.Subject.Length ? "…" : string.Empty);
            var schedule = original.Operation.AvailableAt is { } at ? $" Scheduled for {at.ToLocalTime():MMM d, HH:mm}." : string.Empty;
            return $"Original draft: {subject}.{schedule} Review original shows its complete retained content without changing the save request.";
        }
    }

    private void NotifyDraftPublicationChanged(Func<bool>? continuation = null)
    {
        if (continuation?.Invoke() == false) return;
        var current = composerDraftPublication?.Marker ??
            (composerRecoveryState is { IsRetired: false, PreparedDraft: not null } recovered ? recovered :
                pendingComposerRecoverySnapshot);
        if (preparedDraftReviewMarker is not null && !SameDraftMarker(current, preparedDraftReviewMarker))
            ClearPreparedDraftReview(continuation);
        if (disposed || continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasPreparedDraftRecovery));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(DraftPublicationReviewSummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanReviewDraftPublication));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanContinueDraftPublication));
        if (continuation?.Invoke() == false) return;
        CheckDraftPublicationCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        ContinueDraftPublicationCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        ReviewPreparedDraftCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanExportPreparedDraftRecovery));
        if (continuation?.Invoke() == false) return;
        NotifyComposerSubmissionChanged(continuation);
        if (continuation?.Invoke() == false) return;
        NotifyComposerRecoveryVisibilityChanged(continuation);
    }

    private ComposerDraftPublicationSession? CaptureDraftPublicationSession()
    {
        if (composerDraftPublication is not null)
        { pendingComposerRecoverySnapshot = composerDraftPublication.Marker; return composerDraftPublication; }
        var marker = composerRecoveryState is { IsRetired: false, PreparedDraft: not null } current ? current :
            pendingComposerRecoverySnapshot is { IsRetired: false, PreparedDraft: not null } pending ? pending : null;
        if (marker is null) return null;
        pendingComposerRecoverySnapshot = marker;
        SetComposerDraftPublication(new(marker, null, mayPrepare: false));
        return composerDraftPublication;
    }

    private void SetComposerDraftPublication(ComposerDraftPublicationSession? next)
    {
        var previous = composerDraftPublication;
        composerDraftPublication = next;
        if (previous is not null && !ReferenceEquals(previous, next))
        {
            RetireDisplacedComposerSnapshotAttachments(previous.Expected);
            RetireDisplacedComposerSnapshotAttachments(previous.Marker);
        }
    }

    [RelayCommand(CanExecute = nameof(CanReviewDraftPublication))]
    private async Task ReviewPreparedDraftAsync()
    {
        ComposerRecoverySnapshot marker;
        await composerRecoveryGate.WaitAsync();
        try
        {
            if (!CanReviewDraftPublication || CaptureDraftPublicationSession() is not { } session) return;
            marker = session.Marker;
            // Supported older prepared-draft markers remain authenticated
            // history; raising the current format must not hide their Review.
            if (marker.IsRetired || marker.SchemaVersion is not (2 or 3 or 4 or 5 or ComposerRecoveryService.CurrentSchemaVersion) ||
                marker.PreparedDraft is null) return;
        }
        finally { composerRecoveryGate.Release(); }

        try
        {
            // Decode the immutable captured operation off the UI thread. The
            // disposable owner never enters the bound view model.
            var text = await Task.Run(() => BuildPreparedDraftReviewText(marker), CancellationToken.None);
            if (disposed || !CanReviewDraftPublication ||
                CaptureDraftPublicationSession() is not { } current ||
                !SameDraftMarker(current.Marker, marker)) return;
            preparedDraftReviewMarker = marker;
            PreparedDraftReviewText = text;
            IsPreparedDraftReviewOpen = true;
            StatusText = "The original prepared draft is open for read-only review.";
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ClearPreparedDraftReview();
            StatusText = "The retained draft could not be decoded for review. Its original save request was kept.";
            System.Diagnostics.Debug.WriteLine($"Prepared draft review held: {error.GetType().Name}");
        }
    }

    [RelayCommand]
    private void ClosePreparedDraftReview()
    {
        ClearPreparedDraftReview();
    }

    private void ClearPreparedDraftReview(Func<bool>? continuation = null)
    {
        if (continuation is null)
        {
            preparedDraftReviewMarker = null;
            IsPreparedDraftReviewOpen = false;
            PreparedDraftReviewText = string.Empty;
            return;
        }
        bool Current() => continuation();
        if (!Current()) return;
        preparedDraftReviewMarker = null;
        if (isPreparedDraftReviewOpen)
        {
            OnPropertyChanging(nameof(IsPreparedDraftReviewOpen));
            if (!Current()) return;
            isPreparedDraftReviewOpen = false;
            OnPropertyChanged(nameof(IsPreparedDraftReviewOpen));
            if (!Current()) return;
        }
        if (preparedDraftReviewText.Length != 0)
        {
            OnPropertyChanging(nameof(PreparedDraftReviewText));
            if (!Current()) return;
            preparedDraftReviewText = string.Empty;
            OnPropertyChanged(nameof(PreparedDraftReviewText));
        }
    }


    private static string BuildPreparedDraftReviewText(ComposerRecoverySnapshot marker)
    {
        var original = marker.PreparedDraft ?? throw new InvalidOperationException("The prepared draft is unavailable.");
        using var decoded = PreparedDraftPayload.Decode(original.Operation, original.DraftFolderId);
        var request = decoded.Payload.Draft;
        var output = new StringBuilder();
        output.Append("From: ").AppendLine(request.From);
        output.Append("To: ").AppendLine(string.Join(", ", request.To));
        output.Append("Cc: ").AppendLine(string.Join(", ", request.Cc));
        output.Append("Bcc: ").AppendLine(string.Join(", ", request.Bcc));
        output.Append("Subject: ").AppendLine(request.Subject);
        output.Append("Requested: ").AppendLine(original.Operation.CreatedAt.ToLocalTime().ToString("f", CultureInfo.CurrentCulture));
        if (original.Operation.AvailableAt is { } scheduled)
            output.Append("Scheduled: ").AppendLine(scheduled.ToLocalTime().ToString("f", CultureInfo.CurrentCulture));
        output.Append("Attachments: ").AppendLine(request.Attachments.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var attachment in request.Attachments)
            output.Append("• ").Append(attachment.FileName).Append(" — ")
                .Append(attachment.ContentType).Append(" — ")
                .Append(attachment.Content.Length.ToString(CultureInfo.InvariantCulture)).AppendLine(" bytes");
        output.AppendLine().AppendLine("Plain-text body:").AppendLine(request.PlainTextBody);
        if (request.HtmlBody is not null)
            output.AppendLine().AppendLine("HTML body (source):").AppendLine(request.HtmlBody);
        output.AppendLine().Append("Attachment contents are included in Save private copy (.eml). This review does not publish, discard or edit the original request.");
        return output.ToString();
    }

    private void PresentDraftPublication(string text)
    {
        if (disposed) return;
        HasComposerRecovery = true;
        ComposerRecoveryStatus = text;
        StatusText = text;
        if (composerDraftPublication is { } session)
        {
            pendingComposerRecoverySnapshot = session.Marker;
            ComposerRecoveryUpdatedAtUtc = session.Marker.UpdatedAtUtc;
        }
    }

    private async Task QueueDurableDraftAsync(DateTimeOffset? availableAt)
    {
        if (statusPresentationActor is { IsCurrentActor: false })
            throw new StatusPresentationAffinityException();
        if (disposed || !CanQueueComposerOperation || IsDraftPublicationLocked)
        {
            if (IsComposerBccPrivacyHeld)
                await PresentDraftPublicationOwnedAsync(CaptureDraftPublicationPresentation(), ComposerBccPrivacyHoldText, headlineOnly: true);
            return;
        }
        composerDraftPublicationBusy = true;
        var presentation = CaptureDraftPublicationPresentation();
        ComposerDraftPublicationSession? ownedSession = null;
        try
        {
            if (!await NotifyOriginalDraftPublicationAsync(presentation)) return;
            var accountId = SelectedComposerIdentity?.AccountId;
            if (string.IsNullOrWhiteSpace(accountId))
            { await PresentDraftPublicationOwnedAsync(presentation, "No account available for draft", headlineOnly: true); return; }
            // Capture bounded bytes, raw editor strings and their revision before
            // destination lookup. The capture retains its original operation.
            using var capture = composerPublicationSession.CaptureDraft(Composer, CancellationToken.None);
            var recoveryId = capture.Stamp.RecoveryId;
            var request = capture.Request;
            if (!ValidateComposerAttachmentsForQueue(publishHeadline: false))
            {
                await PresentDraftPublicationOwnedAsync(presentation,
                    "Remove the unsafe attachment before continuing", headlineOnly: true);
                return;
            }
            var snapshot = capture.Snapshot;
            var folder = (await queryService.ListFoldersAsync(accountId, CancellationToken.None))
                .FirstOrDefault(item => item.Kind == WellKnownFolder.Drafts && item.AccountId == accountId);
            if (disposed || !composerPublicationSession.IsCurrent(capture.Stamp) ||
                SelectedComposerIdentity?.AccountId != accountId)
                throw new InvalidOperationException("The composer changed before the draft request was prepared.");
            if (folder is null)
            { await PresentDraftPublicationOwnedAsync(presentation, "Drafts folder is missing", headlineOnly: true); return; }
            // The encrypted prepared marker must retain the lifetime admitted
            // before any draft journal or queue row can be written.
            var selection = await accountConfigurationStore.CaptureNewDraftSelectionAsync(accountId, CancellationToken.None);
            var creationIdentity = selection.Identity;
            if (disposed || !composerPublicationSession.IsCurrent(capture.Stamp) ||
                SelectedComposerIdentity?.AccountId != accountId)
                throw new InvalidOperationException("The composer changed before the draft request was prepared.");
            var operation = new QueuedMailOperation(selection.OperationId, MessageOperationKind.SaveDraft,
                accountId, selection.MessageId, DateTimeOffset.UtcNow,
                request.Serialize(folder.ProviderPath ?? folder.Name, CancellationToken.None), AttemptCount: 0, AvailableAt: availableAt)
            { CreationIdentity = creationIdentity };
            snapshot = BindComposerRecoveryAlias(snapshot, snapshot with { PreparedDraft = new(operation, folder.Id) });
            await composerRecoveryGate.WaitAsync();
            try
            {
                await EnsureComposerRecoveryStateAsync(CancellationToken.None);
                if (disposed || !composerPublicationSession.IsCurrent(capture.Stamp) ||
                    SelectedComposerIdentity?.AccountId != accountId)
                    throw new InvalidOperationException("The composer changed before recovery persistence.");
                if (composerRecoveryState is { IsRetired: false, PreparedDraft: not null } retainedDraft)
                {
                    pendingComposerRecoverySnapshot = retainedDraft;
                    CaptureDraftPublicationSession();
                    await PresentDraftPublicationOwnedAsync(presentation, "An original draft save already owns recovery. Check its history; Continue may remain held if the original selected-account binding is unavailable.");
                    return;
                }
                if (composerRecoveryState is { IsRetired: false } retainedSend &&
                    (retainedSend.PreparedSend is not null || retainedSend.PreparedScheduledSend is not null))
                {
                    _ = await PublishMailContentRefreshProjectionAsync(() =>
                    {
                        if (!OwnsOriginalDraftPresentation(presentation)) return false;
                        composerSubmissionPending = true;
                        ShowComposerRecovery(retainedSend,
                            () => OwnsOriginalDraftPresentation(presentation));
                        return OwnsOriginalDraftPresentation(presentation);
                    }, CancellationToken.None);
                    return;
                }
                if (composerRecoveryConflict) throw new InvalidOperationException("Review the existing recovery state first.");
                if (composerRecoveryState is { IsRetired: false } previous && previous.RecoveryId != recoveryId)
                {
                    if (previous.PreparedSend is not null || previous.PreparedScheduledSend is not null || previous.PreparedDraft is not null ||
                        !SameRecoveryVersion(previous, composerReplacementPredecessor))
                        throw new InvalidOperationException("Another recovery request must be reviewed first.");
                    composerRecoveryState = await composerRecoveryService.RetireAsync(previous, CancellationToken.None);
                }
                // Retain original IDs/payload before the first potentially uncertain marker write.
                var session = new ComposerDraftPublicationSession(snapshot, composerRecoveryState,
                    mayPrepare: true, selection);
                SetComposerDraftPublication(ownedSession = session);
                presentation.Session = session;
                await PresentDraftPublicationOwnedAsync(presentation, "Saving the original draft request in secure recovery.");
                await ConfirmDraftMarkerCoreAsync(session);
            }
            finally { composerRecoveryGate.Release(); }
            if (disposed) return;
            await PublishOriginalDraftAsync(ownedSession!, presentation);
        }
        catch (Exception error)
        {
            if (ownedSession?.Acknowledgement?.Kind is DraftPublicationWriteKind.Committed or DraftPublicationWriteKind.AlreadyCommitted)
                await PresentDraftPublicationOwnedAsync(presentation, "The original draft was saved locally. Recovery or presentation cleanup needs attention.");
            else if (composerDraftPublication is not null)
                await PresentDraftPublicationOwnedAsync(presentation, "Draft save is unconfirmed. The original request is retained; check its status. Continue may remain held before a first local write.");
            else await PresentDraftPublicationOwnedAsync(presentation,
                "The draft could not be prepared. The composer was kept unchanged.", headlineOnly: true);
            System.Diagnostics.Debug.WriteLine($"Draft preparation held: {error.GetType().Name}");
        }
        finally { _ = await FinishOriginalDraftPublicationCommandAsync(presentation); }
    }

    // Caller owns the recovery gate. Never adopt a different revision or marker.
    private async Task ConfirmDraftMarkerCoreAsync(ComposerDraftPublicationSession session)
    {
        ComposerRecoverySnapshot? observed = null;
        var transferred = false;
        try
        {
            observed = await composerRecoveryService.ReadStateAsync(CancellationToken.None);
            if (!SameDraftMarker(observed, session.Marker))
            {
                var matchesExpected = observed is null ? session.Expected is null : SameRecoveryVersion(observed, session.Expected);
                if (!session.MayPrepare || !matchesExpected)
                    throw new InvalidOperationException("The retained draft no longer owns the observed recovery state.");
                if (observed is not null) ComposerRecoveryCodec.ClearAttachments(observed);
                observed = null;
                composerRecoveryState = await composerRecoveryService.CompareExchangeAsync(session.Expected,
                    session.Marker, CancellationToken.None);
                var committed = composerRecoveryState;
                observed = await composerRecoveryService.ReadStateAsync(CancellationToken.None);
                if (!SameRecoveryVersion(observed, committed) || !SameDraftMarker(observed, session.Marker))
                    throw new InvalidOperationException("The original draft marker could not be read back exactly.");
            }
            session.Marker = observed!;
            composerRecoveryState = observed;
            composerRecoveryLoaded = true;
            pendingComposerRecoverySnapshot = observed;
            transferred = true;
        }
        finally { if (!transferred && observed is not null) ComposerRecoveryCodec.ClearAttachments(observed); }
    }

    private static bool SameDraftMarker(ComposerRecoverySnapshot? left, ComposerRecoverySnapshot right) =>
        left is { IsRetired: false, PreparedSend: null, PreparedScheduledSend: null, PreparedDraft: { } a } &&
        right.PreparedDraft is { } b && left.RecoveryId == right.RecoveryId &&
        a.DraftFolderId == b.DraftFolderId && ComposerRecoveryCodec.SameOperation(a.Operation, b.Operation);

    private static bool SameRetiredDraftTombstone(ComposerRecoverySnapshot? observed, ComposerRecoverySnapshot marker)
    {
        if (observed is not { IsRetired: true, PreparedSend: null, PreparedScheduledSend: null } ||
            observed.RecoveryId != marker.RecoveryId || marker.PreparedDraft is not { } original)
            return false;
        // Older tombstones retained the whole prepared request. New ones omit
        // it: a single exact-revision retirement of the immutable live marker
        // is sufficient to recognize a completed but unacknowledged CAS.
        if (observed.PreparedDraft is { } retained)
            return retained.DraftFolderId == original.DraftFolderId &&
                ComposerRecoveryCodec.SameOperation(retained.Operation, original.Operation);
        return marker.Revision < long.MaxValue && observed.Revision == marker.Revision + 1 &&
            observed.From.Length == 0 && observed.To.Length == 0 && observed.Cc.Length == 0 &&
            observed.Bcc.Length == 0 && observed.Subject.Length == 0 && observed.Body.Length == 0 &&
            observed.Attachments.Count == 0;
    }

    [RelayCommand(CanExecute = nameof(CanContinueDraftPublication))]
    private async Task ContinueDraftPublicationAsync()
    {
        if (statusPresentationActor is { IsCurrentActor: false })
            throw new StatusPresentationAffinityException();
        if (!CanContinueDraftPublication || CaptureDraftPublicationSession() is not { } session) return;
        var presentation = CaptureDraftPublicationPresentation(session);
        composerDraftPublicationBusy = true;
        try
        {
            if (!await NotifyOriginalDraftPublicationAsync(presentation)) return;
            if (session.Acknowledgement?.Kind is DraftPublicationWriteKind.Committed or DraftPublicationWriteKind.AlreadyCommitted ||
                session.CancellationAcknowledged)
            { await CompleteDraftPublicationRecoveryAsync(session, presentation); return; }
            await composerRecoveryGate.WaitAsync();
            try { await ConfirmDraftMarkerCoreAsync(session); }
            finally { composerRecoveryGate.Release(); }
            if (!disposed) await PublishOriginalDraftAsync(session, presentation);
        }
        catch (Exception error)
        {
            await PresentDraftPublicationOwnedAsync(presentation, session.CancellationAcknowledged ? "The original publication is terminal; recovery cleanup needs attention." :
                session.Acknowledgement?.Kind is DraftPublicationWriteKind.Committed or DraftPublicationWriteKind.AlreadyCommitted
                    ? "The original draft was saved; recovery cleanup needs attention."
                    : "The original draft save remains unconfirmed. Its request was kept for review.");
            System.Diagnostics.Debug.WriteLine($"Draft continuation held: {error.GetType().Name}");
        }
        finally { _ = await FinishOriginalDraftPublicationCommandAsync(presentation); }
    }

    private async Task PublishOriginalDraftAsync(ComposerDraftPublicationSession session,
        DraftPublicationPresentationOwner presentation)
    {
        RequireAppEffect(TapalAppEffect.ProviderMailChanges);
        try
        {
            await RunHistoricalMailOwnershipMutationAsync(mutation => PublishOriginalDraftMutationAsync(session, mutation, presentation));
        }
        catch (HistoricalMutationNotInvokedException refusal)
        {
            if (!disposed)
                await PresentDraftPublicationOwnedAsync(presentation, $"The original draft save was held before publication ({refusal.Receipt.Kind}). The retained request remains available for review; no replacement was created." +
                    (refusal.Receipt.Kind == HistoricalMutationReceiptKind.CapacityHeld
                        ? " Open Support > Local mail changes to review and keep settled receipts, then continue this original draft." : string.Empty));
        }
    }

    private async Task PublishOriginalDraftMutationAsync(
        ComposerDraftPublicationSession session, HistoricalMutationFlight historicalOwnershipMutation,
        DraftPublicationPresentationOwner presentation)
    {
        var marker = session.Marker.PreparedDraft!;
        if (await HoldGmailBccOriginalDraftAsync(marker.Operation, presentation)) return;
        if (marker.Operation.CreationIdentity is not { } expected)
        {
            await PresentDraftPublicationOwnedAsync(presentation, "This retained draft has no account creation identity. It remains available for review or private export; no new publication was attempted.");
            return;
        }
        try { await accountConfigurationStore.RequireSameCurrentAsync(expected, CancellationToken.None); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            await PresentDraftPublicationOwnedAsync(presentation, "The original draft's sending account changed. No new publication was attempted; review the retained request.");
            System.Diagnostics.Debug.WriteLine($"Draft account recheck held: {error.GetType().Name}");
            return;
        }
        // Publication may commit a local message before its result is known.
        // Keep the previous ownership snapshot stale through recovery/refresh.
        DraftPublicationResult result;
        var cleanupAttention = false;
        IDraftPublicationCreationAdmission? live = null;
        try
        {
            if (session.Selection is { } selected)
                live = await accountConfigurationStore.AcquireSameDraftAdmissionAsync(selected, CancellationToken.None);
            result = await historicalOwnershipMutation.InvokeAsync(async () =>
            {
                try
                {
                    return live is not null
                        ? await commandService.PublishDraftOperationAsync(marker.Operation,
                            marker.DraftFolderId, live, CancellationToken.None)
                        : await commandService.PublishDraftOperationAsync(marker.Operation,
                            marker.DraftFolderId, CancellationToken.None);
                }
                catch (DraftPublicationAcknowledgedException acknowledged)
                {
                    cleanupAttention = true;
                    historicalOwnershipMutation.Interrupted = true;
                    return acknowledged.Result;
                }
            }, source: new HistoricalMutationEffectSource("Draft", marker.Operation.AccountId,
                marker.Operation.MessageId, BoundedOriginalMailOutcomeSubject(session.Marker.Subject),
                marker.Operation.Id, session.Marker.RecoveryId,
                AccountLabel: CaptureOriginalMailOutcomeAccountLabel(marker.Operation.AccountId)));
            ValidateDraftPublicationResult(session, result);
            // Retain the acknowledged original before admission cleanup or any
            // diagnostic, notification, audit, refresh or retirement callback.
            session.BoundIdentity = result.Identity;
            session.Acknowledgement = result;
        }
        finally
        {
            if (live is not null)
            {
                try { await live.DisposeAsync(); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    cleanupAttention = true;
                    historicalOwnershipMutation.Interrupted = true;
                    System.Diagnostics.Debug.WriteLine($"Draft account admission cleanup held: {error.GetType().Name}");
                }
            }
        }
        if (result.Kind is DraftPublicationWriteKind.Committed or DraftPublicationWriteKind.AlreadyCommitted)
        {
            await CompleteDraftPublicationRecoveryAsync(session, presentation, cleanupAttention);
        }
        else if (result.Kind == DraftPublicationWriteKind.Held && result.Reason == DraftPublicationReason.Cancelled)
        {
            // A previously fenced or Planned-cancelled original cannot be
            // revived by Continue. Its exact terminal result retires recovery.
            session.CancellationAcknowledged = true;
            await CompleteDraftPublicationRecoveryAsync(session, presentation, cleanupAttention);
        }
        else await PresentDraftPublicationOwnedAsync(presentation, result.Kind switch
        {
            DraftPublicationWriteKind.Pending => "The original draft save is pending. Check status; no second draft was created.",
            DraftPublicationWriteKind.Held => "The original draft save is held for review. Its request and publication evidence were retained.",
            DraftPublicationWriteKind.NotAdmitted => "The original draft request was not admitted. Its request remains retained; discard may stay held when no journal exists.",
            _ => "The draft identity conflicts with retained evidence. The original request was kept; no replacement was made."
        });
    }

    private async Task<bool> HoldGmailBccOriginalDraftAsync(QueuedMailOperation operation,
        DraftPublicationPresentationOwner presentation)
    {
        SaveDraftOperation draft;
        try { draft = ProviderNeutralMailOperationPayloads.Deserialize<SaveDraftOperation>(operation, CancellationToken.None); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            await PresentDraftPublicationOwnedAsync(presentation, "The original draft payload needs review. Its recovery intent remains retained; no new publication was attempted.");
            return true;
        }
        if (draft.Draft.Bcc is not { Count: > 0 }) return false;
        try
        {
            var accounts = await queryService.ListAccountsAsync(CancellationToken.None);
            var matches = accounts.Where(account => account.Id == operation.AccountId).Take(2).ToArray();
            var providerKind = matches.Length == 1 ? matches[0].ProviderKind : (MailProviderKind?)null;
            if (!OutboundRecipientPrivacyAdmission.IsBccHeld(providerKind, draft.Draft.Bcc)) return false;
            await PresentDraftPublicationOwnedAsync(presentation, OutboundRecipientPrivacyAdmission.HoldMessage(providerKind) +
                " The original save intent remains available for status review; do not create a replacement.");
            return true;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            await PresentDraftPublicationOwnedAsync(presentation, OutboundRecipientPrivacyAdmission.ProviderUnverifiedBccHoldMessage +
                " The original save intent remains available for status review.");
            return true;
        }
    }

    [RelayCommand(CanExecute = nameof(CanReviewDraftPublication))]
    private async Task CheckDraftPublicationAsync()
    {
        if (statusPresentationActor is { IsCurrentActor: false })
            throw new StatusPresentationAffinityException();
        if (!CanReviewDraftPublication || CaptureDraftPublicationSession() is not { } session) return;
        var presentation = CaptureDraftPublicationPresentation(session);
        composerDraftPublicationBusy = true;
        try
        {
            if (!await NotifyOriginalDraftPublicationAsync(presentation)) return;
            if (session.Acknowledgement?.Kind is DraftPublicationWriteKind.Committed or DraftPublicationWriteKind.AlreadyCommitted ||
                session.CancellationAcknowledged)
            { await CompleteDraftPublicationRecoveryAsync(session, presentation); return; }
            var marker = session.Marker.PreparedDraft!;
            var observation = await commandService.ObserveDraftPublicationAsync(marker.Operation.AccountId,
                marker.Operation.Id, CancellationToken.None);
            ValidateDraftObservation(session, observation);
            // A first observation cannot bind the private fingerprint to our original JSON.
            if (observation.Kind == DraftPublicationObservationKind.Committed && session.BoundIdentity is not null)
            {
                session.Acknowledgement = new(DraftPublicationWriteKind.AlreadyCommitted, observation.Receipt!.Identity);
                await CompleteDraftPublicationRecoveryAsync(session, presentation);
            }
            else await PresentDraftPublicationOwnedAsync(presentation, observation.Kind switch
            {
                DraftPublicationObservationKind.Unknown => "No draft journal was observed. This does not prove cancellation. A recovered first publication remains held without its original selected-account binding.",
                DraftPublicationObservationKind.Planned => "The draft journal is still pending. The original request remains retained.",
                DraftPublicationObservationKind.Committed => "A saved draft was observed. Continue original save verifies the exact retained request before recovery is retired.",
                _ => "A held draft journal was observed. Continue or discard verifies the exact original request; nothing was republished."
            });
        }
        catch (Exception error)
        {
            await PresentDraftPublicationOwnedAsync(presentation, session.CancellationAcknowledged ? "The original publication is terminal; recovery cleanup needs attention." :
                session.Acknowledgement?.Kind is DraftPublicationWriteKind.Committed or DraftPublicationWriteKind.AlreadyCommitted
                    ? "The original draft was saved; recovery cleanup needs attention."
                    : "Draft status could not be confirmed. The original recovery request was kept.");
            System.Diagnostics.Debug.WriteLine($"Draft observation held: {error.GetType().Name}");
        }
        finally { _ = await FinishOriginalDraftPublicationCommandAsync(presentation); }
    }

    private async Task DiscardPreparedDraftPublicationAsync()
    {
        if (statusPresentationActor is { IsCurrentActor: false })
            throw new StatusPresentationAffinityException();
        if (!CanReviewDraftPublication || CaptureDraftPublicationSession() is not { } session) return;
        var presentation = CaptureDraftPublicationPresentation(session);
        composerDraftPublicationBusy = true;
        try
        {
            if (!await NotifyOriginalDraftPublicationAsync(presentation)) return;
            if (session.Acknowledgement?.Kind is DraftPublicationWriteKind.Committed or DraftPublicationWriteKind.AlreadyCommitted ||
                session.CancellationAcknowledged)
            { await CompleteDraftPublicationRecoveryAsync(session, presentation); return; }
            var marker = session.Marker.PreparedDraft!;
            DraftPublicationAbandonmentResult result;
            var cleanupAttention = false;
            try
            {
                if (session.Selection is { } selected)
                {
                    await using var live = await accountConfigurationStore.AcquireSameDraftAdmissionAsync(
                        selected, CancellationToken.None);
                    result = await commandService.AbandonDraftPublicationAsync(marker.Operation,
                        marker.DraftFolderId, live, CancellationToken.None);
                }
                else result = await commandService.AbandonDraftPublicationAsync(
                    marker.Operation, marker.DraftFolderId, CancellationToken.None);
            }
            catch (DraftPublicationAbandonmentAcknowledgedException acknowledged)
            { result = acknowledged.Result; cleanupAttention = true; }
            if (result is null || !Enum.IsDefined(result.Kind)) throw new InvalidDataException("Invalid draft cancellation result.");
            ValidateDraftIdentity(session, result.Identity);
            var needsReason = result.Kind is DraftPublicationAbandonmentKind.Held or DraftPublicationAbandonmentKind.Cancelled or
                DraftPublicationAbandonmentKind.Prevented or DraftPublicationAbandonmentKind.Conflict;
            if (needsReason != result.Reason.HasValue || result.Reason is { } reason && !Enum.IsDefined(reason) ||
                (result.Kind is DraftPublicationAbandonmentKind.Cancelled or DraftPublicationAbandonmentKind.Prevented) &&
                    result.Reason != DraftPublicationReason.Cancelled ||
                result.Kind == DraftPublicationAbandonmentKind.Conflict && result.Reason != DraftPublicationReason.PlanMismatch)
                throw new InvalidDataException("Invalid draft cancellation reason.");
            session.BoundIdentity = result.Identity;
            if (result.Kind == DraftPublicationAbandonmentKind.AlreadyCommitted)
                session.Acknowledgement = new(DraftPublicationWriteKind.AlreadyCommitted, result.Identity);
            else if (result.Kind is DraftPublicationAbandonmentKind.Cancelled or
                     DraftPublicationAbandonmentKind.Prevented or DraftPublicationAbandonmentKind.Held)
                session.CancellationAcknowledged = true;
            else
            {
                await PresentDraftPublicationOwnedAsync(presentation, result.Kind == DraftPublicationAbandonmentKind.NotObserved
                    ? "Original draft cancellation is not confirmed because existing local work needs review. The recovery request was kept."
                    : "The original draft request conflicts with retained history. Discard is held and its recovery request was kept.");
                return;
            }
            await CompleteDraftPublicationRecoveryAsync(session, presentation, cleanupAttention);
        }
        catch (Exception error)
        {
            await PresentDraftPublicationOwnedAsync(presentation, session.CancellationAcknowledged
                ? "The original publication is terminal. Recovery cleanup still needs attention."
                : session.Acknowledgement?.Kind is DraftPublicationWriteKind.Committed or DraftPublicationWriteKind.AlreadyCommitted
                    ? "The original draft was saved. Recovery cleanup still needs attention."
                    : "Draft cancellation could not be confirmed. The original recovery request was kept.");
            System.Diagnostics.Debug.WriteLine($"Draft cancellation held: {error.GetType().Name}");
        }
        finally { _ = await FinishOriginalDraftPublicationCommandAsync(presentation); }
    }

    private static void ValidateDraftIdentity(ComposerDraftPublicationSession session, DraftPublicationIdentity identity)
    {
        var original = session.Marker.PreparedDraft!;
        if (identity is null || identity.AccountId != original.Operation.AccountId || identity.OperationId != original.Operation.Id ||
            identity.MessageId != original.Operation.MessageId || identity.FolderId != original.DraftFolderId ||
            identity.RequestVersion != 1 || identity.RequestSha256 is not { Length: 64 } hash ||
            hash.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) ||
            session.BoundIdentity is { } expected && expected != identity)
            throw new InvalidDataException("The draft response does not match the original request.");
    }

    private static void ValidateDraftPublicationResult(ComposerDraftPublicationSession session, DraftPublicationResult result)
    {
        if (result is null || !Enum.IsDefined(result.Kind)) throw new InvalidDataException("Invalid draft result.");
        ValidateDraftIdentity(session, result.Identity);
        var needsReason = result.Kind is DraftPublicationWriteKind.Held or DraftPublicationWriteKind.NotAdmitted or DraftPublicationWriteKind.Conflict;
        if (needsReason != result.Reason.HasValue || result.Reason is { } reason && !Enum.IsDefined(reason))
            throw new InvalidDataException("Invalid draft result reason.");
    }

    private static void ValidateDraftObservation(ComposerDraftPublicationSession session, DraftPublicationObservation observation)
    {
        if (observation is null || !Enum.IsDefined(observation.Kind)) throw new InvalidDataException("Invalid draft observation.");
        if (observation.Kind == DraftPublicationObservationKind.Unknown)
        { if (observation.Receipt is not null) throw new InvalidDataException("Unexpected draft receipt."); return; }
        var receipt = observation.Receipt ?? throw new InvalidDataException("Missing draft receipt.");
        ValidateDraftIdentity(session, receipt.Identity);
        if (observation.Kind == DraftPublicationObservationKind.Planned)
        { if (receipt.TerminalAt is not null || receipt.HoldReason is not null) throw new InvalidDataException("Invalid planned receipt."); }
        else if (receipt.ScopeIsCurrent || receipt.TerminalAt is null ||
            (observation.Kind == DraftPublicationObservationKind.Held) != receipt.HoldReason.HasValue ||
            receipt.HoldReason is { } reason && !Enum.IsDefined(reason))
            throw new InvalidDataException("Invalid terminal receipt.");
    }

    private async Task CompleteDraftPublicationRecoveryAsync(
        ComposerDraftPublicationSession session, DraftPublicationPresentationOwner presentation,
        bool localCleanupAttention = false)
    {
        var originalMarker = session.Marker;
        var saved = !session.CancellationAcknowledged;
        var scheduledAt = originalMarker.PreparedDraft!.Operation.AvailableAt;
        var status = saved
            ? scheduledAt is { } at ? $"The original draft was saved locally, scheduled for {at.ToLocalTime():MMM d, HH:mm}." : "The original draft was saved locally."
            : "The original draft publication is terminal; recovery was retired. Composer content was kept.";
        var cleanupCopy = localCleanupAttention
            ? saved ? " Local cleanup also needs attention." : " Cancellation cleanup also needs attention."
            : string.Empty;
        if (disposed) return; // The original acknowledgement is never rollback.

        // A saved receipt does not yet certify its cleanup, backlog or view.
        try
        {
            _ = await PresentDraftPublicationOwnedAsync(presentation, saved
                ? status + cleanupCopy + " Recovery cleanup and the mailbox view are not yet confirmed."
                : "The original draft publication is terminal. Recovery cleanup is not yet confirmed; composer content was kept." + cleanupCopy);
        }
        catch (Exception error) { ReportDraftPublicationPresentationHold(error); }

        var retirementAcknowledged = false;
        try
        {
            if (!await PublishMailContentRefreshProjectionAsync(
                    () => OwnsOriginalDraftRecovery(presentation), CancellationToken.None)) return;
            await composerRecoveryGate.WaitAsync();
            try
            {
                ComposerRecoverySnapshot? observed = null;
                ComposerRecoverySnapshot? retired = null;
                var adopted = false;
                try
                {
                    observed = await composerRecoveryService.ReadStateAsync(CancellationToken.None);
                    if (SameRetiredDraftTombstone(observed, originalMarker))
                        retired = observed;
                    else
                    {
                        if (!SameDraftMarker(observed, originalMarker))
                            throw new InvalidOperationException("Another recovery state was preserved.");
                        // The service ACK is retained before any UI callback.
                        retired = await composerRecoveryService.RetireAsync(observed!, CancellationToken.None);
                    }
                    if (!SameRetiredDraftTombstone(retired, originalMarker))
                        throw new InvalidDataException("The retirement response does not match the original draft marker.");
                    retirementAcknowledged = true;
                    var acceptedRetirement = retired;
                    adopted = await PublishMailContentRefreshProjectionAsync(() =>
                    {
                        if (!OwnsOriginalDraftRecovery(presentation)) return false;
                        composerRecoveryState = acceptedRetirement;
                        composerRecoveryLoaded = true;
                        SetComposerDraftPublication(null);
                        presentation.Retired = true;
                        pendingComposerRecoverySnapshot = null;
                        if (composerRecoveryId == originalMarker.RecoveryId)
                        {
                            var successorId = Guid.NewGuid().ToString("N");
                            var successorEpoch = composerPublicationSession.AdvanceRecoveryEpoch();
                            composerRecoveryId = successorId;
                            presentation.Stamp = new(successorId, successorEpoch,
                                presentation.Stamp.ContentRevision);
                        }
                        // No other callback is between the original context
                        // check and this known retirement successor.
                        if (!OwnsOriginalDraftRecovery(presentation)) return false;
                        ClearPreparedDraftReview(() => OwnsOriginalDraftRecovery(presentation));
                        return OwnsOriginalDraftRecovery(presentation);
                    }, CancellationToken.None);
                }
                finally
                {
                    // Only the exact returned observation transferred to the
                    // original recovery owner survives private byte cleanup.
                    if ((!adopted || !ReferenceEquals(observed, retired)) && observed is not null)
                        ComposerRecoveryCodec.ClearAttachments(observed);
                }
            }
            finally { composerRecoveryGate.Release(); }
            _ = await PresentDraftPublicationOwnedAsync(presentation, status + cleanupCopy +
                (saved ? " The mailbox view is not yet confirmed." : string.Empty));
        }
        catch (Exception error)
        {
            // A UI failure after retirement must not reinstall old recovery
            // over a newer draft, nor turn a known save into a new request.
            if (!retirementAcknowledged)
            {
                try
                {
                    _ = await PublishMailContentRefreshProjectionAsync(() =>
                    {
                        if (!OwnsOriginalDraftRecovery(presentation)) return false;
                        SetComposerDraftPublication(session);
                        return true;
                    }, CancellationToken.None);
                }
                catch (Exception restorationError) { ReportDraftPublicationPresentationHold(restorationError); }
            }
            try
            {
                _ = await PresentDraftPublicationOwnedAsync(presentation, status + cleanupCopy +
                    (retirementAcknowledged
                        ? " Recovery was retired, but its display could not be confirmed."
                        : " Recovery cleanup needs attention; Continue retries only that cleanup."));
            }
            catch (Exception presentationError) { ReportDraftPublicationPresentationHold(presentationError); }
            ReportDraftPublicationPresentationHold(error);
            return;
        }
        if (!saved || disposed) return;

        var auditAttention = false;
        var backlogAttention = false;
        var mailboxConfirmed = false;
        try
        {
            if (!await PublishMailContentRefreshProjectionAsync(() =>
                {
                    if (!OwnsOriginalDraftRecovery(presentation)) return false;
                    return AddAuditOwned("User", scheduledAt is null ? "Draft saved" : "Draft scheduled",
                        "One draft", () => OwnsOriginalDraftRecovery(presentation));
                }, CancellationToken.None)) auditAttention = true;
        }
        catch { auditAttention = true; }
        // These ordinary services retain their actual effects. The two
        // incidental notification headlines cannot steal a newer action's
        // status; their own status, delivery, dedupe and audit are unchanged.
        try { await RefreshSyncBacklogStateAsync(refreshRecovery: false,
            publishNotificationHeadlines: false); }
        catch { backlogAttention = true; }
        Task<bool>? originalMailboxRefresh = null;
        Exception? mailboxEntryFailure = null;
        bool OwnsMailboxEntry() => OwnsOriginalDraftPresentation(presentation) &&
            Interlocked.Read(ref forwardStatusAssignmentVersion) == presentation.HeadlineRevision;
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!OwnsMailboxEntry()) return false;
                // Start and retain the genuine producer on this original actor.
                // Cancellation can reenter before Core; its entry guard below
                // still belongs to this captured context, never a latest B.
                originalMailboxRefresh = LoadFoldersAndMessagesAsync(CancellationToken.None,
                    mayPublishHeadline: static () => false,
                    mayStart: OwnsMailboxEntry);
                return OwnsMailboxEntry();
            }, CancellationToken.None);
        }
        catch (Exception error) { mailboxEntryFailure = error; }
        // A held/faulted actor result after starting is not proof of no work.
        // Observe the exact retained task even if the actor receipt was lost.
        if (originalMailboxRefresh is not null)
        {
            try { mailboxConfirmed = await originalMailboxRefresh; }
            catch (Exception error) { mailboxEntryFailure ??= error; }
        }
        if (mailboxEntryFailure is not null)
        {
            mailboxConfirmed = false;
            ReportDraftPublicationPresentationHold(mailboxEntryFailure);
        }
        var finalStatus = status + cleanupCopy +
            (mailboxConfirmed ? string.Empty : " The mailbox view could not be confirmed; the original save remains acknowledged.") +
            (auditAttention ? " Activity recording needs attention." : string.Empty) +
            (backlogAttention ? " Pending mail work could not be refreshed." : string.Empty);
        try { _ = await PresentDraftPublicationOwnedAsync(presentation, finalStatus); }
        catch (Exception error) { ReportDraftPublicationPresentationHold(error); }
    }

}
