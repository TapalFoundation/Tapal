using System.Security.Cryptography;
using Tapal.Core.Domain;
using Tapal.Core.Security;

namespace Tapal.App.Services;

// A Files-only safety owner. A page-metadata miss never licenses use of bytes:
// each content action must still inspect its verified read before an effect.
// An inspected content effect obtains one exact logical-start receipt under
// the ledger gate. Missing-content provider recovery has a different account
// lifetime requirement and is not licensed by this receipt.
internal sealed class FilesUnsafeContentBlockLedger
{
    internal const int MaximumBlockedContentKeys = 4096;

    internal enum Decision
    {
        NoKnownBlock,
        VerifiedAllowed,
        Blocked,
        HeldInvalidIdentity,
        HeldSaturated,
        HeldClosed
    }

    internal readonly record struct Observation(
        Decision State,
        AttachmentContentSafetyDecision? SafetyDecision = null,
        string? CurrentInspectionDetail = null,
        object? ReadWitness = null);
    internal readonly record struct InspectedEffectStartReceipt(
        Decision State, string? ContentSha256, long ByteLength, long AdmissionRevision)
    {
        internal bool IsAdmitted => State == Decision.VerifiedAllowed &&
            ContentSha256 is not null && AdmissionRevision > 0;
    }

    internal readonly record struct RecoveryStartReceipt(
        Decision State,
        string? ContentSha256,
        long ByteLength,
        long AdmissionRevision,
        string? CurrentInspectionDetail = null)
    {
        internal bool IsAdmitted => State == Decision.NoKnownBlock &&
            ContentSha256 is not null && AdmissionRevision > 0;
    }

    private readonly record struct ContentKey(string Sha256, long ByteLength);
    // Only this ledger can mint the opaque proof that a particular owned read
    // passed the full content inspector. Callers may carry but cannot forge it.
    private sealed record AllowedReadTicket(
        FilesUnsafeContentBlockLedger Owner, ContentKey Key, long InspectionRevision);

    private readonly object gate = new();
    private readonly Dictionary<ContentKey, AttachmentContentSafetyDecision> blocked = new();
    private bool saturated;
    private bool closed;
    private long effectAdmissionRevision;
    private long inspectionRevision;

    // This is an immediate capability read for a Files row or retained command.
    // NoKnownBlock means only that no prior unsafe inspection is recorded.
    // It cannot authorize export, open, draft reuse or recovery/sync start.
    internal Observation Observe(AttachmentMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (!TryKey(metadata, out var key, out _))
            return new(Decision.HeldInvalidIdentity);
        lock (gate) return ObserveLocked(key);
    }

    // The caller owns and clears bytes. This method admits the block only for
    // bytes matching the captured hash and size; it never retains plaintext.
    // A blocked decision is committed before returning to callback-capable UI.
    internal Observation InspectVerifiedBytes(AttachmentMetadata metadata, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(bytes);
        if (!TryKey(metadata, out var key, out var expectedHash) ||
            bytes.LongLength != key.ByteLength ||
            !CryptographicOperations.FixedTimeEquals(expectedHash, SHA256.HashData(bytes)))
            return new(Decision.HeldInvalidIdentity);

        lock (gate)
        {
            var prior = ObserveLocked(key);
            if (prior.State != Decision.NoKnownBlock) return prior;
        }

        var inspection = AttachmentContentSafetyInspector.Inspect(bytes);
        lock (gate)
        {
            var prior = ObserveLocked(key);
            if (prior.State != Decision.NoKnownBlock) return prior;
            if (inspection.IsAllowed)
                return new(Decision.VerifiedAllowed, ReadWitness:
                    new AllowedReadTicket(this, key,
                        checked(++inspectionRevision)));

            // Never evict a known block. A full ledger holds every later Files
            // content action for the rest of this view-model's lifetime.
            if (blocked.Count == MaximumBlockedContentKeys)
            {
                saturated = true;
                return new(Decision.HeldSaturated);
            }

            blocked.Add(key, inspection.Decision);
            return new(Decision.Blocked, inspection.Decision, inspection.Detail);
        }
    }

    // The caller retains the exact byte array and read inspection. Recheck
    // its content identity before taking the gate, then atomically reject a
    // newly saturated, blocked or closed ledger at logical effect admission.
    // A later block does not rewrite an already admitted effect as absent.
    internal InspectedEffectStartReceipt TryAdmitInspectedEffect(
        AttachmentMetadata metadata, byte[] bytes, Observation inspection)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(bytes);
        if (inspection.State != Decision.VerifiedAllowed ||
            inspection.ReadWitness is not AllowedReadTicket witness ||
            !ReferenceEquals(witness.Owner, this) || witness.InspectionRevision <= 0 ||
            !TryKey(metadata, out var key, out var expectedHash) ||
            witness.Key != key ||
            bytes.LongLength != key.ByteLength ||
            !CryptographicOperations.FixedTimeEquals(expectedHash, SHA256.HashData(bytes)))
            return new(Decision.HeldInvalidIdentity, null, 0, 0);
        lock (gate)
        {
            var current = ObserveLocked(key);
            if (current.State != Decision.NoKnownBlock)
                return new(current.State, null, 0, 0);
            var revision = checked(++effectAdmissionRevision);
            return new(Decision.VerifiedAllowed, key.Sha256, key.ByteLength, revision);
        }
    }

    // Recovery/sync has missing local bytes, so it cannot supply an allowed
    // byte read witness; however it still MUST serialize under this same ledger
    // gate at logical effect start so a concurrent Preview/Save/Open blocking
    // the exact key prevents starting full-account recovery.
    internal RecoveryStartReceipt TryAdmitRecoveryStart(AttachmentMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (!TryKey(metadata, out var key, out _))
            return new(Decision.HeldInvalidIdentity, null, 0, 0);
        lock (gate)
        {
            var current = ObserveLocked(key);
            if (current.State != Decision.NoKnownBlock)
            {
                var detail = current.State == Decision.Blocked && current.SafetyDecision is { } decision
                    ? $"Blocked by attachment content safety ({decision})."
                    : null;
                return new(current.State, null, 0, 0, detail);
            }
            var revision = checked(++effectAdmissionRevision);
            return new(Decision.NoKnownBlock, key.Sha256, key.ByteLength, revision);
        }
    }

    // Closing is sticky even if old row commands retain this object. Clearing
    // the bounded map releases metadata without granting new capability.
    internal void Close()
    {
        lock (gate)
        {
            closed = true;
            blocked.Clear();
        }
    }

    private Observation ObserveLocked(ContentKey key)
    {
        if (closed) return new(Decision.HeldClosed);
        if (saturated) return new(Decision.HeldSaturated);
        return blocked.TryGetValue(key, out var safetyDecision)
            ? new(Decision.Blocked, safetyDecision, $"Blocked by attachment content safety ({safetyDecision}).")
            : new(Decision.NoKnownBlock);
    }

    private static bool TryKey(AttachmentMetadata metadata, out ContentKey key, out byte[] hash)
    {
        key = default;
        hash = [];
        if (metadata.SizeBytes < 0 || metadata.SizeBytes > Array.MaxLength ||
            metadata.ContentHash is not { Length: 64 }) return false;
        try { hash = Convert.FromHexString(metadata.ContentHash); }
        catch (FormatException) { return false; }
        if (hash.Length != 32) return false;
        key = new(Convert.ToHexStringLower(hash), metadata.SizeBytes);
        return true;
    }
}
