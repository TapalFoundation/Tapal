// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiInteractionTests;

public sealed class Wave41ImageBudgetInteractionTests
{
    [AvaloniaFact]
    public async Task Headless_bitmap_decode_admits_uppercase_PNG_and_evicts_excess_previews_within_32MiB_budget()
    {
        var smallPng = EncodeUncompressedPng(32, 32, 0x20, 0x90, 0x50, 0xFF);
        var largePng = EncodeUncompressedPng(2000, 2000, 0x33, 0x66, 0x99, 0xFF);

        Assert.True(SupportedRasterHeaderAdmission.TryAdmit(smallPng, out var sw, out var sh));
        Assert.Equal((32, 32), (sw, sh));
        Assert.True(SupportedRasterHeaderAdmission.TryAdmit(largePng, out var lw, out var lh));
        Assert.Equal((2000, 2000), (lw, lh));
        Assert.False(SupportedRasterHeaderAdmission.TryAdmit([1, 2, 3, 4], out _, out _));
        Assert.Null(BoundedImagePreview.TryDecode(new byte[(25 * 1024 * 1024) + 1]));
        Assert.Null(BoundedImagePreview.TryDecode([1, 2, 3, 4]));

        var root = Path.Combine(AppContext.BaseDirectory, ".w41-scratch", $"tapal-w41-img-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
            platform.SetNetworkAvailableForTesting(false);
            await using var services = AppCompositionRoot.Build(
                platformServices: platform,
                liveUiPresentationActor: true);

            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(OnboardingStateStore.CurrentSchemaVersion, "completed", [], [], DateTimeOffset.UtcNow, PersistedPrivacyChoices.Defaults),
                CancellationToken.None);

            var config = services.GetRequiredService<AccountConfigurationStore>();
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            const string acctId = "acct-img";
            await using (var owner = await config.AcquireAccountSyncLeaseAsync(acctId, CancellationToken.None))
            {
                var draft = new StoredImapSmtpAccount(acctId, "Img", "img@example.test", "custom-imap-smtp", "imap.example.com", 993,
                    MailTransportSecurity.SslTls, "smtp.example.com", 587, MailTransportSecurity.StartTls,
                    MailAuthenticationKind.AppPassword, "img@example.test", "secret-img", 100, true)
                { SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall };
                using var prov = await config.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
                await config.SaveAsync(prov.Account, CancellationToken.None, owner);
                await store.UpsertAccountAsync(
                    new MailAccount(acctId, "Img", "img@example.test", MailProviderKind.ImapSmtp, true) { AccountIncarnationId = prov.Account.AccountIncarnationId },
                    CancellationToken.None);
                await store.UpsertFoldersAsync(
                    [new MailFolder($"{acctId}-inbox", acctId, "Inbox", WellKnownFolder.Inbox, "INBOX", 4, 0)],
                    CancellationToken.None);
            }

            async Task SeedAsync(string msgId, string name, byte[] bytes)
            {
                await store.UpsertMessageAsync(
                    new MailMessage(
                        new MailMessageSummary(msgId, acctId, $"{acctId}-inbox", "sender@example.test", ["img@example.test"], [],
                            $"Img {name}", "Body", DateTimeOffset.UtcNow, true, false, true, null, msgId),
                        "Body", null, [], [], false),
                    null, CancellationToken.None);
                await store.SaveAttachmentAsync(msgId, name, "image/png", new MemoryStream(bytes), CancellationToken.None);
            }

            await SeedAsync("m-up", "UPPERCASE-ICON.PNG", smallPng);
            await SeedAsync("m-l1", "large-1.png", largePng);
            await SeedAsync("m-l2", "large-2.png", largePng);
            await SeedAsync("m-l3", "large-3.png", largePng);

            var vm = services.GetRequiredService<MainWindowViewModel>();
            await RunWithDispatcherAsync(vm.InitializeAsync());
            if (vm.IsFirstRunOnboardingActive)
                await RunWithDispatcherAsync(vm.SkipOnboardingCommand.ExecuteAsync(null));

            var view = new MainWindow { DataContext = vm };
            var window = new Window { Width = 1280, Height = 800, Content = view };
            window.Show();
            window.Activate();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
            window.UpdateLayout();

            try
            {
                vm.OpenMailWorkspaceCommand.Execute(null);
                await WaitUntilAsync(
                    () => vm.Messages.Count == 4 && vm.MailLoading.IsReady,
                    () => $"Messages={vm.Messages.Count}, Ready={vm.MailLoading.IsReady}");

                vm.OpenFilesCompanionCommand.Execute(null);
                await RunWithDispatcherAsync(vm.WaitForCompanionLoadAsync());
                await RunWithDispatcherAsync(vm.SearchAttachmentMemoryCommand.ExecuteAsync(null));
                await WaitUntilAsync(
                    () => !vm.IsFilesLoadingState && vm.AttachmentMemoryItems.Count == 4,
                    () => $"Count={vm.AttachmentMemoryItems.Count}, Loading={vm.IsFilesLoadingState}, Feedback='{vm.AttachmentMemoryFeedback}'");

                var upper = Assert.Single(vm.AttachmentMemoryItems, x => x.Name == "UPPERCASE-ICON.PNG");
                await RunWithDispatcherAsync(upper.AttachmentActions.PreviewCommand.ExecuteAsync(null));
                Assert.DoesNotContain("Binary preview is limited", upper.AttachmentActions.PreviewStatus, StringComparison.Ordinal);

                var r1 = Assert.Single(vm.AttachmentMemoryItems, x => x.Name == "large-1.png");
                var r2 = Assert.Single(vm.AttachmentMemoryItems, x => x.Name == "large-2.png");
                var r3 = Assert.Single(vm.AttachmentMemoryItems, x => x.Name == "large-3.png");

                // Publish three 2000x2000 BGRA bitmaps (~16 MiB each = 48 MiB total) through the VM's 32 MiB budget guard.
                var bmp1 = new WriteableBitmap(new PixelSize(2000, 2000), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                var bmp2 = new WriteableBitmap(new PixelSize(2000, 2000), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                var bmp3 = new WriteableBitmap(new PixelSize(2000, 2000), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);

                Assert.True(vm.TryAdmitAttachmentPreviewBitmapBudget(r1.AttachmentActions, bmp1, () => true));
                Assert.True(r1.AttachmentActions.TryPublishPreviewOwned(bmp1, "large-1.png", "Preview ready.", () => true).Confirmed);
                Assert.True(vm.TryAdmitAttachmentPreviewBitmapBudget(r2.AttachmentActions, bmp2, () => true));
                Assert.True(r2.AttachmentActions.TryPublishPreviewOwned(bmp2, "large-2.png", "Preview ready.", () => true).Confirmed);
                Assert.True(vm.TryAdmitAttachmentPreviewBitmapBudget(r3.AttachmentActions, bmp3, () => true));
                Assert.True(r3.AttachmentActions.TryPublishPreviewOwned(bmp3, "large-3.png", "Preview ready.", () => true).Confirmed);

                long retainedBytes = vm.AttachmentMemoryItems
                    .Select(x => x.AttachmentActions.PreviewImage)
                    .Where(bmp => bmp is not null)
                    .Sum(bmp => (long)bmp!.PixelSize.Width * bmp.PixelSize.Height * 4L);
                Assert.True(retainedBytes <= 32L * 1024 * 1024, $"Retained bytes {retainedBytes} exceeded 32 MiB.");
                Assert.NotNull(r3.AttachmentActions.PreviewImage);
                var evicted = Assert.Single([r1, r2], row => row.AttachmentActions.PreviewImage is null);
                Assert.Contains("32 MiB", evicted.AttachmentActions.PreviewStatus, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
                await RunWithDispatcherAsync(vm.DisposeAsync().AsTask());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task RunWithDispatcherAsync(Task task)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(15))
        {
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
        await task;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, Func<string> failureContext)
    {
        var sw = Stopwatch.StartNew();
        while (!predicate() && sw.Elapsed < TimeSpan.FromSeconds(15))
        {
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
        Assert.True(predicate(), $"Timed out waiting for headless Files state: {failureContext()}");
    }

    private static byte[] EncodeUncompressedPng(int width, int height, byte r, byte g, byte b, byte a)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        WriteChunk(ms, "IHDR"u8, ihdr);

        var rowBytes = 1 + (width * 4);
        var raw = new byte[rowBytes * height];
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * rowBytes;
            raw[rowStart] = 0; // filter None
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
}
