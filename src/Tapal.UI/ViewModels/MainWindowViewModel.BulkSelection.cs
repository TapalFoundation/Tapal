using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Core.Lifetime;
using Tapal.Core.Domain;
using Tapal.App.Diagnostics;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Selection transitions revoke any original-mail move still preflighting
    // folders, even if the checked set later returns to the same rows.
    private long bulkSelectionIntentRevision;
    private long bulkSelectionProjectionRevision;
    private bool bulkSelectionScopeReviewRequired;
    private bool bulkSelectionScopeReviewWasPolicyChange;
    private bool bulkSelectionStagedRowChange;

    private static bool SameSpecialFolderCohort(
        IReadOnlyList<AccountSpecialFolderPolicySnapshot>? previous,
        IReadOnlyList<AccountSpecialFolderPolicySnapshot>? current) =>
        ReferenceEquals(previous, current) ||
        previous is not null && current is not null &&
        previous.SequenceEqual(current);

    private sealed record BulkSelectionRowWitness(
        string AccountId, string MessageId, string LocalIncarnationToken,
        string? AccountIncarnationId, string AccountLocalGeneration);

    private BulkSelectionRowWitness[]? CaptureBulkSelectionRowWitnesses()
    {
        var accounts = Accounts.Where(account => !account.IsUnified)
            .ToLookup(account => account.Id, StringComparer.Ordinal);
        var selected = messageRows.Where(row => row.IsSelected).ToArray();
        var result = new BulkSelectionRowWitness[selected.Length];
        for (var index = 0; index < selected.Length; index++)
        {
            var row = selected[index];
            var summary = row.Summary;
            var matching = accounts[summary.AccountId].Take(2).ToArray();
            if (matching.Length != 1 ||
                string.IsNullOrWhiteSpace(summary.LocalIncarnationToken) ||
                !string.Equals(row.AccountId, summary.AccountId, StringComparison.Ordinal) ||
                !string.Equals(row.Id, summary.Id, StringComparison.Ordinal))
                return null;
            var entered = mailContentListReceipt?.EnteredSpecialFolderCohort;
            var originalPolicy = entered?.Where(policy =>
                    string.Equals(policy.AccountId, summary.AccountId, StringComparison.Ordinal))
                .Take(2).ToArray();
            if (entered is not null &&
                (originalPolicy is not { Length: 1 } ||
                 !string.Equals(originalPolicy[0].AccountIncarnationId,
                     matching[0].AccountIncarnationId, StringComparison.Ordinal) ||
                 string.IsNullOrWhiteSpace(originalPolicy[0].LocalGeneration)))
                return null;
            var localGeneration = originalPolicy is { Length: 1 }
                ? originalPolicy[0].LocalGeneration
                : matching[0].SpecialFolderPolicySnapshot?.LocalGeneration;
            if (string.IsNullOrWhiteSpace(localGeneration)) return null;
            result[index] = new(summary.AccountId, summary.Id,
                summary.LocalIncarnationToken!, matching[0].AccountIncarnationId,
                localGeneration!);
        }
        return result;
    }

    private bool OwnsEntireBulkSelectionOnPage(
        IReadOnlyList<BulkSelectionRowWitness>? original,
        IReadOnlySet<(string AccountId, string MessageId)> intendedIds,
        IReadOnlyList<MessageRowViewModel> displayed,
        IReadOnlyList<AccountSpecialFolderPolicySnapshot>? enteredCohort)
    {
        if (original is null || original.Count != intendedIds.Count) return false;
        var accounts = Accounts.Where(account => !account.IsUnified)
            .ToLookup(account => account.Id, StringComparer.Ordinal);
        var rows = new Dictionary<(string AccountId, string MessageId), MessageRowViewModel>();
        var ambiguous = new HashSet<(string AccountId, string MessageId)>();
        foreach (var row in displayed)
        {
            var key = (row.AccountId, row.Id);
            if (!rows.TryAdd(key, row)) ambiguous.Add(key);
        }
        foreach (var witness in original)
        {
            var key = (witness.AccountId, witness.MessageId);
            var matchingAccount = accounts[witness.AccountId].Take(2).ToArray();
            var enteredPolicy = enteredCohort?.Where(policy =>
                    string.Equals(policy.AccountId, witness.AccountId, StringComparison.Ordinal))
                .Take(2).ToArray();
            if (!intendedIds.Contains(key) || ambiguous.Contains(key) ||
                !rows.TryGetValue(key, out var row) ||
                matchingAccount.Length != 1 ||
                enteredCohort is not null &&
                    (enteredPolicy is not { Length: 1 } ||
                     !string.Equals(enteredPolicy[0].AccountIncarnationId,
                         matchingAccount[0].AccountIncarnationId, StringComparison.Ordinal) ||
                     string.IsNullOrWhiteSpace(enteredPolicy[0].LocalGeneration)) ||
                string.IsNullOrWhiteSpace(enteredPolicy is { Length: 1 }
                    ? enteredPolicy[0].LocalGeneration
                    : matchingAccount[0].SpecialFolderPolicySnapshot?.LocalGeneration) ||
                !string.Equals(matchingAccount[0].AccountIncarnationId,
                    witness.AccountIncarnationId, StringComparison.Ordinal) ||
                !string.Equals(enteredPolicy is { Length: 1 }
                        ? enteredPolicy[0].LocalGeneration
                        : matchingAccount[0].SpecialFolderPolicySnapshot?.LocalGeneration,
                    witness.AccountLocalGeneration, StringComparison.Ordinal) ||
                !string.Equals(row.Summary.LocalIncarnationToken,
                    witness.LocalIncarnationToken, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    public int SelectedCount => Messages.Count(message => message.IsSelected);

    public string SelectionLabel => SelectedCount > 0
        ? shellLocalization.Format("mail.bulk.selected-scope",
            [SelectedCount.ToString(), loadedMessageRows.Count.ToString(),
                loadedMessageExportScopeLabel]).Text
        : shellLocalization[bulkSelectionScopeReviewRequired
            ? bulkSelectionScopeReviewWasPolicyChange
                ? "mail.bulk.review-all-mail" : "mail.bulk.review-page"
            : "mail.bulk.select-prompt"].Text;

    public bool HasBulkSelection => SelectedCount > 0;

    public bool IsBulkSelectionModeToggleVisible => HasRealAccounts && Messages.Count > 0;

    public bool IsMessageRowBulkSelectionVisible =>
        IsBulkSelectionModeEnabled || HasBulkSelection || bulkSelectionScopeReviewRequired;

    public bool IsMessageListSelectionControlsVisible =>
        HasRealAccounts &&
        (Messages.Count > 0 ||
         bulkSelectionScopeReviewRequired && HasVerifiedMailContentPresentation) &&
        (IsBulkSelectionModeEnabled || HasBulkSelection || bulkSelectionScopeReviewRequired);

    public string BulkSelectionModeToggleLabel => IsMessageRowBulkSelectionVisible ? "Done" : "Select";

    public string BulkSelectionModeAccessibilityName => IsMessageRowBulkSelectionVisible
        ? "Finish selecting messages"
        : "Select messages for bulk action";

    public string BulkSelectionModeHelpText => IsMessageRowBulkSelectionVisible
        ? "Clear the current selection and return the message list to reading mode."
        : "Show message checkboxes for selecting multiple visible messages.";

    public string BulkSelectionModeStatusText => IsMessageRowBulkSelectionVisible
        ? "Bulk selection mode is on."
        : "Bulk selection mode is off.";

    private readonly SourceSerializedObservablePublication<MailSelectionFlag> bulkSelectionModePublication;

    // Mutable progress belongs only to this synchronous original input. It is
    // never a latest-input slot, replacement source or effect/retirement grant.
    internal sealed class BulkSelectionCommandInput(
        MainWindowViewModel owner, object stamp, long revision,
        Func<bool> source, BulkSelectionTarget[] targets)
    {
        internal MainWindowViewModel Owner { get; } = owner;
        internal object Stamp { get; } = stamp;
        internal long ExpectedRevision { get; private set; } = revision;
        internal BulkSelectionTarget[] Targets { get; } = targets;
        internal bool IsCurrent() =>
            Owner.bulkSelectionModePublication.IsCurrent(Owner, Stamp) &&
            Interlocked.Read(ref Owner.bulkSelectionIntentRevision) == ExpectedRevision && source();

        internal bool AdvanceOriginalRevision()
        {
            if (!IsCurrent()) return false;
            var expected = unchecked(ExpectedRevision + 1);
            var actual = Interlocked.Increment(ref Owner.bulkSelectionIntentRevision);
            if (actual != expected) return false;
            ExpectedRevision = actual;
            return IsCurrent();
        }
    }

    internal sealed class BulkSelectionTarget(MessageRowViewModel row)
    {
        internal MessageRowViewModel Row { get; } = row;
        private readonly MailMessageSummary summary = row.Summary;
        private readonly long summaryRevision = row.SummaryRevision;
        internal bool IsCurrent() => ReferenceEquals(Row.Summary, summary) &&
            Row.SummaryRevision == summaryRevision;
    }

    internal sealed class BulkSelectionRowInput
    {
        internal BulkSelectionCommandInput Original { get; }
        private readonly BulkSelectionTarget target;
        private readonly Func<MessageRowViewModel, BulkSelectionRowInput?> receiver;
        private readonly Action<BulkSelectionRowInput> changed;
        internal BulkSelectionRowInput(
            BulkSelectionCommandInput original, BulkSelectionTarget target,
            Func<MessageRowViewModel, BulkSelectionRowInput?> receiver,
            Action<BulkSelectionRowInput> changed)
        {
            Original = original;
            this.target = target;
            this.receiver = receiver;
            this.changed = changed;
        }
        internal MainWindowViewModel Owner => Original.Owner;
        internal MessageRowViewModel Row => target.Row;
        internal bool IsCurrent() => Original.IsCurrent() && target.IsCurrent() &&
            ReferenceEquals(Row.BulkSelectionInputReceiver, receiver) &&
            ReferenceEquals(Row.BulkSelectionChanged, changed);
    }

    public bool IsBulkSelectionModeEnabled
    {
        get => bulkSelectionModePublication.Read().Value.Value;
        set
        {
            if (IsBulkSelectionModeEnabled == value) return;
            // Revoke the old cohort before caller-side capture can fail.
            if (!bulkSelectionModePublication.TryBegin(this, out var stamp)) return;
            var input = CaptureBulkSelectionCommand(stamp!,
                Interlocked.Read(ref bulkSelectionIntentRevision), captureTargets: false);
            if (input.IsCurrent()) _ = TrySetBulkSelectionModeOwned(value, input);
        }
    }

    private BulkSelectionCommandInput CaptureBulkSelectionCommand(
        object stamp, long revision, bool captureTargets)
    {
        var actor = statusPresentationActor;
        var accountsRevision = historicalAccountNodes.Revision;
        var source = CaptureMailProjectionContinuation(() =>
            !disposed && !Volatile.Read(ref backgroundOwnedWorkClosed) &&
            historicalAccountNodes.Revision == accountsRevision &&
            ReferenceEquals(statusPresentationActor, actor) &&
            (actor is null || actor.IsCurrentActor));
        var targets = captureTargets
            ? Messages.Select(static row => new BulkSelectionTarget(row)).ToArray()
            : Array.Empty<BulkSelectionTarget>();
        return new(this, stamp, revision, source, targets);
    }

    private BulkSelectionCommandInput? BeginBulkSelectionCommand(long entryRevision)
    {
        if (!bulkSelectionModePublication.TryBegin(this, out var stamp)) return null;
        var input = CaptureBulkSelectionCommand(stamp!, entryRevision, captureTargets: true);
        return input.IsCurrent() ? input : null;
    }

    private BulkSelectionRowInput? ReceiveBulkSelectionRowInput(MessageRowViewModel row)
    {
        // A genuine direct checkbox never borrows the page-staging suppression.
        if (!bulkSelectionModePublication.TryBegin(this, out var stamp)) return null;
        var input = CaptureBulkSelectionCommand(stamp!,
            Interlocked.Read(ref bulkSelectionIntentRevision), captureTargets: false);
        if (!input.IsCurrent() || !Messages.Contains(row)) return null;
        return PrepareOwnedBulkSelectionRowInput(input, new BulkSelectionTarget(row));
    }

    private static BulkSelectionRowInput? PrepareOwnedBulkSelectionRowInput(
        BulkSelectionCommandInput original, BulkSelectionTarget target)
    {
        if (!original.IsCurrent() || !target.IsCurrent() ||
            target.Row.BulkSelectionInputReceiver is not { } receiver ||
            target.Row.BulkSelectionChanged is not { } changed) return null;
        return new BulkSelectionRowInput(original, target, receiver, changed);
    }

    private ObservablePublicationResult TrySetBulkSelectionModeOwned(
        bool value, BulkSelectionCommandInput original)
    {
        if (!original.IsCurrent()) return ObservablePublicationResult.Refused;
        if (IsBulkSelectionModeEnabled == value) return ObservablePublicationResult.Unchanged;
        return bulkSelectionModePublication.TryPublish(this, original.Stamp,
            _ => MailSelectionFlag.For(value), [nameof(IsBulkSelectionModeEnabled)],
            original.IsCurrent, static (before, after) => before.Value == after.Value,
            OnPropertyChanging, _ =>
            {
                if (!original.AdvanceOriginalRevision()) return;
                NotifyBulkSelectionStateChanged(original.IsCurrent);
                if (!original.IsCurrent()) return;
                MacNativeAccessibilityBridge.TryRefreshForCurrentViewModel("Bulk selection mode changed");
                if (original.IsCurrent()) OnPropertyChanged(nameof(IsBulkSelectionModeEnabled));
            });
    }

    private static bool SelectionPublicationReturned(ObservablePublicationResult result) =>
        result is ObservablePublicationResult.Committed or ObservablePublicationResult.Unchanged;

    [RelayCommand]
    private void ToggleBulkSelectionMode()
    {
        // Keep this original allocation-free entry before any fallible admission.
        var entryRevision = Interlocked.Increment(ref bulkSelectionIntentRevision);
        var original = BeginBulkSelectionCommand(entryRevision);
        if (original is null || !HasRealAccounts || original.Targets.Length == 0) return;
        if (IsBulkSelectionModeEnabled || HasBulkSelection || bulkSelectionScopeReviewRequired)
        {
            if (!original.IsCurrent()) return;
            bulkSelectionScopeReviewRequired = false;
            bulkSelectionScopeReviewWasPolicyChange = false;
            if (!SelectionPublicationReturned(TrySetBulkSelectionModeOwned(false, original)) ||
                !original.IsCurrent()) return;
            // This is Toggle's original nested Clear entry, not a new input.
            if (!original.AdvanceOriginalRevision() || !ClearSelectionOwned(original)) return;
            _ = SetStatusText("Message selection closed", _ => original.IsCurrent());
            return;
        }
        if (!SelectionPublicationReturned(TrySetBulkSelectionModeOwned(true, original)) ||
            !original.IsCurrent()) return;
        bulkSelectionScopeReviewRequired = false;
        bulkSelectionScopeReviewWasPolicyChange = false;
        _ = SetStatusText("Select messages for bulk actions", _ => original.IsCurrent());
    }

    [RelayCommand]
    private void SelectAllVisible()
    {
        var entryRevision = Interlocked.Increment(ref bulkSelectionIntentRevision);
        var original = BeginBulkSelectionCommand(entryRevision);
        if (original is null || original.Targets.Length == 0) return;
        if (!SelectionPublicationReturned(TrySetBulkSelectionModeOwned(true, original)) ||
            !original.IsCurrent()) return;
        bulkSelectionScopeReviewRequired = false;
        bulkSelectionScopeReviewWasPolicyChange = false;
        foreach (var target in original.Targets)
        {
            var input = PrepareOwnedBulkSelectionRowInput(original, target);
            if (input is null ||
                !SelectionPublicationReturned(target.Row.TrySetBulkSelectionOwned(true, input)) ||
                !input.IsCurrent()) return;
        }
        _ = RefreshSelectionStateCore(original.IsCurrent, original);
    }

    [RelayCommand]
    private void ClearSelection()
    {
        var entryRevision = Interlocked.Increment(ref bulkSelectionIntentRevision);
        var original = BeginBulkSelectionCommand(entryRevision);
        if (original is null) return;
        bulkSelectionScopeReviewRequired = false;
        bulkSelectionScopeReviewWasPolicyChange = false;
        if (!SelectionPublicationReturned(TrySetBulkSelectionModeOwned(false, original)) ||
            !original.IsCurrent()) return;
        if (!original.AdvanceOriginalRevision()) return;
        _ = ClearSelectionOwned(original);
    }

    private bool ClearSelectionOwned(BulkSelectionCommandInput original)
    {
        if (!original.IsCurrent()) return false;
        bulkSelectionScopeReviewRequired = false;
        bulkSelectionScopeReviewWasPolicyChange = false;
        foreach (var target in original.Targets)
        {
            var input = PrepareOwnedBulkSelectionRowInput(original, target);
            if (input is null ||
                !SelectionPublicationReturned(target.Row.TrySetBulkSelectionOwned(false, input)) ||
                !input.IsCurrent()) return false;
        }
        return RefreshSelectionStateCore(original.IsCurrent, original);
    }

    private void OnBulkSelectionRowChanged(BulkSelectionRowInput originalInput)
    {
        if (!ReferenceEquals(originalInput.Owner, this) || !originalInput.IsCurrent()) return;
        _ = RefreshSelectionState(originalInput.IsCurrent, originalInput);
    }

    private void RefreshSelectionState() => _ = RefreshSelectionState(null);

    private bool RefreshSelectionState(Func<bool>? continuation) =>
        RefreshSelectionState(continuation, null);

    private bool RefreshSelectionState(
        Func<bool>? continuation, BulkSelectionRowInput? originalInput) =>
        RefreshSelectionStateCore(continuation, originalInput?.Original);

    private bool RefreshSelectionStateCore(
        Func<bool>? continuation, BulkSelectionCommandInput? original)
    {
        // Only explicit owned page rehydration uses the legacy untyped slot.
        // Changed direct input retains its typed receipt even inside staging.
        if (original is null && bulkSelectionStagedRowChange) return false;
        var ownsProjection = CaptureMailProjectionContinuation(continuation ?? (() => true));
        if (!ownsProjection()) return false;
        long intent;
        var projection = Interlocked.Increment(ref bulkSelectionProjectionRevision);
        if (original is not null)
        {
            if (!original.AdvanceOriginalRevision()) return false;
            intent = original.ExpectedRevision;
        }
        else intent = Interlocked.Read(ref bulkSelectionIntentRevision);
        bool OwnsSelection() => intent == Interlocked.Read(ref bulkSelectionIntentRevision) &&
            projection == Interlocked.Read(ref bulkSelectionProjectionRevision) &&
            (original is null || original.IsCurrent()) && ownsProjection();
        var priorConfirmation = destructiveConfirmationIntentVersion;
        if (!OwnsSelection()) return false;
        ClearPendingDeleteConfirmation();
        var clearedConfirmation = unchecked(priorConfirmation + 1);
        bool Current() => OwnsSelection() &&
            destructiveConfirmationIntentVersion == clearedConfirmation;
        if (!Current()) return false;
        var selectedRows = Messages.Where(message => message.IsSelected).ToArray();
        if (!MutateMailRefreshCollection(BulkSelection, BulkSelection.Clear, Current)) return false;
        foreach (var message in selectedRows)
            if (!MutateMailRefreshCollection(BulkSelection, () => BulkSelection.Add(message), Current))
                return false;
        NotifyBulkSelectionStateChanged(Current);
        return Current();
    }

    private void NotifyBulkSelectionStateChanged() => NotifyBulkSelectionStateChanged(null);

    private void NotifyBulkSelectionStateChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SelectedCount));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SelectionLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasBulkSelection));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsBulkSelectionModeToggleVisible));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMessageRowBulkSelectionVisible));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMessageListSelectionControlsVisible));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(BulkSelectionModeToggleLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(BulkSelectionModeAccessibilityName));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(BulkSelectionModeHelpText));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(BulkSelectionModeStatusText));
    }

}
