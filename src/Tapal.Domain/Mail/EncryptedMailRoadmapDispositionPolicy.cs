// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.Core.Mail;

public enum EncryptedMailProtectionKind
{
    None = 0,
    SmimeMimeOrAttachment = 1,
    OpenPgpMimeOrAttachment = 2
}

public sealed record EncryptedMailDisposition(
    EncryptedMailProtectionKind ProtectionKind,
    bool PreservedAsOpaquePayload,
    bool AllowAiSummary,
    bool AllowSearchIndexing,
    bool AllowDiagnosticExport,
    bool AllowMcpBodyRead,
    bool AllowOutgoingSignOrEncrypt,
    bool RequiresExplicitProviderFallback,
    string UserDisclosureNotice);

/// <summary>
/// Classifies S/MIME and OpenPGP cryptographic MIME types and attachment extensions so
/// Tapal v1 keeps encrypted payloads opaque across AI, search, diagnostics, and MCP.
/// </summary>
public static class EncryptedMailRoadmapDispositionPolicy
{
    private static readonly HashSet<string> SmimeMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/pkcs7-mime",
        "application/x-pkcs7-mime",
        "application/pkcs7-signature",
        "application/x-pkcs7-signature"
    };

    private static readonly HashSet<string> PgpMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/pgp-encrypted",
        "application/pgp-signature",
        "application/pgp-keys"
    };

    private static readonly string[] SmimeExtensions = [".p7m", ".p7s", ".p7c"];
    private static readonly string[] PgpExtensions = [".pgp", ".gpg", ".asc"];

    public static EncryptedMailDisposition Classify(
        string? mediaType,
        IEnumerable<string>? attachmentFileNames = null)
    {
        var normalizedType = (mediaType ?? string.Empty).Split(';', 2)[0].Trim();
        var kind = EncryptedMailProtectionKind.None;

        if (SmimeMediaTypes.Contains(normalizedType) ||
            (string.Equals(normalizedType, "multipart/signed", StringComparison.OrdinalIgnoreCase) &&
             (attachmentFileNames?.Any(f => EndsWithAny(f, SmimeExtensions)) ?? false)))
        {
            kind = EncryptedMailProtectionKind.SmimeMimeOrAttachment;
        }
        else if (PgpMediaTypes.Contains(normalizedType) ||
                 string.Equals(normalizedType, "multipart/encrypted", StringComparison.OrdinalIgnoreCase) ||
                 (string.Equals(normalizedType, "multipart/signed", StringComparison.OrdinalIgnoreCase) &&
                  (attachmentFileNames?.Any(f => EndsWithAny(f, PgpExtensions)) ?? false)))
        {
            kind = EncryptedMailProtectionKind.OpenPgpMimeOrAttachment;
        }
        else if (attachmentFileNames is not null)
        {
            foreach (var name in attachmentFileNames)
            {
                if (EndsWithAny(name, SmimeExtensions))
                {
                    kind = EncryptedMailProtectionKind.SmimeMimeOrAttachment;
                    break;
                }
                if (EndsWithAny(name, PgpExtensions))
                {
                    kind = EncryptedMailProtectionKind.OpenPgpMimeOrAttachment;
                    break;
                }
            }
        }

        if (kind == EncryptedMailProtectionKind.None)
        {
            return new EncryptedMailDisposition(
                EncryptedMailProtectionKind.None,
                PreservedAsOpaquePayload: false,
                AllowAiSummary: true,
                AllowSearchIndexing: true,
                AllowDiagnosticExport: true,
                AllowMcpBodyRead: true,
                AllowOutgoingSignOrEncrypt: false,
                RequiresExplicitProviderFallback: false,
                UserDisclosureNotice: "Standard plaintext or HTML message; no S/MIME or OpenPGP protection detected.");
        }

        return new EncryptedMailDisposition(
            ProtectionKind: kind,
            PreservedAsOpaquePayload: true,
            AllowAiSummary: false,
            AllowSearchIndexing: false,
            AllowDiagnosticExport: false,
            AllowMcpBodyRead: false,
            AllowOutgoingSignOrEncrypt: false,
            RequiresExplicitProviderFallback: true,
            UserDisclosureNotice: "Encrypted or signed S/MIME/PGP messages are preserved untouched in Tapal v1. Use your provider web client or system S/MIME/PGP client to decrypt, verify, sign, or encrypt.");
    }

    private static bool EndsWithAny(string? fileName, string[] extensions)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        var trimmed = fileName.Trim();
        foreach (var ext in extensions)
        {
            if (trimmed.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
