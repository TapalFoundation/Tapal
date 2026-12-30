// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Domain;

// Product format facts only. Neither a reference nor a digest is a live writer,
// archive observation, attachment loan or permission to replace an editor.
public static class ComposerPreservedInputContract
{
    public const string FileName = "composer-preserved-input.json";
    public const string EncryptionKeyName = "tapal.composer-recovery.key.v1";
    public const string EncryptionContext = "Tapal.ComposerPreservedInput.v1";
    public const int ArchiveDocumentSchemaVersion = 1;
    public const int ReferenceSchemaVersion = 1;
    public const int MainDocumentSchemaVersion = 6;
    public const int CanonicalSnapshotSchemaVersion = 5;
    public const int RecipientDefaultsSnapshotSchemaVersion = 7;
    public const int RecipientDefaultsStateSchemaVersion = 1;
    public const int PairHeaderBytes = 20;

    // These are derived OUTPUT bounds for every admitted unprepared snapshot,
    // not smaller input limits. The existing 160/224 MiB main limits stay intact.
    // Total raw/metadata text is 4 Mi UTF16 units; each escapes to <=6 JSON bytes.
    // At most 256 independently padded attachments contain <=32 MiB altogether.
    // The fixed syntax of at most17 root plus14 provenance properties and
    // 3*256 attachment properties stays below the original1MiB allowance.
    // Provenance values share the SAME aggregate text cap above.
    public const int MaximumUnpreparedSnapshotUtf8Bytes =
        6 * DraftRequestCapture.MaximumTextCharacters +
        4 * ((DraftRequestCapture.MaximumAggregateAttachmentBytes + 2) / 3) +
        4 * DraftRequestCapture.MaximumAttachments + 1024 * 1024;
    public const int MaximumPendingCurrentBase64Characters =
        4 * ((MaximumUnpreparedSnapshotUtf8Bytes + 2) / 3);
    public const int MaximumPairPayloadBytes =
        2 * MaximumUnpreparedSnapshotUtf8Bytes + PairHeaderBytes;
    public const int MaximumConditionalPlaintextBytes =
        4 * ((MaximumPairPayloadBytes + 2) / 3) + 1024;
    public const int MaximumEncryptedFileBytes =
        4 * ((MaximumConditionalPlaintextBytes + 2) / 3) + 1024;
    public const int MaximumReferenceMetadataBytes = 64 * 1024;
    public const int MaximumStagedMainPlaintextBytes =
        MaximumUnpreparedSnapshotUtf8Bytes + MaximumPendingCurrentBase64Characters +
        MaximumReferenceMetadataBytes;
    public const int MaximumStagedMainEnvelopeBytes =
        4 * ((MaximumStagedMainPlaintextBytes + 2) / 3) + 1024;

    public static bool IsSupportedPayloadSchemaVersion(int version) =>
        version is 1 or 2 or 3 or 4 or 5 or RecipientDefaultsSnapshotSchemaVersion;

    public static bool IsSupportedDocumentSchemaVersion(int version) =>
        IsSupportedPayloadSchemaVersion(version) || version == MainDocumentSchemaVersion;

    // Inert entered-data capture. Each existing caller supplies its SAME original
    // text/Unicode/aggregate admission; this method adds no independent budget.
    public static ComposerRecipientDefaultsState CaptureRecipientDefaults(
        ComposerRecipientDefaultsState state, Action<string, int> admitText)
    {
        ArgumentNullException.ThrowIfNull(state); ArgumentNullException.ThrowIfNull(admitText);
        if (state.SchemaVersion != RecipientDefaultsStateSchemaVersion) throw Invalid();
        foreach (var claim in new[] { state.AccountId, state.AccountIncarnationId,
            state.IdentityId, state.IdentityIncarnationId, state.DefaultsRevision })
            if (claim is not null) admitText(claim, 4096);
        foreach (var value in new[] { state.CcBase, state.CcApplied, state.BccBase, state.BccApplied })
            admitText(value, DraftRequestCapture.MaximumTextCharacters);
        if (!state.CcEdited && !OriginalAppend(state.CcBase, state.CcApplied) ||
            !state.BccEdited && !OriginalAppend(state.BccBase, state.BccApplied) ||
            state.DefaultsSuppressed && (state.CcBase != state.CcApplied || state.BccBase != state.BccApplied))
            throw Invalid();
        return state with { }; // Immutable scalar/string copy, never an account or sender grant.

        static bool OriginalAppend(string baseline, string applied)
        {
            if (applied == baseline) return true;
            var separator = baseline.Length == 0 ? 0 : 1;
            return applied.Length > baseline.Length + separator &&
                applied.AsSpan(0, baseline.Length).SequenceEqual(baseline.AsSpan()) &&
                (separator == 0 || applied[baseline.Length] == (char)10);
        }
    }

    public static void ValidateReference(ComposerPreservedInputReference reference, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.SchemaVersion != ReferenceSchemaVersion ||
            !IsLowerHex(reference.ArchiveRecordIdentity, 32) ||
            !IsLowerHex(reference.PairSha256, 64) || reference.OriginalRevision <= 0 ||
            !IsRecoveryIdentity(reference.OriginalRecoveryId) ||
            (reference.ExpectedArchiveRecordIdentity is null
                ? reference.ExpectedArchiveRevision is not null
                : !IsLowerHex(reference.ExpectedArchiveRecordIdentity, 32) ||
                  reference.ExpectedArchiveRevision is null or <= 0))
            throw Invalid();
        if (reference.Phase == ComposerPreservedInputPhase.Staged)
        {
            if (!IsCanonicalBase64(reference.PendingCurrentBase64,
                    MaximumPendingCurrentBase64Characters, cancellationToken)) throw Invalid();
        }
        else if (reference.Phase != ComposerPreservedInputPhase.CurrentSelected ||
                 reference.PendingCurrentBase64 is not null) throw Invalid();
    }

    public static bool IsLowerHex(string? value, int length)
    {
        if (value is null || value.Length != length) return false;
        foreach (var c in value)
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }

    internal static bool IsRecoveryIdentity(string? value)
    {
        if (value is null || value.Length is 0 or > 4096 || string.IsNullOrWhiteSpace(value)) return false;
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i]) || char.IsLowSurrogate(value[i])) return false;
            if (char.IsHighSurrogate(value[i]) &&
                (++i == value.Length || !char.IsLowSurrogate(value[i]))) return false;
        }
        return true;
    }

    internal static bool IsCanonicalBase64(string? value, int maximum, CancellationToken cancellationToken)
    {
        if (value is null || value.Length == 0 || value.Length > maximum || value.Length % 4 != 0)
            return false;
        var padding = value.EndsWith("==", StringComparison.Ordinal) ? 2 :
            value.EndsWith("=", StringComparison.Ordinal) ? 1 : 0;
        for (var i = 0; i < value.Length - padding; i++)
        {
            if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (Base64Value(value[i]) < 0) return false;
        }
        // Padding bits must be zero; whitespace and embedded '=' were refused.
        var last = Base64Value(value[value.Length - padding - 1]);
        return padding == 0 || (padding == 2 ? (last & 15) == 0 : (last & 3) == 0);
    }

    private static int Base64Value(char c) => c switch
    {
        >= 'A' and <= 'Z' => c - 'A', >= 'a' and <= 'z' => c - 'a' + 26,
        >= '0' and <= '9' => c - '0' + 52, '+' => 62, '/' => 63, _ => -1
    };

    internal static InvalidDataException Invalid() =>
        new("The preserved composer input format is unsupported. Keep the original inputs and files.");
}

public enum ComposerPreservedInputPhase { Staged = 0, CurrentSelected = 1 }

public sealed record ComposerPreservedInputReference(
    int SchemaVersion,
    string ArchiveRecordIdentity,
    string PairSha256,
    string OriginalRecoveryId,
    long OriginalRevision,
    string? ExpectedArchiveRecordIdentity,
    long? ExpectedArchiveRevision,
    ComposerPreservedInputPhase Phase,
    string? PendingCurrentBase64) : ComposerRecoveryPreservedState;

// Snapshot strings are canonical raw JSON, not HTML. The original UI codec owns
// their unprepared-content validation; this shared product wire only frames them.
public sealed record ComposerPreservedPair(
    int OriginalSchemaVersion, string OriginalSnapshot, string CurrentSnapshot);

public static class ComposerPreservedPairWire
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static ReadOnlySpan<byte> Magic => "TPCP0001"u8;

    public static byte[] Encode(ComposerPreservedPair pair)
    {
        ArgumentNullException.ThrowIfNull(pair);
        if (!ComposerPreservedInputContract.IsSupportedPayloadSchemaVersion(pair.OriginalSchemaVersion) ||
            pair.OriginalSnapshot is null || pair.CurrentSnapshot is null) throw ComposerPreservedInputContract.Invalid();
        var a = Utf8.GetByteCount(pair.OriginalSnapshot);
        var b = Utf8.GetByteCount(pair.CurrentSnapshot);
        ValidateLengths(a, b);
        var output = new byte[checked(ComposerPreservedInputContract.PairHeaderBytes + a + b)];
        try
        {
            Magic.CopyTo(output);
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(8), pair.OriginalSchemaVersion);
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(12), a);
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(16), b);
            Utf8.GetBytes(pair.OriginalSnapshot.AsSpan(), output.AsSpan(20, a));
            Utf8.GetBytes(pair.CurrentSnapshot.AsSpan(), output.AsSpan(20 + a, b));
            return output; // Original conditional encoder owns and clears this temporary.
        }
        catch { CryptographicOperations.ZeroMemory(output); throw; }
    }

    public static ComposerPreservedPair Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < ComposerPreservedInputContract.PairHeaderBytes ||
            payload.Length > ComposerPreservedInputContract.MaximumPairPayloadBytes ||
            !payload[..8].SequenceEqual(Magic)) throw ComposerPreservedInputContract.Invalid();
        var version = BinaryPrimitives.ReadInt32LittleEndian(payload[8..]);
        var a = BinaryPrimitives.ReadInt32LittleEndian(payload[12..]);
        var b = BinaryPrimitives.ReadInt32LittleEndian(payload[16..]);
        ValidateLengths(a, b);
        if (!ComposerPreservedInputContract.IsSupportedPayloadSchemaVersion(version) ||
            payload.Length != checked(ComposerPreservedInputContract.PairHeaderBytes + a + b))
            throw ComposerPreservedInputContract.Invalid();
        return new(version, Utf8.GetString(payload.Slice(20, a)), Utf8.GetString(payload.Slice(20 + a, b)));
    }

    public static string ComputeSha256(ComposerPreservedPair pair)
    {
        var bytes = Encode(pair);
        try { return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void ValidateLengths(int a, int b)
    {
        if (a <= 0 || b <= 0 ||
            a > ComposerPreservedInputContract.MaximumUnpreparedSnapshotUtf8Bytes ||
            b > ComposerPreservedInputContract.MaximumUnpreparedSnapshotUtf8Bytes)
            throw ComposerPreservedInputContract.Invalid();
    }
}
