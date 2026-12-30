// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Tapal.Core.Domain;
using Innvt.Framework.Abstractions.Persistence;

namespace Tapal.App.Services;

internal static partial class ComposerRecoveryCodec
{
    internal static int DocumentSchemaVersion(ComposerRecoverySnapshot snapshot) =>
        snapshot.PreservedInput is null ? snapshot.SchemaVersion :
            ComposerPreservedInputContract.MainDocumentSchemaVersion;

    internal static bool IsSupportedDocumentSchemaVersion(int version) =>
        ComposerPreservedInputContract.IsSupportedDocumentSchemaVersion(version);

    internal static ComposerPreservedPair CapturePreservedPair(
        ComposerRecoverySnapshot original, ComposerRecoverySnapshot current,
        CancellationToken token)
    {
        RequireUnprepared(original, originalRecord: true);
        RequireUnprepared(current, originalRecord: false);
        var a = ComposerRecoveryAttachmentOutput.BindAlias(original, original with
        { SchemaVersion = CanonicalPayloadSchemaVersion(original),
            PreservedInput = null });
        var b = ComposerRecoveryAttachmentOutput.BindAlias(current, current with
        { SchemaVersion = CanonicalPayloadSchemaVersion(current),
            Revision = 0, PreservedInput = null });
        return new(original.SchemaVersion, SnapshotText(a, token), SnapshotText(b, token));
    }

    internal static ComposerPreservedPair ValidatePreservedPair(ComposerPreservedPair pair)
    {
        _ = ValidatePreservedPairFacts(pair, CancellationToken.None);
        return pair; // Three immutable scalar/string values; no borrowed buffers.
    }

    private static (string RecoveryId, long Revision) ValidatePreservedPairFacts(
        ComposerPreservedPair pair, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(pair);
        if (!IsSupportedSchemaVersion(pair.OriginalSchemaVersion)) throw Invalid();
        var original = ValidateSnapshotText(pair.OriginalSnapshot, originalRecord: true, token);
        if ((pair.OriginalSchemaVersion == ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) !=
            (original.ContentSchemaVersion == ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion)) throw Invalid();
        ValidateSnapshotText(pair.CurrentSnapshot, originalRecord: false, token);
        return (original.RecoveryId, original.Revision);
    }

    // One pure relation for service observation and fresh receiving. A's
    // provenance is independent of B and of a later edited/selected main C.
    internal static bool PreservedPairMatchesReference(ComposerPreservedPair pair,
        ComposerPreservedInputReference reference, CancellationToken token)
    {
        ComposerPreservedInputContract.ValidateReference(reference, token);
        var original = ValidatePreservedPairFacts(pair, token);
        return original.RecoveryId == reference.OriginalRecoveryId &&
            original.Revision == reference.OriginalRevision &&
            ComposerPreservedPairWire.ComputeSha256(pair) == reference.PairSha256;
    }

    internal static string EncodePendingCurrent(ComposerPreservedPair pair) =>
        EncodePendingSnapshotText(pair.CurrentSnapshot);

    internal static string EncodePendingSnapshotText(string canonicalSnapshot)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        byte[]? bytes = null;
        try
        {
            bytes = buffers is null ? Utf8.GetBytes(canonicalSnapshot) :
                buffers.Produce(() => Utf8.GetBytes(canonicalSnapshot));
            return Convert.ToBase64String(bytes);
        }
        catch (Exception body) { buffers?.RecordBodyFailure(body); throw; }
        finally { ClearTemporary(bytes, buffers); }
    }

    internal static ComposerPreservedPair RecoverStagedPreservedPair(
        ComposerRecoverySnapshot guarded, CancellationToken token)
    {
        var reference = guarded.PreservedInput as ComposerPreservedInputReference ?? throw Invalid();
        ComposerPreservedInputContract.ValidateReference(reference, token);
        if (reference.Phase != ComposerPreservedInputPhase.Staged ||
            guarded.IsRetired || guarded.RecoveryId != reference.OriginalRecoveryId ||
            guarded.Revision != checked(reference.OriginalRevision + 1)) throw Invalid();
        RequireUnprepared(guarded, originalRecord: true, allowReference: true);
        var original = ComposerRecoveryAttachmentOutput.BindAlias(guarded, guarded with
        { Revision = reference.OriginalRevision, PreservedInput = null });
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        byte[]? bytes = null;
        try
        {
            bytes = buffers is null ? Convert.FromBase64String(reference.PendingCurrentBase64!) :
                buffers.Produce(() => Convert.FromBase64String(reference.PendingCurrentBase64!));
            if (bytes.Length > ComposerPreservedInputContract.MaximumUnpreparedSnapshotUtf8Bytes) throw Limit();
            var current = Utf8.GetString(bytes);
            ValidateSnapshotText(current, originalRecord: false, token);
            var normalized = ComposerRecoveryAttachmentOutput.BindAlias(original, original with
            { SchemaVersion = CanonicalPayloadSchemaVersion(original) });
            var pair = new ComposerPreservedPair(original.SchemaVersion, SnapshotText(normalized, token), current);
            if (!string.Equals(ComposerPreservedPairWire.ComputeSha256(pair), reference.PairSha256,
                    StringComparison.Ordinal)) throw Invalid();
            return pair;
        }
        catch (Exception body) { buffers?.RecordBodyFailure(body); throw; }
        finally { ClearTemporary(bytes, buffers); }
    }

    private static void ValidatePreservedSnapshot(ComposerRecoverySnapshot snapshot, CancellationToken token)
    {
        if (snapshot.PreservedInput is null) return;
        if (snapshot.PreservedInput is ComposerManagedInputReference managed)
        { ValidateManagedSnapshot(snapshot, managed, token); return; }
        if (snapshot.PreservedInput is not ComposerPreservedInputReference reference) throw Invalid();
        ComposerPreservedInputContract.ValidateReference(reference, token);
        if (reference.Phase == ComposerPreservedInputPhase.Staged)
            _ = RecoverStagedPreservedPair(snapshot, token);
        else
        {
            Identity(snapshot.RecoveryId);
            if (snapshot.Revision < checked(reference.OriginalRevision + 2)) throw Invalid();
        }
    }

    // Caller owns the complete validated authenticated main capture. Required
    // pending bytes are already durable inside that document even before its
    // archive CAS. Reuse the original recovery/canonical parsers and equality;
    // this bool supplies no selected editor, publication or cleanup authority.
    internal static bool PendingPreservedInputMatches(ComposerRecoverySnapshot main,
        ComposerRecoverySnapshot rawCurrent, CancellationToken token)
    {
        if (main.PreservedInput is ComposerPreservedInputReference { Phase: ComposerPreservedInputPhase.Staged })
            return ValidateSnapshotText(RecoverStagedPreservedPair(main, token).CurrentSnapshot,
                originalRecord: false, token, compareEnteredInput: rawCurrent).InputMatches;
        if (main.PreservedInput is ComposerManagedInputReference { Transition.PendingTargetBase64: not null } managed)
            return ValidateSnapshotText(RecoverPendingManagedSnapshotText(managed, token),
                originalRecord: false, token, allowAnyRevision: true, compareEnteredInput: rawCurrent).InputMatches;
        return false;
    }

    private static string SnapshotText(ComposerRecoverySnapshot snapshot, CancellationToken token)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        byte[]? bytes = null;
        try
        {
            bytes = WriteSnapshot(snapshot, token, buffers);
            if (bytes.Length > ComposerPreservedInputContract.MaximumUnpreparedSnapshotUtf8Bytes) throw Limit();
            return Utf8.GetString(bytes);
        }
        catch (Exception body) { buffers?.RecordBodyFailure(body); throw; }
        finally { ClearTemporary(bytes, buffers); }
    }

    private static (string RecoveryId, long Revision, bool InputMatches, int ContentSchemaVersion) ValidateSnapshotText(
        string text, bool originalRecord, CancellationToken token, bool allowAnyRevision = false,
        string? expectedSha256 = null, ComposerRecoverySnapshot? compareEnteredInput = null)
    {
        if (text is null || Utf8.GetByteCount(text) >
            ComposerPreservedInputContract.MaximumUnpreparedSnapshotUtf8Bytes) throw Limit();
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        byte[]? bytes = null;
        ComposerRecoverySnapshot? snapshot = null;
        try
        {
            bytes = buffers is null ? Utf8.GetBytes(text) : buffers.Produce(() => Utf8.GetBytes(text));
            var parser = new Parser(bytes, token, buffers, allowPreservedInput: false);
            var document = parser.Document();
            if (document.Encrypted is { } envelope)
            { envelope.Dispose(); throw Invalid(); }
            snapshot = document.Snapshot ?? throw Invalid();
            RequireUnprepared(snapshot, originalRecord && !allowAnyRevision);
            if (snapshot.SchemaVersion != CanonicalPayloadSchemaVersion(snapshot) ||
                (!allowAnyRevision && !originalRecord && snapshot.Revision != 0)) throw Invalid();
            if (!SnapshotHasCanonicalBytes(snapshot, bytes, token, buffers)) throw Invalid();
            if (expectedSha256 is not null) RequireManagedSnapshotDigest(bytes, expectedSha256);
            return (snapshot.RecoveryId!, snapshot.Revision,
                compareEnteredInput is null || SameUnpreparedEnteredInput(snapshot, compareEnteredInput), snapshot.SchemaVersion);
        }
        catch (Exception body) { buffers?.RecordBodyFailure(body); throw; }
        finally
        {
            if (snapshot is not null) ClearAttachments(snapshot);
            ClearTemporary(bytes, buffers);
        }
    }

    private static void RequireUnprepared(ComposerRecoverySnapshot snapshot, bool originalRecord,
        bool allowReference = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!IsSupportedSchemaVersion(snapshot.SchemaVersion) || snapshot.IsRetired ||
            snapshot.PreparedSend is not null || snapshot.PreparedDraft is not null ||
            snapshot.PreparedScheduledSend is not null || snapshot.TrackRepliesForPreparedSend ||
            (!allowReference && snapshot.PreservedInput is not null) ||
            (originalRecord ? snapshot.Revision <= 0 : snapshot.Revision < 0)) throw Invalid();
        Identity(snapshot.RecoveryId);
    }

    private static void WriteLegacyPreservedReference(Utf8JsonWriter writer,
        ComposerPreservedInputReference reference, CancellationToken token,
        ProfileDocumentBufferScope? buffers)
    {
        ComposerPreservedInputContract.ValidateReference(reference, token);
        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion", reference.SchemaVersion);
        writer.WriteString("archiveRecordIdentity", reference.ArchiveRecordIdentity);
        writer.WriteString("pairSha256", reference.PairSha256);
        writer.WriteString("originalRecoveryId", reference.OriginalRecoveryId);
        writer.WriteNumber("originalRevision", reference.OriginalRevision);
        writer.WriteString("expectedArchiveRecordIdentity", reference.ExpectedArchiveRecordIdentity);
        if (reference.ExpectedArchiveRevision is { } revision) writer.WriteNumber("expectedArchiveRevision", revision);
        else writer.WriteNull("expectedArchiveRevision");
        writer.WriteNumber("phase", (int)reference.Phase);
        WritePendingSnapshotBase64(writer, "pendingCurrentBase64", reference.PendingCurrentBase64, token, buffers);
        writer.WriteEndObject();
    }

    private static void ClearTemporary(byte[]? bytes, ProfileDocumentBufferScope? buffers)
    {
        if (bytes is null) return;
        if (buffers is null) CryptographicOperations.ZeroMemory(bytes);
        else buffers.Clear(bytes);
    }

    internal static long PreservedValidationTemporaryByteUpperBound(int decryptedUtf8Length)
    {
        if (decryptedUtf8Length <= 0 || decryptedUtf8Length > ComposerPreservedInputArchiveWire.MaximumConditionalPlaintextBytes)
            throw Limit();
        // Conservative admission credit, distinct from per-file wire/input caps.
        // Covers nested UTF8/UTF16/base64 copies, canonical output growth, parser
        // metadata and both bounded attachment sets. It is not an OOM guarantee.
        return checked(32L * decryptedUtf8Length + 64L * 1024 * 1024);
    }

    internal static DocumentRecord<ComposerPreservedInputArchive> ValidatePreservedArchiveForCapture(
        ReadOnlyMemory<byte> plaintext, CancellationToken token, ProfileDocumentBufferScope actualBuffers)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (plaintext.Length == 0 || plaintext.Length > ComposerPreservedInputArchiveWire.MaximumConditionalPlaintextBytes) throw Limit();
            // Reuse the original complete canonical validator on the SAME
            // already-owned capture memory. No weaker projection or span clone.
            var record = ComposerPreservedInputDocumentCodec.Codec.ReadValidatedPayload(plaintext);
            token.ThrowIfCancellationRequested();
            return record; // Inert immutable facts only; no observation/write authority.
        }
        catch (Exception body) { actualBuffers.RecordBodyFailure(body); throw; }
    }

    // Pure validation for the original already-decrypted capture loan. No Load,
    // migration, key read, file mutation or adoption of a snapshot as authority.
    internal static void ValidatePreservedDocumentForCapture(ReadOnlySpan<byte> plaintext,
        CancellationToken token, ProfileDocumentBufferScope actualBuffers)
    {
        ComposerRecoverySnapshot? snapshot = null;
        try
        {
            var document = ReadDocument(plaintext, token, actualBuffers);
            if (document.Encrypted is { } envelope) { envelope.Dispose(); throw Invalid(); }
            snapshot = document.Snapshot ?? throw Invalid();
            if (DocumentSchemaVersion(snapshot) is not (ComposerPreservedInputContract.MainDocumentSchemaVersion or
                    ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion))
                throw Invalid();
        }
        catch (Exception body) { actualBuffers.RecordBodyFailure(body); throw; }
        finally { if (snapshot is not null) ClearAttachments(snapshot); }
    }
}

internal static class ComposerPreservedInputDocumentCodec
{
    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> Options = new();
    internal static ConditionalPrivateJsonDocumentCodec<ComposerPreservedInputArchive> Codec { get; } = new(
        static archive => ComposerRecoveryCodec.ValidatePreservedArchive(archive), ComposerPreservedInputArchiveWire.Encode,
        static bytes => ComposerRecoveryCodec.ValidatePreservedArchive(ComposerPreservedInputArchiveWire.Decode(bytes)),
        ComposerPreservedInputArchiveWire.MaximumManagedPayloadBytes,
        static options => Metadata<ConditionalPrivateJsonDocument>(options),
        static options => Metadata<EncryptedPrivateJsonDocument>(options),
        reuseCanonicalRead: true);

    private static JsonTypeInfo<T> Metadata<T>(JsonSerializerOptions source) =>
        AppJsonSerializer.TypeInfo<T>(Options.GetValue(source, static original => new JsonSerializerOptions(original)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false
        }));
}
