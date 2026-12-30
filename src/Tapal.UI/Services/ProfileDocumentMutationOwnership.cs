using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Innvt.Framework.Abstractions.Persistence;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Services;

// Only trusted composition installs actual privately issued domain participants.
// The ordinary unbound route calls the original producer directly.
public static class ProfileDocumentMutationOwnership
{
    private sealed record Binding(ProfileDocumentMutationBindings Scope, IProfileMutationParticipant Participant);
    private const int MaximumLiveScopes = 16;
    private const int MaximumPathsPerScope = 256;
    private static readonly object gate = new();
    private static readonly ConditionalWeakTable<object, Binding> owners = new();
    private static readonly Dictionary<string, (object Owner, Binding Binding)> paths = new(StringComparer.Ordinal);
    private static readonly HashSet<ProfileDocumentMutationBindings> scopes = new(ReferenceEqualityComparer.Instance);
    private static readonly ConditionalWeakTable<IPlatformServices, ConstructorBindings> constructors = new();
    private sealed class ConstructorBindings(ProfileMutationDomain domain, ProfileDocumentMutationBindings scope)
    {
        internal ProfileMutationDomain Domain => domain;
        internal ProfileDocumentMutationBindings Scope => scope;
        internal readonly Dictionary<Type, ProfileDocumentOwnerBinding> Actual = [];
    }

    public static void ConfigurePrivatePreferenceConstructors(IPlatformServices exactPlatform,
        ProfileMutationDomain domain, ProfileDocumentMutationBindings scope)
    {
        ArgumentNullException.ThrowIfNull(exactPlatform);
        if (!ReferenceEquals(scope.Domain, domain))
            throw new InvalidOperationException("The constructor bindings belong to another actual profile domain.");
        lock (gate)
        {
            scope.RequireBindingOpen();
            if (!scopes.Contains(scope)) throw new InvalidOperationException("The binding lifetime is unavailable.");
            if (constructors.TryGetValue(exactPlatform, out var prior))
            {
                if (!ReferenceEquals(prior.Domain, domain) || !ReferenceEquals(prior.Scope, scope))
                    throw new InvalidOperationException("The actual platform already has conflicting constructor bindings.");
                return;
            }
            constructors.Add(exactPlatform, new ConstructorBindings(domain, scope));
        }
    }

    internal static void BindConstructedPrivatePreference(IPlatformServices exactPlatform, object actualOwner)
    {
        lock (gate)
        {
            if (!constructors.TryGetValue(exactPlatform, out var configured)) return; // ordinary constructor route
            configured.Scope.RequireBindingOpen();
            var type = actualOwner.GetType();
            if (type != typeof(InboxModePreferenceService) && type != typeof(UndoSendWindowPreferenceService))
                throw new InvalidOperationException("The constructor registry does not admit this owner type.");
            if (configured.Actual.ContainsKey(type))
                throw new InvalidOperationException("The actual platform already owns this private preference instance.");
            var participant = configured.Domain.BindParticipant(actualOwner, ProfileMutationFamily.PrivateDocument);
            configured.Scope.BindOwner(actualOwner, participant);
            configured.Actual.Add(type, new ProfileDocumentOwnerBinding(actualOwner, participant));
        }
    }

    public static IReadOnlyList<ProfileDocumentOwnerBinding> GetActualPrivatePreferenceOwners(IPlatformServices exactPlatform,
        ProfileDocumentMutationBindings scope)
    {
        lock (gate)
        {
            scope.RequireBindingOpen();
            if (!constructors.TryGetValue(exactPlatform, out var configured) || !ReferenceEquals(configured.Scope, scope) ||
                configured.Actual.Count != 2)
                throw new InvalidOperationException("Both actual private preference constructors have not been bound.");
            foreach (var value in configured.Actual.Values)
                configured.Domain.RequireOwnParticipant(value.Participant, value.ActualOwner);
            return Array.AsReadOnly(configured.Actual.Values.ToArray());
        }
    }

    public static InboxModePreferenceService GetActualInboxModePreferenceOwner(IPlatformServices exactPlatform)
        => (InboxModePreferenceService)GetActualConstructedPreference(exactPlatform, typeof(InboxModePreferenceService),
            () => new InboxModePreferenceService(exactPlatform));

    public static UndoSendWindowPreferenceService GetActualUndoSendWindowPreferenceOwner(IPlatformServices exactPlatform)
        => (UndoSendWindowPreferenceService)GetActualConstructedPreference(exactPlatform, typeof(UndoSendWindowPreferenceService),
            () => new UndoSendWindowPreferenceService(exactPlatform));

    private static object GetActualConstructedPreference(IPlatformServices exactPlatform, Type exactType,
        Func<object> ordinaryConstructor)
    {
        ArgumentNullException.ThrowIfNull(exactPlatform);
        lock (gate)
        {
            if (!constructors.TryGetValue(exactPlatform, out var configured)) return ordinaryConstructor();
            configured.Scope.RequireBindingOpen();
            if (!configured.Actual.TryGetValue(exactType, out var binding))
                throw new InvalidOperationException("The actual private preference owner has not been composed.");
            configured.Domain.RequireOwnParticipant(binding.Participant, binding.ActualOwner);
            return binding.ActualOwner; // exact closed binding never becomes an ordinary fallback
        }
    }

    public static ProfileDocumentMutationBindings CreateBindings(ProfileMutationDomain actualDomain)
    {
        ArgumentNullException.ThrowIfNull(actualDomain);
        lock (gate)
        {
            if (scopes.Count >= MaximumLiveScopes)
                throw new InvalidOperationException("The profile document binding budget is full.");
            var scope = new ProfileDocumentMutationBindings(actualDomain);
            scopes.Add(scope);
            return scope;
        }
    }

    internal static void BindOwner(ProfileDocumentMutationBindings scope, object actualOwner,
        IProfileMutationParticipant participant)
    {
        ArgumentNullException.ThrowIfNull(actualOwner);
        scope.Domain.RequireOwnParticipant(participant, actualOwner);
        lock (gate)
        {
            scope.RequireBindingOpen();
            if (!scopes.Contains(scope)) throw new InvalidOperationException("The binding lifetime is unavailable.");
            if (owners.TryGetValue(actualOwner, out _))
                throw new InvalidOperationException("The actual document owner is already configured.");
            if (scope.BoundOwnerCount >= MaximumPathsPerScope)
                throw new InvalidOperationException("The profile document owner budget is full.");
            owners.Add(actualOwner, new Binding(scope, participant));
            scope.BoundOwnerCount++;
        }
    }

    internal static void BindPath(object actualOwner, string actualPath)
    {
        var canonical = Path.GetFullPath(actualPath);
        lock (gate)
        {
            if (!owners.TryGetValue(actualOwner, out var binding))
                throw new InvalidOperationException("The document owner has no actual profile participant.");
            binding.Scope.RequireBindingOpen();
            binding.Scope.Domain.RequireOwnParticipant(binding.Participant, actualOwner);
            if (paths.TryGetValue(canonical, out var other))
            {
                if (!ReferenceEquals(other.Owner, actualOwner) || !ReferenceEquals(other.Binding, binding))
                    throw new InvalidOperationException("Two configured document owners claim the same file.");
                return;
            }
            if (paths.Values.Count(value => ReferenceEquals(value.Binding.Scope, binding.Scope)) >= MaximumPathsPerScope)
                throw new InvalidOperationException("The profile document path budget is full.");
            paths.Add(canonical, (actualOwner, binding));
        }
    }

    internal static void RequireExactBinding(ProfileMutationDomain domain, object actualOwner,
        IProfileMutationParticipant participant)
    {
        lock (gate)
        {
            domain.RequireOwnParticipant(participant, actualOwner);
            if (!owners.TryGetValue(actualOwner, out var binding) ||
                !ReferenceEquals(binding.Scope.Domain, domain) || !ReferenceEquals(binding.Participant, participant))
                throw new InvalidOperationException("The actual document owner has no matching binding lifetime.");
            binding.Scope.RequireBindingOpen();
        }
    }

    internal static void RetireBindingsAfterDomainClose(ProfileDocumentMutationBindings scope)
    {
        // Called only after the exact real domain close task successfully joined
        // all writer/read/physical debts. Failure leaves every path retained.
        lock (gate)
        {
            foreach (var path in paths.Where(pair => ReferenceEquals(pair.Value.Binding.Scope, scope))
                         .Select(pair => pair.Key).ToArray())
                paths.Remove(path);
            scopes.Remove(scope);
            // Keep the weak owner -> old participant entry. An old instance
            // continues to reach its closed issuer and cannot become unbound.
        }
    }

    internal static ProfileMutationDomain? GetActualRetirementDomain(object actualOwner)
    {
        lock (gate)
        {
            if (!owners.TryGetValue(actualOwner, out var binding)) return null;
            binding.Scope.Domain.RequireOwnParticipant(binding.Participant, actualOwner);
            return binding.Scope.Domain; // exact issued identity for upward-close refusal only
        }
    }

    internal static IProfileMutationWriter? Reserve(object actualOwner)
    {
        lock (gate)
        {
            if (!owners.TryGetValue(actualOwner, out var binding)) return null;
            // The private domain owns admission closure and permits only genuine
            // children of an already admitted live producer during drain.
            ProfileMutationDomain.RequireConfiguredParticipant(binding.Participant, actualOwner);
            return binding.Participant.ReserveWriter();
        }
    }

    internal static IProfileMutationParticipant? RequirePathParticipant(string actualPath, object? exactCaller)
    {
        lock (gate)
        {
            if (paths.TryGetValue(Path.GetFullPath(actualPath), out var registered) &&
                !ReferenceEquals(registered.Owner, exactCaller))
                throw new InvalidOperationException("A selected document path requires its exact configured caller.");
            if (exactCaller is null || !owners.TryGetValue(exactCaller, out var binding)) return null;
            ProfileMutationDomain.RequireConfiguredParticipant(binding.Participant, exactCaller);
            return binding.Participant;
        }
    }

    internal static IProfileMutationWriter? ReservePath(string actualPath, object? exactCaller)
    {
        lock (gate)
        {
            if (paths.TryGetValue(Path.GetFullPath(actualPath), out var registered) &&
                !ReferenceEquals(registered.Owner, exactCaller))
                throw new InvalidOperationException("A selected document path requires its exact configured caller.");
            // A path transports the configured identity; it never issues a
            // ticket to an arbitrary caller that merely knows the filename.
            return exactCaller is null ? null : Reserve(exactCaller);
        }
    }

    internal static Task<ProfileOwnedDatabaseLease> AcquireDocumentLifecycleAsync(string path,
        object exactOwner, CancellationToken token, bool requireNewLock = false,
        ProfileOwnedDatabaseLease.FreshDocumentLockObservation? freshLockObservation = null,
        bool requireExistingParent = false)
    {
        var participant = RequirePathParticipant(path, exactOwner);
        // This exact current operation's physical loan must retire before its
        // lower descriptor can release. The null ordinary route remains the
        // original LocalDatabaseLease acquisition and disposal behavior.
        var dependencies = participant is null ? null : ProfileMutationDomain.CurrentPhysicalResources;
        return ProfileOwnedDatabaseLease.AcquireOptionalAsync(path, participant, exactOwner, token,
            innerPhysicalResources: dependencies, requireNewLock: requireNewLock, freshLockObservation: freshLockObservation,
            requireExistingParent: requireExistingParent);
    }

    public static Task<T> RunAsync<T>(object actualOwner, Func<Task<T>> actualProducer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualProducer);
        var intent = Reserve(actualOwner); // retained before actual producer invocation
        return intent is null ? actualProducer() : StartOwnedAsync(intent, actualProducer, cancellationToken);
    }

    public static Task RunAsync(object actualOwner, Func<Task> actualProducer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualProducer);
        Func<Task<bool>> adapter = async () => { await actualProducer().ConfigureAwait(false); return true; };
        var intent = Reserve(actualOwner);
        if (intent is null) return actualProducer();
        return StartOwnedAsync(intent, adapter, cancellationToken);
    }

    internal static Task<T> RunPathAsync<T>(string path, object? exactCaller, Func<Task<T>> actualProducer,
        CancellationToken cancellationToken)
    {
        var intent = ReservePath(path, exactCaller);
        return intent is null ? actualProducer() : StartOwnedAsync(intent, actualProducer, cancellationToken);
    }

    internal static Task RunPathAsync(string path, object? exactCaller, Func<Task> actualProducer,
        CancellationToken cancellationToken)
    {
        Func<Task<bool>> adapter = async () => { await actualProducer().ConfigureAwait(false); return true; };
        var intent = ReservePath(path, exactCaller);
        return intent is null ? actualProducer() : StartOwnedAsync(intent, adapter, cancellationToken);
    }

    // Managed observations of this ORIGINAL sequence only. Neither these facts
    // nor the exact writer reference authenticate a native unlock/durable close.
    internal sealed class MutationSettlement
    {
        internal bool KnownOrdinaryUnbound;
        internal IProfileMutationWriter? ActualWriter;
        internal Task? ActualOriginalOperationTask;
        internal Task? ActualActivationTask, ActualProducerTask, ActualDrainTask;
        internal ValueTask? ActualDisposeOperation;
        internal bool ProducerReturned, DrainReturned, DisposeReturned, Completed;
        internal Exception? BodyFailure, DrainFailure, DisposeFailure, FirstReturnedFailure;
        internal bool ManagedRetirementReturned => Completed && DrainReturned && DisposeReturned;
        internal bool ManagedWriterRetirementConfirmed => ManagedRetirementReturned &&
            DrainFailure is null && DisposeFailure is null && ActualWriter is { } writer &&
            writer.Settlement.IsCompleted && writer.RetirementFailures.Count == 0;
    }

    internal static Task<T> RunObservedAsync<T>(object actualOwner, Func<Task<T>> actualProducer,
        CancellationToken cancellationToken, MutationSettlement settlement)
    {
        ArgumentNullException.ThrowIfNull(actualProducer);
        ArgumentNullException.ThrowIfNull(settlement);
        var intent = Reserve(actualOwner) ??
            throw new InvalidOperationException("The retained document operation has no configured original writer.");
        return StartOwnedAsync(intent, actualProducer, cancellationToken, settlement);
    }

    internal static Task RunObservedAsync(object actualOwner, Func<Task> actualProducer,
        CancellationToken cancellationToken, MutationSettlement settlement)
    {
        ArgumentNullException.ThrowIfNull(actualProducer);
        ArgumentNullException.ThrowIfNull(settlement);
        Func<Task<bool>> adapter = async () => { await actualProducer().ConfigureAwait(false); return true; };
        return RunObservedAsync(actualOwner, adapter, cancellationToken, settlement);
    }

    // Observe the SAME original writer when configured. Ordinary unbound
    // callers still invoke their original producer; absence of a writer is not
    // manufactured profile/physical-retirement confirmation.
    internal static Task RunOptionalObservedAsync(object actualOwner, Func<Task> actualProducer,
        CancellationToken cancellationToken, MutationSettlement settlement)
    {
        ArgumentNullException.ThrowIfNull(actualProducer);
        ArgumentNullException.ThrowIfNull(settlement);
        Func<Task<bool>> adapter = async () => { await actualProducer().ConfigureAwait(false); return true; };
        var intent = Reserve(actualOwner);
        if (intent is null)
        {
            settlement.KnownOrdinaryUnbound = true; // Only the actual lookup returned absent.
            return actualProducer();
        }
        return StartOwnedAsync(intent, adapter, cancellationToken, settlement);
    }

    internal static Task<T> RunOptionalObservedAsync<T>(object actualOwner, Func<Task<T>> actualProducer,
        CancellationToken cancellationToken, MutationSettlement settlement)
    {
        ArgumentNullException.ThrowIfNull(actualProducer);
        ArgumentNullException.ThrowIfNull(settlement);
        var intent = Reserve(actualOwner);
        if (intent is null)
        {
            settlement.KnownOrdinaryUnbound = true; // Only the actual lookup returned absent.
            return actualProducer();
        }
        return StartOwnedAsync(intent, actualProducer, cancellationToken, settlement);
    }

    // The one original product-participant enrollment of a retained Core
    // conditional operation. Caller retains operation and settlement BEFORE
    // entry, including every failed original producer/close/outer admission.
    // No UI callbacks, storage queue or document retry are created here.
    internal static async Task<TResult> RunConditionalDocumentOperationAsync<TResult>(
        object? actualOwner, IOriginalDocumentOperation<TResult> operation,
        MutationSettlement settlement) where TResult : class
    {
        TResult? returned = null; Exception? first = null; var entered = false;
        async Task ProduceAndCloseAsync()
        {
            entered = true;
            try
            {
                var actualStart = operation.StartAsync(CancellationToken.None);
                settlement.ActualOriginalOperationTask = actualStart;
                returned = await actualStart.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; }
            finally
            {
                try { await operation.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
            }
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
        try
        {
            var owner = actualOwner ?? throw new InvalidOperationException("Recovery has no actual configured owner.");
            await ProfileDocumentMutationOwnership.RunObservedAsync(owner, ProduceAndCloseAsync,
                CancellationToken.None, settlement);
        }
        catch (Exception error) { first ??= error; }
        finally
        {
            // A refused outer admission did not enter a physical producer. Close
            // its actual memory reservation, without inventing writer settlement.
            if (!entered)
                try { await operation.DisposeAsync(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
        }
        if (first is null && !settlement.ManagedRetirementReturned)
            first = new InvalidOperationException("The original recovery writer retirement remains unconfirmed.");
        if (first is not null)
        {
            // Retain operation AND full original body/drain/dispose observations.
            // A normal task return, or cleanup B hidden behind A, is not durability.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
        if (returned is null)
        {
            var missing = new InvalidOperationException("The original recovery operation returned no outcome.");
            throw missing;
        }
        return returned;
    }

    internal static Task RunPathObservedAsync(string actualPath, object exactCaller,
        Func<Task> actualProducer, CancellationToken cancellationToken, MutationSettlement settlement)
    {
        ArgumentNullException.ThrowIfNull(actualProducer);
        ArgumentNullException.ThrowIfNull(settlement);
        var intent = ReservePath(actualPath, exactCaller) ??
            throw new InvalidOperationException("The conditional document has no configured original writer.");
        Func<Task<bool>> adapter = async () => { await actualProducer().ConfigureAwait(false); return true; };
        return StartOwnedAsync(intent, adapter, cancellationToken, settlement);
    }

    private static Task<T> StartOwnedAsync<T>(IProfileMutationWriter intent,
        Func<Task<T>> actualProducer, CancellationToken cancellationToken, MutationSettlement? settlement = null)
    {
        if (settlement is not null) settlement.ActualWriter = intent;
        try { return RunOwnedAsync(intent, actualProducer, cancellationToken, settlement); }
        catch (Exception body)
        {
            // A failed async-runner admission cannot strand the synchronously
            // reserved inactive ticket. The private domain retains uncertain B.
            intent.RecordBodyFailure(body);
            if (settlement is not null) settlement.BodyFailure = body;
            try { intent.AbandonSynchronous(); }
            catch (Exception retirement) { intent.RecordRetirementFailure(retirement); }
            ExceptionDispatchInfo.Capture(body).Throw(); throw;
        }
    }

    private static async Task<T> RunOwnedAsync<T>(IProfileMutationWriter intent,
        Func<Task<T>> actualProducer, CancellationToken cancellationToken, MutationSettlement? settlement)
    {
        T result = default!;
        Exception? first = null;
        try
        {
            var actualActivation = intent.ActivateAsync(cancellationToken);
            if (settlement is not null) settlement.ActualActivationTask = actualActivation;
            await actualActivation.ConfigureAwait(false);
            // RunRetained registers a settlement before invoking the producer and
            // installs its exact synchronous execution in the producer's context.
            var actualProduction = intent.RunRetainedAsync(actualProducer, CancellationToken.None);
            if (settlement is not null) settlement.ActualProducerTask = actualProduction;
            result = await actualProduction.ConfigureAwait(false);
            if (settlement is not null) settlement.ProducerReturned = true;
        }
        catch (Exception error)
        {
            if (settlement is not null) settlement.BodyFailure = error;
            intent.RecordBodyFailure(error);
            var primary = intent.FirstFailure ?? error;
            first = error is LocalTaskCreateOutcomeException outcome && !ReferenceEquals(primary, error)
                ? new LocalTaskCreateOutcomeException(outcome.TaskId, outcome.CreationOperationId, outcome.Committed, primary)
                : primary;
        }
        try
        {
            var actualDrain = intent.DrainAsync();
            if (settlement is not null) settlement.ActualDrainTask = actualDrain;
            await actualDrain.ConfigureAwait(false);
            if (settlement is not null) settlement.DrainReturned = true;
        }
        catch (Exception error)
        {
            if (settlement is not null) settlement.DrainFailure = error;
            first ??= intent.FirstFailure ?? error; intent.RecordRetirementFailure(error);
        }
        try
        {
            var actualDispose = intent.DisposeAsync();
            if (settlement is not null) settlement.ActualDisposeOperation = actualDispose;
            await actualDispose.ConfigureAwait(false);
            if (settlement is not null) settlement.DisposeReturned = true;
        }
        catch (Exception error)
        {
            if (settlement is not null) settlement.DisposeFailure = error;
            first ??= intent.FirstFailure ?? error; intent.RecordRetirementFailure(error);
        }
        if (settlement is not null)
        { settlement.FirstReturnedFailure = first; settlement.Completed = true; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result; // preserve a genuine known result after confirmed physical retirement
    }

    internal static async Task RetireAsync(IProfileMutationWriter? intent, Exception? first)
    {
        if (intent is null) return;
        first = intent.FirstFailure ?? first;
        try { await intent.DrainAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; intent.RecordRetirementFailure(error); }
        try { await intent.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; intent.RecordRetirementFailure(error); }
        first ??= intent.FirstFailure;
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
}

public interface IProfileDocumentMutationBindingLifetime
{
    Task CloseProfileDocumentBindingsAsync();
}

public sealed class ProfileDocumentMutationBindings : IProfileDocumentMutationBindingLifetime
{
    internal ProfileMutationDomain Domain { get; }
    internal int BoundOwnerCount;
    private readonly object gate = new();
    private Task? close;
    internal ProfileDocumentMutationBindings(ProfileMutationDomain domain) => Domain = domain;

    public void BindOwner(object actualOwner, IProfileMutationParticipant actualParticipant)
        => ProfileDocumentMutationOwnership.BindOwner(this, actualOwner, actualParticipant);

    internal void RequireBindingOpen()
    {
        lock (gate)
            if (close is not null) throw new InvalidOperationException("The profile document binding lifetime is closing.");
    }

    public Task CloseProfileDocumentBindingsAsync()
    {
        Domain.RequireNotCurrentDomainProducer();
        TaskCompletionSource admitted;
        lock (gate)
        {
            if (close is not null) return close;
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            close = admitted.Task;
        }
        _ = CloseAsync(admitted);
        return admitted.Task;
    }

    private async Task CloseAsync(TaskCompletionSource completion)
    {
        try
        {
            await Domain.CloseProfileMutationDomainAsync().ConfigureAwait(false);
            ProfileDocumentMutationOwnership.RetireBindingsAfterDomainClose(this);
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
    }
}
