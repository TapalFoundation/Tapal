// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Tapal.App.Services;

namespace Tapal.Data.Store.Documents;

public sealed partial class EncryptedPrivateJsonStorage
{
    // One nonrecursive body in the ORIGINAL mutation queue; the original
    // FileStore admits it once with its observed path-owner sequence. The
    // product supplies and retains its lifecycle lease inside this body. Public
    // Load/Save/Clear are deliberately unavailable through the session.
    internal async Task<TResult> RunConditionalDocumentCoreAsync<TResult>(
        Func<ConditionalSession, CancellationToken, Task<TResult>> originalBody,
        CancellationToken admissionCancellation)
    {
        ArgumentNullException.ThrowIfNull(originalBody);
        TResult result = default!;
        await EnqueueProfileMutationCoreAsync(async token =>
        {
            var session = new ConditionalSession(this);
            try { result = await originalBody(session, token).ConfigureAwait(false); }
            finally { session.End(); }
        }, admissionCancellation).ConfigureAwait(false);
        return result;
    }

    internal sealed record AuthenticatedRead<T>(T? Value, byte[]? PrivateEncryptedWire) where T : class;

    internal sealed class ConditionalSession(EncryptedPrivateJsonStorage original)
    {
        private bool live = true;
        internal void End() => live = false;
        private void RequireLive()
        {
            if (!live) throw new InvalidOperationException("The original private-document body is closed.");
        }

        internal async Task<AuthenticatedRead<T>> ReadAuthenticatedAsync<T>(
            JsonTypeInfo<T> metadata, Func<T, bool> validator,
            Action<ReadOnlyMemory<byte>> validateEnvelope,
            Action<ReadOnlyMemory<byte>> validatePayload, int maximumWireBytes,
            CancellationToken token, Func<ReadOnlyMemory<byte>, T?>? readCanonicalPayload = null) where T : class
        {
            RequireLive();
            using var buffers = ProfileDocumentBufferScope.ReserveOptional() ??
                throw new InvalidOperationException("The configured conditional read has no original physical buffer owner.");
            byte[]? wire = null;
            try
            {
                try { wire = await original.ReadBoundedFileAsync(maximumWireBytes, token, buffers).ConfigureAwait(false); }
                catch (FileNotFoundException) { return new(null, null); }
                // A lost directory, inaccessible/empty file or unsupported bytes
                // is not absence. No legacy migration or key creation occurs.
                RequireLive(); validateEnvelope(wire);
                var envelope = JsonSerializer.Deserialize(wire, original.envelopeMetadata(metadata.Options));
                if (!IsSupportedEnvelope(envelope))
                    throw new InvalidDataException("The conditional document has no supported authenticated envelope.");
                var value = await original.DecryptAsync(envelope!, metadata, validator,
                    validatePayload, token, classifyUnavailableKeyRead: true,
                    readCanonicalPayload: readCanonicalPayload).ConfigureAwait(false);
                RequireLive();
                // Encrypted comparison evidence is a private immutable copy,
                // not a borrowed plaintext/key/physical buffer. It is never
                // exposed to the editor or serialized as a live capability.
                return new(value, wire.ToArray());
            }
            catch (Exception error) { buffers.RecordBodyFailure(error); throw; }
            finally { if (wire is not null) buffers.Clear(wire); }
        }

        internal async Task<byte[]> PublishWithExistingKeyAsync<T>(T immutableValue,
            JsonTypeInfo<T> metadata, int maximumWireBytes, Action publicationReturned,
            CancellationToken token) where T : class
        {
            RequireLive(); ArgumentNullException.ThrowIfNull(publicationReturned);
            using var buffers = ProfileDocumentBufferScope.ReserveOptional() ??
                throw new InvalidOperationException("The configured conditional write has no original physical buffer owner.");
            byte[]? encrypted = null;
            try
            {
                encrypted = await original.EncryptProfileDocumentCoreAsync(immutableValue, metadata,
                    token, buffers, createIfMissing: false).ConfigureAwait(false);
                if (maximumWireBytes <= 0 || encrypted.Length > maximumWireBytes)
                    throw new InvalidDataException("The conditional document exceeds its supported encrypted size.");
                RequireLive();
                await OwnerOnlyFileWriter.WriteAllBytesAtomicAsync(original.path, encrypted, token).ConfigureAwait(false);
                // The genuine original atomic writer returned, before a later
                // readback/allocation/buffer retirement can fail. This private
                // bookkeeping callback never invokes a UI/domain observer.
                publicationReturned();
                return encrypted.ToArray();
            }
            catch (Exception error) { buffers.RecordBodyFailure(error); throw; }
            finally { if (encrypted is not null) buffers.Clear(encrypted); }
        }
    }
}
