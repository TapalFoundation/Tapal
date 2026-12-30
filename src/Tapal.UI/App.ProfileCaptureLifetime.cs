using Microsoft.Extensions.DependencyInjection;
using Tapal.Core.Contracts;
using Tapal.App.Services;

namespace Tapal.App;

public partial class App
{
    private sealed class ProfileMutationLifetimeCapture(ServiceProvider provider)
    {
        internal readonly ServiceProvider Provider = provider;
        internal IProfileMutationDomainLifetime? Lifetime;
        internal IComposerRecoveryAttachmentOutputLifetime? AttachmentLifetime;
        internal Task? ActualAttachmentClose;
        internal IProfileDocumentMutationBindingLifetime? DocumentLifetime;
        internal Task? ActualClose;
        internal Task? ActualDocumentClose;
        internal Exception? AdmissionFailure;
        internal bool DomainResolved;
        internal bool DocumentsResolved;
        internal bool CloseStarted;
    }

    private ProfileMutationLifetimeCapture? profileMutationLifetimeCapture;

    // The startup handoff has already joined when this runs. Retain this exact
    // potentially late provider before resolving an owner or invoking closure.
    // The mutation domain joins actual writer/read/pause debt; this observation
    // does not substitute for the capture/result/output lifetime.
    private ProfileMutationLifetimeCapture? CaptureProfileMutationClose(ref Exception? first)
    {
        var provider = Volatile.Read(ref services);
        if (provider is null) return null;
        if (profileMutationLifetimeCapture is { } prior)
        {
            if (!ReferenceEquals(prior.Provider, provider))
                first ??= new InvalidOperationException("The shutdown profile owner belongs to another provider.");
            return prior;
        }
        var captured = new ProfileMutationLifetimeCapture(provider);
        profileMutationLifetimeCapture = captured;
        try
        {
            captured.Lifetime = provider.GetService<IProfileMutationDomainLifetime>();
            captured.AttachmentLifetime = captured.Lifetime as IComposerRecoveryAttachmentOutputLifetime;
            captured.DomainResolved = true;
            // Capture only: accepted health/layout work still needs this domain.
        }
        catch (Exception error) { captured.AdmissionFailure = error; first ??= error; }
        // Independent admission still runs if the first resolution/close failed.
        // This owner retires exact path custody only after the real domain join.
        try
        {
            captured.DocumentLifetime = provider.GetService<IProfileDocumentMutationBindingLifetime>();
            captured.DocumentsResolved = true;
        }
        catch (Exception error) { captured.AdmissionFailure ??= error; first ??= error; }
        return captured;
    }

    // Start logical closure only after every accepted worker/UI write has joined.
    // Each independent alias retains its actual close even if another one fails.
    private static void StartCapturedProfileMutationClose(ProfileMutationLifetimeCapture? captured, ref Exception? first)
    {
        if (captured is null || captured.CloseStarted) return;
        captured.CloseStarted = true;
        first ??= captured.AdmissionFailure;
        if (captured.DomainResolved)
            try
            {
                if (captured.Lifetime is { } lifetime)
                    captured.ActualClose = lifetime.CloseProfileMutationDomainAsync() ??
                        throw new InvalidOperationException("The profile mutation close is unconfirmed.");
            }
            catch (Exception error) { captured.AdmissionFailure ??= error; first ??= error; }
        if (captured.DocumentsResolved)
            try
            {
                if (captured.DocumentLifetime is { } documents)
                    captured.ActualDocumentClose = documents.CloseProfileDocumentBindingsAsync() ??
                        throw new InvalidOperationException("The profile document binding close is unconfirmed.");
            }
            catch (Exception error) { captured.AdmissionFailure ??= error; first ??= error; }
    }

    // Call only after the actual Main.DisposeAsync join (or no Main ever
    // existed). Failure/finally paths join cached output debt without starting
    // a premature Main close or clearing a live receiver.
    private static async Task<Exception?> CloseComposerRecoveryAttachmentsAfterUiDrainAsync(
        ProfileMutationLifetimeCapture? captured, Exception? first)
    {
        if (captured?.AttachmentLifetime is { } actual)
        {
            try { captured.ActualAttachmentClose = actual.CloseComposerRecoveryAttachmentOutputsAsync(); }
            catch (Exception error) { first ??= error; }
        }
        return await JoinComposerRecoveryAttachmentCloseAsync(captured, first).ConfigureAwait(false);
    }
    private static async Task<Exception?> JoinComposerRecoveryAttachmentCloseAsync(
        ProfileMutationLifetimeCapture? captured, Exception? first)
    {
        if (captured?.ActualAttachmentClose is { } actual)
            try { await actual.ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        return first;
    }

    private static async Task<Exception?> JoinProfileMutationCloseAsync(
        ProfileMutationLifetimeCapture? captured, Exception? first)
    {
        if (captured is null) return first;
        first ??= captured.AdmissionFailure;
        first = await JoinComposerRecoveryAttachmentCloseAsync(captured, first).ConfigureAwait(false);
        if (captured.ActualClose is { } actual)
            try { await actual.ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
        if (captured.ActualDocumentClose is { } documents)
            try { await documents.ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
        return first;
    }
}
