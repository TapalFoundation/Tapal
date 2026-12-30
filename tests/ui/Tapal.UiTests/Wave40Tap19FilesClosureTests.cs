// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Domain;

namespace Tapal.UiTests;

public sealed class Wave40Tap19FilesClosureTests
{
    [Fact]
    public void Provider_attachment_send_size_policy_covers_provider_caps_warnings_and_missing_download_recovery()
    {
        var policy = new TapalAttachmentSendSizePolicyService();

        Assert.Equal(25L * TapalAttachmentSendSizePolicyService.MiB, policy.ResolveCap(MailProviderKind.Gmail).MaxSendBytes);
        Assert.Equal(20L * TapalAttachmentSendSizePolicyService.MiB, policy.ResolveCap(MailProviderKind.MicrosoftGraph).MaxSendBytes);
        Assert.Equal(20L * TapalAttachmentSendSizePolicyService.MiB, policy.ResolveCap(MailProviderKind.ImapSmtp, "icloud").MaxSendBytes);
        Assert.Equal(25L * TapalAttachmentSendSizePolicyService.MiB, policy.ResolveCap(MailProviderKind.ImapSmtp, "yahoo").MaxSendBytes);
        Assert.Equal(50L * TapalAttachmentSendSizePolicyService.MiB, policy.ResolveCap(MailProviderKind.ImapSmtp, "fastmail").MaxSendBytes);
        Assert.Equal(20L * TapalAttachmentSendSizePolicyService.MiB, policy.ResolveCap(MailProviderKind.ImapSmtp, "zoho").MaxSendBytes);
        Assert.Equal(20L * TapalAttachmentSendSizePolicyService.MiB, policy.ResolveCap(MailProviderKind.ImapSmtp, "gmx-com").MaxSendBytes);
        Assert.Equal(50L * TapalAttachmentSendSizePolicyService.MiB, policy.ResolveCap(MailProviderKind.ImapSmtp, "mailbox-org").MaxSendBytes);
        Assert.False(policy.ResolveCap(MailProviderKind.AppleMailImport).CanSend);

        var ok = policy.EvaluateComposerAttachments(MailProviderKind.Gmail, "me@gmail.com", 5L * TapalAttachmentSendSizePolicyService.MiB, 1);
        Assert.False(ok.IsWarning);
        Assert.False(ok.ExceedsProviderCap);

        var warn = policy.EvaluateComposerAttachments(MailProviderKind.Gmail, "me@gmail.com", 21L * TapalAttachmentSendSizePolicyService.MiB, 1);
        Assert.True(warn.IsWarning);
        Assert.False(warn.ExceedsProviderCap);
        Assert.Contains("25 MiB", warn.SummaryMessage, StringComparison.Ordinal);

        var over = policy.EvaluateComposerAttachments(MailProviderKind.MicrosoftGraph, "me@outlook.com", 22L * TapalAttachmentSendSizePolicyService.MiB, 2);
        Assert.True(over.IsWarning);
        Assert.True(over.ExceedsProviderCap);
        Assert.Contains("exceeds", over.SummaryMessage, StringComparison.OrdinalIgnoreCase);

        var providerRecovery = policy.BuildMissingDownloadRecoveryGuidance("report.pdf", isLocalArchive: false, providerName: "Gmail");
        Assert.Contains("re-download", providerRecovery, StringComparison.OrdinalIgnoreCase);

        var archiveRecovery = policy.BuildMissingDownloadRecoveryGuidance("archive.zip", isLocalArchive: true, providerName: "AppleMailImport");
        Assert.Contains("Re-import", archiveRecovery, StringComparison.OrdinalIgnoreCase);

        var freshness = policy.BuildFilesMetadataFilterFreshnessCaption(4, 12, currentAccountOnly: true, accountName: "Work");
        Assert.Contains("showing 4 of 12", freshness, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Refresh", freshness, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ViewModel_updates_composer_send_cap_warning_and_Files_freshness_reactively()
    {
        var root = Path.Combine(AppContext.BaseDirectory, ".w40-scratch", $"tapal-w40-tap19-vm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var actor = new StatusPresentationHeadlessActor();
        try
        {
            await using var services = await ExecuteOnActorAsync(actor, () => AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor));

            var vm = await ExecuteOnActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());

            await ExecuteOnActorAsync(actor, () =>
            {
                var outlookIdentity = new ComposerIdentityViewModel(
                    "id-outlook", "acct-out", "Work", "work@outlook.com", "Microsoft Graph", "",
                    canSend: true, providerKind: MailProviderKind.MicrosoftGraph);
                var gmailIdentity = new ComposerIdentityViewModel(
                    "id-gmail", "acct-gmail", "Personal", "me@gmail.com", "Gmail", "",
                    canSend: true, providerKind: MailProviderKind.Gmail);

                vm.SelectedComposerIdentity = outlookIdentity;
                Assert.False(vm.HasComposerLargeAttachmentWarning);
                Assert.False(vm.ComposerExceedsProviderSendCap);
                Assert.Contains("20 MiB", vm.ComposerProviderSendSizeGuidance, StringComparison.Ordinal);

                var seventeenMiB = new ComposerAttachmentViewModel("deck.pdf", "application/pdf", new byte[17 * 1024 * 1024]);
                var fiveMiB = new ComposerAttachmentViewModel("notes.zip", "application/zip", new byte[5 * 1024 * 1024]);
                vm.Composer.Attachments.Add(seventeenMiB);
                Assert.True(vm.HasComposerLargeAttachmentWarning);
                Assert.False(vm.ComposerExceedsProviderSendCap);

                vm.Composer.Attachments.Add(fiveMiB);
                Assert.True(vm.HasComposerLargeAttachmentWarning);
                Assert.True(vm.ComposerExceedsProviderSendCap);

                // Switching to Gmail (25 MiB cap) clears Exceeds while retaining near-limit warning at 22 MiB.
                vm.SelectedComposerIdentity = gmailIdentity;
                Assert.True(vm.HasComposerLargeAttachmentWarning);
                Assert.False(vm.ComposerExceedsProviderSendCap);
                Assert.Contains("25 MiB", vm.ComposerProviderSendSizeGuidance, StringComparison.Ordinal);

                Assert.False(string.IsNullOrWhiteSpace(vm.FilesMissingDownloadRecoveryGuidance));
                Assert.Contains("Local metadata index", vm.FilesMetadataFilterFreshnessCaption, StringComparison.Ordinal);
                return true;
            });
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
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
        {
            throw new InvalidOperationException($"Headless actor refused turn: {submission.Admission}");
        }

        Assert.Equal(StatusActorTurnOutcome.Completed, await submission.Receipt.Settlement);
        return await tcs.Task;
    }
}
