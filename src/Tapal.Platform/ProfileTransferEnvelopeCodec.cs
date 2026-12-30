using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>
/// Purpose-specific portable envelope producer. All passed file owners transfer on successful
/// Start operation construction; even later argument/producer failure retires them. The user key is borrowed and copied. Cancellation is checked between joined physical calls.
/// This codec has no source SQL snapshot, target import, native authority or restore activation route.
/// </summary>
public static class ProfileTransferEnvelopeCodec
{
    // This route is issued only by the registered concrete output set. Its
    // actual operation is stored before the private Start promise permits IO.
    internal static ProfileTransferOperation<ProfileTransferAcknowledgement> StartStagedWrite(
        ProfileExportOutputRegistry.EnvelopeEntry entry, CancellationToken token)
    {
        entry.RequireRegistered();
        return new(() => RunStagedWriteAsync(entry, token), static _ => ValueTask.CompletedTask, entry);
    }
    private static async Task<ProfileTransferAcknowledgement> RunStagedWriteAsync(
        ProfileExportOutputRegistry.EnvelopeEntry entry, CancellationToken token)
    {
        await entry.Start.Task.ConfigureAwait(false);
        return await entry.RunAsync(() => WriteAsync(entry.Manifest, entry.Sources ?? throw new InvalidOperationException(),
            entry.Output, entry.Key, token, entry)).ConfigureAwait(false);
    }
    public static ProfileTransferOperation<ProfileTransferAcknowledgement> StartWrite(ProfileTransferManifest manifest,
        ProfileTransferSourceSet ownedSources, ProfileTransferOwnedFile ownedOutput,
        ProfileTransferKey borrowedUserKey, CancellationToken cancellationToken) =>
        new(() => WriteAsync(manifest, ownedSources, ownedOutput, borrowedUserKey, cancellationToken),
            static _ => ValueTask.CompletedTask);

    public static ProfileTransferOperation<ProfileTransferValidatedEnvelope> StartReadAndValidate(ProfileTransferOwnedFile ownedInput,
        ProfileTransferKey borrowedUserKey, CancellationToken cancellationToken) =>
        new(() => ReadAndValidateAsync(ownedInput, borrowedUserKey, cancellationToken),
            static unclaimed => unclaimed.DisposeAsync());

    private static async Task<ProfileTransferAcknowledgement> WriteAsync(ProfileTransferManifest manifest,
        ProfileTransferSourceSet ownedSources, ProfileTransferOwnedFile ownedOutput,
        ProfileTransferKey borrowedUserKey, CancellationToken cancellationToken,
        ProfileExportOutputRegistry.EnvelopeEntry? selected = null)
    {
        FileStream? output = null; FileStream?[]? sources = null;
        byte[]? userKey = null, key = null, header = null, manifestBytes = null, manifestHash = null;
        byte[]? encryptedManifest = null, transcriptHash = null, final = null;
        AesGcm? aes = null; IncrementalHash? transcript = null; IncrementalHash? itemHash = null;
        Buffers? buffers = null;
        Exception? first = null; ProfileTransferAcknowledgement? known = null;
        try
        {
            buffers = new Buffers();
            ArgumentNullException.ThrowIfNull(ownedSources);
            ArgumentNullException.ThrowIfNull(ownedOutput);
            ArgumentNullException.ThrowIfNull(borrowedUserKey);
            ProfileTransferManifestCodec.Validate(manifest);
            if (ownedSources.Count != manifest.Items.Count)
                throw new InvalidDataException("Every manifest item requires its complete original source.");
            // Descriptor arrays and complete manifest capacity are allocated before any output write.
            sources = new FileStream?[ownedSources.Count];
            var unique = new HashSet<ProfileTransferOwnedFile>();
            var uniqueDescriptors = new HashSet<FileStream>();
            for (var i = 0; i < sources.Length; i++)
            {
                var source = ownedSources[i];
                if (source is null || source.Item != manifest.Items[i] || source.File is null ||
                    !unique.Add(source.File) || ReferenceEquals(source.File, ownedOutput))
                    throw new InvalidDataException("Transfer sources are missing, duplicated or reordered.");
                sources[i] = selected is null ? source.File.Detach() : source.File.DetachSelected(selected);
                if (!uniqueDescriptors.Add(sources[i]!))
                {
                    sources[i] = null; // the earlier slot owns this physical descriptor's single retirement
                    throw new InvalidDataException("A physical transfer source descriptor is duplicated.");
                }
                if (!sources[i]!.CanRead || sources[i]!.Position != 0 || sources[i]!.Length != source.Item.PlaintextLength)
                    throw new InvalidDataException("A complete transfer source descriptor has changed.");
            }
            output = selected is null ? ownedOutput.Detach() : ownedOutput.DetachSelected(selected);
            if (uniqueDescriptors.Contains(output))
            {
                output = null; // the source slot owns this physical descriptor
                throw new InvalidDataException("A physical source descriptor cannot be the envelope output.");
            }
            if (!output.CanWrite || output.Position != 0 || output.Length != 0)
                throw new InvalidDataException("The owned envelope destination must be empty and unpublished.");
            cancellationToken.ThrowIfCancellationRequested();
            userKey = borrowedUserKey.CopyOwnedBytes();
            manifestBytes = selected is null ? ProfileTransferManifestCodec.Encode(manifest) : selected.Resources.EncodeManifest(manifest);
            manifestHash = SHA256.HashData(manifestBytes);
            header = selected is null ? ProfileTransferEnvelopeWire.Header(manifest, manifestBytes.Length) :
                selected.Resources.CreateHeader(manifest, manifestBytes.Length);
            var declared = ProfileTransferEnvelopeWire.ValidateHeader(header);
            key = selected is null ? ProfileTransferEnvelopeWire.DeriveOwnedEnvelopeKey(userKey, header) :
                selected.Resources.DeriveKey(userKey, header);
            aes = new AesGcm(key, ProfileTransferEnvelopeWire.TagBytes);
            transcript = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Encrypt(aes, header, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty,
                0, 0, ReadOnlySpan<byte>.Empty, Span<byte>.Empty, buffers.Tag, selected);
            await WriteTrackedAsync(output, transcript, header);
            await WriteTrackedAsync(output, transcript, buffers.Tag);
            encryptedManifest = new byte[manifestBytes.Length];
            Encrypt(aes, header, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty,
                1, 0, manifestBytes, encryptedManifest, buffers.Tag, selected);
            await WriteTrackedAsync(output, transcript, encryptedManifest);
            await WriteTrackedAsync(output, transcript, buffers.Tag);
            if (selected is null) CryptographicOperations.ZeroMemory(encryptedManifest);
            else selected.Resources.RetireEncryptedManifest(encryptedManifest);
            var ordinal = 0;
            for (var i = 0; i < sources.Length; i++)
            {
                var item = manifest.Items[i]; long offset = 0;
                itemHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                while (offset < item.PlaintextLength)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var length = (int)Math.Min(buffers.Clear.Length, item.PlaintextLength - offset);
                    await ProfileTransferEnvelopeWire.ReadExactlyAsync(sources[i]!, buffers.Clear.AsMemory(0, length));
                    itemHash.AppendData(buffers.Clear, 0, length);
                    var record = ProfileTransferEnvelopeWire.Record(ordinal, i, offset, length, offset + length == item.PlaintextLength);
                    selected?.Resources.HoldRecord(record);
                    Exception? recordFailure = null;
                    try
                    {
                        Encrypt(aes, header, manifestHash, record, 2, ordinal,
                            buffers.Clear.AsSpan(0, length), buffers.Cipher.AsSpan(0, length), buffers.Tag, selected);
                        await WriteTrackedAsync(output, transcript, record);
                        await WriteTrackedAsync(output, transcript, buffers.Cipher.AsMemory(0, length));
                        await WriteTrackedAsync(output, transcript, buffers.Tag);
                    }
                    catch (Exception error) when (selected is not null)
                    { recordFailure = error; selected.RecordBody(error); throw; }
                    finally
                    {
                        if (selected is null) { CryptographicOperations.ZeroMemory(record); buffers.ZeroChunks(); }
                        else if (recordFailure is null) selected.Resources.RetireRecord(record, buffers);
                        // A failed physical write keeps its actual chunk/record
                        // until the registered file owners have joined close.
                    }
                    offset += length; ordinal++;
                }
                if (await sources[i]!.ReadAsync(buffers.Extra, CancellationToken.None) != 0 ||
                    !MatchesHash(itemHash, item.PlaintextSha256, selected))
                    throw new InvalidDataException("A complete source payload changed or disagrees with its manifest.");
                var retiringHash = itemHash; itemHash = null;
                if (selected is null) first = ProfileTransferEnvelopeWire.Retire(retiringHash, first);
                else first = selected.Resources.RetireItemHash(retiringHash, first);
                ProfileTransferEnvelopeWire.Throw(first);
            }
            if (ordinal != declared.Chunks) throw new InvalidDataException("The complete transfer chunk count changed.");
            transcriptHash = transcript.GetHashAndReset();
            final = ProfileTransferEnvelopeWire.Final(manifest, manifestHash, transcriptHash);
            var finalCipher = new byte[final.Length];
            selected?.Resources.HoldFinalCipher(finalCipher);
            Exception? finalFailure = null;
            try
            {
                Encrypt(aes, header, manifestHash, ReadOnlySpan<byte>.Empty, 3, 0, final, finalCipher, buffers.Tag, selected);
                var candidate = new ProfileTransferAcknowledgement(ProfileTransferAcknowledgementKind.CompleteEnvelopeWritten,
                    header, manifestHash, declared.EncodedBytes, manifest);
                cancellationToken.ThrowIfCancellationRequested();
                await ProfileTransferEnvelopeWire.WriteAsync(output, finalCipher);
                await ProfileTransferEnvelopeWire.WriteAsync(output, buffers.Tag);
                var actualFlush = output.FlushAsync(CancellationToken.None); await actualFlush;
                output.Flush(flushToDisk: true);
                known = candidate; // first operation after actual complete flush, before any retirement
                selected?.RecordKnown(candidate); // Same actual fact, never reconstructed from metadata.
            }
            catch (Exception error) when (selected is not null)
            { finalFailure = error; selected.RecordBody(error); throw; }
            finally
            {
                if (selected is null) CryptographicOperations.ZeroMemory(finalCipher);
                else if (finalFailure is null) selected.Resources.RetireFinalCipher(finalCipher);
            }
        }
        catch (Exception error) { first ??= error; selected?.RecordBody(error); }
        finally
        {
            if (selected is not null)
            {
                // Plain actual-object custody before any cleanup/observer: the
                // registered working owner already existed before the producer.
                selected.Resources.Adopt(itemHash, transcript, aes, buffers, userKey, key, header,
                    manifestBytes, manifestHash, encryptedManifest, transcriptHash, final);
                try { await selected.Resources.CloseAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
            }
            else
            {
                // Actual IO tasks are awaited at their admission sites; every owned descriptor still retires.
                first = ProfileTransferEnvelopeWire.Retire(itemHash, first);
                first = ProfileTransferEnvelopeWire.Retire(transcript, first);
                first = ProfileTransferEnvelopeWire.Retire(aes, first);
                if (sources is not null)
                    for (var i = sources.Length - 1; i >= 0; i--)
                    { var retiring = sources[i]; sources[i] = null; first = await ProfileTransferEnvelopeWire.RetireAsync(retiring, first); }
                first = await ProfileTransferEnvelopeWire.RetireAsync(output, first); output = null;
                if (ownedSources is not null)
                    for (var i = ownedSources.Count - 1; i >= 0; i--)
                        if (ownedSources[i]?.File is { } unclaimed) first = await ProfileTransferEnvelopeWire.RetireAsync(unclaimed, first);
                first = await ProfileTransferEnvelopeWire.RetireAsync(ownedOutput, first);
                Zero(userKey); Zero(key); Zero(header); Zero(manifestBytes); Zero(manifestHash);
                Zero(encryptedManifest); Zero(transcriptHash); Zero(final);
                buffers?.Dispose();
            }
        }
        if (first is not null && known is not null) throw new ProfileTransferKnownFactException(known, first);
        ProfileTransferEnvelopeWire.Throw(first);
        return known ?? throw new InvalidDataException("The complete transfer write was not acknowledged.");
    }

    private static async Task<ProfileTransferValidatedEnvelope> ReadAndValidateAsync(ProfileTransferOwnedFile ownedInput,
        ProfileTransferKey borrowedUserKey, CancellationToken cancellationToken)
    {
        FileStream? input = null, stage = null;
        byte[]? userKey = null, key = null, header = null, manifestBytes = null, manifestHash = null;
        byte[]? encryptedManifest = null, transcriptHash = null, expectedFinal = null;
        AesGcm? aes = null; IncrementalHash? transcript = null; IncrementalHash? itemHash = null;
        Buffers? buffers = null;
        Exception? first = null; ProfileTransferAcknowledgement? known = null;
        ProfileTransferValidatedEnvelope? candidate = null;
        try
        {
            buffers = new Buffers();
            ArgumentNullException.ThrowIfNull(ownedInput);
            ArgumentNullException.ThrowIfNull(borrowedUserKey);
            input = ownedInput.Detach();
            if (!input.CanRead || input.Position != 0 || input.Length > ProfileTransferEnvelopeLimits.MaximumBundleBytes)
                throw new InvalidDataException("The complete transfer input is unavailable or exceeds its limit.");
            cancellationToken.ThrowIfCancellationRequested();
            userKey = borrowedUserKey.CopyOwnedBytes();
            header = new byte[ProfileTransferEnvelopeWire.HeaderBytes];
            await ProfileTransferEnvelopeWire.ReadExactlyAsync(input, header);
            var declared = ProfileTransferEnvelopeWire.ValidateHeader(header);
            if (input.Length != declared.EncodedBytes)
                throw new InvalidDataException("The complete transfer input has missing or trailing bytes.");
            key = ProfileTransferEnvelopeWire.DeriveOwnedEnvelopeKey(userKey, header);
            aes = new AesGcm(key, ProfileTransferEnvelopeWire.TagBytes);
            await ProfileTransferEnvelopeWire.ReadExactlyAsync(input, buffers.Tag);
            Decrypt(aes, header, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty,
                0, 0, ReadOnlySpan<byte>.Empty, buffers.Tag, Span<byte>.Empty);
            // Header authentication precedes allocation of the finite structural manifest.
            transcript = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            stage = ProfileTransferEnvelopeWire.CreatePrivateStage();
            await WriteTrackedAsync(stage, transcript, header);
            await WriteTrackedAsync(stage, transcript, buffers.Tag);
            encryptedManifest = new byte[declared.ManifestBytes]; manifestBytes = new byte[declared.ManifestBytes];
            await ReadTrackedAsync(input, stage, transcript, encryptedManifest);
            await ReadTrackedAsync(input, stage, transcript, buffers.Tag);
            Decrypt(aes, header, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty,
                1, 0, encryptedManifest, buffers.Tag, manifestBytes);
            var manifest = ProfileTransferManifestCodec.Decode(manifestBytes);
            manifestHash = SHA256.HashData(manifestBytes);
            var totals = ProfileTransferManifestCodec.Totals(manifest);
            if (manifest.Items.Count != declared.Items || totals.Bytes != declared.PlainBytes || totals.Chunks != declared.Chunks)
                throw new InvalidDataException("The authenticated header and complete manifest disagree.");
            var authCandidate = new ProfileTransferAcknowledgement(ProfileTransferAcknowledgementKind.CompleteEnvelopeAuthenticated,
                header, manifestHash, declared.EncodedBytes, manifest);
            var ordinal = 0;
            for (var i = 0; i < manifest.Items.Count; i++)
            {
                var item = manifest.Items[i]; long offset = 0;
                itemHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                while (offset < item.PlaintextLength)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var length = (int)Math.Min(buffers.Clear.Length, item.PlaintextLength - offset);
                    var expected = ProfileTransferEnvelopeWire.Record(ordinal, i, offset, length, offset + length == item.PlaintextLength);
                    try
                    {
                        await ReadTrackedAsync(input, stage, transcript, buffers.Record);
                        if (!buffers.Record.AsSpan().SequenceEqual(expected))
                            throw new InvalidDataException("Transfer chunks are duplicated, reordered or have unknown framing.");
                        await ReadTrackedAsync(input, stage, transcript, buffers.Cipher.AsMemory(0, length));
                        await ReadTrackedAsync(input, stage, transcript, buffers.Tag);
                        Decrypt(aes, header, manifestHash, buffers.Record, 2, ordinal,
                            buffers.Cipher.AsSpan(0, length), buffers.Tag, buffers.Clear.AsSpan(0, length));
                        itemHash.AppendData(buffers.Clear, 0, length);
                    }
                    finally { CryptographicOperations.ZeroMemory(expected); buffers.ZeroChunks(); }
                    offset += length; ordinal++;
                }
                if (!MatchesHash(itemHash, item.PlaintextSha256))
                    throw new InvalidDataException("A complete transfer payload hash disagrees with its authenticated manifest.");
                var retiringHash = itemHash; itemHash = null;
                first = ProfileTransferEnvelopeWire.Retire(retiringHash, first);
                ProfileTransferEnvelopeWire.Throw(first);
            }
            transcriptHash = transcript.GetHashAndReset();
            expectedFinal = ProfileTransferEnvelopeWire.Final(manifest, manifestHash, transcriptHash);
            await ProfileTransferEnvelopeWire.ReadExactlyAsync(input, buffers.Cipher.AsMemory(0, expectedFinal.Length));
            await ProfileTransferEnvelopeWire.ReadExactlyAsync(input, buffers.Tag);
            Decrypt(aes, header, manifestHash, ReadOnlySpan<byte>.Empty, 3, 0,
                buffers.Cipher.AsSpan(0, expectedFinal.Length), buffers.Tag, buffers.Clear.AsSpan(0, expectedFinal.Length));
            if (!buffers.Clear.AsSpan(0, expectedFinal.Length).SequenceEqual(expectedFinal) || ordinal != declared.Chunks ||
                await input.ReadAsync(buffers.Extra, CancellationToken.None) != 0)
                throw new InvalidDataException("The transfer final count/hash manifest or physical EOF is invalid.");
            known = authCandidate; // FIRST after complete authentication + physical EOF, before fallible staging/retirement
            await ProfileTransferEnvelopeWire.WriteAsync(stage, buffers.Cipher.AsMemory(0, expectedFinal.Length));
            await ProfileTransferEnvelopeWire.WriteAsync(stage, buffers.Tag);
            candidate = new ProfileTransferValidatedEnvelope(stage, key, header, manifestHash, manifest, authCandidate);
            stage = null; key = null; header = null; manifestHash = null; // candidate still owns all until final retirement succeeds
            var actualFlush = candidate.FlushEncryptedStageAsync(); await actualFlush;
        }
        catch (Exception error) { first ??= error; }
        finally
        {
            first = ProfileTransferEnvelopeWire.Retire(itemHash, first);
            first = ProfileTransferEnvelopeWire.Retire(transcript, first);
            first = ProfileTransferEnvelopeWire.Retire(aes, first);
            first = await ProfileTransferEnvelopeWire.RetireAsync(input, first); input = null;
            first = await ProfileTransferEnvelopeWire.RetireAsync(ownedInput, first);
            first = await ProfileTransferEnvelopeWire.RetireAsync(stage, first); stage = null;
            Zero(userKey); Zero(key); Zero(header); Zero(manifestBytes); Zero(manifestHash);
            Zero(encryptedManifest); Zero(transcriptHash); Zero(expectedFinal);
            buffers?.Dispose();
            if (first is not null)
            {
                var retiring = candidate; candidate = null;
                first = await ProfileTransferEnvelopeWire.RetireAsync(retiring, first);
            }
        }
        if (first is not null && known is not null) throw new ProfileTransferKnownFactException(known, first);
        ProfileTransferEnvelopeWire.Throw(first);
        return candidate ?? throw new InvalidDataException("The complete transfer read was not acknowledged.");
    }

    internal static async Task<ProfileTransferValidatedPayload> ExtractItemCoreAsync(FileStream encryptedStage,
        byte[] envelopeKey, byte[] header, byte[] manifestHash, ProfileTransferManifest manifest, int index,
        CancellationToken cancellationToken, ProfileTransferRestoreInputSession? typedInput = null)
    {
        FileStream? stage = null; ProfileTransferValidatedPayload? candidate = null;
        AesGcm? aes = null; IncrementalHash? hash = null; Buffers? buffers = null; Exception? first = null;
        try
        {
            typedInput?.RequireExtraction(manifest, index);
            buffers = typedInput is null ? new Buffers() : typedInput.CreateExtractionBuffers();
            var item = manifest.Items[index];
            var declared = ProfileTransferEnvelopeWire.ValidateHeader(header);
            long position = ProfileTransferEnvelopeWire.HeaderBytes + ProfileTransferEnvelopeWire.TagBytes +
                declared.ManifestBytes + ProfileTransferEnvelopeWire.TagBytes;
            var ordinal = 0;
            for (var i = 0; typedInput is null && i < index; i++)
            {
                var prior = manifest.Items[i].PlaintextLength;
                var count = (int)((prior + buffers.Clear.Length - 1) / buffers.Clear.Length);
                position = checked(position + prior + (long)count * (ProfileTransferEnvelopeWire.RecordBytes + ProfileTransferEnvelopeWire.TagBytes));
                ordinal += count;
            }
            if (typedInput is not null)
            { var actualPosition = typedInput.ExtractionPosition(index); position = actualPosition.Position; ordinal = actualPosition.FirstChunk; }
            encryptedStage.Position = position;
            stage = typedInput is null ? ProfileTransferEnvelopeWire.CreatePrivateStage() : typedInput.CreateExtractionStage();
            aes = typedInput is null ? new AesGcm(envelopeKey, ProfileTransferEnvelopeWire.TagBytes) : typedInput.CreateExtractionAes(envelopeKey);
            hash = typedInput is null ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : typedInput.CreateExtractionHash();
            long offset = 0;
            while (offset < item.PlaintextLength)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var length = (int)Math.Min(buffers.Clear.Length, item.PlaintextLength - offset);
                var expected = ProfileTransferEnvelopeWire.Record(ordinal, index, offset, length, offset + length == item.PlaintextLength);
                try
                {
                    await ProfileTransferEnvelopeWire.ReadExactlyAsync(encryptedStage, buffers.Record);
                    if (!buffers.Record.AsSpan().SequenceEqual(expected))
                        throw new InvalidDataException("The retained encrypted item framing changed.");
                    await ProfileTransferEnvelopeWire.ReadExactlyAsync(encryptedStage, buffers.Cipher.AsMemory(0, length));
                    await ProfileTransferEnvelopeWire.ReadExactlyAsync(encryptedStage, buffers.Tag);
                    Decrypt(aes, header, manifestHash, buffers.Record, 2, ordinal,
                        buffers.Cipher.AsSpan(0, length), buffers.Tag, buffers.Clear.AsSpan(0, length));
                    hash.AppendData(buffers.Clear, 0, length);
                    await ProfileTransferEnvelopeWire.WriteAsync(stage, buffers.Clear.AsMemory(0, length));
                }
                finally { CryptographicOperations.ZeroMemory(expected); buffers.ZeroChunks(); }
                offset += length; ordinal++;
            }
            if (!MatchesHash(hash, item.PlaintextSha256))
                throw new InvalidDataException("The complete retained encrypted item changed.");
            var actualFlush = stage.FlushAsync(CancellationToken.None); await actualFlush;
            stage.Position = 0;
            candidate = new ProfileTransferValidatedPayload(stage, item);
            typedInput?.AdoptExtractionPayload(candidate); stage = null;
        }
        catch (Exception error) { first ??= error; }
        finally
        {
            if (typedInput is null)
            {
                first = ProfileTransferEnvelopeWire.Retire(hash, first);
                first = ProfileTransferEnvelopeWire.Retire(aes, first);
                first = await ProfileTransferEnvelopeWire.RetireAsync(stage, first); buffers?.Dispose();
                if (first is not null)
                { var retiring = candidate; candidate = null; first = await ProfileTransferEnvelopeWire.RetireAsync(retiring, first); }
            }
            else
            {
                // Exact partial/candidate staging and all real crypto controls
                // were retained by this registered child before their effects.
                // Unknown B must never clear aliases or fall into ordinary close.
                try { await typedInput.RetireExtractionControlsAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
            }
        }
        ProfileTransferEnvelopeWire.Throw(first);
        return candidate ?? throw new InvalidDataException("The complete payload extraction was not acknowledged.");
    }
    private static bool MatchesHash(IncrementalHash hash, string expected,
        ProfileExportOutputRegistry.EnvelopeEntry? selected = null)
    {
        if (selected is not null) return selected.Resources.MatchesHash(hash, expected);
        var actual = hash.GetHashAndReset(); byte[]? wanted = null;
        try { wanted = Convert.FromHexString(expected); return CryptographicOperations.FixedTimeEquals(actual, wanted); }
        finally { Zero(actual); Zero(wanted); }
    }
    private static async Task WriteTrackedAsync(FileStream output, IncrementalHash transcript, ReadOnlyMemory<byte> bytes)
    { await ProfileTransferEnvelopeWire.WriteAsync(output, bytes); transcript.AppendData(bytes.Span); }
    private static async Task ReadTrackedAsync(FileStream input, FileStream stage, IncrementalHash transcript, Memory<byte> bytes)
    {
        await ProfileTransferEnvelopeWire.ReadExactlyAsync(input, bytes);
        transcript.AppendData(bytes.Span);
        await ProfileTransferEnvelopeWire.WriteAsync(stage, bytes);
    }
    private static void Encrypt(AesGcm aes, byte[] header, ReadOnlySpan<byte> manifestHash, ReadOnlySpan<byte> record,
        int domain, long ordinal, ReadOnlySpan<byte> clear, Span<byte> cipher, Span<byte> tag,
        ProfileExportOutputRegistry.EnvelopeEntry? selected = null)
    {
        if (selected is not null)
        { selected.Resources.Encrypt(aes, header, manifestHash, record, domain, ordinal, clear, cipher, tag); return; }
        var aad = ProfileTransferEnvelopeWire.Aad(header, manifestHash, record);
        var nonce = ProfileTransferEnvelopeWire.Nonce(domain, ordinal);
        try { aes.Encrypt(nonce, clear, cipher, tag, aad); }
        finally { Zero(aad); Zero(nonce); }
    }
    private static void Decrypt(AesGcm aes, byte[] header, ReadOnlySpan<byte> manifestHash, ReadOnlySpan<byte> record,
        int domain, long ordinal, ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> tag, Span<byte> clear)
    {
        var aad = ProfileTransferEnvelopeWire.Aad(header, manifestHash, record);
        var nonce = ProfileTransferEnvelopeWire.Nonce(domain, ordinal);
        try { aes.Decrypt(nonce, cipher, tag, clear, aad); }
        finally { Zero(aad); Zero(nonce); }
    }
    private static void Zero(byte[]? bytes)
    { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
    // The selected working owner is preheld by the real EnvelopeEntry. This
    // adds no profile authority and leaves all ordinary codec bodies intact.
    internal sealed class StagedWriteResources(ProfileExportOutputRegistry.EnvelopeEntry entry)
    {
        private readonly object gate = new();
        private readonly ProfileExportOutputRegistry.EnvelopeEntry owner = entry;
        private IncrementalHash? itemHash, transcript, failedItemHash;
        private AesGcm? aes;
        private Buffers? buffers;
        private byte[]? userKey, key, header, manifestBytes, manifestHash;
        private byte[]? encryptedManifest, transcriptHash, final;
        private byte[]? recordScratch, finalCipherScratch, aadScratch, nonceScratch, digestScratch, wantedScratch;
        private byte[]? derivationInfo, derivedScratch;
        private Task? close;
        private Exception? firstRetirement;
        internal void Adopt(IncrementalHash? actualItemHash, IncrementalHash? actualTranscript, AesGcm? actualAes,
            Buffers? actualBuffers, byte[]? actualUserKey, byte[]? actualKey, byte[]? actualHeader,
            byte[]? actualManifest, byte[]? actualManifestHash, byte[]? actualEncryptedManifest,
            byte[]? actualTranscriptHash, byte[]? actualFinal)
        {
            owner.RequireRegistered();
            itemHash = actualItemHash; transcript = actualTranscript; aes = actualAes; buffers = actualBuffers;
            userKey = actualUserKey; key = actualKey; header = actualHeader ?? header; manifestBytes = actualManifest ?? manifestBytes;
            manifestHash = actualManifestHash; encryptedManifest = actualEncryptedManifest;
            transcriptHash = actualTranscriptHash; final = actualFinal;
        }
        // These selected-only factories use the original wire statements and
        // constants, but retain outputs before RNG/KDF/copy effects can fail.
        internal byte[] CreateHeader(ProfileTransferManifest manifest, int manifestLength)
        {
            var totals = ProfileTransferManifestCodec.Totals(manifest);
            var actual = new byte[ProfileTransferEnvelopeWire.HeaderBytes]; header = actual;
            "TPTX0001"u8.CopyTo(actual);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(actual.AsSpan(8), 1);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(actual.AsSpan(12), 1);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(actual.AsSpan(16), ProfileTransferEnvelopeLimits.PlaintextChunkBytes);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(actual.AsSpan(20), manifestLength);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(actual.AsSpan(24), manifest.Items.Count);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(actual.AsSpan(28), totals.Chunks);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(actual.AsSpan(32), totals.Bytes);
            RandomNumberGenerator.Fill(actual.AsSpan(40, 16));
            RandomNumberGenerator.Fill(actual.AsSpan(56, 32));
            ProfileTransferEnvelopeWire.ValidateHeader(actual);
            return actual;
        }
        internal byte[] DeriveKey(byte[] actualUserKey, byte[] actualHeader)
        {
            Exception? first = null;
            try
            {
                derivationInfo = new byte[ProfileTransferEnvelopeWire.Purpose.Length + ProfileTransferEnvelopeWire.HeaderBytes];
                derivedScratch = new byte[32];
                ProfileTransferEnvelopeWire.Purpose.CopyTo(derivationInfo);
                actualHeader.CopyTo(derivationInfo, ProfileTransferEnvelopeWire.Purpose.Length);
                HKDF.DeriveKey(HashAlgorithmName.SHA256, actualUserKey.AsSpan(), derivedScratch.AsSpan(),
                    actualHeader.AsSpan(56, 32), derivationInfo.AsSpan());
                return derivedScratch;
            }
            catch (Exception error) { first = error; owner.RecordBody(error); throw; }
            finally
            {
                try { ZeroRetained(ref derivationInfo); }
                catch (Exception error)
                {
                    RecordRetirement(error);
                    if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                    throw;
                }
                // The actual derived output remains held even if this method's
                // return is interrupted by info retirement. Close zeros it once.
            }
        }
        internal byte[] EncodeManifest(ProfileTransferManifest manifest)
        {
            ProfileTransferManifestCodec.Validate(manifest);
            var size = checked(84 + manifest.Items.Count * 80);
            if (size > ProfileTransferEnvelopeLimits.MaximumManifestBytes)
                throw new InvalidDataException("The complete transfer manifest exceeds its byte limit.");
            var actual = new byte[size]; manifestBytes = actual;
            var p = 0;
            Put32(actual, ref p, 1);
            PutHex(actual, ref p, manifest.Source.InstallationId);
            PutHex(actual, ref p, manifest.Source.ProfileFingerprint);
            PutHex(actual, ref p, manifest.Source.DatabaseEpoch);
            Put32(actual, ref p, manifest.Source.SchemaCatalogVersion);
            Put64(actual, ref p, manifest.Source.CapturedAtUnixMilliseconds);
            Put32(actual, ref p, manifest.Items.Count);
            foreach (var item in manifest.Items)
            {
                PutHex(actual, ref p, item.ItemId);
                Put32(actual, ref p, (int)item.Kind);
                Put32(actual, ref p, item.PayloadSchemaVersion);
                Put64(actual, ref p, item.PlaintextLength);
                PutHex(actual, ref p, item.PlaintextSha256);
            }
            return actual;
        }
        private void PutHex(byte[] bytes, ref int p, string value)
        {
            Exception? first = null;
            try
            {
                wantedScratch = Convert.FromHexString(value);
                wantedScratch.CopyTo(bytes, p); p += wantedScratch.Length;
            }
            catch (Exception error) { first = error; owner.RecordBody(error); throw; }
            finally
            {
                try { ZeroRetained(ref wantedScratch); }
                catch (Exception error)
                {
                    RecordRetirement(error);
                    if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                    throw;
                }
            }
        }
        private static void Put32(byte[] bytes, ref int p, int value)
        { System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(p), value); p += 4; }
        private static void Put64(byte[] bytes, ref int p, long value)
        { System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(p), value); p += 8; }
        internal void HoldRecord(byte[] actual) => recordScratch = actual;
        internal void HoldFinalCipher(byte[] actual) => finalCipherScratch = actual;
        internal void RetireRecord(byte[] actual, Buffers actualBuffers)
        {
            recordScratch = actual; buffers = actualBuffers;
            try { ZeroRetained(ref recordScratch); actualBuffers.ZeroChunks(); }
            catch (Exception error) { RecordRetirement(error); throw; }
        }
        internal void RetireFinalCipher(byte[] actual)
        {
            finalCipherScratch = actual;
            try { ZeroRetained(ref finalCipherScratch); }
            catch (Exception error) { RecordRetirement(error); throw; }
        }
        internal void RetireEncryptedManifest(byte[] actual)
        {
            encryptedManifest = actual;
            try { CryptographicOperations.ZeroMemory(actual); }
            catch (Exception error) { RecordRetirement(error); throw; }
        }
        internal bool MatchesHash(IncrementalHash actualHash, string expected)
        {
            Exception? first = null;
            try
            {
                digestScratch = actualHash.GetHashAndReset();
                wantedScratch = Convert.FromHexString(expected);
                return CryptographicOperations.FixedTimeEquals(digestScratch, wantedScratch);
            }
            catch (Exception error) { first = error; owner.RecordBody(error); throw; }
            finally
            {
                try { ZeroRetained(ref digestScratch); ZeroRetained(ref wantedScratch); }
                catch (Exception error)
                {
                    RecordRetirement(error);
                    if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                    throw;
                }
            }
        }
        internal void Encrypt(AesGcm actualAes, byte[] actualHeader, ReadOnlySpan<byte> actualManifestHash,
            ReadOnlySpan<byte> actualRecord, int domain, long ordinal, ReadOnlySpan<byte> clear, Span<byte> cipher, Span<byte> tag)
        {
            Exception? first = null;
            try
            {
                aadScratch = ProfileTransferEnvelopeWire.Aad(actualHeader, actualManifestHash, actualRecord);
                nonceScratch = ProfileTransferEnvelopeWire.Nonce(domain, ordinal);
                actualAes.Encrypt(nonceScratch, clear, cipher, tag, aadScratch);
            }
            catch (Exception error) { first = error; owner.RecordBody(error); throw; }
            finally
            {
                try { ZeroRetained(ref aadScratch); ZeroRetained(ref nonceScratch); }
                catch (Exception error)
                {
                    RecordRetirement(error);
                    if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                    throw;
                }
            }
        }
        internal Exception? RetireItemHash(IncrementalHash? actual, Exception? first)
        {
            if (actual is null) return first;
            failedItemHash = actual; // Actual helper retained before its one Dispose attempt.
            try { actual.Dispose(); failedItemHash = null; }
            catch (Exception error) { RecordRetirement(error); first ??= error; }
            return first;
        }
        private void RecordRetirement(Exception error)
        {
            lock (gate) firstRetirement ??= error;
            owner.RecordRetirement(error);
        }
        internal Task CloseAsync()
        {
            owner.RequireFileRetirement();
            TaskCompletionSource start; Task actual;
            lock (gate)
            {
                if (close is not null) return close;
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = CloseActualAsync(start.Task);
                close = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task CloseActualAsync(Task start)
        {
            await start.ConfigureAwait(false); Exception? first = null;
            try
            {
                // Each concrete file owner caches its real attempt. A failed
                // descriptor close keeps every working buffer/helper intact.
                if (owner.Sources is { } sources)
                    for (var i = sources.Count - 1; i >= 0; i--)
                        try { await sources[i].File.RetireSelectedAsync(owner).ConfigureAwait(false); }
                        catch (Exception error) { first ??= error; RecordRetirement(error); }
                try { await owner.Output.RetireSelectedAsync(owner).ConfigureAwait(false); }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                lock (gate) first ??= firstRetirement;
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                // These helpers consume copied spans synchronously and have no
                // file descriptor dependency after the actual producer joined.
                if (itemHash is { } actualItemHash) { actualItemHash.Dispose(); itemHash = null; }
                if (transcript is { } actualTranscript) { actualTranscript.Dispose(); transcript = null; }
                if (aes is { } actualAes) { actualAes.Dispose(); aes = null; }
                ZeroRetained(ref userKey);
                if (ReferenceEquals(key, derivedScratch)) derivedScratch = null; // key still holds the same actual array.
                ZeroRetained(ref key); ZeroRetained(ref derivedScratch); ZeroRetained(ref derivationInfo); ZeroRetained(ref header);
                ZeroRetained(ref manifestBytes); ZeroRetained(ref manifestHash); ZeroRetained(ref encryptedManifest);
                ZeroRetained(ref transcriptHash); ZeroRetained(ref final);
                ZeroRetained(ref recordScratch); ZeroRetained(ref finalCipherScratch);
                ZeroRetained(ref aadScratch); ZeroRetained(ref nonceScratch);
                ZeroRetained(ref digestScratch); ZeroRetained(ref wantedScratch);
                if (buffers is { } actualBuffers) { actualBuffers.Dispose(); buffers = null; }
            }
            catch (Exception error) { RecordRetirement(error); throw; }
        }
        private static void ZeroRetained(ref byte[]? field)
        {
            if (field is not { } actual) return;
            CryptographicOperations.ZeroMemory(actual); field = null;
        }
    }

    internal sealed class Buffers : IDisposable
    {
        internal byte[] Clear { get; } = new byte[ProfileTransferEnvelopeLimits.PlaintextChunkBytes];
        internal byte[] Cipher { get; } = new byte[ProfileTransferEnvelopeLimits.PlaintextChunkBytes];
        internal byte[] Tag { get; } = new byte[ProfileTransferEnvelopeWire.TagBytes];
        internal byte[] Record { get; } = new byte[ProfileTransferEnvelopeWire.RecordBytes];
        internal byte[] Extra { get; } = new byte[1];
        internal void ZeroChunks() { Zero(Clear); Zero(Cipher); Zero(Tag); Zero(Record); Zero(Extra); }
        public void Dispose() => ZeroChunks();
    }
}
