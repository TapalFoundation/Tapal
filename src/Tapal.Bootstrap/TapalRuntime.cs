using Microsoft.Extensions.DependencyInjection;
using System.Runtime.ExceptionServices;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Mcp;

namespace Tapal.Bootstrap;

public static class TapalRuntime
{
    public static Task<int> RunMcpStdioAsync(string? rootDirectory, string? accessToken,
        CancellationToken cancellationToken) => RunMcpStdioAsync(rootDirectory, accessToken, cancellationToken, null);

    public static async Task<int> RunMcpStdioAsync(
        string? rootDirectory,
        string? accessToken,
        CancellationToken cancellationToken,
        RuleDesktopProfileSelection? selectedProfile)
    {
        if (selectedProfile is not null && rootDirectory is not null)
            throw new ArgumentException("Selected production profiles cannot use a development home.");
        if (selectedProfile is not null)
            return await RunSelectedMcpStdioAsync(selectedProfile, accessToken, cancellationToken).ConfigureAwait(false);

        // Exact ordinary unselected operation/disposal route remains await-using.
        await using var services = AppCompositionRoot.Build(rootDirectory);
        var permission = await services.GetRequiredService<IMcpRequestAdmission>().ReadAsync(cancellationToken);
        if (permission != HelperAccessPermission.Allowed)
        {
            await Console.Error.WriteLineAsync(HelperAccessAdmission.DenialMessage(permission));
            return 3;
        }

        var store = services.GetRequiredService<ILocalMailStore>();
        await store.InitializeAsync(cancellationToken);

        var server = services.GetRequiredService<McpSdkStdioServer>();
        return await server.RunAsync(accessToken, cancellationToken);
    }

    private const int MaximumRetainedSelectedMcpOwners = 16;
    private static readonly object selectedMcpOwnerGate = new();
    private static readonly HashSet<SelectedMcpLifetimeOwner> selectedMcpOwners = new();
    private sealed class SelectedMcpLifetimeOwner
    {
        internal ServiceProvider? Provider;
        internal IRuleOriginalSourceStoreLifetime? Lifetime;
        internal IClaimedProviderCompletionLifetime? CompletionLifetime;
        internal IProfileMutationDomainLifetime? ProfileMutationLifetime;
        internal IComposerRecoveryAttachmentOutputLifetime? AttachmentLifetime;
        internal Task? ActualAttachmentClose;
        internal Task? ActualProfileMutationClose;
        internal IProfileDocumentMutationBindingLifetime? DocumentBindingLifetime;
        internal Task? ActualDocumentBindingClose;
        internal Task? ActualCompletionClose;
        internal Task? ActualSourceClose;
        internal Exception? FirstFailure;
        internal int? KnownExitCode;
    }

    private static async Task<int> RunSelectedMcpStdioAsync(
        RuleDesktopProfileSelection selectedProfile, string? accessToken, CancellationToken cancellationToken)
    {
        SelectedMcpLifetimeOwner owner;
        lock (selectedMcpOwnerGate)
        {
            if (selectedMcpOwners.Count >= MaximumRetainedSelectedMcpOwners)
                throw new InvalidOperationException("Selected MCP lifetime admission is held.");
            owner = new SelectedMcpLifetimeOwner();
            // The bounded registry owns this actual provider holder BEFORE any
            // initializer/server/read callbacks. A failed Task or exception is
            // never the only reference keeping its native dependencies alive.
            selectedMcpOwners.Add(owner);
        }
        var sourceCloseConfirmed = false; var completionCloseConfirmed = false;
        var profileMutationCloseConfirmed = false; var documentBindingCloseConfirmed = false;
        var providerRetired = false; var attachmentsCloseConfirmed = false;
        try
        {
            owner.Provider = await AppCompositionRoot.BuildForSelectedProfileAsync(selectedProfile,
                cancellationToken).ConfigureAwait(false);
            owner.ProfileMutationLifetime = owner.Provider.GetService<IProfileMutationDomainLifetime>();
            owner.AttachmentLifetime = owner.ProfileMutationLifetime as IComposerRecoveryAttachmentOutputLifetime;
            owner.Lifetime = owner.Provider.GetRequiredService<IRuleOriginalSourceStoreLifetime>();
            owner.CompletionLifetime = owner.Provider.GetRequiredService<IClaimedProviderCompletionLifetime>();
            var permission = await owner.Provider.GetRequiredService<IMcpRequestAdmission>()
                .ReadAsync(cancellationToken).ConfigureAwait(false);
            if (permission != HelperAccessPermission.Allowed)
            {
                await Console.Error.WriteLineAsync(HelperAccessAdmission.DenialMessage(permission)).ConfigureAwait(false);
                owner.KnownExitCode = 3;
            }
            else
            {
                var store = owner.Provider.GetRequiredService<ILocalMailStore>();
                await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
                var server = owner.Provider.GetRequiredService<McpSdkStdioServer>();
                owner.KnownExitCode = await server.RunAsync(accessToken, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception error) { owner.FirstFailure = error; }
        finally
        {
            // Record actual body A above before source/provider cleanup B. The
            // store close is an outer owner, never a child of an encompassing
            // source producer or consumer, and cancellation cannot detach it.
            // Start both independent barriers before joining either. A failed
            // admission/join cannot skip the other actual retained completion.
            if (owner.ProfileMutationLifetime is { } profileMutationLifetime)
                try { owner.ActualProfileMutationClose = profileMutationLifetime.CloseProfileMutationDomainAsync() ??
                    throw new InvalidOperationException("Selected profile mutation close is unconfirmed."); }
                catch (Exception error) { owner.FirstFailure ??= error; }
            else if (owner.Provider is not null)
            {
                // A failure resolving another early service must still attempt
                // the independently registered domain before any provider release.
                try
                {
                    owner.ProfileMutationLifetime = owner.Provider.GetService<IProfileMutationDomainLifetime>();
                    owner.AttachmentLifetime = owner.ProfileMutationLifetime as IComposerRecoveryAttachmentOutputLifetime;
                    if (owner.ProfileMutationLifetime is { } lateMutationLifetime)
                        owner.ActualProfileMutationClose = lateMutationLifetime.CloseProfileMutationDomainAsync() ??
                            throw new InvalidOperationException("Selected profile mutation close is unconfirmed.");
                    else profileMutationCloseConfirmed = true; // ordinary unconfigured provider
                }
                catch (Exception error) { owner.FirstFailure ??= error; }
            }
            else profileMutationCloseConfirmed = true;
            if (owner.Provider is { } documentProvider)
            {
                try
                {
                    owner.DocumentBindingLifetime = documentProvider.GetService<IProfileDocumentMutationBindingLifetime>();
                    if (owner.DocumentBindingLifetime is { } documents)
                        owner.ActualDocumentBindingClose = documents.CloseProfileDocumentBindingsAsync() ??
                            throw new InvalidOperationException("Selected document binding close is unconfirmed.");
                    else documentBindingCloseConfirmed = true;
                }
                catch (Exception error) { owner.FirstFailure ??= error; }
            }
            else documentBindingCloseConfirmed = true;
            if (owner.Lifetime is { } lifetime)
                try { owner.ActualSourceClose=lifetime.CloseSourceStoreLifetimeAsync() ??
                    throw new InvalidOperationException("Selected source close is unconfirmed."); }
                catch (Exception error) { owner.FirstFailure ??= error; }
            else if (owner.Provider is not null) owner.FirstFailure ??= new InvalidOperationException("Selected source lifetime is unconfirmed.");
            if (owner.CompletionLifetime is { } completionLifetime)
                try { owner.ActualCompletionClose=completionLifetime.CloseClaimedProviderCompletionsAsync() ??
                    throw new InvalidOperationException("Selected completion close is unconfirmed."); }
                catch (Exception error) { owner.FirstFailure ??= error; }
            else if (owner.Provider is not null) owner.FirstFailure ??= new InvalidOperationException("Selected completion lifetime is unconfirmed.");
            if (owner.ActualProfileMutationClose is { } mutation)
                try { await mutation.ConfigureAwait(false); profileMutationCloseConfirmed = true; }
                catch (Exception error) { owner.FirstFailure ??= error; }
            if (owner.ActualDocumentBindingClose is { } documentBindings)
                try { await documentBindings.ConfigureAwait(false); documentBindingCloseConfirmed = true; }
                catch (Exception error) { owner.FirstFailure ??= error; }
            if (owner.ActualSourceClose is { } source)
                try { await source.ConfigureAwait(false); sourceCloseConfirmed=true; }
                catch (Exception error) { owner.FirstFailure ??= error; }
            if (owner.ActualCompletionClose is { } completion)
                try { await completion.ConfigureAwait(false); completionCloseConfirmed=true; }
                catch (Exception error) { owner.FirstFailure ??= error; }

            // This actual route never constructs Main. The server invocation
            // above has settled; the same configured result owner joins its real
            // document producers and output slots before provider release.
            if (owner.AttachmentLifetime is { } attachments)
            {
                try
                {
                    owner.ActualAttachmentClose = attachments.CloseComposerRecoveryAttachmentOutputsAsync();
                    await owner.ActualAttachmentClose.ConfigureAwait(false);
                    attachmentsCloseConfirmed = true;
                }
                catch (Exception error) { owner.FirstFailure ??= error; }
            }
            else attachmentsCloseConfirmed = owner.ProfileMutationLifetime is null; // original unconfigured route

            // A faulted/uncertain close does not acknowledge safe retirement.
            // Keep this exact provider in the bounded registry; no retry/reset,
            // forced release or provider reference only on a faulted Task.
            if (profileMutationCloseConfirmed && documentBindingCloseConfirmed &&
                sourceCloseConfirmed && completionCloseConfirmed && attachmentsCloseConfirmed &&
                owner.Provider is { } provider)
            {
                try { await provider.DisposeAsync().ConfigureAwait(false); providerRetired = true; }
                catch (Exception error) { owner.FirstFailure ??= error; }
            }
            if (providerRetired || owner.Provider is null)
                lock (selectedMcpOwnerGate) selectedMcpOwners.Remove(owner);
        }
        if (owner.FirstFailure is { } first) ExceptionDispatchInfo.Capture(first).Throw();
        if (!profileMutationCloseConfirmed || !documentBindingCloseConfirmed ||
            !sourceCloseConfirmed || !completionCloseConfirmed || !attachmentsCloseConfirmed ||
            !providerRetired || owner.KnownExitCode is null)
            throw new InvalidOperationException("Selected MCP lifetime completion is held.");
        return owner.KnownExitCode.Value;
    }
}
