// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Transient, bounded original effect receipts; full tasks are retained by the
    // existing mutation owner. A later view cannot reinterpret these as new rows.
    private IReadOnlyList<MessageStateEffectResult> lastOriginalStateResults = [];
    private long originalStateBatchPresentationEpoch;

    private string OriginalStateText(string key) =>
        ShellLocalization["mail.bulk.original-state." + key].Text;

    private string OriginalStateText(string key, string action, int completed, int total) =>
        ShellLocalization.Format("mail.bulk.original-state." + key,
            [action, completed.ToString(System.Globalization.CultureInfo.InvariantCulture),
                total.ToString(System.Globalization.CultureInfo.InvariantCulture)]).Text;

    private string OriginalStateCountText(string key, int count) =>
        ShellLocalization.Format("mail.bulk.original-state." + key,
            [count.ToString(System.Globalization.CultureInfo.InvariantCulture)]).Text;

    private (bool Committed, Exception? Failure) SetOriginalStateBatchRunning(long epoch, bool running) =>
        SetOwnedMailBatchRunning(() => epoch == Interlocked.Read(ref originalStateBatchPresentationEpoch), running);

    // One physical admission/release primitive shared by original Mail batches.
    // The caller supplies only its existing operation ownership predicate.
    private (bool Committed, Exception? Failure) SetOwnedMailBatchRunning(Func<bool> owns, bool running)
    {
        if (!owns() || IsBulkActionRunning == running) return (false, null);
        // This command commits its shared admission before any callback. A
        // generated PropertyChanging event could otherwise admit another bulk
        // action while the backing flag still described the old state.
        isBulkActionRunning = running;
        Exception? notificationFailure = null;
        try { OnIsBulkActionRunningChanged(running); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { notificationFailure = error; }
        if (owns() && IsBulkActionRunning == running)
        {
            try { OnPropertyChanged(nameof(IsBulkActionRunning)); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                notificationFailure = notificationFailure is null ? error :
                    new AggregateException(notificationFailure, error);
            }
        }
        return (true, notificationFailure);
    }

    private sealed record OriginalStateRow(
        MessageRowViewModel Row, MailMessageSummary Summary, long SummaryRevision,
        AccountNodeViewModel Account, AccountSpecialFolderPolicySnapshot AccountLifetime,
        RemoteMessageLocation Location, bool ExpectedBit, bool SupportsReplay);

    private sealed record OriginalStateBatch(
        MailContentListReceipt List, long ContentGeneration,
        AccountNodeViewModel SelectedAccount, long AccountSetterRevision,
        long AccountIntentRevision, MessageRowViewModel? SelectedMessage,
        long MessageSetterRevision, long MessageStorageRevision,
        long BulkSelectionIntentRevision, OriginalStateRow[] Rows,
        object? Actor);

    private OriginalStateBatch? CaptureOriginalStateBatch(bool flag, out bool readOnlyArchive)
    {
        readOnlyArchive = false;
        if (disposed || Volatile.Read(ref startupShutdownRequested) ||
            statusPresentationActor is not { IsCurrentActor: true } actor ||
            !HasVerifiedMailContentPresentation || mailContentPresentationLeaseGate.IsHeld ||
            mailContentListReceipt is not { } list || !OwnsMailContentListReceipt(list) ||
            selectedAccount is not { } selected || IsBulkActionRunning || IsAccountLifecycleBusy ||
            Volatile.Read(ref selectedReaderLabelInFlight) ||
            Volatile.Read(ref selectedReaderLabelListNeedsPostEffectRefresh)) return null;
        var rows = TargetRows().ToArray();
        if (rows.Length is 0 or > 1024) return null;
        var items = new OriginalStateRow[rows.Length];
        for (var index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            var summary = row.Summary;
            if (!messageRows.StagedContains(row) ||
                (!selected.IsUnified && summary.AccountId != selected.Id)) return null;
            if (LegacySampleMailboxIdentity.IsReservedAccountId(summary.AccountId)) return null;
            if (IsReadOnlyLocalArchive(summary.AccountId))
            {
                readOnlyArchive = true;
                return null;
            }
            if (string.IsNullOrWhiteSpace(summary.LocalIncarnationToken)) return null;
            var matchingAccounts = Accounts.Where(account => !account.IsUnified &&
                string.Equals(account.Id, summary.AccountId, StringComparison.Ordinal)).Take(2).ToArray();
            if (matchingAccounts.Length != 1 ||
                matchingAccounts[0].SpecialFolderPolicySnapshot is not { } lifetime ||
                lifetime.AccountId != summary.AccountId ||
                lifetime.AccountIncarnationId != matchingAccounts[0].AccountIncarnationId) return null;
            var folder = MoveTargets.Where(candidate =>
                candidate.AccountId == summary.AccountId && candidate.FolderId == summary.FolderId)
                .Take(2).ToArray();
            if (folder.Length != 1) return null;
            var path = folder[0].ProviderPath;
            var replay = ResolveAccountCapability(summary.AccountId).SupportsProviderReplay;
            if (string.IsNullOrWhiteSpace(path) && !replay) path = folder[0].Name;
            if (string.IsNullOrWhiteSpace(path)) return null;
            items[index] = new(row, summary, row.SummaryRevision, matchingAccounts[0], lifetime,
                new(path, summary.ProviderMessageId ?? summary.Id),
                flag ? summary.IsFlagged : summary.IsRead, replay);
        }
        var batch = new OriginalStateBatch(list, mailContentPresentationLeaseGate.Generation,
            selected, selectedAccountSetterRevision, selectedAccountSelectionIntentRevision,
            selectedMessage, selectedMessageSetterRevision, selectedMessageStorageRevision,
            Interlocked.Read(ref bulkSelectionIntentRevision), items, actor);
        return OwnsOriginalStateBatch(batch) ? batch : null;
    }

    private bool OwnsOriginalStateBatch(OriginalStateBatch batch)
    {
        if (disposed || Volatile.Read(ref startupShutdownRequested) ||
            statusPresentationActor is not { IsCurrentActor: true } actor ||
            !ReferenceEquals(actor, batch.Actor) ||
            !mailContentPresentationLeaseGate.CanRead(batch.ContentGeneration) ||
            !ReferenceEquals(mailContentListReceipt, batch.List) ||
            !OwnsMailContentListReceipt(batch.List) ||
            !ReferenceEquals(selectedAccount, batch.SelectedAccount) ||
            selectedAccountSetterRevision != batch.AccountSetterRevision ||
            selectedAccountSelectionIntentRevision != batch.AccountIntentRevision ||
            !ReferenceEquals(selectedMessage, batch.SelectedMessage) ||
            selectedMessageSetterRevision != batch.MessageSetterRevision ||
            selectedMessageStorageRevision != batch.MessageStorageRevision ||
            Interlocked.Read(ref bulkSelectionIntentRevision) != batch.BulkSelectionIntentRevision)
            return false;
        var current = TargetRows().ToArray();
        if (current.Length != batch.Rows.Length) return false;
        for (var index = 0; index < current.Length; index++)
        {
            var item = batch.Rows[index];
            if (!ReferenceEquals(current[index], item.Row) ||
                !messageRows.StagedContains(item.Row) ||
                !Accounts.Contains(item.Account) ||
                item.Account.SpecialFolderPolicySnapshot is not { } currentLifetime ||
                currentLifetime.LocalGeneration != item.AccountLifetime.LocalGeneration ||
                currentLifetime.ProviderKind != item.AccountLifetime.ProviderKind ||
                currentLifetime.AccountIncarnationId != item.AccountLifetime.AccountIncarnationId ||
                item.Row.SummaryRevision != item.SummaryRevision ||
                item.Row.Summary.AccountId != item.Summary.AccountId ||
                item.Row.Summary.Id != item.Summary.Id ||
                item.Row.Summary.LocalIncarnationToken != item.Summary.LocalIncarnationToken ||
                item.Row.Summary.FolderId != item.Summary.FolderId ||
                item.Row.Summary.ProviderMessageId != item.Summary.ProviderMessageId ||
                item.Row.Summary.IsRead != item.Summary.IsRead ||
                item.Row.Summary.IsFlagged != item.Summary.IsFlagged ||
                IsReadOnlyLocalArchive(item.Summary.AccountId)) return false;
            var folders = MoveTargets.Where(candidate =>
                candidate.AccountId == item.Summary.AccountId &&
                candidate.FolderId == item.Summary.FolderId).Take(2).ToArray();
            if (folders.Length != 1 ||
                (folders[0].ProviderPath ?? (item.SupportsReplay ? null : folders[0].Name)) !=
                    item.Location.FolderProviderPath) return false;
        }
        return true;
    }

    // The headless worker has no SynchronizationContext. An awaited lower
    // operation never grants VM affinity to its continuation. Reuse the
    // existing joined MailContent actor transport for each synchronous step.
    private Task<bool> PublishOriginalStateBatchStepAsync(
        bool boundHeadless, Func<bool> step) =>
        boundHeadless
            ? PublishMailContentRefreshProjectionAsync(step, CancellationToken.None)
            : Task.FromResult(step());

    private async Task RunOriginalStateBatchAsync(bool flag)
    {
        var boundHeadless = statusPresentationActor is { IsHeadless: true, IsCurrentActor: true } headless &&
            mcpHeadlessHost is not null && ReferenceEquals(mcpHeadlessHost.Binding, headless) &&
            !mailContentActorHandoffUnavailable;
        var live = statusPresentationActor is { IsHeadless: false, IsCurrentActor: true } &&
            Avalonia.Threading.Dispatcher.UIThread.CheckAccess() &&
            SynchronizationContext.Current is Avalonia.Threading.AvaloniaSynchronizationContext;
        if (!live && !boundHeadless)
        {
            if (!disposed && statusPresentationActor is { IsCurrentActor: true })
                StatusText = OriginalStateText("live-only");
            return;
        }
        var batch = CaptureOriginalStateBatch(flag, out var readOnlyArchive);
        if (batch is null)
        {
            if (!disposed && !IsBulkActionRunning &&
                statusPresentationActor is { IsCurrentActor: true })
            {
                var count = TargetRows().Take(1025).Count();
                StatusText = readOnlyArchive ? LocalArchiveReadOnlyNotice :
                    OriginalStateText(count switch
                    {
                        0 => "empty",
                        > 1024 => "limit",
                        _ => "changed"
                    });
            }
            return;
        }
        if (!CanMutateMessages(batch.Rows.Select(item => item.Row).ToArray()) ||
            !OwnsOriginalStateBatch(batch)) return;
        var title = OriginalStateText(flag ? "flag" : "mark-read");
        var epoch = Interlocked.Increment(ref originalStateBatchPresentationEpoch);
        var followupOrigin = new OriginalStateBatchFollowup(batch, epoch);
        bool Present() => epoch == Interlocked.Read(ref originalStateBatchPresentationEpoch) &&
            OwnsOriginalStateBatch(batch);
        var results = new List<MessageStateEffectResult>(batch.Rows.Length);
        lastOriginalStateResults = results;
        var committed = 0;
        var consideredRows = 0;
        var alreadyReadInView = 0;
        string CompletedText() => flag
            ? OriginalStateCountText("flag-complete", committed)
            : OriginalStateText("read-complete", title, committed, alreadyReadInView);
        var held = false;
        var ownsBusyReservation = false;
        Exception? originalFailure = null;
        try
        {
            var entry = SetOriginalStateBatchRunning(epoch, running: true);
            ownsBusyReservation = entry.Committed;
            if (entry.Failure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(entry.Failure).Throw();
            if (!ownsBusyReservation || !Present()) { held = true; return; }
            if (Present()) BulkActionProgress = 0;
            if (Present()) BulkActionStatus = OriginalStateText("progress", title, 0, batch.Rows.Length);
            foreach (var item in batch.Rows)
            {
                if (!await PublishOriginalStateBatchStepAsync(boundHeadless, Present))
                { held = true; break; }
                var kind = flag
                    ? item.ExpectedBit ? MessageOperationKind.Unflag : MessageOperationKind.Flag
                    : MessageOperationKind.MarkRead;
                if (!flag && item.ExpectedBit)
                {
                    consideredRows++;
                    alreadyReadInView++;
                    if (!await PublishOriginalStateBatchStepAsync(boundHeadless, () =>
                        {
                            if (!Present()) return false;
                            BulkActionProgress = Math.Clamp((double)consideredRows / batch.Rows.Length, 0, 1);
                            if (!Present()) return false;
                            BulkActionStatus = OriginalStateText("progress", title, consideredRows, batch.Rows.Length);
                            return Present();
                        })) { held = true; break; }
                    continue;
                }
                var source = new ExplicitMessageStateSource(
                    item.Summary.AccountId, item.AccountLifetime.LocalGeneration,
                    item.AccountLifetime.ProviderKind, item.AccountLifetime.AccountIncarnationId,
                    item.Summary.Id,
                    item.Summary.LocalIncarnationToken!);
                var request = new MessageStateEffectRequest(
                    source, item.Summary.FolderId, item.Location, kind, item.ExpectedBit);
                MessageStateEffectResult result;
                string? attemptedQueueId = null;
                Exception? entryFailure = null;
                var rowActorRefused = false;
                if (!item.SupportsReplay)
                {
                    Task<MessageStateEffectResult>? entered = null;
                    var published = false;
                    try { published = await PublishOriginalStateBatchStepAsync(boundHeadless, () =>
                        {
                            if (!Present()) return false;
                            entered = commandService.ApplyOriginalMessageStateEffectAsync(
                                request, CancellationToken.None);
                            return true;
                        }); }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    { entryFailure = error; }
                    if (!published) held = rowActorRefused = true;
                    if (entered is null)
                    {
                        if (entryFailure is not null) throw entryFailure;
                        held = true;
                        break;
                    }
                    try { result = await entered; }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    { throw entryFailure is null ? error : new AggregateException(error, entryFailure); }
                }
                else
                {
                    var selection = await accountConfigurationStore.CaptureCurrentSelectionAsync(
                        source.AccountId, CancellationToken.None);
                    if (!await PublishOriginalStateBatchStepAsync(boundHeadless, Present))
                    { held = true; break; }
                    var admission = await accountConfigurationStore.AcquireSameSelectedAdmissionAsync(
                        selection, CancellationToken.None);
                    MessageStateEffectResult? observed = null;
                    Exception? bodyFailure = null;
                    Exception? retirementFailure = null;
                    try
                    {
                        var payload = kind == MessageOperationKind.MarkRead
                            ? (object)new MarkReadMailOperation(item.Location, true)
                            : new FlagMailOperation(item.Location, kind == MessageOperationKind.Flag);
                        var operation = new QueuedMailOperation(
                            $"{kind.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}", kind,
                            source.AccountId, source.MessageId, DateTimeOffset.UtcNow,
                            ProviderNeutralMailOperationPayloads.Serialize(kind, payload), 0)
                        { CreationIdentity = admission.Identity };
                        attemptedQueueId = operation.Id;
                        Task<MessageStateEffectResult>? entered = null;
                        var published = false;
                        try { published = await PublishOriginalStateBatchStepAsync(boundHeadless, () =>
                            {
                                if (!Present()) return false;
                                entered = commandService.ApplyOriginalMessageStateEffectAsync(
                                    request, operation, admission, CancellationToken.None);
                                return true;
                            }); }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        { entryFailure = error; }
                        if (!published) held = rowActorRefused = true;
                        if (entered is not null) observed = await entered;
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    { bodyFailure = error; }
                    finally
                    {
                        try { await admission.DisposeAsync(); }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        { retirementFailure = error; }
                    }
                    if (bodyFailure is not null)
                    {
                        var failures = new[] { bodyFailure, entryFailure, retirementFailure }
                            .Where(error => error is not null).Select(error => error!).ToArray();
                        throw failures.Length == 1 ? failures[0] : new AggregateException(failures);
                    }
                    if (held && observed is null)
                    {
                        var refusal = entryFailure ?? retirementFailure;
                        if (refusal is not null)
                            throw entryFailure is not null && retirementFailure is not null
                                ? new AggregateException(entryFailure, retirementFailure) : refusal;
                        break;
                    }
                    if (observed is null)
                        throw new InvalidOperationException("The original state effect returned no result.");
                    result = retirementFailure is null ? observed : observed with
                    {
                        CleanupHeld = true,
                        Failure = observed.Failure is null ? retirementFailure :
                            new AggregateException(observed.Failure, retirementFailure),
                        ReviewDetail = "The account writer cleanup did not settle."
                    };
                }
                if (result.Source != source || result.Kind != kind ||
                    result.CommittedQueueOperationId !=
                        (result.Disposition == MessageStateEffectDisposition.Committed
                            ? attemptedQueueId : null) ||
                    result.AttemptedQueueOperationId !=
                        (result.Disposition == MessageStateEffectDisposition.Unconfirmed
                            ? attemptedQueueId : null))
                    throw new InvalidOperationException("The state result differs from the original message effect.");
                results.Add(result);
                if (result.Disposition is MessageStateEffectDisposition.Committed or
                    MessageStateEffectDisposition.NoEffect)
                    consideredRows++;
                if (result.Disposition == MessageStateEffectDisposition.Committed)
                {
                    committed++;
                    if (result.CleanupHeld) held = true;
                }
                else held = true;
                if (entryFailure is not null)
                    throw result.Failure is null ? entryFailure :
                        new AggregateException(result.Failure, entryFailure);
                if (result.Failure is not null) throw result.Failure;
                if (result.Disposition == MessageStateEffectDisposition.Unconfirmed)
                    throw new InvalidOperationException("The original state effect did not return a verified local result.");
                if (result.CleanupHeld)
                    throw new InvalidOperationException(
                        "The original state effect returned an unsettled cleanup result.");
                if (!await PublishOriginalStateBatchStepAsync(boundHeadless, () =>
                    {
                        if (!Present()) return false;
                        if (result.Disposition == MessageStateEffectDisposition.Committed)
                            AddAudit("User", flag ? kind == MessageOperationKind.Flag ?
                                "Flagged" : "Unflagged" : "Marked read", "One message");
                        if (!Present()) return false;
                        BulkActionProgress = Math.Clamp((double)consideredRows / batch.Rows.Length, 0, 1);
                        if (!Present()) return false;
                        BulkActionStatus = OriginalStateText("progress", title, consideredRows, batch.Rows.Length);
                        return Present();
                    })) { held = true; break; }
                if (rowActorRefused) break;
            }
            if (committed > 0)
            {
                var historicalAdmitted = await PublishOriginalStateBatchStepAsync(boundHeadless, () =>
                {
                    if (!Present()) return false;
                    QueueHistoricalMailOwnershipAfterLocalChange();
                    return Present();
                });
                if (!historicalAdmitted) held = true;
                if (historicalAdmitted)
                {
                    var backlogAdmitted = await PublishOriginalStateBatchStepAsync(boundHeadless, Present);
                    if (backlogAdmitted)
                        await RefreshSyncBacklogStateAsync(originalBatch: followupOrigin);
                    else held = true;
                }
                if (followupOrigin.Held) held = true;
                if (!flag && !held)
                {
                    var badgeAdmitted = await PublishOriginalStateBatchStepAsync(boundHeadless, Present);
                    if (badgeAdmitted)
                        await RefreshNotificationBadgeAsync(CancellationToken.None,
                            refreshWitness: followupOrigin);
                    else held = true;
                }
                if (followupOrigin.Held) held = true;
                if (!held)
                {
                    Task? page = null;
                    Exception? pageAdmissionFailure = null;
                    var pageTurnSettled = false;
                    try { pageTurnSettled = await PublishOriginalStateBatchStepAsync(boundHeadless, () =>
                        {
                            if (!Present()) return false;
                            BulkActionProgress = Math.Clamp((double)consideredRows / batch.Rows.Length, 0, 1);
                            if (!Present()) return false;
                            BulkActionStatus = CompletedText();
                            if (!Present()) return false;
                            StatusText = OriginalStateCountText("confirmed", committed);
                            if (!Present()) return false;
                            page = LoadMessagesAsync(CancellationToken.None);
                            return true;
                        }); }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    { pageAdmissionFailure = error; }
                    if (page is not null)
                    {
                        try { await page; }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        {
                            throw pageAdmissionFailure is null ? error :
                                new AggregateException(pageAdmissionFailure, error);
                        }
                    }
                    if (pageAdmissionFailure is not null) throw pageAdmissionFailure;
                    if (!pageTurnSettled) held = true;
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { held = true; originalFailure = error; throw; }
        finally
        {
            Exception? presentationFailure = null;
            void RetainPresentationFailure(Exception error) =>
                presentationFailure = presentationFailure is null ? error :
                    new AggregateException(presentationFailure, error);
            var finalTurnEntered = false;
            var finalTurnSettled = false;
            try
            {
                finalTurnSettled = await PublishOriginalStateBatchStepAsync(boundHeadless, () =>
                {
                    finalTurnEntered = true;
                    try
                    {
                        if (epoch == Interlocked.Read(ref originalStateBatchPresentationEpoch))
                        {
                            if (Present())
                                BulkActionProgress = Math.Clamp((double)consideredRows / batch.Rows.Length, 0, 1);
                            if (Present())
                                BulkActionStatus = held
                                    ? OriginalStateText("held", title, committed, batch.Rows.Length)
                                    : CompletedText();
                            if (Present())
                            {
                                var confirmed = ReferenceEquals(lastOriginalStateResults, results)
                                    ? lastOriginalStateResults.Count(value =>
                                        value.Disposition == MessageStateEffectDisposition.Committed)
                                    : committed;
                                StatusText = OriginalStateCountText(
                                    held ? "confirmed-held" : "confirmed", confirmed);
                            }
                        }
                    }
                    catch (Exception notificationFailure) when (notificationFailure is not OutOfMemoryException)
                    { RetainPresentationFailure(notificationFailure); }
                    finally
                    {
                        // Release the physical reservation on the bound actor
                        // after all entered children have joined. A failed
                        // notification cannot strand this command's admission.
                        try
                        {
                            if (ownsBusyReservation)
                            {
                                var release = SetOriginalStateBatchRunning(epoch, running: false);
                                if (release.Failure is not null)
                                    RetainPresentationFailure(release.Failure);
                            }
                        }
                        catch (Exception releaseFailure) when (releaseFailure is not OutOfMemoryException)
                        { RetainPresentationFailure(releaseFailure); }
                    }
                    return true;
                });
            }
            catch (Exception publicationFailure) when (publicationFailure is not OutOfMemoryException)
            { RetainPresentationFailure(publicationFailure); }
            if (!finalTurnSettled)
                RetainPresentationFailure(new InvalidOperationException(
                    "The original batch final actor turn did not settle."));
            if (!finalTurnEntered && ownsBusyReservation)
            {
                RetainPresentationFailure(new InvalidOperationException(
                    "The original batch actor could not settle its busy reservation."));
            }
            if (presentationFailure is not null)
                throw originalFailure is null ? presentationFailure :
                    new AggregateException(originalFailure, presentationFailure);
        }
    }
}
