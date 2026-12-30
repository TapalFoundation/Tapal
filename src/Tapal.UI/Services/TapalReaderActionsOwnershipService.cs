// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System;

namespace Tapal.App.Services;

public enum MessageLinkHandoffOutcomeKind
{
    Accepted,
    Rejected,
    Unknown,
}

public sealed record ForwardPreparationOwnershipReceipt(
    bool IsAdmitted,
    string? OriginalAccountId,
    string? OriginalSenderAddress,
    int JoinedAttachmentCount,
    long JoinedAttachmentBytes,
    string? RefusalReason);

public sealed record MessageLinkHandoffRetentionReceipt(
    bool IsAdmitted,
    string MessageId,
    long ReaderGeneration,
    Uri? SanitizedUri,
    MessageLinkHandoffOutcomeKind OutcomeKind,
    string? DiagnosticCode);

public sealed record MailReaderCompletionAdmission(
    bool CanMarkListReady,
    bool IsVerifiedContentOrEmptySelection,
    bool SupersededWriteBlocked,
    string? RefusalReason);

/// <summary>
/// Owns original-reader Forward draft preparation (<c>L1176</c>), message-link browser handoff
/// outcome retention (<c>L1181</c>), and typed MailReaderCompletion gating before marking lists Ready (<c>L1229</c>).
/// </summary>
public sealed class TapalReaderActionsOwnershipService
{
    public const long MaxForwardAttachmentBytes = 32L * 1024 * 1024;

    public ForwardPreparationOwnershipReceipt AdmitForwardPreparation(
        string originalAccountId,
        string capturedAccountId,
        string originalSenderAddress,
        int attachmentCount,
        long totalAttachmentBytes,
        bool allAttachmentReadsJoined)
    {
        if (string.IsNullOrWhiteSpace(originalAccountId) ||
            !string.Equals(originalAccountId, capturedAccountId, StringComparison.Ordinal))
        {
            return new(false, originalAccountId, originalSenderAddress, 0, 0, "account_identity_changed");
        }

        if (string.IsNullOrWhiteSpace(originalSenderAddress) || !originalSenderAddress.Contains('@', StringComparison.Ordinal))
        {
            return new(false, originalAccountId, originalSenderAddress, 0, 0, "missing_original_sender_identity");
        }

        if (!allAttachmentReadsJoined || totalAttachmentBytes < 0 || totalAttachmentBytes > MaxForwardAttachmentBytes)
        {
            return new(false, originalAccountId, originalSenderAddress, attachmentCount, totalAttachmentBytes, "attachment_reads_unjoined_or_over_budget");
        }

        return new(true, originalAccountId, originalSenderAddress.Trim(), attachmentCount, totalAttachmentBytes, null);
    }

    public MessageLinkHandoffRetentionReceipt AdmitAndRecordBrowserLinkHandoff(
        string messageId,
        long capturedReaderGeneration,
        long currentReaderGeneration,
        string rawUrl,
        bool? externalLauncherAccepted)
    {
        if (string.IsNullOrWhiteSpace(messageId) || capturedReaderGeneration != currentReaderGeneration)
        {
            return new(false, messageId, currentReaderGeneration, null, MessageLinkHandoffOutcomeKind.Rejected, "stale_reader_generation");
        }

        if (!Uri.TryCreate(rawUrl?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new(false, messageId, capturedReaderGeneration, null, MessageLinkHandoffOutcomeKind.Rejected, "disallowed_link_scheme");
        }

        var outcome = externalLauncherAccepted switch
        {
            true => MessageLinkHandoffOutcomeKind.Accepted,
            false => MessageLinkHandoffOutcomeKind.Rejected,
            null => MessageLinkHandoffOutcomeKind.Unknown,
        };

        return new(true, messageId, capturedReaderGeneration, uri, outcome, null);
    }

    public MailReaderCompletionAdmission EvaluateReaderCompletion(
        bool isOnActor,
        bool isVerifiedContent,
        bool isVerifiedEmptySelection,
        bool isSuperseded,
        long expectedRevision,
        long observedRevision)
    {
        if (!isOnActor || isSuperseded || expectedRevision != observedRevision)
        {
            return new(false, false, true, "superseded_or_off_actor");
        }

        if (!isVerifiedContent && !isVerifiedEmptySelection)
        {
            return new(false, false, false, "unverified_reader_state");
        }

        return new(true, true, false, null);
    }
}
