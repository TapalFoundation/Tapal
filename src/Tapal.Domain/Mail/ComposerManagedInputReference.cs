// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Core.Domain;

// Both sealed reference formats will share this product data boundary. The
// original ref1 record/bytes remain unchanged except its declared base type.
// This marker grants no archive, main CAS or editor replacement authority.
public abstract record ComposerRecoveryPreservedState
{
    private protected ComposerRecoveryPreservedState() { }
}

public static class ComposerRecoveryPreservedStateContract
{
    public static void Validate(ComposerRecoveryPreservedState state, CancellationToken token = default)
    {
        switch (state)
        {
            case ComposerPreservedInputReference legacy:
                ComposerPreservedInputContract.ValidateReference(legacy, token); break;
            case ComposerManagedInputReference managed:
                ComposerManagedInputReferenceContract.Validate(managed, token); break;
            default: throw ComposerPreservedInputContract.Invalid();
        }
    }
}

public enum ComposerPreservedArchiveFormat { LegacyPair = 1, ManagedSlots = 2 }
public enum ComposerManagedInputIntent { UpgradeLegacy = 1, RetireCopy = 2, KeepCurrent = 3, ResumeCopy = 4 }

public sealed record ComposerManagedInputReference(
    int SchemaVersion,
    string ArchiveRecordIdentity,
    long ArchiveRevision,
    string ArchivePayloadSha256,
    ComposerPreservedArchiveFormat ArchiveFormat,
    ComposerManagedInputTransition? Transition) : ComposerRecoveryPreservedState;

// The expected archive remains independently current until a genuine original
// CAS returns. The target digest describes the chosen transition, never its ACK.
// Resume stages the D/C input still needing durable custody plus full target
// A before that slot can become the guard. The other D/C input must already be
// the same entered data or a genuine archive copy. KeepCurrent retains existing
// main D plus full raw C inline before
// adding C to an explicitly available retired slot. Neither loses a distinct D.
public sealed record ComposerManagedInputTransition(
    string OperationIdentity,
    ComposerManagedInputIntent Intent,
    string? ExpectedMainRecoveryId,
    long? ExpectedMainRevision,
    bool ExpectedMainRetired,
    long GuardSnapshotOriginalRevision,
    string GuardSnapshotSha256,
    string TargetArchivePayloadSha256,
    long TargetArchiveRevision,
    ComposerPreservedInputSlotToken? Slot,
    int? PendingTargetContentSchemaVersion,
    string? PendingTargetBase64);

public static class ComposerManagedInputReferenceContract
{
    public const int SchemaVersion = 2;

    public static void Validate(ComposerManagedInputReference reference, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        token.ThrowIfCancellationRequested();
        if (reference.SchemaVersion != SchemaVersion ||
            !ComposerPreservedInputContract.IsLowerHex(reference.ArchiveRecordIdentity, 32) ||
            reference.ArchiveRevision <= 0 || !Digest(reference.ArchivePayloadSha256) ||
            reference.ArchiveFormat is not (ComposerPreservedArchiveFormat.LegacyPair or ComposerPreservedArchiveFormat.ManagedSlots))
            throw Invalid();
        if (reference.Transition is not { } transition)
        {
            if (reference.ArchiveFormat != ComposerPreservedArchiveFormat.ManagedSlots) throw Invalid();
            return;
        }
        if (!ComposerPreservedInputContract.IsLowerHex(transition.OperationIdentity, 32) ||
            !Digest(transition.GuardSnapshotSha256) || !Digest(transition.TargetArchivePayloadSha256) ||
            transition.TargetArchiveRevision <= 0 ||
            transition.GuardSnapshotOriginalRevision < 0 || reference.ArchiveRevision == long.MaxValue ||
            (transition.ExpectedMainRecoveryId is null
                ? transition.ExpectedMainRevision is not null || transition.ExpectedMainRetired
                : !ComposerPreservedInputContract.IsRecoveryIdentity(transition.ExpectedMainRecoveryId) ||
                  transition.ExpectedMainRevision is null or <= 0 || transition.ExpectedMainRevision.Value > long.MaxValue - 2)) throw Invalid();
        if (transition.Intent == ComposerManagedInputIntent.UpgradeLegacy)
        {
            if (reference.ArchiveFormat != ComposerPreservedArchiveFormat.LegacyPair || transition.Slot is not null ||
                transition.PendingTargetBase64 is not null || transition.PendingTargetContentSchemaVersion is not null)
                throw Invalid();
            return;
        }
        if (reference.ArchiveFormat != ComposerPreservedArchiveFormat.ManagedSlots ||
            transition.Slot is not { } slot || slot.Slot is not (0 or 1) || slot.Generation <= 0 ||
            !Digest(slot.SnapshotSha256)) throw Invalid();
        if (transition.Intent == ComposerManagedInputIntent.RetireCopy)
        {
            if (transition.PendingTargetBase64 is not null || transition.PendingTargetContentSchemaVersion is not null)
                throw Invalid();
            return;
        }
        if (transition.Intent is not (ComposerManagedInputIntent.KeepCurrent or ComposerManagedInputIntent.ResumeCopy) ||
            slot.Generation == long.MaxValue ||
            transition.PendingTargetContentSchemaVersion is not { } pendingVersion ||
            !ComposerPreservedInputContract.IsSupportedPayloadSchemaVersion(pendingVersion) ||
            !ComposerPreservedInputContract.IsCanonicalBase64(transition.PendingTargetBase64,
                ComposerPreservedInputContract.MaximumPendingCurrentBase64Characters, token)) throw Invalid();
    }

    private static bool Digest(string? value) => ComposerPreservedInputContract.IsLowerHex(value, 64);
    private static InvalidDataException Invalid() => ComposerPreservedInputContract.Invalid();
}
