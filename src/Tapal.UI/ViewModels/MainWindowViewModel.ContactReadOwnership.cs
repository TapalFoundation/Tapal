using Innvt.Framework.Core.Lifetime;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int ContactsReadMaximumInFlight = 32;
    private static readonly Task<bool> ContactsReadNotAdmitted = Task.FromResult(false);
    private readonly OperationAdmission contactsReadAdmission = new(ContactsReadMaximumInFlight);
    private readonly OperationAdmission ordinaryContactsAdmission = new(ContactsReadMaximumInFlight);
    private long contactsReadSearchInputRevision;
    private long ordinaryContactsRequestRevision;
    private Exception? contactsReadSetupFailure;
    private Exception? contactsReadRegistrationFailure;
    private Exception? ordinaryContactsSetupFailure;
    private Exception? ordinaryContactsRegistrationFailure;
    private Exception? ordinaryContactsRetirementFailure;
    private Exception? ordinaryContactsUnhandledFailure;
    private Exception? ordinaryContactsReportingFailure;
    private Task? contactsReadClose;
    private Task? ordinaryContactsClose;

    // The existing Changing hook records this search-only attempt before the
    // generated fallible property notification. The later Changed revision
    // cannot see an edit whose callback faults before storage. Unrelated
    // survivor/provider/selection projection does not advance this stamp.
    private void RecordContactsReadSearchInput() =>
        contactsReadSearchInputRevision = checked(contactsReadSearchInputRevision + 1);

    private bool CanContinueContactsReadWork() =>
        initialized && CanEnterContactsReadOwner();

    private bool CanEnterContactsReadOwner() =>
        !Volatile.Read(ref disposed) &&
        !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref backgroundOwnedWorkClosed) &&
        statusPresentationActor is not { IsCurrentActor: false } &&
        AllowsAppEffect(TapalAppEffect.PersonalInformation);

    private sealed record ContactsReadInput(
        CompanionRailItemViewModel? Companion, long CompanionRevision,
        string SearchText, long SearchRevision, long SearchInputRevision)
    {
        internal bool IsCurrent(MainWindowViewModel owner) =>
            ReferenceEquals(owner.SelectedCompanionItem, Companion) &&
            owner.contactCompanionViewRevision == CompanionRevision &&
            owner.contactSearchRevision == SearchRevision &&
            owner.contactsReadSearchInputRevision == SearchInputRevision &&
            string.Equals(owner.ContactSearchText, SearchText, StringComparison.Ordinal);
    }

    private ContactsReadInput CaptureContactsReadInput(long? companionRevision = null) =>
        new(SelectedCompanionItem, companionRevision ?? contactCompanionViewRevision,
            ContactSearchText, contactSearchRevision, contactsReadSearchInputRevision);

    private sealed class ContactsReadAttempt(MainWindowViewModel owner,
        ContactsReadInput input, long generation, CancellationToken token,
        OrdinaryContactsAttempt? ordinary)
    {
        private int active = 1;
        internal ContactsReadInput Input { get; } = input;
        internal long Generation { get; } = generation;
        internal CancellationToken Token { get; } = token;
        internal bool IsCurrent => Volatile.Read(ref active) == 1 &&
            owner.CanContinueContactsReadWork() && !Token.IsCancellationRequested &&
            owner.contactLoadGeneration == Generation && Input.IsCurrent(owner) &&
            ordinary?.IsCurrent != false;
        internal void End() => Interlocked.Exchange(ref active, 0);
    }

    private enum OrdinaryContactsKind { Search, Clear, Companion }

    private sealed class OrdinaryContactsAttempt(MainWindowViewModel owner,
        OrdinaryContactsKind kind, ContactsReadInput input,
        long request, long loadGeneration, Func<bool>? continuation)
    {
        private int active = 1;
        internal OrdinaryContactsKind Kind { get; } = kind;
        internal ContactsReadInput Input { get; set; } = input;
        internal ContactsReadAttempt? Read { get; set; }
        internal bool IsCurrent => Volatile.Read(ref active) == 1 &&
            owner.CanContinueContactsReadWork() &&
            request == owner.ordinaryContactsRequestRevision && Input.IsCurrent(owner) &&
            continuation?.Invoke() != false &&
            owner.contactLoadGeneration == (Read?.Generation ?? loadGeneration);
        internal bool OwnsClearResult(ContactsReadInput expected) =>
            Volatile.Read(ref active) == 1 && owner.CanContinueContactsReadWork() &&
            request == owner.ordinaryContactsRequestRevision && expected.IsCurrent(owner) &&
            continuation?.Invoke() != false &&
            owner.contactLoadGeneration == loadGeneration && Read is null;
        internal void End() => Interlocked.Exchange(ref active, 0);
    }

    private void RememberContactsReadSetupFailure(Exception error)
    {
        lock (backgroundOwnedWorkGate) contactsReadSetupFailure ??= error;
    }

    private void RememberOrdinaryContactsSetupFailure(Exception error)
    {
        lock (backgroundOwnedWorkGate) ordinaryContactsSetupFailure ??= error;
    }

    private Task<bool> StartContactsReadOriginalTask(CancellationToken cancellationToken,
        ContactMergeReloadInputWitness? mergeWitness, OrdinaryContactsAttempt? ordinary)
    {
        OperationAdmission.Reservation reservation;
        ContactsReadAttempt original;
        TaskCompletionSource start;
        Task<bool> actual;
        lock (backgroundOwnedWorkGate)
        {
            var input = ordinary?.Input ?? CaptureContactsReadInput();
            if (!CanContinueContactsReadWork() || cancellationToken.IsCancellationRequested ||
                !input.IsCurrent(this) || ordinary?.IsCurrent == false)
                return ContactsReadNotAdmitted;
            var generation = checked(contactLoadGeneration + 1);
            if (!contactsReadAdmission.TryReserve(out reservation!))
                return ContactsReadNotAdmitted;
            try
            {
                original = new(this, input, generation, cancellationToken, ordinary);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = RunAsync();
                contactLoadGeneration = generation;
                if (ordinary is not null) ordinary.Read = original;
            }
            catch (Exception error)
            {
                RememberContactsReadSetupFailure(error);
                try { reservation.AbandonBeforeTask(); }
                catch (Exception retirement)
                { lock (backgroundOwnedWorkGate) contactsReadRegistrationFailure ??= retirement; }
                throw;
            }
        }
        try
        {
            reservation.Bind(actual);
            start.TrySetResult();
        }
        catch (Exception error)
        {
            RememberContactsReadSetupFailure(error);
            start.TrySetException(error);
            try { reservation.Bind(actual); }
            catch (Exception registration)
            { lock (backgroundOwnedWorkGate) contactsReadRegistrationFailure ??= registration; }
        }
        return actual;

        async Task<bool> RunAsync()
        {
            try
            {
                await start.Task;
                using var invocation = new BackgroundOwnedInvocationScope(this);
                return original.IsCurrent && await LoadContactsCoreAsync(original, mergeWitness);
            }
            finally { original.End(); }
            // A normal managed read fault remains on this exact original Task.
            // Its caller may handle it. It is not a new permanent quit failure;
            // lower store/profile close still owns physical cleanup truth.
        }
    }

    private Task StartOrdinaryContactsOriginalTask(OrdinaryContactsKind kind,
        out bool admitted, Action? companionPrelude = null, Func<bool>? companionPreludeCurrent = null,
        bool companionChangesRevision = false, CompanionRailItemViewModel? companionTarget = null,
        Func<bool>? companionReadContinuation = null)
    {
        OperationAdmission.Reservation reservation;
        OrdinaryContactsAttempt original;
        TaskCompletionSource<bool> start;
        Task actual;
        bool readAllowedAtEntry;
        lock (backgroundOwnedWorkGate)
        {
            if (!(companionPrelude is not null ? CanEnterContactsReadOwner() : CanContinueContactsReadWork()))
            {
                admitted = false;
                return Task.CompletedTask;
            }
            var input = CaptureContactsReadInput(companionChangesRevision
                ? checked(contactCompanionViewRevision + 1) : null);
            if (companionTarget is not null) input = input with { Companion = companionTarget };
            readAllowedAtEntry = initialized;
            var request = checked(ordinaryContactsRequestRevision + 1);
            if (!ordinaryContactsAdmission.TryReserve(out reservation!))
            {
                admitted = false;
                return Task.CompletedTask;
            }
            admitted = true;
            try
            {
                original = new(this, kind, input, request, contactLoadGeneration, companionReadContinuation);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = RunAsync();
                ordinaryContactsRequestRevision = request;
                if (kind == OrdinaryContactsKind.Companion) companionLoadTask = actual;
            }
            catch (Exception error)
            {
                RememberOrdinaryContactsSetupFailure(error);
                try { reservation.AbandonBeforeTask(); }
                catch (Exception retirement)
                { lock (backgroundOwnedWorkGate) ordinaryContactsRegistrationFailure ??= retirement; }
                throw;
            }
        }
        try { reservation.Bind(actual); }
        catch (Exception error)
        {
            RememberOrdinaryContactsSetupFailure(error);
            start.TrySetException(error);
            try { reservation.Bind(actual); }
            catch (Exception registration)
            { lock (backgroundOwnedWorkGate) ordinaryContactsRegistrationFailure ??= registration; }
            return actual;
        }
        if (companionPrelude is null)
            start.TrySetResult(true);
        else
        {
            try
            {
                // Preserve the existing synchronous property-change prelude,
                // but its encompassing Full/close reservation already exists.
                bool enterRead;
                using (new BackgroundOwnedInvocationScope(this))
                {
                    companionPrelude();
                    enterRead = readAllowedAtEntry &&
                        companionPreludeCurrent?.Invoke() != false && original.IsCurrent;
                }
                start.TrySetResult(enterRead);
            }
            catch (Exception error)
            {
                start.TrySetException(error);
                throw;
            }
        }
        return actual;

        async Task RunAsync()
        {
            try
            {
                if (!await start.Task) return;
                using var invocation = new BackgroundOwnedInvocationScope(this);
                if (!original.IsCurrent) return;
                if (original.Kind == OrdinaryContactsKind.Companion)
                    await RunOrdinaryContactsCompanionAsync(original);
                else
                {
                    if (original.Kind == OrdinaryContactsKind.Clear)
                    {
                        var changes = !string.Equals(original.Input.SearchText, string.Empty,
                            StringComparison.Ordinal);
                        var expected = original.Input with
                        {
                            SearchText = string.Empty,
                            SearchRevision = checked(original.Input.SearchRevision + (changes ? 1 : 0)),
                            SearchInputRevision = checked(original.Input.SearchInputRevision + (changes ? 1 : 0))
                        };
                        ContactSearchText = string.Empty;
                        if (!original.OwnsClearResult(expected)) return;
                        original.Input = expected;
                    }
                    await RunOrdinaryContactsSearchAsync(original);
                }
            }
            catch (Exception error)
            {
                lock (backgroundOwnedWorkGate) ordinaryContactsUnhandledFailure ??= error;
                throw;
            }
            finally { original.End(); }
        }
    }

    private bool SetSelectedCompanionItemWithContactsReadOwnership(
        CompanionRailItemViewModel? value, Func<bool>? continuation = null)
    {
        // The original pure actor check precedes any rejected raw attempt.
        // Changed Contacts must reserve/bind before calling a borrowed route
        // predicate; the unchanged original setter calls it inside that Full.
        if (statusPresentationActor is not null && !statusPresentationActor.IsCurrentActor)
            throw new StatusPresentationAffinityException();

        bool SetOriginal(Action<CompanionRailItemViewModel?, Func<bool>> changed) =>
            SetFilesSurfaceProperty(ref selectedCompanionItem, value,
                FilesSurfaceProperty.SelectedCompanionItem, nameof(SelectedCompanionItem),
                OnSelectedCompanionItemChanged, continuation, changed);

        if (value?.Kind != CompanionRailKind.Contacts ||
            EqualityComparer<CompanionRailItemViewModel?>.Default.Equals(selectedCompanionItem, value))
            return SetOriginal((next, current) => OnSelectedCompanionItemChanged(next, current));

        var returned = false;
        Func<bool>? originalSetterCurrent = null;
        _ = StartOrdinaryContactsOriginalTask(OrdinaryContactsKind.Companion, out var admitted,
            () => returned = SetOriginal((next, current) =>
            {
                originalSetterCurrent = current;
                OnSelectedCompanionItemChanged(next, current);
            }),
            () => originalSetterCurrent?.Invoke() == true,
            companionChangesRevision: true, companionTarget: value,
            companionReadContinuation: continuation);
        if (!admitted)
        {
            // Refuse before storage or borrowed callbacks. The existing raw
            // property intent still revokes an older callback-paused setter;
            // the currently accepted route and latest Task remain unchanged.
            var slot = (int)FilesSurfaceProperty.SelectedCompanionItem;
            filesSurfacePropertyIntents[slot] = checked(filesSurfacePropertyIntents[slot] + 1);
            ObserveObservedMailingListsContextAfterOriginalOwner();
            return false;
        }
        return returned;
    }

    private static bool ConfirmContactsReadTransition(LoadingStateTransitionReceipt receipt)
    {
        if (receipt.NotificationFailure is { } error)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        return receipt.IsConfirmed;
    }

    private async Task RunOrdinaryContactsSearchAsync(OrdinaryContactsAttempt original)
    {
        try
        {
            if (!original.IsCurrent || !ConfirmContactsReadTransition(
                    ContactsLoading.TrySetLoadingOwned("Searching contacts...", () => original.IsCurrent))) return;
            if (!await LoadContactsAsync(CancellationToken.None, ordinary: original))
            {
                if (original.IsCurrent)
                    _ = ConfirmContactsReadTransition(ContactsLoading.TrySetErrorOwned(
                        "Contacts refresh did not start. Wait for earlier work or refresh this view.",
                        () => original.IsCurrent));
                return;
            }
            if (!original.IsCurrent || !ConfirmContactsReadTransition(
                    ContactsLoading.TrySetReadyOwned($"{Contacts.Count} contact(s)", () => original.IsCurrent))) return;
            if (original.IsCurrent)
                _ = AddAuditOwned("User", "Contact search",
                    string.IsNullOrWhiteSpace(original.Input.SearchText) ? "All contacts" : "Local contact search",
                    () => original.IsCurrent);
        }
        catch (Exception error)
        {
            if (!original.IsCurrent) return;
            try
            {
                if (!ConfirmContactsReadTransition(ContactsLoading.TrySetErrorOwned(
                        "Contact search could not finish. Refresh Contacts and try again.", () => original.IsCurrent))) return;
                if (!SetStatusText("Contact search could not finish", _ => original.IsCurrent)) return;
                _ = AddAuditOwned("TAPAL", "Contact search failed", error.GetType().Name, () => original.IsCurrent);
            }
            catch (Exception reporting)
            {
                lock (backgroundOwnedWorkGate) ordinaryContactsReportingFailure ??= reporting;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            }
        }
    }

    private async Task RunOrdinaryContactsCompanionAsync(OrdinaryContactsAttempt original)
    {
        if (companionLoadedAtUtc.TryGetValue(CompanionRailKind.Contacts, out var loadedAtUtc) &&
            DateTimeOffset.UtcNow - loadedAtUtc < CompanionCacheFreshness) return;
        var previous = companionLoadCts;
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        companionLoadCts = cancellation;
        Exception? primary = null;
        try
        {
            // Freeze both original slots before fallible Cancel callbacks.
            // Reentry cannot dispose a newer companion's cancellation source.
            Exception? cancellationFailure = null;
            try { previous?.Cancel(); }
            catch (Exception error) { cancellationFailure = error; }
            try { previous?.Dispose(); }
            catch (Exception retirement)
            {
                lock (backgroundOwnedWorkGate) ordinaryContactsRetirementFailure ??= retirement;
                if (cancellationFailure is null) throw;
            }
            if (cancellationFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cancellationFailure).Throw();
            if (!original.IsCurrent || token.IsCancellationRequested) return;
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (!ConfirmContactsReadTransition(ContactsLoading.TrySetLoadingOwned(
                        "Loading contacts...", () => original.IsCurrent && !token.IsCancellationRequested))) return;
                if (!await LoadContactsAsync(token, ordinary: original))
                {
                    if (original.IsCurrent && !token.IsCancellationRequested)
                        _ = ConfirmContactsReadTransition(ContactsLoading.TrySetErrorOwned(
                            "Contacts refresh did not start. Wait for earlier work or refresh this view.",
                            () => original.IsCurrent && !token.IsCancellationRequested));
                    return;
                }
                if (!original.IsCurrent || token.IsCancellationRequested) return;
                System.Diagnostics.Debug.WriteLine($"Tapal contacts inspector rendered in {stopwatch.ElapsedMilliseconds} ms.");
                if (!ConfirmContactsReadTransition(ContactsLoading.TrySetReadyOwned(
                        $"{Contacts.Count} contact(s)", () => original.IsCurrent && !token.IsCancellationRequested))) return;
                if (original.IsCurrent && !token.IsCancellationRequested)
                    companionLoadedAtUtc[CompanionRailKind.Contacts] = DateTimeOffset.UtcNow;
            }
            catch (OperationCanceledException) { /* Original companion handles canceled reads. */ }
            catch (Exception error)
            {
                if (!original.IsCurrent || token.IsCancellationRequested) return;
                try
                {
                    const string detail = "This workspace could not load. Refresh it and try again.";
                    if (!ConfirmContactsReadTransition(ContactsLoading.TrySetErrorOwned(detail,
                            () => original.IsCurrent && !token.IsCancellationRequested))) return;
                    if (!SetStatusText(detail, _ => original.IsCurrent && !token.IsCancellationRequested)) return;
                    _ = AddAuditOwned("TAPAL", "Contacts panel failed", error.GetType().Name,
                        () => original.IsCurrent && !token.IsCancellationRequested);
                }
                catch (Exception reporting)
                {
                    lock (backgroundOwnedWorkGate) ordinaryContactsReportingFailure ??= reporting;
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                }
            }
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            if (ReferenceEquals(companionLoadCts, cancellation)) companionLoadCts = null;
            try { cancellation.Dispose(); }
            catch (Exception cleanup)
            {
                lock (backgroundOwnedWorkGate) ordinaryContactsRetirementFailure ??= cleanup;
                if (primary is null) throw;
            }
        }
    }

    private void CloseContactsReadAdmissionsBeforeCancellation()
    {
        // Pure permanent admission closure precedes original Cancel callbacks.
        // Actual joins remain in the independent background shutdown owner.
        lock (backgroundOwnedWorkGate)
        {
            try { _ = contactsReadAdmission.CloseAdmission(); }
            catch (Exception error) { contactsReadSetupFailure ??= error; }
            try { _ = ordinaryContactsAdmission.CloseAdmission(); }
            catch (Exception error) { ordinaryContactsSetupFailure ??= error; }
        }
    }

    private Task CloseContactsReadOriginalOwnership()
    {
        RequireIndependentBackgroundOwnedWorkClose();
        lock (backgroundOwnedWorkGate)
        {
            if (contactsReadClose is not null) return contactsReadClose;
            var drain = contactsReadAdmission.CloseAdmission();
            return contactsReadClose = JoinAsync();
            async Task JoinAsync()
            {
                await drain.ConfigureAwait(false);
                Exception? failure;
                lock (backgroundOwnedWorkGate)
                    failure = contactsReadSetupFailure ?? contactsReadRegistrationFailure;
                if (failure is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }
    }

    private Task CloseOrdinaryContactsOriginalOwnership()
    {
        RequireIndependentBackgroundOwnedWorkClose();
        lock (backgroundOwnedWorkGate)
        {
            if (ordinaryContactsClose is not null) return ordinaryContactsClose;
            var drain = ordinaryContactsAdmission.CloseAdmission();
            return ordinaryContactsClose = JoinAsync();
            async Task JoinAsync()
            {
                await drain.ConfigureAwait(false);
                Exception? failure;
                lock (backgroundOwnedWorkGate)
                    failure = ordinaryContactsSetupFailure ?? ordinaryContactsRegistrationFailure ??
                        ordinaryContactsUnhandledFailure ?? ordinaryContactsReportingFailure ??
                        ordinaryContactsRetirementFailure;
                if (failure is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }
    }
}
