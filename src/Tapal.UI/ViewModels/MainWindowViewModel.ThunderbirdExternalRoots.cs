using System.Collections.ObjectModel;
using Tapal.Import.Thunderbird;

namespace Tapal.App.ViewModels;

public sealed class ThunderbirdExternalRootReviewItem(ThunderbirdRootDiscovery root)
{
    internal ThunderbirdRootDiscovery Root { get; } = root;
    public string PhysicalPath => Root.PhysicalPath!;
    public string SourceScope =>
        $"Configured server {string.Join(", ", Root.ServerKeys)} · " +
        (Root.StoreKind == ThunderbirdStoreKind.Berkeley ? "MBOX mail store" : "Thunderbird Maildir store");
}

public sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? thunderbirdRootReviewCts;
    private long thunderbirdRootReviewRevision;
    private long thunderbirdRootSelectionRevision;

    // One product review/invalidation invocation. Reentry retires an older
    // tail even when the selected source and cancellation object are unchanged.
    // Source writes still require the existing picker/run/source intent.
    private sealed class ThunderbirdRootReviewIntent(MainWindowViewModel owner, bool reserveReview = true)
    {
        private readonly MailImportSourceSelectionIntent source = new(owner);
        private readonly long revision = reserveReview
            ? Interlocked.Increment(ref owner.thunderbirdRootReviewRevision)
            : Interlocked.Read(ref owner.thunderbirdRootReviewRevision);
        private long selectionRevision = Interlocked.Read(ref owner.thunderbirdRootSelectionRevision);
        private bool tracksSelection = true;
        internal CancellationTokenSource? Operation { get; private set; } = owner.thunderbirdRootReviewCts;
        internal bool OwnsNotices => source.OwnsSourceGeneration &&
            revision == Interlocked.Read(ref owner.thunderbirdRootReviewRevision) &&
            (!tracksSelection || selectionRevision == Interlocked.Read(ref owner.thunderbirdRootSelectionRevision)) &&
            ReferenceEquals(owner.thunderbirdRootReviewCts, Operation);
        internal bool IsCurrent => source.IsCurrent && OwnsNotices;
        internal bool TryAdvanceSelection()
        {
            if (!IsCurrent) return false;
            var previous = selectionRevision;
            var next = unchecked(previous + 1);
            if (Interlocked.CompareExchange(ref owner.thunderbirdRootSelectionRevision, next, previous) != previous)
                return false;
            selectionRevision = next;
            return true;
        }
        internal bool TryAttach(CancellationTokenSource operation)
        {
            if (!IsCurrent) return false;
            owner.thunderbirdRootReviewCts = operation;
            Operation = operation;
            // A normal list selection during Add is not a new discovery run.
            tracksSelection = false;
            return true;
        }
    }
    private ThunderbirdMailboxDiscoveryResult? reviewedThunderbirdRoots;
    private long reviewedThunderbirdSourceGeneration = -1;
    private string? reviewedThunderbirdSourceInput;
    private ThunderbirdExternalRootSelection? approvedThunderbirdRoot;
    private bool isThunderbirdRootReviewRunning;
    private string thunderbirdRootReviewSummary =
        "Mailboxes configured outside the selected Thunderbird profile stay held. Review and confirm one exact folder if you want to include it.";
    private ThunderbirdExternalRootReviewItem? selectedThunderbirdExternalRoot;

    public ObservableCollection<ThunderbirdExternalRootReviewItem> ThunderbirdExternalRootReviewItems { get; } = [];
    public bool HasThunderbirdExternalRoots => ThunderbirdExternalRootReviewItems.Count > 0;
    public bool IsThunderbirdRootReviewRunning
    {
        get => isThunderbirdRootReviewRunning;
        private set
        {
            if (!SetProperty(ref isThunderbirdRootReviewRunning, value)) return;
            NotifyThunderbirdRootReviewAvailability();
        }
    }
    public string ThunderbirdRootReviewSummary
    {
        get => thunderbirdRootReviewSummary;
        private set => SetProperty(ref thunderbirdRootReviewSummary, value);
    }
    public ThunderbirdExternalRootReviewItem? SelectedThunderbirdExternalRoot
    {
        get => selectedThunderbirdExternalRoot;
        set
        {
            if (value is not null && !ThunderbirdExternalRootReviewItems.Any(item => ReferenceEquals(item, value)))
                return;
            if (ReferenceEquals(selectedThunderbirdExternalRoot, value)) return;
            _ = TrySetSelectedThunderbirdExternalRoot(value, new ThunderbirdRootReviewIntent(this, reserveReview: false));
        }
    }
    private bool TrySetSelectedThunderbirdExternalRoot(ThunderbirdExternalRootReviewItem? value,
        ThunderbirdRootReviewIntent intent)
    {
        bool CanStore() => intent.IsCurrent && (value is null ||
            ThunderbirdExternalRootReviewItems.Any(item => ReferenceEquals(item, value)));
        if (!CanStore()) return false;
        if (ReferenceEquals(selectedThunderbirdExternalRoot, value)) return true;
        if (!intent.TryAdvanceSelection()) return false;
        // A different choice revokes approval before the first callback, but
        // never writes its backing field over a newer reentrant choice.
        approvedThunderbirdRoot = null;
        OnPropertyChanging(nameof(SelectedThunderbirdExternalRoot));
        if (!CanStore()) return false;
        selectedThunderbirdExternalRoot = value;
        Exception? firstFailure = null;
        try { OnPropertyChanged(nameof(SelectedThunderbirdExternalRoot)); }
        catch (Exception error) { firstFailure = error; }
        if (intent.OwnsNotices)
        {
            try { OnPropertyChanged(nameof(CanConfirmThunderbirdExternalRoot)); }
            catch (Exception error) { firstFailure ??= error; }
        }
        if (firstFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
        return intent.IsCurrent;
    }

    private bool TrySetThunderbirdRootReviewSummary(string value, ThunderbirdRootReviewIntent intent)
    {
        if (!intent.IsCurrent) return false;
        if (string.Equals(thunderbirdRootReviewSummary, value, StringComparison.Ordinal)) return true;
        OnPropertyChanging(nameof(ThunderbirdRootReviewSummary));
        if (!intent.IsCurrent) return false;
        thunderbirdRootReviewSummary = value;
        if (intent.OwnsNotices) OnPropertyChanged(nameof(ThunderbirdRootReviewSummary));
        return intent.IsCurrent;
    }

    public bool CanReviewThunderbirdExternalRoots => !disposed && !IsThunderbirdRootReviewRunning &&
        !IsMailImportRunning && !IsMailImportRollbackRunning && !IsCalendarImportRunning;
    public bool CanStopThunderbirdRootReview => !disposed && IsThunderbirdRootReviewRunning &&
        thunderbirdRootReviewCts is { IsCancellationRequested: false };
    public bool CanConfirmThunderbirdExternalRoot => CanReviewThunderbirdExternalRoots &&
        reviewedThunderbirdRoots is not null && SelectedThunderbirdExternalRoot is not null &&
        reviewedThunderbirdSourceGeneration == Interlocked.Read(ref mailImportSourceGeneration) &&
        string.Equals(reviewedThunderbirdSourceInput, MailImportPath.Trim(), StringComparison.Ordinal);

    private void NotifyThunderbirdRootReviewAvailability() => NotifyThunderbirdRootReviewAvailability(null);

    private void NotifyThunderbirdRootReviewAvailability(Func<bool>? continuation,
        Innvt.Framework.Avalonia.Presentation.PresentationCleanup? completion = null)
    {
        Exception? firstFailure = null;
        string[] properties =
        [
            nameof(CanReviewThunderbirdExternalRoots),
            nameof(CanStopThunderbirdRootReview),
            nameof(CanConfirmThunderbirdExternalRoot)
        ];
        foreach (var property in properties)
        {
            if (completion is not null)
            {
                completion.Attempt(() =>
                {
                    if (continuation is null || continuation()) OnPropertyChanged(property);
                });
                continue;
            }
            if (continuation is not null && !continuation()) break;
            try { OnPropertyChanged(property); }
            catch (Exception error) { firstFailure ??= error; }
        }
        if (completion is null && firstFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
    }

    private ThunderbirdRootReviewIntent InvalidateThunderbirdExternalRootReview()
    {
        var intent = new ThunderbirdRootReviewIntent(this);
        Exception? firstFailure = null;
        try { intent.Operation?.Cancel(); }
        catch (Exception error) { firstFailure = error; }
        if (intent.IsCurrent)
        {
            // Pure stores belong to this original invocation. Every following
            // callback is bracketed before any further write or notification.
            reviewedThunderbirdRoots = null;
            reviewedThunderbirdSourceGeneration = -1;
            reviewedThunderbirdSourceInput = null;
            approvedThunderbirdRoot = null;
            try { _ = TrySetSelectedThunderbirdExternalRoot(null, intent); }
            catch (Exception error) { firstFailure ??= error; }
        }
        if (intent.IsCurrent)
        {
            try { ThunderbirdExternalRootReviewItems.Clear(); }
            catch (Exception error) { firstFailure ??= error; }
        }
        if (intent.OwnsNotices)
        {
            try { OnPropertyChanged(nameof(HasThunderbirdExternalRoots)); }
            catch (Exception error) { firstFailure ??= error; }
        }
        if (intent.OwnsNotices)
        {
            try { NotifyThunderbirdRootReviewAvailability(() => intent.OwnsNotices); }
            catch (Exception error) { firstFailure ??= error; }
        }
        if (intent.IsCurrent)
        {
            try { _ = TrySetThunderbirdRootReviewSummary(
                "Mailboxes configured outside the selected Thunderbird profile stay held. Review the current profile again before including one.", intent); }
            catch (Exception error) { firstFailure ??= error; }
        }
        if (firstFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
        return intent;
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private async Task ReviewThunderbirdExternalRootsAsync()
    {
        if (HoldPickedFileForDifferentImport("Thunderbird profile") || !CanReviewThunderbirdExternalRoots)
            return;
        var sourceInput = MailImportPath.Trim();
        var sourceGeneration = Interlocked.Read(ref mailImportSourceGeneration);
        var intent = InvalidateThunderbirdExternalRootReview();
        if (!intent.IsCurrent) return;
        using var operation = new CancellationTokenSource();
        if (!intent.TryAttach(operation)) return;
        IsThunderbirdRootReviewRunning = true;
        bool IsCurrent() => intent.IsCurrent &&
            sourceGeneration == Interlocked.Read(ref mailImportSourceGeneration) &&
            string.Equals(sourceInput, MailImportPath.Trim(), StringComparison.Ordinal);
        try
        {
            if (!IsCurrent()) return;
            _ = TrySetThunderbirdRootReviewSummary("Checking configured Thunderbird folders…", intent);
            if (!IsCurrent()) return;
            var resolvedProfile = await ResolveThunderbirdProfileImportPathAsync(sourceInput, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (!IsCurrent()) return;
            if (string.IsNullOrWhiteSpace(resolvedProfile) || !Directory.Exists(resolvedProfile))
            {
                _ = TrySetThunderbirdRootReviewSummary("Choose an exact Thunderbird profile folder before reviewing external mailboxes.", intent);
                return;
            }
            // ImportOptions normalizes a typed relative source before native
            // discovery; review must name the same absolute profile.
            var profile = Path.GetFullPath(resolvedProfile);
            var discovery = await Task.Run(() => ThunderbirdConfiguredMailboxDiscovery.DiscoverAsync(
                profile, ThunderbirdDiscoveryLimits.Default, operation.Token), operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (!IsCurrent()) return;
            reviewedThunderbirdRoots = discovery;
            reviewedThunderbirdSourceGeneration = sourceGeneration;
            reviewedThunderbirdSourceInput = sourceInput;
            foreach (var root in discovery.Roots.Where(root => root.IsExternal &&
                         root.State == ThunderbirdRootState.RequiresExternalApproval && root.PhysicalPath is not null))
            {
                if (!IsCurrent()) return;
                ThunderbirdExternalRootReviewItems.Add(new ThunderbirdExternalRootReviewItem(root));
                if (!IsCurrent()) return;
            }
            OnPropertyChanged(nameof(HasThunderbirdExternalRoots));
            if (!IsCurrent()) return;
            NotifyThunderbirdRootReviewAvailability(IsCurrent);
            if (!IsCurrent()) return;
            _ = TrySetThunderbirdRootReviewSummary(ThunderbirdExternalRootReviewItems.Count == 0
                ? "No selectable external mailbox folders were found. Other discovery holds, if any, remain in the import review."
                : $"Selected profile: {discovery.ProfileDirectory}. Choose one exact held folder below, then confirm it. All other external folders stay held. Review again if the profile configuration changes.", intent);
        }
        catch (OperationCanceledException cancelled) when (operation.IsCancellationRequested)
        {
            if (IsCurrent())
            {
                try
                {
                    var invalidation = InvalidateThunderbirdExternalRootReview();
                    if (invalidation.IsCurrent)
                        _ = TrySetThunderbirdRootReviewSummary(
                            "Thunderbird folder review stopped. Review again before confirming a folder.", invalidation);
                }
                catch { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cancelled).Throw(); }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (IsCurrent())
            {
                try
                {
                    var invalidation = InvalidateThunderbirdExternalRootReview();
                    if (invalidation.IsCurrent)
                    {
                        _ = TrySetThunderbirdRootReviewSummary(
                            "Thunderbird folder review could not finish. Choose the exact profile and check its local permissions before retrying.", invalidation);
                        if (invalidation.IsCurrent)
                            AddAudit("TAPAL", "Thunderbird external-folder review unavailable", "Private source and error details omitted");
                    }
                }
                catch { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw(); }
            }
        }
        finally
        {
            if (ReferenceEquals(thunderbirdRootReviewCts, operation))
            {
                thunderbirdRootReviewCts = null;
                IsThunderbirdRootReviewRunning = false;
            }
        }
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void StopThunderbirdRootReview()
    {
        if (!CanStopThunderbirdRootReview) return;
        var operation = thunderbirdRootReviewCts!;
        var revision = Interlocked.Read(ref thunderbirdRootReviewRevision);
        Exception? firstFailure = null;
        try { operation.Cancel(); }
        catch (Exception error) { firstFailure = error; }
        try { NotifyThunderbirdRootReviewAvailability(() => !disposed &&
            ReferenceEquals(thunderbirdRootReviewCts, operation) &&
            Interlocked.Read(ref thunderbirdRootReviewRevision) == revision); }
        catch (Exception error) { firstFailure ??= error; }
        if (firstFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void ConfirmThunderbirdExternalRoot()
    {
        if (!CanConfirmThunderbirdExternalRoot) return;
        var row = SelectedThunderbirdExternalRoot!;
        var roots = reviewedThunderbirdRoots!;
        var intent = new ThunderbirdRootReviewIntent(this);
        var selection = ThunderbirdExternalRootSelection.Select(roots, row.Root);
        if (!intent.IsCurrent || !ReferenceEquals(selectedThunderbirdExternalRoot, row) ||
            !ReferenceEquals(reviewedThunderbirdRoots, roots)) return;
        approvedThunderbirdRoot = selection;
        _ = TrySetThunderbirdRootReviewSummary(
            $"Confirmed for the next Thunderbird import only: {row.PhysicalPath}. Scope: {row.SourceScope}. Other external folders stay held.", intent);
        if (intent.IsCurrent && ReferenceEquals(approvedThunderbirdRoot, selection))
            AddAudit("User", "Thunderbird external folder confirmed", "One configured folder; private path omitted");
    }

    private ThunderbirdExternalRootSelection? TakeApprovedThunderbirdExternalRoot(
        string sourceInput, string resolvedProfile, long sourceGeneration)
    {
        var selection = approvedThunderbirdRoot;
        if (selection is null) return null;
        if (reviewedThunderbirdRoots is null ||
            reviewedThunderbirdSourceGeneration != sourceGeneration ||
            !string.Equals(reviewedThunderbirdSourceInput, sourceInput, StringComparison.Ordinal) ||
            !string.Equals(reviewedThunderbirdRoots.ProfileDirectory,
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolvedProfile)), StringComparison.Ordinal))
        {
            InvalidateThunderbirdExternalRootReview();
            throw new InvalidDataException("The selected Thunderbird profile changed. Review its external folders again before importing.");
        }
        // Consume the choice for this run. The importer independently
        // rediscovers the root and rejects changed configuration before writes.
        var intent = InvalidateThunderbirdExternalRootReview();
        if (!intent.IsCurrent || sourceGeneration != Interlocked.Read(ref mailImportSourceGeneration) ||
            !string.Equals(sourceInput, MailImportPath.Trim(), StringComparison.Ordinal))
            throw new InvalidDataException("The selected Thunderbird source changed during confirmation. Review its external folders again before importing.");
        _ = TrySetThunderbirdRootReviewSummary(
            "The confirmed folder choice was used for this import. Review the profile again before another import.", intent);
        if (!intent.IsCurrent)
            throw new InvalidDataException("The selected Thunderbird source changed during confirmation. Review its external folders again before importing.");
        return selection;
    }
}
