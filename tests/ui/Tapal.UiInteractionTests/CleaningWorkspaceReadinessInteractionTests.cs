using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiInteractionTests;

public sealed class CleaningWorkspaceReadinessInteractionTests
{
    [AvaloniaFact]
    public async Task Approved_multi_account_move_records_each_effect_and_safe_skip_before_replay()
    {
        var cleaning = new ControlledWorkspaceCleaningService(MultiAccountMoveResult());
        await using var fixture = await Fixture.CreateAsync(cleaning, SeedMultiAccountMoveAsync, fullClose: true);
        var viewModel = fixture.ViewModel;
        await fixture.Track(viewModel.SkipOnboardingCommand.ExecuteAsync(null));
        viewModel.OpenCleaningWorkspaceCommand.Execute(null);
        await fixture.Track(viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null));
        viewModel.SelectedCleaningGroup = Assert.Single(viewModel.CleaningGroups, group => group.Id == "fixture:multi-move");
        viewModel.SelectedMoveTarget = Assert.Single(viewModel.MoveTargets,
            target => target.FolderId == "fixture-cleaning-project");
        viewModel.SelectedCleaningAction = Assert.Single(viewModel.CleaningActionOptions,
            action => action.ActionKey == "move");
        Assert.True(viewModel.CanApplyCleaningAction);
        await fixture.Track(viewModel.ApplyCleaningGroupActionCommand.ExecuteAsync(null));
        Assert.True(viewModel.IsCleaningActionConfirmationOpen);
        Assert.Contains("2 of 3", viewModel.CleaningActionConfirmationText, StringComparison.Ordinal);
        Assert.Contains("fixture-cleaning-four", viewModel.CleaningActionConfirmationText,
            StringComparison.Ordinal);
        Assert.Contains("0 eligible rows", viewModel.CleaningActionConfirmationText,
            StringComparison.Ordinal);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        await fixture.Track(viewModel.ConfirmCleaningGroupActionCommand.ExecuteAsync(null));

        Assert.Equal("fixture-cleaning-project",
            (await fixture.Store.ReadMessageAsync("fixture-cleaning-row", CancellationToken.None))!.Summary.FolderId);
        Assert.Equal("fixture-cleaning-two-project",
            (await fixture.Store.ReadMessageAsync("fixture-cleaning-two-row", CancellationToken.None))!.Summary.FolderId);
        Assert.Equal("fixture-cleaning-three-inbox",
            (await fixture.Store.ReadMessageAsync("fixture-cleaning-three-row", CancellationToken.None))!.Summary.FolderId);
        var queued = await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None);
        Assert.Equal(2, queued.Count);
        Assert.DoesNotContain(queued, item => item.MessageId == "fixture-cleaning-three-row");
        Assert.DoesNotContain(queued, item => item.MessageId == "fixture-cleaning-four-row");
        var batch = Assert.Single(await fixture.Services.GetRequiredService<CleaningOperationBatchStore>()
            .ListRecentAsync(CancellationToken.None));
        Assert.Equal(3, batch.RequestedCount);
        Assert.Equal(2, batch.CompletedCount);
        Assert.Equal(1, batch.SkippedCount);
        Assert.Equal(4, batch.SourceAccountIds!.Count);
        Assert.Contains("fixture-cleaning-four", batch.SourceAccountIds);
        Assert.Contains(batch.Items, item => item.AccountId == "fixture-cleaning-three" &&
            item.State == CleaningOperationItemState.Skipped && item.QueueOperationId is null);
    }

    [AvaloniaFact]
    public async Task Cleaning_move_confirmation_callback_cancel_cannot_reopen_an_empty_approval()
    {
        var cleaning = new ControlledWorkspaceCleaningService(SingleAccountMoveResult());
        await using var fixture = await Fixture.CreateAsync(cleaning, SeedExactMoveAccountAsync, fullClose: true);
        var viewModel = fixture.ViewModel;
        await fixture.Track(viewModel.SkipOnboardingCommand.ExecuteAsync(null));
        viewModel.OpenCleaningWorkspaceCommand.Execute(null);
        await fixture.Track(viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null));
        viewModel.SelectedCleaningGroup = Assert.Single(viewModel.CleaningGroups, group => group.Id == "fixture:move");
        viewModel.SelectedMoveTarget = Assert.Single(viewModel.MoveTargets,
            target => target.FolderId == "fixture-cleaning-project");
        viewModel.SelectedCleaningAction = Assert.Single(viewModel.CleaningActionOptions,
            action => action.ActionKey == "move");
        Task? cancellation = null;
        var entered = 0;
        System.ComponentModel.PropertyChangedEventHandler callback = (_, args) =>
        {
            if (args.PropertyName == nameof(viewModel.CleaningActionConfirmationText) &&
                Interlocked.CompareExchange(ref entered, 1, 0) == 0)
                cancellation = viewModel.CancelCleaningGroupActionCommand.ExecuteAsync(null);
        };
        viewModel.PropertyChanged += callback;
        try { await fixture.Track(viewModel.ApplyCleaningGroupActionCommand.ExecuteAsync(null)); }
        finally { viewModel.PropertyChanged -= callback; }
        if (cancellation is not null) await fixture.Track(cancellation);
        Assert.Equal(1, entered);
        Assert.False(viewModel.IsCleaningActionConfirmationOpen);
        Assert.Equal("fixture-cleaning-inbox",
            (await fixture.Store.ReadMessageAsync("fixture-cleaning-row", CancellationToken.None))!.Summary.FolderId);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
    }

    [AvaloniaFact]
    public async Task Approved_single_account_cleaning_move_retains_local_and_queue_receipts()
    {
        var cleaning = new ControlledWorkspaceCleaningService(SingleAccountMoveResult());
        await using var fixture = await Fixture.CreateAsync(cleaning, SeedExactMoveAccountAsync, fullClose: true);
        var viewModel = fixture.ViewModel;
        await fixture.Track(viewModel.SkipOnboardingCommand.ExecuteAsync(null));
        viewModel.OpenCleaningWorkspaceCommand.Execute(null);
        await fixture.Track(viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null));
        viewModel.SelectedCleaningGroup = Assert.Single(viewModel.CleaningGroups, group => group.Id == "fixture:move");
        var selectedTarget = Assert.Single(viewModel.MoveTargets, target => target.FolderId == "fixture-cleaning-project");
        viewModel.SelectedMoveTarget = selectedTarget;
        viewModel.SelectedCleaningAction = Assert.Single(viewModel.CleaningActionOptions, action => action.ActionKey == "move");
        var selectedAccount = Assert.Single(viewModel.Accounts, account => account.Id == "fixture-cleaning");
        var before = Assert.IsType<MailMessage>(await fixture.Store.ReadMessageAsync("fixture-cleaning-row", CancellationToken.None));
        var rowToken = Assert.IsType<string>(before.Summary.LocalIncarnationToken);
        var lifetime = Assert.IsType<AccountSpecialFolderPolicySnapshot>(
            Assert.Single(viewModel.Accounts, account => account.Id == "fixture-cleaning").SpecialFolderPolicySnapshot);
        Assert.True(LocalArchiveGeneration.IsCanonical(lifetime.LocalGeneration));
        Assert.True(viewModel.CanApplyCleaningAction);

        await fixture.Track(viewModel.ApplyCleaningGroupActionCommand.ExecuteAsync(null));
        Assert.True(viewModel.IsCleaningActionConfirmationOpen);
        Assert.Contains(selectedAccount.Name, viewModel.CleaningActionConfirmationText, StringComparison.Ordinal);
        Assert.Contains(selectedTarget.DisplayName, viewModel.CleaningActionConfirmationText, StringComparison.Ordinal);
        Assert.Equal("fixture-cleaning-inbox", (await fixture.Store.ReadMessageAsync("fixture-cleaning-row", CancellationToken.None))!.Summary.FolderId);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));

        await fixture.Track(viewModel.ConfirmCleaningGroupActionCommand.ExecuteAsync(null));
        var after = Assert.IsType<MailMessage>(await fixture.Store.ReadMessageAsync("fixture-cleaning-row", CancellationToken.None));
        Assert.Equal("fixture-cleaning-project", after.Summary.FolderId);
        Assert.Equal(rowToken, after.Summary.LocalIncarnationToken);
        var queued = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        Assert.Equal(MessageOperationKind.Move, queued.Kind);
        Assert.Equal("fixture-cleaning-row", queued.MessageId);
        Assert.Equal("pending", queued.QueueStatus);
        Assert.Equal(0, queued.AttemptCount);
        var creationIdentity = Assert.IsType<QueueCreationIdentity>(queued.CreationIdentity);
        Assert.Equal(lifetime.AccountIncarnationId, creationIdentity.AccountIncarnationId);
        Assert.Contains("Last cleanup batch", viewModel.CleaningOperationBatchSummary, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact]
    public async Task Cleaning_move_target_away_and_back_revokes_original_approval()
    {
        var cleaning = new ControlledWorkspaceCleaningService(SingleAccountMoveResult());
        await using var fixture = await Fixture.CreateAsync(cleaning, SeedExactMoveAccountAsync, fullClose: true);
        var viewModel = fixture.ViewModel;
        await fixture.Track(viewModel.SkipOnboardingCommand.ExecuteAsync(null));
        viewModel.OpenCleaningWorkspaceCommand.Execute(null);
        await fixture.Track(viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null));
        viewModel.SelectedCleaningGroup = Assert.Single(viewModel.CleaningGroups, group => group.Id == "fixture:move");
        var project = Assert.Single(viewModel.MoveTargets, target => target.FolderId == "fixture-cleaning-project");
        var archive = Assert.Single(viewModel.MoveTargets, target => target.FolderId == "fixture-cleaning-archive");
        viewModel.SelectedMoveTarget = project;
        viewModel.SelectedCleaningAction = Assert.Single(viewModel.CleaningActionOptions, action => action.ActionKey == "move");
        await fixture.Track(viewModel.ApplyCleaningGroupActionCommand.ExecuteAsync(null));
        Assert.True(viewModel.IsCleaningActionConfirmationOpen);

        viewModel.SelectedMoveTarget = archive;
        viewModel.SelectedMoveTarget = project;
        await fixture.Track(viewModel.ConfirmCleaningGroupActionCommand.ExecuteAsync(null));
        Assert.False(viewModel.IsCleaningActionConfirmationOpen);
        Assert.Equal("fixture-cleaning-inbox", (await fixture.Store.ReadMessageAsync("fixture-cleaning-row", CancellationToken.None))!.Summary.FolderId);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
    }

    [AvaloniaFact]
    public async Task Cleaning_move_busy_notification_cannot_start_another_cleanup_action()
    {
        var cleaning = new ControlledWorkspaceCleaningService(SingleAccountMoveResult());
        await using var fixture = await Fixture.CreateAsync(cleaning, SeedExactMoveAccountAsync, fullClose: true);
        var viewModel = fixture.ViewModel;
        await fixture.Track(viewModel.SkipOnboardingCommand.ExecuteAsync(null));
        viewModel.OpenCleaningWorkspaceCommand.Execute(null);
        await fixture.Track(viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null));
        viewModel.SelectedCleaningGroup = Assert.Single(viewModel.CleaningGroups, group => group.Id == "fixture:move");
        viewModel.SelectedMoveTarget = Assert.Single(viewModel.MoveTargets, target => target.FolderId == "fixture-cleaning-project");
        viewModel.SelectedCleaningAction = Assert.Single(viewModel.CleaningActionOptions, action => action.ActionKey == "move");
        Task? reentrant = null;
        var entered = 0;
        System.ComponentModel.PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName != nameof(viewModel.CanApplyCleaningAction) ||
                viewModel.CanApplyCleaningAction ||
                Interlocked.CompareExchange(ref entered, 1, 0) != 0) return;
            viewModel.SelectedCleaningAction = Assert.Single(viewModel.CleaningActionOptions,
                action => action.ActionKey == "mark-read");
            reentrant = viewModel.ApplyCleaningGroupActionCommand.ExecuteAsync(null);
        };
        viewModel.PropertyChanged += handler;
        try { await fixture.Track(viewModel.ApplyCleaningGroupActionCommand.ExecuteAsync(null)); }
        finally { viewModel.PropertyChanged -= handler; }
        Assert.Equal(1, entered);
        if (reentrant is not null) await fixture.Track(reentrant);
        var row = Assert.IsType<MailMessage>(await fixture.Store.ReadMessageAsync("fixture-cleaning-row", CancellationToken.None));
        Assert.False(row.Summary.IsRead);
        Assert.Equal("fixture-cleaning-inbox", row.Summary.FolderId);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
    }

    [AvaloniaFact]
    public async Task Cleaning_move_wrong_approved_generation_is_clean_no_effect()
    {
        var cleaning = new ControlledWorkspaceCleaningService(SingleAccountMoveResult());
        await using var fixture = await Fixture.CreateAsync(cleaning, SeedExactMoveAccountAsync, fullClose: true);
        var commands = fixture.Services.GetRequiredService<IMailCommandService>();
        var configuration = fixture.Services.GetRequiredService<AccountConfigurationStore>();
        var before = Assert.IsType<MailMessage>(await fixture.Store.ReadMessageAsync("fixture-cleaning-row", CancellationToken.None));
        var lifetime = Assert.IsType<AccountSpecialFolderPolicySnapshot>(await
            fixture.Services.GetRequiredService<IAccountSpecialFolderPolicyStore>()
                .ReadAccountSpecialFolderPolicyAsync("fixture-cleaning", CancellationToken.None));
        var selection = await configuration.CaptureCurrentSelectionAsync("fixture-cleaning", CancellationToken.None);
        await using var writer = await configuration.AcquireSameSelectedAdmissionAsync(selection, CancellationToken.None);
        var originalGeneration = Assert.IsType<string>(lifetime.LocalGeneration);
        var staleGeneration = Guid.NewGuid().ToString("N");
        Assert.NotEqual(originalGeneration, staleGeneration);
        var route = new MessageMoveExpectedRoute("fixture-cleaning-inbox", WellKnownFolder.Inbox,
            "INBOX", Assert.IsType<string>(before.Summary.ProviderMessageId), null,
            WellKnownFolder.Custom, "Project");
        var operation = new QueuedMailOperation($"move-{Guid.NewGuid():N}",
            MessageOperationKind.Move, "fixture-cleaning", before.Summary.Id,
            DateTimeOffset.UtcNow,
            ProviderNeutralMailOperationPayloads.Serialize(MessageOperationKind.Move,
                new MoveMailOperation(new RemoteMessageLocation("INBOX", route.SourceProviderMessageId), "Project")),
            0) { CreationIdentity = writer.Identity };
        var result = await commands.ApplyMessageMoveOperationWithEffectAsync(operation,
            "fixture-cleaning-project", Assert.IsType<string>(before.Summary.LocalIncarnationToken),
            route, MailProviderKind.ImapSmtp, staleGeneration, writer, CancellationToken.None);
        Assert.Equal(MessageMoveEffectDisposition.NoEffect, result.Disposition);
        Assert.False(result.CleanupHeld);
        Assert.Null(result.CommittedQueueOperationId);
        Assert.Equal("fixture-cleaning-inbox", (await fixture.Store.ReadMessageAsync(before.Summary.Id, CancellationToken.None))!.Summary.FolderId);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cleaning_workspace_publishes_owner_before_loading_notifications_and_coalesces_navigation(
        bool requestRefreshDuringLoading)
    {
        var service = new ControlledWorkspaceCleaningService();
        await using var fixture = await Fixture.CreateAsync(service);
        Assert.True(Dispatcher.UIThread.CheckAccess());
        var viewModel = fixture.ViewModel;
        Task? reentrantRefresh = null;
        var entered = 0;
        System.ComponentModel.PropertyChangedEventHandler handler = (_, args) =>
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            if (args.PropertyName != nameof(LoadingStateViewModel.State) ||
                !viewModel.CleaningLoading.IsLoading ||
                Interlocked.CompareExchange(ref entered, 1, 0) != 0)
                return;

            if (requestRefreshDuringLoading)
            {
                reentrantRefresh = fixture.Track(viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null));
            }
            else
            {
                // Reenter navigation during the first owner's synchronous
                // Loading publication, before its scan has even started.
                viewModel.SelectedNavigationItem = viewModel.NavigationItems.First(item => item.Section == ShellSection.Inbox);
                viewModel.OpenCleaningWorkspaceCommand.Execute(null);
            }
        };
        viewModel.CleaningLoading.PropertyChanged += handler;
        try
        {
            viewModel.OpenCleaningWorkspaceCommand.Execute(null);
            await service.FirstScanEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, entered);
            // Join the navigation owner too, so an accidental second workspace
            // scan cannot remain unobserved after the reentrant command returns.
            var refresh = fixture.Track(viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null));
            service.FirstScanCompletion.TrySetResult(ControlledWorkspaceCleaningService.EmptyResult());
            await Task.WhenAll(refresh, reentrantRefresh ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(Dispatcher.UIThread.CheckAccess());
            Assert.Equal(1, service.ScanCount);
            Assert.True(viewModel.CleaningLoading.IsReady);
            Assert.False(viewModel.IsCleaningAssistantScanRunning);
            Assert.Equal(requestRefreshDuringLoading ? 2 : 1,
                viewModel.AuditLog.Count(entry => entry.Action == "Cleaning Assistant scan"));
        }
        finally
        {
            viewModel.CleaningLoading.PropertyChanged -= handler;
            service.FirstScanCompletion.TrySetCanceled();
        }
    }

    [AvaloniaTheory]
    [InlineData("success")]
    [InlineData("cancel")]
    [InlineData("failure")]
    public async Task Explicit_cleaning_refresh_joins_workspace_terminal_publication_and_can_retry(string outcome)
    {
        var service = new ControlledWorkspaceCleaningService();
        await using var fixture = await Fixture.CreateAsync(service);
        Assert.True(Dispatcher.UIThread.CheckAccess());
        var viewModel = fixture.ViewModel;
        var joinedRefresh = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = 0;
        System.ComponentModel.PropertyChangedEventHandler handler = (_, args) =>
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            if (args.PropertyName == nameof(MainWindowViewModel.IsCleaningAssistantScanRunning) &&
                !viewModel.IsCleaningAssistantScanRunning &&
                Interlocked.CompareExchange(ref requested, 1, 0) == 0)
            {
                // The core raises this before releasing its scan lock and before
                // the workspace owner publishes Ready/Error. No sleep or test hook.
                joinedRefresh.TrySetResult(fixture.Track(viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null)));
            }
        };
        viewModel.PropertyChanged += handler;
        try
        {
            viewModel.OpenCleaningWorkspaceCommand.Execute(null);
            await service.FirstScanEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.DoesNotContain(viewModel.AuditLog, entry => entry.Action == "Cleaning Assistant scan");
            switch (outcome)
            {
                case "cancel":
                    viewModel.CancelCleaningAssistantScanCommand.Execute(null);
                    break;
                case "failure":
                    service.FirstScanCompletion.TrySetException(new InvalidOperationException("Synthetic cleaning failure."));
                    break;
                default:
                    service.FirstScanCompletion.TrySetResult(ControlledWorkspaceCleaningService.EmptyResult());
                    break;
            }

            var refresh = await joinedRefresh.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await refresh.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(Dispatcher.UIThread.CheckAccess());
            Assert.Equal(1, service.ScanCount);
            Assert.False(viewModel.IsCleaningAssistantScanRunning);
            Assert.Equal(outcome == "failure", viewModel.CleaningLoading.IsError);
            Assert.Equal(outcome != "failure", viewModel.CleaningLoading.IsReady);
            Assert.Equal(outcome == "success" ? 1 : 0,
                viewModel.AuditLog.Count(entry => entry.Action == "Cleaning Assistant scan"));
            if (outcome == "cancel")
                Assert.StartsWith("Scan stopped", viewModel.CleaningLoading.Detail, StringComparison.Ordinal);
            if (outcome == "failure")
                Assert.Equal("Cleaning workspace could not be loaded. Review local storage and retry the scan.",
                    viewModel.CleaningLoading.Detail);

            // A completed prior outcome must not suppress a later explicit retry.
            await fixture.Track(viewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null)).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, service.ScanCount);
            Assert.True(viewModel.CleaningLoading.IsReady);
            Assert.Equal(outcome == "success" ? 2 : 1,
                viewModel.AuditLog.Count(entry => entry.Action == "Cleaning Assistant scan"));
        }
        finally
        {
            viewModel.PropertyChanged -= handler;
            service.FirstScanCompletion.TrySetCanceled();
        }
    }

    private static CleaningAssistantScanResult SingleAccountMoveResult()
    {
        var now = DateTimeOffset.UtcNow;
        var group = new CleaningGroupCandidate("fixture:move", CleaningGroupKind.Category,
            "Fixture newsletter", "One selected account and one stored message.",
            "One eligible message.", 1, 1, 0, 1, 1, 1, ["fixture-cleaning"],
            now, now, CleaningRiskLevel.Low, 95, "Move", "No unsubscribe action",
            [], ["fixture-cleaning-row"], ["fixture-cleaning-row"], [], [],
            [new CleaningMessageSample("fixture-cleaning-row", "fixture-cleaning",
                "Fixture newsletter", "newsletter@example.com", now, false, false)]);
        return new CleaningAssistantScanResult(1, 1, 0, now, [group]);
    }

    private static CleaningAssistantScanResult MultiAccountMoveResult()
    {
        var now = DateTimeOffset.UtcNow;
        var ids = new[] { "fixture-cleaning", "fixture-cleaning-two", "fixture-cleaning-three",
            "fixture-cleaning-four" };
        var rowIds = ids.Select(id => $"{id}-row").ToArray();
        var group = new CleaningGroupCandidate("fixture:multi-move", CleaningGroupKind.Category,
            "Fixture multi-account newsletter", "Four original accounts and messages.",
            "Three eligible messages and one protected message.", 4, 3, 1, 4, 4, 4, ids,
            now, now, CleaningRiskLevel.Low, 95, "Move", "No unsubscribe action",
            [], rowIds, rowIds.Take(3).ToArray(), [rowIds[3]], [],
            ids.Select((id, index) => new CleaningMessageSample(rowIds[index], id,
                "Fixture newsletter", "newsletter@example.com", now, false, false)).ToArray());
        return new CleaningAssistantScanResult(4, 3, 1, now, [group]);
    }

    private static async Task SeedMultiAccountMoveAsync(ServiceProvider services)
    {
        await SeedExactMoveAccountAsync(services);
        await SeedAdditionalMoveAccountAsync(services, "fixture-cleaning-two", hasProject: true);
        await SeedAdditionalMoveAccountAsync(services, "fixture-cleaning-three", hasProject: false);
        await SeedAdditionalMoveAccountAsync(services, "fixture-cleaning-four", hasProject: false);
    }

    private static async Task SeedAdditionalMoveAccountAsync(ServiceProvider services,
        string id, bool hasProject)
    {
        var store = services.GetRequiredService<ILocalMailStore>();
        var configuration = services.GetRequiredService<AccountConfigurationStore>();
        var account = new StoredImapSmtpAccount(id, id, $"{id}@example.com",
            "custom-imap-smtp", "imap.example.com", 993, MailTransportSecurity.SslTls,
            "smtp.example.com", 465, MailTransportSecurity.SslTls,
            MailAuthenticationKind.AppPassword, $"{id}@example.com",
            $"mail.account.{id}.credential", 100, true,
            ProductionDefaults.DefaultSyncPolicy,
            new SyncHealth(SyncHealthState.Connected, null, DateTimeOffset.UtcNow, null, null))
        { SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall };
        await using var owner = await configuration.AcquireAccountSyncLeaseAsync(id, CancellationToken.None);
        using var provisioning = await configuration.BeginImapProvisioningAsync(account, owner, CancellationToken.None);
        var issued = provisioning.Account;
        await configuration.SaveAsync(issued, CancellationToken.None, owner);
        await store.UpsertAccountAsync(new MailAccount(id, issued.DisplayName, issued.EmailAddress,
            MailProviderKind.ImapSmtp, true) { AccountIncarnationId = issued.AccountIncarnationId }, CancellationToken.None);
        var folders = new List<MailFolder>
        {
            new($"{id}-inbox", id, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)
        };
        if (hasProject) folders.Add(new MailFolder($"{id}-project", id,
            "Project", WellKnownFolder.Custom, "Project", 0, 0));
        await store.UpsertFoldersAsync(folders, CancellationToken.None);
        var summary = new MailMessageSummary($"{id}-row", id, $"{id}-inbox",
            "newsletter@example.com", [$"{id}@example.com"], [], "Fixture newsletter",
            "Body", DateTimeOffset.UtcNow, false, false, false, $"{id}-thread", $"{id}-provider-row");
        await store.UpsertMessageAsync(new MailMessage(summary, "Body", null, [], [], false),
            $"raw/{id}-row.eml", CancellationToken.None);
    }

    private static async Task SeedExactMoveAccountAsync(ServiceProvider services)
    {
        var store = services.GetRequiredService<ILocalMailStore>();
        var configuration = services.GetRequiredService<AccountConfigurationStore>();
        var account = new StoredImapSmtpAccount("fixture-cleaning", "Cleaning", "cleaning@example.com",
            "custom-imap-smtp", "imap.example.com", 993, MailTransportSecurity.SslTls,
            "smtp.example.com", 465, MailTransportSecurity.SslTls,
            MailAuthenticationKind.AppPassword, "cleaning@example.com",
            "mail.account.fixture-cleaning.credential", 100, true,
            ProductionDefaults.DefaultSyncPolicy,
            new SyncHealth(SyncHealthState.Connected, null, DateTimeOffset.UtcNow, null, null))
        { SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall };
        await using var owner = await configuration.AcquireAccountSyncLeaseAsync(account.AccountId, CancellationToken.None);
        using var provisioning = await configuration.BeginImapProvisioningAsync(account, owner, CancellationToken.None);
        var issued = provisioning.Account;
        Assert.True(Guid.TryParseExact(issued.AccountIncarnationId, "N", out var incarnation));
        Assert.NotEqual(Guid.Empty, incarnation);
        await configuration.SaveAsync(issued, CancellationToken.None, owner);
        await store.UpsertAccountAsync(new MailAccount(issued.AccountId, issued.DisplayName,
            issued.EmailAddress, MailProviderKind.ImapSmtp, true) { AccountIncarnationId = issued.AccountIncarnationId }, CancellationToken.None);
        await store.UpsertFoldersAsync([
            new MailFolder("fixture-cleaning-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
            new MailFolder("fixture-cleaning-project", issued.AccountId, "Project", WellKnownFolder.Custom, "Project", 0, 0),
            new MailFolder("fixture-cleaning-archive", issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
        ], CancellationToken.None);
        var summary = new MailMessageSummary("fixture-cleaning-row", issued.AccountId,
            "fixture-cleaning-inbox", "newsletter@example.com", ["cleaning@example.com"], [],
            "Fixture newsletter", "Body", DateTimeOffset.UtcNow, false, false, false,
            "fixture-cleaning-thread", "fixture-provider-row");
        await store.UpsertMessageAsync(new MailMessage(summary, "Body", null, [], [], false),
            "raw/fixture-cleaning-row.eml", CancellationToken.None);
        // This is an offline selected-writer fixture. No private credential is
        // saved, and no provider replay or remote connection is executed.
    }

    private sealed class ControlledWorkspaceCleaningService(
        CleaningAssistantScanResult? fixedResult = null) : ICleaningAssistantService
    {
        private int scanCount;
        public int ScanCount => Volatile.Read(ref scanCount);
        public TaskCompletionSource FirstScanEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<CleaningAssistantScanResult> FirstScanCompletion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CleaningAssistantScanResult> ScanAsync(
            CleaningAssistantScanRequest request, CancellationToken cancellationToken,
            IProgress<CleaningAssistantScanProgress>? progress = null)
        {
            if (fixedResult is not null)
            {
                Interlocked.Increment(ref scanCount);
                cancellationToken.ThrowIfCancellationRequested();
                return fixedResult;
            }
            if (Interlocked.Increment(ref scanCount) == 1)
            {
                FirstScanEntered.TrySetResult();
                return await FirstScanCompletion.Task.WaitAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return EmptyResult();
        }

        public Task<IReadOnlyList<CleaningAssistantRunSnapshot>> ListRecentRunsAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<CleaningAssistantRunSnapshot>>([]);
        }

        public static CleaningAssistantScanResult EmptyResult() => new(0, 0, 0, DateTimeOffset.UtcNow, []);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;
        private readonly ControlledWorkspaceCleaningService cleaning;
        private readonly bool fullClose;
        private readonly List<Task> operations = [];
        public MainWindowViewModel ViewModel { get; }
        public ServiceProvider Services => services;
        public ILocalMailStore Store => services.GetRequiredService<ILocalMailStore>();

        private Fixture(string root, ServiceProvider services, MainWindowViewModel viewModel,
            ControlledWorkspaceCleaningService cleaning, bool fullClose)
        {
            this.root = root;
            this.services = services;
            this.cleaning = cleaning;
            this.fullClose = fullClose;
            ViewModel = viewModel;
        }

        public static async Task<Fixture> CreateAsync(ControlledWorkspaceCleaningService cleaning,
            Func<ServiceProvider, Task>? prepare = null, bool fullClose = false)
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            var root = Directory.CreateTempSubdirectory("tapal-cleaning-readiness-interaction-").FullName;
            var services = AppCompositionRoot.Build(root, liveUiPresentationActor: fullClose);
            MainWindowViewModel? viewModel = null;
            try
            {
                await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);
                if (prepare is not null) await prepare(services);
                viewModel = ActivatorUtilities.CreateInstance<MainWindowViewModel>(services, cleaning);
                await viewModel.InitializeAsync();
                return new Fixture(root, services, viewModel, cleaning, fullClose);
            }
            catch
            {
                if (viewModel is not null) await viewModel.DisposeAsync();
                await services.DisposeAsync();
                Directory.Delete(root, recursive: true);
                throw;
            }
        }

        public Task Track(Task operation)
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            operations.Add(operation);
            return operation;
        }

        public async ValueTask DisposeAsync()
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            Exception? bodyFailure = null;
            try
            {
                cleaning.FirstScanCompletion.TrySetCanceled();
                if (ViewModel.IsCleaningAssistantScanRunning)
                    ViewModel.CancelCleaningAssistantScanCommand.Execute(null);

                // Join any pending workspace owner through the public command.
                // If it already ended, this is one bounded empty synthetic scan.
                // It occurs after assertions and never changes provider mail.
                var drain = ViewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);
                await Task.WhenAll(operations.Append(drain)).WaitAsync(TimeSpan.FromSeconds(10));
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            }
            catch (Exception error) when (fullClose)
            {
                bodyFailure = error;
            }
            finally
            {
                if (!fullClose)
                {
                    await ViewModel.DisposeAsync();
                    await services.DisposeAsync();
                    Directory.Delete(root, recursive: true);
                }
                else
                {
                    Exception? first = bodyFailure;
                    try { await ViewModel.DisposeAsync(); }
                    catch (Exception error)
                    { first = first is null ? error : new AggregateException(first, error); }
                    try { await services.DisposeAsync(); }
                    catch (Exception error) { first = first is null ? error : new AggregateException(first, error); }
                    // An uncertain physical retirement keeps this fixture's
                    // private store for diagnosis instead of deleting it.
                    if (first is null) Directory.Delete(root, recursive: true);
                    else System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
                }
            }
        }
    }
}
