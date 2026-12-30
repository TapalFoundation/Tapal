using CommunityToolkit.Mvvm.Input;
using System.Globalization;
using Tapal.Core.Attachments;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private int attachmentMemoryTypeIndex;
    private string attachmentMemorySenderText = string.Empty;
    private string attachmentMemoryFromDateText = string.Empty;
    private string attachmentMemoryThroughDateText = string.Empty;
    private string attachmentMemoryMinimumKiBText = string.Empty;
    private string attachmentMemoryMaximumKiBText = string.Empty;
    private bool isAttachmentContentSearchConsented;
    private string attachmentContentSearchDisclosure =
        "Local attachment content search is off until explicit opt-in consent is granted.";

    public bool IsAttachmentContentSearchConsented
    {
        get => isAttachmentContentSearchConsented;
        set
        {
            if (isAttachmentContentSearchConsented == value)
                return;
            isAttachmentContentSearchConsented = value;
            attachmentContentSearchDisclosure = value
                ? "Local attachment content search enabled for safely decoded text/markdown/csv/json/html payloads (4 MiB limit; encrypted payloads remain opaque)."
                : "Local attachment content search is off until explicit opt-in consent is granted.";
            OnPropertyChanged();
            OnPropertyChanged(nameof(AttachmentContentSearchDisclosure));
        }
    }

    public string AttachmentContentSearchDisclosure => attachmentContentSearchDisclosure;

    internal LocalAttachmentSearchResult EvaluateConsentedLocalAttachmentSearch(
        string query,
        IReadOnlyList<LocalAttachmentSearchCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var result = LocalAttachmentContentSearchGuard.Search(
            new LocalAttachmentContentSearchRequest(query, isAttachmentContentSearchConsented, candidates));
        attachmentContentSearchDisclosure = result.OverallDisposition switch
        {
            LocalAttachmentSearchDisposition.ConsentRequired =>
                "Attachment content search requires explicit local-indexing consent.",
            LocalAttachmentSearchDisposition.RefusedEncryptedOrOpaque =>
                "Encrypted or cryptographic attachments were kept opaque and excluded from indexing.",
            LocalAttachmentSearchDisposition.OversizedUnsupported =>
                $"Attachments exceeding {LocalAttachmentContentSearchGuard.MaximumInspectableBytes / (1024 * 1024)} MiB were skipped.",
            _ => $"Scanned {candidates.Count} attachment(s): {result.MatchedCount} matched, {result.UnsupportedOrHeldCount} held/unsupported."
        };
        OnPropertyChanged(nameof(AttachmentContentSearchDisclosure));
        return result;
    }

    internal void RevokeAttachmentContentSearchConsent()
    {
        IsAttachmentContentSearchConsented = false;
    }

    // Product MIME choices, not a filename/content decoder. Unknown/generic MIME
    // stays visible under All types and is never guessed from an extension.
    private static readonly (string Key, string? Prefix, string? Exact)[] FilesTypeChoices =
    [
        ("all", null, null), ("pdf", null, "application/pdf"),
        ("images", "image/", null), ("text", "text/", null),
        ("audio", "audio/", null), ("video", "video/", null)
    ];
    public int AttachmentMemoryQueryMaximumLength => AttachmentMemoryQuery.MaximumQueryCharacters;
    public int AttachmentMemorySenderMaximumLength => AttachmentMemoryQuery.MaximumSenderCharacters;
    public IReadOnlyList<string> AttachmentMemoryTypes => FilesTypeChoices
        .Select(choice => shellLocalization["files.filter.type." + choice.Key].Text).ToArray();
    public string AttachmentMemoryRemoveFilterHelp => shellLocalization["files.filter.remove-help"].Text;

    public int AttachmentMemoryTypeIndex
    {
        get => attachmentMemoryTypeIndex;
        set => SetFilesSurfaceProperty(ref attachmentMemoryTypeIndex, value,
            FilesSurfaceProperty.AttachmentMemoryTypeIndex, nameof(AttachmentMemoryTypeIndex),
            _ => InvalidateAttachmentMemoryQuery());
    }
    public string AttachmentMemorySenderText
    {
        get => attachmentMemorySenderText;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            SetFilesSurfaceProperty(ref attachmentMemorySenderText, value,
                FilesSurfaceProperty.AttachmentMemorySenderText, nameof(AttachmentMemorySenderText),
                _ => InvalidateAttachmentMemoryQuery());
        }
    }
    public string AttachmentMemoryFromDateText
    {
        get => attachmentMemoryFromDateText;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            SetFilesSurfaceProperty(ref attachmentMemoryFromDateText, value,
                FilesSurfaceProperty.AttachmentMemoryFromDateText, nameof(AttachmentMemoryFromDateText),
                _ => InvalidateAttachmentMemoryQuery());
        }
    }
    public string AttachmentMemoryThroughDateText
    {
        get => attachmentMemoryThroughDateText;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            SetFilesSurfaceProperty(ref attachmentMemoryThroughDateText, value,
                FilesSurfaceProperty.AttachmentMemoryThroughDateText, nameof(AttachmentMemoryThroughDateText),
                _ => InvalidateAttachmentMemoryQuery());
        }
    }
    public string AttachmentMemoryMinimumKiBText
    {
        get => attachmentMemoryMinimumKiBText;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            SetFilesSurfaceProperty(ref attachmentMemoryMinimumKiBText, value,
                FilesSurfaceProperty.AttachmentMemoryMinimumKiBText, nameof(AttachmentMemoryMinimumKiBText),
                _ => InvalidateAttachmentMemoryQuery());
        }
    }
    public string AttachmentMemoryMaximumKiBText
    {
        get => attachmentMemoryMaximumKiBText;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            SetFilesSurfaceProperty(ref attachmentMemoryMaximumKiBText, value,
                FilesSurfaceProperty.AttachmentMemoryMaximumKiBText, nameof(AttachmentMemoryMaximumKiBText),
                _ => InvalidateAttachmentMemoryQuery());
        }
    }

    private sealed record FilesFilterInput(int TypeIndex, string Sender, string FromDate,
        string ThroughDate, string MinimumKiB, string MaximumKiB);
    private sealed record FilesFilterCapture(FilesFilterInput Input, TimeZoneInfo? DateContext,
        string? Prefix, string? ExactType, string? Sender,
        DateTimeOffset? StartsAt, DateTimeOffset? EndsAt,
        long? MinimumSize, long? MaximumSize);
    private FilesFilterInput CaptureFilesFilterInput() => new(
        AttachmentMemoryTypeIndex, AttachmentMemorySenderText, AttachmentMemoryFromDateText,
        AttachmentMemoryThroughDateText, AttachmentMemoryMinimumKiBText, AttachmentMemoryMaximumKiBText);
    private bool OwnsFilesFilterCapture(FilesFilterCapture? capture) => capture is not null &&
        capture.Input == CaptureFilesFilterInput() &&
        (capture.DateContext is null || ReferenceEquals(capture.DateContext, TimeZoneInfo.Local));

    private bool TryCaptureFilesFilters(out FilesFilterCapture? capture, out string error)
    {
        capture = null;
        error = shellLocalization["files.filter.invalid"].Text;
        var input = CaptureFilesFilterInput();
        if (input.TypeIndex < 0 || input.TypeIndex >= FilesTypeChoices.Length ||
            input.Sender.Length > AttachmentMemoryQuery.MaximumSenderCharacters ||
            input.FromDate.Length > 10 || input.ThroughDate.Length > 10 ||
            input.MinimumKiB.Length > 19 || input.MaximumKiB.Length > 19)
            return false;
        if (!TryParseFilesKiB(input.MinimumKiB, out var minimum) ||
            !TryParseFilesKiB(input.MaximumKiB, out var maximum) ||
            minimum is { } min && maximum is { } max && min > max)
            return false;
        TimeZoneInfo? zone = input.FromDate.Length != 0 || input.ThroughDate.Length != 0
            ? TimeZoneInfo.Local : null;
        if (!TryResolveFilesDateBoundary(input.FromDate, false, zone, out var startsAt) ||
            !TryResolveFilesDateBoundary(input.ThroughDate, true, zone, out var endsAt) ||
            startsAt is { } start && endsAt is { } end && start >= end)
            return false;
        var type = FilesTypeChoices[input.TypeIndex];
        var sender = input.Sender.Trim();
        capture = new(input, zone, type.Prefix, type.Exact,
            sender.Length == 0 ? null : sender, startsAt, endsAt, minimum, maximum);
        return OwnsFilesFilterCapture(capture);
    }

    private static bool TryParseFilesKiB(string raw, out long? bytes)
    {
        bytes = null;
        if (raw.Length == 0) return true;
        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var kib) ||
            kib < 0 || kib > long.MaxValue / 1024) return false;
        bytes = kib * 1024;
        return true;
    }

    private static bool TryResolveFilesDateBoundary(string raw, bool exclusiveNextDay,
        TimeZoneInfo? zone, out DateTimeOffset? instant)
    {
        instant = null;
        if (raw.Length == 0) return true;
        if (zone is null || !DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) ||
            !string.Equals(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), raw, StringComparison.Ordinal))
            return false;
        if (exclusiveNextDay)
        {
            if (date == DateOnly.MaxValue) return false;
            date = date.AddDays(1);
        }
        var resolved = CalendarTemporalResolver.ResolveValue(
            new CalendarTemporalValue(CalendarTemporalKind.Date,
                date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified)),
            Array.Empty<CalendarTimeZoneDefinition>(), zone, CancellationToken.None);
        if (!resolved.IsResolved) return false;
        instant = resolved.Instant;
        return true;
    }

    public IReadOnlyList<SearchFilterChipViewModel> ActiveAttachmentMemoryFilterChips
    {
        get
        {
            var input = CaptureFilesFilterInput();
            var generation = attachmentMemoryQueryGeneration.ToString(CultureInfo.InvariantCulture);
            var chips = new List<SearchFilterChipViewModel>();
            void Add(string key, string value)
            {
                if (value.Length != 0) chips.Add(new(generation + ":" + key,
                    shellLocalization["files.filter." + key].Text, value));
            }
            if (input.TypeIndex != 0) Add("type", input.TypeIndex >= 0 && input.TypeIndex < FilesTypeChoices.Length
                ? AttachmentMemoryTypes[input.TypeIndex] : input.TypeIndex.ToString(CultureInfo.InvariantCulture));
            Add("sender", input.Sender);
            Add("from", input.FromDate); Add("through", input.ThroughDate);
            Add("minimum", input.MinimumKiB); Add("maximum", input.MaximumKiB);
            if (IsAttachmentMemoryCurrentAccountOnly)
                Add("account", SelectedAccount?.Name ?? shellLocalization["files.filter.account"].Text);
            return chips;
        }
    }

    [RelayCommand]
    private async Task RemoveAttachmentMemoryFilterAsync(string? key)
    {
        if (Volatile.Read(ref disposed) || filesPageAdmissionClosed ||
            statusPresentationActor is not { IsCurrentActor: true } ||
            !IsFilesInspector || !IsCompanionInspectorOpen || !IsMailWorkspaceVisible)
            return;
        var separator = key?.IndexOf(':') ?? -1;
        if (separator <= 0 || !long.TryParse(key![..separator], NumberStyles.None,
                CultureInfo.InvariantCulture, out var capturedGeneration) ||
            capturedGeneration != attachmentMemoryQueryGeneration) return;
        var field = key![(separator + 1)..];
        if (!ActiveAttachmentMemoryFilterChips.Any(chip => string.Equals(chip.Key, key, StringComparison.Ordinal)))
            return;
        if (field == "account")
        {
            await RemoveFilesAccountFilterOwnedAsync(capturedGeneration);
            return;
        }
        var input = CaptureFilesFilterInput();
        var expected = field switch
        {
            "type" => input with { TypeIndex = 0 }, "sender" => input with { Sender = string.Empty },
            "from" => input with { FromDate = string.Empty }, "through" => input with { ThroughDate = string.Empty },
            "minimum" => input with { MinimumKiB = string.Empty }, "maximum" => input with { MaximumKiB = string.Empty },
            _ => null
        };
        if (expected is null) return;
        var property = field switch
        {
            "type" => FilesSurfaceProperty.AttachmentMemoryTypeIndex,
            "sender" => FilesSurfaceProperty.AttachmentMemorySenderText,
            "from" => FilesSurfaceProperty.AttachmentMemoryFromDateText,
            "through" => FilesSurfaceProperty.AttachmentMemoryThroughDateText,
            "minimum" => FilesSurfaceProperty.AttachmentMemoryMinimumKiBText,
            _ => FilesSurfaceProperty.AttachmentMemoryMaximumKiBText
        };
        var propertyIntent = filesSurfacePropertyIntents[(int)property];
        var route = Volatile.Read(ref filesPageRouteRevision);
        var flight = CaptureSelectedAccountFlight();
        var accountOnly = IsAttachmentMemoryCurrentAccountOnly;
        bool Owns() => !Volatile.Read(ref disposed) && !filesPageAdmissionClosed &&
            statusPresentationActor is { IsCurrentActor: true } &&
            capturedGeneration + 1 == attachmentMemoryQueryGeneration &&
            propertyIntent + 1 == filesSurfacePropertyIntents[(int)property] &&
            route == Volatile.Read(ref filesPageRouteRevision) && OwnsSelectedAccountFlight(flight) &&
            accountOnly == IsAttachmentMemoryCurrentAccountOnly && expected == CaptureFilesFilterInput() &&
            IsFilesInspector && IsCompanionInspectorOpen && IsMailWorkspaceVisible && IsContentWorkspaceVisible;
        switch (field)
        {
            case "type": AttachmentMemoryTypeIndex = 0; break;
            case "sender": AttachmentMemorySenderText = string.Empty; break;
            case "from": AttachmentMemoryFromDateText = string.Empty; break;
            case "through": AttachmentMemoryThroughDateText = string.Empty; break;
            case "minimum": AttachmentMemoryMinimumKiBText = string.Empty; break;
            case "maximum": AttachmentMemoryMaximumKiBText = string.Empty; break;
        }
        if (Owns()) _ = await StartFilesPageAsync(true, CancellationToken.None, flight, Owns);
    }

    private async Task RemoveFilesAccountFilterOwnedAsync(long capturedGeneration)
    {
        // Only this chip uses an owned Changed path. The normal public account
        // setter retains its original auto-refresh behavior.
        var input = CaptureFilesFilterInput();
        var flight = CaptureSelectedAccountFlight();
        var route = Volatile.Read(ref filesPageRouteRevision);
        var slot = (int)FilesSurfaceProperty.IsAttachmentMemoryCurrentAccountOnly;
        var intent = filesSurfacePropertyIntents[slot];
        var phase = 0; // before store, stored, own invalidation, settled
        bool Common() => !Volatile.Read(ref disposed) && !filesPageAdmissionClosed &&
            statusPresentationActor is { IsCurrentActor: true } &&
            route == Volatile.Read(ref filesPageRouteRevision) && OwnsSelectedAccountFlight(flight) &&
            input == CaptureFilesFilterInput() &&
            IsFilesInspector && IsCompanionInspectorOpen && IsMailWorkspaceVisible && IsContentWorkspaceVisible;
        bool SetterCurrent() => Common() &&
            filesSurfacePropertyIntents[slot] >= intent && filesSurfacePropertyIntents[slot] <= intent + 1 &&
            IsAttachmentMemoryCurrentAccountOnly == (phase == 0) &&
            (phase < 2 ? attachmentMemoryQueryGeneration == capturedGeneration :
             phase == 2 ? attachmentMemoryQueryGeneration == capturedGeneration ||
                          attachmentMemoryQueryGeneration == capturedGeneration + 1 :
                          attachmentMemoryQueryGeneration == capturedGeneration + 1);
        if (!SetterCurrent()) return;
        _ = SetFilesSurfaceProperty(ref isAttachmentMemoryCurrentAccountOnly, false,
            FilesSurfaceProperty.IsAttachmentMemoryCurrentAccountOnly,
            nameof(IsAttachmentMemoryCurrentAccountOnly), OnIsAttachmentMemoryCurrentAccountOnlyChanged,
            SetterCurrent, (_, current) =>
            {
                phase = 1;
                if (!current()) return;
                phase = 2;
                InvalidateAttachmentMemoryQuery(flight, current);
                phase = 3;
            });
        bool Owns() => phase == 3 && Common() && !IsAttachmentMemoryCurrentAccountOnly &&
            filesSurfacePropertyIntents[slot] == intent + 1 &&
            attachmentMemoryQueryGeneration == capturedGeneration + 1;
        if (Owns()) _ = await StartFilesPageAsync(true, CancellationToken.None, flight, Owns);
    }

    private void InvalidateAttachmentMemoryQuery() => InvalidateAttachmentMemoryQuery(null, null);

    private void InvalidateAttachmentMemoryQuery(SelectedAccountFlight? flight) =>
        InvalidateAttachmentMemoryQuery(flight, null);

    private void InvalidateAttachmentMemoryQuery(SelectedAccountFlight? flight, Func<bool>? continuation)
    {
        bool Owns() => MayContinueSelectedAccountFlight(flight) && continuation?.Invoke() != false;
        if (!Owns()) return;
        attachmentMemoryQueryGeneration++;
        attachmentMemoryPageGeneration++;
        var attempt = Interlocked.Increment(ref filesPageAttemptRevision);
        filesPageFlights?.RevokeCurrent();
        if (continuation is not null &&
            (!Owns() || attempt != Volatile.Read(ref filesPageAttemptRevision))) return;
        attachmentMemoryHasPublishedPage = false;
        companionLoadedAtUtc.Remove(CompanionRailKind.Files);
        HoldFilesPageBeforeRead(attempt, FilesPagePhase.RetryRequired,
            "Files query changed. Run Search files to refresh the results.",
            continuation is null ? null : Owns);
    }

    [RelayCommand]
    private Task SearchAttachmentMemoryAsync() => SearchAttachmentMemoryCoreAsync();

    private Task SearchAttachmentMemoryCoreAsync() =>
        SearchAttachmentMemoryAtIntakeAsync(CaptureFilesPageIntake());

    private async Task SearchAttachmentMemoryAtIntakeAsync(
        FilesPageIntake input, Func<bool>? continuation = null)
    {
        _ = await StartFilesPageAsync(true, CancellationToken.None, input.AccountFlight,
            continuation, invalidateQuery: true, originalInput: input);
    }

    private Task<bool> StartOwnedAttachmentMemorySearch(
        SelectedAccountFlight flight, Func<bool> continuation, Action<Task>? join,
        FilesPageIntake? originalInput = null, bool initialCompanionLoad = false,
        bool publishCompanionTask = true)
    {
        var input = originalInput ?? CaptureFilesPageIntake();
        var settlement = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? firstFailure = null;
        try
        {
            // Retain before actual query/loading callbacks. The old source
            // does not assign companionLoadTask after a nested successor wins.
            join?.Invoke(settlement.Task);
            if (!OwnsSelectedAccountFlight(flight) || !continuation() || !OwnsFilesPageIntake(input))
                settlement.TrySetResult(false);
            else
            {
                if (publishCompanionTask) companionLoadTask = settlement.Task;
                _ = CompleteOwnedAttachmentMemorySearchAsync(flight, continuation, settlement, input,
                    initialCompanionLoad);
            }
        }
        catch (Exception error)
        {
            firstFailure = error;
            try { settlement.TrySetResult(false); }
            catch (Exception cleanup) { firstFailure ??= cleanup; }
        }
        if (firstFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
        return settlement.Task;
    }

    private async Task CompleteOwnedAttachmentMemorySearchAsync(
        SelectedAccountFlight flight, Func<bool> continuation, TaskCompletionSource<bool> settlement,
        FilesPageIntake input, bool initialCompanionLoad)
    {
        Exception? firstFailure = null;
        var applied = false;
        try
        {
            bool Owns() => OwnsSelectedAccountFlight(flight) && continuation();
            if (Owns())
                applied = await StartFilesPageAsync(true, CancellationToken.None, flight, Owns,
                    invalidateQuery: true, initialCompanionLoad: initialCompanionLoad,
                    originalInput: input);
        }
        catch (Exception error) { firstFailure = error; }
        finally
        {
            // StartFilesPageAsync owns actual producer and actor settlement;
            // the existing Files close additionally joins cancellation retirement.
            if (firstFailure is null) settlement.TrySetResult(applied);
            else settlement.TrySetException(firstFailure);
        }
    }

    [RelayCommand]
    private async Task RefreshAttachmentMemoryAsync() => await SearchAttachmentMemoryAsync();

    [RelayCommand(CanExecute = nameof(CanLoadMoreAttachmentMemory))]
    private async Task LoadMoreAttachmentMemoryAsync()
    {
        if (!HasVerifiedFilesPagePresentation) return;
        _ = await StartFilesPageAsync(replace: false, CancellationToken.None);
    }

    [RelayCommand]
    private async Task ClearAttachmentMemorySearchAsync()
    {
        var input = CaptureFilesPageIntake();
        AttachmentMemorySearchText = string.Empty;
        var stored = AfterFilesSearchTextStore(input, string.Empty);
        if (stored is null || !OwnsFilesPageIntake(stored)) return;
        _ = await StartFilesPageAsync(true, CancellationToken.None, stored.AccountFlight,
            null, originalInput: stored);
    }

    private Task OpenAttachmentMemorySourceAsync(AttachmentMemoryItemViewModel attachment)
        => NavigateFilesSourceMailAsync(attachment);

    private Task UseAttachmentMemoryInComposerAsync(AttachmentMemoryItemViewModel attachment) =>
        UseVerifiedFilesAttachmentInComposerAsync(attachment);

    private void NotifyAttachmentMemoryChanged(SelectedAccountFlight? flight = null, Func<bool>? continuation = null)
    {
        bool Owns() => MayContinueSelectedAccountFlight(flight) && continuation?.Invoke() != false;
        if (!Owns()) return;
        OnPropertyChanged(nameof(IsFilesLoadingState));
        if (!Owns()) return;
        OnPropertyChanged(nameof(IsFilesErrorState));
        if (!Owns()) return;
        OnPropertyChanged(nameof(HasVisibleAttachmentMemoryItems));
        if (!Owns()) return;
        OnPropertyChanged(nameof(IsAttachmentMemoryEmptyState));
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanLoadMoreAttachmentMemory));
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanScopeAttachmentMemoryToCurrentAccount));
        if (!Owns()) return;
        OnPropertyChanged(nameof(AttachmentMemoryCompanionTitle));
        if (!Owns()) return;
        OnPropertyChanged(nameof(AttachmentMemoryCompanionSummary));
        if (!Owns()) return;
        OnPropertyChanged(nameof(FilesMissingDownloadRecoveryGuidance));
        if (!Owns()) return;
        OnPropertyChanged(nameof(FilesMetadataFilterFreshnessCaption));
        if (!Owns()) return;
        LoadMoreAttachmentMemoryCommand.NotifyCanExecuteChanged();
        if (!Owns()) return;
    }
}
