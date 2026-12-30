using Avalonia.Threading;
using Innvt.Framework.Core.Lifetime;
using Microsoft.Extensions.DependencyInjection;
using System.Runtime.ExceptionServices;
using Tapal.App.Composition;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.Bootstrap;

/// <summary>
/// Explicit pre-service routing only. Actual catalog/creator/native/file work
/// is admitted and joined before provider transfer or platform retirement.
/// Constructible routing data is never recognized as a prepared selection.
/// No established missing key/DB/marker routes to creation or reset.
/// </summary>
public sealed class ExplicitProfileStartupSession : IExplicitProfileStartupSession
{
    // Product snapshot, error and self-join custody only. Core owns admission
    // and actual terminal accounting; result completion never releases a slot.
    private sealed class Flight(ExplicitProfileStartupSession owner, Task result)
    {
        internal ExplicitProfileStartupSession Owner => owner;
        internal Task Result => result;
        internal bool Live;
        internal Task? Actual;
        internal OperationAdmission.Reservation Reservation = null!;
        internal Exception? Failure;
        internal bool SetupUncertain;
    }
    private const int MaximumAdmittedFlights = 16;
    private readonly OperationAdmission admission = new(MaximumAdmittedFlights);
    private readonly object gate = new();
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private readonly List<Flight> flights = [];
    private readonly ExplicitProfilePlatformOwner platform;
    private readonly string? allocationDataDirectory;
    private readonly TapalApplicationExtent applicationExtent;
    private readonly Func<IRuleFreshProfileCreationIssuer?, IRuleContinuityNativeBacking> nativeFactory;
    private ExplicitProfileStartupPreparation? latest;
    private readonly ExplicitProfileStartupPreparation? initialPreparation;
    private RuleDesktopProfileSelection? selected;
    private Exception? firstFault;
    private Exception? firstAdmissionSetupFault;
    private Task? admissionDrain;
    private Exception? retainedPreparationFailure;
    private Task? close;
    private Task? actualClose;
    private bool closing;
    private bool transferred;
    private AppCompositionRoot.SelectedProfileConstructionCustody? selectedConstruction;
    private static readonly AsyncLocal<Flight?> currentFlight = new();

    public ExplicitProfileStartupSession(IPlatformServices actualHostPlatform, string? exactPrivateAllocationDataDirectory,
        Func<IRuleFreshProfileCreationIssuer?, IRuleContinuityNativeBacking> actualHostNativeFactory,
        RuleDesktopProfileSelection? exactHostPreparedSelection = null, TapalApplicationExtent? applicationExtent = null)
    {
        ArgumentNullException.ThrowIfNull(actualHostPlatform); ArgumentNullException.ThrowIfNull(actualHostNativeFactory);
        if (!(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() || OperatingSystem.IsIOS() || OperatingSystem.IsAndroid()))
            throw new PlatformNotSupportedException("Explicit native profile startup is unsupported on this platform.");
        platform = new(actualHostPlatform); allocationDataDirectory = exactPrivateAllocationDataDirectory is null ? null : Path.GetFullPath(exactPrivateAllocationDataDirectory);
        nativeFactory = actualHostNativeFactory;
        this.applicationExtent = applicationExtent ?? TapalApplicationExtent.Full;
        if (exactHostPreparedSelection is { } actual)
        {
            actual.RequireExistingRouting();
            initialPreparation = RetainSelection(actual,
                "Your selected profile is ready to open. Existing workspace data was preserved.");
        }
    }
    public ExplicitProfileStartupPreparation? InitialPreparation
    {
        get { lock (gate) return !closing && !transferred && ReferenceEquals(latest, initialPreparation) ? initialPreparation : null; }
    }
    public IPlatformServices PhysicalPlatformOwner => platform.Actual;
    public bool IsOpen { get { lock (gate) return !closing && !transferred; } }
    public bool CanCreateNew => IsOpen && allocationDataDirectory is not null;
    public string CreationAvailabilityDetail => allocationDataDirectory is null ? "Separate profiles are unavailable on this device right now. You can open your current workspace; existing profile data is preserved." : "Open your current workspace, or create a separate profile. Existing profile data is preserved. Restore is unavailable from this screen.";

    public Task<ExplicitProfileStartupChoices> ListExistingAsync(CancellationToken cancellationToken) =>
        AdmitAsync(async () =>
        {
            try
            {
                if (allocationDataDirectory is null) return new ExplicitProfileStartupChoices(Array.Empty<ExplicitProfileStartupChoice>(), CreationAvailabilityDetail, nameof(PlatformNotSupportedException));
                var ids = await RuleDesktopProfileCatalog.ListRecordedProfileIdsAsync(allocationDataDirectory, CancellationToken.None).ConfigureAwait(false);
                var choices = ids.Select(id => new ExplicitProfileStartupChoice(id, "Profile " + id[..12])).ToArray();
                return new ExplicitProfileStartupChoices(Array.AsReadOnly(choices), choices.Length == 0 ?
                    "No previously created profiles are available to choose. You can open your current workspace or create a separate profile." :
                    "Choose a previously created profile to prepare it for opening.", null);
            }
            catch (Exception error)
            {
                return new ExplicitProfileStartupChoices(Array.Empty<ExplicitProfileStartupChoice>(),
                    "Previously created profiles could not be listed. Their data was preserved; you can open your current workspace.", error.GetType().Name);
            }
        }, cancellationToken);

    public Task<ExplicitProfileStartupPreparation> CreateDistinctAsync(CancellationToken cancellationToken) =>
        AdmitAsync(async () =>
        {
            ClearSelection();
            try
            {
                if (allocationDataDirectory is null) throw new PlatformNotSupportedException("Required native private profile storage is unavailable.");
                var actual = await RuleDesktopProfileCatalog.CreateEnrolledDistinctOnConfiguredPlatformAsync(
                    allocationDataDirectory, platform.Actual.SecretStore, nativeFactory, CancellationToken.None).ConfigureAwait(false);
                return RetainSelection(actual, "A separate profile is ready to open. Your current workspace was preserved.");
            }
            catch (Exception error) { return Held(error); }
        }, cancellationToken);

    public Task<ExplicitProfileStartupPreparation> SelectExistingAsync(string explicitProfileId, CancellationToken cancellationToken) =>
        AdmitAsync(async () =>
        {
            ClearSelection();
            try
            {
                if (allocationDataDirectory is null) throw new PlatformNotSupportedException("Required native private profile storage is unavailable.");
                var actual = await RuleDesktopProfileCatalog.SelectExistingOnConfiguredPlatformAsync(
                    allocationDataDirectory, explicitProfileId, CancellationToken.None).ConfigureAwait(false);
                await RuleDesktopProfileRoutingObservation.RequireExistingOnConfiguredPlatformAsync(actual.PrivateRulesRoot,
                    actual.Binding, actual.AuthorityGeneration, nativeFactory(null) ?? throw new InvalidOperationException("Native backing unavailable."),
                    CancellationToken.None).ConfigureAwait(false);
                return RetainSelection(actual, "The existing profile is ready to open. No profile data was replaced.");
            }
            catch (Exception error) { return Held(error); }
        }, cancellationToken);

    private void ClearSelection() { lock (gate) { latest = null; selected = null; retainedPreparationFailure = null; } }
    private ExplicitProfileStartupPreparation RetainSelection(RuleDesktopProfileSelection actual, string detail)
    {
        var result = new ExplicitProfileStartupPreparation(ExplicitProfileStartupDisposition.PreparedRouting,
            actual.Binding.ProfileFingerprint, detail + " Profile " + actual.Binding.ProfileFingerprint[..12] + ".", null);
        lock (gate)
        {
            if (closing || transferred) return new(ExplicitProfileStartupDisposition.Held, null,
                "Preparation settled during close. Existing workspace and profile data were preserved; no provider was opened.", null);
            selected = actual; latest = result; return result;
        }
    }
    private ExplicitProfileStartupPreparation Held(Exception error)
    {
        // Keep the exact earliest producer/cleanup exception returned by the
        // catalog/enrollment owner; public path-free data exposes only its type.
        Exception first; lock (gate) first = retainedPreparationFailure ??= error;
        return new(first is PlatformNotSupportedException ? ExplicitProfileStartupDisposition.Unsupported : ExplicitProfileStartupDisposition.Held,
            null, "This profile could not be prepared. Your current workspace and existing profile data were preserved. Any partial creation is kept for recovery and cannot be opened here. Restore is unavailable from this screen.", first.GetType().Name);
    }

    public Task<ServiceProvider> CreateProviderAsync(ExplicitProfileStartupPreparation? exactPreparedSelection, CancellationToken cancellationToken)
    {
        if (!Dispatcher.UIThread.CheckAccess()) throw new InvalidOperationException("Live profile provider creation requires the UI thread.");
        return AdmitAsync(async () =>
        {
            RuleDesktopProfileSelection? exact;
            lock (gate)
            {
                if (closing || transferred) throw new InvalidOperationException("Profile provider handoff is closed.");
                if (exactPreparedSelection is not null && (!ReferenceEquals(latest, exactPreparedSelection) ||
                    selected is null || latest.Disposition != ExplicitProfileStartupDisposition.PreparedRouting))
                    throw new InvalidOperationException("Only the exact retained preparation may open a profile.");
                exact = exactPreparedSelection is null ? null : selected;
            }
            ServiceProvider? provider = null; Exception? first = null;
            AppCompositionRoot.SelectedProfileConstructionCustody? construction = null;
            if (exact is not null)
            {
                lock (gate)
                {
                    if (selectedConstruction is not null)
                        throw new InvalidOperationException("This startup already retains a selected construction.");
                    construction = new AppCompositionRoot.SelectedProfileConstructionCustody();
                    selectedConstruction = construction; // one actual slot before factory/header/DI callbacks
                }
            }
            try
            {
                if (!Dispatcher.UIThread.CheckAccess()) throw new InvalidOperationException("Provider handoff lost its UI thread.");
                var paths = exact is null ? platform.Actual.Paths : new AppDataPaths(Path.Combine(exact.ProfileDirectory, "config"),
                    Path.GetDirectoryName(exact.Options.DatabasePath)!, Path.Combine(exact.ProfileDirectory, "cache"), Path.Combine(exact.ProfileDirectory, "logs"));
                var actualPlatform = new ExplicitProfilePlatformServices(platform, paths);
                provider = exact is null ? AppCompositionRoot.Build(platformServices: actualPlatform, liveUiPresentationActor: true, applicationExtent: applicationExtent) :
                    await AppCompositionRoot.BuildForSelectedProfileAsync(exact, actualPlatform, nativeFactory,
                        construction!, cancellationToken, liveUiPresentationActor: true, applicationExtent: applicationExtent);

                if (!ReferenceEquals(provider.GetRequiredService<IPlatformServices>(), actualPlatform))
                    throw new InvalidOperationException("The provider did not retain the exact platform owner.");
                // No native/UI callback between final close admission and this
                // transfer. The App publisher captures this exact provider even
                // if a later Main/announcement callback starts shutdown.
                lock (gate)
                {
                    if (closing || transferred) throw new InvalidOperationException("Provider handoff was superseded.");
                    construction?.TransferActualProvider(provider);
                    transferred = true;
                    admissionDrain ??= admission.CloseAdmission();
                }
                return provider;
            }
            catch (Exception error)
            {
                first = error;
                lock (gate) { closing = true; admissionDrain ??= admission.CloseAdmission(); }
            }
            finally
            {
                if (first is not null)
                {
                    if (construction is not null)
                    {
                        // A failed factory may return no provider while its exact
                        // partial composition remains held. Its actual retirement
                        // must join before the shared native platform is released.
                        try { await JoinSelectedConstructionThenReleasePlatformAsync(construction); }
                        catch (Exception error) { first ??= error; }
                    }
                    else
                    {
                        if (provider is not null) try { await provider.DisposeAsync(); } catch (Exception error) { first ??= error; }
                        try { await platform.JoinReleaseAsync(); } catch (Exception error) { first ??= error; }
                    }
                }
            }
            ExceptionDispatchInfo.Capture(first!).Throw(); throw new InvalidOperationException("Provider handoff remains held.");
        }, cancellationToken);
    }

    private Task<T> AdmitAsync<T>(Func<Task<T>> producer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var flight = new Flight(this, result.Task);
        Predicate<Flight> removable = static prior => prior.Actual is { IsCompleted: true } &&
            prior.Result.IsCompleted && !prior.SetupUncertain;
        lock (gate)
        {
            if (closing || transferred) throw new InvalidOperationException("Profile startup is closed to new work.");
            // Prepare list storage before reservation. A full refusal changes
            // no accepted-flight, selection, error or producer state.
            flights.EnsureCapacity(checked(flights.Count + 1));
            if (!admission.TryReserve(out var reservation))
                throw new InvalidOperationException("Profile startup has reached its current work limit. No new work was started; retry after admitted work settles.");
            flight.Reservation = reservation;
            flights.RemoveAll(removable);
            Task actual;
            try { actual = RunAsync(); flight.Actual = actual; }
            catch (Exception original)
            {
                // This invocation returned no Task. Only this path may abandon.
                flight.Failure = original;
                try { reservation.AbandonBeforeTask(); }
                catch (Exception setup)
                {
                    flight.SetupUncertain = true;
                    firstAdmissionSetupFault ??= setup; flights.Add(flight);
                }
                throw;
            }
            flights.Add(flight);
            // Launch is still held. The exact whole Task is stored and bound
            // before any continuation can reach the product gate or callbacks.
            try { reservation.Bind(actual); }
            catch (Exception setup)
            {
                // Keep the accepted result and exact running Task. Registration
                // failure neither abandons custody nor becomes its body outcome.
                flight.SetupUncertain = true;
                firstAdmissionSetupFault ??= setup;
            }
        }
        launch.TrySetResult(true); // outside the product gate, after exact binding
        return result.Task;
        async Task RunAsync()
        {
            // Start-only barrier, never a completion/drain substitute. Preserve
            // the original later turn and caller synchronization context.
            await launch.Task;
            await Task.Yield(); bool acquired = false; Exception? first = null;
            var previous = currentFlight.Value; currentFlight.Value = flight;
            lock (gate) flight.Live = true;
            try
            {
                await operationGate.WaitAsync(CancellationToken.None); acquired = true;
                lock (gate) if (closing || transferred) throw new InvalidOperationException("Queued profile startup was superseded before producer admission.");
                var value = await producer(); result.TrySetResult(value);
            }
            catch (Exception error)
            {
                first = error; lock (gate) firstFault ??= error;
                result.TrySetException(error); _ = result.Task.Exception;
            }
            finally
            {
                if (acquired) try { operationGate.Release(); } catch (Exception error) { first ??= error; lock (gate) firstFault ??= error; }
                lock (gate) { flight.Live = false; flight.Failure = first; }
                currentFlight.Value = previous;
            }
        }
    }
    public void PreventNewAdmissions()
    {
        lock (gate)
        {
            closing = true; latest = null; selected = null;
            admissionDrain ??= admission.CloseAdmission();
        }
    }
    private void RequireNotCurrentStartupProducer()
    {
        lock (gate)
            if (currentFlight.Value is { Live: true } current && ReferenceEquals(current.Owner, this) && flights.Contains(current))
                throw new InvalidOperationException("A startup producer cannot join or close its own admitted flight.");
    }

    public async Task JoinAdmittedAsync()
    {
        RequireNotCurrentStartupProducer();
        Flight[] captured; Task? closedDrain;
        lock (gate)
        {
            captured = flights.ToArray();
            // Open Join keeps its existing snapshot contract and never seals
            // admission. Actual close uses Core's one permanent settlement Task.
            closedDrain = closing || transferred ? (admissionDrain ??= admission.CloseAdmission()) : null;
        }
        Exception? first = null;
        foreach (var flight in captured)
        {
            Exception? actualFailure = null;
            if (flight.Actual is { } actual)
                try { await actual.ConfigureAwait(false); } catch (Exception error) { actualFailure = error; }
            // Original per-flight failure preceded its Actual error; snapshot
            // insertion order preceded the chronological session fallback.
            lock (gate) first ??= flight.Failure;
            first ??= actualFailure;
            RecoverSetupAtQuiescentJoin(flight);
        }
        if (closedDrain is not null)
        {
            // Unknown setup holds this drain. An error/result or Live=false is
            // never permission to retire the dependent physical platform.
            await closedDrain.ConfigureAwait(false);
            lock (gate)
                foreach (var flight in captured) flight.SetupUncertain = false;
        }
        lock (gate) { first ??= firstFault; first ??= firstAdmissionSetupFault; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private void RecoverSetupAtQuiescentJoin(Flight flight)
    {
        lock (gate)
        {
            if (!flight.SetupUncertain) return;
            try
            {
                if (flight.Actual is { } actual)
                {
                    if (!actual.IsCompleted) return;
                    flight.Reservation.Bind(actual); // same Task, no producer retry
                }
                else
                {
                    // Only the retained genuine before-Task invocation failure
                    // has no Actual. Retry its idempotent canonical abandonment.
                    flight.Reservation.AbandonBeforeTask();
                }
                flight.SetupUncertain = false;
            }
            catch (Exception setup)
            {
                firstAdmissionSetupFault ??= setup;
                // Do not interpret a refusal message as settlement. Only a
                // later successful Bind/abandon or the closed Core drain proves it.
            }
        }
    }
    public ValueTask DisposeAsync()
    {
        RequireNotCurrentStartupProducer();
        lock (gate)
        {
            if (close is null)
            {
                closing = true; latest = null; selected = null;
                admissionDrain ??= admission.CloseAdmission();
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously); close = completion.Task;
                actualClose = RetireAsync(completion);
            }
            return new(JoinCloseAsync(close));
        }
    }
    private async Task JoinCloseAsync(Task completion)
    {
        Exception? first = null;
        try { await completion.ConfigureAwait(false); } catch (Exception error) { first = error; }
        Task? actual; lock (gate) actual = actualClose;
        if (actual is not null) try { await actual.ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private async Task JoinSelectedConstructionThenReleasePlatformAsync(
        AppCompositionRoot.SelectedProfileConstructionCustody actual)
    {
        // Sequential actual joins express the dependency. A construction fault
        // cannot be translated into nominal permission to release its platform.
        await actual.DisposeAsync().ConfigureAwait(false);
        await platform.JoinReleaseAsync().ConfigureAwait(false);
    }

    private async Task RetireAsync(TaskCompletionSource<bool> completion)
    {
        await Task.Yield(); Exception? first = null;
        try { await JoinAdmittedAsync().ConfigureAwait(false); } catch (Exception error) { first = error; }
        bool handed; AppCompositionRoot.SelectedProfileConstructionCustody? construction;
        lock (gate) { handed = transferred; construction = selectedConstruction; }
        if (!handed)
            try
            {
                if (construction is not null) await JoinSelectedConstructionThenReleasePlatformAsync(construction).ConfigureAwait(false);
                else await platform.JoinReleaseAsync().ConfigureAwait(false);
            }
            catch (Exception error) { first ??= error; }
        if (first is null) completion.TrySetResult(true); else { completion.TrySetException(first); _ = completion.Task.Exception; }
    }
}

