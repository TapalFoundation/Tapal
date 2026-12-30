using System.Runtime.ExceptionServices;

namespace Tapal.Platform;

public sealed partial class ProfileTransferRestoreEnvelopeOwner
{
    private ProfileTransferRestoreInputSession? typedInput;

    /// <summary>One explicit data-only typed validation under this actual live
    /// transferred input. Earlier claimed plaintext payloads are held, never
    /// silently reused. The result cannot create/write/complete a restore target.</summary>
    public Task<ProfileTransferRestoreInputSummary> ValidateTypedInputAsync(
        ProfileTransferRestoreInputBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(budget); cancellationToken.ThrowIfCancellationRequested();
        ProfileTransferRestoreInputSession.RequireNotCurrent(this);
        lock (gate)
        {
            if (closing || admittedIssuer is not null || typedInput is not null || !source.OwnsRestoreOwner(this)) throw HeldInput();
            // This exact capacity admission precedes the session, task, gates,
            // manifest-index arrays and all decoder/descriptor factories.
            var charge = ProfileTransferRestoreInputSession.Preflight(this, source, budget);
            var actual = new ProfileTransferRestoreInputSession(this, source, budget, charge);
            typedInput = actual;
            return actual.Start(cancellationToken);
        }
    }
    internal void RequireExactTypedInput(ProfileTransferRestoreInputSession exact)
    {
        lock (gate)
            if (!ReferenceEquals(typedInput, exact) || !source.OwnsRestoreOwner(this)) throw HeldInput();
    }
    private async Task JoinTypedInputBeforeSourceCloseAsync()
    {
        var actual = typedInput; if (actual is null) return;
        await actual.JoinProducerAsync().ConfigureAwait(false);
        // A-only producer failure is separate from actual physical retirement.
        // A cached B keeps original encrypted staging/key and every borrowed
        // buffer retained: the caller must not fall through to source Close.
        Exception? retiringFailure = null;
        try { await actual.RetireAsync().ConfigureAwait(false); }
        catch (Exception error) { retiringFailure = error; }
        // Preserve the earliest actual body A even when the independently
        // attempted physical retirement also has B. The parent still refuses
        // source/key close whenever actual physical retirement is unconfirmed.
        if (actual.FirstBodyFailure is { } body) ExceptionDispatchInfo.Capture(body).Throw();
        // A late frame-reset B may follow an already successful cached resource
        // close. Return that exact retained failure before generic refusal.
        if (actual.FirstRetirementFailure is { } retirement) ExceptionDispatchInfo.Capture(retirement).Throw();
        if (retiringFailure is not null) ExceptionDispatchInfo.Capture(retiringFailure).Throw();
        if (!actual.PhysicalRetirementConfirmed) throw HeldInput();
    }
    // Exclusivity/settlement only. A successful held parse is not complete
    // carrier compatibility, target import authority or a Prepared decision.
    private bool CanAdmitTargetAfterTypedInput() => typedInput is null || !typedInput.IsRetainedValidation &&
        typedInput.ActualProducerSucceeded && typedInput.PhysicalRetirementConfirmed &&
        !typedInput.RequiresPeerChatRestorePolicy &&
        typedInput.FirstBodyFailure is null && typedInput.FirstRetirementFailure is null;
    // Chat100 source bindings are explicitly held until the original restore
    // owner implements inert import and new-lifetime activation policy.
    // The new retained source-data phase deliberately has no supported semantic
    // target plan. Its token/summary/copy success never admits an imported writer.
    private static InvalidOperationException HeldInput() => new("The genuine transferred typed input is held.");
}
