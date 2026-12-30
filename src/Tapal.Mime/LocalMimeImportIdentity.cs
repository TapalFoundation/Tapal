using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Domain;

namespace Tapal.Mime;

/// <summary>Explicit prior text-decoding contract used only to locate legacy identity candidates.</summary>
public enum LegacyMimeIdentityMode
{
    /// <summary>No legacy decoded-text fallback. In particular, do not infer old MBOX unescaping or framing.</summary>
    None,
    /// <summary>Apple's prior UTF-8 replacement decoder, which did not strip a BOM from extracted MIME.</summary>
    AppleUtf8,
    /// <summary>Prior EML StreamReader/File.ReadAllText UTF-8 default with BOM detection enabled.</summary>
    BomAwareEml
}

public sealed record LocalMimeImportIdentityResult(
    string CanonicalId,
    IReadOnlyList<string> LegacyCandidateIds);

/// <summary>
/// Derives account-scoped canonical identity from a complete byte MIME projection.
/// Legacy strings are lookup hints only; they never become stored MIME, content
/// equality evidence, or deletion authority. Callers still resolve candidates in
/// account/folder scope with exact bytes through the atomic import command.
/// </summary>
public static class LocalMimeImportIdentity
{
    /// <summary>
    /// Keep the document alive and unmodified until completion. An explicit Message-ID
    /// retains the family's account-scoped SHA-256/24 identity; absent IDs use
    /// raw-v2 plus the full original-byte digest as the source identity. The returned
    /// candidate collection is an owned read-only snapshot, capped by the Domain
    /// limit. Original raw bytes are copied into one fixed owned buffer only when
    /// a legacy text mode is selected, and cleared on every completion path.
    /// Decoded legacy strings cannot be explicitly erased from managed memory.
    /// </summary>
    public static async Task<LocalMimeImportIdentityResult> CreateAsync(
        OwnedMimeImportDocument document,
        string accountId,
        LocalImportMessageIdFamily family,
        LegacyMimeIdentityMode mode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var prefix = family switch
        {
            LocalImportMessageIdFamily.Direct => "imported-eml-",
            LocalImportMessageIdFamily.AppleMail => "apple-import-",
            LocalImportMessageIdFamily.Thunderbird => "thunderbird-import-",
            _ => throw new ArgumentOutOfRangeException(nameof(family))
        };
        if (mode is not LegacyMimeIdentityMode.None and not LegacyMimeIdentityMode.AppleUtf8 and not LegacyMimeIdentityMode.BomAwareEml)
            throw new ArgumentOutOfRangeException(nameof(mode));
        cancellationToken.ThrowIfCancellationRequested();
        if (!document.HasCompleteProjection)
            throw new InvalidDataException("Import identity requires a complete MIME projection.");
        var fingerprint = document.RawFingerprint;
        if (LocalImportFingerprint.ClassifyMessage(fingerprint) != LocalImportMessageFingerprintKind.RawMimeBytesV2)
            throw new InvalidDataException("Import identity requires a recognized raw-byte fingerprint.");
        var messageId = document.Projection.MessageId;
        var sourceIdentity = string.IsNullOrWhiteSpace(messageId)
            ? "raw-v2-" + fingerprint[^64..]
            : messageId;
        var canonical = AccountScopedId(prefix, accountId, sourceIdentity);
        var candidates = new List<string>(LocalImportLegacyMessageIds.MaximumCandidateCount);

        if (mode != LegacyMimeIdentityMode.None)
        {
            if (document.RawLength > Array.MaxLength)
                throw new InvalidDataException("The MIME payload exceeds the legacy identity snapshot limit.");
            var raw = new byte[checked((int)document.RawLength)];
            try
            {
                using (var destination = new MemoryStream(raw, writable: true))
                {
                    await document.CopyRawToAsync(destination, cancellationToken);
                    if (destination.Position != raw.Length)
                        throw new InvalidDataException("The MIME payload changed during identity capture.");
                }
                string legacyText;
                if (mode == LegacyMimeIdentityMode.AppleUtf8)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    legacyText = Encoding.UTF8.GetString(raw);
                }
                else
                {
                    using var source = new MemoryStream(raw, writable: false);
                    using var reader = new StreamReader(source, Encoding.UTF8,
                        detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
                    legacyText = await reader.ReadToEndAsync(cancellationToken);
                }
                cancellationToken.ThrowIfCancellationRequested();
                var legacyIdentity = ReadLegacyMessageId(legacyText, cancellationToken) ?? LegacyRawIdentity(legacyText);
                // The actual prior account-scoped ID takes priority over generic
                // historical factory hints if the shared candidate cap is reached.
                AddCandidate(AccountScopedId(prefix, accountId, legacyIdentity));
                if (!string.IsNullOrWhiteSpace(legacyIdentity))
                    foreach (var candidate in LocalImportLegacyMessageIds.Create(family, legacyIdentity))
                        AddCandidate(candidate);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(raw);
            }
        }

        // Message-ID hints do not depend on a guessed old MBOX text projection.
        // A no-ID None-mode input intentionally has no legacy fallback hints.
        if (!string.IsNullOrWhiteSpace(messageId))
            foreach (var candidate in LocalImportLegacyMessageIds.Create(family, messageId))
                AddCandidate(candidate);
        cancellationToken.ThrowIfCancellationRequested();
        return new LocalMimeImportIdentityResult(canonical, Array.AsReadOnly(candidates.ToArray()));

        void AddCandidate(string candidate)
        {
            if (candidates.Count < LocalImportLegacyMessageIds.MaximumCandidateCount &&
                !string.IsNullOrWhiteSpace(candidate) &&
                !string.Equals(candidate, canonical, StringComparison.Ordinal) &&
                !candidates.Contains(candidate, StringComparer.Ordinal))
                candidates.Add(candidate);
        }
    }

    private static string AccountScopedId(string prefix, string accountId, string identity)
    {
        var bytes = Encoding.UTF8.GetBytes($"{accountId}\u001f{identity}");
        try { return prefix + Convert.ToHexStringLower(SHA256.HashData(bytes))[..24]; }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string LegacyRawIdentity(string raw)
    {
        var normalized = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\n');
        var bytes = Encoding.UTF8.GetBytes(normalized);
        try { return "raw-" + Convert.ToHexStringLower(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    // Mirror only SimpleMimeParser's old identity projection: CRLF separator
    // precedence, LF splitting, case-insensitive last header, continuation folding,
    // value Trim(), then Trim('<', '>', ' '). Do not invoke its body/attachment parser.
    private static string? ReadLegacyMessageId(string raw, CancellationToken cancellationToken)
    {
        var marker = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (marker < 0) marker = raw.IndexOf("\n\n", StringComparison.Ordinal);
        var headers = (marker < 0 ? raw : raw[..marker]).Replace("\r\n", "\n", StringComparison.Ordinal);
        string? currentName = null;
        StringBuilder? messageId = null;
        for (var start = 0; start <= headers.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var newline = headers.IndexOf('\n', start);
            var end = newline < 0 ? headers.Length : newline;
            var line = headers[start..end];
            if (line.StartsWith(' ') || line.StartsWith('\t'))
            {
                if (string.Equals(currentName, "Message-ID", StringComparison.OrdinalIgnoreCase))
                    messageId!.Append(' ').Append(line.Trim());
            }
            else
            {
                var colon = line.IndexOf(':', StringComparison.Ordinal);
                if (colon > 0)
                {
                    currentName = line[..colon];
                    if (string.Equals(currentName, "Message-ID", StringComparison.OrdinalIgnoreCase))
                        messageId = new StringBuilder(line[(colon + 1)..].Trim());
                }
            }
            if (newline < 0) break;
            start = newline + 1;
        }
        return messageId?.ToString().Trim('<', '>', ' ');
    }
}
