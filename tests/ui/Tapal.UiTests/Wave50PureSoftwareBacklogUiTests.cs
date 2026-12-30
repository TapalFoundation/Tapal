// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.UiTests;

public sealed class Wave50PureSoftwareBacklogUiTests
{
    private static string AppRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Tapal.slnx")))
                return current.FullName;
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Tapal.slnx.");
    }

    [Fact]
    public async Task L2469_welcome_sample_walkthrough_enforces_in_memory_lifecycle_stage_guards_zero_writes_ax_and_restart_replay()
    {
        var root = Path.Combine(AppContext.BaseDirectory, ".w50-scratch", $"tapal-w50-welcome-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            // Confirm MainWindowViewModelTests no longer retains superseded active-store sample seeding or completion expectations.
            var testsPath = Path.Combine(AppRoot(), "tests", "ui", "Tapal.UiTests", "MainWindowViewModelTests.cs");
            var welcomeTestsSource = await File.ReadAllTextAsync(testsPath);
            var sampleStart = welcomeTestsSource.IndexOf("public async Task Welcome_can_open_local_sample_mailbox_without_first_skipping_setup", StringComparison.Ordinal);
            Assert.True(sampleStart >= 0);
            var sampleEnd = welcomeTestsSource.IndexOf("private sealed class TestCommandObserver", sampleStart, StringComparison.Ordinal);
            var sampleSlice = sampleEnd > sampleStart
                ? welcomeTestsSource[sampleStart..sampleEnd]
                : welcomeTestsSource[sampleStart..Math.Min(welcomeTestsSource.Length, sampleStart + 12_000)];
            Assert.DoesNotContain("Assert.NotNull(await store.ReadMessageAsync(\"sample-001\"", sampleSlice, StringComparison.Ordinal);
            Assert.DoesNotContain("Assert.NotEmpty(await store.ListAccountsAsync", sampleSlice, StringComparison.Ordinal);

            // First session: Welcome active -> stage guards -> full in-memory progression -> Close -> zero disk/DB writes.
            await using (var fixture = await WelcomeSessionFixture.CreateAsync(root))
            {
                var vm = fixture.ViewModel;
                var store = fixture.Services.GetRequiredService<ILocalMailStore>();
                var onboardingStore = fixture.Services.GetRequiredService<OnboardingStateStore>();

                await fixture.OnPresentationActorAsync(() =>
                {
                    Assert.True(vm.IsFirstRunOnboardingActive);
                    Assert.True(vm.IsOnboardingWelcomeStep);
                    Assert.False(vm.IsSampleWalkthroughVisible);
                    Assert.False(vm.HasRealAccounts);
                    Assert.False(vm.CanReviewSampleProtection);
                    Assert.False(vm.CanPreviewSampleCleanup);
                    Assert.False(vm.CanApplySampleCleanup);
                    Assert.False(vm.CanUndoSampleCleanup);
                    Assert.False(vm.CanReplaySampleCleanup);

                    Assert.True(vm.TryRunNativeAccessibilityAction("welcome-sample-mail"));
                });
                await vm.WaitForNativeAccessibilityActionAsync().WaitAsync(TimeSpan.FromSeconds(20));

                await fixture.OnPresentationActorAsync(() =>
                {
                    Assert.True(vm.IsSampleWalkthroughVisible);
                    Assert.Equal("1. Group repeated senders", vm.SampleWalkthroughStepTitle);
                    Assert.True(vm.CanReviewSampleProtection);
                    Assert.False(vm.CanPreviewSampleCleanup);
                    Assert.False(vm.CanApplySampleCleanup);
                    Assert.False(vm.CanUndoSampleCleanup);
                    Assert.False(vm.CanReplaySampleCleanup);

                    // Stage guards must ignore out-of-order advancement.
                    vm.PreviewSampleCleanupCommand.Execute(null);
                    vm.ApplySampleCleanupCommand.Execute(null);
                    vm.UndoSampleCleanupCommand.Execute(null);
                    vm.ReplaySampleCleanupCommand.Execute(null);
                    Assert.Equal("1. Group repeated senders", vm.SampleWalkthroughStepTitle);
                    Assert.True(vm.CanReviewSampleProtection);

                    vm.ReviewSampleProtectionCommand.Execute(null);
                    Assert.Equal("2. Protect and skip", vm.SampleWalkthroughStepTitle);
                    Assert.True(vm.CanPreviewSampleCleanup);

                    vm.PreviewSampleCleanupCommand.Execute(null);
                    Assert.Equal("3. Preview the exact scope", vm.SampleWalkthroughStepTitle);
                    Assert.True(vm.CanApplySampleCleanup);

                    vm.ApplySampleCleanupCommand.Execute(null);
                    Assert.Equal("4. Review the simulation receipt", vm.SampleWalkthroughStepTitle);
                    Assert.True(vm.CanUndoSampleCleanup);

                    vm.UndoSampleCleanupCommand.Execute(null);
                    Assert.Equal("Simulation undone", vm.SampleWalkthroughStepTitle);
                    Assert.True(vm.CanReplaySampleCleanup);

                    vm.ReplaySampleCleanupCommand.Execute(null);
                    Assert.Equal("1. Group repeated senders", vm.SampleWalkthroughStepTitle);
                    Assert.True(vm.CanReviewSampleProtection);

                    vm.CloseSampleWalkthroughCommand.Execute(null);
                    Assert.False(vm.IsSampleWalkthroughVisible);
                    Assert.Equal("Welcome ready", vm.StatusText);
                    Assert.True(vm.IsFirstRunOnboardingActive);
                    Assert.True(vm.IsOnboardingWelcomeStep);
                    Assert.False(vm.HasRealAccounts);
                });

                Assert.Empty(await store.ListAccountsAsync(CancellationToken.None));
                Assert.Null(await store.ReadMessageAsync("sample-001", CancellationToken.None));
                Assert.Empty(await store.ListQueuedOperationsAsync(20, CancellationToken.None));
                Assert.Null(await onboardingStore.ReadAsync(CancellationToken.None));
            }

            // Restart session on the same root: Welcome onboarding remains active and sample walkthrough replays cleanly with zero persisted accounts.
            await using (var restarted = await WelcomeSessionFixture.CreateAsync(root))
            {
                var vm = restarted.ViewModel;
                var store = restarted.Services.GetRequiredService<ILocalMailStore>();

                await restarted.OnPresentationActorAsync(() =>
                {
                    Assert.True(vm.IsFirstRunOnboardingActive);
                    Assert.True(vm.IsOnboardingWelcomeStep);
                    Assert.False(vm.IsSampleWalkthroughVisible);
                    Assert.True(vm.TryRunNativeAccessibilityAction("welcome-sample-mail"));
                });
                await vm.WaitForNativeAccessibilityActionAsync().WaitAsync(TimeSpan.FromSeconds(20));

                await restarted.OnPresentationActorAsync(() =>
                {
                    Assert.True(vm.IsSampleWalkthroughVisible);
                    Assert.Equal("1. Group repeated senders", vm.SampleWalkthroughStepTitle);
                    vm.CloseSampleWalkthroughCommand.Execute(null);
                    Assert.False(vm.IsSampleWalkthroughVisible);
                });

                Assert.Empty(await store.ListAccountsAsync(CancellationToken.None));
                Assert.Null(await store.ReadMessageAsync("sample-001", CancellationToken.None));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void L1232_bounded_image_preview_enforces_caps_all_six_raster_sites_and_two_slot_concurrency()
    {
        TestLiveUiDispatcher.EnsureInitialized();

        // 1. Source-level callsite census: every dynamic raster preview/remote/avatar site uses BoundedImagePreview.TryDecode.
        var uiSrcRoot = Path.Combine(AppRoot(), "src", "Tapal.UI");
        var allCs = Directory.GetFiles(uiSrcRoot, "*.cs", SearchOption.AllDirectories);
        var tryDecodeCalls = new List<string>();
        var directBitmapNews = new List<string>();
        foreach (var file in allCs)
        {
            var rel = Path.GetRelativePath(uiSrcRoot, file).Replace('\\', '/');
            var text = File.ReadAllText(file);
            foreach (Match _ in Regex.Matches(text, @"\bBoundedImagePreview\.TryDecode\s*\("))
                tryDecodeCalls.Add(rel);
            foreach (Match _ in Regex.Matches(text, @"\bnew\s+(?:Avalonia\.Media\.Imaging\.)?Bitmap\s*\("))
                directBitmapNews.Add(rel);
        }

        Assert.Equal(6, tryDecodeCalls.Count);
        Assert.Contains("ViewModels/MainWindowViewModel.ReaderAttachmentActions.cs", tryDecodeCalls);
        Assert.Contains("ViewModels/MainWindowViewModel.FilesRowActions.cs", tryDecodeCalls);
        Assert.Contains("ViewModels/MainWindowViewModel.RemoteContentActor.cs", tryDecodeCalls);
        Assert.Contains("ViewModels/MainWindowViewModel.RemoteMessageContent.cs", tryDecodeCalls);
        Assert.Equal(2, tryDecodeCalls.Count(c => c == "ViewModels/AvatarIdentity.cs"));
        var onlyStaticBrandBitmap = Assert.Single(directBitmapNews);
        Assert.Equal("Views/ExplicitProfileStartupView.cs", onlyStaticBrandBitmap);

        // 2. Managed header admission bounds (> 8192 edge, > 32M pixels, APNG, corrupt).
        var validSmall = EncodeUncompressedPng(16, 16, 0x10, 0x80, 0x40, 0xFF);
        Assert.True(SupportedRasterHeaderAdmission.TryAdmit(validSmall, out var w16, out var h16));
        Assert.Equal((16, 16), (w16, h16));
        Assert.False(SupportedRasterHeaderAdmission.TryAdmit([1, 2, 3, 4], out _, out _));

        var wideIhdr = (byte[])validSmall.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(wideIhdr.AsSpan(16, 4), 8193u);
        BinaryPrimitives.WriteUInt32BigEndian(wideIhdr.AsSpan(20, 4), 1u);
        Assert.False(SupportedRasterHeaderAdmission.TryAdmit(wideIhdr, out _, out _));

        var pixelOverflowIhdr = (byte[])validSmall.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(pixelOverflowIhdr.AsSpan(16, 4), 8000u);
        BinaryPrimitives.WriteUInt32BigEndian(pixelOverflowIhdr.AsSpan(20, 4), 8000u);
        Assert.False(SupportedRasterHeaderAdmission.TryAdmit(pixelOverflowIhdr, out _, out _));

        // 3. Managed header admission accepts > 2048 edge (< 8192); empty / > 25 MiB / corrupt fail closed to null.
        // Live Skia Bitmap decoding (> 2048 edge scaling and 2-slot DecodeSlots restoration) is verified in Wave50ImageBoundsInteractionTests.
        var widePng = EncodeUncompressedPng(2200, 32, 0x30, 0x60, 0x90, 0xFF);
        Assert.True(SupportedRasterHeaderAdmission.TryAdmit(widePng, out var ww, out var wh));
        Assert.Equal((2200, 32), (ww, wh));

        Assert.Null(BoundedImagePreview.TryDecode([]));
        Assert.Null(BoundedImagePreview.TryDecode(new byte[(25 * 1024 * 1024) + 1]));
        Assert.Null(BoundedImagePreview.TryDecode([0x89, 0x50, 0x4E, 0x47, 0x00]));

        // 4. Process-wide 2-slot concurrency semaphore returns busy fallback null instead of blocking/throwing.
        var slotsField = typeof(BoundedImagePreview).GetField("DecodeSlots", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(slotsField);
        var semaphore = Assert.IsType<SemaphoreSlim>(slotsField.GetValue(null));
        Assert.Equal(2, semaphore.CurrentCount);

        var acquired = 0;
        try
        {
            Assert.True(semaphore.Wait(TimeSpan.FromSeconds(5)));
            acquired++;
            Assert.True(semaphore.Wait(TimeSpan.FromSeconds(5)));
            acquired++;
            Assert.Null(BoundedImagePreview.TryDecode(validSmall));
        }
        finally
        {
            if (acquired > 0)
                semaphore.Release(acquired);
        }

        Assert.Equal(2, semaphore.CurrentCount);
    }

    private static byte[] EncodeUncompressedPng(int width, int height, byte r, byte g, byte b, byte a)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WriteChunk(ms, "IHDR"u8, ihdr);

        var rowBytes = 1 + (width * 4);
        var raw = new byte[rowBytes * height];
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * rowBytes;
            raw[rowStart] = 0;
            for (var x = 0; x < width; x++)
            {
                var px = rowStart + 1 + (x * 4);
                raw[px] = r;
                raw[px + 1] = g;
                raw[px + 2] = b;
                raw[px + 3] = a;
            }
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw, 0, raw.Length);
        WriteChunk(ms, "IDAT"u8, compressed.ToArray());
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        output.Write(len);
        output.Write(type);
        output.Write(data);
        uint crc = 0xFFFFFFFF;
        foreach (var b in type) crc = UpdateCrc(crc, b);
        foreach (var b in data) crc = UpdateCrc(crc, b);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc ^ 0xFFFFFFFF);
        output.Write(crcBytes);

        static uint UpdateCrc(uint c, byte b)
        {
            c ^= b;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            return c;
        }
    }

    private sealed class WelcomeSessionFixture : IAsyncDisposable
    {
        private int disposed;

        private WelcomeSessionFixture(ServiceProvider services, MainWindowViewModel viewModel)
        {
            Services = services;
            ViewModel = viewModel;
        }

        public ServiceProvider Services { get; }

        public MainWindowViewModel ViewModel { get; }

        public static async Task<WelcomeSessionFixture> CreateAsync(string rootDirectory)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var services = await TestLiveUiDispatcher.InvokeAsync(() => AppCompositionRoot.Build(
                rootDirectory,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                liveUiPresentationActor: true));
            try
            {
                var store = services.GetRequiredService<ILocalMailStore>();
                await store.InitializeAsync(CancellationToken.None);
                var viewModel = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
                await TestLiveUiDispatcher.InvokeAsync(viewModel.InitializeAsync);
                return new WelcomeSessionFixture(services, viewModel);
            }
            catch
            {
                await DisposeServicesAsync(services);
                throw;
            }
        }

        public Task OnPresentationActorAsync(Action action) =>
            TestLiveUiDispatcher.InvokeAsync(() =>
            {
                action();
                return true;
            });

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            }
            finally
            {
                await DisposeServicesAsync(Services);
            }
        }

        private static async Task DisposeServicesAsync(ServiceProvider services)
        {
            var domainLifetime = services.GetService<IProfileMutationDomainLifetime>();
            var attachmentLifetime = domainLifetime as IComposerRecoveryAttachmentOutputLifetime;
            var documentBindingLifetime = services.GetService<IProfileDocumentMutationBindingLifetime>();
            var sourceLifetime = services.GetService<IRuleOriginalSourceStoreLifetime>();
            var completionLifetime = services.GetService<IClaimedProviderCompletionLifetime>();
            var domainClose = domainLifetime?.CloseProfileMutationDomainAsync();
            var documentBindingClose = documentBindingLifetime?.CloseProfileDocumentBindingsAsync();
            var sourceClose = sourceLifetime?.CloseSourceStoreLifetimeAsync();
            var completionClose = completionLifetime?.CloseClaimedProviderCompletionsAsync();
            if (domainClose is not null) await domainClose;
            if (documentBindingClose is not null) await documentBindingClose;
            if (sourceClose is not null) await sourceClose;
            if (completionClose is not null) await completionClose;
            if (attachmentLifetime is not null) await attachmentLifetime.CloseComposerRecoveryAttachmentOutputsAsync();
            await services.DisposeAsync();
        }
    }
}
