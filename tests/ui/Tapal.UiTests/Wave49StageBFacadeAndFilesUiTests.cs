// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections;
using System.Collections.Specialized;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;
using Tapal.Providers.ImapSmtp.Sync;
using DomainWellKnownFolder = Tapal.Core.Domain.WellKnownFolder;

namespace Tapal.UiTests;

public sealed class Wave49StageBFacadeAndFilesUiTests
{
    [Fact]
    public void L1214_stage_b_message_rows_collection_hold_copy_enumeration_fault_and_disposal()
    {
        var collection = new MessageRowsCollection();
        var list = (IList)collection;
        Assert.True(list.IsReadOnly);
        Assert.True(list.IsFixedSize);

        var rowA = new MessageRowViewModel(CreateSummary("msg-w49-a", "Alpha Subject"));
        var rowB = new MessageRowViewModel(CreateSummary("msg-w49-b", "Beta Subject"));
        var rowC = new MessageRowViewModel(CreateSummary("msg-w49-c", "Gamma Subject"));

        Assert.Throws<NotSupportedException>(() => list[0] = rowA);
        Assert.Throws<NotSupportedException>(() => list.Add(rowA));
        Assert.Throws<NotSupportedException>(() => list.Clear());
        Assert.Throws<NotSupportedException>(() => list.Insert(0, rowA));
        Assert.Throws<NotSupportedException>(() => list.Remove(rowA));
        Assert.Throws<NotSupportedException>(() => list.RemoveAt(0));

        var held = false;
        long generation = 1;
        collection.BindHoldProbe(() => held, () => Volatile.Read(ref generation));
        collection.ReplaceAll([rowA, rowB]);
        Assert.Equal(2, collection.Count);
        Assert.Equal(2, collection.StagedCount);
        Assert.True(collection.StagedContains(rowA));

        // Active hold masks visible reads without altering staged backing count.
        held = true;
        Assert.Empty(collection);
        Assert.Equal(-1, list.IndexOf(rowA));
        Assert.False(list.Contains(rowA));
        Assert.Throws<IndexOutOfRangeException>(() => collection[0]);
        using (var heldEnum = collection.GetEnumerator())
        {
            Assert.False(heldEnum.MoveNext());
        }
        var heldCopyTarget = new MessageRowViewModel[2];
        list.CopyTo(heldCopyTarget, 0);
        Assert.Null(heldCopyTarget[0]);

        // Release hold; verify RevocableEnumerator stops if generation advances mid-enumeration.
        held = false;
        using (var revocable = collection.GetEnumerator())
        {
            Assert.True(revocable.MoveNext());
            Assert.Same(rowA, revocable.Current);
            Interlocked.Increment(ref generation);
            Assert.False(revocable.MoveNext());
        }

        // Array.Copy / CopyTo generation race fails closed with InvalidOperationException.
        var raceReads = 0;
        collection.BindHoldProbe(() => held, () => Interlocked.Increment(ref raceReads) >= 3 ? 2L : 1L);
        Assert.Throws<InvalidOperationException>(() => ((ICollection)collection).CopyTo(new MessageRowViewModel[2], 0));
        collection.BindHoldProbe(() => held, () => Volatile.Read(ref generation));

        // Faulting observer A during Reset while reentrant ReplaceAll([rowC]) installs B:
        // callback exception survives while newer B remains visible and uncorrupted.
        var swappedToC = false;
        collection.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Reset && !swappedToC)
            {
                swappedToC = true;
                collection.ReplaceAll([rowC]);
                throw new InvalidOperationException("Simulated A observer fault");
            }
        };

        var fault = Assert.Throws<InvalidOperationException>(() => collection.NotifyVisibleStateChanged());
        Assert.Contains("Simulated A observer fault", fault.Message, StringComparison.Ordinal);
        Assert.Single(collection);
        Assert.Same(rowC, collection[0]);
        Assert.False(collection.StagedContains(rowA));

        // ReleaseForOwnerDisposal clears staged state, handlers, and rejects subsequent BindHoldProbe.
        collection.ReleaseForOwnerDisposal();
        Assert.Empty(collection);
        Assert.Equal(0, collection.StagedCount);
        Assert.Throws<ObjectDisposedException>(() => collection.BindHoldProbe(() => false, () => 0));
    }

    [Fact]
    public async Task L1267_original_account_recovery_claim_two_click_disclosure_and_post_sync_reverification()
    {
        var gateway = new FakeRecoverableImapGateway();
        await using var fixture = await FilesRecoveryUiFixture.CreateAsync(gateway, seedExecAttachment: false);
        var vm = fixture.ViewModel;
        var configStore = fixture.Services.GetRequiredService<AccountConfigurationStore>();

        // Part A: Direct OriginalAccountSyncClaim + SyncOriginalAccountAsync matrix.
        var claim = await fixture.SyncCoordinator.CaptureOriginalAccountSyncClaimAsync(
            fixture.AccountId, fixture.AccountIncarnationId, CancellationToken.None);
        Assert.NotNull(claim);

        // 1. Writer lease contention -> HeldWriterBusy with 0 provider calls.
        await using (var busyLease = await configStore.AcquireAccountSyncLeaseAsync(fixture.AccountId, CancellationToken.None))
        {
            var busyResult = await fixture.SyncCoordinator.SyncOriginalAccountAsync(claim!, CancellationToken.None);
            Assert.Equal(OriginalAccountSyncOutcome.HeldWriterBusy, busyResult.Outcome);
            Assert.False(busyResult.ProviderMayHaveStarted);
            Assert.Equal(0, gateway.ListFoldersCalls);
        }

        // 2. Gateway IOException after ListFolders is handled inside SyncConfiguredAccountAsync -> SettledAfterEffectAdmission with non-Connected health.
        gateway.ThrowOnFetchSummaries = true;
        var faultHealthResult = await fixture.SyncCoordinator.SyncOriginalAccountAsync(claim!, CancellationToken.None);
        Assert.Equal(OriginalAccountSyncOutcome.SettledAfterEffectAdmission, faultHealthResult.Outcome);
        Assert.True(faultHealthResult.ProviderMayHaveStarted);
        Assert.NotNull(faultHealthResult.Health);
        Assert.NotEqual(SyncHealthState.Connected, faultHealthResult.Health!.State);
        Assert.Equal(1, gateway.ListFoldersCalls);
        gateway.ThrowOnFetchSummaries = false;

        // 3. Cancellation after ListFolders (ProviderMayHaveStarted = true) -> OutcomeUnknownAfterEffectAdmission.
        using var midSyncCts = new CancellationTokenSource();
        gateway.OnFetchSummaries = () => midSyncCts.Cancel();
        var unknownResult = await fixture.SyncCoordinator.SyncOriginalAccountAsync(claim!, midSyncCts.Token);
        gateway.OnFetchSummaries = null;
        Assert.Equal(OriginalAccountSyncOutcome.OutcomeUnknownAfterEffectAdmission, unknownResult.Outcome);
        Assert.True(unknownResult.ProviderMayHaveStarted);
        Assert.Null(unknownResult.Health);
        Assert.Equal(2, gateway.ListFoldersCalls);

        // 4. Account mutation invalidates prior claim -> HeldOriginalChanged (0 additional gateway calls).
        var mutatedClaim = await fixture.SyncCoordinator.CaptureOriginalAccountSyncClaimAsync(
            fixture.AccountId, fixture.AccountIncarnationId, CancellationToken.None);
        Assert.NotNull(mutatedClaim);
        await using (var lease = await configStore.AcquireAccountSyncLeaseAsync(fixture.AccountId, CancellationToken.None))
        {
            var existing = Assert.Single(await configStore.ListAsync(CancellationToken.None), a => a.AccountId == fixture.AccountId);
            await configStore.SaveAsync(existing with { ImapPort = existing.ImapPort + 1 }, CancellationToken.None, lease);
        }
        var changedResult = await fixture.SyncCoordinator.SyncOriginalAccountAsync(mutatedClaim!, CancellationToken.None);
        Assert.Equal(OriginalAccountSyncOutcome.HeldOriginalChanged, changedResult.Outcome);
        Assert.False(changedResult.ProviderMayHaveStarted);
        Assert.Equal(2, gateway.ListFoldersCalls);

        // Restore original port before live ViewModel two-click recovery test.
        await using (var lease = await configStore.AcquireAccountSyncLeaseAsync(fixture.AccountId, CancellationToken.None))
        {
            var existing = Assert.Single(await configStore.ListAsync(CancellationToken.None), a => a.AccountId == fixture.AccountId);
            await configStore.SaveAsync(existing with { ImapPort = 993 }, CancellationToken.None, lease);
        }

        // Part B: Live MainWindowViewModel RecoverCommand two-click flow on deleted physical blob.
        var backupBlobBytes = await File.ReadAllBytesAsync(fixture.CleanBlobPath);
        File.Delete(fixture.CleanBlobPath);
        Assert.False(File.Exists(fixture.CleanBlobPath));

        await fixture.OpenFilesAndSearchAsync();
        var row = await fixture.OnActorAsync(() =>
            Assert.Single(vm.AttachmentMemoryItems, r => r.Name == "clean-report.txt"));

        // Click 1 arms recovery confirmation with explicit full-sync disclosure and zero sync calls.
        var callsBeforeClick1 = gateway.ListFoldersCalls;
        await fixture.ExecuteOnActorAsync(() => row.AttachmentActions.RecoverCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.True(row.AttachmentActions.IsRecoveryConfirmationArmed);
            Assert.Contains("Confirm to start a full sync of this original account",
                vm.AttachmentMemoryFeedback + "\n" + vm.StatusText + "\n" + row.AttachmentActions.PreviewStatus, StringComparison.Ordinal);
        });
        Assert.Equal(callsBeforeClick1, gateway.ListFoldersCalls);
        Assert.Empty(vm.CaptureFilesOriginalSyncEffectReceipts());

        // Click 2 executes full sync; blob remains absent so post-sync reverification reports still missing.
        await fixture.ExecuteOnActorAsync(() => row.AttachmentActions.RecoverCommand.ExecuteAsync(null));
        Assert.Equal(callsBeforeClick1 + 1, gateway.ListFoldersCalls);
        Assert.Single(vm.CaptureFilesOriginalSyncEffectReceipts());
        await fixture.OnActorAsync(() =>
        {
            Assert.Contains("Original attachment still missing",
                vm.AttachmentMemoryFeedback + "\n" + vm.StatusText + "\n" + row.AttachmentActions.PreviewStatus, StringComparison.Ordinal);
        });

        // Simulate provider sync restoring the exact original attachment bytes on disk during Click 2.
        gateway.OnListFolders = () =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fixture.CleanBlobPath)!);
            File.WriteAllBytes(fixture.CleanBlobPath, backupBlobBytes);
        };

        await fixture.OpenFilesAndSearchAsync();
        row = await fixture.OnActorAsync(() =>
            Assert.Single(vm.AttachmentMemoryItems, r => r.Name == "clean-report.txt"));
        await fixture.ExecuteOnActorAsync(() => row.AttachmentActions.RecoverCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() => Assert.True(row.AttachmentActions.IsRecoveryConfirmationArmed));
        await fixture.ExecuteOnActorAsync(() => row.AttachmentActions.RecoverCommand.ExecuteAsync(null));
        gateway.OnListFolders = null;

        Assert.Equal(callsBeforeClick1 + 2, gateway.ListFoldersCalls);
        Assert.Equal(2, vm.CaptureFilesOriginalSyncEffectReceipts().Count);
        await fixture.OnActorAsync(() =>
        {
            Assert.Contains("Original attachment available",
                vm.AttachmentMemoryFeedback + "\n" + vm.StatusText + "\n" + row.AttachmentActions.PreviewStatus, StringComparison.Ordinal);
        });

        // Subsequent Preview reads and displays the restored verified payload.
        await fixture.ExecuteOnActorAsync(() => row.AttachmentActions.PreviewCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.Contains("Clean verified Files payload", row.AttachmentActions.PreviewText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task L1266_L1264_serialized_unsafe_block_disarms_recovery_and_persists_monotonically_across_requery()
    {
        var gateway = new FakeRecoverableImapGateway();
        await using var fixture = await FilesRecoveryUiFixture.CreateAsync(gateway, seedExecAttachment: true);
        var vm = fixture.ViewModel;

        // Delete payload.bin physical blob while leaving duplicate payload-copy.bin intact.
        File.Delete(fixture.ExecBlobPath!);
        await fixture.OpenFilesAndSearchAsync();

        var (missingExecRow, intactExecCopyRow) = await fixture.OnActorAsync(() => (
            Assert.Single(vm.AttachmentMemoryItems, r => r.Name == "payload.bin"),
            Assert.Single(vm.AttachmentMemoryItems, r => r.Name == "payload-copy.bin")));

        // Arm Recover on payload.bin, then Preview intact identical MZ bytes on payload-copy.bin.
        await fixture.ExecuteOnActorAsync(() => missingExecRow.AttachmentActions.RecoverCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() => Assert.True(missingExecRow.AttachmentActions.IsRecoveryConfirmationArmed));

        await fixture.ExecuteOnActorAsync(() => intactExecCopyRow.AttachmentActions.PreviewCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.True(intactExecCopyRow.AttachmentActions.IsContentBlocked);
            Assert.True(missingExecRow.AttachmentActions.IsContentBlocked);
            Assert.False(missingExecRow.AttachmentActions.IsRecoveryConfirmationArmed);
            Assert.False(missingExecRow.AttachmentActions.CanRecover);
            Assert.False(missingExecRow.AttachmentActions.CanPreview);
            Assert.False(missingExecRow.AttachmentActions.CanSave);
            Assert.False(missingExecRow.AttachmentActions.CanOpen);
            Assert.False(missingExecRow.CanUseInComposer);
        });

        // Serialized Recover click on blocked key must start zero provider syncs or receipts.
        await fixture.ExecuteOnActorAsync(() => missingExecRow.AttachmentActions.RecoverCommand.ExecuteAsync(null));
        Assert.Equal(0, gateway.ListFoldersCalls);
        Assert.Empty(vm.CaptureFilesOriginalSyncEffectReceipts());

        // Reset Files page away and back -> newly constructed rows remain blocked monotonically (L1264).
        await fixture.OnActorAsync(() => vm.AttachmentMemorySearchText = "clean-report");
        await fixture.ExecuteOnActorAsync(() => vm.SearchAttachmentMemoryCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() => Assert.DoesNotContain(vm.AttachmentMemoryItems, r => r.Name == "payload.bin"));

        await fixture.OnActorAsync(() => vm.AttachmentMemorySearchText = string.Empty);
        await fixture.ExecuteOnActorAsync(() => vm.SearchAttachmentMemoryCommand.ExecuteAsync(null));

        var (requeriedMissing, requeriedCopy) = await fixture.OnActorAsync(() => (
            Assert.Single(vm.AttachmentMemoryItems, r => r.Name == "payload.bin"),
            Assert.Single(vm.AttachmentMemoryItems, r => r.Name == "payload-copy.bin")));
        Assert.NotSame(missingExecRow, requeriedMissing);
        Assert.NotSame(intactExecCopyRow, requeriedCopy);
        await fixture.OnActorAsync(() =>
        {
            Assert.True(requeriedMissing.AttachmentActions.IsContentBlocked);
            Assert.True(requeriedCopy.AttachmentActions.IsContentBlocked);
            Assert.False(requeriedMissing.AttachmentActions.CanRecover);
            Assert.False(requeriedCopy.AttachmentActions.CanPreview);
        });
    }

    [Fact]
    public async Task L1279_L1255_files_visible_rows_collection_and_ABA_surface_epoch_revocation()
    {
        // Part A: FilesVisibleRowsCollection facade contract (read-only IList, hold mask, faulted B preservation, disposal).
        var filesFacade = new FilesVisibleRowsCollection();
        var iList = (IList)filesFacade;
        Assert.True(iList.IsReadOnly);
        Assert.True(iList.IsFixedSize);

        var metadata1 = new AttachmentMetadata("att-f-1", "one.txt", "text/plain", 4, "hash1", "k1");
        var metadata2 = new AttachmentMetadata("att-f-2", "two.txt", "text/plain", 4, "hash2", "k2");
        var itemVm1 = CreateStandaloneFilesRow(metadata1);
        var itemVm2 = CreateStandaloneFilesRow(metadata2);

        Assert.Throws<NotSupportedException>(() => iList.Add(itemVm1));
        Assert.Throws<NotSupportedException>(() => iList.Remove(itemVm1));

        var facadeHeld = false;
        long facadeGen = 1;
        filesFacade.BindHoldProbe(() => facadeHeld, () => Volatile.Read(ref facadeGen));
        filesFacade.ReplaceAll([itemVm1]);
        Assert.Single(filesFacade);

        facadeHeld = true;
        Assert.Empty(filesFacade);
        Assert.False(iList.Contains(itemVm1));
        facadeHeld = false;

        var retainedFailures = new List<Exception>();
        var swapped = false;
        filesFacade.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Reset && !swapped)
            {
                swapped = true;
                filesFacade.ReplaceAll([itemVm2]);
                throw new InvalidOperationException("Simulated Files A observer fault");
            }
        };

        var facadeFault = Assert.Throws<InvalidOperationException>(() =>
            filesFacade.NotifyVisibleStateChanged(null, retainedFailures.Add));
        Assert.Contains("Simulated Files A observer fault", facadeFault.Message, StringComparison.Ordinal);
        Assert.Single(retainedFailures);
        Assert.Single(filesFacade);
        Assert.Same(itemVm2, filesFacade[0]);

        filesFacade.ReleaseForOwnerDisposal();
        Assert.Empty(filesFacade);
        Assert.Throws<ObjectDisposedException>(() => filesFacade.BindHoldProbe(() => false, () => 0));

        // Part B: Live MainWindowViewModel A -> B -> A surface epoch revocation under headless actor (liveUiPresentationActor: false).
        var gateway = new FakeRecoverableImapGateway();
        await using var fixture = await FilesRecoveryUiFixture.CreateAsync(gateway, seedExecAttachment: false);
        var vm = fixture.ViewModel;

        await fixture.OpenFilesAndSearchAsync();
        var originalRow = await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.HasVisibleAttachmentMemoryItems);
            var row = Assert.Single(vm.AttachmentMemoryItems, r => r.Name == "clean-report.txt");
            Assert.True(row.AttachmentActions.HasActionLease);
            Assert.True(row.AttachmentActions.CanPreview);
            Assert.True(row.AttachmentActions.CanSave);
            Assert.True(row.AttachmentActions.CanOpen);
            Assert.True(row.AttachmentActions.CanRecover);
            Assert.True(row.CanUseInComposer);
            Assert.True(row.CanOpenSource);
            return row;
        });

        // Switch companion to Contacts (B) -> revokes original Files row capability immediately.
        await fixture.OnActorAsync(() => vm.OpenContactsCompanionCommand.Execute(null));
        await fixture.WaitForCompanionLoadAsync();

        await fixture.OnActorAsync(() =>
        {
            Assert.False(originalRow.AttachmentActions.HasActionLease);
            Assert.False(originalRow.AttachmentActions.CanPreview);
            Assert.False(originalRow.AttachmentActions.CanSave);
            Assert.False(originalRow.AttachmentActions.CanOpen);
            Assert.False(originalRow.AttachmentActions.CanRecover);
            Assert.False(originalRow.CanUseInComposer);
            Assert.False(originalRow.CanOpenSource);
        });

        // Return to Files (A) with identical search query -> mints fresh row under new surface epoch; old row stays dead.
        await fixture.OpenFilesAndSearchAsync();
        var newRow = await fixture.OnActorAsync(() =>
            Assert.Single(vm.AttachmentMemoryItems, r => r.Name == "clean-report.txt"));
        Assert.NotSame(originalRow, newRow);

        await fixture.OnActorAsync(() =>
        {
            Assert.False(originalRow.AttachmentActions.HasActionLease);
            Assert.False(originalRow.AttachmentActions.CanPreview);
            Assert.True(newRow.AttachmentActions.HasActionLease);
            Assert.True(newRow.AttachmentActions.CanPreview);
        });

        // Calling Preview on permanently revoked old row must neither populate its preview text nor affect newRow.
        await fixture.ExecuteOnActorAsync(() => originalRow.AttachmentActions.PreviewCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.Equal(string.Empty, originalRow.AttachmentActions.PreviewText);
            Assert.True(newRow.AttachmentActions.HasActionLease);
        });
    }

    private static MailMessageSummary CreateSummary(string id, string subject) =>
        new(
            id,
            "acct-w49-facade",
            "inbox-w49",
            "sender@example.test",
            ["reader@example.test"],
            [],
            subject,
            "Preview",
            DateTimeOffset.UtcNow,
            IsRead: false,
            IsFlagged: false,
            HasAttachments: false,
            ThreadId: $"thread-{id}",
            ProviderMessageId: $"pid-{id}");

    private static AttachmentMemoryItemViewModel CreateStandaloneFilesRow(AttachmentMetadata metadata) =>
        new(
            new AttachmentMemoryItem(
                metadata,
                "msg-standalone",
                "acct-standalone",
                "Standalone",
                "standalone@example.test",
                IsAccountEnabled: true,
                MessageSubject: "Subject",
                Sender: "sender@example.test",
                MessageDate: DateTimeOffset.UtcNow,
                MatchingContentCount: 1,
                IsAvailableLocally: true),
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask);

    private sealed class FakeRecoverableImapGateway : IImapGateway
    {
        private int listFoldersCalls;
        public int ListFoldersCalls => Volatile.Read(ref listFoldersCalls);
        public bool ThrowOnFetchSummaries { get; set; }
        public Action? OnListFolders { get; set; }
        public Action? OnFetchSummaries { get; set; }

        public Task<IReadOnlyList<RemoteMailFolder>> ListFoldersAsync(
            ImapSmtpAccountSettings settings, string secret, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref listFoldersCalls);
            OnListFolders?.Invoke();
            return Task.FromResult<IReadOnlyList<RemoteMailFolder>>(
                [new RemoteMailFolder("INBOX", "Inbox", "INBOX", DomainWellKnownFolder.Inbox, 1, 0, false)]);
        }

        public Task<IReadOnlyList<RemoteMessageSummary>> FetchMessageSummariesAsync(
            ImapSmtpAccountSettings settings, string secret, RemoteMailFolder folder, int limit, CancellationToken cancellationToken)
        {
            OnFetchSummaries?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (ThrowOnFetchSummaries)
            {
                throw new IOException("Simulated transient IMAP summary timeout");
            }
            return Task.FromResult<IReadOnlyList<RemoteMessageSummary>>([]);
        }

        public Task<IReadOnlyList<RemoteMessageSummary>> SearchMessageSummariesAsync(
            ImapSmtpAccountSettings settings, string secret, RemoteMailFolder folder, int limit, RemoteMessageSearchQuery query, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RemoteMessageSummary>>([]);

        public Task<RemoteMessage?> FetchMessageAsync(
            ImapSmtpAccountSettings settings, string secret, RemoteMailFolder folder, string providerMessageId, CancellationToken cancellationToken) =>
            Task.FromResult<RemoteMessage?>(null);

        public Task SaveDraftAsync(
            ImapSmtpAccountSettings settings, string secret, SendMailRequest draft, string draftsFolderProviderPath, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<RemoteMessageMoveResult> MoveMessageAsync(
            ImapSmtpAccountSettings settings, string secret, RemoteMessageLocation message, string destinationFolderProviderPath, CancellationToken cancellationToken) =>
            Task.FromResult(new RemoteMessageMoveResult(new RemoteMessageLocation(destinationFolderProviderPath, message.ProviderMessageId, 1), 1, 1));

        public Task DeleteMessageAsync(
            ImapSmtpAccountSettings settings, string secret, RemoteMessageLocation message, bool permanent, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task SetMessageFlagsAsync(
            ImapSmtpAccountSettings settings, string secret, RemoteMessageLocation message, bool? isRead, bool? isFlagged, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class FakeSmtpGateway : ISmtpGateway
    {
        public Task<SendMailResult> SendAsync(
            ImapSmtpAccountSettings settings, string secret, SendMailRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new SendMailResult(true, "sent-w49", DateTimeOffset.UtcNow));
    }

    private sealed class FakePop3Gateway : IPop3Gateway
    {
        public Task<IReadOnlyList<RemoteMessage>> ImportMessagesAsync(
            ImapSmtpAccountSettings settings, string secret, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RemoteMessage>>([]);
    }

    private sealed class FilesRecoveryUiFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;
        private readonly StatusPresentationHeadlessActor actor;

        private FilesRecoveryUiFixture(
            string root,
            ServiceProvider services,
            StatusPresentationHeadlessActor actor,
            MainWindowViewModel viewModel,
            BackgroundSyncCoordinator syncCoordinator,
            string accountId,
            string accountIncarnationId,
            string cleanBlobPath,
            string? execBlobPath)
        {
            this.root = root;
            this.services = services;
            this.actor = actor;
            ViewModel = viewModel;
            SyncCoordinator = syncCoordinator;
            AccountId = accountId;
            AccountIncarnationId = accountIncarnationId;
            CleanBlobPath = cleanBlobPath;
            ExecBlobPath = execBlobPath;
        }

        public ServiceProvider Services => services;
        public MainWindowViewModel ViewModel { get; }
        public BackgroundSyncCoordinator SyncCoordinator { get; }
        public string AccountId { get; }
        public string AccountIncarnationId { get; }
        public string CleanBlobPath { get; }
        public string? ExecBlobPath { get; }

        public static async Task<FilesRecoveryUiFixture> CreateAsync(FakeRecoverableImapGateway gateway, bool seedExecAttachment)
        {
            var root = Path.Combine(Path.GetTempPath(), $"tapal-w49-files-ui-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var actor = new StatusPresentationHeadlessActor();
            var services = await ExecuteOnActorAsync(actor, () =>
                AppCompositionRoot.Build(
                    root,
                    prefersReducedMotion: false,
                    prefersDarkTheme: false,
                    platformServices: platform,
                    liveUiPresentationActor: false,
                    headlessPresentationActor: actor.Binding,
                    mcpPresentationHost: actor));

            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(
                    OnboardingStateStore.CurrentSchemaVersion,
                    "completed",
                    [],
                    [],
                    DateTimeOffset.UtcNow,
                    PersistedPrivacyChoices.Defaults),
                CancellationToken.None);

            var store = (SqliteLocalMailStore)services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-w49-files";
            const string secretName = "secret-w49-files";
            await platform.SecretStore.SaveAsync(secretName, "w49-app-pass", CancellationToken.None);

            var config = services.GetRequiredService<AccountConfigurationStore>();
            StoredImapSmtpAccount issued;
            await using (var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            {
                var draft = new StoredImapSmtpAccount(
                    AccountId: accountId,
                    DisplayName: "W49 Files Account",
                    EmailAddress: "w49files@example.com",
                    ProviderProfileId: "custom-imap-smtp",
                    ImapHost: "imap.example.com",
                    ImapPort: 993,
                    ImapSecurity: MailTransportSecurity.SslTls,
                    SmtpHost: "smtp.example.com",
                    SmtpPort: 587,
                    SmtpSecurity: MailTransportSecurity.StartTls,
                    AuthenticationKind: MailAuthenticationKind.AppPassword,
                    CredentialUserName: "w49files@example.com",
                    SecretName: secretName,
                    MaxMessagesPerFolder: 250,
                    DownloadBodies: true)
                {
                    SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
                };
                using var provisioning = await config.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
                issued = provisioning.Account;
                await config.SaveAsync(issued, CancellationToken.None, owner);
            }

            const string inboxId = "acct-w49-files-inbox";
            await store.UpsertAccountAsync(
                new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder(inboxId, issued.AccountId, "Inbox", DomainWellKnownFolder.Inbox, "INBOX", 2, 0)],
                CancellationToken.None);

            var cleanSaved = await SeedAttachmentAsync(
                store, issued.AccountId, inboxId, "msg-w49-clean", "clean-report.txt", "text/plain",
                Encoding.UTF8.GetBytes("Clean verified Files payload"));
            var cleanBlobPath = Path.Combine(platform.Paths.DataDirectory, "blobs", cleanSaved.StorageKey);

            string? execBlobPath = null;
            if (seedExecAttachment)
            {
                var mzBytes = new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x11, 0x22 };
                var execSaved = await SeedAttachmentAsync(
                    store, issued.AccountId, inboxId, "msg-w49-exec", "payload.bin", "application/octet-stream", mzBytes);
                execBlobPath = Path.Combine(platform.Paths.DataDirectory, "blobs", execSaved.StorageKey);
                await SeedAttachmentAsync(
                    store, issued.AccountId, inboxId, "msg-w49-exec-copy", "payload-copy.bin", "application/octet-stream", mzBytes);
            }

            var syncCoordinator = new BackgroundSyncCoordinator(
                config,
                new ImapSmtpSyncService(
                    gateway,
                    new FakeSmtpGateway(),
                    new FakePop3Gateway(),
                    store,
                    platform.SecretStore,
                    accountWriterAdmission: config),
                services.GetRequiredService<GmailSyncService>(),
                services.GetRequiredService<GraphMailSyncService>(),
                services.GetRequiredService<TapalApplicationExtent>(),
                () => services.GetRequiredService<MailRuleService>());

            var vm = await ExecuteOnActorAsync(actor, () => CreateViewModel(services, store, actor, syncCoordinator));
            var initTask = await ExecuteOnActorAsync(actor, () => vm.InitializeAsync());
            await initTask;
            if (await ExecuteOnActorAsync(actor, () => vm.IsFirstRunOnboardingActive))
            {
                var skipTask = await ExecuteOnActorAsync(actor, () => vm.SkipOnboardingCommand.ExecuteAsync(null));
                await skipTask;
            }

            return new FilesRecoveryUiFixture(
                root, services, actor, vm, syncCoordinator,
                issued.AccountId, issued.AccountIncarnationId!, cleanBlobPath, execBlobPath);
        }

        public Task OnActorAsync(Action action) => ExecuteOnActorAsync(actor, () => { action(); return true; });
        public Task<T> OnActorAsync<T>(Func<T> action) => ExecuteOnActorAsync(actor, action);

        public async Task ExecuteOnActorAsync(Func<Task> action)
        {
            var t = await ExecuteOnActorAsync(actor, action);
            await t;
        }

        public async Task OpenFilesAndSearchAsync()
        {
            await OnActorAsync(() => ViewModel.OpenFilesCompanionCommand.Execute(null));
            await await OnActorAsync(() => ViewModel.WaitForCompanionLoadAsync());
            await ExecuteOnActorAsync(() => ViewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
            await WaitUntilOnActorAsync(() => !ViewModel.IsFilesLoadingState);
        }

        public async Task WaitForCompanionLoadAsync() =>
            await await OnActorAsync(() => ViewModel.WaitForCompanionLoadAsync());

        public async Task WaitUntilOnActorAsync(Func<bool> predicate, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
            while (DateTime.UtcNow < deadline)
            {
                if (await OnActorAsync(predicate)) return;
                await Task.Delay(20);
            }
            Assert.True(await OnActorAsync(predicate), "Timed out waiting for Wave 49 Files UI condition.");
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                var disposeTask = await ExecuteOnActorAsync(actor, () => ViewModel.DisposeAsync().AsTask());
                await disposeTask;
            }
            finally
            {
                await services.DisposeAsync();
                await actor.CloseAdmission();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static async Task<AttachmentMetadata> SeedAttachmentAsync(
            SqliteLocalMailStore store,
            string accountId,
            string folderId,
            string messageId,
            string fileName,
            string contentType,
            byte[] payload)
        {
            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        messageId,
                        accountId,
                        folderId,
                        "sender@example.com",
                        ["w49files@example.com"],
                        [],
                        $"Subject {messageId}",
                        $"Preview {messageId}",
                        DateTimeOffset.UtcNow.AddMinutes(-5),
                        IsRead: true,
                        IsFlagged: false,
                        HasAttachments: true,
                        ThreadId: $"thread-{messageId}",
                        ProviderMessageId: $"pid-{messageId}"),
                    $"Body {messageId}",
                    $"<p>Body {messageId}</p>",
                    [new MimePart("text/plain", null, 12, $"parts/{messageId}.txt")],
                    [],
                    false),
                $"raw/{messageId}.eml",
                CancellationToken.None);
            await store.SaveRawMimeAsync(
                messageId,
                new MemoryStream(Encoding.UTF8.GetBytes($"From: sender@example.com\r\nTo: w49files@example.com\r\nSubject: Subject {messageId}\r\n\r\nBody {messageId}\r\n")),
                CancellationToken.None);
            return await store.SaveAttachmentAsync(
                messageId,
                fileName,
                contentType,
                new MemoryStream(payload),
                CancellationToken.None);
        }

        private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sub = host.TrySubmitNormal(() =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            Assert.Equal(StatusActorAdmission.Accepted, sub.Admission);
            await sub.Receipt!.Settlement;
            return await tcs.Task;
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            SqliteLocalMailStore store,
            StatusPresentationHeadlessActor actor,
            IBackgroundSyncCoordinator syncCoordinator) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                store,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                services.GetRequiredService<IMailQueryService>(),
                services.GetRequiredService<IMailCommandService>(),
                services.GetRequiredService<IPersonalInformationService>(),
                services.GetRequiredService<IMcpClientRegistry>(),
                services.GetRequiredService<HelperAccessCoordinator>(),
                services.GetRequiredService<McpConfigGenerator>(),
                services.GetRequiredService<McpConfigInstaller>(),
                services.GetRequiredService<IMcpAuditSink>(),
                services.GetRequiredService<IAiMailboxIntelligenceService>(),
                services.GetRequiredService<ICleaningAssistantService>(),
                services.GetRequiredService<CleaningOperationBatchStore>(),
                services.GetRequiredService<CleaningPreferenceService>(),
                services.GetRequiredService<ICleaningUnsubscribeService>(),
                services.GetRequiredService<CleaningUnsubscribeHistoryStore>(),
                services.GetRequiredService<AccountConfigurationStore>(),
                services.GetRequiredService<LocalIdentityStore>(),
                services.GetRequiredService<IContactProviderWritebackService>(),
                services.GetRequiredService<IContactProviderPhotoService>(),
                services.GetRequiredService<IContactProviderFolderService>(),
                services.GetRequiredService<AccountSetupService>(),
                services.GetRequiredService<AccountSettingsBackupService>(),
                services.GetRequiredService<DiagnosticsBundleService>(),
                services.GetRequiredService<MailRuleService>(),
                services.GetRequiredService<SavedSearchStore>(),
                services.GetRequiredService<AppearancePreferenceService>(),
                services.GetRequiredService<ShellLayoutPreferenceService>(),
                services.GetRequiredService<ComposerTemplateService>(),
                services.GetRequiredService<ComposerRecoveryService>(),
                services.GetRequiredService<MailReminderService>(),
                services.GetRequiredService<MailReminderPreferenceService>(),
                services.GetRequiredService<CalendarReminderNotificationService>(),
                services.GetRequiredService<MailViewingPreferenceService>(),
                services.GetRequiredService<NotificationPreferenceService>(),
                services.GetRequiredService<SenderPreferenceService>(),
                services.GetRequiredService<ContactMergeResolutionStore>(),
                services.GetRequiredService<IcsCalendarService>(),
                services.GetRequiredService<IProviderSetupDiagnosticsService>(),
                syncCoordinator,
                services.GetRequiredService<StartupDataCleaner>(),
                services.GetRequiredService<OnboardingStateStore>(),
                services.GetRequiredService<IAgentAuditStore>(),
                services.GetRequiredService<LocalModelRuntimeService>(),
                attachmentMemoryService: store,
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: actor.Binding,
                mcpPresentationHost: actor);
    }
}
