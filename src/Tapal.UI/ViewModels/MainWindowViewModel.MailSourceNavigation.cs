using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly FilesPageProducerCoordinator sourceMailNavigationProducers = new();
    private long sourceMailNavigationIntent;

    private enum SourceMailNavigationKind { Held, Superseded, Verified }

    private sealed record SourceMailNavigationCompletion(
        SourceMailNavigationKind Kind, long Intent,
        MailSourceLifetimeClaim Source, MailContentListReceipt? List = null,
        long AccountSelectionIntent = 0, long FolderSelectionIntent = 0);

    // Callers capture their exact Task/Files origin on the presentation actor.
    // A persisted claim is data; this owner admits a fresh local verification,
    // account/folder handoff and one-source page/reader before granting success.
    private async Task<SourceMailNavigationCompletion> NavigateToVerifiedMailSourceAsync(
        MailSourceLifetimeClaim source, Func<bool> ownsOrigin,
        Func<bool> originClaimsUnchanged,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? originalSourceStillCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(ownsOrigin);
        ArgumentNullException.ThrowIfNull(originClaimsUnchanged);
        if (statusPresentationActor is not { IsCurrentActor: true } ||
            mailContentActorHandoffUnavailable || disposed ||
            Volatile.Read(ref startupShutdownRequested) ||
            cancellationToken.IsCancellationRequested || !ownsOrigin())
            return new SourceMailNavigationCompletion(SourceMailNavigationKind.Held,
                Volatile.Read(ref sourceMailNavigationIntent), source);
        var intent = Interlocked.Increment(ref sourceMailNavigationIntent);
        var result = new SourceMailNavigationCompletion(
            SourceMailNavigationKind.Held, intent, source);
        var start = sourceMailNavigationProducers.TryStartLatest(async flight =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                flight.Token, cancellationToken);
            bool Current() => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
                flight.IsCurrent && !linked.IsCancellationRequested &&
                intent == Volatile.Read(ref sourceMailNavigationIntent);
            if (!Current() || mailContentActorHandoffUnavailable ||
                statusPresentationActor is null) return;
            var originAdmitted = await PublishMailContentRefreshProjectionAsync(
                () => Current() && ownsOrigin(), linked.Token).ConfigureAwait(false);
            if (!originAdmitted || !Current()) return;
            try
            {
                result = await NavigateToVerifiedMailSourceCoreAsync(
                    source, ownsOrigin, originClaimsUnchanged, Current,
                    intent, linked.Token, originalSourceStillCurrent).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                result = result with { Kind = SourceMailNavigationKind.Superseded };
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Held content is deliberately retained. This result is not a
                // UI callback and cannot overwrite a newer account or draft.
                System.Diagnostics.Debug.WriteLine(
                    $"Source mail navigation held: {error.GetType().Name}");
            }
        });
        if (start.Producer is not null)
            await start.Producer.ConfigureAwait(false);
        if (intent != Volatile.Read(ref sourceMailNavigationIntent) ||
            disposed || cancellationToken.IsCancellationRequested)
            return result with { Kind = SourceMailNavigationKind.Superseded, List = null };
        return result;
    }

    private async Task<bool> VerifySourceMailClaimAsync(
        MailSourceLifetimeClaim source, CancellationToken cancellationToken)
    {
        if (localStore is not IMailSourceLifetimeVerificationService verifier)
            return false;
        var verified = await verifier.VerifyMailSourceLifetimeAsync(
            source, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return verified.Status == MailSourceLifetimeVerificationStatus.Verified;
    }

    private static bool MatchesSourceMailSummary(
        MailMessageSummary summary, MailSourceLifetimeClaim source) =>
        string.Equals(summary.AccountId, source.AccountId, StringComparison.Ordinal) &&
        string.Equals(summary.Id, source.MessageId, StringComparison.Ordinal) &&
        string.Equals(summary.LocalIncarnationToken,
            source.MessageLocalIncarnationToken, StringComparison.Ordinal);

    private bool OwnsSourceMailNavigationCompletion(SourceMailNavigationCompletion completed) =>
        statusPresentationActor is { IsCurrentActor: true } &&
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        completed.Kind == SourceMailNavigationKind.Verified &&
        completed.Intent == Volatile.Read(ref sourceMailNavigationIntent) &&
        completed.AccountSelectionIntent != 0 &&
        completed.AccountSelectionIntent == selectedAccountSelectionIntentRevision &&
        completed.FolderSelectionIntent != 0 &&
        completed.FolderSelectionIntent == selectedFolderSelectionIntentRevision &&
        completed.List is { } list && ReferenceEquals(mailContentListReceipt, list) &&
        OwnsMailContentListReceipt(list) && HasVerifiedMailContentPresentation &&
        list.SourceNavigation == completed.Source &&
        selectedAccount is { IsUnified: false } sourceAccount &&
        string.Equals(sourceAccount.Id, completed.Source.AccountId, StringComparison.Ordinal) &&
        string.Equals(sourceAccount.AccountIncarnationId,
            completed.Source.AccountIncarnationId, StringComparison.Ordinal) &&
        selectedMessage is { } row && MatchesSourceMailSummary(row.Summary, completed.Source) &&
        selectedMessageDetail.HasUsableProjection &&
        string.Equals(selectedMessageDetail.AccountId,
            completed.Source.AccountId, StringComparison.Ordinal) &&
        string.Equals(selectedMessageDetail.MessageId,
            completed.Source.MessageId, StringComparison.Ordinal) &&
        string.Equals(selectedMessageDetail.LocalIncarnationToken,
            completed.Source.MessageLocalIncarnationToken, StringComparison.Ordinal);

    private async Task<SourceMailNavigationCompletion> NavigateToVerifiedMailSourceCoreAsync(
        MailSourceLifetimeClaim source, Func<bool> ownsOrigin,
        Func<bool> originClaimsUnchanged, Func<bool> current,
        long intent, CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? originalSourceStillCurrent)
    {
        var held = new SourceMailNavigationCompletion(
            SourceMailNavigationKind.Held, intent, source);
        if (originalSourceStillCurrent is not null &&
            !await originalSourceStillCurrent(cancellationToken).ConfigureAwait(false)) return held;
        if (!await VerifySourceMailClaimAsync(source, cancellationToken).ConfigureAwait(false) ||
            !current()) return held;
        var message = await queryService.ReadMessageAsync(
            source.MessageId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!current() || message?.Summary is not { } summary ||
            !MatchesSourceMailSummary(summary, source) ||
            string.IsNullOrWhiteSpace(summary.FolderId)) return held;

        if (originalSourceStillCurrent is not null &&
            !await originalSourceStillCurrent(cancellationToken).ConfigureAwait(false)) return held;
        if (!current()) return held;

        AccountNodeViewModel? account = null;
        long owner = 0;
        var folderToken = new CancellationToken(canceled: true);
        FolderNodeViewModel? folder = null;
        var navigationLoadGeneration = 0L;
        var navigationViewGeneration = 0L;
        var navigationAccountIntent = 0L;
        var navigationFolderIntent = 0L;
        var navigationConfirmed = false;
        bool OwnsAccount() => current() && originClaimsUnchanged() &&
            ReferenceEquals(selectedAccount, account) &&
            navigationAccountIntent != 0 &&
            navigationAccountIntent == selectedAccountSelectionIntentRevision &&
            account is not null && string.Equals(account.AccountIncarnationId,
                source.AccountIncarnationId, StringComparison.Ordinal);
        try
        {
            var transferred = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!current() || !ownsOrigin()) return false;
                var candidates = Accounts.Where(candidate => !candidate.IsUnified &&
                    string.Equals(candidate.Id, source.AccountId, StringComparison.Ordinal) &&
                    string.Equals(candidate.AccountIncarnationId,
                        source.AccountIncarnationId, StringComparison.Ordinal)).Take(2).ToArray();
                if (candidates.Length != 1) return false;
                account = candidates[0];
                owner = ReserveMailContentHoldBeforeContextNotification();
                if (!current() || !originClaimsUnchanged() ||
                    !mailContentPresentationLeaseGate.IsOwner(owner)) return false;
                OpenMailWorkspace();
                if (!current() || !originClaimsUnchanged() ||
                    !mailContentPresentationLeaseGate.IsOwner(owner)) return false;
                var previousSelection = suppressSelectionLoads;
                var previousSource = suppressSourceSelection;
                suppressSelectionLoads = true;
                suppressSourceSelection = true;
                try
                {
                    navigationAccountIntent = checked(selectedAccountSelectionIntentRevision + 1);
                    SetSelectedAccountFromSourceProjection(account, owner);
                    if (!OwnsAccount() || !mailContentPresentationLeaseGate.IsOwner(owner)) return false;
                    if (!MailLoading.TrySetOwned(LoadingStateKind.Loading,
                            "Locating the original source email...",
                            () => OwnsAccount() && mailContentPresentationLeaseGate.IsOwner(owner)).IsConfirmed)
                        return false;
                    if (!OwnsAccount() || !mailContentPresentationLeaseGate.IsOwner(owner)) return false;
                    folderToken = mailWorkspaceSession.BeginLoad(cancellationToken,
                        () => OwnsAccount() && mailContentPresentationLeaseGate.IsOwner(owner));
                    navigationLoadGeneration = mailWorkspaceSession.LoadGeneration;
                    navigationViewGeneration = mailWorkspaceSession.ViewGeneration;
                    return OwnsAccount() && !folderToken.IsCancellationRequested &&
                        mailContentPresentationLeaseGate.IsOwner(owner);
                }
                finally
                {
                    suppressSourceSelection = previousSource;
                    suppressSelectionLoads = previousSelection;
                    ObserveMailContentSuppressionExit();
                }
            }, cancellationToken).ConfigureAwait(false);
            if (!transferred || !current() || account is null || folderToken.IsCancellationRequested)
                return held;

            if (!await LoadFoldersAndMessagesAsync(folderToken,
                    foldersOnly: true, mayStart: OwnsAccount).ConfigureAwait(false)) return held;
            MailListContinuity? continuity = null;
            var pageToken = new CancellationToken(canceled: true);
            var capturedPage = await PublishMailContentRefreshProjectionAsync(() =>
            {
                bool Owns() => OwnsAccount() && !folderToken.IsCancellationRequested &&
                    mailContentPresentationLeaseGate.IsOwner(owner);
                if (!Owns()) return false;
                var folders = Folders.Where(candidate =>
                    string.Equals(candidate.Id, summary.FolderId, StringComparison.Ordinal) &&
                    string.Equals(candidate.AccountId, source.AccountId,
                        StringComparison.Ordinal)).Take(2).ToArray();
                if (folders.Length != 1) return false;
                folder = folders[0];
                var previousSelection = suppressSelectionLoads;
                var previousSource = suppressSourceSelection;
                var previousSearch = suppressInboxSearchDispatch;
                suppressSelectionLoads = true;
                suppressSourceSelection = true;
                suppressInboxSearchDispatch = true;
                try
                {
                    if (!ClearMailSearchFieldsForContentOwner(owner, Owns) || !Owns()) return false;
                    SetActiveMailboxSourceFilter(MailboxSourceFilterKind.None, owner);
                    if (!Owns()) return false;
                    SetSelectedMailboxSourceFromSourceProjection(null, owner, Owns);
                    if (!Owns()) return false;
                    navigationFolderIntent = checked(selectedFolderSelectionIntentRevision + 1);
                    SetSelectedFolderFromSourceProjection(folder, owner, Owns);
                    if (!Owns() || navigationFolderIntent != selectedFolderSelectionIntentRevision ||
                        !ReferenceEquals(selectedFolder, folder)) return false;
                    mailWorkspaceSession.AdvanceViewGeneration();
                    if (!Owns() || CaptureMailRefreshIntent() is not { } captured) return false;
                    var query = new MailSearchQuery(string.Empty, [source.AccountId],
                        folder.Id, null, null, null, false, false)
                    {
                        IncludedMessageIds = [source.MessageId]
                    };
                    var scope = new SearchMailQueryWindowScope(query)
                    {
                        InboxMode = CurrentInboxMode
                    };
                    var expected = captured with
                    {
                        Scope = scope,
                        RawDepth = PageSize,
                        SelectedMessageAccountId = source.AccountId,
                        SelectedMessageId = source.MessageId,
                        BulkSelectedIds = []
                    };
                    continuity = new MailListContinuity(source.AccountId, source.MessageId,
                        PageSize, ExpectedRefresh: expected,
                        BulkSelectedIds: new HashSet<(string AccountId, string MessageId)>())
                    {
                        SourceNavigation = source
                    };
                    var capturedViewGeneration = navigationViewGeneration = mailWorkspaceSession.ViewGeneration;
                    bool MayStartPage() => OwnsAccount() &&
                        mailContentPresentationLeaseGate.IsOwner(owner) &&
                        ReferenceEquals(selectedFolder, folder) &&
                        navigationFolderIntent == selectedFolderSelectionIntentRevision &&
                        capturedViewGeneration == mailWorkspaceSession.ViewGeneration;
                    // Beginning the page intentionally cancels the completed
                    // folder token. The handoff predicate must stop depending
                    // on that retired token before cancellation callbacks run.
                    pageToken = mailWorkspaceSession.BeginLoad(cancellationToken, MayStartPage);
                    navigationLoadGeneration = mailWorkspaceSession.LoadGeneration;
                    navigationViewGeneration = mailWorkspaceSession.ViewGeneration;
                    return MayStartPage() && !pageToken.IsCancellationRequested;
                }
                finally
                {
                    suppressInboxSearchDispatch = previousSearch;
                    suppressSourceSelection = previousSource;
                    suppressSelectionLoads = previousSelection;
                    ObserveMailContentSuppressionExit();
                }
            }, cancellationToken).ConfigureAwait(false);
            if (!capturedPage || continuity is null || pageToken.IsCancellationRequested)
                return held;
            bool OwnsSourcePage() => OwnsAccount() && ReferenceEquals(selectedFolder, folder) &&
                navigationFolderIntent == selectedFolderSelectionIntentRevision &&
                navigationLoadGeneration == mailWorkspaceSession.LoadGeneration &&
                navigationViewGeneration == mailWorkspaceSession.ViewGeneration &&
                !pageToken.IsCancellationRequested;
            if (originalSourceStillCurrent is not null &&
                !await originalSourceStillCurrent(pageToken).ConfigureAwait(false)) return held;
            if (!current()) return held;
            var published = await LoadMessagesWithVerifiedReceiptAsync(pageToken,
                stillOwned: OwnsSourcePage, continuity: continuity).ConfigureAwait(false);
            if (published is null || !current()) return held;
            // This fresh check is a point-in-time original catalogue/source
            // observation. It grants no lock across the asynchronous journey.
            if (originalSourceStillCurrent is not null &&
                !await originalSourceStillCurrent(pageToken).ConfigureAwait(false)) return held;
            if (!current()) return held;
            var completed = new SourceMailNavigationCompletion(
                SourceMailNavigationKind.Verified, intent, source, published,
                AccountSelectionIntent: navigationAccountIntent,
                FolderSelectionIntent: navigationFolderIntent);
            var confirmed = await PublishMailContentRefreshProjectionAsync(
                () => current() && originClaimsUnchanged() &&
                    OwnsSourceMailNavigationCompletion(completed),
                cancellationToken).ConfigureAwait(false);
            navigationConfirmed = confirmed;
            return confirmed ? completed : held;
        }
        finally
        {
            // Hold/error belongs to this navigation, not a later ordinary
            // mailbox load. It never claims an empty/ready source result.
            if (!navigationConfirmed && current() && account is not null &&
                navigationLoadGeneration != 0)
            {
                try
                {
                    _ = await PublishMailContentRefreshProjectionAsync(() =>
                    {
                        bool Owns() => OwnsAccount() &&
                            navigationLoadGeneration == mailWorkspaceSession.LoadGeneration &&
                            navigationViewGeneration == mailWorkspaceSession.ViewGeneration &&
                            (folder is null || ReferenceEquals(selectedFolder, folder)) &&
                            mailContentPresentationLeaseGate.IsHeld;
                        return Owns() && MailLoading.TrySetOwned(LoadingStateKind.Error,
                            "The original source email could not be confirmed. Refresh the mailbox before retrying.",
                            Owns).IsConfirmed;
                    }, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"Source navigation hold retained: {error.GetType().Name}");
                }
            }
        }
    }
}
