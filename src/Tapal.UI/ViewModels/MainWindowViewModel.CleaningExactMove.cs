using System.Security.Cryptography;
using System.Text;
using Innvt.Framework.Core.Lifetime;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private static OriginalCleaningReplayWitness? CaptureOriginalCleaningReplayWitness(
        MessageMoveRowEffectReceipt receipt, string accountGeneration)
    {
        var effect = receipt.StoreEffect;
        var original = receipt.OriginalOperation;
        if (effect.Disposition != MessageMoveEffectDisposition.Committed ||
            receipt.ExpectedLocalIncarnationToken is not { } originalIncarnation ||
            !LocalArchiveGeneration.IsCanonical(originalIncarnation) ||
            original is not { CreationIdentity: { } writer } ||
            !string.Equals(effect.CommittedQueueOperationId, original.Id, StringComparison.Ordinal) ||
            !Equals(writer, receipt.AdmittedWriter) ||
            !string.Equals(effect.CommittedLocalAccountGeneration, accountGeneration, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(effect.CommittedPlacementGeneration) ||
            original.SerializedPayload is not { Length: > 0 and <= 65_536 } payload ||
            Encoding.UTF8.GetByteCount(payload) > 65_536 ||
            original.MessageId is null || original.CreatedAt.Offset != TimeSpan.Zero)
            return null;
        var route = receipt.ExpectedRoute;
        if (writer.ProviderKind == MailProviderKind.ImapSmtp &&
            effect.CommittedImapSourceLocation is null)
            return null;
        if (effect.CommittedImapSourceLocation is { } confirmed &&
            (!string.Equals(confirmed.FolderProviderPath, route.SourceFolderProviderPath,
                StringComparison.Ordinal) ||
             !string.Equals(confirmed.ProviderMessageId, route.SourceProviderMessageId,
                StringComparison.Ordinal)))
            return null;
        return OriginalCleaningBatchPolicy.CreateReplayWitness(original,route,receipt.DestinationFolderId,
            originalIncarnation,accountGeneration,effect.CommittedPlacementGeneration!,effect.CommittedImapSourceLocation);
    }

    private readonly OperationAdmission cleaningExactMoveAdmission = new(1);
    private readonly AsyncLocal<InvocationMarker<MainWindowViewModel>?> cleaningExactMoveInvocation = new();
    private Task? cleaningExactMoveTask;
    private bool cleaningExactMoveActive;

    private Task StartCleaningExactMoveOwnedTask(Func<Task> body, bool confirmation,
        Func<bool>? ownsCapturedContext = null, Action<string>? presentOccupied = null)
    {
        if (disposed || Volatile.Read(ref startupShutdownRequested))
            return Task.CompletedTask;
        if (statusPresentationActor is not { IsHeadless: false, IsCurrentActor: true } ||
            SynchronizationContext.Current is not Avalonia.Threading.AvaloniaSynchronizationContext)
            return Task.FromException(new InvalidOperationException(
                "The Cleaning Move requires its original live view. No move started."));
        OperationAdmission.Reservation? reservation = null;
        TaskCompletionSource? start = null;
        Task? actual = null;
        var occupied = false;
        var marker = new InvocationMarker<MainWindowViewModel>(this);
        var originalGroup = SelectedCleaningGroup;
        var originalAction = SelectedCleaningAction;
        var originalSelectionRevision = Volatile.Read(ref cleaningRuleSelectionRevision);
        var originalApproval = confirmation ? pendingCleaningGroupActionApproval : null;
        lock (backgroundOwnedWorkGate)
        {
            if (backgroundOwnedWorkClosed)
                return Task.CompletedTask;
            occupied = !cleaningExactMoveAdmission.TryReserve(out reservation);
            if (!occupied)
            {
                // The producer is paused at its first incomplete await. Capture
                // its actual Full task before a concurrent close takes the drain.
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = RunBoundAsync();
                cleaningExactMoveTask = actual;
                // Commit physical busy before any callback can enter a second
                // Cleaning action. The original task releases it in its finally.
                cleaningExactMoveActive = true;
            }
        }
        if (occupied)
        {
            const string copy = "The original Cleaning Move is still settling. Review its result before another move.";
            if (presentOccupied is not null) presentOccupied(copy);
            else
            {
                StatusText = copy;
                CleaningAssistantPreview = StatusText;
            }
            return Task.CompletedTask;
        }
        try
        {
            reservation!.Bind(actual!);
            start!.TrySetResult();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A registration fault never licenses a second producer. The same
            // returned Task remains bound or held for the owner to inspect.
            start!.TrySetException(error);
            try { reservation!.Bind(actual!); }
            catch (Exception) { /* The original reservation remains held. */ }
        }
        return actual!;

        async Task RunBoundAsync()
        {
            InvocationMarker<MainWindowViewModel>? prior = null;
            var enteredOriginalInvocation = false;
            Exception? bodyFailure = null;
            try
            {
                await start!.Task;
                prior = cleaningExactMoveInvocation.Value;
                cleaningExactMoveInvocation.Value = marker;
                enteredOriginalInvocation = true;
                OnPropertyChanged(nameof(CanApplyCleaningAction));
                NotifyExistingListMoveAvailability();
                if (ownsCapturedContext is not null ? ownsCapturedContext() :
                    ReferenceEquals(SelectedCleaningGroup, originalGroup) &&
                    ReferenceEquals(SelectedCleaningAction, originalAction) &&
                    originalAction?.ActionKey == "move" &&
                    Volatile.Read(ref cleaningRuleSelectionRevision) == originalSelectionRevision &&
                    (!confirmation ||
                     ReferenceEquals(pendingCleaningGroupActionApproval, originalApproval) &&
                     IsCleaningActionConfirmationOpen))
                    await body();
            }
            catch (Exception error) { bodyFailure = error; }
            finally
            {
                cleaningExactMoveActive = false;
            }
            Exception? releaseFailure = null;
            try
            {
                if (enteredOriginalInvocation)
                {
                    OnPropertyChanged(nameof(CanApplyCleaningAction));
                    NotifyExistingListMoveAvailability();
                }
            }
            catch (Exception error) { releaseFailure = error; }
            finally
            {
                // The release notification is still inside this original
                // Task. A callback may not close and await its own Full.
                if (enteredOriginalInvocation)
                {
                    marker.End();
                    cleaningExactMoveInvocation.Value = prior;
                }
            }
            if (bodyFailure is not null && releaseFailure is not null)
                throw new AggregateException(bodyFailure, releaseFailure);
            if (bodyFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(bodyFailure).Throw();
            if (releaseFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(releaseFailure).Throw();
        }
    }

    private Task CloseCleaningExactMoveOwnership()
    {
        lock (backgroundOwnedWorkGate)
        {
            var drain = cleaningExactMoveAdmission.CloseAdmission();
            return cleaningExactMoveTask is { } actual
                ? Task.WhenAll(drain, actual) : drain;
        }
    }

    private void RequireIndependentCleaningExactMoveClose()
    {
        if (cleaningExactMoveInvocation.Value?.IsActiveFor(this) == true)
            throw new InvalidOperationException("The original Cleaning Move cannot close its own full task.");
    }

    private sealed record CleaningExactMoveRow(MailMessageSummary Summary,
        MessageMoveExpectedRoute? Route, CleaningMovePlannedSkipReason SkipReason)
    {
        internal OriginalMailingListCleaningExpectation? ExpectedCleaning { get; init; }
    }

    private sealed record CleaningExactMoveAccount(
        string Id, AccountNodeViewModel? Account,
        AccountSpecialFolderPolicySnapshot? Lifetime, string? AccountIncarnationId,
        bool ProviderReplay, FolderMoveTargetViewModel? Target,
        CleaningMovePlannedSkipReason SkipReason)
    {
        public IQueueCreationIdentitySelection? WriterSelection { get; init; }
    }

    private sealed record CleaningExactMoveApproval(
        CleaningGroupViewModel? Group, CleaningActionOptionViewModel? Action,
        FolderMoveTargetViewModel Target, long SelectionRevision,
        FolderMoveTargetViewModel[] TargetSnapshot,
        CleaningExactMoveAccount[] Accounts, object Actor,
        CleaningExactMoveRow[] Rows)
    {
        // Private UI context only, never persisted or passed as store authority.
        internal Func<bool>? OwnsCapturedContext { get; init; }
        internal CleaningOperationBatchActiveIntent? PreparedIntent { get; init; }
        internal OriginalMailingListCleaningReview? ExpectedCleaningReview { get; init; }
        internal IReadOnlyList<OriginalMailingListCleaningReviewedRow>? ReviewedCleaningRows { get; init; }
        internal Func<string, CancellationToken, Task<IReadOnlyList<MailFolder>>>? ReadBoundedFolders { get; init; }
        internal OriginalMailingListFrozenCohort? FrozenParent { get; init; }
        internal OriginalCleaningCohortBatchLink? FrozenLink { get; init; }
    }

    private static string CleaningMoveSkipCopy(CleaningMovePlannedSkipReason reason) => reason switch
    {
        CleaningMovePlannedSkipReason.NoMatchingDestination => "no matching destination",
        CleaningMovePlannedSkipReason.AmbiguousDestination => "ambiguous destination",
        CleaningMovePlannedSkipReason.AccountUnavailable => "account unavailable",
        CleaningMovePlannedSkipReason.ReadOnlyAccount => "read-only account",
        CleaningMovePlannedSkipReason.AlreadyAtDestination => "already at destination",
        CleaningMovePlannedSkipReason.SourceRouteUnavailable => "source folder unavailable",
        CleaningMovePlannedSkipReason.ProviderIdentityUnavailable => "provider message identity unavailable",
        CleaningMovePlannedSkipReason.UnverifiedLocalRow => "local row identity unavailable",
        _ => "scope needs review"
    };

    private static string BuildCleaningExactMoveConfirmation(CleaningExactMoveApproval approval)
    {
        var lines = new List<string>(approval.Accounts.Length + 2);
        var effectCount = approval.Rows.Count(row => row.SkipReason == CleaningMovePlannedSkipReason.None);
        lines.Add($"Move {effectCount} of {approval.Rows.Length} eligible message(s) across {approval.Accounts.Length} account(s)? Every account's decision is below. Provider replay may begin before a later Undo attempt.");
        var rowsByAccount = approval.Rows.GroupBy(row => row.Summary.AccountId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        foreach (var account in approval.Accounts)
        {
            var name = account.Account?.Name ?? account.Id;
            if (!rowsByAccount.TryGetValue(account.Id, out var accountRows))
            {
                lines.Add($"{name}: 0 eligible rows; no move.");
                continue;
            }
            var moves = accountRows.Count(row => row.SkipReason == CleaningMovePlannedSkipReason.None);
            var skips = accountRows.Where(row => row.SkipReason != CleaningMovePlannedSkipReason.None)
                .GroupBy(row => row.SkipReason)
                .Select(group => $"{group.Count()} {CleaningMoveSkipCopy(group.Key)}");
            var destination = account.Target?.DisplayName ?? "no destination used";
            var replay = moves == 0 ? string.Empty : account.ProviderReplay ? "; queued provider replay when admitted" : "; local only";
            lines.Add($"{name}: {moves} to {destination}{replay}; {accountRows.Length - moves} skipped" +
                (moves == accountRows.Length ? "." : $" ({string.Join(", ", skips)})."));
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static (FolderMoveTargetViewModel? Target, CleaningMovePlannedSkipReason Skip)
        FindExactCleaningMoveTarget(string accountId, FolderMoveTargetViewModel selected,
            IReadOnlyList<FolderMoveTargetViewModel> candidates)
    {
        var matches = candidates.Where(item => string.Equals(item.AccountId, accountId, StringComparison.Ordinal))
            .Select(item => (Item: item, Rank:
                string.Equals(item.AccountId, selected.AccountId, StringComparison.Ordinal) &&
                string.Equals(item.FolderId, selected.FolderId, StringComparison.Ordinal) ? 0 :
                selected.Kind != WellKnownFolder.Custom && item.Kind == selected.Kind ? 1 :
                !string.IsNullOrWhiteSpace(item.ProviderPath) &&
                !string.IsNullOrWhiteSpace(selected.ProviderPath) &&
                string.Equals(item.ProviderPath, selected.ProviderPath, StringComparison.OrdinalIgnoreCase) ? 2 :
                selected.Kind == WellKnownFolder.Custom && item.Kind == WellKnownFolder.Custom &&
                string.Equals(item.Name, selected.Name, StringComparison.OrdinalIgnoreCase) ? 3 : 4))
            .Where(item => item.Rank < 4).ToArray();
        if (matches.Length == 0) return (null, CleaningMovePlannedSkipReason.NoMatchingDestination);
        var rank = matches.Min(item => item.Rank);
        var best = matches.Where(item => item.Rank == rank).Take(2).ToArray();
        return best.Length == 1 ? (best[0].Item, CleaningMovePlannedSkipReason.None) :
            (null, CleaningMovePlannedSkipReason.AmbiguousDestination);
    }

    private bool HasKnownCleaningMoveProvider(AccountNodeViewModel account) =>
        ProviderCapabilityMatrix.All.Any(profile =>
            string.Equals(profile.Id, account.Provider, StringComparison.OrdinalIgnoreCase)) ||
        Enum.TryParse<MailProviderKind>(account.Provider, true, out var kind) && Enum.IsDefined(kind);

    private CleaningExactMoveApproval? CaptureCleaningExactMoveApproval(
        CleaningGroupViewModel group, CleaningActionOptionViewModel action,
        IReadOnlyList<MessageRowViewModel> rows)
    {
        if (statusPresentationActor is not { IsHeadless: false, IsCurrentActor: true } actor ||
            SynchronizationContext.Current is not Avalonia.Threading.AvaloniaSynchronizationContext ||
            SelectedMoveTarget is not { } selected || group.AccountIds.Count == 0 ||
            rows.Count == 0 || rows.Count != group.EligibleCount ||
            !group.AccountIds.Contains(selected.AccountId, StringComparer.Ordinal)) return null;
        return CaptureCleaningExactMoveApprovalCore(group, action, selected, group.AccountIds,
            rows.Count, index => rows[index].Summary, actor);
    }

    private CleaningExactMoveApproval? CaptureCleaningExactMoveApprovalCore(
        CleaningGroupViewModel? group, CleaningActionOptionViewModel? action,
        FolderMoveTargetViewModel selected, IReadOnlyList<string> accountIds,
        int rowCount, Func<int, MailMessageSummary> summaryAt, object actor,
        Func<bool>? ownsCapturedContext = null, bool summariesAlreadyFrozen = false,
        FolderMoveTargetViewModel[]? boundedTargets = null)
    {
        var targets = boundedTargets ?? MoveTargets.ToArray();
        if (targets.Count(item => ReferenceEquals(item, selected)) != 1) return null;
        var plans = new List<CleaningExactMoveAccount>(accountIds.Count);
        foreach (var id in accountIds.Distinct(StringComparer.Ordinal))
        {
            var found = Accounts.Where(item => !item.IsUnified &&
                string.Equals(item.Id, id, StringComparison.Ordinal)).Take(2).ToArray();
            if (found.Length > 1) return null;
            if (found.Length == 0)
            {
                plans.Add(new(id, null, null, null, false, null,
                    CleaningMovePlannedSkipReason.AccountUnavailable));
                continue;
            }
            var account = found[0];
            var lifetime = account.SpecialFolderPolicySnapshot;
            var replay = ResolveAccountCapability(id).SupportsProviderReplay;
            var readOnly = IsReadOnlyLocalArchive(id);
            if (lifetime is null ||
                !LocalArchiveGeneration.IsCanonical(lifetime.LocalGeneration) ||
                !string.Equals(lifetime.AccountId, id, StringComparison.Ordinal) ||
                !string.Equals(lifetime.AccountIncarnationId, account.AccountIncarnationId, StringComparison.Ordinal) ||
                !HasKnownCleaningMoveProvider(account))
            {
                plans.Add(new(id, account, lifetime, account.AccountIncarnationId, replay, null,
                    readOnly ? CleaningMovePlannedSkipReason.ReadOnlyAccount :
                        CleaningMovePlannedSkipReason.AccountUnavailable));
                continue;
            }
            if (readOnly || replay && string.IsNullOrWhiteSpace(account.AccountIncarnationId))
            {
                plans.Add(new(id, account, lifetime, account.AccountIncarnationId, replay, null,
                    readOnly ? CleaningMovePlannedSkipReason.ReadOnlyAccount :
                        CleaningMovePlannedSkipReason.AccountUnavailable));
                continue;
            }
            var (target, skip) = FindExactCleaningMoveTarget(id, selected, targets);
            plans.Add(new(id, account, lifetime, account.AccountIncarnationId, replay, target, skip));
        }
        if (plans.Count != accountIds.Count) return null;
        var byAccount = plans.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var planned = new CleaningExactMoveRow[rowCount];
        for (var i = 0; i < rowCount; i++)
        {
            var summary = summaryAt(i);
            if (!byAccount.TryGetValue(summary.AccountId, out var account)) return null;
            var skip = account.SkipReason;
            var source = targets.Where(item =>
                string.Equals(item.AccountId, summary.AccountId, StringComparison.Ordinal) &&
                string.Equals(item.FolderId, summary.FolderId, StringComparison.Ordinal)).Take(2).ToArray();
            if (skip == CleaningMovePlannedSkipReason.None)
            {
                if (!LocalArchiveGeneration.IsCanonical(summary.LocalIncarnationToken))
                    skip = CleaningMovePlannedSkipReason.UnverifiedLocalRow;
                else if (source.Length != 1) skip = CleaningMovePlannedSkipReason.SourceRouteUnavailable;
                else if (account.ProviderReplay && string.IsNullOrWhiteSpace(summary.ProviderMessageId))
                    skip = CleaningMovePlannedSkipReason.ProviderIdentityUnavailable;
                else if (string.Equals(summary.FolderId, account.Target!.FolderId, StringComparison.Ordinal))
                    skip = CleaningMovePlannedSkipReason.AlreadyAtDestination;
            }
            var snapshot = summariesAlreadyFrozen ? summary : FreezeCleaningMoveSummary(summary);
            var route = skip == CleaningMovePlannedSkipReason.None
                ? new MessageMoveExpectedRoute(summary.FolderId, source[0].Kind,
                    source[0].ProviderPath ?? source[0].Name,
                    summary.ProviderMessageId ?? summary.Id, null, account.Target!.Kind,
                    account.Target.ProviderPath ?? account.Target.Name)
                : null;
            planned[i] = new(snapshot, route, skip);
        }
        var approval = new CleaningExactMoveApproval(group, action, selected,
            Volatile.Read(ref cleaningRuleSelectionRevision), targets, plans.ToArray(), actor, planned)
        { OwnsCapturedContext = ownsCapturedContext };
        return OwnsCleaningExactMoveApprovalCore(approval, rowCount, summaryAt,
            verifyFrozenRows: !summariesAlreadyFrozen) ? approval : null;
    }

    private bool OwnsCleaningExactMoveApproval(CleaningExactMoveApproval approval,
        IReadOnlyList<MessageRowViewModel> rows, bool verifyFrozenRows = true) =>
        OwnsCleaningExactMoveApprovalCore(approval, rows.Count, index => rows[index].Summary, verifyFrozenRows);

    private bool OwnsCleaningExactMoveApprovalCore(CleaningExactMoveApproval approval,
        int rowCount, Func<int, MailMessageSummary> summaryAt, bool verifyFrozenRows = true)
    {
        if (disposed || Volatile.Read(ref startupShutdownRequested) ||
            statusPresentationActor is not { IsCurrentActor: true } actor ||
            !ReferenceEquals(actor, approval.Actor) ||
            !(approval.OwnsCapturedContext is not null ? approval.OwnsCapturedContext() :
                ReferenceEquals(SelectedCleaningGroup, approval.Group) &&
                ReferenceEquals(SelectedCleaningAction, approval.Action) &&
                ReferenceEquals(SelectedMoveTarget, approval.Target) &&
                Volatile.Read(ref cleaningRuleSelectionRevision) == approval.SelectionRevision) ||
            approval.OwnsCapturedContext is null && !MoveTargets.SequenceEqual(approval.TargetSnapshot) ||
            rowCount != approval.Rows.Length)
            return false;
        foreach (var original in approval.Accounts)
        {
            if (original.Account is null)
            {
                if (Accounts.Any(item => !item.IsUnified &&
                    string.Equals(item.Id, original.Id, StringComparison.Ordinal))) return false;
                continue;
            }
            if (!Accounts.Any(item => ReferenceEquals(item, original.Account)) ||
                !Equals(original.Account.SpecialFolderPolicySnapshot, original.Lifetime) ||
                !string.Equals(original.Account.AccountIncarnationId,
                    original.AccountIncarnationId, StringComparison.Ordinal) ||
                ResolveAccountCapability(original.Id).SupportsProviderReplay != original.ProviderReplay ||
                IsReadOnlyLocalArchive(original.Id) !=
                    (original.SkipReason == CleaningMovePlannedSkipReason.ReadOnlyAccount) ||
                original.WriterSelection is { } writer &&
                !string.Equals(writer.Identity.AccountIncarnationId,
                    original.AccountIncarnationId, StringComparison.Ordinal)) return false;
        }
        if (verifyFrozenRows)
            for (var index = 0; index < rowCount; index++)
                if (!SameApprovedCleaningMoveSummary(summaryAt(index),
                        approval.Rows[index].Summary)) return false;
        return true;
    }

    private static MailMessageSummary FreezeCleaningMoveSummary(MailMessageSummary summary) =>
        summary with { To = summary.To.ToArray(), Cc = summary.Cc.ToArray(), FocusReason = null };

    private static bool SameApprovedCleaningMoveSummary(
        MailMessageSummary current, MailMessageSummary expected) =>
        string.Equals(current.Id, expected.Id, StringComparison.Ordinal) &&
        string.Equals(current.AccountId, expected.AccountId, StringComparison.Ordinal) &&
        string.Equals(current.FolderId, expected.FolderId, StringComparison.Ordinal) &&
        string.Equals(current.LocalIncarnationToken, expected.LocalIncarnationToken, StringComparison.Ordinal) &&
        string.Equals(current.ProviderMessageId, expected.ProviderMessageId, StringComparison.Ordinal) &&
        string.Equals(current.From, expected.From, StringComparison.Ordinal) &&
        current.To.SequenceEqual(expected.To, StringComparer.Ordinal) &&
        current.Cc.SequenceEqual(expected.Cc, StringComparer.Ordinal) &&
        string.Equals(current.Subject, expected.Subject, StringComparison.Ordinal) &&
        string.Equals(current.BodyPreview, expected.BodyPreview, StringComparison.Ordinal) &&
        current.Date == expected.Date && current.HasKnownDate == expected.HasKnownDate &&
        current.IsRead == expected.IsRead && current.IsFlagged == expected.IsFlagged &&
        current.HasAttachments == expected.HasAttachments &&
        string.Equals(current.ThreadId, expected.ThreadId, StringComparison.Ordinal) &&
        Equals(current.MailingListEvidence, expected.MailingListEvidence) &&
        Equals(current.CategoryEvidence, expected.CategoryEvidence);

    private static bool TryResolveCleaningExactMoveRoutes(CleaningExactMoveApproval approval,
        CleaningExactMoveAccount account, MailFolder[] folders, out MailFolder? resolvedDestination)
    {
        resolvedDestination = null;
        var target = account.Target!;
        var destination = folders.Where(folder =>
                string.Equals(folder.Id, target.FolderId, StringComparison.Ordinal) &&
                string.Equals(folder.AccountId, account.Id, StringComparison.Ordinal) &&
                folder.Kind == target.Kind &&
                string.Equals(folder.ProviderPath ?? folder.Name,
                    target.ProviderPath ?? target.Name, StringComparison.Ordinal)).Take(2).ToArray();
            if (destination.Length != 1 || approval.Rows.Where(row => row.Summary.AccountId == account.Id &&
                    row.SkipReason == CleaningMovePlannedSkipReason.None).Any(row =>
                folders.Count(folder =>
                    string.Equals(folder.Id, row.Route!.SourceFolderId, StringComparison.Ordinal) &&
                    string.Equals(folder.AccountId, account.Id, StringComparison.Ordinal) &&
                    folder.Kind == row.Route!.SourceFolderKind &&
                    string.Equals(folder.ProviderPath ?? folder.Name,
                        row.Route!.SourceFolderProviderPath, StringComparison.Ordinal)) != 1))
            return false;
        resolvedDestination = destination[0];
        return true;
    }

    private static CleaningOperationBatchActiveIntent CreateCleaningExactMoveIntent(
        CleaningExactMoveApproval approval,
        IReadOnlyDictionary<string, (MailFolder[] Folders, MailFolder Destination)> routes,
        string groupId, string groupTitle, string actionKey, string actionLabel,
        string? id = null, DateTimeOffset? admittedAt = null)
    {
        var rows = approval.Rows;
        var byAccount = approval.Accounts.ToDictionary(item => item.Id, StringComparer.Ordinal);
        return new CleaningOperationBatchActiveIntent(id ?? Guid.NewGuid().ToString("N"),
            admittedAt ?? DateTimeOffset.UtcNow, groupId, groupTitle, actionKey, actionLabel,
            rows.Select(row => CreateCleaningExactMoveIntentItem(row, byAccount[row.Summary.AccountId],
                row.SkipReason == CleaningMovePlannedSkipReason.None ? routes[row.Summary.AccountId].Destination : null)).ToArray(), [])
        {
            ApprovedAccountIds = approval.Accounts.Select(account => account.Id).ToArray()
        };
    }

    private static CleaningOperationBatchIntentItem CreateCleaningExactMoveIntentItem(CleaningExactMoveRow row,
        CleaningExactMoveAccount account, MailFolder? destination)
    {
        var skip = row.SkipReason != CleaningMovePlannedSkipReason.None;
        return new(row.Summary.AccountId, row.Summary.Id,
            skip ? nameof(MessageOperationKind.Move) : CleaningExactMoveKind(row.Route!).ToString(),
            destination?.Id, null, skip ? null : row.Route!.DestinationFolderProviderPath, destination?.Name)
        {
            ExactMoveScopeVersion = skip ? 3 : 2,
            ExpectedLocalIncarnationToken = LocalArchiveGeneration.IsCanonical(row.Summary.LocalIncarnationToken)
                ? row.Summary.LocalIncarnationToken : null,
            ExpectedMoveRoute = row.Route, ExpectsProviderReplay = !skip && account.ProviderReplay,
            SelectedQueueWriterIdentity = skip ? null : account.WriterSelection?.Identity, PlannedSkipReason = row.SkipReason
        };
    }

    private sealed record SubscriptionCurrentChild(CleaningOperationBatchActiveIntent Intent,
        IReadOnlyList<OriginalMailingListCleaningExpectation> Originals, IQueueCreationIdentitySelection? WriterSelection);
    private sealed record SubscriptionCurrentRowIds(string? Read, string? Move);

    // Called on the same original actor with the complete freshly checked
    // source page. This constructs immutable DATA, not publisher permission.
    private SubscriptionCurrentChild? CaptureSubscriptionCurrentChild(ExistingListMoveContext capture,
        OriginalMailingListFrozenCohort parent, string batchId, DateTimeOffset admittedAt, long first, int count,
        OriginalMailingListCleaningReviewedRow[] rows, OriginalMailingListFrozenMember[] members,
        IQueueCreationIdentitySelection? selection, IReadOnlyList<MailFolder> folders,
        Dictionary<long, SubscriptionCurrentRowIds> operationIds, Func<bool> ownsCurrent)
    {
        if (!OwnsExistingListMoveContext(capture) || !ownsCurrent() ||
            parent.RowActionFormat != MailSubscriptionCurrentActionsFormat.RowActionFormat ||
            parent.CurrentActions != capture.CurrentActions || rows.Length != members.Length ||
            statusPresentationActor is not { IsHeadless:false, IsCurrentActor:true } actor) return null;
        CleaningExactMoveApproval? moveApproval = null;
        MailFolder? destination = null;
        if (capture.HasMove)
        {
            moveApproval = CaptureCleaningExactMoveApprovalCore(null, null, capture.MoveDestination, [capture.Scope.AccountId],
                rows.Length, at => rows[at].Row.Summary, actor, ownsCapturedContext: ownsCurrent,
                summariesAlreadyFrozen:true, boundedTargets:[capture.SourceFolder,capture.MoveDestination]);
            if (moveApproval is null || moveApproval.Accounts.Length != 1 ||
                moveApproval.Rows.Any(row => row.SkipReason != CleaningMovePlannedSkipReason.None)) return null;
            moveApproval = moveApproval with { Accounts = [moveApproval.Accounts[0] with {WriterSelection=selection}] };
            if (!TryResolveCleaningExactMoveRoutes(moveApproval, moveApproval.Accounts[0], folders.ToArray(), out destination)) return null;
        }
        var intents = new MailSubscriptionCurrentActionRowIntent[rows.Length];
        var originals = new OriginalMailingListCleaningExpectation[rows.Length];
        for (var at=0; at<rows.Length; at++)
        {
            var actual=rows[at]; var member=members[at]; var summary=actual.Row.Summary;
            if (actual.ProtectionHeaders is null || member.Ordinal < first || member.Ordinal >= first+count ||
                MailSubscriptionCurrentActionsFormat.CreateReviewFingerprint(capture.CurrentActions,capture.Scope,
                    parent.SourceDatabaseEpoch,member.Ordinal,actual.Row,actual.ProtectionHeaders,parent.UsesPublishedHeaders)!=member.ReviewFingerprint)
                return null;
            var move=moveApproval is null ? null : CreateCleaningExactMoveIntentItem(moveApproval.Rows[at],moveApproval.Accounts[0],destination);
            if (!operationIds.TryGetValue(member.Ordinal,out var ids))
            {
                ids=new(capture.HasRead ? "markread-"+Guid.NewGuid().ToString("N") : null,
                    move is null ? null : move.OperationKind.ToLowerInvariant()+"-"+Guid.NewGuid().ToString("N"));
                operationIds.Add(member.Ordinal,ids);
            }
            MailSubscriptionReadActionIntent? read=null;
            if (capture.HasRead)
            {
                if (actual.Row.ReadSource is not { } source || !LocalArchiveGeneration.IsCanonical(source.SourcePlacementGeneration)) return null;
                read=new(ids.Read!,new(new(capture.Scope.AccountId,capture.Scope.ExpectedLocalAccountGeneration,
                    capture.Scope.ExpectedProviderKind,capture.Scope.ExpectedAccountIncarnationId,member.MessageId,member.MessageLocalIncarnationToken),
                    capture.Scope.SourceFolderId,source.RequestedSourceLocation,MessageOperationKind.MarkRead,summary.IsRead),
                    source.SourcePlacementGeneration,selection?.Identity);
            }
            intents[at]=new(member.Ordinal,capture.Scope.AccountId,member.MessageId,member.MessageLocalIncarnationToken,
                member.ReviewFingerprint!,read,ids.Move,move);
            originals[at]=new(capture.Scope,parent.SourceDatabaseEpoch,actual.Row,actual.ProtectionHeaders);
        }
        var link=new MailSubscriptionCurrentActionBatchLink(parent.Id,batchId,parent.Revision,parent.ReviewGeneration,
            parent.MembershipFingerprint,parent.ReviewFingerprint!,first,count,capture.CurrentActions,parent.UsesPublishedHeaders,
            destination?.Id,destination?.ProviderPath ?? destination?.Name,destination?.Name);
        var actionKey=capture.CurrentActions==MailSubscriptionCurrentActions.MarkReadAndMove ? "read-then-move" : capture.HasRead ? "mark-read" : "move";
        var intent=new CleaningOperationBatchActiveIntent(batchId,admittedAt,ExistingListMoveGroupId(capture),capture.Scope.ObservedListId,
            actionKey,capture.Locale["mail.subscription-actions."+actionKey].Text,Array.Empty<CleaningOperationBatchIntentItem>(),Array.Empty<string>())
        {ApprovedAccountIds=[capture.Scope.AccountId],CurrentActionsPlan=new(link,capture.Scope,parent.SourceDatabaseEpoch,Array.AsReadOnly(intents))};
        return new(intent,Array.AsReadOnly(originals),selection);
    }

    private async Task ExecuteSubscriptionCurrentChildAsync(ExistingListMoveContext capture,
        OriginalMailingListFrozenCohort parent, SubscriptionCurrentChild child, Func<bool> ownsCurrent,
        Func<bool> pauseRequested, Func<CleaningOperationBatchRecord,Task> retainKnown)
    {
        OriginalSubscriptionCompletionCoverage? completionCoverage=null;
        if(OriginalCompletionNotificationOwner.UsesOriginalCompletionEvidence)
            completionCoverage=await cleanupOutcomeNotificationStateStore.ReserveOriginalCompletionCoverageAsync(child.Intent);
        var sealedExpectedSet=false;
        Exception? originalFailure=null;
        try
        {
            await cleaningOperationBatchStore.RunOriginalSubscriptionCurrentActionsAsync(child.Intent,parent,accountConfigurationStore,
                async publication =>
                {
                    using var retained=((IOriginalCleaningBatchPublicationIssuer)cleaningOperationBatchStore)
                        .RetainOriginalSubscriptionCurrentActionBatch(publication,localStore);
                    var plan=retained.Plan; Exception? firstFailure=null; var stop=false; var registrationAttempted=false;
                    void RetainFailure(Exception error)
                    {
                        firstFailure=firstFailure is null ? error : ReferenceEquals(firstFailure,error)
                            ? firstFailure : new AggregateException(firstFailure,error);
                    }
                    try
                    {
                        await RunOriginalCleaningRowsAsync(plan.Rows.Count,async at=>
                        {
                            if(stop || pauseRequested() || !ownsCurrent())return;
                            var row=plan.Rows[at];
                            try
                            {
                                // Pause stops before original registration. Once entered,
                                // the whole native row and issuer retirement are joined.
                                registrationAttempted=true;
                                await cleaningOperationBatchStore.RegisterCurrentActionEntryAsync(publication,row.Ordinal,CancellationToken.None);
                                var receipt=await AcquireSubscriptionCurrentRowEffectReceiptAsync(publication,plan,row,child.Originals[at],
                                    child.WriterSelection,CancellationToken.None);
                                // Retain the actual returned body failure before later
                                // settlement, receipt callbacks or getters can fail.
                                if(receipt.Effect.Failure is { } bodyFailure)RetainFailure(bodyFailure);
                                await cleaningOperationBatchStore.RetainCurrentActionRowSettlementAsync(publication,
                                    new(row.Ordinal,receipt.Effect,receipt.EffectIdentityHeld,receipt.IssuerCleanupHeld),CancellationToken.None);
                                if(retained.ActualReceipt is { } known)await retainKnown(known);
                                stop=retained.HasUnsettledBookkeeping;
                            }
                            catch(Exception error) when(error is not OutOfMemoryException)
                            {RetainFailure(error);stop=true;}
                        });
                        // The genuine Data receipt includes original per-leg witnesses.
                        // An initial all-Unentered image is allowed only when no entry
                        // registration was even attempted; it claims no positive effect.
                        var candidate=retained.ActualReceipt;
                        if(candidate is null)
                        {
                            if(registrationAttempted)
                                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure ??
                                    new InvalidDataException("The entered current-action result is not confirmed.")).Throw();
                            var initial=plan.Rows.Select(row=>new MailSubscriptionCurrentActionRowReceipt(row.Ordinal,row.AccountId,row.MessageId,
                                row.Read is null?null:new(row.Read.OperationId,MailSubscriptionReadLocalOutcome.Unentered,null,null,null,false,false,
                                    MailSubscriptionReadProviderObservation.NotQueued,null,false,false,false),
                                row.Move is null?null:new(row.MessageId,row.AccountId,row.Move.OperationKind,CleaningOperationItemState.Skipped,
                                    "Not entered; no effect was requested for this coordinate.",null))).ToArray();
                            candidate=new(child.Intent.Id,child.Intent.AdmittedAtUtc,DateTimeOffset.UtcNow,child.Intent.GroupId,child.Intent.GroupTitle,
                                child.Intent.ActionKey,child.Intent.ActionLabel,CleaningOperationBatchState.Partial,initial.Length,0,initial.Length,0,
                                Array.Empty<CleaningOperationBatchItem>()) {SourceAccountIds=[capture.Scope.AccountId],
                                CurrentActionsReceipt=new(plan.Link,Array.AsReadOnly(initial))};
                        }
                        candidate=candidate with {CompletedAtUtc=DateTimeOffset.UtcNow,
                            CleanupHeld=candidate.CleanupHeld || retained.HasUnsettledBookkeeping,
                            State=retained.HasUnsettledBookkeeping || candidate.CompletedCount!=candidate.RequestedCount
                                ? CleaningOperationBatchState.Partial : CleaningOperationBatchState.Completed};
                        var acknowledged=await cleaningOperationBatchStore.FinalizeOriginalSubscriptionCurrentActionsAsync(publication,candidate,CancellationToken.None);
                        await retainKnown(acknowledged);
                    }
                    catch(Exception error) when(error is not OutOfMemoryException)
                    {RetainFailure(error);}
                    if(firstFailure is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
                },async (publication,known)=>
                {
                    // Actual latest receipt after post-body retirement, before the
                    // original publisher ends. All getters/loans retire on this Task.
                    using var retained=((IOriginalCleaningBatchPublicationIssuer)cleaningOperationBatchStore)
                        .RetainOriginalSubscriptionCurrentActionBatch(publication,localStore);
                    await retainKnown(known);
                    if(retained.HasUnsettledBookkeeping)
                        throw new InvalidOperationException("The recorded current-action result retains bookkeeping debt.");
                },CancellationToken.None,completionCoverage);
            if (completionCoverage is not null)
            {
                // The real original publisher/row/file/retirement Full has returned.
                // Only now can native custody seal the actual queued set and UIDs.
                await completionCoverage.SealExpectedSetAsync(CancellationToken.None);
                sealedExpectedSet=true;
            }
        }
        catch(Exception error)
        {
            originalFailure=error;
            throw;
        }
        finally
        {
            if (completionCoverage is not null && !sealedExpectedSet)
            {
                try { await completionCoverage.RejectAsync(); }
                catch(Exception retirement)
                {
                    // Optional proof rejection never changes the known mail
                    // result. Preserve the original failure before cleanup.
                    if (originalFailure is not null)
                        throw new AggregateException(originalFailure,retirement);
                    throw;
                }
            }
        }
    }

    private Task ExecuteCleaningExactMoveAsync(
        CleaningGroupViewModel group, CleaningActionOptionViewModel action,
        IReadOnlyList<MessageRowViewModel> approvedRows,
        CleaningGroupActionApproval groupApproval, CleaningExactMoveApproval approval) =>
        ExecuteCleaningExactMoveCoreAsync(approval,
            verifyFrozenRows => (!verifyFrozenRows || groupApproval.Matches(group, action, approvedRows)) &&
                OwnsCleaningExactMoveApproval(approval, approvedRows, verifyFrozenRows),
            group.Id, group.Title, action.ActionKey, action.Label);

    // Both product entry points use this SAME original intent/effect/history
    // producer. A context owns its own immutable review; it cannot impersonate
    // the legacy visible Cleaning group or construct a store acknowledgement.
    private async Task ExecuteCleaningExactMoveCoreAsync(CleaningExactMoveApproval approval,
        Func<bool, bool> ownsCapturedApproval, string groupId, string groupTitle,
        string actionKey, string actionLabel, Action<string>? presentCapturedStatus = null,
        Action<CleaningOperationBatchRecord>? retainKnownBatch = null,
        Action? retainIntentAcknowledgement = null, Action? retainEnteredMove = null,
        Action? retainHistoryAcknowledgement = null,
        Func<Task>? publishCapturedResultBeforeRefresh = null,bool deferMailboxRefresh = false)
    {
        var rows = approval.Rows;
        var byAccount = approval.Accounts.ToDictionary(item => item.Id, StringComparer.Ordinal);
        bool OwnsApprovedMove(bool verifyFrozenRows = true) => ownsCapturedApproval(verifyFrozenRows);
        void PresentPreEffectStop(string copy)
        {
            if (!OwnsApprovedMove()) return;
            if (presentCapturedStatus is not null) presentCapturedStatus(copy);
            else
            {
                StatusText = copy;
                if (OwnsApprovedMove()) CleaningAssistantPreview = copy;
            }
        }
        if (!OwnsApprovedMove() || rows.Length + approval.Accounts.Length > 10_000)
        {
            PresentPreEffectStop(rows.Length + approval.Accounts.Length > 10_000
                ? "This group exceeds the current exact Move admission limit. No partial move started."
                : "The approved Cleaning Move changed. Review it again; no move started.");
            return;
        }
        // Resolve every actionable account and every source/destination route
        // before the first effect. A query fault is not a reason to silently
        // remove one account from the originally approved cohort.
        var routes = new Dictionary<string, (MailFolder[] Folders, MailFolder Destination)>(StringComparer.Ordinal);
        foreach (var account in approval.Accounts.Where(item => item.SkipReason == CleaningMovePlannedSkipReason.None &&
                     rows.Any(row => row.Summary.AccountId == item.Id &&
                         row.SkipReason == CleaningMovePlannedSkipReason.None)))
        {
            if (!OwnsApprovedMove()) return;
            var target = account.Target;
            if (account.Account is null || account.Lifetime is null || target is null ||
                account.ProviderReplay && account.WriterSelection is null)
            {
                PresentPreEffectStop("An approved account writer or destination is unavailable. No move started.");
                return;
            }
            MailFolder[] folders;
            try
            {
                folders = approval.ReadBoundedFolders is { } readBounded
                    ? (await Task.Run(() => readBounded(account.Id, CancellationToken.None))).ToArray()
                    : (await queryService.ListFoldersAsync(account.Id, CancellationToken.None)).ToArray();
                if (approval.ReadBoundedFolders is not null && folders.Length > 2)
                    throw new InvalidDataException("The original bounded folder observation is inconsistent.");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (OwnsApprovedMove())
                {
                    try { PresentPreEffectStop("An account's folders could not be confirmed. No move started."); }
                    catch (Exception presentationFailure) when (presentationFailure is not OutOfMemoryException)
                    { throw new AggregateException(exception, presentationFailure); }
                }
                throw;
            }
            if (!OwnsApprovedMove()) return;
            if (!TryResolveCleaningExactMoveRoutes(approval, account, folders, out var destination))
            {
                PresentPreEffectStop("An approved account folder route changed. No move started.");
                return;
            }
            routes.Add(account.Id, (folders, destination!));
        }
        if (!OwnsApprovedMove()) return;
        var intent = CreateCleaningExactMoveIntent(approval, routes,
            groupId, groupTitle, actionKey, actionLabel,
            approval.PreparedIntent?.Id, approval.PreparedIntent?.AdmittedAtUtc);
        if(approval.FrozenLink is not null)intent=intent with {CohortLink=approval.FrozenLink};
        if (approval.PreparedIntent is { } prepared &&
            !CleaningOperationBatchStore.SameExactMoveRepresentation(prepared, intent))
        {
            PresentPreEffectStop("The reviewed move representation changed. No move started.");
            return;
        }
        if(approval.FrozenLink is not null)
        {
            var parent=approval.FrozenParent ?? throw new InvalidDataException("The original whole-parent consent is missing.");
            await cleaningOperationBatchStore.RunLinkedOriginalMoveAsync(intent,parent,accountConfigurationStore,
                publication=>RunAdmittedAsync(publication),CancellationToken.None);
            return;
        }
        try { await cleaningOperationBatchStore.AdmitNewExactMoveAsync(intent, CancellationToken.None); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            CleaningOperationBatchActiveIntent? observed = null;
            Exception? observationFailure = null;
            try { observed = await cleaningOperationBatchStore.ReadActiveIntentAsync(intent.Id, CancellationToken.None); }
            catch (Exception readFailure) when (readFailure is not OutOfMemoryException)
            { observationFailure = readFailure; }
            Exception? presentationFailure = null;
            try
            {
                if (OwnsApprovedMove())
                {
                    var copy = observed is null
                        ? "Cleaning Move admission did not return an acknowledgement. Review local intent history before another attempt."
                        : "Cleaning Move intent is retained. Review it before another attempt; no automatic replay will start.";
                    if (presentCapturedStatus is not null) presentCapturedStatus(copy);
                    else
                    {
                        StatusText = copy;
                        if (OwnsApprovedMove()) CleaningAssistantPreview = copy;
                    }
                }
            }
            catch (Exception callbackFailure) when (callbackFailure is not OutOfMemoryException)
            { presentationFailure = callbackFailure; }
            if (observationFailure is not null || presentationFailure is not null)
                throw new AggregateException(new[] { exception, observationFailure, presentationFailure }
                    .Where(error => error is not null).Cast<Exception>());
            throw;
        }

        await RunAdmittedAsync(null);

        async Task RunAdmittedAsync(IRetainedOriginalCleaningBatchPublication? publication)
        {
            retainIntentAcknowledgement?.Invoke();
            var items = new List<CleaningOperationBatchItem>(rows.Length);
            var localCommits = 0;
            var cleanupHeld = false;
            var stopFurtherEffects = false;
            string? stoppedForReview = null;
            Exception? lowerFailure = null;
            await RunOriginalCleaningRowsAsync(rows.Length, async index =>
            {
                var row = rows[index];
                var account = byAccount[row.Summary.AccountId];
                if (row.SkipReason != CleaningMovePlannedSkipReason.None)
                {
                    items.Add(new CleaningOperationBatchItem(row.Summary.Id, account.Id,
                        nameof(MessageOperationKind.Move), CleaningOperationItemState.Skipped,
                        $"Approved safe skip: {CleaningMoveSkipCopy(row.SkipReason)}.", null));
                    return;
                }
                var kind = CleaningExactMoveKind(row.Route!);
                if (stopFurtherEffects || !OwnsApprovedMove(verifyFrozenRows: false))
                {
                    items.Add(new CleaningOperationBatchItem(row.Summary.Id, account.Id,
                        kind.ToString(), CleaningOperationItemState.Skipped,
                        stoppedForReview ??
                        "Original Cleaning selection changed before this row was entered.", null));
                    return;
                }
                MessageMoveRowEffectReceipt receipt;
                try
                {
                    var route = routes[account.Id];
                    OriginalMailingListFrozenMoveExpectation? frozenExpected=null;
                    if(publication is not null)
                    {
                        var link=approval.FrozenLink ?? throw new InvalidDataException("The original frozen child link is missing.");
                        var attempt=link.Attempts.Single(item=>item.AccountId==row.Summary.AccountId && item.MessageId==row.Summary.Id);
                        await ((IOriginalMailingListFrozenCohortStore)localStore).RegisterOriginalMailingListFrozenEntryAsync(
                            publication,attempt.Ordinal,attempt.OperationId,CancellationToken.None);
                        frozenExpected=new(publication,attempt.Ordinal,attempt.OperationId,
                            row.ExpectedCleaning ?? throw new InvalidDataException("The fresh original protection comparison is missing."));
                    }
                    retainEnteredMove?.Invoke();
                    receipt = await AcquireMoveRowEffectReceiptAsync(row.Summary,
                        account.AccountIncarnationId, route.Destination, route.Folders,
                        account.ProviderReplay, isUndoRestore: false, CancellationToken.None,
                        originalSelection: account.WriterSelection,
                        expectedLocalAccountGeneration: account.Lifetime!.LocalGeneration,
                        expectedProviderKind: account.Lifetime.ProviderKind,
                        expectedCleaning: row.ExpectedCleaning,expectedFrozen:frozenExpected);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    lowerFailure = exception;
                    stopFurtherEffects = true;
                    stoppedForReview = "A prior entered local move needs review before another row can start.";
                    items.Add(new CleaningOperationBatchItem(row.Summary.Id, account.Id,
                        kind.ToString(), CleaningOperationItemState.EffectUnconfirmed,
                        "The entered local move needs review before any retry.", null));
                    return;
                }
                var effect = receipt.StoreEffect;
                var exact = string.Equals(receipt.MessageId, row.Summary.Id, StringComparison.Ordinal) &&
                    string.Equals(receipt.AccountId, row.Summary.AccountId, StringComparison.Ordinal) &&
                    string.Equals(receipt.ExpectedLocalIncarnationToken,
                        row.Summary.LocalIncarnationToken, StringComparison.Ordinal) &&
                    Equals(receipt.ExpectedRoute, row.Route) && receipt.Kind == kind &&
                    (!account.ProviderReplay ||
                        Equals(receipt.AdmittedWriter, account.WriterSelection?.Identity));
                var uncertain = !exact || receipt.EffectIdentityHeld ||
                    effect.Disposition == MessageMoveEffectDisposition.Unconfirmed ||
                    effect.Disposition == MessageMoveEffectDisposition.Committed &&
                    account.ProviderReplay && effect.CommittedQueueOperationId is null;
                var committed = !uncertain && effect.Disposition == MessageMoveEffectDisposition.Committed;
                if (committed) localCommits++;
                var rowCleanupHeld = receipt.IssuerCleanupHeld || effect.CleanupHeld;
                cleanupHeld |= rowCleanupHeld;
                stopFurtherEffects |= rowCleanupHeld || uncertain;
                if (rowCleanupHeld || uncertain)
                    stoppedForReview = "A prior entered local move needs review before another row can start.";
                var state = uncertain ? CleaningOperationItemState.EffectUnconfirmed
                    : committed ? account.ProviderReplay
                        ? CleaningOperationItemState.QueuedForProviderReplay
                        : CleaningOperationItemState.CompletedLocalOnly
                    : CleaningOperationItemState.Skipped;
                var detail = uncertain
                    ? "The local move or its original queue identity needs review before any retry."
                    : committed
                        ? rowCleanupHeld ? "Local move acknowledged; resource cleanup needs review."
                        : account.ProviderReplay ? "Local move acknowledged; original provider replay is queued."
                        : "Local move acknowledged; no provider replay was issued."
                    : rowCleanupHeld ? "No local move was acknowledged; resource cleanup needs review."
                    : "The original row, account lifetime, or folder route changed before a local move.";
                var originalReplayWitness = state == CleaningOperationItemState.QueuedForProviderReplay
                    ? CaptureOriginalCleaningReplayWitness(receipt, account.Lifetime!.LocalGeneration)
                    : null;
                if (state == CleaningOperationItemState.QueuedForProviderReplay && originalReplayWitness is null)
                {
                    // The acknowledged local move stays acknowledged. Missing original
                    // queue proof makes replay controls unavailable and holds overlap.
                    cleanupHeld = true;
                    stopFurtherEffects = true;
                    stoppedForReview = "A known local move lacks replay proof; review before another row starts.";
                    detail = "Local move acknowledged; original provider queue proof needs review.";
                }
                items.Add(new CleaningOperationBatchItem(row.Summary.Id, account.Id, kind.ToString(),
                    state, detail, state == CleaningOperationItemState.QueuedForProviderReplay
                        ? effect.CommittedQueueOperationId : null)
                {
                    OriginalReplayWitness = originalReplayWitness
                });
                if(publication is not null)
                {
                    var attempt=approval.FrozenLink!.Attempts.Single(item=>item.AccountId==row.Summary.AccountId && item.MessageId==row.Summary.Id);
                    try {await cleaningOperationBatchStore.RetainLinkedRowSettlementAsync(publication,
                        new(attempt.Ordinal,attempt.OperationId,effect,!exact||receipt.EffectIdentityHeld,receipt.IssuerCleanupHeld),CancellationToken.None);}
                    catch(Exception error) when(error is not OutOfMemoryException)
                    {lowerFailure??=error;stopFurtherEffects=true;stoppedForReview="The original linked result is retained but its settlement needs review.";}
                }
            });
            var unconfirmed = items.Count(item => item.State == CleaningOperationItemState.EffectUnconfirmed);
            var skipped = items.Count(item => item.State == CleaningOperationItemState.Skipped);
            var batch = new CleaningOperationBatchRecord(intent.Id, intent.AdmittedAtUtc,
                DateTimeOffset.UtcNow, intent.GroupId, intent.GroupTitle, intent.ActionKey,
                intent.ActionLabel,
                unconfirmed > 0 || skipped > 0 || cleanupHeld
                    ? CleaningOperationBatchState.Partial : CleaningOperationBatchState.Completed,
                rows.Length, localCommits, skipped, 0, items)
            {
                SourceAccountIds = approval.Accounts.Select(account => account.Id).ToArray(),
                UnconfirmedCount = unconfirmed,
                CleanupHeld = cleanupHeld,
                CohortLink = approval.FrozenLink
            };
            // Actual per-row receipt DATA survives a later history write failure.
            // It is not an acknowledgement that history publication completed.
            retainKnownBatch?.Invoke(batch);
            try
            {
                if(publication is null)await cleaningOperationBatchStore.FinalizeAdmittedAsync(batch,CancellationToken.None);
                else await cleaningOperationBatchStore.FinalizeLinkedOriginalMoveAsync(publication,batch,CancellationToken.None);
            }
            catch (Exception finalFailure) when (finalFailure is not OutOfMemoryException && lowerFailure is not null)
            { throw new AggregateException(lowerFailure!, finalFailure); }
            retainHistoryAcknowledgement?.Invoke();
            var failures = new List<Exception>(4);
            if (lowerFailure is not null) failures.Add(lowerFailure);
            if (cleanupHeld) failures.Add(new InvalidOperationException(
                "The original Cleaning Move retained acknowledged results but resource cleanup needs review."));
            if (unconfirmed > 0) failures.Add(new InvalidOperationException(
                "The original Cleaning Move retained an unconfirmed effect. Review its saved batch before another attempt."));
            try
            {
                AddAudit("User", "Cleaning Assistant move recorded",
                    $"{actionLabel}: {localCommits} local move(s) acknowledged; {skipped} skipped; {unconfirmed} unconfirmed");
            }
            catch (Exception error) when (error is not OutOfMemoryException) { failures.Add(error); }
            try
            {
                if (OwnsApprovedMove(verifyFrozenRows: false))
                {
                    if (presentCapturedStatus is null)
                        await RefreshCleaningOperationBatchProgressAsync(CancellationToken.None);
                    if (OwnsApprovedMove(verifyFrozenRows: false))
                    {
                        var copy = unconfirmed > 0 || cleanupHeld
                            ? $"{localCommits} local move(s) acknowledged; the batch needs review before another attempt."
                            : $"{localCommits} local move(s) acknowledged across {approval.Accounts.Length} account(s); {skipped} row(s) were not moved.";
                        if (presentCapturedStatus is not null) presentCapturedStatus(copy);
                        else
                        {
                            CleaningAssistantPreview = copy;
                            if (OwnsApprovedMove(verifyFrozenRows: false)) StatusText = copy;
                        }
                    }
                    if (!deferMailboxRefresh && publishCapturedResultBeforeRefresh is not null && OwnsApprovedMove(verifyFrozenRows: false))
                        await publishCapturedResultBeforeRefresh();
                    if (!deferMailboxRefresh && localCommits > 0 && OwnsApprovedMove(verifyFrozenRows: false))
                    {
                        var exactMoveRefreshConfirmed = false;
                        try
                        {
                            exactMoveRefreshConfirmed = await LoadFoldersAndMessagesAsync(CancellationToken.None,
                                mayPublishHeadline: () => false);
                        }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        {
                            exactMoveRefreshConfirmed = false;
                        }
                        if (!exactMoveRefreshConfirmed && OwnsApprovedMove(verifyFrozenRows: false))
                        {
                            var viewUnconfirmedCopy = $"{CleaningAssistantPreview} Refresh mail to confirm the updated view.";
                            CleaningAssistantPreview = viewUnconfirmedCopy;
                            if (OwnsApprovedMove(verifyFrozenRows: false)) StatusText = viewUnconfirmedCopy;
                        }
                    }
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException) { failures.Add(error); }
            if (failures.Count == 1)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures.Count > 1) throw new AggregateException(failures);
        }

    }

    // The original admitted ordered row traversal is shared by legacy Move
    // and current action children. Each entered row Task fully settles before
    // the next callback; this adds no dispatcher, store or operation owner.
    private static async Task RunOriginalCleaningRowsAsync(int count, Func<int, Task> enterAndSettle)
    {
        for (var index = 0; index < count; index++) await enterAndSettle(index);
    }

    private static MessageOperationKind CleaningExactMoveKind(MessageMoveExpectedRoute route) =>
        route.DestinationFolderKind switch
        {
            WellKnownFolder.Trash => MessageOperationKind.Delete,
            WellKnownFolder.Archive => MessageOperationKind.Archive,
            _ => MessageOperationKind.Move
        };
    private static long KnownSubscriptionLocalChanges(OriginalMailingListFrozenCohort parent) =>
        parent.RowActionFormat==MailSubscriptionCurrentActionsFormat.RowActionFormat
            ? parent.CurrentActionCounts is { } counts
                ? checked(counts.ReadLocalCommitted+counts.MoveLocalCommitted+counts.MoveProviderQueued)
                : throw new InvalidDataException("The actual current-action counts are unavailable.")
            : checked(parent.Counts.LocalCommitted+parent.Counts.ProviderQueued);

    private static bool IsUnenteredSubscriptionCurrentMember(OriginalMailingListFrozenCohort parent,
        OriginalMailingListFrozenMember member) => member.OperationId is null &&
        member.CurrentActionRead is {ReadOperationId:null} read && !read.ReadCleanupHeld && !read.ReadProviderCleanupHeld &&
        (!MailSubscriptionCurrentActionsFormat.HasRead(parent.CurrentActions) || read.ReadLocalOutcome==MailSubscriptionReadLocalOutcome.Unentered) &&
        (!MailSubscriptionCurrentActionsFormat.HasMove(parent.CurrentActions) || member.Outcome==MailCleaningMemberOutcome.Unentered);

    private async Task<OriginalSubscriptionContinuation> ObserveOriginalMailingListFrozenContinuationAsync(
        ExistingListMoveContext capture,OriginalMailingListFrozenCohort parent,CancellationToken token)
    {
        if(!OwnsExistingListMoveContext(capture) || !ReferenceEquals(capture.Store,localStore) ||
            !ReferenceEquals(capture.Query,queryService) || !ReferenceEquals(capture.Commands,commandService) ||
            capture.Scope!=parent.SourceScope || localStore is not IOriginalMailingListFrozenCohortStore)
            return parent.RowActionFormat == MailSubscriptionCurrentActionsFormat.RowActionFormat
                ? new(null,new(parent,MailCleaningCohortContinuationDisposition.SourceChanged,null,null))
                : new(new(parent,MailCleaningCohortContinuationDisposition.SourceChanged,null),null);
        // The entire file→fresh-account→Data inspection, including original
        // physical retirement, remains on this one retained worker Task.
        if(parent.RowActionFormat == MailSubscriptionCurrentActionsFormat.RowActionFormat)
        {
            var current=await Task.Run(()=>cleaningOperationBatchStore.ObserveCurrentActionsContinuationAsync(
                parent,accountConfigurationStore,token),token).ConfigureAwait(false);
            return new(null,current);
        }
        var result=await Task.Run(()=>cleaningOperationBatchStore.ObserveFrozenContinuationAsync(
            parent,accountConfigurationStore,token),token).ConfigureAwait(false);
        return new(result,null);
    }

    private async Task<OriginalMailingListFrozenCohort> ExecuteOriginalMailingListFrozenCohortAsync(
        ExistingListMoveContext capture,OriginalMailingListFrozenCohort approved,
        Func<bool> ownsCurrent,Func<bool> pauseRequested,
        Func<OriginalMailingListFrozenCohort,Task> retainLatest,
        Func<CleaningOperationBatchRecord,Task> retainKnownChild,
        Func<string,Task> presentStatus,
        Func<OriginalMailingListFrozenCohort,Task> publishKnownResultBeforeRefresh,
        string? finishRecordedBatchOnly,CancellationToken token)
    {
        // UI starts this WHOLE driver exactly once through the original
        // StartCleaningExactMoveOwnedTask. The child calls the same admitted
        // loop directly; it never acquires that capacity1 admission recursively.
        if(localStore is not IOriginalMailingListFrozenCohortStore store || !OwnsExistingListMoveContext(capture) ||
            !ReferenceEquals(capture.Store,localStore) || !ReferenceEquals(capture.Query,queryService) ||
            !ReferenceEquals(capture.Commands,commandService) || capture.Scope!=approved.SourceScope ||
            approved.CurrentActions!=capture.CurrentActions)
            throw new InvalidOperationException("The same original Cleaning source/store is required.");
        var current=approved;
        var initialKnown=KnownSubscriptionLocalChanges(approved);
        var failures=new List<Exception>(8);var enteredAnyChild=false;
        var status="preparing";
        try {await RunParentBodyAsync();}
        catch(Exception error){failures.Add(error);status="held";}
        finally
        {
            try {await presentStatus(status);}catch(Exception error){failures.Add(error);}
            // Known-result publication is NOT full-task retirement. The original
            // physical busy/tail still blocks new commands through this callback
            // and the single optional original refresh, including failure paths.
            try {await publishKnownResultBeforeRefresh(current);}catch(Exception error){failures.Add(error);}
            if(enteredAnyChild && KnownSubscriptionLocalChanges(current)>initialKnown && ownsCurrent())
                try {await LoadFoldersAndMessagesAsync(CancellationToken.None,mayPublishHeadline:()=>false);}
                catch(Exception error){failures.Add(error);}
        }
        if(failures.Count==1)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if(failures.Count>1)throw new AggregateException(failures);
        return current;

        async Task RunParentBodyAsync()
        {
            await presentStatus(status);
            var continuation=await ObserveOriginalMailingListFrozenContinuationAsync(capture,current,token);
            if(continuation.Cohort is { } observed){current=observed;await retainLatest(current);}
            if(finishRecordedBatchOnly is not null)
            {
                if(!MailCleaningCohortStorageFormat.IsCanonicalId(finishRecordedBatchOnly) ||
                    continuation.Disposition is not (MailCleaningCohortContinuationDisposition.RecoveryAvailable or
                        MailCleaningCohortContinuationDisposition.Ready or MailCleaningCohortContinuationDisposition.NoRemaining) ||
                    continuation.Disposition==MailCleaningCohortContinuationDisposition.RecoveryAvailable &&
                        continuation.RecoveryBatchId!=finishRecordedBatchOnly)
                {status="held";return;}
                if(current.RowActionFormat==MailSubscriptionCurrentActionsFormat.RowActionFormat)
                {
                    // Same-ID recording only, with actual final/latest receipt
                    // callback. This branch can never enter the positive loop.
                    _=await Task.Run(()=>cleaningOperationBatchStore.FinishCurrentActionsRecordedResultAsync(
                        current,finishRecordedBatchOnly,accountConfigurationStore,
                        (_,known)=>retainKnownChild(known),token),token);
                }
                else
                {
                    var recorded=await store.ObserveOriginalMailingListFrozenBatchAsync(current.Id,finishRecordedBatchOnly,token);
                    if(recorded.Phase is not (MailCleaningCohortBatchPhase.Settling or MailCleaningCohortBatchPhase.Settled) ||
                        recorded.Receipt is not {CleanupHeld:false,UnconfirmedCount:0} receipt)
                    {status="held";return;}
                    await retainKnownChild(receipt);
                    _=await Task.Run(()=>cleaningOperationBatchStore.FinishFrozenRecordedResultAsync(
                        current,finishRecordedBatchOnly,accountConfigurationStore,token),token);
                }
                var after=await store.ReadOriginalMailingListFrozenCohortAsync(current.Id,CancellationToken.None);
                if(after is not null){current=after;await retainLatest(current);}
                status="recorded";return;
            }
            if(continuation.Disposition==MailCleaningCohortContinuationDisposition.NoRemaining)
            {status="finished";return;}
            if(continuation.Disposition!=MailCleaningCohortContinuationDisposition.Ready)
            {status="held";return;}
            if(current.Phase==MailCleaningCohortPhase.Paused)
            {
                var resumed=current.RowActionFormat==MailSubscriptionCurrentActionsFormat.RowActionFormat &&
                    store is IOriginalMailSubscriptionCurrentActionsStore actionStore
                    ? await actionStore.ResumeOriginalMailingListCurrentActionsAsync(current.Id,current.Revision,token)
                    : await store.ResumeOriginalMailingListFrozenCohortAsync(current.Id,current.Revision,token);
                if(resumed.Cohort is { } latest){current=latest;await retainLatest(current);}
                if(resumed.Disposition!=MailCleaningCohortDisposition.Complete)
                {status="held";return;}
            }
            if(current.Phase!=MailCleaningCohortPhase.Approved)
            {status="held";return;}
            long first=0;
            while(first<current.Counts.Frozen)
            {
                if(pauseRequested() || !ownsCurrent() || token.IsCancellationRequested)
                {
                    var paused=await store.SetOriginalMailingListFrozenPauseAsync(current.Id,current.Revision,false,CancellationToken.None);
                    if(paused.Cohort is { } latest){current=latest;await retainLatest(current);}
                    status="paused";break;
                }
                var count=checked((int)Math.Min(MailCleaningCohortStorageFormat.MaximumChildRows,current.Counts.Frozen-first));
                var childId=Guid.NewGuid().ToString("N");
                var admittedAt=DateTimeOffset.UtcNow;
                var operationIds=new Dictionary<long,string>(count);
                var currentOperationIds=new Dictionary<long,SubscriptionCurrentRowIds>(count);
                CleaningExactMoveApproval? childApproval=null;
                SubscriptionCurrentChild? currentChild=null;
                while(true)
                {
                    var page=await Task.Run(()=>store.ReadOriginalMailingListFrozenPageAsync(current.Id,current.Revision,first,count,token),token);
                    var reviewed=await Task.Run(()=>SelectedMessageMimeSecurityReader.ReviewOriginalMailingListFrozenPageAsync(
                        capture.Query,page,token),token);
                    if(reviewed.RequiresSmallerPage && count>1){count=Math.Max(1,count/2);continue;}
                    var selected=page.Members.Where(member=>member.Review==MailCleaningMemberReview.Eligible &&
                        (current.RowActionFormat==MailSubscriptionCurrentActionsFormat.RowActionFormat
                            ? IsUnenteredSubscriptionCurrentMember(current,member)
                            : member.Outcome==MailCleaningMemberOutcome.Unentered && member.OperationId is null)).ToArray();
                    if(selected.Length==0)break;
                    var prepared=await Task.Run(()=>
                    {
                        var input=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
                        if(!input.Charge(workingBytes:count*512L+16384))throw new InvalidDataException("The original child projection is unavailable.");
                        var rows=new OriginalMailingListCleaningReviewedRow[selected.Length];
                        for(var at=0;at<selected.Length;at++)
                        {
                            var member=selected[at];
                            var row=reviewed.Members.Single(candidate=>candidate.Ordinal==member.Ordinal);
                            if(row.Classification!=MailCleaningMemberReview.Eligible || row.Review is not {ProtectionHeaders:{}} actual ||
                                (current.RowActionFormat==MailSubscriptionCurrentActionsFormat.RowActionFormat
                                    ? MailSubscriptionCurrentActionsFormat.CreateReviewFingerprint(current.CurrentActions,current.SourceScope,current.SourceDatabaseEpoch,
                                        member.Ordinal,actual.Row,actual.ProtectionHeaders,current.UsesPublishedHeaders)
                                    : MailCleaningCohortStorageFormat.CreateReviewFingerprint(current.SourceScope,current.SourceDatabaseEpoch,
                                        member.Ordinal,actual.Row,actual.ProtectionHeaders,current.UsesPublishedHeaders))!=member.ReviewFingerprint)
                                return (Rows:(OriginalMailingListCleaningReviewedRow[]?)null,Summaries:(MailMessageSummary[]?)null);
                            var summary=actual.Row.Summary;
                            if(!input.Charge(workingBytes:checked(16L*(summary.To.Count+summary.Cc.Count)+8192)))
                                throw new InvalidDataException("The complete original child projection exceeds its working purpose.");
                            rows[at]=actual with {Row=actual.Row with {Summary=FreezeCleaningMoveSummary(summary)}};
                        }
                        return (Rows:(OriginalMailingListCleaningReviewedRow[]?)rows,Summaries:(MailMessageSummary[]?)rows.Select(row=>row.Row.Summary).ToArray());
                    },token);
                    if(prepared.Rows is null || prepared.Summaries is null)
                    {status="held";break;}
                    var routes=capture.HasMove ? await ReadExistingListMoveFoldersForEffectAsync(capture,current.SourceDatabaseEpoch,token)
                        : Array.Empty<MailFolder>();
                    if(capture.HasMove && routes.Count!=2){status="held";break;}
                    var replay=ResolveAccountCapability(capture.Scope.AccountId).SupportsProviderReplay;
                    IQueueCreationIdentitySelection? selection=null;
                    if(replay)
                    {
                        selection=await Task.Run(()=>accountConfigurationStore.CaptureCurrentSelectionAsync(capture.Scope.AccountId,token),token);
                        if(selection.Identity.AccountId!=capture.Scope.AccountId ||
                            selection.Identity.AccountIncarnationId!=capture.Scope.ExpectedAccountIncarnationId ||
                            selection.Identity.ProviderKind!=capture.Scope.ExpectedProviderKind)
                        {status="held";break;}
                    }
                    CleaningOperationBatchActiveIntent? intent=null;
                    CleaningExactMoveApproval? candidate=null;
                    await PublishMailContentRefreshProjectionAsync(()=>
                    {
                        if(!ownsCurrent() || pauseRequested() || !OwnsExistingListMoveContext(capture) ||
                            statusPresentationActor is not {IsHeadless:false,IsCurrentActor:true} actor)return false;
                        if(current.RowActionFormat==MailSubscriptionCurrentActionsFormat.RowActionFormat)
                        {
                            currentChild=CaptureSubscriptionCurrentChild(capture,current,childId,admittedAt,first,count,
                                prepared.Rows,selected,selection,routes,currentOperationIds,()=>ownsCurrent() && !pauseRequested());
                            intent=currentChild?.Intent;
                            return true;
                        }
                        candidate=CaptureCleaningExactMoveApprovalCore(null,null,capture.MoveDestination,[capture.Scope.AccountId],
                            prepared.Summaries.Length,index=>prepared.Summaries[index],actor,
                            ownsCapturedContext:()=>ownsCurrent() && !pauseRequested(),summariesAlreadyFrozen:true,
                            boundedTargets:[capture.SourceFolder,capture.MoveDestination]);
                        if(candidate is null || candidate.Accounts.Length!=1 || candidate.Rows.Any(row=>row.SkipReason!=CleaningMovePlannedSkipReason.None))
                        {candidate=null;return true;}
                        var account=candidate.Accounts[0];
                        if(account.ProviderReplay!=replay){candidate=null;return true;}
                        candidate=candidate with
                        {
                            Accounts=[account with {WriterSelection=selection}],FrozenParent=current,
                            Rows=candidate.Rows.Select((row,index)=>row with {ExpectedCleaning=new(capture.Scope,
                                current.SourceDatabaseEpoch,prepared.Rows[index].Row,prepared.Rows[index].ProtectionHeaders!)}).ToArray(),
                            ReadBoundedFolders=(accountId,cancellation)=>accountId==capture.Scope.AccountId
                                ? ReadExistingListMoveFoldersForEffectAsync(capture,current.SourceDatabaseEpoch,cancellation)
                                : Task.FromException<IReadOnlyList<MailFolder>>(new InvalidOperationException("The original child account changed."))
                        };
                        if(!TryResolveCleaningExactMoveRoutes(candidate,candidate.Accounts[0],routes.ToArray(),out var destination))
                        {candidate=null;return true;}
                        var attempts=new OriginalCleaningCohortMemberAttempt[selected.Length];
                        for(var index=0;index<selected.Length;index++)
                        {
                            var member=selected[index];
                            if(!operationIds.TryGetValue(member.Ordinal,out var operationId))
                            {operationId=CleaningExactMoveKind(candidate.Rows[index].Route!).ToString().ToLowerInvariant()+"-"+Guid.NewGuid().ToString("N");operationIds.Add(member.Ordinal,operationId);}
                            attempts[index]=new(member.Ordinal,capture.Scope.AccountId,member.MessageId,member.MessageLocalIncarnationToken,operationId);
                        }
                        var link=new OriginalCleaningCohortBatchLink(current.Id,childId,current.Revision,current.ReviewGeneration,
                            current.MembershipFingerprint,current.ReviewFingerprint!,first,count,current.DestinationFolderId!,
                            current.DestinationProviderPath!,current.UsesPublishedHeaders,Array.AsReadOnly(attempts));
                        candidate=candidate with {FrozenLink=link};
                        var resolved=new Dictionary<string,(MailFolder[] Folders,MailFolder Destination)>(StringComparer.Ordinal)
                            {[capture.Scope.AccountId]=(routes.ToArray(),destination!)};
                        intent=CreateCleaningExactMoveIntent(candidate,resolved,ExistingListMoveGroupId(capture),
                            capture.Scope.ObservedListId,"move",capture.Locale["mail.existing-list-move.action"].Text,childId,admittedAt) with {CohortLink=link};
                        return true;
                    },token);
                    if(candidate is null && currentChild is null || intent is null){status="held";break;}
                    var representation=await Task.Run(()=>currentChild is not null
                        ? cleaningOperationBatchStore.ObserveCurrentActionsRepresentationAsync(intent,token,
                            includeCompletionEvidence:OriginalCompletionNotificationOwner.UsesOriginalCompletionEvidence)
                        : cleaningOperationBatchStore.ObserveExactMoveRepresentationAsync(intent,token,allowLinked:true),token);
                    if(representation is {GuaranteedFits:true,Snapshot:{}})
                    {
                        if(currentChild is not null)currentChild=currentChild with {Intent=representation.Snapshot};
                        else childApproval=candidate! with {PreparedIntent=representation.Snapshot};
                        break;
                    }
                    currentChild=null;
                    if(count>1){count=Math.Max(1,count/2);continue;}
                    status="held";break;
                }
                if(status=="held")
                {
                    var held=await store.HoldOriginalMailingListFrozenCohortAsync(current.Id,current.Revision,CancellationToken.None);
                    if(held.Cohort is { } latest){current=latest;await retainLatest(current);}
                    break;
                }
                if(childApproval is null && currentChild is null){first+=count;continue;}
                status="moving";await presentStatus(status);
                CleaningOperationBatchRecord? knownChild=null;string? diagnostic=null;Task? actual=null;
                var capturedApproval=childApproval;
                var capturedCurrent=currentChild;
                await PublishMailContentRefreshProjectionAsync(()=>
                {
                    if(!ownsCurrent() || pauseRequested())return false;
                    enteredAnyChild=true;
                    if(capturedCurrent is not null)
                    {
                        actual=Task.Run(()=>ExecuteSubscriptionCurrentChildAsync(capture,current,capturedCurrent,ownsCurrent,pauseRequested,
                            async batch=>{knownChild=batch;await retainKnownChild(batch);}),CancellationToken.None);
                        return true;
                    }
                    actual=ExecuteCleaningExactMoveCoreAsync(capturedApproval!,
                        verify=>ownsCurrent() && !pauseRequested() && OwnsCleaningExactMoveApprovalCore(capturedApproval!,
                            capturedApproval!.Rows.Length,index=>capturedApproval.Rows[index].Summary,verifyFrozenRows:false),
                        capturedApproval!.PreparedIntent!.GroupId,capturedApproval.PreparedIntent.GroupTitle,
                        capturedApproval.PreparedIntent.ActionKey,capturedApproval.PreparedIntent.ActionLabel,
                        presentCapturedStatus:copy=>diagnostic=copy,retainKnownBatch:batch=>knownChild=batch,deferMailboxRefresh:true);
                    return true;
                },CancellationToken.None);
                try
                {
                    if(actual is null){status="paused";break;}
                    await actual;
                }
                catch(Exception error){failures.Add(error);status="held";}
                finally
                {
                    // Keep actual typed results separate from any later parent
                    // read. Failure never manufactures a persisted count/ACK.
                    if(knownChild is not null && capturedCurrent is null)
                        try {await retainKnownChild(knownChild);}catch(Exception error){failures.Add(error);status="held";}
                    try
                    {
                        var observedCohort=await store.ReadOriginalMailingListFrozenCohortAsync(current.Id,CancellationToken.None);
                        if(observedCohort is not null){current=observedCohort;await retainLatest(current);}
                    }
                    catch(Exception error){failures.Add(error);status="held";}
                }
                if(status=="held")break;
                if(knownChild is null)
                {
                    // A genuine old preflight refusal is not a completed child.
                    // Retain the complete parent and require an explicit review.
                    _=diagnostic;
                    var held=await store.HoldOriginalMailingListFrozenCohortAsync(current.Id,current.Revision,CancellationToken.None);
                    if(held.Cohort is { } latest){current=latest;await retainLatest(current);}
                    status="held";break;
                }
                first+=count;
            }
            if(status is not ("held" or "paused"))
            {
                var completed=current.RowActionFormat==MailSubscriptionCurrentActionsFormat.RowActionFormat &&
                    store is IOriginalMailSubscriptionCurrentActionsStore actionStore
                    ? await actionStore.CompleteOriginalMailingListCurrentActionsAsync(current.Id,current.Revision,CancellationToken.None)
                    : await store.CompleteOriginalMailingListFrozenCohortAsync(current.Id,current.Revision,CancellationToken.None);
                if(completed.Cohort is { } latest){current=latest;await retainLatest(current);}
                status=completed.Disposition==MailCleaningCohortDisposition.Complete?"finished":"held";
            }
        }
    }

}
