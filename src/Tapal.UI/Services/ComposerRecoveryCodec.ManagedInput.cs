// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json;
using Innvt.Framework.Abstractions.Persistence;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

internal static partial class ComposerRecoveryCodec
{
    internal static ComposerPreservedInputArchive ValidatePreservedArchive(
        ComposerPreservedInputArchive archive, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (archive is ComposerPreservedInputArchive.Legacy legacy)
        {
            _ = ValidatePreservedPairFacts(legacy.Pair, token);
            return archive;
        }
        if (archive is not ComposerPreservedInputArchive.Managed managed) throw Invalid();
        for (var index = 0; index < ComposerPreservedInputArchiveWire.SlotCount; index++)
        {
            token.ThrowIfCancellationRequested();
            var slot = ComposerPreservedInputArchiveWire.GetSlot(managed, index);
            if (slot.Generation <= 0 || !IsSupportedSchemaVersion(slot.ContentSchemaVersion) ||
                !ComposerPreservedInputContract.IsLowerHex(slot.SnapshotSha256, 64)) throw Invalid();
            if (slot.State == ComposerPreservedInputSlotState.Retired)
            {
                if (slot.Snapshot is not null) throw Invalid();
            }
            else
            {
                if (slot.State != ComposerPreservedInputSlotState.Active || slot.Snapshot is null) throw Invalid();
                // The SAME original parser/canonical comparison owns all raw
                // fields, attachment retirement and full text/byte limits.
                var facts = ValidateSnapshotText(slot.Snapshot, originalRecord: false, token,
                    allowAnyRevision: true, expectedSha256: slot.SnapshotSha256);
                if ((slot.ContentSchemaVersion == ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) !=
                    (facts.ContentSchemaVersion == ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion)) throw Invalid();
            }
        }
        return archive;
    }

    internal enum ManagedPreservedArchiveRelation { Ready, ExpectedArchive, TargetArchive }

    // Pure source grammar only. This relation never authenticates a record as
    // an original store observation, grants a user choice or supplies an ACK.
    internal static ManagedPreservedArchiveRelation ValidateManagedPreservedLink(
        ComposerRecoverySnapshot main, DocumentRecord<ComposerPreservedInputArchive> record,
        CancellationToken token)
    {
        if (main.PreservedInput is not ComposerManagedInputReference reference) throw Invalid();
        ValidateManagedSnapshot(main, reference, token);
        if (record.State != VersionedDocumentState.Active || record.RecordIdentity != reference.ArchiveRecordIdentity ||
            record.ImmutablePayload is not { } archive || record.Revision is not { } revision) throw Invalid();
        ValidatePreservedArchive(archive, token);
        var digest = ManagedArchiveSha256(archive, token);
        if (reference.Transition is not { } transition)
        {
            if (archive is not ComposerPreservedInputArchive.Managed || revision != reference.ArchiveRevision ||
                digest != reference.ArchivePayloadSha256) throw Invalid();
            return ManagedPreservedArchiveRelation.Ready;
        }
        if (revision == reference.ArchiveRevision && digest == reference.ArchivePayloadSha256)
        {
            if (transition.TargetArchiveRevision != checked(reference.ArchiveRevision + 1)) throw Invalid();
            if ((reference.ArchiveFormat == ComposerPreservedArchiveFormat.LegacyPair) !=
                (archive is ComposerPreservedInputArchive.Legacy)) throw Invalid();
            var target = BuildManagedArchiveTarget(main, reference, archive, token);
            if (ManagedArchiveSha256(target, token) != transition.TargetArchivePayloadSha256) throw Invalid();
            return ManagedPreservedArchiveRelation.ExpectedArchive;
        }
        if (revision != transition.TargetArchiveRevision ||
            digest != transition.TargetArchivePayloadSha256 || archive is not ComposerPreservedInputArchive.Managed managed)
            throw Invalid();
        ValidateManagedArchiveTarget(main, reference, managed, token);
        return ManagedPreservedArchiveRelation.TargetArchive;
    }

    // Reused by the product's actual operation after a genuine read. Returned
    // immutable data is a proposed successor, not permission to publish it.
    internal static ComposerPreservedInputArchive.Managed BuildManagedArchiveTarget(
        ComposerRecoverySnapshot guard, ComposerManagedInputReference reference,
        ComposerPreservedInputArchive expected, CancellationToken token)
    {
        ComposerManagedInputReferenceContract.Validate(reference, token);
        var transition = reference.Transition ?? throw Invalid();
        ValidatePreservedArchive(expected, token);
        if (transition.Intent == ComposerManagedInputIntent.UpgradeLegacy)
        {
            if (expected is not ComposerPreservedInputArchive.Legacy legacy) throw Invalid();
            return new(
                new(1, ComposerPreservedInputSlotState.Active, legacy.Pair.OriginalSchemaVersion,
                    ManagedSnapshotTextSha256(legacy.Pair.OriginalSnapshot, token), legacy.Pair.OriginalSnapshot),
                new(1, ComposerPreservedInputSlotState.Active,
                    ValidateSnapshotText(legacy.Pair.CurrentSnapshot, originalRecord: false, token).ContentSchemaVersion,
                    ManagedSnapshotTextSha256(legacy.Pair.CurrentSnapshot, token), legacy.Pair.CurrentSnapshot));
        }
        if (expected is not ComposerPreservedInputArchive.Managed managed || transition.Slot is not { } selected ||
            !ComposerPreservedInputArchiveWire.Matches(managed, selected)) throw Invalid();
        var slot = ComposerPreservedInputArchiveWire.GetSlot(managed, selected.Slot);
        ComposerPreservedInputSlot successor;
        if (transition.Intent == ComposerManagedInputIntent.RetireCopy)
        {
            if (slot.State != ComposerPreservedInputSlotState.Active) throw Invalid();
            successor = slot with { State = ComposerPreservedInputSlotState.Retired, Snapshot = null };
        }
        else if (transition.Intent == ComposerManagedInputIntent.KeepCurrent)
        {
            if (slot.State != ComposerPreservedInputSlotState.Retired) throw Invalid();
            var pending = RecoverPendingManagedSnapshotText(reference, token);
            successor = new(checked(slot.Generation + 1), ComposerPreservedInputSlotState.Active,
                transition.PendingTargetContentSchemaVersion!.Value, ManagedSnapshotTextSha256(pending, token), pending);
        }
        else if (transition.Intent == ComposerManagedInputIntent.ResumeCopy)
        {
            if (slot.State != ComposerPreservedInputSlotState.Active ||
                slot.ContentSchemaVersion != transition.PendingTargetContentSchemaVersion ||
                slot.Snapshot != RecoverPendingManagedSnapshotText(reference, token)) throw Invalid();
            var current = CaptureManagedSnapshotText(guard, transition.GuardSnapshotOriginalRevision, token);
            successor = new(checked(slot.Generation + 1), ComposerPreservedInputSlotState.Active,
                guard.SchemaVersion, ManagedSnapshotTextSha256(current, token), current);
        }
        else throw Invalid();
        return selected.Slot == 0 ? managed with { First = successor } : managed with { Second = successor };
    }

    private static void ValidateManagedArchiveTarget(ComposerRecoverySnapshot guard,
        ComposerManagedInputReference reference, ComposerPreservedInputArchive.Managed target, CancellationToken token)
    {
        var transition = reference.Transition ?? throw Invalid();
        if (transition.Intent == ComposerManagedInputIntent.UpgradeLegacy)
        {
            var first = target.First; var second = target.Second;
            if (first.State != ComposerPreservedInputSlotState.Active || second.State != ComposerPreservedInputSlotState.Active ||
                first.Generation != 1 || second.Generation != 1 ||
                second.ContentSchemaVersion != ValidateSnapshotText(second.Snapshot!, originalRecord: false, token).ContentSchemaVersion) throw Invalid();
            var original = new ComposerPreservedPair(first.ContentSchemaVersion, first.Snapshot!, second.Snapshot!);
            // After a crash, the target itself can reconstruct the exact old
            // pair, including original A's content version and both raw bodies.
            if (ManagedArchiveSha256(new ComposerPreservedInputArchive.Legacy(original), token) !=
                reference.ArchivePayloadSha256) throw Invalid();
            return;
        }
        var tokenSlot = transition.Slot ?? throw Invalid();
        var slot = ComposerPreservedInputArchiveWire.GetSlot(target, tokenSlot.Slot);
        if (transition.Intent == ComposerManagedInputIntent.RetireCopy)
        {
            if (slot.State != ComposerPreservedInputSlotState.Retired || slot.Generation != tokenSlot.Generation ||
                slot.SnapshotSha256 != tokenSlot.SnapshotSha256) throw Invalid();
            // Chosen retired bytes cannot reconstruct their former payload.
            // The full target digest remains the authenticated precommit; no
            // claim is made that this is a fresh expected-observation receipt.
            return;
        }
        if (slot.State != ComposerPreservedInputSlotState.Active || slot.Generation != checked(tokenSlot.Generation + 1))
            throw Invalid();
        if (transition.Intent == ComposerManagedInputIntent.KeepCurrent)
        {
            if (slot.ContentSchemaVersion != transition.PendingTargetContentSchemaVersion ||
                slot.Snapshot != RecoverPendingManagedSnapshotText(reference, token)) throw Invalid();
        }
        else if (transition.Intent == ComposerManagedInputIntent.ResumeCopy)
        {
            if (slot.ContentSchemaVersion != guard.SchemaVersion ||
                slot.Snapshot != CaptureManagedSnapshotText(guard, transition.GuardSnapshotOriginalRevision, token)) throw Invalid();
        }
        else throw Invalid();
    }

    internal static string ManagedArchiveSha256(ComposerPreservedInputArchive archive, CancellationToken token)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        byte[]? bytes = null;
        try
        {
            token.ThrowIfCancellationRequested();
            bytes = buffers is null ? ComposerPreservedInputArchiveWire.Encode(archive) :
                buffers.Produce(() => ComposerPreservedInputArchiveWire.Encode(archive));
            token.ThrowIfCancellationRequested();
            return ManagedDigest(bytes);
        }
        catch (Exception body) { buffers?.RecordBodyFailure(body); throw; }
        finally { ClearTemporary(bytes, buffers); }
    }

    private static string ManagedSnapshotTextSha256(string text, CancellationToken token)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        byte[]? bytes = null;
        try
        {
            token.ThrowIfCancellationRequested();
            bytes = buffers is null ? Utf8.GetBytes(text) : buffers.Produce(() => Utf8.GetBytes(text));
            token.ThrowIfCancellationRequested();
            return ManagedDigest(bytes);
        }
        catch (Exception body) { buffers?.RecordBodyFailure(body); throw; }
        finally { ClearTemporary(bytes, buffers); }
    }

    internal static bool ManagedArchiveContainsSnapshot(ComposerPreservedInputArchive archive,
        ComposerRecoverySnapshot source, CancellationToken token, bool enteredInputOnly = false)
    {
        RequireUnprepared(source, originalRecord: false, allowReference: true);
        ValidatePreservedArchive(archive, token);
        if (archive is ComposerPreservedInputArchive.Legacy legacy)
            return Contains(legacy.Pair.OriginalSnapshot, legacy.Pair.OriginalSchemaVersion) ||
                Contains(legacy.Pair.CurrentSnapshot,
                    ValidateSnapshotText(legacy.Pair.CurrentSnapshot, originalRecord: false, token).ContentSchemaVersion);
        if (archive is not ComposerPreservedInputArchive.Managed managed) throw Invalid();
        return ActiveContains(managed.First) || ActiveContains(managed.Second);

        bool ActiveContains(ComposerPreservedInputSlot slot) =>
            slot.State == ComposerPreservedInputSlotState.Active && Contains(slot.Snapshot!, slot.ContentSchemaVersion);
        bool Contains(string canonical, int contentVersion)
        {
            if (enteredInputOnly)
                return ValidateSnapshotText(canonical, originalRecord: false, token, allowAnyRevision: true,
                    compareEnteredInput: source).InputMatches;
            if (source.SchemaVersion != contentVersion) return false;
            var facts = ValidateSnapshotText(canonical, originalRecord: false, token, allowAnyRevision: true);
            // Main CAS revisions change after resume. Keep every actual raw
            // field, timestamp and real identity while comparing at the archived
            // copy's original CAS revision; no invented identity or normalization
            // of editor content is used to claim D has been preserved.
            return source.RecoveryId == facts.RecoveryId &&
                CaptureManagedSnapshotText(source, facts.Revision, token) == canonical;
        }
    }

    internal static string CaptureManagedSnapshotText(ComposerRecoverySnapshot source,
        long originalRevision, CancellationToken token)
    {
        RequireUnprepared(source, originalRecord: false, allowReference: true);
        if (originalRevision < 0) throw Invalid();
        var canonical = ComposerRecoveryAttachmentOutput.BindAlias(source, source with
        {
            SchemaVersion = CanonicalPayloadSchemaVersion(source),
            Revision = originalRevision,
            PreservedInput = null
        });
        return SnapshotText(canonical, token);
    }

    // General main-body digest retains its REAL logical version, prepared
    // content and timestamp. It never relabels content4 tracking as content5.
    internal static string ManagedGuardSnapshotSha256(ComposerRecoverySnapshot source,
        long originalRevision, CancellationToken token)
    {
        if (originalRevision < 0) throw Invalid();
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        try
        {
            var original = ComposerRecoveryAttachmentOutput.BindAlias(source, source with
            { Revision = originalRevision, PreservedInput = null });
            return SnapshotSha256(original, token, buffers);
        }
        catch (Exception body) { buffers?.RecordBodyFailure(body); throw; }
    }

    internal static string RecoverPendingManagedSnapshotText(ComposerManagedInputReference reference,
        CancellationToken token)
    {
        ComposerManagedInputReferenceContract.Validate(reference, token);
        if (reference.Transition is not { PendingTargetBase64: { } encoded } transition) throw Invalid();
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        byte[]? bytes = null;
        try
        {
            bytes = buffers is null ? Convert.FromBase64String(encoded) :
                buffers.Produce(() => Convert.FromBase64String(encoded));
            if (bytes.Length > ComposerPreservedInputContract.MaximumUnpreparedSnapshotUtf8Bytes) throw Limit();
            token.ThrowIfCancellationRequested();
            var text = Utf8.GetString(bytes);
            var facts = ValidateSnapshotText(text, originalRecord: false, token, allowAnyRevision: true,
                expectedSha256: transition.Intent == ComposerManagedInputIntent.ResumeCopy
                    ? transition.Slot!.SnapshotSha256 : null);
            if ((transition.PendingTargetContentSchemaVersion == ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) !=
                (facts.ContentSchemaVersion == ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion)) throw Invalid();
            return text; // Inert immutable canonical data; never an attachment loan or ACK.
        }
        catch (Exception body) { buffers?.RecordBodyFailure(body); throw; }
        finally { ClearTemporary(bytes, buffers); }
    }

    private static void ValidateManagedSnapshot(ComposerRecoverySnapshot snapshot,
        ComposerManagedInputReference reference, CancellationToken token)
    {
        ComposerManagedInputReferenceContract.Validate(reference, token);
        Identity(snapshot.RecoveryId);
        if (snapshot.Revision <= 0) throw Invalid();
        if (reference.Transition is not { } transition) return;
        if (snapshot.Revision != checked((transition.ExpectedMainRevision ?? 0) + 1) ||
            ManagedGuardSnapshotSha256(snapshot, transition.GuardSnapshotOriginalRevision, token) != transition.GuardSnapshotSha256)
            throw Invalid();
        // These three operations preserve an existing main verbatim. Resume
        // instead stages captured raw C while ExpectedMain names saved D; its
        // actual producer must separately prove D represented or keep a hold.
        if (transition.ExpectedMainRecoveryId is not null && transition.Intent != ComposerManagedInputIntent.ResumeCopy &&
            (snapshot.RecoveryId != transition.ExpectedMainRecoveryId || snapshot.IsRetired != transition.ExpectedMainRetired ||
             transition.GuardSnapshotOriginalRevision != transition.ExpectedMainRevision)) throw Invalid();
        if (transition.Intent == ComposerManagedInputIntent.ResumeCopy)
            RequireUnprepared(snapshot, originalRecord: true, allowReference: true);
        if (transition.PendingTargetBase64 is not null)
            _ = RecoverPendingManagedSnapshotText(reference, token);
    }

    private static void RequireManagedSnapshotDigest(ReadOnlySpan<byte> bytes, string expected)
    {
        if (!string.Equals(ManagedDigest(bytes), expected, StringComparison.Ordinal)) throw Invalid();
    }

    private static string ManagedDigest(ReadOnlySpan<byte> bytes) =>
        ComposerPreservedInputArchiveWire.ComputeSha256(bytes);

    private static void WritePreservedReference(Utf8JsonWriter writer,
        ComposerRecoveryPreservedState reference, CancellationToken token, ProfileDocumentBufferScope? buffers)
    {
        switch (reference)
        {
            case ComposerPreservedInputReference legacy:
                WriteLegacyPreservedReference(writer, legacy, token, buffers); break;
            case ComposerManagedInputReference managed:
                WriteManagedReference(writer, managed, token, buffers); break;
            default: throw Invalid();
        }
    }

    private static void WriteManagedReference(Utf8JsonWriter writer,
        ComposerManagedInputReference reference, CancellationToken token, ProfileDocumentBufferScope? buffers)
    {
        ComposerManagedInputReferenceContract.Validate(reference, token);
        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion", reference.SchemaVersion);
        writer.WriteString("archiveRecordIdentity", reference.ArchiveRecordIdentity);
        writer.WriteNumber("archiveRevision", reference.ArchiveRevision);
        writer.WriteString("archivePayloadSha256", reference.ArchivePayloadSha256);
        writer.WriteNumber("archiveFormat", (int)reference.ArchiveFormat);
        writer.WritePropertyName("transition");
        if (reference.Transition is not { } transition) writer.WriteNullValue();
        else
        {
            writer.WriteStartObject();
            writer.WriteString("operationIdentity", transition.OperationIdentity);
            writer.WriteNumber("intent", (int)transition.Intent);
            writer.WriteString("expectedMainRecoveryId", transition.ExpectedMainRecoveryId);
            if (transition.ExpectedMainRevision is { } revision) writer.WriteNumber("expectedMainRevision", revision);
            else writer.WriteNull("expectedMainRevision");
            writer.WriteBoolean("expectedMainRetired", transition.ExpectedMainRetired);
            writer.WriteNumber("guardSnapshotOriginalRevision", transition.GuardSnapshotOriginalRevision);
            writer.WriteString("guardSnapshotSha256", transition.GuardSnapshotSha256);
            writer.WriteString("targetArchivePayloadSha256", transition.TargetArchivePayloadSha256);
            writer.WriteNumber("targetArchiveRevision", transition.TargetArchiveRevision);
            writer.WritePropertyName("slot");
            if (transition.Slot is not { } slot) writer.WriteNullValue();
            else
            {
                writer.WriteStartObject();
                writer.WriteNumber("slot", slot.Slot);
                writer.WriteNumber("generation", slot.Generation);
                writer.WriteString("snapshotSha256", slot.SnapshotSha256);
                writer.WriteEndObject();
            }
            if (transition.PendingTargetContentSchemaVersion is { } contentVersion)
                writer.WriteNumber("pendingTargetContentSchemaVersion", contentVersion);
            else writer.WriteNull("pendingTargetContentSchemaVersion");
            WritePendingSnapshotBase64(writer, "pendingTargetBase64", transition.PendingTargetBase64, token, buffers);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    private static void WritePendingSnapshotBase64(Utf8JsonWriter writer, string property,
        string? encoded, CancellationToken token, ProfileDocumentBufferScope? buffers)
    {
        byte[]? pending = null;
        Exception? first = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (encoded is null) writer.WriteNull(property);
            else
            {
                pending = buffers is null ? Convert.FromBase64String(encoded) :
                    buffers.Produce(() => Convert.FromBase64String(encoded));
                writer.WriteBase64String(property, pending); // Same direct, bounded value encoding.
            }
        }
        catch (Exception body)
        {
            first = body;
            buffers?.RecordBodyFailure(body);
        }
        finally
        {
            try { ClearTemporary(pending, buffers); }
            catch (Exception error) { first ??= error; }
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
}
