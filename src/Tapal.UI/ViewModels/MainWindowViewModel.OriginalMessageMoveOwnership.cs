using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Original toolbar/message-tool moves only. Cleaning and Rules retain their
    // distinct existing owners until their own batch and Undo migration.
    private const int MaxRetainedOriginalMoveRows = 1024;

    private sealed record OriginalMoveItem(
        MessageRowViewModel Row, MailMessageSummary Summary,
        long SummaryRevision, AccountNodeViewModel Account,
        string AccountIncarnationId, bool SupportsProviderReplay);

    private sealed record OriginalMoveChoice(
        WellKnownFolder? WellKnownKind,
        string? FolderId, string? AccountId, string? Name,
        WellKnownFolder? Kind, string? ProviderPath);

    private sealed record OriginalMoveOrigin(
        MailContentListReceipt List, long ContentGeneration,
        AccountNodeViewModel Account, string? AccountIncarnationId,
        long AccountSetterRevision, long AccountIntentRevision,
        MessageRowViewModel? SelectedMessage, long MessageSetterRevision,
        long MessageStorageRevision, long BulkSelectionIntentRevision,
        OriginalMoveItem[] Items,
        FolderMoveTargetViewModel? SelectedTarget,
        OriginalMoveChoice Choice, long HeadlineVersion,
        string ActionLabel, long LegacyUndoRevision, object Actor)
    {
        internal OriginalMoveReturnToListInput? ReturnToList { get; init; }
    }

    internal sealed class OriginalMoveReturnToListHostWitness(
        Func<bool> sourceCurrent, Func<bool> ownsSelectionInput,
        Func<bool> ownsInput, Func<bool> focusList)
    {
        internal bool SourceCurrent() => sourceCurrent();
        internal bool OwnsSelectionInput() => ownsSelectionInput();
        internal bool OwnsInput() => ownsInput();
        internal bool FocusList() => focusList();
    }

    internal sealed class OriginalMoveReturnToListCaptureEventArgs : EventArgs
    {
        internal OriginalMoveReturnToListHostWitness? Witness { get; set; }
    }

    internal event EventHandler<OriginalMoveReturnToListCaptureEventArgs>?
        OriginalMoveReturnToListCapture;

    private sealed record OriginalMoveReturnToListInput(
        long FolderIntent, long SourceIntent, long SearchIntent, long FilterIntent,
        long ViewGeneration, long ListTransitionGeneration, long RawSelectionIntent,
        OriginalMoveReturnToListHostWitness Host);

    private sealed record OriginalMoveReturnToListPageDecision(
        Func<bool> SourceCurrent, Func<bool> OnActorCurrent,
        Func<bool> FocusList);

    private sealed record OriginalMoveBatchEffectReceipt(
        long Admission, OriginalMoveChoice Choice,
        IReadOnlyList<MessageMoveRowEffectReceipt> Rows,
        long LegacyUndoRevision);

    private sealed record OriginalMovePreparedAccount(
        MailFolder[] Folders, MailFolder Destination);

    private readonly object originalMoveGate = new();
    private readonly List<OriginalMoveBatchEffectReceipt> originalMoveOutcomes = [];
    private readonly List<OriginalMoveUndoBatchEffectReceipt> originalMoveUndoOutcomes = [];
    private readonly HashSet<long> originalMoveUndoAttempted = [];
    private TaskCompletionSource<bool>? originalMoveSettlement;
    private TaskCompletionSource<bool>? originalMoveUndoSettlement;
    private CancellationTokenSource? originalMoveCancellation;
    private ActorResultPublicationHandoff? originalMoveHandoff;
    private Task? originalMoveCloseJoin;
    private long originalMoveAdmission;
    private bool originalMoveClosed;
    private bool originalMoveInFlight;
    private bool originalMoveUndoNeedsReview;
    private bool originalMovePresentationNeedsReview;
    private bool originalMoveListNeedsPostEffectRefresh;
    private long originalMoveEffectWatermark;
    private long bulkActionStatusStorageRevision;

    private bool IsCurrentOriginalMoveActor =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        statusPresentationActor is { IsCurrentActor: true };

    private OriginalMoveOrigin? CaptureOriginalMoveOrigin(
        WellKnownFolder? wellKnownKind, FolderMoveTargetViewModel? target,
        string actionLabel)
    {
        if (!IsCurrentOriginalMoveActor || !HasVerifiedMailContentPresentation ||
            mailContentPresentationLeaseGate.IsHeld ||
            Volatile.Read(ref selectedReaderLabelInFlight) ||
            Volatile.Read(ref selectedReaderLabelListNeedsPostEffectRefresh) ||
            mailContentListReceipt is not { } list ||
            !OwnsMailContentListReceipt(list) ||
            selectedAccount is not { } account ||
            IsBulkActionRunning || IsAccountLifecycleBusy || isMessageUndoRunning)
            return null;

        var selected = selectedMessage;
        var rows = TargetRows().ToArray();
        if (rows.Length == 0 ||
            selected is not null && !messageRows.StagedContains(selected)) return null;
        var items = new OriginalMoveItem[rows.Length];
        for (var index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            var summary = row.Summary;
            var matches = Accounts.Where(candidate =>
                !candidate.IsUnified &&
                string.Equals(candidate.Id, summary.AccountId,
                    StringComparison.Ordinal)).Take(2).ToArray();
            if (matches.Length != 1 ||
                string.IsNullOrWhiteSpace(matches[0].AccountIncarnationId))
                return null;
            if (!messageRows.StagedContains(row) ||
                (!account.IsUnified && !string.Equals(summary.AccountId,
                    account.Id, StringComparison.Ordinal)) ||
                string.IsNullOrWhiteSpace(summary.LocalIncarnationToken) ||
                LegacySampleMailboxIdentity.IsReservedAccountId(summary.AccountId) ||
                IsReadOnlyLocalArchive(summary.AccountId)) return null;
            items[index] = new(row, summary, row.SummaryRevision,
                matches[0], matches[0].AccountIncarnationId!,
                ResolveAccountCapability(summary.AccountId).SupportsProviderReplay);
        }

        var choice = wellKnownKind is { } known
            ? new OriginalMoveChoice(known, null, null, null, null, null)
            : target is { } explicitTarget
                ? new OriginalMoveChoice(null, explicitTarget.FolderId,
                    explicitTarget.AccountId, explicitTarget.Name,
                    explicitTarget.Kind, explicitTarget.ProviderPath)
                : null;
        if (choice is null ||
            choice.WellKnownKind is null &&
            items.Any(item => !string.Equals(choice.AccountId,
                item.Summary.AccountId, StringComparison.Ordinal)))
            return null;

        var origin = new OriginalMoveOrigin(list,
            mailContentPresentationLeaseGate.Generation, account,
            account.AccountIncarnationId, selectedAccountSetterRevision,
            selectedAccountSelectionIntentRevision, selected,
            selectedMessageSetterRevision, selectedMessageStorageRevision,
            Interlocked.Read(ref bulkSelectionIntentRevision), items, target, choice,
            Interlocked.Read(ref forwardStatusAssignmentVersion),
            actionLabel, Interlocked.Read(ref legacyUndoMutationRevision), statusPresentationActor!);
        if (!OwnsOriginalMoveOrigin(origin)) return null;
        // Only the one reader-selected row can request a later empty page.
        // A checked row, bulk mode, or headless command keeps ordinary paging.
        if (items.Length != 1 || !ReferenceEquals(selected, items[0].Row) ||
            IsBulkSelectionModeEnabled || HasBulkSelection ||
            statusPresentationActor?.IsHeadless != false)
            return origin;
        var focus = new OriginalMoveReturnToListCaptureEventArgs();
        try { OriginalMoveReturnToListCapture?.Invoke(this, focus); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { return OwnsOriginalMoveOrigin(origin) ? origin : null; }
        if (!OwnsOriginalMoveOrigin(origin) || focus.Witness is not { } host ||
            !host.OwnsInput()) return origin;
        return origin with
        {
            ReturnToList = new OriginalMoveReturnToListInput(
                selectedFolderSelectionIntentRevision,
                selectedMailboxSourceSetterRevision, mailSearchFieldIntentRevision,
                activeMailboxSourceFilterIntentRevision, mailWorkspaceSession.ViewGeneration,
                mailListTransitionGeneration,
                Interlocked.Read(ref visibleSelectedMessageInputRevision), host)
        };
    }

    private bool OwnsOriginalMoveOrigin(OriginalMoveOrigin origin)
    {
        if (!IsCurrentOriginalMoveActor ||
            !ReferenceEquals(statusPresentationActor, origin.Actor) ||
            !mailContentPresentationLeaseGate.CanRead(origin.ContentGeneration) ||
            !ReferenceEquals(mailContentListReceipt, origin.List) ||
            !OwnsMailContentListReceipt(origin.List) ||
            !ReferenceEquals(selectedAccount, origin.Account) ||
            !string.Equals(origin.Account.AccountIncarnationId,
                origin.AccountIncarnationId, StringComparison.Ordinal) ||
            selectedAccountSetterRevision != origin.AccountSetterRevision ||
            selectedAccountSelectionIntentRevision != origin.AccountIntentRevision ||
            !ReferenceEquals(selectedMessage, origin.SelectedMessage) ||
            selectedMessageSetterRevision != origin.MessageSetterRevision ||
            selectedMessageStorageRevision != origin.MessageStorageRevision ||
            Interlocked.Read(ref bulkSelectionIntentRevision) !=
                origin.BulkSelectionIntentRevision ||
            origin.SelectedTarget is { } target &&
            (!ReferenceEquals(SelectedMoveTarget, target) ||
             !string.Equals(target.FolderId, origin.Choice.FolderId, StringComparison.Ordinal) ||
             !string.Equals(target.AccountId, origin.Choice.AccountId, StringComparison.Ordinal) ||
             !string.Equals(target.Name, origin.Choice.Name, StringComparison.Ordinal) ||
             target.Kind != origin.Choice.Kind ||
             !string.Equals(target.ProviderPath, origin.Choice.ProviderPath,
                 StringComparison.Ordinal))) return false;

        var current = TargetRows().ToArray();
        if (current.Length != origin.Items.Length) return false;
        for (var index = 0; index < current.Length; index++)
        {
            var item = origin.Items[index];
            var row = current[index];
            if (!ReferenceEquals(row, item.Row) ||
                !messageRows.StagedContains(row) ||
                !Accounts.Contains(item.Account) ||
                IsReadOnlyLocalArchive(item.Summary.AccountId) ||
                !string.Equals(item.Account.AccountIncarnationId,
                    item.AccountIncarnationId, StringComparison.Ordinal) ||
                row.SummaryRevision != item.SummaryRevision ||
                !string.Equals(row.Id, item.Summary.Id, StringComparison.Ordinal) ||
                !string.Equals(row.AccountId, item.Summary.AccountId, StringComparison.Ordinal) ||
                !string.Equals(row.Summary.LocalIncarnationToken,
                    item.Summary.LocalIncarnationToken, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private bool EnsureOriginalMoveHandoff()
    {
        if (originalMoveHandoff is not null) return true;
        if (statusPresentationActor is { IsHeadless: false } live &&
            live.IsCurrentActor)
            originalMoveHandoff = ActorResultPublicationHandoff.ForCurrentLiveActor(live);
        else if (statusPresentationActor is { IsHeadless: true } headless &&
                 headless.IsCurrentActor && mcpHeadlessHost is { } host &&
                 ReferenceEquals(host.Binding, headless))
            originalMoveHandoff = ActorResultPublicationHandoff.ForHeadlessHost(host);
        return originalMoveHandoff is not null;
    }

    private Task StartOriginalMoveAsync(
        WellKnownFolder? wellKnownKind, FolderMoveTargetViewModel? target,
        string actionLabel)
        => StartOriginalMoveAsync(
            CaptureOriginalMoveOrigin(wellKnownKind, target, actionLabel));

    private Task StartOriginalMoveAsync(OriginalMoveOrigin? origin)
    {
        if (IsCurrentOriginalMoveActor &&
            Volatile.Read(ref originalMoveListNeedsPostEffectRefresh))
        {
            var statusVersion = Interlocked.Read(ref forwardStatusAssignmentVersion);
            if (Interlocked.Read(ref forwardStatusAssignmentVersion) == statusVersion)
                try { SetStatusText(
                    "This mail list still needs a confirmed refresh after the previous move. No new move was started.",
                    assignment => assignment == statusVersion + 1 &&
                        Volatile.Read(ref originalMoveListNeedsPostEffectRefresh)); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
            return Task.CompletedTask;
        }
        if (origin is null) return Task.CompletedTask;
        TaskCompletionSource<bool>? settlement = null;
        CancellationTokenSource? cancellation = null;
        long admission = 0;
        string? refusal = null;
        lock (originalMoveGate)
        {
            if (originalMoveClosed) return Task.CompletedTask;
            if (originalMoveSettlement is not null || originalMoveUndoSettlement is not null)
                refusal = "A selected-mail move is still settling. Wait for its result.";
            else if (originalMoveOutcomes.Sum(batch => batch.Rows.Count) +
                     origin.Items.Length > MaxRetainedOriginalMoveRows)
                refusal = "Move capacity reached for this session. No new move started. Review your mail before restarting Tapal to resume; detailed move results are not saved across restarts.";
            else
            {
                bool hasHandoff;
                try { hasHandoff = EnsureOriginalMoveHandoff(); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { hasHandoff = false; }
                if (!hasHandoff)
                    refusal = "The mail action view is unavailable. No move was started.";
                else
                {
                    try
                    {
                        var preparedCancellation =
                            CancellationTokenSource.CreateLinkedTokenSource(
                                startupLifetimeCancellation.Token);
                        var preparedSettlement = new TaskCompletionSource<bool>(
                            TaskCreationOptions.RunContinuationsAsynchronously);
                        admission = checked(++originalMoveAdmission);
                        originalMoveInFlight = true;
                        settlement = preparedSettlement;
                        cancellation = preparedCancellation;
                        originalMoveSettlement = settlement;
                        originalMoveCancellation = cancellation;
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    { refusal = "The mail action could not begin. No move was started."; }
                }
            }
        }
        if (refusal is not null)
        {
            var statusVersion = origin.HeadlineVersion;
            if (Interlocked.Read(ref forwardStatusAssignmentVersion) == statusVersion &&
                OwnsOriginalMoveOrigin(origin))
                try { SetStatusText(refusal, assignment =>
                    assignment == statusVersion + 1 &&
                    OwnsOriginalMoveOrigin(origin)); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
            return Task.CompletedTask;
        }
        if (settlement is null || cancellation is null) return Task.CompletedTask;
        // The registered producer owns its immutable inputs before any
        // callback-capable headline or account/folder query can run.
        var running = RunOriginalMoveAsync(origin, admission, settlement, cancellation);
        try { OnPropertyChanged(nameof(CanUndoMessage)); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
        return running;
    }

    private async Task<bool> PublishOriginalMoveOnActorAsync(Action action)
    {
        var handoff = originalMoveHandoff;
        if (handoff is null || disposed) return false;
        StatusActorSubmission submission;
        try { submission = handoff.TrySubmit(() => { if (!disposed) action(); }); }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; }
        if (submission.Admission != StatusActorAdmission.Accepted ||
            submission.Receipt is null) return false;
        try { return await submission.Receipt.Settlement == StatusActorTurnOutcome.Completed; }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; }
    }

    private static MailFolder? ResolveOriginalMoveDestination(
        OriginalMoveChoice choice, IReadOnlyList<MailFolder> folders,
        string accountId)
    {
        var matches = folders.Where(folder =>
            string.Equals(folder.AccountId, accountId, StringComparison.Ordinal) &&
            (choice.WellKnownKind is { } kind
                ? folder.Kind == kind
                : string.Equals(folder.Id, choice.FolderId, StringComparison.Ordinal) &&
                  folder.Kind == choice.Kind &&
                  string.Equals(folder.Name, choice.Name, StringComparison.Ordinal) &&
                  string.Equals(folder.ProviderPath, choice.ProviderPath,
                      StringComparison.Ordinal))).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private async Task RunOriginalMoveAsync(OriginalMoveOrigin origin, long admission,
        TaskCompletionSource<bool> settlement, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        var effectStarted = false;
        var busyReserved = false;
        long? publishedStatusRevision = null;
        long? publishedHeadlineRevision = null;
        bool OwnsPresentation() => IsCurrentOriginalMoveActor &&
            ReferenceEquals(statusPresentationActor, origin.Actor) &&
            admission == Volatile.Read(ref originalMoveAdmission) &&
            ReferenceEquals(originalMoveSettlement, settlement);
        // Page producers continue off actor after awaits; this predicate reads
        // only captured revisions and the retained action slot. The matching
        // host/context check runs in every actor publication stage below.
        bool OwnsReturnSource(OriginalMoveReturnToListInput input) =>
            !disposed && !Volatile.Read(ref startupShutdownRequested) &&
            admission == Volatile.Read(ref originalMoveAdmission) &&
            ReferenceEquals(originalMoveSettlement, settlement) &&
            ReferenceEquals(statusPresentationActor, origin.Actor) &&
            Volatile.Read(ref selectedAccountSelectionIntentRevision) ==
                origin.AccountIntentRevision &&
            Volatile.Read(ref mailListTransitionGeneration) ==
                input.ListTransitionGeneration &&
            Interlocked.Read(ref bulkSelectionIntentRevision) ==
                origin.BulkSelectionIntentRevision &&
            Interlocked.Read(ref visibleSelectedMessageInputRevision) ==
                input.RawSelectionIntent && input.Host.SourceCurrent();
        bool OwnsReturnOnActor(OriginalMoveReturnToListInput input) =>
            OwnsPresentation() && OwnsReturnSource(input) &&
            input.Host.OwnsSelectionInput();
        bool OwnsReturnBeforeReload(OriginalMoveReturnToListInput input) =>
            OwnsReturnOnActor(input) &&
            selectedFolderSelectionIntentRevision == input.FolderIntent &&
            selectedMailboxSourceSetterRevision == input.SourceIntent &&
            mailSearchFieldIntentRevision == input.SearchIntent &&
            activeMailboxSourceFilterIntentRevision == input.FilterIntent &&
            mailWorkspaceSession.ViewGeneration == input.ViewGeneration &&
            ReferenceEquals(selectedMessage, origin.SelectedMessage) &&
            selectedMessageSetterRevision == origin.MessageSetterRevision &&
            selectedMessageStorageRevision == origin.MessageStorageRevision;
        void PresentProgress(int received)
        {
            if (!OwnsPresentation() || !OwnsOriginalMoveOrigin(origin)) return;
            var fraction = Math.Clamp((double)received / origin.Items.Length, 0, 1);
            if (BulkActionProgress != fraction)
            {
                OnPropertyChanging(nameof(BulkActionProgress));
                if (!OwnsPresentation() || !OwnsOriginalMoveOrigin(origin)) return;
                bulkActionProgress = fraction;
                OnPropertyChanged(nameof(BulkActionProgress));
                if (!OwnsPresentation() || !OwnsOriginalMoveOrigin(origin)) return;
            }
            var copy = ShellLocalization.Format("mail.bulk.original-move.progress",
                [origin.ActionLabel, received.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    origin.Items.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)]).Text;
            if (TrySetOriginalMoveBulkStatus(origin, copy))
                publishedStatusRevision = Interlocked.Read(ref bulkActionStatusStorageRevision);
        }
        try
        {
            if (!OwnsOriginalMoveOrigin(origin)) return;
            var reservation = SetOwnedMailBatchRunning(OwnsPresentation, true);
            busyReserved = reservation.Committed;
            if (reservation.Failure is not null)
            { Volatile.Write(ref originalMovePresentationNeedsReview, true); return; }
            if (!busyReserved || !OwnsOriginalMoveOrigin(origin)) return;
            try { PresentProgress(0); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { Volatile.Write(ref originalMovePresentationNeedsReview, true); return; }
            if (!OwnsOriginalMoveOrigin(origin)) return;
            var prepared = new Dictionary<string, OriginalMovePreparedAccount>(
                StringComparer.Ordinal);
            try
            {
                foreach (var accountId in origin.Items.Select(item =>
                    item.Summary.AccountId).Distinct(StringComparer.Ordinal))
                {
                    var folders = (await queryService.ListFoldersAsync(accountId, token)).ToArray();
                    var destination = ResolveOriginalMoveDestination(origin.Choice,
                        folders, accountId);
                    if (destination is null)
                    {
                        await PublishOriginalMoveOnActorAsync(() =>
                            PublishOriginalMovePreflightHold(origin, admission,
                                "A destination folder changed. No move was started."));
                        return;
                    }
                    prepared.Add(accountId,
                        new OriginalMovePreparedAccount(folders, destination));
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                await PublishOriginalMoveOnActorAsync(() =>
                    PublishOriginalMovePreflightHold(origin, admission,
                        "The destination folders could not be confirmed. No move was started."));
                return;
            }
            Task<IReadOnlyList<MessageMoveRowEffectReceipt>>? producer = null;
            await PublishOriginalMoveOnActorAsync(() =>
            {
                if (!OwnsOriginalMoveOrigin(origin) || token.IsCancellationRequested ||
                    admission != Volatile.Read(ref originalMoveAdmission)) return;
                // Starting the producer on this actor admits the exact selected
                // cohort once. Its later await continuations use only snapshots.
                effectStarted = true;
                producer = AcquireOriginalMoveBatchAsync(origin.Items,
                    prepared, async received =>
                    {
                        if (!await PublishOriginalMoveOnActorAsync(() => PresentProgress(received)))
                            Volatile.Write(ref originalMovePresentationNeedsReview, true);
                    });
            });
            if (producer is null)
            {
                if (effectStarted)
                {
                    ReserveOriginalMovePostEffectRefresh();
                    Volatile.Write(ref originalMoveUndoNeedsReview, true);
                    Volatile.Write(ref originalMovePresentationNeedsReview, true);
                }
                return;
            }
            IReadOnlyList<MessageMoveRowEffectReceipt> rows;
            try { rows = await producer; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // The typed store is the only authority for a started effect.
                // A producer escape is ambiguous and cannot be retried here.
                ReserveOriginalMovePostEffectRefresh();
                Volatile.Write(ref originalMoveUndoNeedsReview, true);
                Volatile.Write(ref originalMovePresentationNeedsReview, true);
                return;
            }
            var batch = new OriginalMoveBatchEffectReceipt(admission, origin.Choice, rows,
                origin.LegacyUndoRevision);
            lock (originalMoveGate)
                originalMoveOutcomes.Add(batch); // Callback-free effect custody.
            var mayHaveChanged = rows.Any(row => row.StoreEffect.Disposition !=
                MessageMoveEffectDisposition.NoEffect);
            // A refresh that began before this result can publish afterward;
            // it is not a post-effect view. Hold every current mailbox list
            // until a refresh admitted after this watermark verifies a page.
            ReserveOriginalMovePostEffectRefresh();

            var published = await PublishOriginalMoveOnActorAsync(() =>
            {
                publishedHeadlineRevision = PublishOriginalMoveBatch(origin, batch);
                if (OwnsPresentation() && OwnsOriginalMoveOrigin(origin))
                    publishedStatusRevision = Interlocked.Read(ref bulkActionStatusStorageRevision);
            });
            if (!published)
                Volatile.Write(ref originalMovePresentationNeedsReview, true);

            if (mayHaveChanged)
            {
                // Badge recalculation reads durable policy under the shared
                // notification gate. Its native effect is independent of this
                // mail view; only UI copy uses the current actor/context.
                try
                {
                    await RefreshNotificationBadgeAsync(CancellationToken.None,
                        () => IsCurrentOriginalMoveActor &&
                              admission == Volatile.Read(ref originalMoveAdmission) &&
                              ReferenceEquals(selectedAccount, origin.Account));
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
            }

            if (rows.Count > 0)
            {
                Task<bool>? reload = null;
                MailContentPagePublicationReceipt? ownPage = null;
                OriginalMoveReturnToListPageDecision? returnToList = null;
                var reloadAdmitted = await PublishOriginalMoveOnActorAsync(() =>
                {
                    if (OwnsPresentation())
                    {
                        if (origin.ReturnToList is { } input &&
                            OwnsReturnBeforeReload(input) &&
                            rows.Count == 1 && origin.Items.Length == 1 &&
                            ReferenceEquals(origin.SelectedMessage, origin.Items[0].Row) &&
                            rows[0].StoreEffect.Disposition ==
                                MessageMoveEffectDisposition.Committed &&
                            !rows[0].EffectIdentityHeld &&
                            string.Equals(rows[0].AccountId,
                                origin.Items[0].Summary.AccountId, StringComparison.Ordinal) &&
                            string.Equals(rows[0].MessageId,
                                origin.Items[0].Summary.Id, StringComparison.Ordinal) &&
                            string.Equals(rows[0].ExpectedLocalIncarnationToken,
                                origin.Items[0].Summary.LocalIncarnationToken,
                                StringComparison.Ordinal))
                            returnToList = new OriginalMoveReturnToListPageDecision(
                                () => OwnsReturnSource(input),
                                () => OwnsReturnOnActor(input),
                                input.Host.FocusList);
                        reload = LoadFoldersAndMessagesAsync(
                            CancellationToken.None, mayPublishHeadline: () => false,
                            onVerifiedPublication: receipt => ownPage = receipt,
                            returnToList: returnToList);
                    }
                });
                var verified = false;
                // An entered child remains ours even if the handoff later refuses.
                if (reload is not null)
                {
                    try { verified = await reload; }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
                }
                if (!reloadAdmitted || !verified)
                {
                    Volatile.Write(ref originalMovePresentationNeedsReview, true);
                    if (!await PublishOriginalMoveOnActorAsync(() =>
                    {
                        if (!OwnsPresentation() ||
                            !ReferenceEquals(selectedAccount, origin.Account) ||
                            selectedAccountSelectionIntentRevision != origin.AccountIntentRevision ||
                            Interlocked.Read(ref bulkSelectionIntentRevision) != origin.BulkSelectionIntentRevision ||
                            publishedStatusRevision is not { } statusRevision ||
                            statusRevision != Interlocked.Read(ref bulkActionStatusStorageRevision)) return;
                        var committed = batch.Rows.Count(row =>
                            row.StoreEffect.Disposition == MessageMoveEffectDisposition.Committed &&
                            !row.EffectIdentityHeld);
                        var uncertain = batch.Rows.Count(row =>
                            row.StoreEffect.Disposition == MessageMoveEffectDisposition.Unconfirmed ||
                            row.EffectIdentityHeld);
                        var cleanupHeld = batch.Rows.Count(row =>
                            row.IssuerCleanupHeld || row.StoreEffect.CleanupHeld);
                        var noEffect = batch.Rows.Count(row =>
                            row.StoreEffect.Disposition == MessageMoveEffectDisposition.NoEffect);
                        var refreshCopy = uncertain > 0 || cleanupHeld > 0
                            ? $"{committed} local commit(s) confirmed; {uncertain} move outcome(s) unconfirmed; {cleanupHeld} cleanup hold(s); {noEffect} were not moved, and the final mailbox refresh could not be confirmed. Refresh mail before retrying."
                            : committed == 0
                                ? "No selected messages were moved, and the final mailbox refresh could not be confirmed. Refresh mail before retrying."
                                : $"{committed} local move(s) acknowledged{(noEffect > 0 ? $"; {noEffect} were not moved" : string.Empty)}, but the final mailbox refresh could not be confirmed. Refresh mail to confirm the updated view.";
                        if (TrySetOriginalMoveBulkStatus(refreshCopy, () =>
                            OwnsPresentation() &&
                            ReferenceEquals(selectedAccount, origin.Account) &&
                            selectedAccountSelectionIntentRevision == origin.AccountIntentRevision &&
                            Interlocked.Read(ref bulkSelectionIntentRevision) == origin.BulkSelectionIntentRevision))
                        {
                            publishedStatusRevision = Interlocked.Read(ref bulkActionStatusStorageRevision);
                        }
                        if (publishedHeadlineRevision is { } headlineRevision &&
                            headlineRevision == Interlocked.Read(ref forwardStatusAssignmentVersion))
                        {
                            SetStatusText(refreshCopy, assignment =>
                                assignment == headlineRevision + 1 &&
                                OwnsPresentation() &&
                                ReferenceEquals(selectedAccount, origin.Account) &&
                                selectedAccountSelectionIntentRevision == origin.AccountIntentRevision &&
                                Interlocked.Read(ref bulkSelectionIntentRevision) == origin.BulkSelectionIntentRevision);
                        }
                    })) Volatile.Write(ref originalMovePresentationNeedsReview, true);
                }
                else if (ownPage is { } page)
                {
                    if (!await PublishOriginalMoveOnActorAsync(() =>
                    {
                        if (!OwnsPresentation() ||
                            !ReferenceEquals(selectedAccount, origin.Account) ||
                            selectedAccountSelectionIntentRevision != origin.AccountIntentRevision ||
                            Interlocked.Read(ref bulkSelectionIntentRevision) != origin.BulkSelectionIntentRevision ||
                            publishedStatusRevision is not { } statusRevision ||
                            statusRevision != Interlocked.Read(ref bulkActionStatusStorageRevision) ||
                            !OwnsMailContentPagePublicationReceipt(page) ||
                            Volatile.Read(ref originalMoveListNeedsPostEffectRefresh)) return;
                        // Exact retained receipts admit an Undo attempt. For IMAP,
                        // only the later cancellation transaction proves no replay entry.
                        var undoReady = HasExactUndoAuthority(batch) &&
                            !Volatile.Read(ref originalMoveUndoNeedsReview);
                        var includesImap = batch.Rows.Any(row =>
                            row.StoreEffect.Disposition == MessageMoveEffectDisposition.Committed &&
                            row.AdmittedWriter?.ProviderKind == MailProviderKind.ImapSmtp);
                        var committed = batch.Rows.Count(row => row.StoreEffect.Disposition ==
                            MessageMoveEffectDisposition.Committed && !row.EffectIdentityHeld);
                        if (committed == 0) return;
                        var copy = ShellLocalization.Format(undoReady
                                ? includesImap ? "mail.bulk.original-move.pending-undo"
                                    : "mail.bulk.original-move.complete"
                                : "mail.bulk.original-move.held",
                            [committed.ToString(System.Globalization.CultureInfo.InvariantCulture)]).Text;
                        TrySetOriginalMoveBulkStatus(copy, () => OwnsPresentation() &&
                            ReferenceEquals(selectedAccount, origin.Account) &&
                            selectedAccountSelectionIntentRevision == origin.AccountIntentRevision &&
                            Interlocked.Read(ref bulkSelectionIntentRevision) == origin.BulkSelectionIntentRevision &&
                            OwnsMailContentPagePublicationReceipt(page));
                        if (page.ReturnedToList && returnToList is { } returnDecision &&
                            page.Reader.Completion.Kind == MailReaderCompletionKind.EmptySelection &&
                            OwnsPresentation() && OwnsMailContentPagePublicationReceipt(page) &&
                            returnDecision.OnActorCurrent())
                            // A newer focus intent simply declines this optional
                            // restoration. Only an entered throwing callback is
                            // retained by the enclosing actor settlement.
                            _ = returnDecision.FocusList();
                    })) Volatile.Write(ref originalMovePresentationNeedsReview, true);
                }
            }
        }
        finally
        {
            // Effect and resource cleanup precede the eligibility event. The
            // exact settlement stays registered through that last actor turn,
            // so close cannot miss it and another move cannot take the slot.
            try { cancellation.Dispose(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
            lock (originalMoveGate)
            {
                if (ReferenceEquals(originalMoveSettlement, settlement))
                {
                    originalMoveCancellation = null;
                }
            }
            try
            {
                if (busyReserved)
                {
                    var releaseEntered = false;
                    var released = await PublishOriginalMoveOnActorAsync(() =>
                    {
                        if (!OwnsPresentation()) return;
                        // Keep the existing move admission closed to other Mail
                        // actions until this same actor physically releases busy.
                        lock (originalMoveGate)
                            if (ReferenceEquals(originalMoveSettlement, settlement))
                                originalMoveInFlight = false;
                        var release = SetOwnedMailBatchRunning(OwnsPresentation, false);
                        releaseEntered = release.Committed || !IsBulkActionRunning;
                        if (release.Failure is not null)
                            Volatile.Write(ref originalMovePresentationNeedsReview, true);
                    });
                    if (!released || !releaseEntered)
                        Volatile.Write(ref originalMovePresentationNeedsReview, true);
                }
                if (!disposed && !await PublishOriginalMoveOnActorAsync(
                        AnnounceOriginalMoveUndoAvailability))
                    Volatile.Write(ref originalMovePresentationNeedsReview, true);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
            finally
            {
                lock (originalMoveGate)
                {
                    if (ReferenceEquals(originalMoveSettlement, settlement))
                    {
                        originalMoveInFlight = false;
                        originalMoveSettlement = null;
                    }
                    // Complete under the same lock as slot retirement. Close
                    // either captured this task or sees a fully settled slot.
                    settlement.TrySetResult(true);
                }
            }
        }
    }

    private async Task<IReadOnlyList<MessageMoveRowEffectReceipt>>
        AcquireOriginalMoveBatchAsync(OriginalMoveItem[] items,
            IReadOnlyDictionary<string, OriginalMovePreparedAccount> prepared,
            Func<int, Task> onResultRetained)
    {
        var receipts = new List<MessageMoveRowEffectReceipt>(items.Length);
        foreach (var item in items)
        {
            var plan = prepared[item.Summary.AccountId];
            var destination = plan.Destination;
            var folders = plan.Folders;
            // The actor-captured summary and provider capability are immutable.
            // Continue admitted effects through close; cancellation only fences
            // folder preflight before the first native/store handoff.
            try
            {
                receipts.Add(await AcquireMoveRowEffectReceiptAsync(item.Summary,
                    item.AccountIncarnationId,
                    destination, folders, item.SupportsProviderReplay,
                    isUndoRestore: false, CancellationToken.None));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // A foreign failure can occur after a native/store entry. Keep
                // every earlier row receipt and make this row explicitly
                // Unconfirmed; a new command must never retry it by ID.
                var source = folders.FirstOrDefault(folder =>
                    string.Equals(folder.Id, item.Summary.FolderId,
                        StringComparison.Ordinal) &&
                    string.Equals(folder.AccountId, item.Summary.AccountId,
                        StringComparison.Ordinal));
                var route = new MessageMoveExpectedRoute(
                    item.Summary.FolderId, source?.Kind ?? WellKnownFolder.Custom,
                    source?.ProviderPath ?? source?.Name ?? string.Empty,
                    item.Summary.ProviderMessageId ?? item.Summary.Id,
                    null, destination.Kind,
                    destination.ProviderPath ?? destination.Name);
                var kind = destination.Kind switch
                {
                    WellKnownFolder.Trash => MessageOperationKind.Delete,
                    WellKnownFolder.Archive => MessageOperationKind.Archive,
                    _ => MessageOperationKind.Move
                };
                receipts.Add(new MessageMoveRowEffectReceipt(
                    item.Summary.AccountId, item.AccountIncarnationId,
                    item.Summary.Id,
                    item.Summary.LocalIncarnationToken, route,
                    item.Summary.FolderId, destination.Id, destination.Name,
                    kind, new MessageMoveEffectResult(
                        MessageMoveEffectDisposition.Unconfirmed,
                        item.Summary.AccountId, item.Summary.Id,
                        destination.Id, null, null, null, false,
                        error.GetType().Name),
                    null, true, false, null));
            }
            try { await onResultRetained(receipts.Count); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
        }
        return receipts.ToArray();
    }

    private void PublishOriginalMovePreflightHold(
        OriginalMoveOrigin origin, long admission, string copy)
    {
        if (admission != Volatile.Read(ref originalMoveAdmission) ||
            !OwnsOriginalMoveOrigin(origin)) return;
        var statusVersion = origin.HeadlineVersion;
        if (Interlocked.Read(ref forwardStatusAssignmentVersion) == statusVersion)
            SetStatusText(copy, assignment => assignment == statusVersion + 1 &&
                admission == Volatile.Read(ref originalMoveAdmission) &&
                OwnsOriginalMoveOrigin(origin));
    }

    private long? PublishOriginalMoveBatch(
        OriginalMoveOrigin origin, OriginalMoveBatchEffectReceipt batch)
    {
        if (!IsCurrentOriginalMoveActor ||
            batch.Admission != Volatile.Read(ref originalMoveAdmission)) return null;
        var committed = batch.Rows.Count(row =>
            row.StoreEffect.Disposition == MessageMoveEffectDisposition.Committed &&
            !row.EffectIdentityHeld);
        var uncertain = batch.Rows.Count(row =>
            row.StoreEffect.Disposition == MessageMoveEffectDisposition.Unconfirmed ||
            row.EffectIdentityHeld);
        var cleanupHeld = batch.Rows.Count(row =>
            row.IssuerCleanupHeld || row.StoreEffect.CleanupHeld);
        var noEffect = batch.Rows.Count(row =>
            row.StoreEffect.Disposition == MessageMoveEffectDisposition.NoEffect);
        // This audit describes the typed result; it never publishes raw route,
        // sender, subject, path, queue ID, or account identity.
        try { AddAudit("User", origin.ActionLabel,
            $"{committed} local commit(s); {uncertain} unconfirmed; {cleanupHeld} cleanup hold(s)."); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Volatile.Write(ref originalMovePresentationNeedsReview, true); }

        if (!OwnsOriginalMoveOrigin(origin)) return null;
        var copy = uncertain > 0 || cleanupHeld > 0
            ? $"{committed} local commit(s) confirmed; {uncertain} move outcome(s) unconfirmed; {cleanupHeld} cleanup hold(s); {noEffect} were not moved. Refresh mail before another action."
            : committed == 0
                ? "No selected messages were moved. The mail, account, or folder route changed; refresh mail before retrying."
                : noEffect > 0
                    ? $"{committed} local move(s) acknowledged; {noEffect} were not moved. Undo for these moves needs review."
                    : $"{committed} local move(s) acknowledged. Undo for these moves needs review before it is available.";
        try { _ = TrySetOriginalMoveBulkStatus(origin, copy); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Volatile.Write(ref originalMovePresentationNeedsReview, true); return null; }
        if (!OwnsOriginalMoveOrigin(origin)) return null;
        var statusVersion = origin.HeadlineVersion;
        if (Interlocked.Read(ref forwardStatusAssignmentVersion) == statusVersion &&
            SetStatusText(copy, assignment => assignment == statusVersion + 1 &&
                OwnsOriginalMoveOrigin(origin)))
        {
            return Interlocked.Read(ref forwardStatusAssignmentVersion);
        }

        return null;
    }

    private bool TrySetOriginalMoveBulkStatus(OriginalMoveOrigin origin, string copy) =>
        TrySetOriginalMoveBulkStatus(copy, () => OwnsOriginalMoveOrigin(origin));

    private bool TrySetOriginalMoveBulkStatus(string copy, Func<bool> owns)
    {
        if (!owns()) return false;
        var priorRevision = Interlocked.Read(ref bulkActionStatusStorageRevision);
        if (string.Equals(BulkActionStatus, copy, StringComparison.Ordinal))
        {
            if (Interlocked.Read(ref bulkActionStatusStorageRevision) != priorRevision) return false;
            var ownedRevision = Interlocked.Increment(ref bulkActionStatusStorageRevision);
            return owns() && Interlocked.Read(ref bulkActionStatusStorageRevision) == ownedRevision;
        }
        OnPropertyChanging(nameof(BulkActionStatus));
        if (!owns() || priorRevision != Interlocked.Read(ref bulkActionStatusStorageRevision)) return false;
        bulkActionStatus = copy;
        OnBulkActionStatusChanged(copy);
        bool OwnsStored() => owns() &&
            Interlocked.Read(ref bulkActionStatusStorageRevision) == priorRevision + 1 &&
            string.Equals(BulkActionStatus, copy, StringComparison.Ordinal);
        if (OwnsStored()) OnPropertyChanged(nameof(BulkActionStatus));
        return OwnsStored();
    }

    private void ReserveOriginalMovePostEffectRefresh()
    {
        Interlocked.Increment(ref originalMoveEffectWatermark);
        Volatile.Write(ref originalMoveListNeedsPostEffectRefresh, true);
    }

    private async Task ConfirmOriginalMovePostEffectRefreshAsync(
        long watermarkAtRefreshIngress, MailContentListReceipt pageReceipt)
    {
        if (!Volatile.Read(ref originalMoveListNeedsPostEffectRefresh) ||
            watermarkAtRefreshIngress !=
                Interlocked.Read(ref originalMoveEffectWatermark)) return;
        await PublishOriginalMoveOnActorAsync(() =>
        {
            if (!IsCurrentOriginalMoveActor ||
                !Volatile.Read(ref originalMoveListNeedsPostEffectRefresh) ||
                watermarkAtRefreshIngress !=
                    Interlocked.Read(ref originalMoveEffectWatermark) ||
                !HasVerifiedMailContentPresentation ||
                mailContentListReceipt is not { } current ||
                !ReferenceEquals(current, pageReceipt) ||
                !OwnsMailContentListReceipt(current) ||
                !MailLoading.IsReady) return;
            Volatile.Write(ref originalMoveListNeedsPostEffectRefresh, false);
            try { AnnounceOriginalMoveUndoAvailability(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
        });
    }

    private Task CloseOriginalMoveOwnership()
    {
        CancellationTokenSource? cancellation;
        CancellationTokenSource? undoCancellation;
        Task settlement;
        Task undoSettlement;
        Task publication;
        lock (originalMoveGate)
        {
            if (originalMoveCloseJoin is not null) return originalMoveCloseJoin;
            originalMoveClosed = true;
            cancellation = originalMoveCancellation;
            undoCancellation = originalMoveUndoCancellation;
            settlement = originalMoveSettlement?.Task ?? Task.CompletedTask;
            undoSettlement = originalMoveUndoSettlement?.Task ?? Task.CompletedTask;
            try { publication = originalMoveHandoff?.CloseAdmission() ?? Task.CompletedTask; }
            catch (Exception error) when (error is not OutOfMemoryException)
            { publication = Task.FromException(error); }
            originalMoveCloseJoin = Task.WhenAll(settlement, undoSettlement, publication);
        }
        try { cancellation?.Cancel(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { /* The admitted store producer remains in the exact close join. */ }
        try { undoCancellation?.Cancel(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { /* The admitted restore producer remains in the exact close join. */ }
        return originalMoveCloseJoin;
    }
}
