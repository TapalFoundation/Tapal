using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private enum FilesPagePhase
    {
        Idle,
        Loading,
        Publishing,
        Ready,
        CapacityHeld,
        ReentrantHeld,
        ActorHeld,
        RetryRequired,
        Canceled,
        Closed
    }

    // A Files page is a complete UI receipt, not just a completed database
    // read. The store cohort, route, account, rows and status belong together.
    private sealed record FilesPageSnapshot(
        long Attempt,
        FilesPagePhase Phase,
        string Detail,
        string Feedback,
        long Total,
        int RowCount,
        long RowRevision,
        long QueryGeneration,
        long PageGeneration,
        long RouteRevision,
        SelectedAccountFlight AccountFlight,
        string SearchText,
        bool CurrentAccountOnly,
        string? ScopedAccountId,
        AttachmentMemoryWindowReceipt? Window,
        bool ViewConfirmed)
    {
        internal FilesFilterCapture? Filters { get; init; }
        internal static FilesPageSnapshot Initial { get; } = new(
            0, FilesPagePhase.Idle, string.Empty,
            "Files are indexed locally. Preview and opening still follow Tapal's attachment safety policy.",
            0, 0, 0, 0, 0, 0, default, string.Empty, false, null, null, false);
    }

    private FilesPageSnapshot filesPageSnapshot = FilesPageSnapshot.Initial;
    private MailContentActorProducerCoordinator? filesPageFlights;
    private readonly object filesPageCloseGate = new();
    private TaskCompletionSource<bool>? filesPageCloseSettlement;
    private long filesPageAttemptRevision;
    private long filesVisibleGeneration;
    private int filesPageNotificationDepth;
    private bool filesPagePendingHeldReset;
    private Func<bool>? filesPagePendingHeldResetContinuation;
    private long filesPageHeldResetRevision;
    private bool filesPageActorUnavailable;
    private bool filesPageAdmissionClosed;
    private long filesFeedbackIntent;

    // A command's input belongs to its original intake, including equal edits.
    // This is a Files query witness; row effects and producer retirement keep
    // their existing owners.
    private readonly record struct FilesPageQueryIntents(
        long Search, long AccountOnly, long Type, long Sender,
        long FromDate, long ThroughDate, long Minimum, long Maximum);

    private FilesPageQueryIntents CaptureFilesPageQueryIntents() => new(
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.AttachmentMemorySearchText],
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.IsAttachmentMemoryCurrentAccountOnly],
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.AttachmentMemoryTypeIndex],
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.AttachmentMemorySenderText],
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.AttachmentMemoryFromDateText],
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.AttachmentMemoryThroughDateText],
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.AttachmentMemoryMinimumKiBText],
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.AttachmentMemoryMaximumKiBText]);

    private readonly record struct FilesPageRouteIntents(
        long Navigation, long Companion, long Onboarding, long ContentWorkspace);

    private FilesPageRouteIntents CaptureFilesPageRouteIntents() => new(
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem],
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem],
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.CurrentOnboardingState],
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.IsContentWorkspaceVisible]);

    private sealed record FilesPageIntake(
        long AttemptRevision, long QueryGeneration, long PageGeneration,
        long RouteRevision, FilesPageRouteIntents RouteIntents,
        object? HostObservation, long HostRevision,
        long RowRevision, FilesPageSnapshot Page,
        StatusPresentationActorBinding? Actor, SelectedAccountFlight AccountFlight,
        string SearchText, bool AccountOnly, string? AccountId, string? AccountIncarnation,
        FilesFilterInput Filters, FilesPageQueryIntents Intents);

    private FilesPageIntake CaptureFilesPageIntake()
    {
        var account = IsAttachmentMemoryCurrentAccountOnly &&
            SelectedAccount is { IsUnified: false } scoped ? scoped : null;
        return new(Volatile.Read(ref filesPageAttemptRevision), attachmentMemoryQueryGeneration,
            attachmentMemoryPageGeneration, Volatile.Read(ref filesPageRouteRevision),
            CaptureFilesPageRouteIntents(), filesHostPresentationObservation,
            Volatile.Read(ref filesHostPresentationRevision), attachmentMemoryItems.Revision, Volatile.Read(ref filesPageSnapshot),
            statusPresentationActor, CaptureSelectedAccountFlight(),
            AttachmentMemorySearchText, IsAttachmentMemoryCurrentAccountOnly,
            account?.Id, account?.AccountIncarnationId,
            CaptureFilesFilterInput(), CaptureFilesPageQueryIntents());
    }

    private bool OwnsFilesPageInput(FilesPageIntake input) =>
        !Volatile.Read(ref disposed) && !filesPageAdmissionClosed &&
        ReferenceEquals(input.Actor, statusPresentationActor) &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        input.RouteRevision == Volatile.Read(ref filesPageRouteRevision) &&
        input.RouteIntents == CaptureFilesPageRouteIntents() &&
        IsFilesHostPresentationAvailable &&
        ReferenceEquals(input.HostObservation, filesHostPresentationObservation) &&
        input.HostRevision == Volatile.Read(ref filesHostPresentationRevision) &&
        OwnsSelectedAccountFlight(input.AccountFlight) &&
        string.Equals(input.SearchText, AttachmentMemorySearchText, StringComparison.Ordinal) &&
        input.AccountOnly == IsAttachmentMemoryCurrentAccountOnly &&
        string.Equals(input.AccountId,
            IsAttachmentMemoryCurrentAccountOnly && SelectedAccount is { IsUnified: false } account
                ? account.Id : null, StringComparison.Ordinal) &&
        string.Equals(input.AccountIncarnation,
            IsAttachmentMemoryCurrentAccountOnly ? SelectedAccount?.AccountIncarnationId : null,
            StringComparison.Ordinal) &&
        input.Filters == CaptureFilesFilterInput() && input.Intents == CaptureFilesPageQueryIntents();

    private bool OwnsFilesPageIntake(FilesPageIntake input) =>
        OwnsFilesPageInput(input) &&
        input.AttemptRevision == Volatile.Read(ref filesPageAttemptRevision) &&
        input.QueryGeneration == attachmentMemoryQueryGeneration &&
        input.PageGeneration == attachmentMemoryPageGeneration &&
        input.RowRevision == attachmentMemoryItems.Revision &&
        ReferenceEquals(input.Page, Volatile.Read(ref filesPageSnapshot));

    private FilesPageIntake? AfterFilesSearchTextStore(FilesPageIntake input, string value) =>
        CaptureOriginalFilesInvalidation(input with
        {
            SearchText = value,
            AttemptRevision = checked(input.AttemptRevision + 1),
            QueryGeneration = checked(input.QueryGeneration + 1),
            PageGeneration = checked(input.PageGeneration + 1),
            Intents = input.Intents with { Search = checked(input.Intents.Search + 1) }
        });

    private FilesPageIntake? AfterFilesQueryInvalidation(FilesPageIntake input) =>
        CaptureOriginalFilesInvalidation(input with
        {
            AttemptRevision = checked(input.AttemptRevision + 1),
            QueryGeneration = checked(input.QueryGeneration + 1),
            PageGeneration = checked(input.PageGeneration + 1)
        });

    private FilesPageIntake? CaptureOriginalFilesInvalidation(FilesPageIntake expected)
    {
        if (!OwnsFilesPageInput(expected) ||
            expected.AttemptRevision != Volatile.Read(ref filesPageAttemptRevision) ||
            expected.QueryGeneration != attachmentMemoryQueryGeneration ||
            expected.PageGeneration != attachmentMemoryPageGeneration ||
            expected.RowRevision != attachmentMemoryItems.Revision) return null;
        var originalHold = Volatile.Read(ref filesPageSnapshot);
        return originalHold.Attempt == expected.AttemptRevision
            ? expected with { Page = originalHold } : null;
    }

    private sealed record FilesPageAttempt(
        long Id,
        bool Replace,
        int Offset,
        AttachmentMemoryQuery Query,
        AttachmentMemoryWindowReceipt? ExpectedWindow,
        long QueryGeneration,
        long PageGeneration,
        long RouteRevision,
        long RowRevision,
        SelectedAccountFlight AccountFlight,
        string SearchText,
        bool CurrentAccountOnly,
        string? ScopedAccountId,
        string? ScopedAccountIncarnation,
        FilesFilterCapture Filters,
        FilesPageIntake Intake,
        Func<bool>? Continuation = null);

    private bool OwnsFilesPageContext(FilesPageAttempt attempt) =>
        !Volatile.Read(ref disposed) && !filesPageAdmissionClosed &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        attempt.Id == Volatile.Read(ref filesPageAttemptRevision) &&
        attempt.RouteRevision == Volatile.Read(ref filesPageRouteRevision) &&
        attempt.QueryGeneration == attachmentMemoryQueryGeneration &&
        attempt.PageGeneration == attachmentMemoryPageGeneration &&
        OwnsSelectedAccountFlight(attempt.AccountFlight) &&
        OwnsFilesPageInput(attempt.Intake) &&
        attempt.Continuation?.Invoke() != false &&
        IsFilesInspector && IsCompanionInspectorOpen && IsMailWorkspaceVisible &&
        IsContentWorkspaceVisible &&
        string.Equals(attempt.SearchText, AttachmentMemorySearchText.Trim(),
            StringComparison.Ordinal) &&
        attempt.CurrentAccountOnly == IsAttachmentMemoryCurrentAccountOnly &&
        OwnsFilesFilterCapture(attempt.Filters) &&
        string.Equals(attempt.ScopedAccountId,
            IsAttachmentMemoryCurrentAccountOnly &&
                SelectedAccount is { IsUnified: false } account ? account.Id : null,
            StringComparison.Ordinal) &&
        (!attempt.CurrentAccountOnly ||
            string.Equals(attempt.ScopedAccountIncarnation,
                SelectedAccount?.AccountIncarnationId, StringComparison.Ordinal));

    private bool OwnsFilesPageAttempt(FilesPageAttempt attempt) =>
        OwnsFilesPageContext(attempt) &&
        attempt.RowRevision == attachmentMemoryItems.Revision;

    private bool TryStoreFilesPageSnapshot(
        long attempt, FilesPageSnapshot expected, FilesPageSnapshot next) =>
        attempt == Volatile.Read(ref filesPageAttemptRevision) &&
        ReferenceEquals(
            Interlocked.CompareExchange(ref filesPageSnapshot, next, expected),
            expected) &&
        attempt == Volatile.Read(ref filesPageAttemptRevision);

    private Task<bool> StartFilesPageAsync(bool replace, CancellationToken cancellationToken) =>
        StartFilesPageAsync(replace, cancellationToken, null, null);

    private Task<bool> StartFilesPageAsync(bool replace, CancellationToken cancellationToken,
        SelectedAccountFlight? accountFlight, Func<bool>? continuation,
        bool invalidateQuery = false, bool initialCompanionLoad = false,
        FilesPageIntake? originalInput = null)
    {
        var input = originalInput ?? CaptureFilesPageIntake();
        bool OwnsStart() => MayContinueSelectedAccountFlight(accountFlight) && continuation?.Invoke() != false;
        if (!OwnsStart() || !OwnsFilesPageIntake(input)) return Task.FromResult(false);
        Func<bool>? publicationContinuation = continuation is null ? null : OwnsStart;
        var appendAdmitted = replace || HasVerifiedFilesPagePresentation;
        // The attempt is reserved before any callback-capable loading or
        // collection notification. Nested commands hold without starting IO.
        var id = Interlocked.Increment(ref filesPageAttemptRevision);
        if (invalidateQuery) filesPageFlights?.RevokeCurrent();
        if (id != Volatile.Read(ref filesPageAttemptRevision) ||
            !OwnsFilesPageInput(input) || !OwnsStart()) return Task.FromResult(false);
        if (filesPageNotificationDepth != 0)
        {
            HoldFilesPageBeforeRead(id, FilesPagePhase.ReentrantHeld,
                "Files changed during notification. Retry the search explicitly.", publicationContinuation);
            return Task.FromResult(false);
        }
        if (filesPageActorUnavailable || filesPageFlights is null ||
            statusPresentationActor is { IsCurrentActor: false })
        {
            HoldFilesPageBeforeRead(id, FilesPagePhase.ActorHeld,
                "The Files view has no available presentation owner. Retry after it reconnects.", publicationContinuation);
            return Task.FromResult(false);
        }
        if (!appendAdmitted)
        {
            HoldFilesPageBeforeRead(id, FilesPagePhase.RetryRequired,
                "The Files page changed. Refresh from the first page.", publicationContinuation);
            return Task.FromResult(false);
        }
        var previous = input.Page;
        var selected = input.AccountFlight;
        var account = IsAttachmentMemoryCurrentAccountOnly &&
            SelectedAccount is { IsUnified: false } scoped ? scoped : null;
        if (IsAttachmentMemoryCurrentAccountOnly &&
            (account is null || string.IsNullOrWhiteSpace(account.AccountIncarnationId)))
        {
            HoldFilesPageBeforeRead(id, FilesPagePhase.RetryRequired,
                "Select a verified account before searching only its Files.", publicationContinuation);
            return Task.FromResult(false);
        }
        FilesFilterCapture? filters;
        if (replace)
        {
            if (!TryCaptureFilesFilters(out filters, out var filterError) ||
                AttachmentMemorySearchText.Length > AttachmentMemoryQuery.MaximumQueryCharacters)
            {
                HoldFilesPageBeforeRead(id, FilesPagePhase.RetryRequired,
                    filterError, publicationContinuation);
                return Task.FromResult(false);
            }
        }
        else
        {
            filters = previous.Filters;
            if (!OwnsFilesFilterCapture(filters))
            {
                HoldFilesPageBeforeRead(id, FilesPagePhase.RetryRequired,
                    "Files filters or their device time zone changed. Refresh from the first page.", publicationContinuation);
                return Task.FromResult(false);
            }
        }
        var queryText = input.SearchText.Trim();
        if (invalidateQuery)
        {
            // Invalidate without an announcement; the reserved exact request
            // owns the existing loading publication and cancellation below.
            attachmentMemoryQueryGeneration++;
            attachmentMemoryPageGeneration++;
            attachmentMemoryHasPublishedPage = false;
            companionLoadedAtUtc.Remove(CompanionRailKind.Files);
        }
        attachmentMemoryPageGeneration++;
        var attempt = new FilesPageAttempt(id, replace,
            replace ? 0 : previous.RowCount,
            new AttachmentMemoryQuery(queryText,
                account is null ? [] : [account.Id], filters!.Prefix)
            {
                ExactContentType = filters.ExactType, SenderContains = filters.Sender,
                DateAtOrAfterUtc = filters.StartsAt, DateBeforeUtc = filters.EndsAt,
                MinimumSizeBytes = filters.MinimumSize, MaximumSizeBytes = filters.MaximumSize,
                ScopedAccountIncarnationId = account?.AccountIncarnationId
            },
            replace ? null : previous.Window,
            attachmentMemoryQueryGeneration, attachmentMemoryPageGeneration,
            Volatile.Read(ref filesPageRouteRevision), attachmentMemoryItems.Revision,
            selected, queryText, IsAttachmentMemoryCurrentAccountOnly,
            account?.Id, account?.AccountIncarnationId, filters, input, publicationContinuation);
        var gate = new TaskCompletionSource<(bool Admitted, CancellationToken Cancellation)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var start = filesPageFlights.TryStartLatest(flight =>
            RunFilesPageProducerAsync(flight, attempt, gate.Task));
        if (start.Admission != FilesPageProducerAdmission.Accepted || start.Producer is null)
        {
            HoldFilesPageBeforeRead(id,
                start.Admission == FilesPageProducerAdmission.CapacityHeld
                    ? FilesPagePhase.CapacityHeld : FilesPagePhase.ActorHeld,
                start.Admission == FilesPageProducerAdmission.CapacityHeld
                    ? "Files requests are still settling. Retry explicitly."
                    : "The Files view closed before this search could start.", publicationContinuation);
            gate.TrySetResult((false, cancellationToken));
            return Task.FromResult(false);
        }
        if (publicationContinuation is not null || initialCompanionLoad)
            return CompleteOwnedFilesPageAdmissionAsync(start.Producer, attempt, gate,
                cancellationToken, initialCompanionLoad);
        try
        {
            PublishFilesPageLoading(attempt);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Files loading presentation held: {error.GetType().Name}");
            HoldFilesPageBeforeRead(attempt.Id, FilesPagePhase.RetryRequired,
                "Files loading could not be confirmed. Retry explicitly.");
        }
        finally
        {
            var loadingConfirmed = OwnsFilesPageAttempt(attempt) &&
                Volatile.Read(ref filesPageSnapshot) is
                    { Phase: FilesPagePhase.Loading } loading &&
                loading.Attempt == attempt.Id;
            try
            {
                if (!loadingConfirmed)
                    HoldFilesPageBeforeRead(attempt.Id, FilesPagePhase.RetryRequired,
                        "Files loading could not be confirmed. Retry explicitly.");
            }
            finally { gate.TrySetResult((loadingConfirmed, cancellationToken)); }
        }
        return AwaitProducerAsync(start.Producer, attempt);

        async Task<bool> AwaitProducerAsync(Task producer, FilesPageAttempt owned)
        {
            try { await producer; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Files producer outcome held: {error.GetType().Name}");
                HoldFilesPageBeforeRead(owned.Id, FilesPagePhase.RetryRequired,
                    "Files could not finish the local search. Retry explicitly.");
            }
            return Volatile.Read(ref filesPageSnapshot) is
                { Phase: FilesPagePhase.Ready, ViewConfirmed: true } current &&
                current.Attempt == owned.Id;
        }
    }

    private async Task<bool> CompleteOwnedFilesPageAdmissionAsync(
        Task producer, FilesPageAttempt attempt,
        TaskCompletionSource<(bool Admitted, CancellationToken Cancellation)> admission,
        CancellationToken cancellationToken, bool initialCompanionLoad)
    {
        Exception? firstFailure = null;
        Exception? escapingFailure = null;
        var loadingConfirmed = false;
        try
        {
            if (initialCompanionLoad && OwnsFilesPageAttempt(attempt))
                cancellationToken = BeginFilesCompanionLoad();
            if (OwnsFilesPageAttempt(attempt)) PublishFilesPageLoading(attempt);
        }
        catch (Exception error)
        {
            firstFailure ??= error;
            escapingFailure = error;
            if (error is not OutOfMemoryException) System.Diagnostics.Debug.WriteLine($"Files loading presentation held: {error.GetType().Name}");
        }
        finally
        {
            try
            {
                loadingConfirmed = firstFailure is null && OwnsFilesPageAttempt(attempt) &&
                    Volatile.Read(ref filesPageSnapshot) is { Phase: FilesPagePhase.Loading } loading &&
                    loading.Attempt == attempt.Id;
                if (!loadingConfirmed)
                    HoldFilesPageBeforeRead(attempt.Id, FilesPagePhase.RetryRequired,
                        "Files loading could not be confirmed. Retry explicitly.", attempt.Continuation);
            }
            catch (Exception error) { firstFailure ??= error; escapingFailure ??= error; }
            finally
            {
                try { admission.TrySetResult((loadingConfirmed, cancellationToken)); }
                catch (Exception error) { firstFailure ??= error; escapingFailure ??= error; }
            }
        }
        // Even a fatal loading/reset observer cannot settle the retained
        // source-account promise before the actual admitted Files body.
        try { await producer; }
        catch (Exception error)
        {
            firstFailure ??= error;
            escapingFailure ??= error;
            if (error is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Files producer outcome held: {error.GetType().Name}");
                try
                {
                    HoldFilesPageBeforeRead(attempt.Id, FilesPagePhase.RetryRequired,
                        "Files could not finish the local search. Retry explicitly.", attempt.Continuation);
                }
                catch (Exception cleanup) { firstFailure ??= cleanup; escapingFailure ??= cleanup; }
            }
        }
        if (escapingFailure is not null || firstFailure is OutOfMemoryException)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure ?? escapingFailure!).Throw();
        return Volatile.Read(ref filesPageSnapshot) is
            { Phase: FilesPagePhase.Ready, ViewConfirmed: true } current && current.Attempt == attempt.Id;
    }

    private CancellationToken BeginFilesCompanionLoad()
    {
        // Publish and capture the original replacement before cancelling the
        // prior owner. A callback may replace this field again; A still closes
        // only its captured predecessor and returns its already captured token.
        var next = new CancellationTokenSource();
        var token = next.Token;
        var previous = companionLoadCts;
        companionLoadCts = next;
        Exception? firstFailure = null;
        try { previous?.Cancel(); }
        catch (Exception error) { firstFailure = error; }
        try { previous?.Dispose(); }
        catch (Exception error) { firstFailure ??= error; }
        if (firstFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
        return token;
    }

    private async Task RunFilesPageProducerAsync(
        FilesPageProducerCoordinator.Flight flight, FilesPageAttempt attempt,
        Task<(bool Admitted, CancellationToken Cancellation)> admissionGate)
    {
        if (attempt.Continuation is not null)
        {
            await RunOwnedFilesPageProducerAsync(flight, attempt, admissionGate);
            return;
        }
        var admitted = await admissionGate;
        if (!admitted.Admitted || !flight.IsCurrent) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            admitted.Cancellation, flight.Token);
        AttachmentMemoryWindowPage page;
        try
        {
            if (attachmentMemoryService is not IAttachmentMemoryWindowService window)
                throw new NotSupportedException(
                    "The local Files store has no coherent source-window capability.");
            page = await window.SearchAttachmentWindowAsync(attempt.Query,
                new PageRequest(attempt.Offset, AttachmentMemoryPageSize),
                attempt.ExpectedWindow, linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            await HoldFilesPageAfterProducerAsync(attempt, FilesPagePhase.Canceled,
                "Files search stopped. Retry explicitly.", null, flight);
            return;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await HoldFilesPageAfterProducerAsync(attempt, FilesPagePhase.RetryRequired,
                "The local Files source changed or could not be verified. Refresh from the first page.",
                error, flight);
            return;
        }
        if (!flight.IsCurrent || linked.IsCancellationRequested) return;
        MailContentActorPublicationKind result;
        try
        {
            result = await filesPageFlights!.TryPublishAsync(flight, current =>
                CommitFilesPageOnActor(attempt, page, current));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Files actor publication held: {error.GetType().Name}");
            HoldFilesPageBeforeRead(attempt.Id, FilesPagePhase.ActorHeld,
                "Files were read, but their view could not be confirmed. Retry explicitly.");
            return;
        }
        if (result != MailContentActorPublicationKind.CommittedCurrent)
            await HoldFilesPageAfterProducerAsync(attempt, FilesPagePhase.ActorHeld,
                "Files were read, but their view could not be confirmed. Retry explicitly.",
                null, flight);
    }

    private async Task RunOwnedFilesPageProducerAsync(
        FilesPageProducerCoordinator.Flight flight, FilesPageAttempt attempt,
        Task<(bool Admitted, CancellationToken Cancellation)> admissionGate)
    {
        CancellationTokenSource? linked = null;
        Exception? firstFailure = null;
        Exception? escapingFailure = null;
        try
        {
            var admitted = await admissionGate;
            if (!admitted.Admitted || !flight.IsCurrent) return;
            linked = CancellationTokenSource.CreateLinkedTokenSource(admitted.Cancellation, flight.Token);
            AttachmentMemoryWindowPage page;
            Task<AttachmentMemoryWindowPage>? actualRead = null;
            var readAdmission = MailContentActorPublicationKind.AdmissionHeld;
            Exception? readAdmissionFailure = null;
            try
            {
                // Loading is an earlier presentation grant. Re-admit on the
                // actor at the actual query call so a later Refresh can revoke
                // A before this physical read starts.
                readAdmission = await filesPageFlights!.TryPublishAsync(flight, current =>
                {
                    if (!current() || !OwnsFilesPageAttempt(attempt)) return false;
                    if (attachmentMemoryService is not IAttachmentMemoryWindowService window)
                        throw new NotSupportedException("The local Files store has no coherent source-window capability.");
                    actualRead = window.SearchAttachmentWindowAsync(attempt.Query,
                        new PageRequest(attempt.Offset, AttachmentMemoryPageSize),
                        attempt.ExpectedWindow, linked.Token);
                    return current() && OwnsFilesPageAttempt(attempt);
                });
            }
            catch (Exception error)
            {
                firstFailure ??= error;
                readAdmissionFailure = error;
                escapingFailure ??= error;
            }
            if (actualRead is null)
            {
                if (readAdmissionFailure is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure!).Throw();
                await HoldFilesPageAfterProducerAsync(attempt, FilesPagePhase.ActorHeld,
                    "Files search was held before its local read could start. Retry explicitly.", null, flight);
                return;
            }
            try
            {
                // This exact actual task is awaited on every post-start exit,
                // including a fault/superseded read-admission receipt.
                page = await actualRead;
            }
            catch (OperationCanceledException error) when (linked.IsCancellationRequested)
            {
                firstFailure ??= error;
                await HoldFilesPageAfterProducerAsync(attempt, FilesPagePhase.Canceled,
                    "Files search stopped. Retry explicitly.", null, flight);
                return;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                firstFailure ??= error;
                await HoldFilesPageAfterProducerAsync(attempt, FilesPagePhase.RetryRequired,
                    "The local Files source changed or could not be verified. Refresh from the first page.", error, flight);
                return;
            }
            if (readAdmissionFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure!).Throw();
            if (readAdmission != MailContentActorPublicationKind.CommittedCurrent)
            {
                await HoldFilesPageAfterProducerAsync(attempt, FilesPagePhase.ActorHeld,
                    "Files were read, but their original search owner changed. Retry explicitly.", null, flight);
                return;
            }
            if (!flight.IsCurrent || linked.IsCancellationRequested) return;
            MailContentActorPublicationKind result;
            try
            {
                result = await filesPageFlights!.TryPublishAsync(flight, current =>
                    CommitFilesPageOnActor(attempt, page, current));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                firstFailure ??= error;
                await HoldFilesPageAfterProducerAsync(attempt, FilesPagePhase.ActorHeld,
                    "Files were read, but their view could not be confirmed. Retry explicitly.", error, flight);
                return;
            }
            if (result != MailContentActorPublicationKind.CommittedCurrent)
                await HoldFilesPageAfterProducerAsync(attempt, FilesPagePhase.ActorHeld,
                    "Files were read, but their view could not be confirmed. Retry explicitly.", null, flight);
        }
        catch (Exception error)
        {
            firstFailure ??= error;
            escapingFailure = error;
        }
        finally
        {
            try { linked?.Dispose(); }
            catch (Exception error) { firstFailure ??= error; escapingFailure ??= error; }
            if (escapingFailure is not null || firstFailure is OutOfMemoryException)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure ?? escapingFailure!).Throw();
        }
    }

    public string AttachmentMemoryFeedback
    {
        get => Volatile.Read(ref filesPageSnapshot).Feedback;
        set => _ = TrySetAttachmentMemoryFeedbackOwned(value, static () => true);
    }

    private bool TrySetAttachmentMemoryFeedbackOwned(
        string value, Func<bool> owns, long? expectedIntent = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(owns);
        if (statusPresentationActor is { IsCurrentActor: false })
            throw new StatusPresentationAffinityException();
        if (!owns()) return false;
        var intent = expectedIntent is { } expected
            ? unchecked(expected + 1)
            : Interlocked.Increment(ref filesFeedbackIntent);
        if (expectedIntent is { } captured &&
            Interlocked.CompareExchange(ref filesFeedbackIntent, intent, captured) != captured)
            return false;
        var attempt = Volatile.Read(ref filesPageAttemptRevision);
        var prior = Volatile.Read(ref filesPageSnapshot);
        bool Current() => owns() && intent == Volatile.Read(ref filesFeedbackIntent) &&
            attempt == Volatile.Read(ref filesPageAttemptRevision);
        if (!Current()) return false;
        if (string.Equals(prior.Feedback, value, StringComparison.Ordinal))
            return ReferenceEquals(Volatile.Read(ref filesPageSnapshot), prior);
        OnPropertyChanging(nameof(AttachmentMemoryFeedback));
        if (!Current() || !ReferenceEquals(Volatile.Read(ref filesPageSnapshot), prior) ||
            !TryStoreFilesPageSnapshot(attempt, prior, prior with { Feedback = value }))
            return false;
        OnPropertyChanged(nameof(AttachmentMemoryFeedback));
        return Current() && string.Equals(
            Volatile.Read(ref filesPageSnapshot).Feedback, value, StringComparison.Ordinal);
    }

    private bool HasVisibleFilesPagePresentation
    {
        get
        {
            var page = Volatile.Read(ref filesPageSnapshot);
            return (page.Phase is FilesPagePhase.Publishing or FilesPagePhase.Ready) &&
                !Volatile.Read(ref disposed) && !filesPageAdmissionClosed &&
                !filesSurfaceAdmissionFaulted && IsFilesHostPresentationAvailable &&
                page.Attempt == Volatile.Read(ref filesPageAttemptRevision) &&
                page.RowRevision == attachmentMemoryItems.Revision &&
                page.RowCount == attachmentMemoryItems.Count &&
                page.QueryGeneration == attachmentMemoryQueryGeneration &&
                page.PageGeneration == attachmentMemoryPageGeneration &&
                page.RouteRevision == Volatile.Read(ref filesPageRouteRevision) &&
                OwnsSelectedAccountFlight(page.AccountFlight) &&
                string.Equals(page.SearchText, AttachmentMemorySearchText.Trim(),
                    StringComparison.Ordinal) &&
                page.CurrentAccountOnly == IsAttachmentMemoryCurrentAccountOnly &&
                OwnsFilesFilterCapture(page.Filters) &&
                string.Equals(page.ScopedAccountId,
                    IsAttachmentMemoryCurrentAccountOnly &&
                        SelectedAccount is { IsUnified: false } account ? account.Id : null,
                    StringComparison.Ordinal);
        }
    }

    private bool HasVerifiedFilesPagePresentation =>
        HasVisibleFilesPagePresentation &&
        Volatile.Read(ref filesPageSnapshot) is
            { Phase: FilesPagePhase.Ready, ViewConfirmed: true } &&
        !filesSurfaceAdmissionFaulted && filesPageNotificationDepth == 0;

    private void InitializeFilesPageOwnership(
        StatusPresentationActorBinding? binding,
        StatusPresentationHeadlessActor? host)
    {
        if (binding is null || binding.IsHeadless &&
            (host is null || !ReferenceEquals(host.Binding, binding)))
        {
            filesPageActorUnavailable = true;
            return;
        }
        filesPageFlights = new MailContentActorProducerCoordinator(binding.IsHeadless
            ? ActorResultPublicationHandoff.ForHeadlessHost(host!)
            : ActorResultPublicationHandoff.ForCurrentLiveActor(binding));
        filesRowActionPublication = binding.IsHeadless
            ? ActorResultPublicationHandoff.ForHeadlessHost(host!)
            : ActorResultPublicationHandoff.ForCurrentLiveActor(binding);
    }

    private Task CloseFilesPageOwnership()
    {
        TaskCompletionSource<bool> settlement;
        lock (filesPageCloseGate)
        {
            if (filesPageCloseSettlement is not null)
                return filesPageCloseSettlement.Task;
            filesPageAdmissionClosed = true;
            filesArmedOpenTicket = null;
            filesArmedRecovery?.Ticket.Row.AttachmentActions
                .RetireRecoveryConfirmationWithoutNotifications();
            filesArmedRecovery = null;
            var closedAttempt = Interlocked.Increment(ref filesPageAttemptRevision);
            Interlocked.Increment(ref filesVisibleGeneration);
            for (var retry = 0; retry < 4; retry++)
            {
                if (closedAttempt != Volatile.Read(ref filesPageAttemptRevision)) break;
                var previous = Volatile.Read(ref filesPageSnapshot);
                if (previous.Phase != FilesPagePhase.Loading) break;
                if (TryStoreFilesPageSnapshot(closedAttempt, previous, previous with
                {
                    Attempt = closedAttempt,
                    Phase = FilesPagePhase.Closed,
                    Detail = string.Empty,
                    ViewConfirmed = false
                })) break;
            }
            settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            filesPageCloseSettlement = settlement;
        }
        // Close admission synchronously, then let the outer disposal owner
        // await actual reads, provider work and accepted actor publications.
        _ = CompleteFilesPageCloseAsync(settlement);
        return settlement.Task;
    }

    private async Task CompleteFilesPageCloseAsync(TaskCompletionSource<bool> settlement)
    {
        try
        {
            var page = filesPageFlights?.CloseAsync() ?? Task.CompletedTask;
            var rowTurns = filesRowActionPublication?.CloseAdmission() ?? Task.CompletedTask;
            var rowWork = filesRowActionWork.CloseAsync();
            try { await Task.WhenAll(page, rowTurns, rowWork).ConfigureAwait(false); }
            finally { filesRowActionPublicationSlot.Dispose(); }
            settlement.TrySetResult(true);
        }
        catch (Exception error)
        {
            settlement.TrySetException(error);
            _ = settlement.Task.Exception;
        }
    }

    private static readonly string[] FilesPagePropertyNames =
    [
        nameof(AttachmentMemoryFeedback), nameof(FilesPageDetail),
        nameof(IsFilesLoadingState), nameof(IsFilesErrorState),
        nameof(HasVisibleAttachmentMemoryItems), nameof(IsAttachmentMemoryEmptyState),
        nameof(CanLoadMoreAttachmentMemory), nameof(CanScopeAttachmentMemoryToCurrentAccount),
        nameof(AttachmentMemoryCompanionTitle), nameof(AttachmentMemoryCompanionSummary),
        nameof(ActiveAttachmentMemoryFilterChips)
    ];

    private bool NotifyFilesPageProperties(long attempt) => NotifyFilesPageProperties(attempt, null);

    private bool NotifyFilesPageProperties(long attempt, Func<bool>? continuation, Action<Exception>? retainFailure = null)
    {
        bool Owns() => attempt == Volatile.Read(ref filesPageAttemptRevision) && continuation?.Invoke() != false;
        var confirmed = true;
        foreach (var property in FilesPagePropertyNames)
        {
            if (!Owns()) return false;
            try { OnPropertyChanged(property); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                retainFailure?.Invoke(error);
                confirmed = false;
                System.Diagnostics.Debug.WriteLine(
                    $"Files {property} notification held: {error.GetType().Name}");
            }
        }
        if (!Owns()) return false;
        try { LoadMoreAttachmentMemoryCommand.NotifyCanExecuteChanged(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            retainFailure?.Invoke(error);
            confirmed = false;
            System.Diagnostics.Debug.WriteLine(
                $"Files command notification held: {error.GetType().Name}");
        }
        return confirmed && Owns();
    }

    private void HoldFilesPageBeforeRead(long attempt, FilesPagePhase phase, string reason) =>
        HoldFilesPageBeforeRead(attempt, phase, reason, null);

    private void HoldFilesPageBeforeRead(long attempt, FilesPagePhase phase, string reason, Func<bool>? continuation)
    {
        if (attempt != Volatile.Read(ref filesPageAttemptRevision)) return;
        var stored = false;
        for (var retry = 0; retry < 4 && !stored; retry++)
        {
            var previous = Volatile.Read(ref filesPageSnapshot);
            stored = TryStoreFilesPageSnapshot(attempt, previous, previous with
            {
                Attempt = attempt, Phase = phase, Detail = reason, Feedback = reason,
                ViewConfirmed = false
            });
            if (attempt != Volatile.Read(ref filesPageAttemptRevision)) return;
        }
        if (!stored) return;
        filesArmedOpenTicket = null;
        filesArmedRecovery?.Ticket.Row.AttachmentActions
            .RetireRecoveryConfirmationWithoutNotifications();
        filesArmedRecovery = null;
        Interlocked.Increment(ref filesVisibleGeneration);
        attachmentMemoryHasPublishedPage = false;
        var notificationRevision = Interlocked.Increment(ref filesPageHeldResetRevision);
        filesPagePendingHeldResetContinuation = continuation;
        bool Owns() => notificationRevision == Volatile.Read(ref filesPageHeldResetRevision) &&
            attempt == Volatile.Read(ref filesPageAttemptRevision) && continuation?.Invoke() != false;
        if (filesPageNotificationDepth != 0 || filesSurfaceTransitionDepth != 0)
        {
            filesPagePendingHeldReset = true;
            return;
        }
        if (statusPresentationActor is { IsCurrentActor: false }) return;
        if (!Owns()) { filesPagePendingHeldReset = true; return; }
        Exception? firstFailure = null;
        Exception? escapingFailure = null;
        filesPageNotificationDepth++;
        var confirmed = false;
        try
        {
            var rowsConfirmed = true;
            try { filesVisibleRows.NotifyVisibleStateChanged(continuation is null ? null : Owns,
                continuation is null ? null : error => firstFailure ??= error); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (continuation is not null) firstFailure ??= error;
                rowsConfirmed = false;
                System.Diagnostics.Debug.WriteLine(
                    $"Files held reset notification: {error.GetType().Name}");
            }
            if (!Owns()) return;
            var loading = continuation is null
                ? FilesLoading.TrySetErrorOwned(reason, Owns)
                : FilesLoading.TrySetErrorOwned(reason, Owns, error => firstFailure ??= error);
            if (continuation is not null && loading.NotificationFailure is { } loadingFailure)
                firstFailure ??= loadingFailure;
            if (!Owns()) return;
            var properties = NotifyFilesPageProperties(attempt, continuation is null ? null : Owns,
                continuation is null ? null : error => firstFailure ??= error);
            confirmed = Owns() && (continuation is null || rowsConfirmed && loading.IsConfirmed && properties);
        }
        catch (Exception error) when (continuation is not null)
        {
            firstFailure ??= error;
            escapingFailure = error;
        }
        finally
        {
            if ((!Owns() || continuation is not null && !confirmed) &&
                notificationRevision == Volatile.Read(ref filesPageHeldResetRevision))
                filesPagePendingHeldReset = true;
            if (continuation is null) LeaveFilesPageNotifications();
            else
            {
                try { LeaveFilesPageNotifications(); }
                catch (Exception error) { firstFailure ??= error; escapingFailure ??= error; }
                if (escapingFailure is not null || firstFailure is OutOfMemoryException)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure ?? escapingFailure!).Throw();
            }
        }
    }

    private void LeaveFilesPageNotifications()
    {
        filesPageNotificationDepth--;
        DrainDeferredFilesPageHoldNotifications();
    }

    private void DrainDeferredFilesPageHoldNotifications()
    {
        if (filesPageNotificationDepth != 0 || filesSurfaceTransitionDepth != 0 ||
            statusPresentationActor is { IsCurrentActor: false }) return;

        // Nested observers may reserve a newer hold. Deliver its masked Reset
        // after the old callback stack unwinds. A subscriber may reenter
        // again; bound replay prevents an infinite actor turn.
        Exception? firstFailure = null;
        Exception? escapingFailure = null;
        var deliveries = 0;
        while (filesPagePendingHeldReset && deliveries++ < 8)
        {
            var current = Volatile.Read(ref filesPageSnapshot);
            var notificationRevision = Volatile.Read(ref filesPageHeldResetRevision);
            var continuation = filesPagePendingHeldResetContinuation;
            bool Owns() => notificationRevision == Volatile.Read(ref filesPageHeldResetRevision) &&
                current.Attempt == Volatile.Read(ref filesPageAttemptRevision) && continuation?.Invoke() != false;
            if (!Owns()) break;
            filesPagePendingHeldReset = false;
            if (current.Phase is FilesPagePhase.Ready or FilesPagePhase.Publishing or
                FilesPagePhase.Loading) continue;
            filesPageNotificationDepth++;
            var confirmed = false;
            var deliveryFailed = false;
            try
            {
                var rowsConfirmed = true;
                try { filesVisibleRows.NotifyVisibleStateChanged(continuation is null ? null : Owns,
                    continuation is null && firstFailure is null ? null : error => firstFailure ??= error); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    if (continuation is not null) firstFailure ??= error;
                    rowsConfirmed = false;
                    System.Diagnostics.Debug.WriteLine(
                        $"Files deferred held reset notification: {error.GetType().Name}");
                }
                if (!Owns()) continue;
                var loading = continuation is null
                    ? FilesLoading.TrySetErrorOwned(current.Detail, Owns)
                    : FilesLoading.TrySetErrorOwned(current.Detail, Owns, error => firstFailure ??= error);
                if (continuation is not null && loading.NotificationFailure is { } loadingFailure)
                    firstFailure ??= loadingFailure;
                if (!Owns()) continue;
                var properties = NotifyFilesPageProperties(current.Attempt, continuation is null ? null : Owns,
                    continuation is null ? null : error => firstFailure ??= error);
                confirmed = Owns() && (continuation is null || rowsConfirmed && loading.IsConfirmed && properties);
            }
            catch (Exception error) when (continuation is not null ||
                escapingFailure is not null || firstFailure is not null)
            {
                firstFailure ??= error;
                escapingFailure ??= error;
                deliveryFailed = true;
            }
            finally
            {
                if ((!Owns() || continuation is not null && !confirmed) &&
                    notificationRevision == Volatile.Read(ref filesPageHeldResetRevision))
                    filesPagePendingHeldReset = true;
                filesPageNotificationDepth--;
            }
            // A failed owned delivery is held; it is not automatically
            // retried under the same revision. A nested newer B may replay
            // under B's retained continuation while A's first fault survives.
            if (deliveryFailed && notificationRevision == Volatile.Read(ref filesPageHeldResetRevision)) break;
        }
        if (filesPagePendingHeldReset)
            System.Diagnostics.Debug.WriteLine(
                "Files held view is masked; notification replay awaits another actor turn.");
        if (escapingFailure is not null || firstFailure is OutOfMemoryException)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure ?? escapingFailure!).Throw();
    }

    private void PublishFilesPageLoading(FilesPageAttempt attempt)
    {
        if (!OwnsFilesPageAttempt(attempt)) return;
        const string detail = "Searching the local attachment records...";
        var previous = Volatile.Read(ref filesPageSnapshot);
        if (!TryStoreFilesPageSnapshot(attempt.Id, previous, previous with
        {
            Attempt = attempt.Id, Phase = FilesPagePhase.Loading,
            Detail = detail, Feedback = detail, ViewConfirmed = false,
            QueryGeneration = attempt.QueryGeneration,
            PageGeneration = attempt.PageGeneration,
            RouteRevision = attempt.RouteRevision,
            AccountFlight = attempt.AccountFlight,
            SearchText = attempt.SearchText,
            CurrentAccountOnly = attempt.CurrentAccountOnly,
            ScopedAccountId = attempt.ScopedAccountId, Filters = attempt.Filters
        })) return;
        Interlocked.Increment(ref filesVisibleGeneration);
        attachmentMemoryHasPublishedPage = false;
        Exception? firstFailure = null;
        Exception? escapingFailure = null;
        filesPageNotificationDepth++;
        try
        {
            try { filesVisibleRows.NotifyVisibleStateChanged(attempt.Continuation is null ? null : () => OwnsFilesPageAttempt(attempt),
                attempt.Continuation is null ? null : error => firstFailure ??= error); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (attempt.Continuation is not null) firstFailure ??= error;
                HoldFilesPageBeforeRead(attempt.Id, FilesPagePhase.RetryRequired,
                    "Files changed during a binding reset. Retry explicitly.", attempt.Continuation is null ? null : () => OwnsFilesPageAttempt(attempt));
                System.Diagnostics.Debug.WriteLine(
                    $"Files loading reset notification held: {error.GetType().Name}");
                return;
            }
            if (!OwnsFilesPageAttempt(attempt)) return;
            var loading = attempt.Continuation is null
                ? FilesLoading.TrySetLoadingOwned(detail, () => OwnsFilesPageAttempt(attempt))
                : FilesLoading.TrySetLoadingOwned(detail, () => OwnsFilesPageAttempt(attempt),
                    error => firstFailure ??= error);
            if (attempt.Continuation is not null && loading.NotificationFailure is { } loadingFailure)
                firstFailure ??= loadingFailure;
            if (!loading.IsConfirmed)
            {
                HoldFilesPageBeforeRead(attempt.Id, FilesPagePhase.RetryRequired,
                    "Files loading could not be confirmed. Retry explicitly.", attempt.Continuation is null ? null : () => OwnsFilesPageAttempt(attempt));
                return;
            }
            if (!NotifyFilesPageProperties(attempt.Id, attempt.Continuation is null ? null : () => OwnsFilesPageAttempt(attempt),
                    attempt.Continuation is null ? null : error => firstFailure ??= error))
                HoldFilesPageBeforeRead(attempt.Id, FilesPagePhase.RetryRequired,
                    "Files loading could not be confirmed. Retry explicitly.", attempt.Continuation is null ? null : () => OwnsFilesPageAttempt(attempt));
        }
        catch (Exception error) when (attempt.Continuation is not null)
        {
            firstFailure ??= error;
            escapingFailure = error;
        }
        finally
        {
            if (attempt.Continuation is null) LeaveFilesPageNotifications();
            else
            {
                try { LeaveFilesPageNotifications(); }
                catch (Exception error) { firstFailure ??= error; escapingFailure ??= error; }
                if (escapingFailure is not null || firstFailure is OutOfMemoryException)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure ?? escapingFailure!).Throw();
            }
        }
    }

    private async Task HoldFilesPageAfterProducerAsync(
        FilesPageAttempt attempt, FilesPagePhase phase, string reason,
        Exception? error, FilesPageProducerCoordinator.Flight? flight = null)
    {
        if (error is not null)
            System.Diagnostics.Debug.WriteLine(
                $"Files source outcome held: {error.GetType().Name}");
        if (flight is null || filesPageFlights is null)
        {
            TryStoreFilesPageHeldSnapshotOffActor(attempt.Id, phase, reason);
            return;
        }
        var published = MailContentActorPublicationKind.AdmissionHeld;
        try
        {
            published = await filesPageFlights.TryPublishAsync(flight, current =>
            {
                if (!current() || !OwnsFilesPageAttempt(attempt)) return false;
                HoldFilesPageBeforeRead(attempt.Id, phase, reason,
                    attempt.Continuation is null ? null : () => current() && OwnsFilesPageContext(attempt));
                return current() && attempt.Id == Volatile.Read(ref filesPageAttemptRevision);
            });
        }
        catch (Exception publicationError) when (publicationError is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Files held-result actor turn unavailable: {publicationError.GetType().Name}");
        }
        if (published is not (MailContentActorPublicationKind.CommittedCurrent
            or MailContentActorPublicationKind.CommittedSuperseded
            or MailContentActorPublicationKind.SupersededBeforePublication))
        {
            TryStoreFilesPageHeldSnapshotOffActor(attempt.Id, phase, reason);
        }
    }

    private void TryStoreFilesPageHeldSnapshotOffActor(long attempt, FilesPagePhase phase, string reason)
    {
        for (var retry = 0; retry < 4; retry++)
        {
            if (attempt != Volatile.Read(ref filesPageAttemptRevision)) return;
            var previous = Volatile.Read(ref filesPageSnapshot);
            if (previous.Attempt == attempt && previous.Phase == phase) return;
            if (TryStoreFilesPageSnapshot(attempt, previous, previous with
            {
                Attempt = attempt,
                Phase = phase,
                Detail = reason,
                Feedback = reason,
                ViewConfirmed = false
            }))
            {
                Interlocked.Increment(ref filesVisibleGeneration);
                return;
            }
        }
    }

    private bool CommitFilesPageOnActor(
        FilesPageAttempt attempt, AttachmentMemoryWindowPage window,
        Func<bool> current)
    {
        bool Owns() => current() && OwnsFilesPageContext(attempt);
        if (!Owns() || attempt.RowRevision != attachmentMemoryItems.Revision ||
            window.Receipt is null ||
            attempt.ExpectedWindow is { } expected && expected != window.Receipt ||
            window.Page.Offset != attempt.Offset ||
            window.Page.Total < 0 ||
            (long)window.Page.Offset + window.Page.Items.Count > window.Page.Total ||
            window.Page.Items.Count > AttachmentMemoryPageSize ||
            window.Page.Items.Any(item =>
                string.IsNullOrWhiteSpace(item.AccountIncarnationId) ||
                string.IsNullOrWhiteSpace(item.SourceMessageLocalIncarnationToken) ||
                string.IsNullOrWhiteSpace(item.AttachmentRowIncarnationToken) ||
                attempt.ScopedAccountId is not null &&
                    (!string.Equals(item.AccountId, attempt.ScopedAccountId,
                        StringComparison.Ordinal) ||
                     !string.Equals(item.AccountIncarnationId,
                        attempt.ScopedAccountIncarnation, StringComparison.Ordinal))))
        {
            if (Owns()) HoldFilesPageBeforeRead(attempt.Id, FilesPagePhase.RetryRequired,
                "Files returned an unverified source page. Refresh from the first page.",
                attempt.Continuation is null ? null : Owns);
            return false;
        }

        Exception? firstFailure = null;
        Exception? escapingFailure = null;
        Func<bool>? publicationContinuation = attempt.Continuation is null ? null : Owns;
        // Row construction and page commit are actor-owned. No staged row
        // receives a live action lease before the public Reset is confirmed.
        var staged = new List<AttachmentMemoryItemViewModel>(window.Page.Items.Count);
        try
        {
            foreach (var item in window.Page.Items)
            {
                if (!Owns()) return false;
                staged.Add(CreateFilesRow(item));
            }
            if (!Owns()) return false;
            var commit = attachmentMemoryItems.CommitPage(staged, attempt.Replace);
            if (!commit.RowsCommitted)
            {
                HoldFilesPageBeforeRead(attempt.Id, FilesPagePhase.RetryRequired,
                    "Files could not commit this page. Retry explicitly.", publicationContinuation);
                return false;
            }
            staged.Clear(); // The private page collection owns these rows now.
            foreach (var retired in commit.RetiredRows ?? []) retired.Dispose();
            if (!Owns()) return false;
            if (!commit.ViewConfirmed)
            {
                HoldFilesPageBeforeRead(attempt.Id, FilesPagePhase.RetryRequired,
                    "Files rows changed, but the private page commit needs review. Retry explicitly.", publicationContinuation);
                return false;
            }
            var rows = attachmentMemoryItems.ToArray();
            var loadingSnapshot = Volatile.Read(ref filesPageSnapshot);
            if (!Owns() || loadingSnapshot.Attempt != attempt.Id ||
                loadingSnapshot.Phase != FilesPagePhase.Loading) return false;
            filesVisibleRows.ReplaceAll(rows); // Still masked by Loading.
            attachmentMemoryTotal = window.Page.Total;
            attachmentMemoryHasPublishedPage = true;
            var detail = $"{window.Page.Total} matching file(s)";
            var feedback = window.Page.Total == 0
                ? "No matching attachments were found in local mail."
                : $"Showing {rows.Length} of {window.Page.Total} local attachment records.";
            var snapshot = new FilesPageSnapshot(attempt.Id, FilesPagePhase.Publishing,
                detail, feedback, window.Page.Total, rows.Length,
                attachmentMemoryItems.Revision, attempt.QueryGeneration,
                attempt.PageGeneration, attempt.RouteRevision, attempt.AccountFlight,
                attempt.SearchText, attempt.CurrentAccountOnly,
                attempt.ScopedAccountId, window.Receipt, false) { Filters = attempt.Filters };
            if (!TryStoreFilesPageSnapshot(attempt.Id, loadingSnapshot, snapshot))
                return false;
            Interlocked.Increment(ref filesVisibleGeneration);
            filesPageNotificationDepth++;
            try
            {
                filesVisibleRows.NotifyVisibleStateChanged(publicationContinuation,
                    attempt.Continuation is null ? null : error => firstFailure ??= error);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (attempt.Continuation is not null) firstFailure ??= error;
                System.Diagnostics.Debug.WriteLine(
                    $"Files page Reset held: {error.GetType().Name}");
                if (Owns()) HoldFilesPageBeforeRead(attempt.Id,
                    FilesPagePhase.RetryRequired,
                    "Files rows changed, but their view could not be confirmed. Retry explicitly.", publicationContinuation);
                return false;
            }
            catch (Exception error) when (attempt.Continuation is not null)
            {
                firstFailure ??= error;
                escapingFailure = error;
                return false;
            }
            finally
            {
                if (attempt.Continuation is null) LeaveFilesPageNotifications();
                else
                {
                    try { LeaveFilesPageNotifications(); }
                    catch (Exception error) { firstFailure ??= error; escapingFailure ??= error; }
                }
            }
            if (escapingFailure is not null || !Owns()) return false;
            filesPageNotificationDepth++;
            try
            {
                var publishing = Volatile.Read(ref filesPageSnapshot);
                if (!Owns() || publishing.Attempt != attempt.Id ||
                    publishing.Phase != FilesPagePhase.Publishing ||
                    !TryStoreFilesPageSnapshot(attempt.Id, publishing, publishing with
                    { Phase = FilesPagePhase.Ready, ViewConfirmed = false }))
                    return false;
                var loading = attempt.Continuation is null
                    ? FilesLoading.TrySetReadyOwned(detail, Owns)
                    : FilesLoading.TrySetReadyOwned(detail, Owns, error => firstFailure ??= error);
                if (attempt.Continuation is not null && loading.NotificationFailure is { } loadingFailure)
                    firstFailure ??= loadingFailure;
                if (!loading.IsConfirmed || !NotifyFilesPageProperties(attempt.Id, publicationContinuation,
                    attempt.Continuation is null ? null : error => firstFailure ??= error))
                {
                    if (Owns()) HoldFilesPageBeforeRead(attempt.Id,
                        FilesPagePhase.RetryRequired,
                        "Files rows were committed, but their final view needs review. Retry explicitly.", publicationContinuation);
                    return false;
                }
            }
            catch (Exception error) when (attempt.Continuation is not null)
            {
                firstFailure ??= error;
                escapingFailure = error;
                return false;
            }
            finally
            {
                if (attempt.Continuation is null) LeaveFilesPageNotifications();
                else
                {
                    try { LeaveFilesPageNotifications(); }
                    catch (Exception error) { firstFailure ??= error; escapingFailure ??= error; }
                }
            }
            if (escapingFailure is not null || !Owns() ||
                Volatile.Read(ref filesPageSnapshot) is not
                    { Phase: FilesPagePhase.Ready, ViewConfirmed: false } pending ||
                pending.Attempt != attempt.Id) return false;

            // A prior surface Changed/PropertyChanged observer may have
            // failed after its field commit. Do not expose this page as Ready
            // until every raw field notification owed to bindings has been
            // replayed on the current actor. A nested newer attempt wins.
            if (!TryReplayFilesSurfacePropertyDebtBeforePageRelease(attempt.Id, publicationContinuation,
                    attempt.Continuation is null ? null : error => firstFailure ??= error))
            {
                if (Owns()) HoldFilesPageBeforeRead(attempt.Id,
                    FilesPagePhase.RetryRequired,
                    "The Files workspace controls need review. Retry after their view settles.", publicationContinuation);
                return false;
            }
            if (!Owns()) return false;

            // This is the first point at which row commands may read a
            // confirmed page. Binding/command notifications follow without
            // the publication-depth guard so current CanExecute reads true.
            if (!TryStoreFilesPageSnapshot(attempt.Id, pending,
                    pending with { ViewConfirmed = true })) return false;
            filesSurfaceAdmissionFaulted = false;
            var readyNotified = NotifyFilesPageProperties(attempt.Id, publicationContinuation,
                    attempt.Continuation is null ? null : error => firstFailure ??= error);
            foreach (var row in rows)
            {
                if (!Owns() || !HasVerifiedFilesPagePresentation) return false;
                try { row.NotifyActionEligibilityChanged(publicationContinuation); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    if (attempt.Continuation is not null) firstFailure ??= error;
                    readyNotified = false;
                    System.Diagnostics.Debug.WriteLine(
                        $"Files row command notification held: {error.GetType().Name}");
                }
            }
            if (!readyNotified && Owns())
                HoldFilesPageBeforeRead(attempt.Id, FilesPagePhase.RetryRequired,
                    "Files rows were verified, but action availability needs review. Retry explicitly.", publicationContinuation);
            if (readyNotified && Owns() && HasVerifiedFilesPagePresentation)
                companionLoadedAtUtc[CompanionRailKind.Files] = DateTimeOffset.UtcNow;
            return readyNotified && Owns() && HasVerifiedFilesPagePresentation;
        }
        catch (Exception error) when (attempt.Continuation is not null)
        {
            firstFailure ??= error;
            escapingFailure = error;
            return false;
        }
        finally
        {
            // CommitPage transfers every staged row by clearing this list.
            // Any uncommitted constructor is still ours to dispose.
            if (attempt.Continuation is null)
            {
                foreach (var row in staged) row.Dispose();
            }
            else
            {
                foreach (var row in staged)
                {
                    try { row.Dispose(); }
                    catch (Exception error) { firstFailure ??= error; escapingFailure ??= error; }
                }
                if (escapingFailure is not null || firstFailure is OutOfMemoryException)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure ?? escapingFailure!).Throw();
            }
        }
    }

    private AttachmentMemoryItemViewModel CreateFilesRow(AttachmentMemoryItem item)
    {
        AttachmentMemoryItemViewModel? row = null;
        row = new AttachmentMemoryItemViewModel(item,
            attachment => SaveFilesAttachmentAsync(row!, attachment),
            attachment => PreviewFilesAttachmentAsync(row!, attachment),
            attachment => OpenFilesAttachmentAsync(row!, attachment),
            attachment => RecoverFilesAttachmentAsync(row!, attachment),
            OpenAttachmentMemorySourceAsync, UseAttachmentMemoryInComposerAsync,
            candidate => CaptureFilesSurfaceRowTicket(candidate) is not null &&
                filesUnsafeContentBlockLedger.Observe(candidate.Item.Attachment).State ==
                    FilesUnsafeContentBlockLedger.Decision.NoKnownBlock,
            candidate => CaptureFilesSurfaceRowTicket(candidate) is not null);
        var observedSafety = filesUnsafeContentBlockLedger.Observe(item.Attachment);
        if (observedSafety.State == FilesUnsafeContentBlockLedger.Decision.Blocked)
        {
            row.AttachmentActions.BlockUnsafeContent(
                observedSafety.CurrentInspectionDetail ?? "Unsafe content was detected.");
        }
        return row;
    }

}
