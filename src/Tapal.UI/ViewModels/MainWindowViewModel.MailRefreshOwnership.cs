using System.Collections.ObjectModel;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Availability DATA for one explicit Refresh. These receipts do not own a
    // producer, prove success or replace the coordinator's retirement/Close.
    private readonly record struct MailRefreshUndoIngress(
        long ExplicitIntent, StatusPresentationActorBinding? Actor,
        MailReaderAdmissionWitness Reader, string? AccountIncarnation,
        long AccountStorage, FolderNodeViewModel? Folder, long FolderIntent,
        long FolderStorage, MailboxSourceItemViewModel? Source, long SourceIntent,
        long SourceStorage, long FilterIntent, long SearchIntent,
        SavedSearchAccountScope? SavedScope, long AccountsRevision, bool ImportedOnly,
        long ListTransition, MailViewingListProjection Viewing,
        MailContentListReceipt? Page, VerifiedMailReaderReceipt? VerifiedReader,
        MessageDetailViewModel Detail, long DetailIntent, long DetailStorage);

    private sealed class MailRefreshUndoActivity(MailRefreshUndoIngress ingress)
    {
        internal MailRefreshUndoIngress Ingress { get; } = ingress;
        internal bool StartPending = true;
        internal bool Entered;
        internal bool Returned;
        internal FilesPageProducerAdmission Admission;
        internal FilesPageProducerCoordinator.Flight? Flight;
        internal Task? Producer;
        internal RefreshFolderProjectionProgress? Projection;
        internal MailRefreshIntent? Intent;
        internal Task<bool>? CompletionNotice;
        internal Exception? StartFailure;
        internal Exception? CompletionSetupFailure;
        internal Exception? FirstNoticeFailure;
        internal Exception? SecondNoticeFailure;
        internal Exception? ThirdNoticeFailure;
        internal Exception? FourthNoticeFailure;
        internal Exception? FifthNoticeFailure;

        internal void RetainNoticeFailure(Exception error)
        {
            if (FirstNoticeFailure is null) FirstNoticeFailure = error;
            else if (SecondNoticeFailure is null) SecondNoticeFailure = error;
            else if (ThirdNoticeFailure is null) ThirdNoticeFailure = error;
            else if (FourthNoticeFailure is null) FourthNoticeFailure = error;
            else FifthNoticeFailure ??= error;
        }
    }

    private MailRefreshUndoIngress mailRefreshUndoEntry;
    private MailRefreshUndoActivity? mailRefreshUndoActivity;
    private readonly object mailRefreshActiveUndoGate = new();
    private readonly List<MailRefreshUndoActivity> mailRefreshActiveUndoActivities = new();
    private Exception? mailRefreshUndoSourceNoticeFailure;

    private MailRefreshUndoIngress CaptureMailRefreshUndoIngress(long intent) => new(
        intent, statusPresentationActor, CaptureMailReaderAdmissionWitness(requireActor: false),
        selectedAccount?.AccountIncarnationId, selectedAccountStorageRevision,
        selectedFolder, selectedFolderSelectionIntentRevision, selectedFolderStorageRevision,
        selectedMailboxSource, selectedMailboxSourceSetterRevision, selectedMailboxSourceStorageRevision,
        activeMailboxSourceFilterIntentRevision, mailSearchFieldIntentRevision,
        activeSavedSearchAccountScope, historicalAccountNodes.Revision, advancedSearchImportedOnly,
        mailListTransitionGeneration, ListProjectionOf(Volatile.Read(ref viewingPreferencesPresentation)),
        mailContentListReceipt, Volatile.Read(ref verifiedMailReaderReceipt), selectedMessageDetail,
        selectedMessageDetailSetterRevision, selectedMessageDetailStorageRevision);

    private bool OwnsMailRefreshUndoIngress(MailRefreshUndoIngress source) =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        ReferenceEquals(statusPresentationActor, source.Actor) &&
        OwnsMailReaderAdmissionWitness(source.Reader, requireActor: false) &&
        string.Equals(selectedAccount?.AccountIncarnationId, source.AccountIncarnation, StringComparison.Ordinal) &&
        selectedAccountStorageRevision == source.AccountStorage &&
        ReferenceEquals(selectedFolder, source.Folder) &&
        selectedFolderSelectionIntentRevision == source.FolderIntent &&
        selectedFolderStorageRevision == source.FolderStorage &&
        ReferenceEquals(selectedMailboxSource, source.Source) &&
        selectedMailboxSourceSetterRevision == source.SourceIntent &&
        selectedMailboxSourceStorageRevision == source.SourceStorage &&
        activeMailboxSourceFilterIntentRevision == source.FilterIntent &&
        mailSearchFieldIntentRevision == source.SearchIntent &&
        ReferenceEquals(activeSavedSearchAccountScope, source.SavedScope) &&
        historicalAccountNodes.Revision == source.AccountsRevision &&
        mailListTransitionGeneration == source.ListTransition &&
        ListProjectionOf(Volatile.Read(ref viewingPreferencesPresentation)) == source.Viewing &&
        ReferenceEquals(mailContentListReceipt, source.Page) &&
        ReferenceEquals(Volatile.Read(ref verifiedMailReaderReceipt), source.VerifiedReader) &&
        ReferenceEquals(selectedMessageDetail, source.Detail) &&
        selectedMessageDetailSetterRevision == source.DetailIntent &&
        selectedMessageDetailStorageRevision == source.DetailStorage;

    private bool OwnsMailRefreshUndoActivity(MailRefreshUndoActivity activity) =>
        ReferenceEquals(Volatile.Read(ref mailRefreshUndoActivity), activity) &&
        Interlocked.Read(ref explicitMailRefreshHeadlineIntentRevision) == activity.Ingress.ExplicitIntent &&
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        ReferenceEquals(statusPresentationActor, activity.Ingress.Actor) &&
        // Exact initial identity stays in the ingress predicate. This SAME
        // progress alone can prove its predicted account reload postimage.
        (Volatile.Read(ref activity.Projection) is { } projection
            ? projection.OwnsCallerProgress() : OwnsMailRefreshUndoIngress(activity.Ingress));

    private static bool MailRefreshUndoAccountMatches(MessageMoveRowEffectReceipt row,
        string? accountId, string? incarnation) =>
        (accountId is null || string.Equals(row.AccountId, accountId, StringComparison.Ordinal)) &&
        (string.IsNullOrEmpty(incarnation) || string.IsNullOrEmpty(row.AccountIncarnationId) ||
         string.Equals(row.AccountIncarnationId, incarnation, StringComparison.Ordinal));

    private static bool MailRefreshUndoRouteMatches(MessageMoveRowEffectReceipt row,
        string? folderId, WellKnownFolder? kind)
    {
        var allFolders = string.IsNullOrWhiteSpace(folderId);
        return (allFolders || string.Equals(row.ObservedSourceFolderId, folderId, StringComparison.Ordinal)) &&
               (kind is null || row.ExpectedRoute.SourceFolderKind == kind) ||
               (allFolders || string.Equals(row.DestinationFolderId, folderId, StringComparison.Ordinal)) &&
               (kind is null || row.ExpectedRoute.DestinationFolderKind == kind);
    }

    private static bool MailRefreshUndoOverlaps(MailRefreshUndoActivity activity,
        OriginalMoveBatchEffectReceipt batch)
    {
        var scope = Volatile.Read(ref activity.Intent)?.Scope;
        foreach (var row in batch.Rows)
        {
            if (row.StoreEffect.Disposition != MessageMoveEffectDisposition.Committed) continue;
            if (scope is FolderMailQueryWindowScope folder)
            {
                if (MailRefreshUndoAccountMatches(row, folder.AccountId,
                        activity.Ingress.AccountIncarnation) &&
                    MailRefreshUndoRouteMatches(row, folder.FolderId, null)) return true;
            }
            else if (scope is UnifiedInboxMailQueryWindowScope)
            {
                if (MailRefreshUndoRouteMatches(row, null, WellKnownFolder.Inbox)) return true;
            }
            else if (scope is SearchMailQueryWindowScope search)
            {
                var query = search.Query;
                var incarnation = query.ExpectedAccountIncarnationId ??
                    (query.AccountIds.Count == 1 && string.Equals(query.AccountIds[0],
                        activity.Ingress.Reader.Account.Account?.Id, StringComparison.Ordinal)
                        ? activity.Ingress.AccountIncarnation : null);
                if ((query.AccountIds.Count == 0 || query.AccountIds.Contains(row.AccountId, StringComparer.Ordinal)) &&
                    MailRefreshUndoAccountMatches(row, null, incarnation) &&
                    MailRefreshUndoRouteMatches(row, query.FolderId, query.FolderKind)) return true;
            }
            else
            {
                // The original body has not supplied its typed query. Only a
                // proven original account boundary can establish disjointness.
                var source = activity.Ingress;
                var accountId = source.SavedScope?.AccountId ?? (source.ImportedOnly
                    ? ImportedMailAccountId : source.Reader.Account.Account is { IsUnified: false } account
                        ? account.Id : null);
                var incarnation = source.SavedScope?.AccountIncarnationId ??
                    (source.ImportedOnly ? null : source.AccountIncarnation);
                if (MailRefreshUndoAccountMatches(row, accountId, incarnation)) return true;
            }
        }
        return false;
    }

    private bool IsCurrentMailRefreshUndoBlocked(OriginalMoveBatchEffectReceipt? batch)
    {
        if (batch is null)
        {
            return false;
        }

        if (Volatile.Read(ref mailRefreshUndoActivity) is { } activity &&
            OwnsMailRefreshUndoActivity(activity) &&
            MailRefreshUndoOverlaps(activity, batch))
        {
            if (Volatile.Read(ref activity.StartPending))
            {
                return true;
            }

            if (!Volatile.Read(ref activity.Entered))
            {
                return HasActiveOverlappingMailRefreshUndoActivity(batch);
            }

            if (!Volatile.Read(ref activity.Returned))
            {
                return true;
            }

            if ((activity.Admission is FilesPageProducerAdmission.Closed or FilesPageProducerAdmission.CapacityHeld) &&
                Volatile.Read(ref activity.Producer) is null)
            {
                return HasActiveOverlappingMailRefreshUndoActivity(batch);
            }

            // RunCore may return an accepted Producer without entering its callback
            // after cancellation reentry. Missing Flight is held if this source is
            // still relevant; neither a terminal Producer nor a latest lookup fills it.
            if (Volatile.Read(ref activity.Producer) is not { } producer ||
                Volatile.Read(ref activity.Flight) is not { } flight ||
                !producer.IsCompleted || !flight.Retirement.Task.IsCompleted)
            {
                return true;
            }
        }

        return HasActiveOverlappingMailRefreshUndoActivity(batch);
    }

    private bool OwnsMailRefreshUndoPolicy(OriginalMoveBatchEffectReceipt batch,
        MailRefreshUndoActivity? captured)
    {
        var current = Volatile.Read(ref mailRefreshUndoActivity);
        return !IsCurrentMailRefreshUndoBlocked(batch) &&
            (ReferenceEquals(current, captured) || current is null ||
             !OwnsMailRefreshUndoActivity(current) || !MailRefreshUndoOverlaps(current, batch));
    }

    private bool CanNotifyMailRefreshUndo(StatusPresentationActorBinding? actor) =>
        ReferenceEquals(statusPresentationActor, actor) &&
        (actor is null ? Avalonia.Threading.Dispatcher.UIThread.CheckAccess() : actor.IsCurrentActor);

    private void NotifyMailRefreshUndoSourceChangedSafely()
    {
        try
        {
            if (!initialized || disposed || Volatile.Read(ref startupShutdownRequested)) return;
            var actor = statusPresentationActor;
            if (!CanNotifyMailRefreshUndo(actor)) return;
            var source = CaptureMailRefreshUndoIngress(Interlocked.Read(ref explicitMailRefreshHeadlineIntentRevision));
            bool Current() => CanNotifyMailRefreshUndo(actor) &&
                source.ExplicitIntent == Interlocked.Read(ref explicitMailRefreshHeadlineIntentRevision) &&
                OwnsMailRefreshUndoIngress(source);
            _ = NotifyMessageUndoChanged(Current);
        }
        catch (Exception error) { mailRefreshUndoSourceNoticeFailure ??= error; }
    }

    private void NotifyMailRefreshUndoActivitySafely(MailRefreshUndoActivity activity)
    {
        try
        {
            bool Current() => CanNotifyMailRefreshUndo(activity.Ingress.Actor) &&
                OwnsMailRefreshUndoActivity(activity);
            _ = NotifyMessageUndoChanged(Current);
        }
        catch (Exception error) { activity.RetainNoticeFailure(error); }
    }

    private void RegisterActiveMailRefreshUndoActivity(MailRefreshUndoActivity activity)
    {
        lock (mailRefreshActiveUndoGate)
        {
            PruneCompletedMailRefreshUndoActivitiesLocked();
            if (IsMailRefreshUndoActivityInFlight(activity) &&
                !mailRefreshActiveUndoActivities.Contains(activity))
            {
                mailRefreshActiveUndoActivities.Add(activity);
            }
        }
    }

    private void UnregisterActiveMailRefreshUndoActivity(MailRefreshUndoActivity activity)
    {
        lock (mailRefreshActiveUndoGate)
        {
            mailRefreshActiveUndoActivities.Remove(activity);
            PruneCompletedMailRefreshUndoActivitiesLocked();
        }
    }

    private bool HasActiveOverlappingMailRefreshUndoActivity(OriginalMoveBatchEffectReceipt batch)
    {
        if (disposed || Volatile.Read(ref startupShutdownRequested))
        {
            return false;
        }

        MailRefreshUndoActivity[]? snapshot;
        lock (mailRefreshActiveUndoGate)
        {
            PruneCompletedMailRefreshUndoActivitiesLocked();
            snapshot = mailRefreshActiveUndoActivities.Count == 0
                ? null
                : mailRefreshActiveUndoActivities.ToArray();
        }

        if (snapshot is null)
        {
            return false;
        }

        foreach (MailRefreshUndoActivity item in snapshot)
        {
            if (ReferenceEquals(statusPresentationActor, item.Ingress.Actor) &&
                IsMailRefreshUndoActivityInFlight(item) &&
                MailRefreshUndoOverlaps(item, batch))
            {
                return true;
            }
        }

        return false;
    }

    private void PruneCompletedMailRefreshUndoActivitiesLocked()
    {
        for (int index = mailRefreshActiveUndoActivities.Count - 1; index >= 0; index--)
        {
            if (!IsMailRefreshUndoActivityInFlight(mailRefreshActiveUndoActivities[index]))
            {
                mailRefreshActiveUndoActivities.RemoveAt(index);
            }
        }
    }

    private static bool IsMailRefreshUndoActivityInFlight(MailRefreshUndoActivity activity)
    {
        return Volatile.Read(ref activity.Producer) is { } producer &&
            Volatile.Read(ref activity.Flight) is { } flight &&
            (!producer.IsCompleted || !flight.Retirement.Task.IsCompleted);
    }

    private void RetainMailRefreshUndoCompletion(MailRefreshUndoActivity activity)
    {
        if (Volatile.Read(ref activity.Producer) is not { } producer ||
            Volatile.Read(ref activity.Flight) is not { } flight)
        {
            NotifyMailRefreshUndoActivitySafely(activity);
            return;
        }
        RegisterActiveMailRefreshUndoActivity(activity);
        try
        {
            activity.CompletionNotice = PublishMailContentRefreshProjectionAsync(() =>
            {
                UnregisterActiveMailRefreshUndoActivity(activity);
                bool Current() => CanNotifyMailRefreshUndo(activity.Ingress.Actor) &&
                    OwnsMailRefreshUndoActivity(activity);
                if (Current())
                {
                    return NotifyMessageUndoChanged(Current);
                }

                if (Volatile.Read(ref mailRefreshUndoActivity) is { } held &&
                    !ReferenceEquals(held, activity))
                {
                    bool HeldCurrent() => CanNotifyMailRefreshUndo(held.Ingress.Actor) &&
                        OwnsMailRefreshUndoActivity(held);
                    if (HeldCurrent() &&
                        (((held.Admission is FilesPageProducerAdmission.Closed or FilesPageProducerAdmission.CapacityHeld) &&
                            Volatile.Read(ref held.Producer) is null) ||
                         (Volatile.Read(ref held.Producer) is { } heldProducer &&
                          Volatile.Read(ref held.Flight) is { } heldFlight &&
                          heldProducer.IsCompleted &&
                          heldFlight.Retirement.Task.IsCompleted)))
                    {
                        return NotifyMessageUndoChanged(HeldCurrent);
                    }
                }

                if (!disposed && !Volatile.Read(ref startupShutdownRequested) &&
                    CanNotifyMailRefreshUndo(activity.Ingress.Actor))
                {
                    NotifyMailRefreshUndoSourceChangedSafely();
                    return true;
                }

                return false;
            }, CancellationToken.None, producer, flight.Retirement.Task, activity.RetainNoticeFailure);
        }
        catch (Exception error)
        {
            UnregisterActiveMailRefreshUndoActivity(activity);
            activity.CompletionSetupFailure ??= error;
        }
    }

    private sealed class MailRefreshProjectionCollection<T> : ObservableCollection<T>
    {
        private Func<bool>? nextMutationOwner;
        private long revision;
        internal long MutationRevision => Volatile.Read(ref revision);
        internal Func<bool>? NotificationContinuation { get; private set; }

        internal bool MutateOwned(Action mutation, Func<bool> owns)
        {
            if (!owns()) return false;
            var previous = nextMutationOwner;
            nextMutationOwner = owns;
            var expected = unchecked(revision + 1);
            try
            {
                mutation();
                return revision == expected && owns();
            }
            finally { nextMutationOwner = previous; }
        }

        private void Mutate(Action mutation)
        {
            var owner = nextMutationOwner;
            nextMutationOwner = null;
            var intent = ++revision;
            var previous = NotificationContinuation;
            NotificationContinuation = owner is null ? null : () => revision == intent && owner();
            try { mutation(); }
            finally { NotificationContinuation = previous; }
        }
        protected override void ClearItems() => Mutate(() => base.ClearItems());
        protected override void InsertItem(int index, T item) => Mutate(() => base.InsertItem(index, item));
        protected override void RemoveItem(int index) => Mutate(() => base.RemoveItem(index));
        protected override void SetItem(int index, T item) => Mutate(() => base.SetItem(index, item));
        protected override void MoveItem(int oldIndex, int newIndex) => Mutate(() => base.MoveItem(oldIndex, newIndex));
    }

    private static bool MutateMailRefreshCollection<T>(
        ObservableCollection<T> collection, Action mutation, Func<bool> owns) =>
        ((MailRefreshProjectionCollection<T>)collection).MutateOwned(mutation, owns);

    // Each follow-up stays with its original Refresh, state-batch, or Cleaning
    // Task. Publication currentness does not admit a new producer.
    private abstract record MailFollowupOrigin
    {
        internal abstract CancellationToken Token { get; }
    }

    private sealed record CleaningOwnedFollowup(MainWindowViewModel Owner) : MailFollowupOrigin
    {
        private int active = 1;
        internal override CancellationToken Token => CancellationToken.None;
        internal bool IsCurrent => Volatile.Read(ref active) == 1 &&
            Owner.CanContinueCleaningOwnedWork();
        internal void End() => Interlocked.Exchange(ref active, 0);
    }

    private sealed record OriginalStateBatchFollowup(OriginalStateBatch Batch, long Epoch)
        : MailFollowupOrigin
    {
        private int held;
        internal override CancellationToken Token => CancellationToken.None;
        internal bool Held => Volatile.Read(ref held) != 0;
        internal void MarkHeld() { Interlocked.Exchange(ref held, 1); }
    }

    // This receipt is carried by the existing joined Refresh producer.
    private sealed record MailRefreshPublicationWitness(
        FilesPageProducerCoordinator.Flight Flight,
        StatusPresentationActorBinding? Actor,
        SelectedAccountFlight AccountFlight, long AccountSelectionIntent,
        FolderNodeViewModel? Folder, long FolderIntent,
        long SourceRevision, long SearchIntent,
        long ViewGeneration, long LoadGeneration, CancellationToken LoadToken,
        long ContentGeneration, long ReaderGeneration,
        MailContentListReceipt? Page, VerifiedMailReaderReceipt? Reader,
        bool RequiresReleasedContent) : MailFollowupOrigin
    {
        internal override CancellationToken Token => LoadToken;
        internal LoadingStateViewModel.TransitionWitness? LoadingStatus { get; init; }
        internal MailContentPagePublicationReceipt? Publication { get; init; }
        internal Func<bool>? CallerContinuity { get; init; }
    }

    private MailRefreshPublicationWitness CaptureMailRefreshPublicationWitness(
        FilesPageProducerCoordinator.Flight flight, CancellationToken loadToken,
        bool requiresReleasedContent = false,
        LoadingStateViewModel.TransitionWitness? loadingStatus = null,
        MailContentPagePublicationReceipt? publication = null) => new(
            flight, statusPresentationActor,
            CaptureSelectedAccountFlight(), selectedAccountSelectionIntentRevision,
            selectedFolder, selectedFolderSelectionIntentRevision,
            selectedMailboxSourceStorageRevision, mailSearchFieldIntentRevision,
            mailWorkspaceSession.ViewGeneration, mailWorkspaceSession.LoadGeneration,
            loadToken, mailContentPresentationLeaseGate.Generation,
            mailWorkspaceSession.ReaderGeneration,
            publication?.List ?? mailContentListReceipt,
            publication is null ? Volatile.Read(ref verifiedMailReaderReceipt) : publication.Reader,
            requiresReleasedContent)
        { LoadingStatus = loadingStatus, Publication = publication };

    private bool OwnsMailRefreshPublicationWitness(
        MailRefreshPublicationWitness witness,
        LoadingStateViewModel.TransitionWitness? admittedLoading = null,
        bool requireReady = true) =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        witness.Flight.IsCurrent && !witness.Flight.Token.IsCancellationRequested &&
        witness.CallerContinuity?.Invoke() != false &&
        ReferenceEquals(statusPresentationActor, witness.Actor) &&
        (witness.Actor is null || witness.Actor.IsCurrentActor) &&
        !witness.LoadToken.IsCancellationRequested &&
        mailWorkspaceSession.OwnsLoad(witness.LoadGeneration, witness.LoadToken) &&
        OwnsSelectedAccountFlight(witness.AccountFlight) &&
        selectedAccountSelectionIntentRevision == witness.AccountSelectionIntent &&
        ReferenceEquals(selectedFolder, witness.Folder) &&
        selectedFolderSelectionIntentRevision == witness.FolderIntent &&
        selectedMailboxSourceStorageRevision == witness.SourceRevision &&
        mailSearchFieldIntentRevision == witness.SearchIntent &&
        mailWorkspaceSession.ViewGeneration == witness.ViewGeneration &&
        mailContentPresentationLeaseGate.Generation == witness.ContentGeneration &&
        mailWorkspaceSession.ReaderGeneration == witness.ReaderGeneration &&
        ReferenceEquals(mailContentListReceipt, witness.Page) &&
        ReferenceEquals(Volatile.Read(ref verifiedMailReaderReceipt), witness.Reader) &&
        (witness.LoadingStatus is not { } loadingWitness ||
            MailLoading.OwnsTransitionWitness(admittedLoading ?? loadingWitness)) &&
        (witness.Publication is not { } publication ||
            OwnsMailContentPagePublicationReceipt(publication, admittedLoading, requireReady: requireReady)) &&
        (!witness.RequiresReleasedContent ||
            witness.Page is not null && witness.Reader is not null &&
            (!requireReady || MailLoading.IsReady) &&
            mailContentPresentationLeaseGate.CanRead(witness.ContentGeneration) &&
            OwnsMailContentListReceipt(witness.Page) &&
            OwnsVerifiedMailReaderReceipt(witness.Reader));

    private bool OwnsMailFollowupOrigin(
        MailFollowupOrigin origin,
        LoadingStateViewModel.TransitionWitness? admittedLoading = null) =>
        origin switch
        {
            MailRefreshPublicationWitness refresh =>
                OwnsMailRefreshPublicationWitness(refresh, admittedLoading),
            CleaningOwnedFollowup cleaning => cleaning.IsCurrent,
            PublicBacklogFollowup backlog => backlog.IsCurrent,
            OriginalStateBatchFollowup batch =>
                !batch.Held &&
                batch.Epoch == Interlocked.Read(ref originalStateBatchPresentationEpoch) &&
                OwnsOriginalStateBatch(batch.Batch),
            _ => false
        };

    private Task<bool> PublishMailRefreshUiAsync(
        MailFollowupOrigin? witness, Func<Func<bool>, bool> publication,
        Func<LoadingStateViewModel.TransitionWitness?>? admittedLoading = null)
    {
        if (witness is null)
            return Task.FromResult(publication(static () => true));
        if (witness is CleaningOwnedFollowup or PublicBacklogFollowup)
        {
            bool Owns() => OwnsMailFollowupOrigin(witness);
            return Task.FromResult(Owns() && publication(Owns) && Owns());
        }
        if (witness is OriginalStateBatchFollowup batch)
            return PublishOriginalStateBatchFollowupAsync(batch, publication);
        if (witness is not MailRefreshPublicationWitness refresh)
            throw new InvalidOperationException("Unknown mail follow-up source.");
        return PublishMailContentRefreshProjectionAsync(() =>
        {
            bool Owns() => OwnsMailRefreshPublicationWitness(refresh, admittedLoading?.Invoke());
            return Owns() && publication(Owns) && Owns();
        }, refresh.LoadToken);
    }

    private async Task<bool> PublishOriginalStateBatchFollowupAsync(
        OriginalStateBatchFollowup batch, Func<Func<bool>, bool> publication)
    {
        if (batch.Held) return false;
        try
        {
            var entered = false;
            var publicationAccepted = false;
            var sourceOwnedAfter = false;
            var published = await PublishMailContentRefreshProjectionAsync(() =>
            {
                bool Owns() => OwnsMailFollowupOrigin(batch);
                if (!Owns()) return false;
                entered = true;
                publicationAccepted = publication(Owns);
                sourceOwnedAfter = Owns();
                return publicationAccepted && sourceOwnedAfter;
            }, batch.Token);
            // A notification already being handled can legitimately decline
            // its own candidate while this batch still owns the source. Only
            // lost transport/source or an accepted publication that failed to
            // settle holds the original batch's follow-up.
            if (!published && (!entered || !sourceOwnedAfter || publicationAccepted))
                batch.MarkHeld();
            return published;
        }
        catch
        {
            batch.MarkHeld();
            throw;
        }
    }

    private Task<bool> PublishMailRefreshActionAsync(
        MailFollowupOrigin? witness, Action action) =>
        PublishMailRefreshUiAsync(witness, owns =>
        {
            if (!owns()) return false;
            action();
            return owns();
        });

    private Task<bool> AdmitMailRefreshFollowupAsync(
        MailFollowupOrigin? witness) =>
        PublishMailRefreshUiAsync(witness, owns => owns());

    private enum MailRefreshFollowupKind { Outgoing, Priority, Security, DailyBrief, Cleanup, Import }
    private sealed record MailRefreshFollowupLease(MailRefreshFollowupKind Kind);
    private readonly object mailRefreshFollowupGate = new();
    private readonly MailRefreshFollowupLease?[] mailRefreshFollowupLeases = new MailRefreshFollowupLease?[6];

    private MailRefreshFollowupLease? AcquireMailRefreshFollowup(MailRefreshFollowupKind kind)
    {
        lock (mailRefreshFollowupGate)
        {
            if (mailRefreshFollowupLeases[(int)kind] is not null) return null;
            var dispatching = kind switch
            {
                MailRefreshFollowupKind.Outgoing => isSendDraftAttentionNotificationDispatching,
                MailRefreshFollowupKind.Priority => isPriorityPersonNotificationDispatching,
                MailRefreshFollowupKind.Security => isSecurityAttentionNotificationDispatching,
                MailRefreshFollowupKind.DailyBrief => isDailyBriefNotificationDispatching,
                MailRefreshFollowupKind.Cleanup => isCleanupOutcomeNotificationDispatching,
                _ => isImportRunOutcomeNotificationDispatching
            };
            if (dispatching) return null;
            var lease = new MailRefreshFollowupLease(kind);
            mailRefreshFollowupLeases[(int)kind] = lease;
            SetMailRefreshFollowupDispatching(kind, true);
            return lease;
        }
    }

    private void SetMailRefreshFollowupDispatching(MailRefreshFollowupKind kind, bool value)
    {
        switch (kind)
        {
            case MailRefreshFollowupKind.Outgoing: isSendDraftAttentionNotificationDispatching = value; break;
            case MailRefreshFollowupKind.Priority: isPriorityPersonNotificationDispatching = value; break;
            case MailRefreshFollowupKind.Security: isSecurityAttentionNotificationDispatching = value; break;
            case MailRefreshFollowupKind.DailyBrief: isDailyBriefNotificationDispatching = value; break;
            case MailRefreshFollowupKind.Cleanup: isCleanupOutcomeNotificationDispatching = value; break;
            case MailRefreshFollowupKind.Import: isImportRunOutcomeNotificationDispatching = value; break;
        }
    }

    private Task ReleaseMailRefreshFollowupAsync(MailRefreshFollowupLease? lease)
    {
        if (lease is null) return Task.CompletedTask;
        // This is private lease retirement, with no observable storage or callbacks.
        // It cannot depend on a bounded actor accepting another queue submission.
        lock (mailRefreshFollowupGate)
        {
            if (ReferenceEquals(mailRefreshFollowupLeases[(int)lease.Kind], lease))
            {
                mailRefreshFollowupLeases[(int)lease.Kind] = null;
                SetMailRefreshFollowupDispatching(lease.Kind, false);
            }
        }
        return Task.CompletedTask;
    }

    private async Task<bool> PublishJoinedMailRefreshProjectionAsync(
        Func<bool> publication, CancellationToken token, List<Task> descendants)
    {
        Exception? first = null;
        var published = false;
        try { published = await PublishMailContentRefreshProjectionAsync(publication, token); }
        catch (Exception error) { first = error; }
        // Every admitted descendant already runs. Join each retained task even
        // if another task or the actor publication faults; constructing an
        // aggregate task is not a prerequisite for this retirement path.
        for (var index = 0; index < descendants.Count; index++)
        {
            try { await descendants[index]; }
            catch (Exception error) { first ??= error; }
        }
        if (first is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        return published;
    }

    private void RecordMailRefreshReceiptFailures(int count, string eventLabel,
        MailFollowupOrigin? witness)
    {
        if (count <= 0) return;
        _ = AddAuditOwned("TAPAL", "Notification receipts unavailable",
            $"{count.ToString(System.Globalization.CultureInfo.InvariantCulture)} {eventLabel} decision receipt(s) could not be saved; private details omitted",
            () => witness is null || OwnsMailFollowupOrigin(witness));
    }

    private async Task<NotificationDeliveryResult?> ShowMailRefreshNotificationAsync(
        MailFollowupOrigin? witness,
        Func<Task<NotificationDeliveryResult>> start,
        Func<bool>? requiresCurrentEntry = null)
    {
        Task<NotificationDeliveryResult>? admitted = null;
        _ = await JoinStartedPreferenceProducerAsync(
            () => PublishMailRefreshActionAsync(witness, () =>
            {
                if (requiresCurrentEntry?.Invoke() ?? true) admitted = start();
            }),
            () => admitted);
        // Once entered, native acceptance and durable uncertainty/receipt
        // recording are awaited even when a callback supersedes the page.
        return admitted is null ? null : await admitted.ConfigureAwait(false);
    }

    private async Task RefreshOwnedBacklogAsync(
        MailFollowupOrigin witness, bool refreshRecovery)
    {
        var token = witness.Token;
        if (!await AdmitMailRefreshFollowupAsync(witness)) return;
        if (refreshRecovery)
        {
            var showRecovery = false;
            if (!await PublishMailRefreshUiAsync(witness, owns =>
                {
                    if (!owns()) return false;
                    providerIdentityRecoveryStateVersion++;
                    providerIdentityRecoveryCasesStale = true;
                    showRecovery = IsSettingsSection && IsSettingsDiagnosticsSection;
                    OnPropertyChanged(nameof(ProviderIdentityRecoverySummary));
                    return owns();
                })) return;
            if (showRecovery)
                await RefreshProviderIdentityRecoveryCasesAsync(witness);
        }
        await syncBacklogPageGate.WaitAsync(token);
        try
        {
            var collectionRevision = 0L;
            if (!await PublishSyncBacklogUiAsync(witness, owns =>
                {
                    if (!owns()) return false;
                    collectionRevision = SyncBacklogCollectionRevision;
                    return owns();
                })) return;
            var page = await localStore.ListQueuedOperationSummaryPageAsync(
                long.MinValue, 25, token);
            if (!await PublishSyncBacklogUiAsync(witness,
                    owns => PublishSyncBacklogPage(page, collectionRevision, owns))) return;
        }
        finally { syncBacklogPageGate.Release(); }
        if (!await AdmitMailRefreshFollowupAsync(witness)) return;
        await RefreshHeldSendItemsAsync(witness);
        var summaryEpoch = 0L;
        if (!await PublishMailRefreshActionAsync(witness, () =>
                summaryEpoch = Interlocked.Increment(ref scheduledSendSummaryPresentationEpoch))) return;
        var latestUndoableSend = await localStore.GetLatestScheduledSendCancellationSnapshotAsync(
            undoSendClock.GetUtcNow(), token);
        if (!await PublishMailRefreshUiAsync(witness, owns =>
            {
                bool Owns() => owns() &&
                    summaryEpoch == Volatile.Read(ref scheduledSendSummaryPresentationEpoch) &&
                    Volatile.Read(ref scheduledSendCancellationInProgress) == 0;
                if (!Owns()) return false;
                ReconcileUndoableSend(latestUndoableSend, Owns);
                return Owns();
            })) return;
        await RefreshNotificationBadgeAsync(token, refreshWitness: witness);
        if (!await AdmitMailRefreshFollowupAsync(witness)) return;
        await CheckSendDraftAttentionNotificationsAsync(token, witness);
        if (!await AdmitMailRefreshFollowupAsync(witness)) return;
        await CheckCleanupOutcomeNotificationsAsync(false, token, witness);
        if (!await AdmitMailRefreshFollowupAsync(witness)) return;
        await CheckImportRunOutcomeNotificationsAsync(token, witness);
    }

    // A generated string setter checks its equality only before notifying.
    // These fields additionally retain a per-field intent and probe the
    // carried receipt after every callback, including a newer equal choice.
    private bool TrySetMailRefreshField<T>(
        ref T field, T value, string name, ref long revision,
        Func<long> readRevision, Func<bool> owns,
        Action<Func<bool>>? changed = null)
    {
        if (!owns()) return false;
        var assignment = Interlocked.Increment(ref revision);
        bool Current() => readRevision() == assignment && owns();
        if (!Current()) return false;
        if (EqualityComparer<T>.Default.Equals(field, value)) return Current();
        OnPropertyChanging(name);
        if (!Current()) return false;
        field = value;
        if (changed is not null)
        {
            changed(Current);
            if (!Current()) return false;
        }
        OnPropertyChanged(name);
        return Current();
    }

    private bool NotifyMailRefreshStateChanged(Func<bool> owns)
    {
        // Refresh announces the mail state from this exact page/reader. The
        // page and account producers already publish their own derived sets.
        string[] names =
        [
            nameof(HasRealAccounts), nameof(ConnectedAccountCount),
            nameof(LocalArchiveCount), nameof(AccountSourceCountSummary),
            nameof(HasMessages), nameof(IsNoAccountState),
            nameof(IsNoAccountReadyState), nameof(IsExecutiveHomeVisible),
            nameof(IsInboxMailLayoutVisible), nameof(IsMailToolbarVisible),
            nameof(IsMailLoadingState), nameof(IsMailErrorState),
            nameof(IsMessageListEmpty), nameof(IsSearchNoResultsState),
            nameof(IsMailboxEmptyState), nameof(IsNoMessageSelectedState),
            nameof(SelectedMailboxTitle), nameof(MailWindowTitle),
            nameof(AdvancedSearchBuilderDetail),
            nameof(AdvancedSearchBuilderAccessibilityLabel)
        ];
        foreach (var name in names)
        {
            if (!owns()) return false;
            OnPropertyChanged(name);
        }
        return NotifySearchFolderExpansionChanged(owns) && owns();
    }
}
