using Tapal.Core.Contracts;

namespace Tapal.Platform;

public sealed partial class ProfileTransferRestoreEnvelopeOwner
{
    private RetainedTypedInput? retainedTypedInput;

    // Trusted source-data ownership only. This route does not use an inert
    // summary as permission. The actual Session is held before its first effect,
    // and its validation producer fully settles before this operation returns.
    internal Task<RetainedTypedInput> ValidateAndRetainTypedInputAsync(
        ProfileTransferRestoreInputBudget budget, CancellationToken token) =>
        ValidateAndRetainTypedInputCoreAsync(null, budget, token);

    // Reached only by the genuine already-fenced Data target. Exact issuer
    // identity allows preparation under that existing owner, never target
    // creation from a summary or imported writing from a successful parse.
    internal Task<RetainedTypedInput> ValidateAndRetainTypedInputForTargetAsync(
        IRuleSupportedRestoreTargetIssuer actualIssuer,
        ProfileTransferRestoreInputBudget budget, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualIssuer);
        return ValidateAndRetainTypedInputCoreAsync(actualIssuer, budget, token);
    }
    private Task<RetainedTypedInput> ValidateAndRetainTypedInputCoreAsync(
        IRuleSupportedRestoreTargetIssuer? exactAdmittedIssuer,
        ProfileTransferRestoreInputBudget budget, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(budget); token.ThrowIfCancellationRequested();
        ProfileTransferRestoreInputSession.RequireNotCurrent(this);
        lock (gate)
        {
            if (closing || !ReferenceEquals(admittedIssuer, exactAdmittedIssuer) ||
                typedInput is not null || !source.OwnsRestoreOwner(this)) throw HeldInput();
            var charge = ProfileTransferRestoreInputSession.Preflight(this, source, budget, true);
            var actual = new ProfileTransferRestoreInputSession(this, source, budget, charge, true);
            var held = new RetainedTypedInput(this, actual);
            typedInput = actual; retainedTypedInput = held;
            var validation = actual.Start(token); // Actual producer/start are preheld by the Session.
            return CompleteRetainedValidationAsync(held, actual, validation);
        }
    }
    private async Task<RetainedTypedInput> CompleteRetainedValidationAsync(RetainedTypedInput held,
        ProfileTransferRestoreInputSession actual, Task<ProfileTransferRestoreInputSummary> validation)
    {
        await validation.ConfigureAwait(false);
        RequireRetainedInput(held, actual, false);
        actual.RequireSettledRetainedValidation();
        return held;
    }
    private void RequireRetainedInput(RetainedTypedInput exact,
        ProfileTransferRestoreInputSession actual, bool admittedChild)
    {
        lock (gate)
        {
            if (!ReferenceEquals(retainedTypedInput, exact) || !ReferenceEquals(typedInput, actual) ||
                !source.OwnsRestoreOwner(this) || !admittedChild && closing) throw HeldInput();
        }
    }
    private Task ConsumeRetainedInputOnceAsync(RetainedTypedInput exact, ProfileTransferRestoreInputSession actual,
        Func<ProfileTransferRestoreInputSession.OwnedConsumptionItem, CancellationToken, Task> sourceDataConsumer,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(sourceDataConsumer); token.ThrowIfCancellationRequested();
        ProfileTransferRestoreInputSession.RequireNotCurrent(this);
        lock (gate)
        {
            RequireRetainedInput(exact, actual, false);
            return actual.StartOwnedConsumption(sourceDataConsumer, token);
        }
    }
    internal void RequireActualRetainedConsumption(ProfileTransferRestoreInputSession actual)
    {
        lock (gate)
        {
            var held = retainedTypedInput ?? throw HeldInput();
            // A previously admitted finite child may finish after admission is
            // sealed. It never receives the enclosing target create/close task.
            RequireRetainedInput(held, actual, true);
        }
    }
    private ValueTask CloseRetainedInputAsync(RetainedTypedInput exact, ProfileTransferRestoreInputSession actual)
    {
        ProfileTransferRestoreInputSession.RequireNotCurrent(this);
        lock (gate)
        {
            if (!ReferenceEquals(retainedTypedInput, exact) || !ReferenceEquals(typedInput, actual)) throw HeldInput();
            // A true completed/failed owner close remains the same cached task,
            // even after the original source is physically retired.
            if (close is not null) return new(close);
            RequireRetainedInput(exact, actual, true);
            return DisposeAsync();
        }
    }

    // Privately retained exact operation. A fake instance/substitute Session,
    // summary, count, ACK or successful callback cannot satisfy owner's identity.
    internal sealed partial class RetainedTypedInput : IAsyncDisposable
    {
        private readonly ProfileTransferRestoreEnvelopeOwner owner;
        private readonly ProfileTransferRestoreInputSession actual;
        internal RetainedTypedInput(ProfileTransferRestoreEnvelopeOwner owner, ProfileTransferRestoreInputSession actual)
        { this.owner = owner; this.actual = actual; }
        internal ProfileTransferRestoreInputSummary Summary
        {
            get
            {
                owner.RequireRetainedInput(this, actual, false);
                return actual.BorrowSettledRetainedSummary(); // Inert; WholeRestorePrepared stays false.
            }
        }
        internal Task ConsumeOnceAsync(
            Func<ProfileTransferRestoreInputSession.OwnedConsumptionItem, CancellationToken, Task> sourceDataConsumer,
            CancellationToken token) => owner.ConsumeRetainedInputOnceAsync(this, actual, sourceDataConsumer, token);
        internal Task<ProfileTransferRestoreInputSession.ConfiguredImportPlan> PrepareConfiguredImportPlanAsync(CancellationToken token)
        {
            ProfileTransferRestoreInputSession.RequireNotCurrent(owner);
            lock (owner.gate)
            {
                owner.RequireRetainedInput(this, actual, false);
                return actual.StartConfiguredImportPlan(token);
            }
        }
        internal Task<ProfileTransferRestoreInputSession.PeerImportPlan> PreparePeerImportPlanAsync(CancellationToken token)
        {
            ProfileTransferRestoreInputSession.RequireNotCurrent(owner);
            lock (owner.gate)
            {
                owner.RequireRetainedInput(this, actual, false);
                return actual.StartPeerImportPlan(token);
            }
        }
        internal Task ConsumePeerImportOnceAsync(ProfileTransferRestoreInputSession.PeerImportPlan exactPlan,
            Func<ProfileTransferRestoreInputSession.OwnedConsumptionItem, CancellationToken, Task> consumer,
            CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(exactPlan); ArgumentNullException.ThrowIfNull(consumer);
            token.ThrowIfCancellationRequested(); ProfileTransferRestoreInputSession.RequireNotCurrent(owner);
            lock (owner.gate)
            {
                owner.RequireRetainedInput(this, actual, false);
                return actual.StartOwnedConsumption(consumer, token, exactPlan);
            }
        }
        public ValueTask DisposeAsync() => owner.CloseRetainedInputAsync(this, actual);
    }
}
