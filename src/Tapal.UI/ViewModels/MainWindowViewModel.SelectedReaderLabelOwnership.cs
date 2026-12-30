using CommunityToolkit.Mvvm.Input;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed record SelectedReaderLabelReviewItem(
    long Admission, string Context, string LocalResult,
    string QueueObservation, string ReaderObservation,
    bool CanAcknowledge);

public sealed partial class MainWindowViewModel
{
    private const int MaximumRetainedSelectedReaderLabelOutcomes = 128;

    private sealed record SelectedReaderLabelOrigin(
        MailContentListReceipt List,
        VerifiedMailReaderReceipt Reader,
        MailReaderAdmissionWitness ReaderAdmission,
        AccountNodeViewModel Account,
        string AccountIncarnation,
        MessageRowViewModel Row,
        MailMessageSummary Summary,
        long SummaryRevision,
        FolderMoveTargetViewModel SourceFolder,
        string SourceRoute,
        MessageDetailViewModel Detail,
        LabelCategoryTargetViewModel? ApplyTarget,
        MessageLabelViewModel? RemoveTarget,
        string LabelId,
        string LabelName,
        string? LabelProviderPath,
        bool Apply,
        bool QueueToProvider,
        long TargetIntent,
        long RemoveIntent,
        long HeadlineVersion);

    private sealed record SelectedReaderLabelOutcome(
        long Admission,
        MessageLabelEffectRequest Request,
        MessageLabelEffectResult Effect,
        string? AttemptedQueueOperationId,
        DateTimeOffset? AttemptedQueueCreatedAt,
        string AccountName,
        string MessageSubject,
        string LabelName,
        bool EffectIdentityHeld,
        bool FollowUpPending,
        bool WriterCleanupHeld,
        string QueueObservation,
        string ReaderObservation,
        DateTimeOffset? QueueObservedAt = null,
        bool QueueReviewHeld = false);

    private readonly object selectedReaderLabelGate = new();
    private readonly List<SelectedReaderLabelOutcome> selectedReaderLabelOutcomes = [];
    private TaskCompletionSource<bool>? selectedReaderLabelSettlement;
    private bool selectedReaderLabelClosed;
    private bool selectedReaderLabelInFlight;
    private bool selectedReaderLabelListNeedsPostEffectRefresh;
    private long selectedReaderLabelEffectWatermark;
    private long selectedReaderLabelAdmission;
    private long selectedReaderLabelTargetIntentRevision;
    private long selectedReaderLabelTargetStorageRevision;
    private int selectedReaderLabelTargetNotificationDebt;
    private int selectedReaderLabelTargetPublicationDepth;
    private long selectedReaderLabelOutcomeRevision;
    private bool selectedReaderLabelOutcomeNotificationDebt;
    private int selectedReaderLabelOutcomeAnnouncementDepth;
    private long selectedReaderLabelReviewedAdmission;
    private long selectedReaderLabelReviewedRevision;
    private TaskCompletionSource<bool>? selectedReaderLabelReviewSettlement;
    private bool selectedReaderLabelReviewInFlight;
    private long selectedReaderLabelReviewAttempt;

    public IReadOnlyList<SelectedReaderLabelReviewItem>
        SelectedReaderLabelReviewItems
    {
        get
        {
            lock (selectedReaderLabelGate)
                return selectedReaderLabelOutcomes
                    .Select(ToSelectedReaderLabelReviewItem).ToArray();
        }
    }

    public string SelectedReaderLabelReviewSummary
    {
        get
        {
            lock (selectedReaderLabelGate)
                return selectedReaderLabelOutcomes.Count == 0
                    ? "No label results need review in this session."
                    : $"{selectedReaderLabelOutcomes.Count} local label result(s) retained. Provider delivery is not confirmed here.";
        }
    }

    private static SelectedReaderLabelReviewItem ToSelectedReaderLabelReviewItem(
        SelectedReaderLabelOutcome outcome)
    {
        static string Clip(string value) => value.Length <= 160
            ? value : value[..157] + "...";
        var context = $"{Clip(outcome.AccountName)} · {Clip(outcome.MessageSubject)} · " +
            $"{(outcome.Request.Apply ? "Apply" : "Remove")} {Clip(outcome.LabelName)}";
        var localResult = outcome.FollowUpPending
            ? "Local result is settling; acknowledgment is unavailable."
            : outcome.EffectIdentityHeld ||
              outcome.Effect.Disposition == MessageLabelEffectDisposition.Unconfirmed
                ? "Local effect is unconfirmed; no retry was started."
                : outcome.Effect.Disposition == MessageLabelEffectDisposition.Committed
                    ? outcome.Effect.MembershipChanged
                        ? "Local label membership changed."
                        : "Local label operation committed; membership was already in the requested state."
                    : outcome.Effect.VerifiedExactAlreadySettledMembership &&
                      !outcome.EffectIdentityHeld
                        ? "Exact local membership was already settled; no new effect was started."
                        : "Original label source was not verified; no local effect was confirmed.";
        if (outcome.WriterCleanupHeld || outcome.Effect.CleanupHeld)
            localResult += " Cleanup needs review.";
        var queueObservation = outcome.QueueObservedAt is { } observedAt
            ? $"{(outcome.QueueReviewHeld ? "Current queue check unavailable. Earlier observation: " : string.Empty)}" +
              $"{outcome.QueueObservation} Observed locally {observedAt.ToLocalTime():yyyy-MM-dd HH:mm zzz}."
            : outcome.QueueObservation;
        return new SelectedReaderLabelReviewItem(outcome.Admission, context,
            localResult, queueObservation,
            outcome.ReaderObservation,
            !outcome.FollowUpPending);
    }

    private bool AnnounceSelectedReaderLabelOutcomes() =>
        AnnounceSelectedReaderLabelOutcomes(out _);

    private bool AnnounceSelectedReaderLabelOutcomes(
        out long announcedRevision)
    {
        announcedRevision = 0;
        if (!IsSelectedReaderLabelActor) return false;
        long revision;
        lock (selectedReaderLabelGate)
        {
            if (selectedReaderLabelClosed) return false;
            revision = selectedReaderLabelOutcomeRevision;
            selectedReaderLabelOutcomeNotificationDebt = true;
        }
        bool StillOwnsAnnouncement()
        {
            if (!IsSelectedReaderLabelActor) return false;
            lock (selectedReaderLabelGate)
                return !selectedReaderLabelClosed &&
                    revision == selectedReaderLabelOutcomeRevision;
        }
        ++selectedReaderLabelOutcomeAnnouncementDepth;
        try
        {
            OnPropertyChanged(nameof(SelectedReaderLabelReviewItems));
            if (!StillOwnsAnnouncement()) return false;
            OnPropertyChanged(nameof(SelectedReaderLabelReviewSummary));
            if (!StillOwnsAnnouncement()) return false;
            lock (selectedReaderLabelGate)
            {
                if (selectedReaderLabelClosed ||
                    revision != selectedReaderLabelOutcomeRevision)
                    return false;
                selectedReaderLabelOutcomeNotificationDebt = false;
                announcedRevision = revision;
            }
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // An observer may have missed the current value. Explicit Review
            // replays both events before acknowledgment can resume.
            lock (selectedReaderLabelGate)
                if (revision == selectedReaderLabelOutcomeRevision)
                    selectedReaderLabelOutcomeNotificationDebt = true;
            return false;
        }
        finally { --selectedReaderLabelOutcomeAnnouncementDepth; }
    }

    private bool AnnounceAndArmSelectedReaderLabelReview()
    {
        if (!AnnounceSelectedReaderLabelOutcomes(out var announcedRevision) ||
            !IsSelectedReaderLabelActor) return false;
        lock (selectedReaderLabelGate)
        {
            if (selectedReaderLabelClosed ||
                selectedReaderLabelOutcomeRevision != announcedRevision ||
                selectedReaderLabelOutcomeNotificationDebt) return false;
            var oldest = selectedReaderLabelOutcomes.FirstOrDefault();
            if (oldest is { FollowUpPending: false })
            {
                selectedReaderLabelReviewedAdmission = oldest.Admission;
                selectedReaderLabelReviewedRevision = announcedRevision;
            }
        }
        return true;
    }

    [RelayCommand]
    private Task RefreshSelectedReaderLabelOutcomesAsync()
    {
        if (!IsSelectedReaderLabelActor ||
            selectedReaderLabelOutcomeAnnouncementDepth != 0)
            return Task.CompletedTask;
        SelectedReaderLabelOutcome? oldest;
        TaskCompletionSource<bool>? settlement = null;
        long attempt = 0;
        lock (selectedReaderLabelGate)
        {
            if (selectedReaderLabelClosed || selectedReaderLabelReviewInFlight)
                return Task.CompletedTask;
            oldest = selectedReaderLabelOutcomes.FirstOrDefault();
            if (oldest is { FollowUpPending: false,
                    AttemptedQueueOperationId: not null })
            {
                selectedReaderLabelReviewInFlight = true;
                attempt = ++selectedReaderLabelReviewAttempt;
                selectedReaderLabelReviewedAdmission = 0;
                settlement = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                selectedReaderLabelReviewSettlement = settlement;
            }
        }
        if (settlement is null)
        {
            AnnounceAndArmSelectedReaderLabelReview();
            return Task.CompletedTask;
        }
        return RunSelectedReaderLabelReviewAsync(
            oldest!, attempt, settlement);
    }

    private async Task RunSelectedReaderLabelReviewAsync(
        SelectedReaderLabelOutcome original, long attempt,
        TaskCompletionSource<bool> settlement)
    {
        string? currentObservation = null;
        DateTimeOffset? observedAt = null;
        try
        {
            var observed = await ObserveExactSelectedReaderLabelQueueAsync(
                original).ConfigureAwait(false);
            currentObservation = observed.Observation;
            observedAt = observed.ObservedAt;
            lock (selectedReaderLabelGate)
            {
                if (!selectedReaderLabelClosed &&
                    selectedReaderLabelReviewAttempt == attempt &&
                    selectedReaderLabelOutcomes.FirstOrDefault() is { } oldest &&
                    oldest.Admission == original.Admission)
                {
                    selectedReaderLabelOutcomes[0] = oldest with
                    {
                        QueueObservation = observedAt is null
                            ? oldest.QueueObservation
                            : currentObservation ?? oldest.QueueObservation,
                        QueueObservedAt = observedAt ?? oldest.QueueObservedAt,
                        QueueReviewHeld = observedAt is null
                    };
                    ++selectedReaderLabelOutcomeRevision;
                    selectedReaderLabelOutcomeNotificationDebt = true;
                }
            }
            try
            {
                _ = await PublishMailContentRefreshProjectionAsync(() =>
                {
                    if (!IsSelectedReaderLabelActor) return false;
                    lock (selectedReaderLabelGate)
                        if (selectedReaderLabelClosed ||
                            selectedReaderLabelReviewAttempt != attempt ||
                            selectedReaderLabelOutcomes.FirstOrDefault()
                                ?.Admission != original.Admission)
                            return false;
                    return AnnounceAndArmSelectedReaderLabelReview();
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // A retained review result and notification debt survive a
                // failed actor handoff. No queued work was retried.
            }
        }
        finally
        {
            lock (selectedReaderLabelGate)
            {
                if (ReferenceEquals(selectedReaderLabelReviewSettlement,
                        settlement))
                {
                    selectedReaderLabelReviewInFlight = false;
                    selectedReaderLabelReviewSettlement = null;
                }
                settlement.TrySetResult(true);
            }
        }
    }

    [RelayCommand]
    private void AcknowledgeOldestSelectedReaderLabelOutcome()
    {
        if (!IsSelectedReaderLabelActor ||
            selectedReaderLabelOutcomeAnnouncementDepth != 0) return;
        SelectedReaderLabelOutcome? acknowledged = null;
        lock (selectedReaderLabelGate)
        {
            if (selectedReaderLabelClosed ||
                selectedReaderLabelOutcomes.Count == 0 ||
                selectedReaderLabelOutcomes[0].FollowUpPending ||
                selectedReaderLabelOutcomeNotificationDebt ||
                selectedReaderLabelOutcomes[0].Admission !=
                    selectedReaderLabelReviewedAdmission ||
                selectedReaderLabelOutcomeRevision !=
                    selectedReaderLabelReviewedRevision) return;
            acknowledged = selectedReaderLabelOutcomes[0];
            selectedReaderLabelOutcomes.RemoveAt(0);
            ++selectedReaderLabelOutcomeRevision;
            selectedReaderLabelOutcomeNotificationDebt = true;
            selectedReaderLabelReviewedAdmission = 0;
        }
        AnnounceSelectedReaderLabelOutcomes();
        if (!IsSelectedReaderLabelActor) return;
        try
        {
            AddAudit("User", "Local label result reviewed",
                acknowledged.EffectIdentityHeld ||
                acknowledged.Effect.Disposition ==
                    MessageLabelEffectDisposition.Unconfirmed
                    ? "Unconfirmed local effect acknowledged; no retry was started."
                    : "Settled local label result acknowledged; provider delivery was not inferred.");
        }
        catch (Exception error) when (error is not OutOfMemoryException) { }
    }

    private bool IsSelectedReaderLabelActor =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        statusPresentationActor is { IsCurrentActor: true };

    private SelectedReaderLabelOrigin? CaptureSelectedReaderLabelOrigin(
        bool apply, MessageLabelViewModel? label)
    {
        if (!IsSelectedReaderLabelActor || mailContentActorHandoffUnavailable ||
            !HasVerifiedMailContentPresentation ||
            Volatile.Read(ref selectedReaderLabelTargetNotificationDebt) != 0 ||
            (!apply && Volatile.Read(
                ref selectedMessageLabelNotificationDebt) != 0) ||
            mailContentPresentationLeaseGate.IsHeld ||
            mailContentListReceipt is not { } list ||
            !OwnsMailContentListReceipt(list) ||
            CaptureCurrentVerifiedMailReader() is not
                { Completion.Kind: MailReaderCompletionKind.VerifiedContent } reader ||
            reader.Completion.Row is not { } row ||
            reader.Completion.VerifiedDetail is not { } detail ||
            !ReferenceEquals(row, selectedMessage) ||
            !ReferenceEquals(detail, selectedMessageDetail) ||
            !messageRows.StagedContains(row) ||
            string.IsNullOrWhiteSpace(row.Summary.LocalIncarnationToken) ||
            LegacySampleMailboxIdentity.IsReservedAccountId(row.AccountId) ||
            IsReadOnlyLocalArchive(row.AccountId) ||
            originalMoveInFlight || originalMoveListNeedsPostEffectRefresh ||
            selectedReaderLabelListNeedsPostEffectRefresh)
            return null;

        var accounts = Accounts.Where(item =>
                !item.IsUnified &&
                string.Equals(item.Id, row.AccountId, StringComparison.Ordinal))
            .Take(2).ToArray();
        if (accounts.Length != 1 ||
            string.IsNullOrWhiteSpace(accounts[0].AccountIncarnationId))
            return null;
        var account = accounts[0];
        var sourceFolders = MoveTargets.Where(item =>
                string.Equals(item.AccountId, row.AccountId,
                    StringComparison.Ordinal) &&
                string.Equals(item.FolderId, row.Summary.FolderId,
                    StringComparison.Ordinal))
            .Take(2).ToArray();
        if (sourceFolders.Length != 1) return null;
        var sourceFolder = sourceFolders[0];
        var originalRoute = !string.IsNullOrWhiteSpace(sourceFolder.ProviderPath)
            ? sourceFolder.ProviderPath
            : ResolveAccountCapability(row.AccountId).SupportsProviderReplay
                ? null : sourceFolder.Name;
        if (string.IsNullOrWhiteSpace(originalRoute)) return null;
        var applyTarget = apply ? selectedLabelTarget : null;
        var removeTarget = apply ? null : label;
        if (apply &&
            (applyTarget is null || !LabelTargets.Contains(applyTarget)) ||
            !apply &&
            (removeTarget is null || !detail.Labels.Contains(removeTarget)))
            return null;

        var labelId = apply ? applyTarget!.Id : removeTarget!.Id;
        var labelName = apply ? applyTarget!.Name : removeTarget!.Name;
        var providerPath = apply
            ? applyTarget!.ProviderPath : removeTarget!.ProviderPath;
        var labelAccount = apply
            ? applyTarget!.AccountId : removeTarget!.AccountId;
        if (!string.Equals(labelAccount, row.AccountId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(labelId) ||
            string.IsNullOrWhiteSpace(labelName)) return null;
        var capability = ResolveAccountCapability(row.AccountId);
        var origin = new SelectedReaderLabelOrigin(
            list, reader, CaptureMailReaderAdmissionWitness(), account,
            account.AccountIncarnationId!, row, row.Summary,
            row.SummaryRevision, sourceFolder, originalRoute, detail,
            applyTarget, removeTarget,
            labelId, labelName, providerPath, apply,
            !string.IsNullOrWhiteSpace(providerPath) &&
                capability.SupportsProviderReplay && capability.SupportsLabels,
            Interlocked.Read(ref selectedReaderLabelTargetIntentRevision),
            selectedMessageLabelSetterRevision,
            Interlocked.Read(ref forwardStatusAssignmentVersion));
        return OwnsSelectedReaderLabelOrigin(origin) ? origin : null;
    }

    private bool OwnsSelectedReaderLabelOrigin(SelectedReaderLabelOrigin origin)
    {
        if (!IsSelectedReaderLabelActor ||
            !ReferenceEquals(mailContentListReceipt, origin.List) ||
            !OwnsMailContentListReceipt(origin.List) ||
            !OwnsMailReaderAdmissionWitness(origin.ReaderAdmission) ||
            !ReferenceEquals(CaptureCurrentVerifiedMailReader(), origin.Reader) ||
            !ReferenceEquals(selectedMessageDetail, origin.Detail) ||
            !ReferenceEquals(selectedMessage, origin.Row) ||
            origin.Row.SummaryRevision != origin.SummaryRevision ||
            !ReferenceEquals(origin.Row.Summary, origin.Summary) ||
            !messageRows.StagedContains(origin.Row) ||
            !MoveTargets.Contains(origin.SourceFolder) ||
            !string.Equals(origin.SourceFolder.AccountId,
                origin.Summary.AccountId, StringComparison.Ordinal) ||
            !string.Equals(origin.SourceFolder.FolderId,
                origin.Summary.FolderId, StringComparison.Ordinal))
            return false;
        var accounts = Accounts.Where(item =>
                !item.IsUnified &&
                string.Equals(item.Id, origin.Summary.AccountId,
                    StringComparison.Ordinal))
            .Take(2).ToArray();
        if (accounts.Length != 1 ||
            !ReferenceEquals(accounts[0], origin.Account) ||
            !string.Equals(accounts[0].AccountIncarnationId,
                origin.AccountIncarnation, StringComparison.Ordinal))
            return false;
        return origin.Apply
            ? Interlocked.Read(ref selectedReaderLabelTargetIntentRevision) ==
                  origin.TargetIntent &&
              ReferenceEquals(selectedLabelTarget, origin.ApplyTarget) &&
              origin.ApplyTarget is not null &&
              LabelTargets.Contains(origin.ApplyTarget) &&
              string.Equals(origin.ApplyTarget.Id, origin.LabelId,
                  StringComparison.Ordinal) &&
              string.Equals(origin.ApplyTarget.Name, origin.LabelName,
                  StringComparison.Ordinal) &&
              string.Equals(origin.ApplyTarget.ProviderPath,
                  origin.LabelProviderPath, StringComparison.Ordinal)
            : selectedMessageLabelSetterRevision == origin.RemoveIntent &&
              ReferenceEquals(selectedMessageLabel, origin.RemoveTarget) &&
              origin.RemoveTarget is not null &&
              origin.Detail.Labels.Contains(origin.RemoveTarget);
    }

    private Task StartSelectedReaderLabelEffectAsync(
        bool apply, MessageLabelViewModel? label)
    {
        if (!AllowsAppEffect(TapalAppEffect.ProviderMailChanges)) return Task.CompletedTask;
        if (!IsSelectedReaderLabelActor) return Task.CompletedTask;
        var origin = CaptureSelectedReaderLabelOrigin(apply, label);
        if (origin is null)
        {
            TryPublishSelectedReaderLabelHold(
                "The original message, account or label is no longer verified. Refresh before changing its labels.");
            return Task.CompletedTask;
        }

        TaskCompletionSource<bool> settlement;
        long admission;
        string? refusal = null;
        lock (selectedReaderLabelGate)
        {
            if (selectedReaderLabelClosed || selectedReaderLabelInFlight ||
                selectedReaderLabelOutcomes.Count >=
                    MaximumRetainedSelectedReaderLabelOutcomes)
            {
                refusal = selectedReaderLabelClosed
                    ? null
                    : selectedReaderLabelInFlight
                        ? "A label change is still settling. No new change was started."
                        : "Label result capacity was reached. Review and acknowledge a settled result before another label change.";
                admission = 0;
                settlement = null!;
            }
            else
            {
                selectedReaderLabelInFlight = true;
                admission = ++selectedReaderLabelAdmission;
                settlement = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                selectedReaderLabelSettlement = settlement;
            }
        }
        if (settlement is null)
        {
            if (refusal is not null)
                TryPublishSelectedReaderLabelHold(refusal);
            return Task.CompletedTask;
        }

        // Start both original-source reads in this same actor turn. Neither a
        // later target choice nor a later account configuration is substituted
        // for this admission after either read yields.
        return RunSelectedReaderLabelEffectAsync(admission, origin, settlement);
    }

    private async Task RunSelectedReaderLabelEffectAsync(
        long admission, SelectedReaderLabelOrigin origin,
        TaskCompletionSource<bool> settlement)
    {
        Task<IReadOnlyList<MailFolder>>? folderTask = null;
        Task<IQueueCreationIdentitySelection>? writerTask = null;
        IQueueCreationIdentityAdmission? writer = null;
        MessageLabelEffectResult? result = null;
        MessageLabelEffectRequest? request = null;
        var enteredStore = false;
        var writerCleanupHeld = false;
        Task<MessageLabelEffectResult>? effectTask = null;
        QueuedMailOperation? operation = null;
        try
        {
            folderTask = queryService.ListFoldersAsync(
                origin.Summary.AccountId, CancellationToken.None);
            if (origin.QueueToProvider)
                writerTask = accountConfigurationStore.CaptureCurrentSelectionAsync(
                    origin.Summary.AccountId, CancellationToken.None);
            var folders = await folderTask.ConfigureAwait(false);
            var candidates = folders.Where(folder =>
                    string.Equals(folder.Id, origin.Summary.FolderId,
                        StringComparison.Ordinal) &&
                    string.Equals(folder.AccountId, origin.Summary.AccountId,
                        StringComparison.Ordinal))
                .Take(2).ToArray();
            if (candidates.Length != 1)
            {
                await PublishSelectedReaderLabelPreflightHoldAsync(origin,
                    "The original source folder changed. No label change was started.");
                return;
            }
            var folder = candidates[0];
            var path = !string.IsNullOrWhiteSpace(folder.ProviderPath)
                ? folder.ProviderPath
                : origin.QueueToProvider ? null : folder.Name;
            if (string.IsNullOrWhiteSpace(path) ||
                !string.Equals(path, origin.SourceRoute,
                    StringComparison.Ordinal) ||
                !string.Equals(folder.ProviderPath,
                    origin.SourceFolder.ProviderPath, StringComparison.Ordinal) ||
                !string.Equals(folder.Name, origin.SourceFolder.Name,
                    StringComparison.Ordinal))
            {
                await PublishSelectedReaderLabelPreflightHoldAsync(origin,
                    "The original source folder route changed. No label change was started.");
                return;
            }
            var location = new RemoteMessageLocation(
                path, origin.Summary.ProviderMessageId ?? origin.Summary.Id);
            request = new MessageLabelEffectRequest(
                origin.Summary.AccountId, origin.AccountIncarnation,
                origin.Summary.Id, origin.Summary.LocalIncarnationToken!,
                origin.Summary.FolderId, location, origin.LabelId,
                origin.LabelName, origin.LabelProviderPath, origin.Apply);

            if (writerTask is not null)
            {
                var selectedWriter = await writerTask.ConfigureAwait(false);
                if (!string.Equals(selectedWriter.Identity.AccountId,
                        origin.Summary.AccountId, StringComparison.Ordinal) ||
                    !string.Equals(selectedWriter.Identity.AccountIncarnationId,
                        origin.AccountIncarnation, StringComparison.Ordinal))
                {
                    await PublishSelectedReaderLabelPreflightHoldAsync(origin,
                        "The original account writer changed. No label change was started.");
                    return;
                }
                writer = await accountConfigurationStore
                    .AcquireSameSelectedAdmissionAsync(
                        selectedWriter, CancellationToken.None)
                    .ConfigureAwait(false);
                if (writer.Identity != selectedWriter.Identity)
                {
                    await PublishSelectedReaderLabelPreflightHoldAsync(origin,
                        "The original account writer changed. No label change was started.");
                    return;
                }
                var kind = origin.Apply ? MessageOperationKind.ApplyLabel
                    : MessageOperationKind.RemoveLabel;
                var payload = new LabelMailOperation(location,
                    origin.LabelProviderPath!, origin.LabelName);
                operation = new QueuedMailOperation(
                    Id: string.Concat(kind.ToString().ToLowerInvariant(),
                        "-", Guid.NewGuid().ToString("N")),
                    Kind: kind,
                    AccountId: request.AccountId,
                    MessageId: request.MessageId,
                    CreatedAt: DateTimeOffset.UtcNow,
                    SerializedPayload: ProviderNeutralMailOperationPayloads
                        .Serialize(kind, payload),
                    AttemptCount: 0) { CreationIdentity = writer.Identity };
            }

            // A typed store effect starts only within the original actor's
            // exact reader/list/target turn. Once it starts, view supersession
            // cannot cancel an ambiguous local commit.
            try
            {
                _ = await PublishMailContentRefreshProjectionAsync(() =>
                {
                    if (!OwnsSelectedReaderLabelOrigin(origin) ||
                        Volatile.Read(ref originalMoveInFlight) ||
                        Volatile.Read(ref originalMoveListNeedsPostEffectRefresh) ||
                        admission != Volatile.Read(ref selectedReaderLabelAdmission))
                        return false;
                    enteredStore = true;
                    effectTask = operation is null
                        ? commandService.UpdateMessageLabelWithEffectAsync(
                            request!, CancellationToken.None)
                        : commandService.UpdateMessageLabelWithEffectAsync(
                            request!, operation, writer!, CancellationToken.None);
                    return true;
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // A claimed actor turn can fail after it started the typed
                // effect. Its actual producer remains joined below.
            }
            if (effectTask is null)
            {
                if (enteredStore)
                    result = new MessageLabelEffectResult(
                        MessageLabelEffectDisposition.Unconfirmed,
                        request.AccountId, request.MessageId, request.LabelId,
                        request.Apply, false, null, operation?.Id, false,
                        "The local label effect did not return a task.");
                return;
            }
            result = await effectTask.ConfigureAwait(false);
            if (result is null)
                result = new MessageLabelEffectResult(
                    MessageLabelEffectDisposition.Unconfirmed,
                    request.AccountId, request.MessageId, request.LabelId,
                    request.Apply, false, null, operation?.Id, false,
                    "The local label effect returned no result.");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (request is not null)
                result = new MessageLabelEffectResult(
                    enteredStore ? MessageLabelEffectDisposition.Unconfirmed
                        : MessageLabelEffectDisposition.NoEffect,
                    request.AccountId, request.MessageId, request.LabelId,
                    request.Apply, false, null,
                    enteredStore ? operation?.Id : null, false,
                    error.GetType().Name);
            else
                await PublishSelectedReaderLabelPreflightHoldAsync(origin,
                    "The original label source could not be checked. No label change was started.");
        }
        finally
        {
            SelectedReaderLabelOutcome? outcome = null;
            if (request is not null && result is not null)
            {
                // The queued operation was fixed before entering the store.
                // Keep that admitted identity even if an independent service
                // returns a mismatched echo or throws after effect entry.
                var attemptedQueueOperationId = enteredStore
                    ? operation?.Id : null;
                var expectedCommittedQueueOperationId =
                    result.Disposition == MessageLabelEffectDisposition.Committed
                        ? attemptedQueueOperationId : null;
                var expectedAttemptedQueueOperationId =
                    result.Disposition == MessageLabelEffectDisposition.NoEffect
                        ? null : attemptedQueueOperationId;
                var identityHeld =
                    !string.Equals(result.AccountId, request.AccountId,
                        StringComparison.Ordinal) ||
                    !string.Equals(result.MessageId, request.MessageId,
                        StringComparison.Ordinal) ||
                    !string.Equals(result.LabelId, request.LabelId,
                        StringComparison.Ordinal) ||
                    result.Apply != request.Apply ||
                    !string.Equals(result.CommittedQueueOperationId,
                        expectedCommittedQueueOperationId,
                        StringComparison.Ordinal) ||
                    !string.Equals(result.AttemptedQueueOperationId,
                        expectedAttemptedQueueOperationId,
                        StringComparison.Ordinal);
                outcome = new SelectedReaderLabelOutcome(
                    admission, request, result, attemptedQueueOperationId,
                    enteredStore ? operation?.CreatedAt : null,
                    origin.Account.Name, origin.Summary.Subject,
                    origin.LabelName,
                    identityHeld,
                    FollowUpPending: true,
                    WriterCleanupHeld: false,
                    QueueObservation: attemptedQueueOperationId is null
                        ? "No provider action was queued for this local label result."
                        : "Exact local queue status is being checked; provider delivery is unknown.",
                    ReaderObservation:
                        "Original reader label chips need a verified refresh.");
                lock (selectedReaderLabelGate)
                {
                    // Retain the typed effect immediately at producer
                    // settlement, before any awaited issuer cleanup or actor
                    // callback can stall or fault.
                    selectedReaderLabelOutcomes.Add(outcome);
                    ++selectedReaderLabelOutcomeRevision;
                    selectedReaderLabelOutcomeNotificationDebt = true;
                    if (identityHeld ||
                        result.Disposition is (
                            MessageLabelEffectDisposition.Committed
                            or MessageLabelEffectDisposition.Unconfirmed) ||
                        enteredStore &&
                        result.Disposition == MessageLabelEffectDisposition.NoEffect &&
                        !result.VerifiedExactAlreadySettledMembership)
                    {
                        selectedReaderLabelListNeedsPostEffectRefresh = true;
                        Interlocked.Increment(
                            ref selectedReaderLabelEffectWatermark);
                    }
                }
            }
            if (folderTask is not null)
            {
                try { _ = await folderTask.ConfigureAwait(false); }
                catch (Exception error) when (error is not OutOfMemoryException) { }
            }
            if (writerTask is not null)
            {
                // A source-folder refusal must still observe the already
                // started original-writer capture before this slot settles.
                try { _ = await writerTask.ConfigureAwait(false); }
                catch (Exception error) when (error is not OutOfMemoryException) { }
            }
            if (writer is not null)
            {
                try { await writer.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { writerCleanupHeld = true; }
            }
            if (outcome is not null)
            {
                var observedQueue = await ObserveExactSelectedReaderLabelQueueAsync(
                    outcome).ConfigureAwait(false);
                var settledOutcome = outcome with
                {
                    // The page/reader follow-up is still part of this exact
                    // operation's joined settlement. Review may inspect the
                    // local result now, but acknowledgment waits for it.
                    FollowUpPending = true,
                    WriterCleanupHeld = writerCleanupHeld,
                    QueueObservation = observedQueue.Observation,
                    QueueObservedAt = observedQueue.ObservedAt,
                    QueueReviewHeld = outcome.AttemptedQueueOperationId is not null &&
                        observedQueue.ObservedAt is null
                };
                lock (selectedReaderLabelGate)
                {
                    var index = selectedReaderLabelOutcomes.FindIndex(item =>
                        item.Admission == admission);
                    if (index >= 0)
                    {
                        selectedReaderLabelOutcomes[index] = settledOutcome;
                        ++selectedReaderLabelOutcomeRevision;
                        selectedReaderLabelOutcomeNotificationDebt = true;
                    }
                }
                var readerVerified = false;
                try
                {
                    Task<MailContentListReceipt?>? refreshTask = null;
                    var refreshLaunchPublished = false;
                    try
                    {
                        refreshLaunchPublished =
                            await PublishMailContentRefreshProjectionAsync(() =>
                            {
                                AnnounceSelectedReaderLabelOutcomes();
                                var published = PublishSelectedReaderLabelOutcome(
                                    origin, settledOutcome);
                                if (enteredStore &&
                                    (settledOutcome.Effect.Disposition !=
                                        MessageLabelEffectDisposition.NoEffect ||
                                     !settledOutcome.EffectIdentityHeld &&
                                     settledOutcome.Effect
                                         .VerifiedExactAlreadySettledMembership) &&
                                    OwnsSelectedReaderLabelOrigin(origin) &&
                                    CaptureMailRefreshIntent() is { } refreshIntent &&
                                    string.Equals(refreshIntent.SelectedMessageAccountId,
                                        origin.Summary.AccountId,
                                        StringComparison.Ordinal) &&
                                    string.Equals(refreshIntent.SelectedMessageId,
                                        origin.Summary.Id,
                                        StringComparison.Ordinal))
                                {
                                    var accountSelectionIntent =
                                        selectedAccountSelectionIntentRevision;
                                    var folderSelectionIntent =
                                        selectedFolderSelectionIntentRevision;
                                    // The strict original-reader check runs
                                    // before the page owner clears selection.
                                    // Its own held transition then uses the
                                    // account/folder/view intent witness.
                                    bool OwnsOriginalReaderRefresh() => !disposed &&
                                        ReferenceEquals(selectedAccount,
                                            origin.List.Account) &&
                                        ReferenceEquals(selectedFolder,
                                            origin.List.Folder) &&
                                        selectedAccountSelectionIntentRevision ==
                                            accountSelectionIntent &&
                                        selectedFolderSelectionIntentRevision ==
                                            folderSelectionIntent &&
                                        mailWorkspaceSession.ViewGeneration ==
                                            origin.List.ViewGeneration &&
                                        MailRefreshSelectionsMatch(refreshIntent,
                                            includeContentSelection: false);
                                    bool OwnsBeforePageReservation() =>
                                        OwnsOriginalReaderRefresh() &&
                                        OwnsSelectedReaderLabelOrigin(origin) &&
                                        MailRefreshSelectionsMatch(refreshIntent);
                                    var continuity = new MailListContinuity(
                                        origin.Summary.AccountId, origin.Summary.Id,
                                        refreshIntent.RawDepth,
                                        ExpectedRefresh: refreshIntent);
                                    refreshTask = LoadMessagesWithVerifiedReceiptAsync(
                                        CancellationToken.None,
                                        OwnsOriginalReaderRefresh, continuity,
                                        mayPublishHeadline: static () => false,
                                        suppressAutomaticEffects: true,
                                        beforePageReservation:
                                            OwnsBeforePageReservation,
                                        requiredSelectedLocalIncarnationToken:
                                            origin.Summary.LocalIncarnationToken,
                                        verifyExactSelectedSource: token =>
                                            queryService
                                                .VerifyExactMessageLabelSnapshotAsync(
                                                    settledOutcome.Request,
                                                    token));
                                }
                                return published;
                            }, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        // An accepted callback may already have started the
                        // page producer. Its task is joined below regardless
                        // of the actor publication outcome.
                    }
                    MailContentListReceipt? refreshedPage = null;
                    if (refreshTask is not null)
                    {
                        try
                        {
                            refreshedPage = await refreshTask.ConfigureAwait(false);
                        }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        {
                            // The local result remains retained for review.
                        }
                    }
                    if (refreshLaunchPublished && refreshedPage is not null)
                        readerVerified = await PublishMailContentRefreshProjectionAsync(() =>
                        {
                            if (!ReferenceEquals(mailContentListReceipt,
                                    refreshedPage) ||
                                !OwnsMailContentListReceipt(refreshedPage) ||
                                CaptureCurrentVerifiedMailReader() is not
                                    { Completion: { Row: { } refreshedRow,
                                        VerifiedDetail: { } refreshedDetail } } ||
                                !string.Equals(refreshedRow.AccountId,
                                    origin.Summary.AccountId,
                                    StringComparison.Ordinal) ||
                                !string.Equals(refreshedRow.Id,
                                    origin.Summary.Id,
                                    StringComparison.Ordinal) ||
                                !string.Equals(refreshedRow.Summary
                                        .LocalIncarnationToken,
                                    origin.Summary.LocalIncarnationToken,
                                    StringComparison.Ordinal) ||
                                !ReferenceEquals(selectedMessageDetail,
                                    refreshedDetail)) return false;
                            var targetChips = refreshedDetail.Labels
                                .Where(label => string.Equals(label.Id,
                                    settledOutcome.Request.LabelId,
                                    StringComparison.Ordinal))
                                .Take(2).ToArray();
                            // The SQL verifier observes the original label
                            // definition, but the displayed chip also has to
                            // carry that same definition. A matching ID with
                            // stale text/route is not a verified reader chip.
                            return settledOutcome.Request.Apply
                                ? targetChips.Length == 1 &&
                                  string.Equals(targetChips[0].AccountId,
                                      settledOutcome.Request.AccountId,
                                      StringComparison.Ordinal) &&
                                  string.Equals(targetChips[0].Name,
                                      settledOutcome.Request.LabelName,
                                      StringComparison.Ordinal) &&
                                  string.Equals(targetChips[0].ProviderPath,
                                      settledOutcome.Request.LabelProviderPath,
                                      StringComparison.Ordinal)
                                : targetChips.Length == 0;
                        }, CancellationToken.None).ConfigureAwait(false);
                    if (enteredStore &&
                        settledOutcome.Effect.Disposition == MessageLabelEffectDisposition.Committed &&
                        !settledOutcome.EffectIdentityHeld &&
                        !Volatile.Read(ref selectedReaderLabelClosed) &&
                        !Volatile.Read(ref disposed))
                    {
                        try
                        {
                            _ = await PublishMailContentRefreshProjectionAsync(() =>
                            {
                                if (Volatile.Read(ref selectedReaderLabelClosed) ||
                                    Volatile.Read(ref disposed)) return false;
                                QueueHistoricalMailOwnershipAfterLocalChange();
                                return true;
                            }, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        {
                            // Keep the retained local outcome even if historical follow-up faults.
                        }
                        if (settledOutcome.Effect.CommittedQueueOperationId is not null &&
                            !Volatile.Read(ref selectedReaderLabelClosed) &&
                            !Volatile.Read(ref disposed))
                        {
                            try
                            {
                                await RefreshSyncBacklogStateAsync(refreshRecovery: false)
                                    .ConfigureAwait(false);
                            }
                            catch (Exception error) when (error is not OutOfMemoryException)
                            {
                                // Keep the retained local outcome even if backlog refresh faults.
                            }
                        }
                    }
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    // The immutable local result remains available for review.
                }
                lock (selectedReaderLabelGate)
                {
                    var index = selectedReaderLabelOutcomes.FindIndex(item =>
                        item.Admission == admission);
                    if (index >= 0)
                    {
                        selectedReaderLabelOutcomes[index] =
                            selectedReaderLabelOutcomes[index] with
                            {
                                FollowUpPending = false,
                                ReaderObservation = readerVerified
                                    ? "The selected label on the original reader matched the exact local source at the last check."
                                    : "Original reader label chips could not be verified; refresh the original message."
                            };
                        ++selectedReaderLabelOutcomeRevision;
                        selectedReaderLabelOutcomeNotificationDebt = true;
                    }
                }
                try
                {
                    _ = await PublishMailContentRefreshProjectionAsync(() =>
                        AnnounceSelectedReaderLabelOutcomes(),
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    // The retained result remains reviewable on a later turn.
                }
            }
            RetireSelectedReaderLabelOperation(settlement);
        }
    }

    private async Task<(string Observation, DateTimeOffset? ObservedAt)>
        ObserveExactSelectedReaderLabelQueueAsync(
            SelectedReaderLabelOutcome outcome)
    {
        if (outcome.AttemptedQueueOperationId is not { } queuedId)
            return ("No provider action was queued for this local label result.",
                null);
        try
        {
            var summaries = await localStore
                .ReadExactQueuedOperationSummaryNoQuarantineAsync(
                    queuedId, CancellationToken.None).ConfigureAwait(false);
            var observedAt = DateTimeOffset.UtcNow;
            var expectedKind = outcome.Request.Apply
                ? MessageOperationKind.ApplyLabel
                : MessageOperationKind.RemoveLabel;
            var observation = summaries.Count == 1 &&
                summaries[0] is { IdentityAvailable: true } summary &&
                string.Equals(summary.Id, queuedId,
                    StringComparison.Ordinal) &&
                string.Equals(summary.AccountId,
                    outcome.Request.AccountId,
                    StringComparison.Ordinal) &&
                string.Equals(summary.MessageId,
                    outcome.Request.MessageId,
                    StringComparison.Ordinal) &&
                summary.CreatedAt == outcome.AttemptedQueueCreatedAt &&
                summary.Kind == expectedKind
                    ? DescribeSelectedReaderLabelQueueStatus(
                        summary.QueueStatus)
                    : "Exact local queue entry could not be confirmed; provider delivery is unknown.";
            return (observation, observedAt);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return ("Local queue status could not be read; provider delivery is unknown.",
                null);
        }
    }

    private static string DescribeSelectedReaderLabelQueueStatus(string status) =>
        status switch
        {
            "pending" => "Local provider action is pending; delivery is not confirmed.",
            "processing" => "Local provider action is processing; delivery is not confirmed.",
            "paused" => "Local provider action is paused; review the queue before retrying.",
            "review_required" => "Local provider action needs review; no retry was started here.",
            "conflict" => "Local provider action has a conflict; no retry was started here.",
            "completed" => "Local queue marked the action complete; remote label state was not verified here.",
            "cancelled" => "Local provider action was cancelled; remote label state was not verified here.",
            _ => "Local provider action status is unavailable; delivery is unknown."
        };

    private bool PublishSelectedReaderLabelOutcome(
        SelectedReaderLabelOrigin origin, SelectedReaderLabelOutcome outcome)
    {
        if (!IsSelectedReaderLabelActor) return false;
        var committed = !outcome.EffectIdentityHeld &&
            outcome.Effect.Disposition ==
            MessageLabelEffectDisposition.Committed;
        var uncertain = outcome.EffectIdentityHeld ||
            outcome.Effect.Disposition ==
                MessageLabelEffectDisposition.Unconfirmed;
        try
        {
            AddAudit("User", origin.Apply
                    ? "Applied label/category" : "Removed label/category",
                committed
                    ? outcome.Effect.MembershipChanged
                        ? "Local label link changed; provider delivery is unconfirmed."
                        : "Local label operation acknowledged; membership was unchanged."
                    : uncertain
                        ? "Local label outcome is unconfirmed."
                        : "No local label change was confirmed.");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Retained result and review hold survive a missing audit event.
        }
        if (!OwnsSelectedReaderLabelOrigin(origin)) return false;
        var headline = committed
            ? outcome.WriterCleanupHeld || outcome.Effect.CleanupHeld
                ? "Label change saved locally; writer cleanup needs review. Refresh the original message before another action."
                : outcome.Effect.CommittedQueueOperationId is null
                    ? "Label change saved locally. Refresh the original message before another action."
                    : "Label change saved locally and queued; provider delivery is pending. Refresh the original message before another action."
            : uncertain
                ? "Label change outcome is unconfirmed. Refresh the original message before another action."
                : outcome.Effect.VerifiedExactAlreadySettledMembership &&
                  !outcome.EffectIdentityHeld
                    ? "Exact local label membership was already settled. Original reader labels are being checked."
                    : "Original label source could not be verified. No change was confirmed; refresh before another label action.";
        var version = origin.HeadlineVersion;
        if (Interlocked.Read(ref forwardStatusAssignmentVersion) != version)
            return false;
        return SetStatusText(headline, assignment =>
            assignment == version + 1 &&
            OwnsSelectedReaderLabelOrigin(origin));
    }

    private async Task PublishSelectedReaderLabelPreflightHoldAsync(
        SelectedReaderLabelOrigin origin, string copy)
    {
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!OwnsSelectedReaderLabelOrigin(origin) ||
                    Interlocked.Read(ref forwardStatusAssignmentVersion) !=
                        origin.HeadlineVersion) return false;
                return SetStatusText(copy, version =>
                    version == origin.HeadlineVersion + 1 &&
                    OwnsSelectedReaderLabelOrigin(origin));
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { }
    }

    private void TryPublishSelectedReaderLabelHold(string copy)
    {
        if (!IsSelectedReaderLabelActor) return;
        var version = Interlocked.Read(ref forwardStatusAssignmentVersion);
        try
        {
            if (Interlocked.Read(ref forwardStatusAssignmentVersion) == version)
                _ = SetStatusText(copy, assignment =>
                    assignment == version + 1 && IsSelectedReaderLabelActor);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { }
    }

    private void RetireSelectedReaderLabelOperation(
        TaskCompletionSource<bool> settlement)
    {
        lock (selectedReaderLabelGate)
        {
            if (ReferenceEquals(selectedReaderLabelSettlement, settlement))
            {
                selectedReaderLabelInFlight = false;
                // Retain the exact slot through all actor and cleanup work.
                settlement.TrySetResult(true);
                selectedReaderLabelSettlement = null;
            }
            else settlement.TrySetResult(true);
        }
    }

    private Task CloseSelectedReaderLabelOwnership()
    {
        lock (selectedReaderLabelGate)
        {
            selectedReaderLabelClosed = true;
            return Task.WhenAll(
                selectedReaderLabelSettlement?.Task ?? Task.CompletedTask,
                selectedReaderLabelReviewSettlement?.Task ?? Task.CompletedTask);
        }
    }

    private async Task ConfirmSelectedReaderLabelPostEffectRefreshAsync(
        long watermarkAtIngress, MailContentListReceipt completedPage)
    {
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                lock (selectedReaderLabelGate)
                {
                    if (!selectedReaderLabelListNeedsPostEffectRefresh ||
                        watermarkAtIngress <
                            selectedReaderLabelEffectWatermark ||
                        !ReferenceEquals(mailContentListReceipt, completedPage) ||
                        !OwnsMailContentListReceipt(completedPage) ||
                        !HasVerifiedMailContentPresentation ||
                        !MailLoading.IsReady)
                        return false;
                    selectedReaderLabelListNeedsPostEffectRefresh = false;
                    return true;
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { }
    }
}
