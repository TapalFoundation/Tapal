// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Diagnostics;
using Tapal.Platform;

namespace Tapal.UiTests;

public sealed class Wave60_1NonBlockingCloseAndBrandingUiTests
{
    [Fact]
    public void App_branding_is_Tapal_and_never_Avalonia_Application()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? axamlPath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Tapal.UI", "App.axaml");
            if (File.Exists(candidate))
            {
                axamlPath = candidate;
                break;
            }
            dir = dir.Parent;
        }

        Assert.NotNull(axamlPath);
        var content = File.ReadAllText(axamlPath!);
        Assert.Contains("Name=\"Tapal\"", content, StringComparison.Ordinal);
        Assert.DoesNotContain("Avalonia Application", content, StringComparison.Ordinal);
    }

    [Fact]
    public void App_shutdown_drain_and_post_deadline_grace_are_bounded_for_responsive_close()
    {
        Assert.True(Tapal.App.App.ShutdownDrainTimeout <= TimeSpan.FromSeconds(5),
            $"ShutdownDrainTimeout exceeded 5s: {Tapal.App.App.ShutdownDrainTimeout}.");
        Assert.True(Tapal.App.App.PostDeadlineDisposalGrace <= TimeSpan.FromMilliseconds(200),
            $"PostDeadlineDisposalGrace exceeded 200ms: {Tapal.App.App.PostDeadlineDisposalGrace}.");
    }

    [Fact]
    public async Task MacOSKeychainSecretStore_BeginShutdown_cancels_under_ui_synchronization_context_in_under_200ms()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tapal-w601-ui-");
        var previousSyncContext = SynchronizationContext.Current;
        try
        {
            var uiStyleContext = new SingleThreadUiLikeSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(uiStyleContext);

            using var store = new MacOSKeychainSecretStore("Tapal.UiTest", tempRoot.FullName);
            if (OperatingSystem.IsMacOS())
            {
                Assert.NotEqual(MacOSSecretCustodyMode.InjectedTestSeam, store.CustodyMode);
            }

            var sw = Stopwatch.StartNew();
            store.BeginShutdown();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => store.ReadAsync("tapal.local-store.key", CancellationToken.None));
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 200, $"Shutdown secret rejection took {sw.ElapsedMilliseconds} ms.");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousSyncContext);
            if (Directory.Exists(tempRoot.FullName)) Directory.Delete(tempRoot.FullName, recursive: true);
        }
    }

    private sealed class SingleThreadUiLikeSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
        public override void Send(SendOrPostCallback d, object? state) => d(state);
    }
}
