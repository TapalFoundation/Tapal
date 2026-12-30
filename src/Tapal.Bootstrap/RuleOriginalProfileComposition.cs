using Microsoft.Extensions.DependencyInjection;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Composition;

/// <summary>Explicit selected-profile composition; no default profile enrollment.</summary>
internal static class RuleOriginalProfileComposition
{
    internal static void RegisterSelectedProfile(
        IServiceCollection services,
        RuleDesktopProfileSelection selectedProfile,
        Func<IRuleFreshProfileCreationIssuer?, IRuleContinuityNativeBacking> actualNativeFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(selectedProfile);
        ArgumentNullException.ThrowIfNull(actualNativeFactory);
        selectedProfile.RequireExistingRouting();
        if (selectedProfile.Options.RequiredExistingProfile != selectedProfile.Binding)
            throw new InvalidOperationException("The selected Rules profile has a different store binding.");

        // The factory receives no fresh creator. Existing routing records are
        // data; each actual store operation still acquires and validates its own
        // native/full-marker/SQL continuity under the real outer Data owners.
        services.AddSingleton<RuleOriginalContinuityStoreCoordinator>(_ =>
        {
            selectedProfile.RequireExistingRouting();
            var backing = actualNativeFactory(null) ??
                throw new InvalidOperationException("The actual selected Rules backing is unavailable.");
            return new RuleOriginalContinuityStoreCoordinator(
                selectedProfile.Binding, backing, selectedProfile.PrivateRulesRoot);
        });
        services.AddSingleton<IRuleOriginalContinuityStoreIssuer>(provider =>
            provider.GetRequiredService<RuleOriginalContinuityStoreCoordinator>());
        services.AddSingleton<IRuleOriginalPreviewCaptureContinuityIssuer>(provider =>
            provider.GetRequiredService<RuleOriginalContinuityStoreCoordinator>());
        services.AddSingleton<IRuleOriginalSourceContinuityInspector>(provider =>
            provider.GetRequiredService<RuleOriginalContinuityStoreCoordinator>());
    }
}
