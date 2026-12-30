using Tapal.Core.Contracts;

namespace Tapal.Platform;

public sealed partial class ProfileTransferValidatedEnvelope
{
    private ProfileTransferRestoreInputSession? restoreInputReader;
    internal ProfileTransferManifest BorrowActualRestoreManifest(ProfileTransferRestoreEnvelopeOwner exact)
    {
        lock (restoreTransferGate)
        {
            if (!ReferenceEquals(restoreOwner, exact) || !HasLiveRestoreStaging()) throw HeldRestoreTransfer();
            return Manifest;
        }
    }
    internal long BorrowActualRestoreEncryptedLength(ProfileTransferRestoreEnvelopeOwner exact)
    {
        lock (restoreTransferGate)
        {
            if (!ReferenceEquals(restoreOwner, exact) || !HasLiveRestoreStaging()) throw HeldRestoreTransfer();
            return ProfileTransferEnvelopeWire.ValidateHeader(header!).EncodedBytes;
        }
    }
    internal async Task BeginActualTypedReadAsync(ProfileTransferRestoreEnvelopeOwner owner,
        ProfileTransferRestoreInputSession exact)
    {
        // All original producers have settled BEFORE final claims are examined.
        await owner.JoinPriorEnvelopeProducersAsync().ConfigureAwait(false);
        owner.RequireExactTypedInput(exact); // owner->source lock order, never inverted
        await readGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        exact.NoteOriginalReadGateHeld();
        lock (restoreTransferGate)
        {
            if (!ReferenceEquals(restoreOwner, owner) || restoreInputReader is not null || !HasLiveRestoreStaging()) throw HeldRestoreTransfer();
            for (var i = 0; i < claimedItems.Length; i++)
                if (claimedItems[i]) throw new InvalidOperationException("Previously claimed plaintext payloads prevent exclusive typed validation.");
            restoreInputReader = exact;
        }
    }
    internal void ConfigureActualTypedOffsets(ProfileTransferRestoreEnvelopeOwner owner,
        ProfileTransferRestoreInputSession exact, long[] positions, int[] chunks)
    {
        owner.RequireExactTypedInput(exact); exact.RequireIndexStorage(positions, chunks);
        lock (restoreTransferGate)
        {
            if (!ReferenceEquals(restoreInputReader, exact) || !ReferenceEquals(restoreOwner, owner) || !HasLiveRestoreStaging()) throw HeldRestoreTransfer();
            var declared = ProfileTransferEnvelopeWire.ValidateHeader(header!);
            long position = ProfileTransferEnvelopeWire.HeaderBytes + ProfileTransferEnvelopeWire.TagBytes +
                declared.ManifestBytes + ProfileTransferEnvelopeWire.TagBytes;
            var ordinal = 0;
            for (var i = 0; i < Manifest.Items.Count; i++)
            {
                positions[i] = position; chunks[i] = ordinal;
                var length = Manifest.Items[i].PlaintextLength;
                var count = checked((int)((length + ProfileTransferEnvelopeLimits.PlaintextChunkBytes - 1) / ProfileTransferEnvelopeLimits.PlaintextChunkBytes));
                position = checked(position + length + (long)count * (ProfileTransferEnvelopeWire.RecordBytes + ProfileTransferEnvelopeWire.TagBytes));
                ordinal = checked(ordinal + count);
            }
            if (ordinal != declared.Chunks) throw HeldRestoreTransfer();
        }
    }
    internal Task<ProfileTransferValidatedPayload> ExtractActualTypedItemAsync(
        ProfileTransferRestoreEnvelopeOwner owner, ProfileTransferRestoreInputSession exact, int index)
    {
        owner.RequireExactTypedInput(exact);
        lock (restoreTransferGate)
        {
            if (!ReferenceEquals(restoreOwner, owner) || !ReferenceEquals(restoreInputReader, exact) ||
                !HasLiveRestoreStaging() || index < 0 || index >= claimedItems.Length || claimedItems[index]) throw HeldRestoreTransfer();
            claimedItems[index] = true;
        }
        // Reuse the actual E7 extraction grammar/crypto/hash implementation.
        // The additive exact child supplies retained partial-resource custody.
        return ProfileTransferEnvelopeCodec.ExtractItemCoreAsync(encryptedStage!, envelopeKey!, header!,
            manifestHash!, Manifest, index, CancellationToken.None, exact);
    }
    internal void RequireAllActualTypedClaims(ProfileTransferRestoreEnvelopeOwner owner,
        ProfileTransferRestoreInputSession exact)
    {
        owner.RequireExactTypedInput(exact);
        lock (restoreTransferGate)
        {
            if (!ReferenceEquals(restoreOwner, owner) || !ReferenceEquals(restoreInputReader, exact) ||
                !HasLiveRestoreStaging() || !exact.IsRetainedValidation) throw HeldRestoreTransfer();
            for (var i = 0; i < claimedItems.Length; i++)
                if (!claimedItems[i]) throw new InvalidOperationException("The retained mode requires every carrier's genuine original validation claim.");
        }
    }
    internal Task<ProfileTransferValidatedPayload> ExtractActualConsumptionItemAsync(
        ProfileTransferRestoreEnvelopeOwner owner, ProfileTransferRestoreInputSession exact, int index)
    {
        owner.RequireExactTypedInput(exact); exact.RequireActualConsumptionExtraction(index);
        lock (restoreTransferGate)
        {
            if (!ReferenceEquals(restoreOwner, owner) || !ReferenceEquals(restoreInputReader, exact) ||
                !HasLiveRestoreStaging() || index < 0 || index >= claimedItems.Length || !claimedItems[index]) throw HeldRestoreTransfer();
            // Original claims remain permanently true. This second phase's
            // separately admitted bitmap belongs only to the actual child.
            // The claim method must not invert owner->source lock order.
            exact.ClaimActualConsumptionItem(this, index);
        }
        return ProfileTransferEnvelopeCodec.ExtractItemCoreAsync(encryptedStage!, envelopeKey!, header!,
            manifestHash!, Manifest, index, CancellationToken.None, exact);
    }
    internal void ReleaseActualTypedRead(ProfileTransferRestoreEnvelopeOwner owner,
        ProfileTransferRestoreInputSession exact)
    {
        owner.RequireExactTypedInput(exact);
        lock (restoreTransferGate)
        {
            if (restoreInputReader is not null && !ReferenceEquals(restoreInputReader, exact)) throw HeldRestoreTransfer();
            restoreInputReader = null;
        }
        readGate.Release();
    }
}
