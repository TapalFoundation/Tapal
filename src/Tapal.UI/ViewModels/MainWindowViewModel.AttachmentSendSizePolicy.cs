// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly TapalAttachmentSendSizePolicyService attachmentSendSizePolicyService = new();

    public ComposerAttachmentSizeEvaluation CurrentComposerAttachmentSizeEvaluation =>
        attachmentSendSizePolicyService.EvaluateComposerAttachments(
            SelectedComposerIdentity?.ProviderKind,
            SelectedComposerIdentity?.EmailAddress,
            Composer.AttachmentBytes,
            Composer.Attachments.Count);

    public string ComposerProviderSendSizeGuidance =>
        CurrentComposerAttachmentSizeEvaluation.SummaryMessage;

    public bool HasComposerLargeAttachmentWarning =>
        CurrentComposerAttachmentSizeEvaluation.IsWarning;

    public bool ComposerExceedsProviderSendCap =>
        CurrentComposerAttachmentSizeEvaluation.ExceedsProviderCap;

    public string FilesMissingDownloadRecoveryGuidance
    {
        get
        {
            var isLocalArchive = IsAttachmentMemoryCurrentAccountOnly &&
                                 SelectedAccount is { IsLocalArchive: true };
            var providerName = IsAttachmentMemoryCurrentAccountOnly && SelectedAccount is { IsUnified: false }
                ? SelectedAccount.Provider
                : null;
            return attachmentSendSizePolicyService.BuildMissingDownloadRecoveryGuidance(
                fileName: null,
                isLocalArchive: isLocalArchive,
                providerName: providerName);
        }
    }

    public string FilesMetadataFilterFreshnessCaption
    {
        get
        {
            var currentAccountOnly = IsAttachmentMemoryCurrentAccountOnly && SelectedAccount is { IsUnified: false };
            var page = Volatile.Read(ref filesPageSnapshot);
            return attachmentSendSizePolicyService.BuildFilesMetadataFilterFreshnessCaption(
                AttachmentMemoryItems.Count,
                page.Total,
                currentAccountOnly,
                currentAccountOnly ? SelectedAccount?.Name : null);
        }
    }

    internal TapalAttachmentSendSizePolicyService AttachmentSendSizePolicyService =>
        attachmentSendSizePolicyService;
}
