using Microsoft.Extensions.DependencyInjection;
using Tapal.Data.Store;

namespace Tapal.App;

public partial class App
{
    private sealed class ClaimedProviderLifetimeCapture(ServiceProvider provider)
    {
        internal readonly ServiceProvider Provider = provider;
        internal IClaimedProviderCompletionLifetime? Lifetime;
        internal bool Resolved;
        internal bool CloseStarted;
        internal Task? ActualClose;
        internal Exception? AdmissionFailure;
    }
    private ClaimedProviderLifetimeCapture? claimedProviderLifetimeCapture;
    private ClaimedProviderLifetimeCapture? CaptureClaimedProviderClose(ref Exception? first)
    {
        var provider = Volatile.Read(ref services);
        if (provider is null) return null;
        if (claimedProviderLifetimeCapture is { } prior)
        {
            if (!ReferenceEquals(prior.Provider, provider))
                first ??= new InvalidOperationException("The shutdown completion provider changed.");
            return prior;
        }
        var captured = new ClaimedProviderLifetimeCapture(provider);
        claimedProviderLifetimeCapture = captured;
        try
        {
            captured.Lifetime = provider.GetService<IClaimedProviderCompletionLifetime>();
            captured.Resolved = true;
        }
        catch (Exception error) { captured.AdmissionFailure = error; first ??= error; }
        return captured;
    }

    private static void StartCapturedClaimedProviderClose(ClaimedProviderLifetimeCapture? captured, ref Exception? first)
    {
        if (captured is null || captured.CloseStarted) return;
        captured.CloseStarted = true;
        if (!captured.Resolved) { first ??= captured.AdmissionFailure; return; }
        try
        {
            if (captured.Lifetime is { } lifetime)
                captured.ActualClose = lifetime.CloseClaimedProviderCompletionsAsync() ??
                    throw new InvalidOperationException("The selected completion close is unconfirmed.");
        }
        catch (Exception error) { captured.AdmissionFailure ??= error; first ??= error; }
    }

    private static async Task<Exception?> JoinClaimedProviderCloseAsync(
        ClaimedProviderLifetimeCapture? captured, Exception? first)
    {
        if (captured is null) return first;
        first ??= captured.AdmissionFailure;
        if (captured.ActualClose is { } actual)
            try { await actual.ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        return first;
    }
}
