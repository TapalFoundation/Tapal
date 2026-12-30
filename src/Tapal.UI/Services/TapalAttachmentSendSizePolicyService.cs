// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.App.ViewModels;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

public sealed record ProviderAttachmentSendCap(
    string ProviderKey,
    string ProviderLabel,
    long MaxSendBytes,
    long WarningThresholdBytes,
    bool CanSend,
    string RecoveryHint);

public sealed record ComposerAttachmentSizeEvaluation(
    ProviderAttachmentSendCap Cap,
    long TotalBytes,
    bool IsWarning,
    bool ExceedsProviderCap,
    string SummaryMessage);

/// <summary>
/// Advisory local-first per-provider attachment send-size policy, pre-send warnings,
/// missing-download recovery wording, and Files metadata filter freshness guidance.
/// Never contacts external servers; keeps actual SMTP/API acceptance server-enforced.
/// </summary>
public sealed class TapalAttachmentSendSizePolicyService
{
    public const long MiB = 1024L * 1024L;

    public ProviderAttachmentSendCap ResolveCap(
        MailProviderKind providerKind,
        string? providerProfileId = null,
        string? accountEmail = null)
    {
        var normalizedProfile = NormalizeToken(providerProfileId);
        var domain = ExtractDomain(accountEmail);

        if (providerKind is MailProviderKind.AppleMailImport or MailProviderKind.ThunderbirdImport or MailProviderKind.Maildir)
        {
            return new ProviderAttachmentSendCap(
                "local-archive",
                "Local archive",
                0L,
                0L,
                CanSend: false,
                RecoveryHint: "Local archives are read-only snapshots; copy the file or choose a sending identity.");
        }

        if (providerKind == MailProviderKind.Gmail || normalizedProfile == "gmail-imap" || domain is "gmail.com" or "googlemail.com")
        {
            return new ProviderAttachmentSendCap(
                "gmail",
                "Gmail",
                25L * MiB,
                20L * MiB,
                CanSend: true,
                RecoveryHint: "Gmail allows up to 25 MiB per message (base64 encoding adds overhead).");
        }

        if (providerKind == MailProviderKind.MicrosoftGraph ||
            normalizedProfile is "outlook-imap" or "godaddy-microsoft-365" ||
            domain is "outlook.com" or "hotmail.com" or "live.com" or "msn.com")
        {
            return new ProviderAttachmentSendCap(
                "microsoft",
                "Outlook / Microsoft 365",
                20L * MiB,
                16L * MiB,
                CanSend: true,
                RecoveryHint: "Outlook / Microsoft 365 typically rejects attachments over 20 MiB over standard mail send.");
        }

        if (normalizedProfile == "icloud" || domain is "icloud.com" or "me.com" or "mac.com")
        {
            return new ProviderAttachmentSendCap(
                "icloud",
                "iCloud Mail",
                20L * MiB,
                16L * MiB,
                CanSend: true,
                RecoveryHint: "iCloud Mail standard SMTP/IMAP attachments cap at 20 MiB.");
        }

        if (normalizedProfile == "yahoo" || domain is "yahoo.com" or "ymail.com")
        {
            return new ProviderAttachmentSendCap(
                "yahoo",
                "Yahoo Mail",
                25L * MiB,
                20L * MiB,
                CanSend: true,
                RecoveryHint: "Yahoo Mail allows up to 25 MiB total per message.");
        }

        if (normalizedProfile == "fastmail" || domain is "fastmail.com" or "fastmail.fm")
        {
            return new ProviderAttachmentSendCap(
                "fastmail",
                "Fastmail",
                50L * MiB,
                40L * MiB,
                CanSend: true,
                RecoveryHint: "Fastmail supports up to 50 MiB total message attachments.");
        }

        if (normalizedProfile == "zoho" || domain is "zoho.com" or "zohomail.com")
        {
            return new ProviderAttachmentSendCap(
                "zoho",
                "Zoho Mail",
                20L * MiB,
                16L * MiB,
                CanSend: true,
                RecoveryHint: "Zoho Mail standard send limit is 20 MiB total.");
        }

        if (normalizedProfile == "gmx-com" || domain is "gmx.com" or "gmx.net")
        {
            return new ProviderAttachmentSendCap(
                "gmx-com",
                "GMX.com",
                20L * MiB,
                16L * MiB,
                CanSend: true,
                RecoveryHint: "GMX.com standard SMTP attachments are capped at 20 MiB.");
        }

        if (normalizedProfile == "mailbox-org" || domain == "mailbox.org")
        {
            return new ProviderAttachmentSendCap(
                "mailbox-org",
                "mailbox.org",
                50L * MiB,
                40L * MiB,
                CanSend: true,
                RecoveryHint: "mailbox.org supports up to 50 MiB total message attachments.");
        }

        if (normalizedProfile == "godaddy-professional")
        {
            return new ProviderAttachmentSendCap(
                "godaddy-professional",
                "GoDaddy Professional Email",
                20L * MiB,
                16L * MiB,
                CanSend: true,
                RecoveryHint: "GoDaddy Professional Email SMTP relays commonly enforce a 20 MiB cap.");
        }

        return new ProviderAttachmentSendCap(
            "imap-smtp",
            providerKind == MailProviderKind.Pop3 ? "POP3/SMTP" : "IMAP/SMTP",
            25L * MiB,
            20L * MiB,
            CanSend: true,
            RecoveryHint: "Default conservative IMAP/SMTP relay guidance is 25 MiB per message unless your mail server permits more.");
    }

    public ComposerAttachmentSizeEvaluation EvaluateComposerAttachments(
        MailProviderKind? providerKind,
        string? accountEmail,
        long totalBytes,
        int attachmentCount,
        string? providerProfileId = null)
    {
        var clampedBytes = Math.Max(0L, totalBytes);
        if (providerKind is not { } kind)
        {
            var fallbackCap = ResolveCap(MailProviderKind.ImapSmtp);
            var message = attachmentCount <= 0
                ? $"Choose a sending identity to check provider send limits (default guidance: {FormatMiB(fallbackCap.MaxSendBytes)})."
                : $"Selected attachments: {FileSizeLabels.Format(clampedBytes)}. Choose a sending identity to compare against its provider cap.";
            return new ComposerAttachmentSizeEvaluation(fallbackCap, clampedBytes, false, false, message);
        }

        var cap = ResolveCap(kind, providerProfileId, accountEmail);
        if (!cap.CanSend)
        {
            return new ComposerAttachmentSizeEvaluation(
                cap,
                clampedBytes,
                IsWarning: attachmentCount > 0,
                ExceedsProviderCap: attachmentCount > 0,
                $"{cap.ProviderLabel} is read-only and cannot send attachments. Choose a sending account.");
        }

        var capLabel = FormatMiB(cap.MaxSendBytes);
        var warnLabel = FormatMiB(cap.WarningThresholdBytes);
        if (attachmentCount <= 0)
        {
            return new ComposerAttachmentSizeEvaluation(
                cap,
                0L,
                false,
                false,
                $"{cap.ProviderLabel} send limit guidance: {capLabel} per message ({cap.RecoveryHint})");
        }

        var totalLabel = FileSizeLabels.Format(clampedBytes);
        if (clampedBytes > cap.MaxSendBytes)
        {
            return new ComposerAttachmentSizeEvaluation(
                cap,
                clampedBytes,
                IsWarning: true,
                ExceedsProviderCap: true,
                $"Warning: {totalLabel} exceeds the {cap.ProviderLabel} {capLabel} send limit (including MIME encoding margin). Remove a file or share via a reviewed external link.");
        }

        if (clampedBytes >= cap.WarningThresholdBytes)
        {
            return new ComposerAttachmentSizeEvaluation(
                cap,
                clampedBytes,
                IsWarning: true,
                ExceedsProviderCap: false,
                $"Large attachments ({totalLabel}) approach the {cap.ProviderLabel} {capLabel} limit (warning from {warnLabel}). Sending may fail if MIME encoding pushes the message over the server limit.");
        }

        return new ComposerAttachmentSizeEvaluation(
            cap,
            clampedBytes,
            false,
            false,
            $"{cap.ProviderLabel} send limit: {totalLabel} of {capLabel} guidance used.");
    }

    public string BuildMissingDownloadRecoveryGuidance(
        string? fileName,
        bool isLocalArchive,
        string? providerName = null)
    {
        var label = string.IsNullOrWhiteSpace(fileName) ? "An attachment" : $"'{fileName.Trim()}'";
        if (isLocalArchive)
        {
            return $"{label} is only metadata in this local archive: Tapal never fetches from the original provider automatically. Re-import the complete MBOX/EML source to recover missing payloads.";
        }

        var source = string.IsNullOrWhiteSpace(providerName) ? "the provider" : providerName.Trim();
        return $"If {label} shows as missing locally, open the source message or reconnect {source} and re-download the attachment body explicitly before preview or export.";
    }

    public string BuildFilesMetadataFilterFreshnessCaption(
        int shownCount,
        long totalMatches,
        bool currentAccountOnly,
        string? accountName)
    {
        var scope = currentAccountOnly && !string.IsNullOrWhiteSpace(accountName)
            ? accountName.Trim()
            : "all locally indexed mail";
        if (totalMatches <= 0)
        {
            return $"Local metadata index ({scope}): 0 matching entries. Filters match locally cached headers/file metadata only; press Refresh after sync or import.";
        }

        return $"Local metadata index ({scope}): showing {shownCount:N0} of {totalMatches:N0} indexed matches. Filters inspect locally cached attachment metadata only; press Refresh after new sync or import.";
    }

    private static string FormatMiB(long bytes) => $"{bytes / MiB} MiB";

    private static string? NormalizeToken(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

    private static string? ExtractDomain(string? emailAddress)
    {
        if (string.IsNullOrWhiteSpace(emailAddress)) return null;
        var at = emailAddress.LastIndexOf('@');
        if (at < 0 || at == emailAddress.Length - 1) return null;
        return emailAddress[(at + 1)..].Trim().TrimEnd('>').ToLowerInvariant();
    }

    public DefensiveAttachmentCaptureBatch TryCaptureOutboundPayloads(
        IReadOnlyList<(string FileName, string ContentType, byte[]? Bytes)> inputs,
        long maxSingleAttachmentBytes,
        long maxAggregateMemoryBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (maxSingleAttachmentBytes <= 0 || maxAggregateMemoryBytes < maxSingleAttachmentBytes)
        {
            return DefensiveAttachmentCaptureBatch.Rejected("invalid_memory_budget");
        }

        var copied = new List<byte[]>(inputs.Count);
        var items = new List<DefensiveAttachmentPayload>(inputs.Count);
        var total = 0L;
        var committed = false;
        try
        {
            foreach (var input in inputs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(input.FileName) ||
                    string.IsNullOrWhiteSpace(input.ContentType) ||
                    input.Bytes is null)
                {
                    return DefensiveAttachmentCaptureBatch.Rejected("missing_attachment_metadata_or_bytes");
                }

                if (input.Bytes.Length > maxSingleAttachmentBytes ||
                    input.Bytes.Length > maxAggregateMemoryBytes - total)
                {
                    return DefensiveAttachmentCaptureBatch.Rejected("aggregate_memory_permit_exceeded");
                }

                var ownedCopy = new byte[input.Bytes.Length];
                input.Bytes.AsSpan().CopyTo(ownedCopy);
                copied.Add(ownedCopy);
                total += ownedCopy.Length;
                var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(ownedCopy));
                items.Add(new DefensiveAttachmentPayload(input.FileName.Trim(), input.ContentType.Trim(), ownedCopy, hash));
            }

            cancellationToken.ThrowIfCancellationRequested();
            committed = true;
            return new DefensiveAttachmentCaptureBatch(true, total, items.AsReadOnly(), copied.ToArray(), null);
        }
        finally
        {
            if (!committed)
            {
                foreach (var buf in copied)
                {
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(buf);
                }
            }
        }
    }
}

public sealed record DefensiveAttachmentPayload(
    string FileName,
    string ContentType,
    byte[] OwnedBytes,
    string Sha256Hex);

public sealed class DefensiveAttachmentCaptureBatch : IDisposable
{
    private readonly byte[][] ownedBuffers;
    private bool disposed;

    internal DefensiveAttachmentCaptureBatch(
        bool isAdmitted,
        long totalBytes,
        IReadOnlyList<DefensiveAttachmentPayload> payloads,
        byte[][] ownedBuffers,
        string? refusalReason)
    {
        IsAdmitted = isAdmitted;
        TotalBytes = totalBytes;
        Payloads = payloads;
        this.ownedBuffers = ownedBuffers;
        RefusalReason = refusalReason;
    }

    public bool IsAdmitted { get; }
    public long TotalBytes { get; }
    public IReadOnlyList<DefensiveAttachmentPayload> Payloads { get; }
    public string? RefusalReason { get; }

    public static DefensiveAttachmentCaptureBatch Rejected(string reason) =>
        new(false, 0L, Array.Empty<DefensiveAttachmentPayload>(), Array.Empty<byte[]>(), reason);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var buffer in ownedBuffers)
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer);
        }
    }
}
