using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

public sealed partial class RuleContinuityMarkerFileSession
{
    private sealed class SourceDecodedOwner
    {
        internal RuleContinuityWholeMarker? Actual;
    }
    // Exact private producer output, allocated before the actual file producer.
    // This is not a marker acknowledgement and never replaces latest/sharedLatest.
    internal sealed class SourceInspectionRead
    {
        internal RuleOriginalSourceDomainReadState FileState;
        internal RuleOriginalSourceDomainReadState AuthenticationState;
        internal byte[]? Envelope;
        internal byte[]? Canonical;
        internal string? Sha256;
        internal string? KeyBinding;
        internal Exception? FirstFailure;
        internal RuleOriginalSourceInspectionFault FirstFault;
        internal bool PhysicalRetirementFailed;
        internal void Record(Exception error, RuleOriginalSourceInspectionFault fault)
        { if (FirstFailure is null) { FirstFailure = error; FirstFault = fault; } }
    }

    /// <summary>
    /// Actual existing-file read under the same retained native owner. No
    /// anchor is required for authentication: an independent anchor read can
    /// poison its receipts after these completed facts have been retained.
    /// Missing key retains only the actual bounded encrypted file observation.
    /// Ordinary ReadExisting/Execute admission and ACK behavior are unchanged.
    /// </summary>
    internal Task InspectSourceExistingAsync(RuleContinuityNativeItemReceipt? exactKey,
        Func<bool> sourceOwned, SourceInspectionRead retained) => Admit(async () =>
    {
            byte[]? key = null;
            var decodedState = new SourceDecodedOwner();
            var keyOwner = ActualMarkerOperation().SourceHelpers.Reserve();
            var decodedOwner = ActualMarkerOperation().SourceHelpers.Reserve();
            // Allocate and retain cleanup callbacks before the actual copies exist.
            // A later allocation fault cannot strand an unowned native-key buffer.
            keyOwner.AdoptCleanup(() => MarkerResourceContext.ZeroMemory(key));
            decodedOwner.AdoptCleanup(() =>
        {
                if (decodedState.Actual is not { } decoded) return;
                RuleContinuityWholeMarkerCodec.RetireDecodedArchiveAuxiliaryBuffers(decoded);
                if (!ReferenceEquals(retained.Canonical, decoded.Bytes))
                MarkerResourceContext.ZeroMemory(decoded.Bytes);
        });
            try
        {
                await ActualMarkerOperation().WaitGateAsync().ConfigureAwait(false);
                RequireSource();
                await ReadSourceEnvelopeAsync(retained, sourceOwned).ConfigureAwait(false);
                if (retained.FileState != RuleOriginalSourceDomainReadState.Observed) return false;
                RequireSource();
                if (exactKey is null)
            {
                    retained.AuthenticationState = RuleOriginalSourceDomainReadState.Unavailable;
                    return false;
            }
                key = CopyKey(exactKey);
                RequireSource();
                _ = AuthenticateSourceEnvelope(retained, key, decodedState);
                RequireSource();
        }
            catch (Exception error)
        {
                ActualMarkerOperation().RecordBody(error);
                retained.Record(error, retained.FileState == RuleOriginalSourceDomainReadState.Observed ?
                RuleOriginalSourceInspectionFault.MarkerAuthenticationFailed : RuleOriginalSourceInspectionFault.MarkerFileReadFailed);
                if (retained.FileState != RuleOriginalSourceDomainReadState.Observed)
                retained.FileState = RuleOriginalSourceDomainReadState.Unavailable;
                if (retained.AuthenticationState != RuleOriginalSourceDomainReadState.Observed)
                retained.AuthenticationState = RuleOriginalSourceDomainReadState.Unavailable;
        }
            finally
        {
                // Exact key/decoded owners were reserved before these producers.
                // Canonical buffers transferred to facts remain owned by facts.
                Cleanup(keyOwner.DisposeSynchronous);
                Cleanup(decodedOwner.DisposeSynchronous);
                // The genuine runner owns shared gate release after resource retirement.
                if (ActualMarkerOperation().Resources.FirstRetirementFailure is { } physical)
            { retained.PhysicalRetirementFailed = true; retained.Record(physical, RuleOriginalSourceInspectionFault.PhysicalRetirementFailed); }
        }
            return retained.AuthenticationState == RuleOriginalSourceDomainReadState.Observed;

            void RequireSource()
        {
                RequireCurrent();
                if (!sourceOwned()) throw new InvalidOperationException("Rules source read ownership is held.");
                RequireCurrent();
        }
            void Cleanup(Action action)
        { try { action(); } catch (Exception error) { ActualMarkerOperation().SourceHelpers.RecordRetirementFailure(error); retained.PhysicalRetirementFailed = true; retained.Record(error, RuleOriginalSourceInspectionFault.PhysicalRetirementFailed); } }
    }, CancellationToken.None, retained);

    private RuleContinuityWholeMarker? AuthenticateSourceEnvelope(SourceInspectionRead retained, byte[] key,
        SourceDecodedOwner actualDecodedOwner)
    {
        byte[]? plaintext = null, identity = null, aad = null;
        AesGcm? cipher = null;
        RuleContinuityWholeMarker? decoded = null;
        var cipherOwner = ActualMarkerOperation().Resources.Reserve(actual => { (actual as IDisposable)?.Dispose(); return ValueTask.CompletedTask; }, requireActualFactoryReturn: true);
        var plaintextOwner = ActualMarkerOperation().SourceHelpers.Reserve();
        var identityOwner = ActualMarkerOperation().SourceHelpers.Reserve();
        var aadOwner = ActualMarkerOperation().SourceHelpers.Reserve();
        plaintextOwner.AdoptCleanup(() => { if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext); });
        identityOwner.AdoptCleanup(() => { if (identity is not null) CryptographicOperations.ZeroMemory(identity); });
        aadOwner.AdoptCleanup(() => { if (aad is not null) CryptographicOperations.ZeroMemory(aad); });
        try
        {
            var envelope = retained.Envelope ?? throw RuleContinuityWholeMarkerCodec.Invalid();
            if (key.Length != 32 || envelope.Length <= RuleContinuityWholeMarkerEnvelope.OverheadBytes ||
                envelope.Length > RuleContinuityWholeMarkerEnvelope.MaximumBytes ||
                !envelope.AsSpan(0, 8).SequenceEqual("TRME0001"u8)) throw RuleContinuityWholeMarkerCodec.Invalid();
            var length = BinaryPrimitives.ReadInt32LittleEndian(envelope.AsSpan(20, 4));
            if (length is < 1 or > RuleContinuityWholeMarkerCodec.MaximumPlaintextBytes ||
                envelope.Length != length + RuleContinuityWholeMarkerEnvelope.OverheadBytes) throw RuleContinuityWholeMarkerCodec.Invalid();
            // Exact established envelope-v1 purpose/identity/header AAD. This
            // observer does not introduce another envelope version or key path.
            var binding = native.Binding;
            identity = Encoding.ASCII.GetBytes("com.tapal.rules.whole-marker.v1|" +
                binding.InstallationId + "|" + binding.ProfileFingerprint + "|" + binding.DatabaseEpoch);
            aad = new byte[checked(identity.Length + 24)];
            identity.CopyTo(aad, 0); envelope.AsSpan(0, 24).CopyTo(aad.AsSpan(identity.Length));
            plaintext = new byte[length];
            cipher = cipherOwner.Produce(() => new AesGcm(key, 16));
            cipher.Decrypt(envelope.AsSpan(8, 12), envelope.AsSpan(24, length), envelope.AsSpan(24 + length, 16), plaintext, aad);
            decoded = RuleContinuityWholeMarkerCodec.Decode(plaintext);
            actualDecodedOwner.Actual = decoded; // immediate custody before binding/retirement callbacks
            if (decoded.Header.Binding != binding || decoded.Header.MarkerKeyBindingSha256 != RuleContinuityWholeMarkerEnvelope.KeyBinding(key))
            throw RuleContinuityWholeMarkerCodec.Invalid();
            // Retain the actual fully authenticated canonical history BEFORE
            // crypto retirement. A later disposal fault keeps these known data
            // facts and holds cleanup; it never acknowledges continuity.
            retained.Canonical = decoded.Bytes;
            ActualMarkerOperation().Resources.TransferReturnedBuffer(retained.Canonical);
            retained.Sha256 = decoded.Sha256;
            retained.KeyBinding = decoded.Header.MarkerKeyBindingSha256;
            retained.AuthenticationState = RuleOriginalSourceDomainReadState.Observed;
        }
        catch (Exception error)
        {
            ActualMarkerOperation().RecordBody(error);
            retained.Record(error, RuleOriginalSourceInspectionFault.MarkerAuthenticationFailed);
            if (retained.AuthenticationState != RuleOriginalSourceDomainReadState.Observed)
            retained.AuthenticationState = RuleOriginalSourceDomainReadState.Unavailable;
        }
        finally
        {
            Cleanup(cipherOwner.DisposeSynchronous);
            Cleanup(plaintextOwner.DisposeSynchronous);
            Cleanup(identityOwner.DisposeSynchronous);
            Cleanup(aadOwner.DisposeSynchronous);
        }
        return decoded;
        void Cleanup(Action action)
        {
            try { action(); }
            catch (Exception error) { ActualMarkerOperation().SourceHelpers.RecordRetirementFailure(error); retained.PhysicalRetirementFailed = true; retained.Record(error, RuleOriginalSourceInspectionFault.PhysicalRetirementFailed); }
        }
    }

    private async Task ReadSourceEnvelopeAsync(SourceInspectionRead retained, Func<bool> sourceOwned)
    {
        FileStream? descriptor = null;
        byte[]? bytes = null;
        byte[]? trailing = null;
        var descriptorOwner = ActualMarkerOperation().Resources.Reserve(actual => actual is IAsyncDisposable resource ? resource.DisposeAsync() : ValueTask.CompletedTask, requireActualFactoryReturn: true);
        var bytesOwner = ActualMarkerOperation().SourceHelpers.Reserve();
        var trailingOwner = ActualMarkerOperation().SourceHelpers.Reserve();
        bytesOwner.AdoptCleanup(() => { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); });
        trailingOwner.AdoptCleanup(() => { if (trailing is not null) CryptographicOperations.ZeroMemory(trailing); });
        try
        {
            RequireCurrent();
            if (!sourceOwned()) throw new InvalidOperationException("Rules source read ownership is held.");
            RequirePrivateFile(path);
            descriptor = descriptorOwner.Produce(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 16384, FileOptions.Asynchronous));
            if (descriptor.Length <= RuleContinuityWholeMarkerEnvelope.OverheadBytes ||
                descriptor.Length > RuleContinuityWholeMarkerEnvelope.MaximumBytes) throw RuleContinuityWholeMarkerCodec.Invalid();
            bytes = new byte[checked((int)descriptor.Length)];
            trailing = new byte[1];
            await descriptor.ReadExactlyAsync(bytes, CancellationToken.None).ConfigureAwait(false);
            if (await descriptor.ReadAsync(trailing, CancellationToken.None).ConfigureAwait(false) != 0) throw RuleContinuityWholeMarkerCodec.Invalid();
            RequireCurrent(); RequirePrivateFile(path);
            if (!sourceOwned()) throw new InvalidOperationException("Rules source read ownership is held.");
            // First retain the completed exact bytes, before descriptor disposal
            // can fail. A cleanup fault holds inspection but cannot erase this
            // actual file observation or replace its earlier producer failure.
            retained.Envelope = bytes; bytes = null;
            retained.FileState = RuleOriginalSourceDomainReadState.Observed;
        }
        catch (Exception error)
        {
            ActualMarkerOperation().RecordBody(error);
            retained.Record(error, RuleOriginalSourceInspectionFault.MarkerFileReadFailed);
            if (retained.FileState != RuleOriginalSourceDomainReadState.Observed)
            retained.FileState = RuleOriginalSourceDomainReadState.Unavailable;
        }
        finally
        {
            try { await descriptorOwner.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { ActualMarkerOperation().SourceHelpers.RecordRetirementFailure(error); retained.PhysicalRetirementFailed = true; retained.Record(error, RuleOriginalSourceInspectionFault.PhysicalRetirementFailed); }
            Cleanup(bytesOwner.DisposeSynchronous);
            Cleanup(trailingOwner.DisposeSynchronous);
        }
        void Cleanup(Action actualRetirement)
        {
            try { actualRetirement(); }
            catch (Exception error) { ActualMarkerOperation().SourceHelpers.RecordRetirementFailure(error); retained.PhysicalRetirementFailed = true; retained.Record(error, RuleOriginalSourceInspectionFault.PhysicalRetirementFailed); }
        }
    }
}
