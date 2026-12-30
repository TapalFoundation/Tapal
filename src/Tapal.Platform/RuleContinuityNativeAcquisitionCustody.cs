using Tapal.Core.Contracts;

namespace Tapal.Platform;

// Resource custody only. Neither a binding nor this registry grants continuity,
// creation, restoration or effect authority. Reserve before desktop acquisition.
internal sealed class RuleContinuityNativeAcquisitionCustody : IAsyncDisposable
{
    private const int MaximumAcquisitions = 64;
    private static readonly object RegistryGate = new();
    private static readonly AsyncLocal<RuleContinuityNativeAcquisitionCustody?> CurrentAcquisition = new();
    private static readonly HashSet<RuleContinuityNativeAcquisitionCustody> Registry = new();
    private readonly TaskCompletionSource<RuleContinuityNativeLease> acquisition =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object gate = new();
    private readonly RuleContinuityProfileBinding binding;
    private readonly IRuleFreshProfileCreationIssuer? issuer;
    private readonly CancellationToken token;
    private readonly TaskCompletionSource<bool> factorySettled =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> physicalRetirementCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool factoryStarted;
    private Task? physicalRetirement;

    private RulesContinuityDesktopExclusion? exclusion;
    private RuleContinuityNativeLeaseOwner? native;
    private Task? actualFactory;
    private RuleContinuityNativeAcquisitionCustody? previousAcquisition;
    private Task? actualFailedRetirement;
    private Task? actualPhysicalRetirement;
    private readonly TaskCompletionSource<bool> failedRetirementCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? failedRetirement;
    private Exception? firstBodyFailure;
    private Exception? firstRetirementFailure;

    private RuleContinuityNativeAcquisitionCustody(RuleContinuityProfileBinding binding,
        IRuleFreshProfileCreationIssuer? issuer, CancellationToken token)
    { this.binding = binding; this.issuer = issuer; this.token = token; }

    internal static RuleContinuityNativeAcquisitionCustody Reserve(
        RuleContinuityProfileBinding binding, IRuleFreshProfileCreationIssuer? issuer,
        CancellationToken token)
    {
        // All promises and registry capacity are memory-only, before the first
        // lock/keychain/identity factory. Failure cannot detach an actual owner.
        RuleContinuityNativeLeaseOwner.RequireBinding(binding);
        var custody = new RuleContinuityNativeAcquisitionCustody(binding, issuer, token);
        lock (RegistryGate)
        {
            token.ThrowIfCancellationRequested();
            if (Registry.Count >= MaximumAcquisitions)
                throw new InvalidOperationException("Rules native acquisition custody is full.");
            Registry.Add(custody);
        }
        return custody;
    }

    internal Task<RuleContinuityNativeLease> AcquireAsync()
    {
        var start = false;
        lock (gate)
        {
            if (physicalRetirement is not null)
                throw new InvalidOperationException("Rules native acquisition is closing.");
            if (!factoryStarted) { factoryStarted = true; start = true; }
        }
        if (start) actualFactory = AcquireActualAsync(binding, issuer, token);
        return acquisition.Task;
    }

    public ValueTask DisposeAsync()
    {
        for (var current = CurrentAcquisition.Value; current is not null; current = current.previousAcquisition)
            if (ReferenceEquals(current, this) && !factorySettled.Task.IsCompleted)
                throw new InvalidOperationException("Rules acquisition close cannot wait for its own factory.");
        native?.RequireNotCurrentNativeProducer();
        var start = false;
        lock (gate)
        {
            if (physicalRetirement is null)
            {
                physicalRetirement = physicalRetirementCompletion.Task;
                if (!factoryStarted) factorySettled.TrySetResult(true);
                start = true;
            }
        }
        if (start) actualPhysicalRetirement = RetireExternalActualAsync();
        return new(physicalRetirement);
    }

    private async Task RetireExternalActualAsync()
    {
        try
        {
            await factorySettled.Task.ConfigureAwait(false);
            // This is the genuine cached factory/physical close, independent of
            // the first acquisition body error reported by AcquireAsync.
            await RetireFailedAcquisitionAsync().ConfigureAwait(false);
            if (firstRetirementFailure is { } failure) throw failure;
            physicalRetirementCompletion.TrySetResult(true);
        }
        catch (Exception error)
        {
            firstRetirementFailure ??= error;
            physicalRetirementCompletion.TrySetException(firstRetirementFailure);
        }
    }

    internal void AttachActualExclusion(RulesContinuityDesktopExclusion actual)
    {
        lock (gate)
        {
            if (exclusion is not null || native is not null || failedRetirement is not null)
                throw new InvalidOperationException("Rules acquisition already owns its exclusion.");
            exclusion = actual;
        }
    }

    private async Task AcquireActualAsync(RuleContinuityProfileBinding binding,
        IRuleFreshProfileCreationIssuer? issuer, CancellationToken token)
    {
        var previous = CurrentAcquisition.Value;
        previousAcquisition = previous;
        try
        {
            CurrentAcquisition.Value = this;
            var actualExclusion = await RulesContinuityDesktopExclusion.AcquireAsync(
                binding, token, this).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // Constructors below are memory-only. Adopt the exact partially
            // built lease before any OS initialization or callback can run.
            native = OperatingSystem.IsMacOS()
                ? new MacRulesContinuityNativeLease(binding, issuer, actualExclusion)
                : new WindowsRulesContinuityNativeLease(binding, issuer, actualExclusion);
            native.AttachDesktopAcquisitionCustody(this);
            if (native is MacRulesContinuityNativeLease mac) mac.InitializeNative();
            else ((WindowsRulesContinuityNativeLease)native).InitializeNative();
            token.ThrowIfCancellationRequested();
            acquisition.TrySetResult(native);
        }
        catch (Exception error)
        {
            firstBodyFailure ??= error;
            native?.RecordNativeAcquisitionFailure(error);
            try { await RetireFailedAcquisitionAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { firstRetirementFailure ??= cleanup; }
            // Cleanup B remains in this strong owner independently; its failure
            // never replaces the actual acquisition A presented to the caller.
            acquisition.TrySetException(firstBodyFailure!);
        }
        finally
        {
            try { CurrentAcquisition.Value = previous; }
            catch (Exception retirement) { firstRetirementFailure ??= retirement; }
            finally { factorySettled.TrySetResult(true); }
        }
    }

    private Task RetireFailedAcquisitionAsync()
    {
        TaskCompletionSource<bool>? start = null;
        Task retained;
        lock (gate)
        {
            if (failedRetirement is null)
            {
                start = failedRetirementCompletion;
                failedRetirement = start.Task;
            }
            retained = failedRetirement;
        }
        if (start is not null) actualFailedRetirement = RetireFailedActualAsync(start);
        return ObserveFailedRetirementAsync(retained);
    }

    private async Task ObserveFailedRetirementAsync(Task actual)
    {
        try { await actual.ConfigureAwait(false); }
        catch (Exception error) { firstRetirementFailure ??= error; }
    }

    private async Task RetireFailedActualAsync(TaskCompletionSource<bool> completion)
    {
        try
        {
            if (native is { } actualNative)
                await actualNative.ClosePhysicalAsync().ConfigureAwait(false);
            else if (exclusion is { } actualExclusion)
            {
                await actualExclusion.DisposeAsync().ConfigureAwait(false);
                ConfirmExclusionOnlyRetirement(actualExclusion);
            }
            else
            {
                // No exclusion was produced: the retained factory has finished
                // its body and no native/helper resource can have been admitted.
                lock (RegistryGate) Registry.Remove(this);
            }
            completion.TrySetResult(true);
        }
        catch (Exception error)
        {
            firstRetirementFailure ??= error;
            completion.TrySetException(error);
        }
    }

    internal void ConfirmActualNativeRetirement(RuleContinuityNativeLeaseOwner actual)
    {
        lock (gate)
        {
            if (!ReferenceEquals(native, actual))
                throw new InvalidOperationException("Rules physical native retirement has no acquisition owner.");
            // Called only after this concrete owner's helper and lower exclusion
            // retirement tasks have actually succeeded; no caller acknowledgement.
            native = null;
            exclusion = null;
        }
        lock (RegistryGate) Registry.Remove(this);
    }

    private void ConfirmExclusionOnlyRetirement(RulesContinuityDesktopExclusion actual)
    {
        lock (gate)
        {
            if (native is not null || !ReferenceEquals(exclusion, actual))
                throw new InvalidOperationException("Rules exclusion retirement has no acquisition owner.");
            exclusion = null;
        }
        lock (RegistryGate) Registry.Remove(this);
    }
}

// The adapter/delegate is adopted before the real asynchronous factory. The
// encompassing Platform slot owns the one cached actual retirement attempt.
internal sealed class RuleContinuityNativeAsyncCleanup(Func<ValueTask> actualClose) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => actualClose();
}
