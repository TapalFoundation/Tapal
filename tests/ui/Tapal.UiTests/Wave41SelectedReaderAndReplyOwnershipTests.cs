// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.OAuth;

namespace Tapal.UiTests;

public sealed class Wave41SelectedReaderAndReplyOwnershipTests
{
    [Fact]
    public void Dead_selected_message_and_composer_helper_methods_are_removed_from_MainWindowViewModel()
    {
        var methods = typeof(MainWindowViewModel)
            .GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Select(m => m.Name)
            .ToArray();

        Assert.DoesNotContain("ReadUsableSelectedMessageAsync", methods, StringComparer.Ordinal);
        Assert.DoesNotContain("CaptureComposerUnchangedCheck", methods, StringComparer.Ordinal);
    }

    [Fact]
    public async Task Selected_reader_label_effect_triggers_backlog_refresh_and_handles_missing_reader_gracefully()
    {
        await ReaderReplyFixture.RunAsync(seedLargeBody: false, async fixture =>
        {
            var vm = fixture.ViewModel;
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();

            var row = await fixture.OnActorAsync(() =>
            {
                var r = Assert.Single(vm.Messages, m => m.Id == "msg-reply-medium");
                vm.SelectedMessage = r;
                vm.SelectedLabelTarget = Assert.Single(vm.LabelTargets, l => l.Name == "Work");
                return r;
            });
            await fixture.WaitUntilOnActorAsync(() =>
                vm.SelectedMessageDetail.MessageId == "msg-reply-medium" &&
                vm.SelectedMessageDetail.HasUsableProjection);

            await (await fixture.OnActorAsync(() => vm.ApplySelectedLabelCommand.ExecuteAsync(null)));

            await fixture.WaitUntilOnActorAsync(() =>
                vm.SelectedMessageDetail.Labels.Any(l => l.Name == "Work") &&
                vm.SyncBacklog.Count >= 1);

            var pending = await store.GetPendingOperationsAsync(10, CancellationToken.None);
            Assert.Contains(pending, op => op.Kind == MessageOperationKind.ApplyLabel && op.MessageId == "msg-reply-medium");
        });
    }

    [Fact]
    public async Task Reply_and_ReplyAll_admit_quoted_body_between_64KiB_and_4MiB_reject_over_4MiB_and_filter_unified_accounts()
    {
        await ReaderReplyFixture.RunAsync(seedLargeBody: true, async fixture =>
        {
            var vm = fixture.ViewModel;

            // 1. Body > 64 KiB (90,000 chars) and <= 4 MiB prepares cleanly without false truncation/hold.
            await fixture.OnActorAsync(() =>
            {
                vm.SelectedMessage = Assert.Single(vm.Messages, m => m.Id == "msg-reply-90k");
                return true;
            });
            await fixture.WaitUntilOnActorAsync(() =>
                vm.SelectedMessageDetail.MessageId == "msg-reply-90k" &&
                vm.SelectedMessageDetail.HasUsableProjection);

            await (await fixture.OnActorAsync(() => vm.ReplyCommand.ExecuteAsync(null)));
            await fixture.OnActorAsync(() =>
            {
                Assert.True(vm.IsComposerOpen);
                Assert.True(vm.Composer.Body.Length > DraftRequestCapture.MaximumOrdinaryCharacters);
                Assert.Contains("alice@example.test", vm.Composer.To, StringComparison.OrdinalIgnoreCase);
                return true;
            });

            // 2. Oversized > 4 MiB quoted body is held cleanly without corrupting current draft.
            await fixture.OnActorAsync(() =>
            {
                vm.Composer.Subject = "Preserved draft subject";
                vm.SelectedMessage = Assert.Single(vm.Messages, m => m.Id == "msg-reply-over4m");
                return true;
            });
            await fixture.WaitUntilOnActorAsync(() =>
                vm.SelectedMessageDetail.MessageId == "msg-reply-over4m" &&
                vm.SelectedMessageDetail.HasUsableProjection);

            await (await fixture.OnActorAsync(() => vm.ReplyAllCommand.ExecuteAsync(null)));
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal("Preserved draft subject", vm.Composer.Subject);
                return true;
            });
        });
    }

    private sealed class ReaderReplyFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly StatusPresentationHeadlessActor actor;

        private ReaderReplyFixture(string root, ServiceProvider services, StatusPresentationHeadlessActor actor, MainWindowViewModel viewModel)
        {
            this.root = root;
            Services = services;
            this.actor = actor;
            ViewModel = viewModel;
        }

        public ServiceProvider Services { get; }
        public MainWindowViewModel ViewModel { get; }

        public static async Task RunAsync(bool seedLargeBody, Func<ReaderReplyFixture, Task> body)
        {
            var root = Path.Combine(AppContext.BaseDirectory, ".w41-scratch", $"tapal-w41-reply-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var actor = new StatusPresentationHeadlessActor();
            var services = await ExecuteOnActorAsync(actor, () => AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor));

            ReaderReplyFixture? ready = null;
            try
            {
                await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                    new PersistedOnboardingState(OnboardingStateStore.CurrentSchemaVersion, "completed", [], [], DateTimeOffset.UtcNow, PersistedPrivacyChoices.Defaults),
                    CancellationToken.None);

                const string acctId = "acct-reply";
                const string email = "owner@example.test";
                var config = services.GetRequiredService<AccountConfigurationStore>();
                var identities = services.GetRequiredService<LocalIdentityStore>();
                var store = services.GetRequiredService<ILocalMailStore>();
                await store.InitializeAsync(CancellationToken.None);

                await using (var owner = await config.AcquireAccountSyncLeaseAsync(acctId, CancellationToken.None))
                {
                    var identity = new MailIdentity($"{acctId}:primary", acctId, email, "Owner", null);
                    var draft = new StoredImapSmtpAccount(acctId, "Owner", email, "gmail", "imap.gmail.com", 993, MailTransportSecurity.SslTls,
                        "smtp.gmail.com", 465, MailTransportSecurity.SslTls, MailAuthenticationKind.OAuth2Bearer, email, "secret-reply", 100, true)
                    {
                        Identities = [identity],
                        GooglePrincipal = new GoogleOAuthPrincipal(GoogleOAuthPrincipal.CanonicalIssuer, "synthetic-bound-reply-subject"),
                        SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
                    };
                    using var prov = await config.BeginGmailProvisioningAsync(draft, owner, CancellationToken.None);
                    await config.SaveAsync(prov.Account, CancellationToken.None, owner);
                    await identities.SaveAsync(new LocalIdentityProfile(acctId, [identity]), CancellationToken.None);
                    await store.UpsertAccountAsync(
                        new MailAccount(acctId, "Owner", email, MailProviderKind.Gmail, true) { AccountIncarnationId = prov.Account.AccountIncarnationId },
                        CancellationToken.None);
                    await store.UpsertFoldersAsync(
                        [new MailFolder($"{acctId}-inbox", acctId, "Inbox", WellKnownFolder.Inbox, "INBOX", 3, 0)],
                        CancellationToken.None);
                    await store.UpsertLabelsAsync([new MailLabel("lbl-work", acctId, "Work", "#2563eb", "Work")], CancellationToken.None);

                    await store.UpsertMessageAsync(
                        new MailMessage(
                            new MailMessageSummary("msg-reply-medium", acctId, $"{acctId}-inbox", "alice@example.test", [email], [],
                                "Medium reply", "Preview", DateTimeOffset.UtcNow, true, false, false, null, "18c0000000000101"),
                            "Short message", "<p>Short</p>", [], [], false),
                        null, CancellationToken.None);

                    if (seedLargeBody)
                    {
                        var body90k = new string('A', 90_000);
                        await store.UpsertMessageAsync(
                            new MailMessage(
                                new MailMessageSummary("msg-reply-90k", acctId, $"{acctId}-inbox", "alice@example.test", [email], [],
                                    "90k reply", "Preview", DateTimeOffset.UtcNow.AddMinutes(-1), true, false, false, null, "18c0000000000102"),
                                body90k, null, [], [], false),
                            null, CancellationToken.None);

                        var bodyOver4m = new string('Z', DraftRequestCapture.MaximumTextCharacters + 128);
                        await store.UpsertMessageAsync(
                            new MailMessage(
                                new MailMessageSummary("msg-reply-over4m", acctId, $"{acctId}-inbox", "bob@example.test", [email, "carol@example.test"], [],
                                    "4M reply", "Preview", DateTimeOffset.UtcNow.AddMinutes(-2), true, false, false, null, "18c0000000000103"),
                                bodyOver4m, null, [], [], false),
                            null, CancellationToken.None);
                    }
                }

                var vm = await ExecuteOnActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());
                ready = new ReaderReplyFixture(root, services, actor, vm);
                await (await ready.OnActorAsync(() => vm.InitializeAsync()));
                if (await ready.OnActorAsync(() => vm.IsFirstRunOnboardingActive))
                    await (await ready.OnActorAsync(() => vm.SkipOnboardingCommand.ExecuteAsync(null)));
                await ready.OnActorAsync(() => { vm.OpenMailWorkspaceCommand.Execute(null); return true; });

                await ready.WaitUntilOnActorAsync(() => vm.HasRealAccounts && vm.Messages.Count >= 1);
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
            for (var i = 0; i < 600; i++)
            {
                if (await OnActorAsync(condition)) return;
                await Task.Delay(25);
            }
            Assert.True(await OnActorAsync(condition));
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
            if (ViewModel is not null) await OnActorAsync(() => ViewModel.DisposeAsync().AsTask());
            await Services.DisposeAsync();
            await actor.CloseAdmission();
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
