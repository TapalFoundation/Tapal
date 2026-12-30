// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Core.Lifetime;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;
using Tapal.Providers.ImapSmtp.Sync;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly OperationAdmission imapHistoryAdmission = new(1);
    private static readonly AsyncLocal<InvocationMarker<HistoricalHeaderAction>?> currentHistoricalHeaderAction = new();
    private readonly OperationAdmission imapHistoryStopAdmission = new(1);
    private Task? imapHistoryStopTask, imapHistoryStopPublication;
    private OperationAdmission.Reservation? imapHistoryStopReservation;
    private bool imapHistoryStopBindingReturned;
    private Exception? imapHistoryStopFailure;
    private readonly List<HistoricalHeaderAction> imapHistoryActions = new(4);
    private readonly object imapHistoryGate = new();
    private HistoricalHeaderAction? activeImapHistoryAction;
    // A same-session local-view witness, never an old action/token or provider permission.
    private ImapHistoryWriteResult? lastSavedHistoricalPage;
    private long lastSavedHistoricalPageIntent;
    private ImapHistorySession? reviewedImapHistorySession;
    private long imapHistoryIntent;
    private bool imapHistoryCloseReserved;
    private string imapHistoryStatusKey = "mail.history.not-started";
    private bool HasReviewedHistorySurface => reviewedImapHistorySession is { } session &&
        selectedAccount is { } account && account.Id == session.Source.AccountId && selectedFolder is { } folder &&
        folder.Id == session.Source.LocalFolderId && folder.ProviderPath == session.Source.FolderProviderPath &&
        (account.AccountIncarnationId == session.Source.AccountIncarnationId || session.TargetActivation == ImapHistoryTargetActivation.InertImported);
    public string ImapHistoryStatus => ShellLocalization[HasReviewedHistorySurface || activeImapHistoryAction?.OriginalCurrent?.Invoke() == true
        ? imapHistoryStatusKey : "mail.history.not-started"].Text;
    public string ImapHistoryProgress => HasReviewedHistorySurface && reviewedImapHistorySession is { } session
        ? ShellLocalization.Format("mail.history.progress", [session.ScannedThroughUid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            session.HighWaterExclusive is { } high ? (high - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : "?", session.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture)]).Text
        : string.Empty;
    public string ImapHistoryAccessibleSummary
    {
        get
        {
            var status = ImapHistoryStatus;
            var progress = ImapHistoryProgress;
            return string.IsNullOrEmpty(progress) ? status : $"{status} {progress}";
        }
    }
    public bool IsImapHistoryAvailable => !disposed && initialized && !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref backgroundOwnedWorkClosed) && !imapHistoryCloseReserved && IsMailToolbarVisible &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        syncCoordinator is BackgroundSyncCoordinator && localStore is IImapHistoricalHeaderStore &&
        selectedAccount is { IsUnified: false, IsLocalArchive: false, AccountIncarnationId: not null } account &&
        account.IsSyncEnabled && account.Provider == Tapal.Core.Domain.MailProviderKind.ImapSmtp.ToString() &&
        selectedFolder is { IsUnified: false, ProviderPath: not null } folder && folder.AccountId == account.Id &&
        selectedAccountTransportSnapshot is { AccountIncarnationId: not null, WriterGeneration: not null } settings &&
        settings.AccountId == account.Id && settings.AccountIncarnationId == account.AccountIncarnationId &&
        (settings.SyncPolicy?.IsEnabled ?? true) &&
        !AccountConfigurationStore.IsConnectionVerificationHeld(settings) && settings.ProviderProfileId is not ("gmail" or "microsoft-graph");

    private bool HasImapHistoryDebt { get { lock (imapHistoryGate) return imapHistoryActions.Any(action => action.HasUnresolvedFailure); } }
    private HistoricalHeaderAction[] SnapshotImapHistoryActions() { lock (imapHistoryGate) return imapHistoryActions.ToArray(); }
    private bool CanStartImapHistory => IsImapHistoryAvailable && !HasImapHistoryDebt && imapHistoryStopFailure is null &&
        imapHistoryStopTask?.IsCompleted != false && activeImapHistoryAction?.Full.IsCompleted != false;
    private bool CanReviewImapHistory => IsImapHistoryAvailable && imapHistoryStopTask?.IsCompleted != false && activeImapHistoryAction?.Full.IsCompleted != false;
    private bool CanViewSavedMail => CanReviewImapHistory &&
        queryService is IMailQueryWindowService && TryCaptureReadableMailPage(out _, out _);
    private bool CanViewLastSavedPage => CanReviewImapHistory &&
        lastSavedHistoricalPage is { AppliedPage: not null } original &&
        reviewedImapHistorySession is { } reviewed &&
        reviewed.SessionId == original.Session.SessionId &&
        reviewed.Source == original.Session.Source &&
        original.Session.Source.AccountId == selectedAccount?.Id &&
        original.Session.Source.AccountIncarnationId == selectedAccount?.AccountIncarnationId &&
        original.Session.Source.LocalFolderId == selectedFolder?.Id &&
        original.Session.Source.FolderProviderPath == selectedFolder?.ProviderPath &&
        original.Session.Source.WriterGeneration == selectedAccountTransportSnapshot?.WriterGeneration &&
        TryCaptureReadableMailPage(out _, out _);
    public bool IsSavedHeadersOnlyMailView =>
        mailContentListReceipt?.ReaderPolicy == MailPageReadPolicy.SavedHeadersOnly &&
        TryCaptureReadableMailPage(out _, out var reader) &&
        reader!.Completion.Kind == MailReaderCompletionKind.EmptySelection;
    public bool IsExactHistoryPageView =>
        mailContentListReceipt is { HistoricalPage: not null } list &&
        OwnsMailContentListReceipt(list);
    public bool IsSavedHeadersPageNoticeVisible =>
        IsSavedHeadersOnlyMailView || IsExactHistoryPageView;
    public string SavedHeadersOnlyMailNotice => ShellLocalization[
        IsExactHistoryPageView ? "mail.history.page.notice" : "mail.history.saved.notice"].Text;
    public bool IsSavedHeadersMailFooterVisible =>
        IsMessagePagingStatusVisible || IsSavedHeadersPageNoticeVisible;
    private bool CanContinueImapHistory => CanStartImapHistory && reviewedImapHistorySession is
        { TargetActivation: ImapHistoryTargetActivation.LocalOriginal } session && session.Phase != ImapHistoryPhase.ExhaustedAsObserved &&
        session.Source.AccountId == selectedAccount!.Id && session.Source.AccountIncarnationId == selectedAccount.AccountIncarnationId &&
        session.Source.LocalFolderId == selectedFolder!.Id && session.Source.FolderProviderPath == selectedFolder.ProviderPath &&
        session.Source.WriterGeneration == selectedAccountTransportSnapshot!.WriterGeneration;
    private bool CanStopImapHistory => !disposed && (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        activeImapHistoryAction is { } action && !action.Full.IsCompleted && !imapHistoryCloseReserved && imapHistoryStopTask?.IsCompleted != false;

    private sealed class ExactHistoryPageChangedException : Exception
    {
        internal ExactHistoryPageChangedException() :
            base("The rows in the last saved page changed. Review the current folder before viewing that page.") { }
    }

    private sealed class HistoricalHeaderAction
    {
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly CancellationTokenSource Cancellation = new();
        internal readonly ImapHistoricalHeaderOperation Original = new();
        internal readonly ImapHistoricalHeaderOperation Pause = new();
        internal readonly ImapHistoryTransactionObservation ReviewTransaction = new();
        internal readonly CancellationToken Token;
        internal ImapSmtpAccountSettings Settings = null!;
        internal BackgroundSyncCoordinator Service = null!;
        internal Func<bool>? OriginalCurrent, OriginalSourceCurrent;
        internal Task Full = null!;
        internal OperationAdmission.Reservation? Reservation;
        internal bool BindingReturned;
        internal Exception? BindingFailure;
        internal Task? FinalPublication;
        internal Task? Producer;
        internal Task<IReadOnlyList<ImapHistorySession>>? LocalReview;
        internal Task<IReadOnlyList<ImapHistorySession>>? LocalReviewOriginal;
        internal Task<ImapHistoryWriteResult>? HeaderServiceOriginal;
        internal Task<ImapHistoryWriteResult>? HeaderServiceWorker;
        internal Task<ImapHistoryWriteResult>? PauseWrite;
        internal Task<ImapHistoryWriteResult>? PauseServiceOriginal;
        internal ImapHistoryWriteResult? Returned, ExactPage;
        internal ImapHistoryWriteResult? CommittedPage;
        internal long Intent;
        internal readonly ImapHistoryTransactionObservation ExactPageRead = new();
        internal readonly ImapHistoryTransactionObservation ExactPageRecheck = new();
        internal bool SavedHeadersOnly, ExactSavedPage;
        internal Func<CancellationToken>? SavedHeadersBegin;
        internal Func<bool>? SavedHeadersIngress, SavedHeadersSource;
        internal MailListContinuity? SavedHeadersContinuity;
        internal Task<MailContentListReceipt?>? SavedHeadersPage;
        internal MailContentListReceipt? SavedHeadersList;
        internal MailContentPagePublicationReceipt? SavedHeadersPublication;
        internal Exception? OriginalFailure, PublicationFailure, CancellationFailure, CancellationRetirementFailure, PauseFailure;
        internal bool CleanRequestedCancellation;
        internal bool KnownInputRefusal;
        internal bool CancellationDisposeReturned;
        internal HistoricalHeaderAction() => Token = Cancellation.Token;
        internal bool HasUnresolvedFailure => OriginalFailure is not null && !CleanRequestedCancellation && !KnownInputRefusal || PublicationFailure is not null ||
            CancellationFailure is not null || CancellationRetirementFailure is not null || PauseFailure is not null ||
            Original.AccountCleanupFailure is not null || Original.OperationCleanupFailure is not null || BindingFailure is not null;
    }
    private sealed class HistoricalHeaderInvocation : IDisposable
    {
        private readonly InvocationMarker<HistoricalHeaderAction>? prior;
        private readonly InvocationMarker<HistoricalHeaderAction> actual;
        internal HistoricalHeaderInvocation(HistoricalHeaderAction original)
        {
            prior = currentHistoricalHeaderAction.Value; actual = new(original);
            currentHistoricalHeaderAction.Value = actual;
        }
        public void Dispose() { actual.End(); currentHistoricalHeaderAction.Value = prior; }
    }

    [RelayCommand(CanExecute = nameof(CanStartImapHistory))]
    private Task StartImapHistory() => StartHistoricalHeaderAction(reviewOnly: false, continueSession: false);
    [RelayCommand(CanExecute = nameof(CanContinueImapHistory))]
    private Task ContinueImapHistory() => StartHistoricalHeaderAction(reviewOnly: false, continueSession: true);
    [RelayCommand(CanExecute = nameof(CanReviewImapHistory))]
    private Task ReviewImapHistory() => StartHistoricalHeaderAction(reviewOnly: true, continueSession: false);
    [RelayCommand(CanExecute = nameof(CanViewSavedMail))]
    private Task ViewSavedMail() => StartHistoricalHeaderAction(
        reviewOnly: true, continueSession: false, savedHeadersOnly: true);
    [RelayCommand(CanExecute = nameof(CanViewLastSavedPage))]
    private Task ViewLastSavedPage() => StartHistoricalHeaderAction(
        reviewOnly: true, continueSession: false, savedHeadersOnly: true, exactPage: true);

    private Task StartHistoricalHeaderAction(bool reviewOnly, bool continueSession,
        bool savedHeadersOnly = false, bool exactPage = false)
    {
        var returnedPage = exactPage ? lastSavedHistoricalPage : null;
        if (!(exactPage ? CanViewLastSavedPage : savedHeadersOnly ? CanViewSavedMail :
            reviewOnly ? CanReviewImapHistory : continueSession ? CanContinueImapHistory : CanStartImapHistory) ||
            exactPage && !ReferenceEquals(returnedPage, lastSavedHistoricalPage) ||
            SnapshotImapHistoryActions().Length >= 4 || !imapHistoryAdmission.TryReserve(out var reservation)) return Task.CompletedTask;
        // Freeze every original selected/configured operand and equal-value intent
        // BEFORE status/CanExecute callbacks, cancellation or provider admission.
        HistoricalHeaderAction? createdAction = null;
        var parentCreated = false;
        try
        {
        var account = CaptureSelectedAccountFlight(); var accountIntent = selectedAccountSelectionIntentRevision;
        var folder = selectedFolder!; var folderIntent = selectedFolderSelectionIntentRevision; var folderStorage = selectedFolderStorageRevision;
        var route = SelectedNavigationItem; var routeIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var actor = statusPresentationActor; var transport = selectedAccountTransportSnapshot!;
        var originalSettings = AccountConfigurationStore.ToSettings(transport);
        var searchIntent = mailSearchFieldIntentRevision; var searchExecution = mailSearchExecutionIntentRevision;
        var sourceFilterIntent = activeMailboxSourceFilterIntentRevision; var viewGeneration = mailWorkspaceSession.ViewGeneration;
        var service = (BackgroundSyncCoordinator)syncCoordinator; var historyStore = (IImapHistoricalHeaderStore)localStore;
        var session = continueSession ? reviewedImapHistorySession : null; var sessionId = session?.SessionId ?? Guid.NewGuid().ToString("N");
        var originalReviewedPageSession = exactPage ? reviewedImapHistorySession : null;
        var remoteFolder = new RemoteMailFolder(folder.Id, folder.Name, folder.ProviderPath!, folder.Kind, folder.Total, folder.Unread, false);
        var savedHeadersIntent = savedHeadersOnly ? CaptureMailRefreshIntent() : null;
        MailContentListReceipt? originalSavedList = null; VerifiedMailReaderReceipt? originalSavedReader = null;
        if (savedHeadersOnly && (savedHeadersIntent is null ||
            !TryCaptureReadableMailPage(out originalSavedList, out originalSavedReader)))
        { reservation.AbandonBeforeTask(); return Task.CompletedTask; }
        var savedHeadersCaption = LocalizationCaptionRevision;
        var intent = checked(++imapHistoryIntent); var action = new HistoricalHeaderAction
        { Settings = originalSettings, Service = service, SavedHeadersOnly = savedHeadersOnly,
          ExactSavedPage = exactPage, ExactPage = returnedPage, Intent = intent };
        createdAction = action; action.Reservation = reservation;
        bool Owns(bool requireActor = false) => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
            !Volatile.Read(ref backgroundOwnedWorkClosed) && !imapHistoryCloseReserved && intent == Volatile.Read(ref imapHistoryIntent) &&
            ReferenceEquals(actor, statusPresentationActor) && (!requireActor || actor is null || actor.IsCurrentActor) &&
            OwnsSelectedAccountFlight(account, requireActor) && accountIntent == selectedAccountSelectionIntentRevision &&
            ReferenceEquals(folder, selectedFolder) && folderIntent == selectedFolderSelectionIntentRevision && folderStorage == selectedFolderStorageRevision &&
            ReferenceEquals(route, SelectedNavigationItem) && routeIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
            ReferenceEquals(transport, selectedAccountTransportSnapshot) && searchIntent == mailSearchFieldIntentRevision &&
            searchExecution == mailSearchExecutionIntentRevision && sourceFilterIntent == activeMailboxSourceFilterIntentRevision &&
            (!exactPage || ReferenceEquals(originalReviewedPageSession, reviewedImapHistorySession)) &&
            viewGeneration == mailWorkspaceSession.ViewGeneration && ReferenceEquals(service, syncCoordinator) && ReferenceEquals(historyStore, localStore);
        action.OriginalCurrent = () => Owns(false);
        action.OriginalSourceCurrent = () => !disposed && ReferenceEquals(transport, selectedAccountTransportSnapshot) &&
            OwnsSelectedAccountFlight(account, false) && accountIntent == selectedAccountSelectionIntentRevision &&
            ReferenceEquals(folder, selectedFolder) && folderIntent == selectedFolderSelectionIntentRevision &&
            ReferenceEquals(service, syncCoordinator) && ReferenceEquals(historyStore, localStore);
        if (savedHeadersOnly)
        {
            bool SavedSource() => Owns(false) && savedHeadersCaption == LocalizationCaptionRevision;
            bool OriginalReadablePage() => TryCaptureReadableMailPage(out var list, out var reader) &&
                ReferenceEquals(list, originalSavedList) && ReferenceEquals(reader, originalSavedReader);
            action.SavedHeadersBegin = PrepareMailProjectionLoad(SavedSource, out var ingress,
                source => action.SavedHeadersSource = source, deferred: true,
                cancellationToken: action.Token);
            action.SavedHeadersIngress = () => ingress() && OriginalReadablePage();
            action.SavedHeadersContinuity = new MailListContinuity(
                null, null, exactPage ? returnedPage!.Applied : savedHeadersIntent!.RawDepth,
                ExpectedRefresh: savedHeadersIntent)
            {
                HistoricalPage = returnedPage,
                HistoricalPageRead = exactPage ? action.ExactPageRead : null,
                HistoricalPageRecheck = exactPage ? action.ExactPageRecheck : null
            };
        }
        action.Full = RunHistoricalHeaderActionAsync(action, service, historyStore, originalSettings, remoteFolder,
            folder.Id, sessionId, session, reviewOnly, Owns);
        parentCreated = true;
        lock (imapHistoryGate) imapHistoryActions.Add(action);
        activeImapHistoryAction = action;
        action.FinalPublication = PublishHistoricalHeaderAvailabilityAfterFullReturnAsync(action);
        try { reservation.Bind(action.Full); action.BindingReturned = true; }
        catch (Exception error)
        {
            action.BindingFailure ??= error;
            action.Start.TrySetException(error);
            throw;
        }
        action.Start.TrySetResult();
        return action.Full;
        }
        catch (Exception first)
        {
            if (!parentCreated)
            {
                reservation.AbandonBeforeTask();
                if (createdAction is not null)
                    try { createdAction.Cancellation.Dispose(); createdAction.CancellationDisposeReturned = true; }
                    catch (Exception cleanup) { createdAction.CancellationRetirementFailure = cleanup; throw new AggregateException(first, cleanup); }
            }
            else
            {
                // This is the actual encompassing parent, even when setup failed
                // before a producer entry or observer registration returned.
                createdAction!.BindingFailure ??= first;
                createdAction.Start.TrySetException(first);
            }
            throw;
        }
    }

    private async Task RunHistoricalHeaderActionAsync(HistoricalHeaderAction action, BackgroundSyncCoordinator service,
        IImapHistoricalHeaderStore historyStore, ImapSmtpAccountSettings settings, RemoteMailFolder folder, string localFolderId,
        string sessionId, ImapHistorySession? session, bool reviewOnly, Func<bool, bool> owns)
    {
        try
        {
            await action.Start.Task.ConfigureAwait(false);
            if (!owns(false)) return;
            action.Producer = InvokeBackgroundOwnedUiTaskAsync(async () =>
            {
                using var originalInvocation = new HistoricalHeaderInvocation(action);
                if (!owns(true)) return;
                imapHistoryStatusKey = action.ExactSavedPage ? "mail.history.page.loading" :
                    action.SavedHeadersOnly ? "mail.history.saved.loading" :
                    reviewOnly ? "mail.history.reviewing" : "mail.history.running";
                try { NotifyImapHistory(() => owns(true)); }
                catch (Exception error) { action.PublicationFailure ??= error; throw; }
                if (!owns(true)) return;
                if (action.SavedHeadersOnly)
                {
                    if (action.SavedHeadersIngress?.Invoke() != true) return;
                    var loadToken = action.SavedHeadersBegin!();
                    if (loadToken.IsCancellationRequested || action.SavedHeadersIngress?.Invoke() != true) return;
                    action.SavedHeadersPage = LoadMessagesWithVerifiedReceiptAsync(
                        loadToken, stillOwned: action.SavedHeadersSource,
                        continuity: action.SavedHeadersContinuity, suppressAutomaticEffects: true,
                        beforePageReservation: action.SavedHeadersIngress,
                        onVerifiedPublication: publication => action.SavedHeadersPublication = publication,
                        readerPolicy: MailPageReadPolicy.SavedHeadersOnly);
                    action.SavedHeadersList = await action.SavedHeadersPage;
                    if (!owns(true) || action.SavedHeadersSource?.Invoke() != true) return;
                    if (action.Token.IsCancellationRequested) action.Token.ThrowIfCancellationRequested();
                    if (action.SavedHeadersList is not { ReaderPolicy: MailPageReadPolicy.SavedHeadersOnly } list ||
                        action.SavedHeadersPublication is not { } publication ||
                        !ReferenceEquals(publication.List, list) ||
                        publication.Reader.Completion.Kind != MailReaderCompletionKind.EmptySelection ||
                        !OwnsMailContentPagePublicationReceipt(publication))
                        throw new InvalidDataException("The original local header view could not be verified.");
                    imapHistoryStatusKey = action.ExactSavedPage ? "mail.history.page.ready" :
                        "mail.history.saved.ready";
                }
                else if (reviewOnly)
                {
                    action.LocalReview = Task.Run(() => action.LocalReviewOriginal = historyStore.ListHistoricalHeaderSessionsAsync(
                        settings.AccountId, settings.AccountIncarnationId!, localFolderId, folder.ProviderPath, action.ReviewTransaction, action.Token));
                    var sessions = await action.LocalReview;
                    if (!owns(true)) return;
                    reviewedImapHistorySession = sessions.LastOrDefault();
                    imapHistoryStatusKey = reviewedImapHistorySession?.TargetActivation == ImapHistoryTargetActivation.InertImported
                        ? "mail.history.inert" : reviewedImapHistorySession is null ? "mail.history.not-started" : "mail.history.reviewed";
                }
                else
                {
                    action.HeaderServiceWorker = Task.Run(() => action.HeaderServiceOriginal = service.RunHistoricalHeaderPageAsync(
                        settings, folder, localFolderId, sessionId, session, action.Original, () => owns(false), action.Token));
                    action.Returned = await action.HeaderServiceWorker;
                    if (action.Returned.Request.PageId is not null) action.CommittedPage = action.Returned;
                    if (!owns(true)) return;
                    reviewedImapHistorySession = action.Returned.Session;
                    imapHistoryStatusKey = action.Returned.UnresolvedDeclines > 0 ? "mail.history.held" :
                        action.Returned.Session.Phase == ImapHistoryPhase.ExhaustedAsObserved ? "mail.history.exhausted" : "mail.history.ready";
                }
                try { NotifyImapHistory(() => owns(true)); }
                catch (Exception error) { action.PublicationFailure ??= error; throw; }
            });
            await action.Producer.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            action.OriginalFailure ??= error;
            // A known store ACK remains retained even if the original parent tail
            // or physical cleanup failed. It is never presented as a safe retry.
            if (error is ImapHistoryAcknowledgedCleanupException acknowledged)
            {
                action.Returned = acknowledged.Acknowledged;
                if (action.Returned.Request.PageId is not null) action.CommittedPage = action.Returned;
            }
            throw;
        }
        finally
        {
            try { action.Cancellation.Dispose(); action.CancellationDisposeReturned = true; }
            catch (Exception error) { action.CancellationRetirementFailure ??= error; }
        }
    }

    private async Task PublishHistoricalHeaderAvailabilityAfterFullReturnAsync(HistoricalHeaderAction action)
    {
        try { await action.Full.ConfigureAwait(false); } catch { }
        ClassifyHistoricalInputRefusal(action);
        ClassifyExactHistoryPageRefusal(action);
        try
        {
            await InvokeBackgroundOwnedUiTaskAsync(() =>
            {
                if (!disposed)
                {
                    if (action.Full.IsCompletedSuccessfully && !action.HasUnresolvedFailure &&
                        action.CommittedPage is { } committed &&
                        action.Intent > lastSavedHistoricalPageIntent &&
                        action.OriginalSourceCurrent?.Invoke() == true)
                    {
                        // A newer committed page without a distinct exact-row
                        // witness retires the earlier page; Stop/Review do not.
                        lastSavedHistoricalPage = committed.AppliedPage is not null ? committed : null;
                        lastSavedHistoricalPageIntent = action.Intent;
                    }
                    if (ReferenceEquals(activeImapHistoryAction, action))
                        imapHistoryStatusKey = action.KnownInputRefusal && action.ExactSavedPage
                            ? "mail.history.page.changed"
                            : action.HasUnresolvedFailure ? "mail.history.unknown" : imapHistoryStatusKey;
                    NotifyImapHistory();
                }
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }
        catch (Exception error) { action.PublicationFailure ??= error; }
        // A successful full parent+publication has no remaining live child debt.
        // Faulted/unknown owners stay in the finite product slots for close/review.
        if (!action.HasUnresolvedFailure)
            try { await InvokeBackgroundOwnedUiTaskAsync(() => { lock (imapHistoryGate) imapHistoryActions.Remove(action); return Task.CompletedTask; }).ConfigureAwait(false); }
            catch (Exception error) { action.PublicationFailure ??= error; }
    }

    [RelayCommand(CanExecute = nameof(CanStopImapHistory))]
    private Task StopImapHistory()
    {
        if (!CanStopImapHistory) return Task.CompletedTask;
        var original = activeImapHistoryAction;
        if (original is not null && currentHistoricalHeaderAction.Value?.IsActiveFor(original) == true)
            throw new InvalidOperationException("The original historical-header parent cannot stop/join itself or its flowed ancestor.");
        if (original is null || original.Full.IsCompleted || imapHistoryStopTask?.IsCompleted == false ||
            !imapHistoryStopAdmission.TryReserve(out var reservation)) return Task.CompletedTask;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunStopHistoricalHeadersAsync(start.Task, original);
        imapHistoryStopTask = actual; imapHistoryStopReservation = reservation; imapHistoryStopBindingReturned = false;
        imapHistoryStopPublication = PublishStopHistoryAvailabilityAsync(actual);
        try { reservation.Bind(actual); imapHistoryStopBindingReturned = true; }
        catch (Exception error) { imapHistoryStopFailure ??= error; start.TrySetException(error); throw; }
        start.TrySetResult();
        return actual;
    }

    private async Task RunStopHistoricalHeadersAsync(Task start, HistoricalHeaderAction original)
    {
        await start;
        using var ownStopParent = new BackgroundOwnedInvocationScope(this);
        checked { imapHistoryIntent++; }
        try
        {
            try { original.Cancellation.Cancel(); }
            catch (ObjectDisposedException) when (original.CancellationDisposeReturned) { }
            catch (Exception error) { original.CancellationFailure ??= error; }
            try { await original.Full; } catch { }
            if (original.FinalPublication is { } publication) await publication;
            ClassifyRequestedHistoricalCancellation(original);
            // Only known original session state can be paused. Unknown commit or
            // cleanup remains held; never reread a latest session to overwrite it.
            if (original.HasUnresolvedFailure) { imapHistoryStatusKey = "mail.history.unknown"; NotifyImapHistory(); return; }
            if (original.SavedHeadersOnly)
            {
                imapHistoryStatusKey = "mail.history.saved.stopped"; NotifyImapHistory();
                if (!original.HasUnresolvedFailure) lock (imapHistoryGate) imapHistoryActions.Remove(original);
                return;
            }
            var known = original.Returned ?? original.Original.KnownResult ?? original.Original.CreatedSession ??
                original.Original.PageTransaction.CommittedResult ?? original.Original.SessionTransaction.CommittedResult;
            if (known is not null && original.OriginalSourceCurrent?.Invoke() == true)
            {
                // Stop never retargets the original source after selection/configuration
                // changes. A skipped local phase write leaves its known old receipt
                // intact; a later explicit resume still revalidates that source.
                original.PauseWrite = Task.Run(() => original.PauseServiceOriginal = original.Service.PauseHistoricalHeaderSessionAsync(original.Settings,
                    known.Session, original.Pause, CancellationToken.None));
                var paused = await original.PauseWrite;
                original.Returned = paused;
                if (ReferenceEquals(activeImapHistoryAction, original)) reviewedImapHistorySession = paused.Session;
            }
            imapHistoryStatusKey = "mail.history.paused"; NotifyImapHistory();
            if (!original.HasUnresolvedFailure) lock (imapHistoryGate) imapHistoryActions.Remove(original);
        }
        catch (Exception error) { imapHistoryStopFailure ??= error; original.PauseFailure ??= error; throw; }
    }
    private async Task PublishStopHistoryAvailabilityAsync(Task actual)
    {
        try { await actual.ConfigureAwait(false); } catch { }
        try { await InvokeBackgroundOwnedUiTaskAsync(() => { NotifyImapHistory(); return Task.CompletedTask; }).ConfigureAwait(false); }
        catch (Exception error) { imapHistoryStopFailure ??= error; }
    }
    private static void ClassifyRequestedHistoricalCancellation(HistoricalHeaderAction action)
    {
        if (action.OriginalFailure is not OperationCanceledException || !action.Token.IsCancellationRequested ||
            !action.Full.IsCompleted || !action.CancellationDisposeReturned || action.PublicationFailure is not null ||
            action.CancellationFailure is not null || action.CancellationRetirementFailure is not null ||
            action.Original.OperationCleanupFailure is not null || action.Original.AccountCleanupFailure is not null) return;
        var observations = new[] { action.ReviewTransaction, action.ExactPageRead, action.ExactPageRecheck,
            action.Original.SourceTransaction, action.Original.SessionTransaction, action.Original.PageTransaction };
        if (observations.Any(observation => observation.RetirementFailures.Any(error => error is not null) ||
            observation.CommitAttempted && !observation.CommitReturned)) return;
        // The same encompassing provider/store children and parent actually
        // returned; this classifies requested cancellation, not native retirement.
        action.CleanRequestedCancellation = true;
    }

    private static void ClassifyHistoricalInputRefusal(HistoricalHeaderAction action)
    {
        if (action.OriginalFailure is not ImapHistoryInputSupersededException || !action.Full.IsCompleted ||
            !action.CancellationDisposeReturned || action.PublicationFailure is not null || action.CancellationRetirementFailure is not null ||
            action.Original.OperationCleanupFailure is not null || action.Original.AccountCleanupFailure is not null ||
            action.Original.PageWrite is not null || action.Original.ProviderRead is { IsCompletedSuccessfully: false }) return;
        if (new[] { action.Original.SourceTransaction, action.Original.SessionTransaction }.Any(observation =>
            observation.RetirementFailures.Any(error => error is not null) || observation.CommitAttempted && !observation.CommitReturned)) return;
        // Specific callback-free refusal BEFORE the page mutation entry. Any
        // created-session ACK remains retained; nothing is retargeted or replayed.
        action.KnownInputRefusal = true;
    }

    private static void ClassifyExactHistoryPageRefusal(HistoricalHeaderAction action)
    {
        if (!action.ExactSavedPage || action.OriginalFailure is not ExactHistoryPageChangedException ||
            !action.Full.IsCompleted || !action.CancellationDisposeReturned ||
            action.PublicationFailure is not null || action.CancellationFailure is not null ||
            action.CancellationRetirementFailure is not null || action.BindingFailure is not null ||
            action.SavedHeadersPublication is not null || action.SavedHeadersList is not null ||
            action.Original.AccountCleanupFailure is not null ||
            action.Original.OperationCleanupFailure is not null) return;
        var reads = new[] { action.ExactPageRead, action.ExactPageRecheck };
        if (!action.ExactPageRead.Invoked || reads.Any(read => read.Invoked && (!read.CommitReturned ||
            read.RetirementFailures.Any(failure => failure is not null)))) return;
        // Only a completed, physically settled local read can refuse this view.
        // No historical write or provider retry is classified by this path.
        action.KnownInputRefusal = true;
    }

    private void NotifyImapHistory(Func<bool>? current = null)
    {
        var actor = statusPresentationActor; var account = CaptureSelectedAccountFlight(); var accountIntent = selectedAccountSelectionIntentRevision;
        var folder = selectedFolder; var folderIntent = selectedFolderSelectionIntentRevision; var historyIntent = imapHistoryIntent;
        bool Owns() => !disposed && ReferenceEquals(actor, statusPresentationActor) &&
            (actor is null || actor.IsCurrentActor) && OwnsSelectedAccountFlight(account) && accountIntent == selectedAccountSelectionIntentRevision &&
            ReferenceEquals(folder, selectedFolder) && folderIntent == selectedFolderSelectionIntentRevision && historyIntent == imapHistoryIntent && current?.Invoke() != false;
        foreach (var name in new[] { nameof(ImapHistoryStatus), nameof(ImapHistoryProgress), nameof(ImapHistoryAccessibleSummary), nameof(IsImapHistoryAvailable),
            nameof(IsSavedHeadersOnlyMailView), nameof(IsExactHistoryPageView),
            nameof(IsSavedHeadersPageNoticeVisible),
            nameof(SavedHeadersOnlyMailNotice), nameof(IsSavedHeadersMailFooterVisible) })
        { if (!Owns()) return; OnPropertyChanged(name); }
        foreach (var command in new IRelayCommand[] { StartImapHistoryCommand, ContinueImapHistoryCommand, ReviewImapHistoryCommand, StopImapHistoryCommand, ViewSavedMailCommand, ViewLastSavedPageCommand })
        { if (!Owns()) return; command.NotifyCanExecuteChanged(); }
    }

    internal async Task<bool> PrepareImapHistoryOrdinaryDesktopCloseAsync()
    {
        RequireIndependentBackgroundOwnedWorkClose();
        if (disposed || statusPresentationActor is { IsCurrentActor: false }) return false;
        imapHistoryCloseReserved = true; checked { imapHistoryIntent++; }
        foreach (var action in SnapshotImapHistoryActions())
        {
            if (!action.Full.IsCompleted) try { action.Cancellation.Cancel(); }
                catch (ObjectDisposedException) when (action.CancellationDisposeReturned) { }
                catch (Exception error) { action.CancellationFailure ??= error; }
            try { await action.Full; } catch { }
            if (action.FinalPublication is { } publication) await publication;
            ClassifyRequestedHistoricalCancellation(action);
        }
        if (imapHistoryStopTask is { } stop) try { await stop; } catch { }
        if (imapHistoryStopPublication is { } stopped) await stopped;
        return !HasImapHistoryDebt && imapHistoryStopFailure is null;
    }
    internal bool TryConsumeImapHistoryOrdinaryDesktopClose() => imapHistoryCloseReserved && !HasImapHistoryDebt && imapHistoryStopFailure is null &&
        imapHistoryStopTask?.IsCompleted != false && imapHistoryStopPublication?.IsCompleted != false &&
        SnapshotImapHistoryActions().All(action => action.Full.IsCompleted && action.FinalPublication?.IsCompleted != false);
    internal void ReleaseImapHistoryOrdinaryDesktopClose() => imapHistoryCloseReserved = false;
    private async Task CloseImapHistoryOwnedWorkAsync()
    {
        RequireIndependentBackgroundOwnedWorkClose();
        imapHistoryCloseReserved = true; checked { imapHistoryIntent++; }
        foreach (var action in SnapshotImapHistoryActions())
            if (!action.Full.IsCompleted) try { action.Cancellation.Cancel(); }
                catch (ObjectDisposedException) when (action.CancellationDisposeReturned) { }
                catch (Exception error) { action.CancellationFailure ??= error; }
        // A setup-registration failure retained the same actual parent. After its
        // real return, retry only that same Task binding before draining admission.
        foreach (var action in SnapshotImapHistoryActions())
            if (!action.BindingReturned && action.Reservation is { } reservation)
                try { reservation.Bind(action.Full); action.BindingReturned = true; }
                catch (Exception error) { action.BindingFailure ??= error; }
        if (!imapHistoryStopBindingReturned && imapHistoryStopReservation is { } stopReservation && imapHistoryStopTask is { } stoppedParent)
            try { stopReservation.Bind(stoppedParent); imapHistoryStopBindingReturned = true; }
            catch (Exception error) { imapHistoryStopFailure ??= error; }
        await imapHistoryAdmission.CloseAdmission().ConfigureAwait(false);
        await imapHistoryStopAdmission.CloseAdmission().ConfigureAwait(false);
        if (imapHistoryStopTask is { } stop) try { await stop.ConfigureAwait(false); } catch { }
        if (imapHistoryStopPublication is { } stopped) await stopped.ConfigureAwait(false);
        Exception? first = imapHistoryStopFailure;
        foreach (var action in SnapshotImapHistoryActions())
        {
            try { await action.Full.ConfigureAwait(false); } catch { }
            if (action.FinalPublication is { } publication) await publication.ConfigureAwait(false);
            ClassifyRequestedHistoricalCancellation(action);
            ClassifyExactHistoryPageRefusal(action);
            var failure = action.OriginalFailure ?? action.PublicationFailure ?? action.CancellationFailure ?? action.CancellationRetirementFailure ?? action.BindingFailure;
            if (action.HasUnresolvedFailure) first ??= failure;
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
}
