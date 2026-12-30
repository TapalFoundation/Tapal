using Microsoft.Extensions.DependencyInjection;
using Tapal.Core.Contracts;

namespace Tapal.App;

public partial class App
{
    private sealed class SourceStoreLifetimeCapture(ServiceProvider provider)
    {
        internal readonly ServiceProvider Provider = provider;
        internal IRuleOriginalSourceStoreLifetime? Lifetime;
        internal bool Resolved;
        internal bool CloseStarted;
        internal Task? ActualClose;
        internal Exception? AdmissionFailure;
    }
    private SourceStoreLifetimeCapture? sourceStoreLifetimeCapture;

    // Retain the exact potentially late provider and alias after startup joins.
    // Resolution does not revoke storage access needed by accepted UI/worker work.
    private SourceStoreLifetimeCapture? CaptureSourceStoreClose(ref Exception? first)
    {
        var provider = Volatile.Read(ref services);
        if (provider is null) return null;
        if (sourceStoreLifetimeCapture is { } prior)
        {
            if (!ReferenceEquals(prior.Provider, provider))
                first ??= new InvalidOperationException("The shutdown provider changed before source retirement.");
            return prior;
        }
        var captured = new SourceStoreLifetimeCapture(provider);
        sourceStoreLifetimeCapture = captured;
        try
        {
            captured.Lifetime = provider.GetService<IRuleOriginalSourceStoreLifetime>();
            captured.Resolved = true; // Includes known unconfigured absence.
        }
        catch (Exception error) { captured.AdmissionFailure = error; first ??= error; }
        return captured;
    }

    private static void StartCapturedSourceStoreClose(SourceStoreLifetimeCapture? captured, ref Exception? first)
    {
        if (captured is null || captured.CloseStarted) return;
        captured.CloseStarted = true;
        if (!captured.Resolved) { first ??= captured.AdmissionFailure; return; }
        try
        {
            if (captured.Lifetime is { } lifetime)
                captured.ActualClose = lifetime.CloseSourceStoreLifetimeAsync() ??
                    throw new InvalidOperationException("The source store did not retain its actual close.");
        }
        catch (Exception error) { captured.AdmissionFailure ??= error; first ??= error; }
    }

    private static async Task<Exception?> JoinSourceStoreCloseAsync(
        SourceStoreLifetimeCapture? captured, Exception? first)
    {
        if (captured is null) return first;
        first ??= captured.AdmissionFailure;
        if (captured.ActualClose is { } actual)
            try { await actual.ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
        return first;
    }
}
