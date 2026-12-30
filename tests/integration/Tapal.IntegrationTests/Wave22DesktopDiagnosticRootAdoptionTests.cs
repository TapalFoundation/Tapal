// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Reflection;
using System.Text;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Storage;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Services;
using Tapal.Platform;
using Tapal.Tests.Shared;

namespace Tapal.IntegrationTests;

[Collection("TapalIntegrationHeavySequential")]
public sealed class Wave22DesktopDiagnosticRootAdoptionTests
{
    [Fact]
    public async Task Desktop_composition_root_wires_Wave12E_services_and_ExistingOnlyPrivateDiagnosticRootFactory()
    {
        var desktopDll = TestHostArtifacts.Require(TestHostArtifact.DesktopApp);
        var desktopAssembly = Assembly.LoadFrom(desktopDll);
        var programType = desktopAssembly.GetType("Tapal.Platform.Desktop.Program", throwOnError: true)!;
        var configureFactories = programType.GetMethod("ConfigureDesktopLaunchFactories", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

        var rawRoot = Path.Combine("/private/tmp", $"tapal-w22-desktop-diag-{Guid.NewGuid():N}");
        Directory.CreateDirectory(rawRoot);
        var canonicalRoot = new DirectoryInfo(rawRoot).FullName;
        var prevService = Tapal.App.App.ServiceProviderFactory;
        var prevStartup = Tapal.App.App.ProfileStartupFactory;

        try
        {
            configureFactories.Invoke(null, [canonicalRoot, Tapal.Core.Domain.TapalApplicationExtent.Full, null, false]);
            Assert.NotNull(Tapal.App.App.ServiceProviderFactory);

            await using var services = Tapal.App.App.ServiceProviderFactory!(canonicalRoot);

            Assert.NotNull(services.GetRequiredService<IAppUpdateManifestEvaluator>());
            Assert.NotNull(services.GetRequiredService<TapalUpdateManifestEvaluationService>());
            Assert.NotNull(services.GetRequiredService<IAdaptivePostureNavigationPlanner>());
            Assert.NotNull(services.GetRequiredService<ICrossDeviceContinuityHandoffCoordinator>());
            Assert.NotNull(services.GetRequiredService<IGlanceProjectionEvaluator>());
            Assert.NotNull(services.GetRequiredService<IMultimodalInputMaterialResolver>());
            Assert.NotNull(services.GetRequiredService<TapalMultiDeviceSurfaceCoordinator>());
            Assert.NotNull(services.GetRequiredService<TapalDataAndAccessInventoryService>());

            var rootFactory = services.GetRequiredService<IExistingPrivateDiagnosticRootFactory>();
            Assert.Equal("ExistingOnlyPrivateDiagnosticRootFactory", rootFactory.GetType().Name);

            var bundleService = services.GetRequiredService<DiagnosticsBundleService>();
            Assert.True(bundleService.HasExistingDiagnosticRootFactory);

            var platform = services.GetRequiredService<IPlatformServices>();
            Directory.CreateDirectory(platform.Paths.LogsDirectory);
            var diagFile = Path.Combine(platform.Paths.LogsDirectory, "desktop-startup.log");
            await File.WriteAllBytesAsync(diagFile, "desktop-diag-entry"u8.ToArray());

            var req1 = DiagnosticReadRequest.Create("desktop-startup.log", 4096);
            var req2 = DiagnosticReadRequest.Create("absent-file.log", 4096);
            var retainedRoot = bundleService.PrepareExistingDiagnosticLogsRoot(req1, req2, new ImmediateReadOperation());
            var rootObs = retainedRoot.ObserveRootOnce(CancellationToken.None);
            Assert.Equal(DiagnosticReadRootKind.ExistingRetainedRoot, rootObs.Kind);

            var firstObs = retainedRoot.FirstAttempt.ObserveOnce(CancellationToken.None);
            Assert.Equal(DiagnosticReadKind.ExistingBytes, firstObs.Kind);
            var bytes = new byte[firstObs.ReceivedByteCount];
            var readCount = retainedRoot.FirstAttempt.CopyReceivedBytes(bytes);
            Assert.Equal("desktop-diag-entry", Encoding.UTF8.GetString(bytes, 0, readCount));

            var secondObs = retainedRoot.SecondAttempt.ObserveOnce(CancellationToken.None);
            Assert.Equal(DiagnosticReadKind.ProvenLeafAbsent, secondObs.Kind);

            var returned = await retainedRoot.ReturnRootOnceAsync();
            Assert.Equal(DiagnosticReadReturnKind.PhysicallyReturned, returned.Kind);
        }
        finally
        {
            Tapal.App.App.ServiceProviderFactory = prevService;
            Tapal.App.App.ProfileStartupFactory = prevStartup;
            try { Directory.Delete(rawRoot, recursive: true); } catch { }
        }
    }

    private sealed class ImmediateReadOperation : IOriginalDiagnosticReadOperation
    {
        public void RunOriginal(DiagnosticReadOriginalInvocation originalInvocation) =>
            originalInvocation.RunOnce();
    }
}
