// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class Wave41FilesCustodyAndPreviewTests
{
    [Fact]
    public async Task Files_preview_admits_uppercase_PNG_enforces_encoded_bounds_and_rejects_corrupt_bytes()
    {
        byte[] validSmallPng = EncodePngBytes(32, 32, SKColors.SeaGreen);

        Assert.Null(BoundedImagePreview.TryDecode(new byte[(25 * 1024 * 1024) + 1]));
        Assert.Null(BoundedImagePreview.TryDecode([1, 2, 3, 4]));

        await FilesCustodyFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAttachmentAsync("acct-1", "msg-u1", "UPPERCASE-ICON.PNG", "image/png", validSmallPng);
            await fixture.SeedAttachmentAsync("acct-1", "msg-bin", "payload.xyz", "application/octet-stream", [1, 2, 3, 4, 5]);

            var vm = fixture.ViewModel;
            await fixture.OpenFilesAndRefreshAsync();

            var upperRow = await fixture.OnActorAsync(() => Assert.Single(vm.AttachmentMemoryItems, x => x.Name == "UPPERCASE-ICON.PNG"));
            var binRow = await fixture.OnActorAsync(() => Assert.Single(vm.AttachmentMemoryItems, x => x.Name == "payload.xyz"));

            await (await fixture.OnActorAsync(() => upperRow.AttachmentActions.PreviewCommand.ExecuteAsync(null)));
            await (await fixture.OnActorAsync(() => binRow.AttachmentActions.PreviewCommand.ExecuteAsync(null)));

            await fixture.OnActorAsync(() =>
            {
                // Non-image binary hits generic binary metadata status; .PNG uppercase enters image preview admission path.
                Assert.Contains("Binary preview is limited", binRow.AttachmentActions.PreviewStatus, StringComparison.Ordinal);
                Assert.DoesNotContain("Binary preview is limited", upperRow.AttachmentActions.PreviewStatus, StringComparison.Ordinal);
                return true;
            });
        });
    }

    [Fact]
    public async Task Files_SourceMail_holds_when_attachment_is_removed_before_handoff_and_cross_account_switches_cleanly()
    {
        await FilesCustodyFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAttachmentAsync("acct-1", "msg-src-1", "contract-1.txt", "text/plain", Encoding.UTF8.GetBytes("alpha text"));
            await fixture.SeedAttachmentAsync("acct-2", "msg-src-2", "contract-2.txt", "text/plain", Encoding.UTF8.GetBytes("beta text"));

            var vm = fixture.ViewModel;
            await fixture.OpenFilesAndRefreshAsync();

            var row2 = await fixture.OnActorAsync(() => Assert.Single(vm.AttachmentMemoryItems, x => x.Name == "contract-2.txt"));
            Assert.True(await fixture.OnActorAsync(() => row2.CanOpenSource));

            // Delete attachment row in encrypted SQLite after Files list loaded, then trigger Source Mail -> must hold with feedback.
            var dbKey = await fixture.Services.GetRequiredService<ISecretStore>().ReadAsync("tapal.local-store.key", CancellationToken.None);
            Assert.False(string.IsNullOrWhiteSpace(dbKey));
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fixture.DatabasePath, Pooling = false }.ToString()))
            {
                await conn.OpenAsync();
                await using (var keyCmd = conn.CreateCommand())
                {
                    keyCmd.CommandText = $"PRAGMA key = '{dbKey!.Replace("'", "''")}';";
                    await keyCmd.ExecuteNonQueryAsync();
                }
                await using var del = conn.CreateCommand();
                del.CommandText = "DELETE FROM attachments WHERE id = $id;";
                del.Parameters.AddWithValue("$id", row2.Item.Attachment.Id);
                Assert.Equal(1, await del.ExecuteNonQueryAsync());
            }

            await (await fixture.OnActorAsync(() => row2.OpenSourceCommand.ExecuteAsync(null)));
            await fixture.OnActorAsync(() =>
            {
                Assert.Contains("could not be confirmed", vm.AttachmentMemoryFeedback, StringComparison.OrdinalIgnoreCase);
                return true;
            });

            // Valid Source Mail navigation on intact contract-1.txt navigates cleanly.
            await fixture.OpenFilesAndRefreshAsync();
            var row1 = await fixture.OnActorAsync(() => Assert.Single(vm.AttachmentMemoryItems, x => x.Name == "contract-1.txt"));
            await (await fixture.OnActorAsync(() => row1.OpenSourceCommand.ExecuteAsync(null)));
            await fixture.WaitUntilOnActorAsync(() => vm.SelectedMessage?.Id == "msg-src-1");
        });
    }

    [Fact]
    public async Task Files_unsafe_block_fanouts_to_duplicate_rows_and_disarms_open_confirmation_monotonically()
    {
        byte[] exeBytes = [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00];
        await FilesCustodyFixture.RunAsync(async fixture =>
        {
            await fixture.SeedAttachmentAsync("acct-1", "msg-u-a", "dup-a.bin", "application/octet-stream", exeBytes);
            await fixture.SeedAttachmentAsync("acct-2", "msg-u-b", "dup-b.bin", "application/octet-stream", exeBytes);

            var vm = fixture.ViewModel;
            await fixture.OpenFilesAndRefreshAsync();

            var rowA = await fixture.OnActorAsync(() => Assert.Single(vm.AttachmentMemoryItems, x => x.Name == "dup-a.bin"));
            var rowB = await fixture.OnActorAsync(() => Assert.Single(vm.AttachmentMemoryItems, x => x.Name == "dup-b.bin"));

            // First click on rowB arms Open confirmation.
            await (await fixture.OnActorAsync(() => rowB.AttachmentActions.OpenCommand.ExecuteAsync(null)));
            await fixture.OnActorAsync(() => { Assert.True(rowB.AttachmentActions.IsOpenConfirmationArmed); return true; });

            // Previewing rowA detects unsafe content and fans block monotonically out to rowB, disarming its open confirmation.
            await (await fixture.OnActorAsync(() => rowA.AttachmentActions.PreviewCommand.ExecuteAsync(null)));

            await fixture.OnActorAsync(() =>
            {
                Assert.True(rowA.AttachmentActions.IsContentBlocked);
                Assert.True(rowB.AttachmentActions.IsContentBlocked);
                Assert.False(rowB.AttachmentActions.IsOpenConfirmationArmed);
                Assert.False(rowB.AttachmentActions.CanOpen);
                Assert.False(rowB.AttachmentActions.CanSave);
                Assert.False(rowB.AttachmentActions.CanPreview);
                return true;
            });
        });
    }

    private static byte[] EncodePngBytes(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class FilesCustodyFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly StatusPresentationHeadlessActor actor;

        private FilesCustodyFixture(string root, ServiceProvider services, StatusPresentationHeadlessActor actor, MainWindowViewModel viewModel)
        {
            this.root = root;
            Services = services;
            this.actor = actor;
            ViewModel = viewModel;
            DatabasePath = Path.Combine(services.GetRequiredService<IPlatformServices>().Paths.DataDirectory, "tapal.db");
        }

        public ServiceProvider Services { get; }
        public MainWindowViewModel ViewModel { get; }
        public string DatabasePath { get; }

        public static async Task RunAsync(Func<FilesCustodyFixture, Task> body)
        {
            var root = Path.Combine(AppContext.BaseDirectory, ".w41-scratch", $"tapal-w41-files-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var actor = new StatusPresentationHeadlessActor();
            var services = await ExecuteOnActorAsync(actor, () => AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor));

            FilesCustodyFixture? ready = null;
            try
            {
                await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                    new PersistedOnboardingState(OnboardingStateStore.CurrentSchemaVersion, "completed", [], [], DateTimeOffset.UtcNow, PersistedPrivacyChoices.Defaults),
                    CancellationToken.None);

                await SeedAccountAsync(services, "acct-1", "Account One", "one@example.test");
                await SeedAccountAsync(services, "acct-2", "Account Two", "two@example.test");

                var vm = await ExecuteOnActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());
                ready = new FilesCustodyFixture(root, services, actor, vm);
                var initTask = await ready.OnActorAsync(() => vm.InitializeAsync());
                await initTask;
                if (await ready.OnActorAsync(() => vm.IsFirstRunOnboardingActive))
                {
                    await (await ready.OnActorAsync(() => vm.SkipOnboardingCommand.ExecuteAsync(null)));
                }

                await body(ready);
            }
            finally
            {
                if (ready is not null)
                {
                    await ready.DisposeAsync();
                }
                else
                {
                    await services.DisposeAsync();
                    await actor.CloseAdmission();
                    SqliteConnection.ClearAllPools();
                    try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }

        public Task<T> OnActorAsync<T>(Func<T> action) => ExecuteOnActorAsync(actor, action);

        public async Task WaitUntilOnActorAsync(Func<bool> condition)
        {
            for (var i = 0; i < 80; i++)
            {
                if (await OnActorAsync(condition)) return;
                await Task.Delay(25);
            }
            Assert.True(await OnActorAsync(condition));
        }

        public async Task OpenFilesAndRefreshAsync()
        {
            await OnActorAsync(() => { ViewModel.OpenFilesCompanionCommand.Execute(null); return true; });
            await (await OnActorAsync(() => ViewModel.WaitForCompanionLoadAsync()));
            await (await OnActorAsync(() => ViewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null)));
            await WaitUntilOnActorAsync(() => !ViewModel.IsFilesLoadingState);
        }

        public async Task SeedAttachmentAsync(string accountId, string messageId, string fileName, string contentType, byte[] payload)
        {
            var store = Services.GetRequiredService<ILocalMailStore>();
            var msg = new MailMessage(
                new MailMessageSummary(messageId, accountId, $"{accountId}-inbox", "sender@example.test", ["one@example.test"], [],
                    $"Msg {fileName}", "Body", DateTimeOffset.UtcNow, true, false, true, $"thread-{messageId}", $"prov-{messageId}"),
                "Body", "<p>Body</p>", [], [], false);
            await store.UpsertMessageAsync(msg, null, CancellationToken.None);
            await store.SaveAttachmentAsync(messageId, fileName, contentType, new MemoryStream(payload), CancellationToken.None);
        }

        private static async Task SeedAccountAsync(ServiceProvider services, string accountId, string name, string email)
        {
            var config = services.GetRequiredService<AccountConfigurationStore>();
            var store = services.GetRequiredService<ILocalMailStore>();
            await using var lease = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var draft = new StoredImapSmtpAccount(accountId, name, email, "custom-imap-smtp", "imap.example.com", 993, MailTransportSecurity.SslTls,
                "smtp.example.com", 587, MailTransportSecurity.StartTls, MailAuthenticationKind.AppPassword, email, $"secret-{accountId}", 100, true)
            { SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall };
            using var provisioning = await config.BeginImapProvisioningAsync(draft, lease, CancellationToken.None);
            await config.SaveAsync(provisioning.Account, CancellationToken.None, lease);
            await store.UpsertAccountAsync(
                new MailAccount(accountId, name, email, MailProviderKind.ImapSmtp, true) { AccountIncarnationId = provisioning.Account.AccountIncarnationId },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder($"{accountId}-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);
        }

        private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var submission = host.TrySubmitNormal(() =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
                throw new InvalidOperationException($"Headless actor refused turn: {submission.Admission}.");
            await submission.Receipt.Settlement;
            return await tcs.Task;
        }

        public async ValueTask DisposeAsync()
        {
            if (ViewModel is not null)
            {
                await OnActorAsync(() => ViewModel.DisposeAsync().AsTask());
            }
            await Services.DisposeAsync();
            await actor.CloseAdmission();
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
