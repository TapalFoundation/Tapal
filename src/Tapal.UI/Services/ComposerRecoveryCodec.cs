using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

// Service-specific bounded format, not a generic settings/JSON framework. These
// caps bound admitted layers, not total heap, native work or a CPU deadline.
internal static partial class ComposerRecoveryCodec
{
    internal const int MaximumPlaintextBytes = 160 * 1024 * 1024;
    internal const int MaximumEnvelopeBytes = 224 * 1024 * 1024;
    private const int MaximumTokens = 100_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    // Logical payload versions retain their original content-specific meaning.
    // A separately qualified wire6 wrapper carries the required archive capability.
    internal static bool IsSupportedSchemaVersion(int version) =>
        ComposerPreservedInputContract.IsSupportedPayloadSchemaVersion(version);

    internal sealed class Captured(ComposerRecoverySnapshot snapshot) : IDisposable
    {
        internal ComposerRecoverySnapshot Snapshot { get; } = snapshot;
        private bool transferred;
        private readonly ComposerRecoveryAttachmentOutput? actualOutput;
        internal Captured(ComposerRecoverySnapshot snapshot, ComposerRecoveryAttachmentOutput actualOutput) : this(snapshot)
        { this.actualOutput = actualOutput; }
        internal void Transfer()
        {
            if (actualOutput is null) { transferred = true; return; }
            actualOutput.TransferCapturedToActualConsumer();
        }
        internal void RetainActualServiceResult(ComposerRecoverySnapshot result)
        { actualOutput?.RetainActualServiceResult(result); }
        internal void TransferToActualServiceResult(ComposerRecoverySnapshot result)
        {
            if (actualOutput is null) { Transfer(); return; }
            actualOutput.RetainActualServiceResult(result);
            actualOutput.ReleaseCapturedReturn();
        }
        internal void RecordBodyFailure(Exception error) => actualOutput?.RecordBodyFailure(error);
        // Only a private, unreceived capture may take this full-close route.
        // The actual output refuses live receiving custody and joins its cached
        // producer/use/buffer retirement. Dispose alone is not that receipt.
        internal Task RetireUnreceivedAsync()
        {
            if (actualOutput is not null) return actualOutput.CloseAfterConsumerDrainAsync();
            if (transferred) throw Invalid();
            Dispose();
            return Task.CompletedTask;
        }
        public void Dispose()
        {
            if (actualOutput is null) { if (!transferred) ClearAttachments(Snapshot); return; }
            actualOutput.ReleaseCapturedReturn();
        }
    }

    internal sealed record Envelope(int Version, string Algorithm, byte[] Nonce, byte[] Ciphertext, byte[] Tag) : IDisposable
    {
        private readonly ProfileDocumentBufferScope? actualBuffers;
        internal Envelope(int version, string algorithm, byte[] nonce, byte[] ciphertext, byte[] tag,
            ProfileDocumentBufferScope actualBuffers) : this(version, algorithm, nonce, ciphertext, tag)
        { this.actualBuffers = actualBuffers; }
        public void Dispose()
        {
            if (actualBuffers is not null)
            {
                actualBuffers.Clear(Nonce);
                actualBuffers.Clear(Ciphertext);
                actualBuffers.Clear(Tag);
                return;
            }
            CryptographicOperations.ZeroMemory(Nonce);
            CryptographicOperations.ZeroMemory(Ciphertext);
            CryptographicOperations.ZeroMemory(Tag);
        }
    }

    internal static Captured Capture(ComposerRecoverySnapshot source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ct.ThrowIfCancellationRequested();
        ValidateTrackingRepresentation(source, ct);
        ValidatePreservedSnapshot(source, ct);
        if (!IsSupportedSchemaVersion(source.SchemaVersion) ||
            (source.PreparedDraft is not null && (source.PreparedSend is not null || source.PreparedScheduledSend is not null)) ||
            (source.PreparedSend is not null && source.PreparedScheduledSend is not null)) throw Invalid();
        var attachments = source.Attachments ?? throw Invalid();
        var count = attachments.Count;
        if (count is < 0 or > DraftRequestCapture.MaximumAttachments) throw Limit();
        var copies = new ComposerRecoveryAttachment[count];
        var ownedBytes = new byte[count][];
        long bytes = 0;
        var text = 0;
        try
        {
            Text(source.From, 65536); Text(source.To, DraftRequestCapture.MaximumTextCharacters);
            Text(source.Cc, DraftRequestCapture.MaximumTextCharacters); Text(source.Bcc, DraftRequestCapture.MaximumTextCharacters);
            Text(source.Subject, 65536); Text(source.Body, DraftRequestCapture.MaximumTextCharacters);
            Optional(source.RecoveryId, 4096);
            var recipientDefaults = CaptureRecipientDefaults(source, ct, Text);
            if (source.PreparedSend is not null) OperationText(source.PreparedSend);
            if (source.PreparedScheduledSend is { } scheduled)
            {
                if (source.SchemaVersion is not (3 or 4 or 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion)) throw Invalid();
                OperationText(scheduled.Operation);
                Identity(scheduled.AccountIncarnationId); Text(scheduled.AccountIncarnationId, 4096);
            }
            if (source.PreparedDraft is { } draft)
            {
                OperationText(draft.Operation);
                Identity(draft.DraftFolderId); Text(draft.DraftFolderId, 4096);
                if (source.PreparedSend is not null || source.PreparedScheduledSend is not null || count != 0 || source.SchemaVersion < 2) throw Invalid();
            }
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = attachments[i] ?? throw Invalid();
                var content = item.Content ?? throw Invalid();
                Text(item.FileName, 4096); Text(item.ContentType, 4096);
                if (string.IsNullOrWhiteSpace(item.ContentType) || content.Length > DraftRequestCapture.MaximumAttachmentBytes) throw Limit();
                bytes += content.Length;
                if (bytes > DraftRequestCapture.MaximumAggregateAttachmentBytes) throw Limit();
                var copy = new byte[content.Length];
                ownedBytes[i] = copy;
                copies[i] = new(item.FileName, item.ContentType, copy);
                content.AsSpan().CopyTo(copy);
            }
            if (attachments.Count != count) throw Invalid();
            ct.ThrowIfCancellationRequested();
            return new(source with { Attachments = Array.AsReadOnly(copies), RecipientDefaults = recipientDefaults });
        }
        catch
        {
            foreach (var bytesToClear in ownedBytes) if (bytesToClear is not null) CryptographicOperations.ZeroMemory(bytesToClear);
            throw;
        }
        void OperationText(QueuedMailOperation operation)
        {
            ValidateOperation(operation, ct);
            foreach (var value in new[] { operation.Id, operation.AccountId, operation.MessageId, operation.LastError,
                operation.UndoPresentationGeneration, operation.QueueStatus }) if (value is not null) Text(value, 4096);
            if (operation.CreationIdentity is { } identity)
                foreach (var value in new[] { identity.AccountId, identity.AccountIncarnationId,
                    identity.PrimaryAddress, identity.PrincipalIssuer, identity.PrincipalSubject,
                    identity.PrincipalTenantId, identity.ImapWriterGeneration, identity.ImapAuthorityDigest })
                    if (value is not null) Text(value, 4096);
        }
        void Text(string value, int maximum)
        {
            Scalar(value, maximum, ct);
            if (value.Length > DraftRequestCapture.MaximumTextCharacters - text) throw Limit();
            text += value.Length;
        }
        void Optional(string? value, int maximum) { if (value is not null) Text(value, maximum); }
    }

    internal static Captured CaptureOwned(ComposerRecoverySnapshot source, CancellationToken ct, ComposerRecoveryAttachmentOutput actualOutput)
    {
        using var production = actualOutput.BeginProduction();
        try
        {
            using var sourceUse = ComposerRecoveryAttachmentOutput.BorrowActualBytes(source);
            try { return CaptureOwnedCore(source, ct, actualOutput); }
            catch (Exception body) { sourceUse?.RecordBodyFailure(body); throw; }
        }
        catch (Exception body) { actualOutput.RecordBodyFailure(body); actualOutput.ReleaseCapturedReturn(); throw; }
    }

    private static Captured CaptureOwnedCore(ComposerRecoverySnapshot source, CancellationToken ct, ComposerRecoveryAttachmentOutput actualOutput)
    {
        ArgumentNullException.ThrowIfNull(source);
        ct.ThrowIfCancellationRequested();
        ValidateTrackingRepresentation(source, ct);
        ValidatePreservedSnapshot(source, ct);
        if (!IsSupportedSchemaVersion(source.SchemaVersion) ||
            (source.PreparedDraft is not null && (source.PreparedSend is not null || source.PreparedScheduledSend is not null)) ||
            (source.PreparedSend is not null && source.PreparedScheduledSend is not null)) throw Invalid();
        var attachments = source.Attachments ?? throw Invalid();
        var count = attachments.Count;
        if (count is < 0 or > DraftRequestCapture.MaximumAttachments) throw Limit();
        var copies = new ComposerRecoveryAttachment[count];
        var ownedBytes = new byte[count][];
        long bytes = 0;
        var text = 0;
        try
        {
            Text(source.From, 65536); Text(source.To, DraftRequestCapture.MaximumTextCharacters);
            Text(source.Cc, DraftRequestCapture.MaximumTextCharacters); Text(source.Bcc, DraftRequestCapture.MaximumTextCharacters);
            Text(source.Subject, 65536); Text(source.Body, DraftRequestCapture.MaximumTextCharacters);
            Optional(source.RecoveryId, 4096);
            var recipientDefaults = CaptureRecipientDefaults(source, ct, Text);
            if (source.PreparedSend is not null) OperationText(source.PreparedSend);
            if (source.PreparedScheduledSend is { } scheduled)
            {
                if (source.SchemaVersion is not (3 or 4 or 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion)) throw Invalid();
                OperationText(scheduled.Operation);
                Identity(scheduled.AccountIncarnationId); Text(scheduled.AccountIncarnationId, 4096);
            }
            if (source.PreparedDraft is { } draft)
            {
                OperationText(draft.Operation);
                Identity(draft.DraftFolderId); Text(draft.DraftFolderId, 4096);
                if (source.PreparedSend is not null || source.PreparedScheduledSend is not null || count != 0 || source.SchemaVersion < 2) throw Invalid();
            }
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = attachments[i] ?? throw Invalid();
                var content = item.Content ?? throw Invalid();
                Text(item.FileName, 4096); Text(item.ContentType, 4096);
                if (string.IsNullOrWhiteSpace(item.ContentType) || content.Length > DraftRequestCapture.MaximumAttachmentBytes) throw Limit();
                bytes += content.Length;
                if (bytes > DraftRequestCapture.MaximumAggregateAttachmentBytes) throw Limit();
                var copy = actualOutput.Allocate(content.Length);
                ownedBytes[i] = copy;
                copies[i] = new(item.FileName, item.ContentType, copy);
                content.AsSpan().CopyTo(copy);
            }
            if (attachments.Count != count) throw Invalid();
            ct.ThrowIfCancellationRequested();
            var snapshot = source with { Attachments = Array.AsReadOnly(copies), RecipientDefaults = recipientDefaults };
            actualOutput.RecordProduced(snapshot);
            return new(snapshot, actualOutput);
        }
        catch (Exception body)
        {
            actualOutput.RecordBodyFailure(body);
            actualOutput.ReleaseCapturedReturn();
            throw;
        }
        void OperationText(QueuedMailOperation operation)
        {
            ValidateOperation(operation, ct);
            foreach (var value in new[] { operation.Id, operation.AccountId, operation.MessageId, operation.LastError,
                operation.UndoPresentationGeneration, operation.QueueStatus }) if (value is not null) Text(value, 4096);
            if (operation.CreationIdentity is { } identity)
                foreach (var value in new[] { identity.AccountId, identity.AccountIncarnationId,
                    identity.PrimaryAddress, identity.PrincipalIssuer, identity.PrincipalSubject,
                    identity.PrincipalTenantId, identity.ImapWriterGeneration, identity.ImapAuthorityDigest })
                    if (value is not null) Text(value, 4096);
        }
        void Text(string value, int maximum)
        {
            Scalar(value, maximum, ct);
            if (value.Length > DraftRequestCapture.MaximumTextCharacters - text) throw Limit();
            text += value.Length;
        }
        void Optional(string? value, int maximum) { if (value is not null) Text(value, maximum); }
    }

    internal static void ValidateTrackingRepresentation(ComposerRecoverySnapshot source, CancellationToken ct)
    {
        var operation = source.PreparedSend ?? source.PreparedScheduledSend?.Operation;
        if (source.TrackRepliesForPreparedSend)
        {
            if (source.SchemaVersion is not (4 or 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) || operation is null) throw Invalid();
            // Historical schema4 keeps its original Gmail payload/consent rules.
            if (source.SchemaVersion == 4) return;
            if (operation.CreationIdentity is not { } identity ||
                identity.ProviderKind is not (MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph)) throw Invalid();
            var witness = TrackedSendOperationPayloads.CaptureWitness(operation, identity.ProviderKind, ct);
            if (witness.CorrelationId != source.RecoveryId) throw Invalid();
        }
        else if (source.SchemaVersion >= 5 && operation is not null &&
            QueuedOutboundPayloadAdmission.Inspect(operation, ct).Shape == QueuedOutboundPayloadShape.TrackedSend)
            throw Invalid(); // A durable marker cannot be laundered into an untracked choice.
    }

    internal static void ValidateOperation(QueuedMailOperation operation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(operation);
        Identity(operation.Id); Identity(operation.AccountId);
        if (operation.MessageId is not null) Identity(operation.MessageId);
        Scalar(operation.SerializedPayload, DraftRequestCapture.MaximumJsonBytes, ct);
        if (Utf8.GetByteCount(operation.SerializedPayload) > DraftRequestCapture.MaximumJsonBytes) throw Limit();
        if (!Enum.IsDefined(operation.Kind)) throw Invalid();
        foreach (var value in new[] { operation.LastError, operation.UndoPresentationGeneration, operation.QueueStatus })
            if (value is not null) Scalar(value, 4096, ct);
        if (operation.UndoWindowSeconds is { } seconds &&
            !UndoSendWindowPreferenceService.IsAllowed(seconds)) throw Invalid();
        if (operation.CreationIdentity is { } identity)
        {
            Identity(identity.AccountId); Identity(identity.AccountIncarnationId);
            Identity(identity.PrimaryAddress);
            if (!string.Equals(identity.AccountId, operation.AccountId, StringComparison.Ordinal) ||
                !Enum.IsDefined(identity.ProviderKind)) throw Invalid();
            foreach (var value in new[] { identity.PrincipalIssuer, identity.PrincipalSubject,
                identity.PrincipalTenantId, identity.ImapWriterGeneration, identity.ImapAuthorityDigest })
                if (value is not null) Scalar(value, 4096, ct);
        }
    }

    internal static bool SameOperation(QueuedMailOperation? left, QueuedMailOperation? right) =>
        left is null ? right is null : right is not null && left == right && left.CreatedAt.EqualsExact(right.CreatedAt) &&
        Exact(left.LastAttemptAt, right.LastAttemptAt) && Exact(left.AvailableAt, right.AvailableAt) &&
        Exact(left.ReplayLeaseExpiresAt, right.ReplayLeaseExpiresAt);
    private static bool Exact(DateTimeOffset? a, DateTimeOffset? b) =>
        a.HasValue == b.HasValue && (!a.HasValue || a.Value.EqualsExact(b!.Value));

    internal static void Identity(string? value)
    {
        if (value is null || value.Length is 0 or > 4096 || string.IsNullOrWhiteSpace(value)) throw Invalid();
        Scalar(value, 4096, CancellationToken.None);
        if (value.Any(char.IsControl)) throw Invalid();
    }
    private static void Scalar(string? value, int maximum, CancellationToken ct)
    {
        if (value is null) throw Invalid();
        if (value.Length > maximum) throw Limit();
        for (var i = 0; i < value.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            if (char.IsLowSurrogate(value[i])) throw Invalid();
            if (char.IsHighSurrogate(value[i]) && (++i == value.Length || !char.IsLowSurrogate(value[i]))) throw Invalid();
        }
    }
    internal static void ClearAttachments(ComposerRecoverySnapshot snapshot)
    {
        if (ComposerRecoveryAttachmentOutput.ClearOwned(snapshot)) return;
        foreach (var item in snapshot.Attachments) CryptographicOperations.ZeroMemory(item.Content);
    }

    internal static async Task<byte[]> ReadFileAsync(string path, CancellationToken ct, ProfileDocumentBufferScope? returnedBufferOwner = null)
    {
        using var temporary = ProfileDocumentBufferScope.ReserveOptional();
        if (temporary is not null)
        {
            try { return await ReadFileAsyncWithOwnedBuffers(path, ct,
                returnedBufferOwner ?? throw new InvalidOperationException("The selected recovery read has no actual receiving buffer owner."), temporary); }
            catch (Exception body) { temporary.RecordBodyFailure(body); throw; }
        }

        using var outputOwner = ProfileDocumentPhysicalScope<CappedOutput>.Acquire(() => new CappedOutput(MaximumEnvelopeBytes, ct));
        var output = outputOwner.Actual;
        try
        {
            var chunk = new byte[64 * 1024];
            ProfileDocumentPhysicalScope<FileStream>? inputOwner = null;
            Exception? primary = null;
            try
            {
                inputOwner = ProfileDocumentPhysicalScope<FileStream>.Acquire(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
                var input = inputOwner.Actual;
                while (true)
                {
                    var count = await input.ReadAsync(chunk, ct);
                    if (count == 0) break;
                    output.Write(chunk.AsSpan(0, count));
                }
            }
            catch (Exception error)
            {
                primary = error;
                inputOwner?.RecordBodyFailure(error);
                throw;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(chunk);
                if (inputOwner is not null)
                    try { await inputOwner.DisposeAsync(); }
                    catch (Exception error) { if (primary is null) ExceptionDispatchInfo.Capture(error).Throw(); }
            }
            ct.ThrowIfCancellationRequested();
            return output.CopyBytes(returnedBufferOwner);
        }
        catch (Exception bodyFailure)
        {
            outputOwner.RecordBodyFailure(bodyFailure);
            throw;
        }
    }

    internal static (ComposerRecoverySnapshot? Snapshot, Envelope? Encrypted) ReadDocument(ReadOnlySpan<byte> bytes, CancellationToken ct, ProfileDocumentBufferScope? returnedBufferOwner = null)
    {
        if (bytes.Length is 0 or > MaximumEnvelopeBytes) throw Limit();
        var parser = new Parser(bytes, ct, returnedBufferOwner);
        return parser.Document();
    }

    internal static (ComposerRecoverySnapshot? Snapshot, Envelope? Encrypted) ReadDocumentOwned(
        ReadOnlySpan<byte> bytes, CancellationToken ct, ProfileDocumentBufferScope returnedBufferOwner,
        ComposerRecoveryAttachmentOutput actualOutput)
    {
        using var production = actualOutput.BeginProduction();
        try
        {
            if (bytes.Length is 0 or > MaximumEnvelopeBytes) throw Limit();
            var parser = new Parser(bytes, ct, returnedBufferOwner, actualOutput);
            return parser.Document();
        }
        catch (Exception body) { actualOutput.RecordBodyFailure(body); actualOutput.ReleaseCapturedReturn(); throw; }
        finally { if (actualOutput.ActualProduced is null) actualOutput.ReleaseCapturedReturn(); }
    }

    private enum SnapshotOutputKind { Bytes, Compare, Digest }

    internal static byte[] WriteSnapshot(ComposerRecoverySnapshot snapshot, CancellationToken ct, ProfileDocumentBufferScope? returnedBufferOwner = null) =>
        WriteSnapshotCore(snapshot, ct, returnedBufferOwner, SnapshotOutputKind.Bytes, default).Bytes ?? throw Invalid();

    private static bool SnapshotHasCanonicalBytes(ComposerRecoverySnapshot snapshot, ReadOnlySpan<byte> expected,
        CancellationToken ct, ProfileDocumentBufferScope? actualBuffers) =>
        WriteSnapshotCore(snapshot, ct, actualBuffers, SnapshotOutputKind.Compare, expected).Matches;

    private static string SnapshotSha256(ComposerRecoverySnapshot snapshot, CancellationToken ct,
        ProfileDocumentBufferScope? actualBuffers) =>
        WriteSnapshotCore(snapshot, ct, actualBuffers, SnapshotOutputKind.Digest, default).Digest ?? throw Invalid();

    private static (byte[]? Bytes, bool Matches, string? Digest) WriteSnapshotCore(ComposerRecoverySnapshot snapshot,
        CancellationToken ct, ProfileDocumentBufferScope? returnedBufferOwner, SnapshotOutputKind outputKind, ReadOnlySpan<byte> expected)
    {
        _ = CaptureRecipientDefaults(snapshot, ct);
        using var attachmentUse = ComposerRecoveryAttachmentOutput.BorrowActualBytes(snapshot);
        try
        {
            using var outputOwner = ProfileDocumentPhysicalScope<CappedOutput>.Acquire(() => new CappedOutput(MaximumPlaintextBytes, ct));
            var output = outputOwner.Actual;
            try
            {
                using (var writerOwner = ProfileDocumentPhysicalScope<Utf8JsonWriter>.Acquire(() =>
                    new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true })))
                {
                    var writer = writerOwner.Actual;
                    try
                    {
                        writer.WriteStartObject();
                        writer.WriteNumber("schemaVersion", DocumentSchemaVersion(snapshot));
                        if (snapshot.PreservedInput is { } preserved)
                        {
                            writer.WriteNumber("payloadSchemaVersion", snapshot.SchemaVersion);
                            writer.WritePropertyName("preservedInput");
                            WritePreservedReference(writer, preserved, ct, returnedBufferOwner);
                        }
                        writer.WriteString("updatedAtUtc", snapshot.UpdatedAtUtc);
                        writer.WriteString("from", snapshot.From); writer.WriteString("to", snapshot.To); writer.WriteString("cc", snapshot.Cc);
                        writer.WriteString("bcc", snapshot.Bcc); writer.WriteString("subject", snapshot.Subject); writer.WriteString("body", snapshot.Body);
                        writer.WriteStartArray("attachments");
                        foreach (var item in snapshot.Attachments)
                        {
                            ct.ThrowIfCancellationRequested(); writer.WriteStartObject(); writer.WriteString("fileName", item.FileName);
                            writer.WriteString("contentType", item.ContentType); writer.WriteBase64String("content", item.Content); writer.WriteEndObject();
                        }
                        writer.WriteEndArray(); writer.WriteString("recoveryId", snapshot.RecoveryId); writer.WriteNumber("revision", snapshot.Revision);
                        writer.WritePropertyName("preparedSend"); WriteOperation(writer, snapshot.PreparedSend);
                        // Content1/2 never admitted this property, even null.
                        // Emit exactly the fields accepted by that same version
                        // for both ordinary legacy and preserved-input output.
                        if (snapshot.SchemaVersion >= 3)
                        {
                            writer.WritePropertyName("preparedScheduledSend");
                            if (snapshot.PreparedScheduledSend is { } scheduled)
                            {
                                writer.WriteStartObject(); writer.WritePropertyName("operation"); WriteOperation(writer, scheduled.Operation);
                                writer.WriteNumber("phase", (int)scheduled.Phase);
                                writer.WriteString("accountIncarnationId", scheduled.AccountIncarnationId); writer.WriteEndObject();
                            }
                            else writer.WriteNullValue();
                        }
                        writer.WriteBoolean("isRetired", snapshot.IsRetired);
                        if (snapshot.SchemaVersion is 4 or 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion)
                            writer.WriteBoolean("trackRepliesForPreparedSend", snapshot.TrackRepliesForPreparedSend);
                        writer.WritePropertyName("preparedDraft");
                        if (snapshot.PreparedDraft is { } draft)
                        {
                            writer.WriteStartObject(); writer.WritePropertyName("operation"); WriteOperation(writer, draft.Operation);
                            writer.WriteString("draftFolderId", draft.DraftFolderId); writer.WriteEndObject();
                        }
                        else writer.WriteNullValue();
                        if (snapshot.SchemaVersion == ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion)
                        {
                            writer.WritePropertyName("recipientDefaults");
                            WriteRecipientDefaults(writer, snapshot.RecipientDefaults);
                        }
                        writer.WriteEndObject();
                    }
                    catch (Exception bodyFailure)
                    {
                        attachmentUse?.RecordBodyFailure(bodyFailure);
                        writerOwner.RecordBodyFailure(bodyFailure);
                        throw;
                    }
                }
                // Read the SAME bounded output while its owner is live. No span
                // or backing array escapes; the result leaves only after all
                // original writer, output and attachment-use cleanup returns.
                if (outputKind == SnapshotOutputKind.Compare)
                    return (null, output.ContentEquals(expected), null);
                if (outputKind == SnapshotOutputKind.Digest)
                    return (null, false, output.ContentSha256());
                if (outputKind != SnapshotOutputKind.Bytes) throw Invalid();
                return (output.CopyBytes(returnedBufferOwner), false, null);
            }
            catch (Exception bodyFailure)
            {
                attachmentUse?.RecordBodyFailure(bodyFailure);
                outputOwner.RecordBodyFailure(bodyFailure);
                throw;
            }
        }
        catch (Exception body) { attachmentUse?.RecordBodyFailure(body); throw; }
    }

    internal static byte[] WriteEnvelope(int version, string algorithm, byte[] nonce, byte[] ciphertext, byte[] tag, CancellationToken ct, ProfileDocumentBufferScope? returnedBufferOwner = null)
    {
        using var outputOwner = ProfileDocumentPhysicalScope<CappedOutput>.Acquire(() => new CappedOutput(MaximumEnvelopeBytes, ct));
        var output = outputOwner.Actual;
        try
        {
            using (var writerOwner = ProfileDocumentPhysicalScope<Utf8JsonWriter>.Acquire(() =>
                new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true })))
            {
                var writer = writerOwner.Actual;
                try
                {
                    writer.WriteStartObject(); writer.WriteNumber("schemaVersion", version); writer.WriteString("algorithm", algorithm);
                    writer.WriteBase64String("nonce", nonce); writer.WriteBase64String("ciphertext", ciphertext); writer.WriteBase64String("tag", tag);
                    writer.WriteEndObject();
                }
                catch (Exception bodyFailure)
                {
                    writerOwner.RecordBodyFailure(bodyFailure);
                    throw;
                }
            }
            return output.CopyBytes(returnedBufferOwner);
        }
        catch (Exception bodyFailure)
        {
            outputOwner.RecordBodyFailure(bodyFailure);
            throw;
        }
    }

    private static void WriteOperation(Utf8JsonWriter writer, QueuedMailOperation? op)
    {
        if (op is null) { writer.WriteNullValue(); return; }
        writer.WriteStartObject(); writer.WriteString("id", op.Id); writer.WriteNumber("kind", (int)op.Kind);
        writer.WriteString("accountId", op.AccountId); writer.WriteString("messageId", op.MessageId);
        writer.WriteString("createdAt", op.CreatedAt); writer.WriteString("serializedPayload", op.SerializedPayload);
        writer.WriteNumber("attemptCount", op.AttemptCount);
        Date("lastAttemptAt", op.LastAttemptAt); writer.WriteString("lastError", op.LastError); Date("availableAt", op.AvailableAt);
        Date("replayLeaseExpiresAt", op.ReplayLeaseExpiresAt); writer.WriteBoolean("requiresReview", op.RequiresReview);
        writer.WriteBoolean("hasConflict", op.HasConflict); writer.WriteBoolean("isPaused", op.IsPaused);
        writer.WriteBoolean("isAwaitingUndoWindow", op.IsAwaitingUndoWindow); writer.WriteString("undoPresentationGeneration", op.UndoPresentationGeneration);
        writer.WriteString("queueStatus", op.QueueStatus);
        if (op.UndoWindowSeconds is { } seconds) writer.WriteNumber("undoWindowSeconds", seconds);
        if (op.CreationIdentity is { } identity)
        {
            writer.WritePropertyName("creationIdentity"); writer.WriteStartObject();
            writer.WriteString("accountId", identity.AccountId);
            writer.WriteString("accountIncarnationId", identity.AccountIncarnationId);
            writer.WriteString("providerKind", identity.ProviderKind.ToString());
            writer.WriteString("primaryAddress", identity.PrimaryAddress);
            writer.WriteString("principalIssuer", identity.PrincipalIssuer);
            writer.WriteString("principalSubject", identity.PrincipalSubject);
            writer.WriteString("principalTenantId", identity.PrincipalTenantId);
            writer.WriteString("imapWriterGeneration", identity.ImapWriterGeneration);
            writer.WriteString("imapAuthorityDigest", identity.ImapAuthorityDigest);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        void Date(string name, DateTimeOffset? value) { if (value is { } at) writer.WriteString(name, at); else writer.WriteNull(name); }
    }

    private ref partial struct Parser
    {
        private Utf8JsonReader reader;
        private readonly CancellationToken ct;
        private int tokens;
        private readonly int inputLength;
        private int textCharacters;
        private long attachmentBytes;
        private readonly List<byte[]> owned;
        private readonly ProfileDocumentBufferScope? envelopeBuffers;
        private readonly ComposerRecoveryAttachmentOutput? attachmentOutput;
        private readonly bool allowPreservedInput;
        private readonly ProfileDocumentBufferScope?[] ownedPhysicalParents;
        internal Parser(ReadOnlySpan<byte> bytes, CancellationToken token, ProfileDocumentBufferScope? envelopeBuffers = null, ComposerRecoveryAttachmentOutput? attachmentOutput = null, bool allowPreservedInput = true)
        {
            reader = new(bytes, new JsonReaderOptions { MaxDepth = 16 }); ct = token;
            tokens = 0; inputLength = bytes.Length; textCharacters = 0; attachmentBytes = 0; owned = new List<byte[]>(260);
            this.envelopeBuffers = envelopeBuffers;
            this.attachmentOutput = attachmentOutput;
            this.allowPreservedInput = allowPreservedInput;
            ownedPhysicalParents = envelopeBuffers is null ? [] : new ProfileDocumentBufferScope?[260];
        }
        internal (ComposerRecoverySnapshot? Snapshot, Envelope? Encrypted) Document()
        {
            try
            {
                Next(); Require(JsonTokenType.StartObject);
                int version = 0, payloadVersion = 0; ComposerRecoveryPreservedState? preserved = null; DateTimeOffset at = default; string? from = null, to = null, cc = null, bcc = null, subject = null, body = null;
                string? recoveryId = null, algorithm = null; long revision = 0; bool retired = false, trackReplies = false;
                QueuedMailOperation? send = null; PreparedComposerDraft? draft = null; PreparedScheduledSend? scheduled = null;
                IReadOnlyList<ComposerRecoveryAttachment>? attachments = null;
                ComposerRecipientDefaultsState? recipientDefaults = null;
                byte[]? nonce = null, ciphertext = null, tag = null;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                while (Next() != JsonTokenType.EndObject)
                {
                    var key = Property(seen); Next();
                    switch (key)
                    {
                        case "schemaversion": version = Integer(); break;
                        case "payloadschemaversion": if (!allowPreservedInput) throw Invalid(); payloadVersion = Integer(); break;
                        case "preservedinput": if (!allowPreservedInput) throw Invalid(); preserved = PreservationReference(); break;
                        case "updatedatutc": at = Instant(); break;
                        case "from": from = Text(65536); break;
                        case "to": to = Text(DraftRequestCapture.MaximumTextCharacters); break;
                        case "cc": cc = Text(DraftRequestCapture.MaximumTextCharacters); break;
                        case "bcc": bcc = Text(DraftRequestCapture.MaximumTextCharacters); break;
                        case "subject": subject = Text(65536); break;
                        case "body": body = Text(DraftRequestCapture.MaximumTextCharacters); break;
                        case "attachments": attachments = Attachments(); break;
                        case "recoveryid": recoveryId = OptionalText(4096); break;
                        case "revision": revision = Long(); break;
                        case "preparedsend": send = Operation(); break;
                        case "prepareddraft": draft = Draft(); break;
                        case "preparedscheduledsend": scheduled = ScheduledSend(); break;
                        case "isretired": retired = Boolean(); break;
                        case "trackrepliesforpreparedsend": trackReplies = Boolean(); break;
                        case "recipientdefaults": recipientDefaults = RecipientDefaults(); break;
                        case "algorithm": algorithm = Text(64); break;
                        case "nonce": nonce = Binary(12, envelopeBuffers); break;
                        case "ciphertext": ciphertext = Binary(MaximumPlaintextBytes, envelopeBuffers); break;
                        case "tag": tag = Binary(16, envelopeBuffers); break;
                        default: Skip(); break;
                    }
                }
                if (Read()) throw Invalid();
                if (!IsSupportedDocumentSchemaVersion(version)) throw Invalid();
                var encrypted = seen.Overlaps(new[] { "algorithm", "nonce", "ciphertext", "tag" });
                if (encrypted)
                {
                    if ((version is ComposerPreservedInputContract.MainDocumentSchemaVersion or
                            ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) &&
                        (seen.Count != 5 || !seen.SetEquals(new[] { "schemaversion", "algorithm", "nonce", "ciphertext", "tag" }))) throw Invalid();
                    if (algorithm is null || nonce?.Length != 12 || tag?.Length != 16 || ciphertext is null || ciphertext.Length == 0 ||
                        seen.Overlaps(new[] { "from", "to", "cc", "bcc", "subject", "body", "attachments", "preparedsend", "prepareddraft", "preparedscheduledsend", "recoveryid", "revision", "updatedatutc", "isretired", "trackrepliesforpreparedsend", "payloadschemaversion", "preservedinput", "recipientdefaults" })) throw Invalid();
                    var envelope = envelopeBuffers is null ? new Envelope(version, algorithm, nonce!, ciphertext, tag!)
                        : new Envelope(version, algorithm, nonce!, ciphertext, tag!, envelopeBuffers);
                    owned.Clear(); return (null, envelope);
                }
                if (inputLength > MaximumPlaintextBytes) throw Limit();
                if (version == ComposerPreservedInputContract.MainDocumentSchemaVersion)
                {
                    if (!allowPreservedInput || !seen.Contains("payloadschemaversion") ||
                        !seen.Contains("preservedinput") || preserved is null || !IsSupportedSchemaVersion(payloadVersion)) throw Invalid();
                    var required = new HashSet<string>(StringComparer.Ordinal)
                    {
                        "schemaversion", "payloadschemaversion", "preservedinput", "updatedatutc",
                        "from", "to", "cc", "bcc", "subject", "body", "attachments", "recoveryid",
                        "revision", "preparedsend", "isretired", "prepareddraft"
                    };
                    if (payloadVersion >= 3) required.Add("preparedscheduledsend");
                    if (payloadVersion is 4 or 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) required.Add("trackrepliesforpreparedsend");
                    if (payloadVersion == ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) required.Add("recipientdefaults");
                    if (!seen.SetEquals(required)) throw Invalid();
                    version = payloadVersion;
                }
                else if (seen.Contains("payloadschemaversion") || seen.Contains("preservedinput")) throw Invalid();
                if (version == ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion && preserved is null)
                {
                    var required = new HashSet<string>(StringComparer.Ordinal)
                    {
                        "schemaversion", "updatedatutc", "from", "to", "cc", "bcc", "subject", "body", "attachments",
                        "recoveryid", "revision", "preparedsend", "prepareddraft", "preparedscheduledsend",
                        "isretired", "trackrepliesforpreparedsend", "recipientdefaults"
                    };
                    if (!seen.SetEquals(required)) throw Invalid();
                }
                if ((version == ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) != seen.Contains("recipientdefaults"))
                    throw Invalid();
                if (from is null || to is null || cc is null || bcc is null || subject is null || body is null || attachments is null ||
                    !seen.Contains("updatedatutc") || (version == 1 && draft is not null) ||
                    (version < 3 && (scheduled is not null || seen.Contains("preparedscheduledsend"))) ||
                    (version is 4 or 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) != seen.Contains("trackrepliesforpreparedsend") ||
                    (trackReplies && send is null && scheduled is null) ||
                    (draft is not null && (send is not null || scheduled is not null || attachments.Count != 0)) ||
                    (send is not null && scheduled is not null)) throw Invalid();
                var snapshot = new ComposerRecoverySnapshot(version, at, from, to, cc, bcc, subject, body, attachments,
                    recoveryId, revision, send, retired) { PreparedDraft = draft, PreparedScheduledSend = scheduled,
                    TrackRepliesForPreparedSend = trackReplies, PreservedInput = preserved, RecipientDefaults = recipientDefaults };
                _ = CaptureRecipientDefaults(snapshot, ct);
                ValidatePreservedSnapshot(snapshot, ct);
                attachmentOutput?.RecordProduced(snapshot);
                owned.Clear(); return (snapshot, null);
            }
            catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or FormatException)
            {
                if (envelopeBuffers is null)
                { ct.ThrowIfCancellationRequested(); throw new InvalidDataException("The composer recovery document is malformed and was preserved.", error); }
                var classified = PublicParserFailure(error);
                attachmentOutput?.RecordBodyFailure(classified);
                envelopeBuffers.RecordBodyFailure(classified);
                ExceptionDispatchInfo.Capture(classified).Throw(); throw;
            }
            catch (Exception body) { attachmentOutput?.RecordBodyFailure(body); envelopeBuffers?.RecordBodyFailure(body); throw; }
            finally
            {
                if (envelopeBuffers is null)
                { foreach (var bytes in owned) CryptographicOperations.ZeroMemory(bytes); }
                else
                    for (var i = 0; i < owned.Count; i++)
                    {
                        var actualParent = ownedPhysicalParents[i];
                        if (actualParent is null)
                        {
                            if (attachmentOutput is null) CryptographicOperations.ZeroMemory(owned[i]);
                            // Selected attachments remain in their exact output slots.
                            // The outer actual producer settles before cached cleanup.
                            else attachmentOutput.ReleaseCapturedReturn();
                        }
                        else actualParent.Clear(owned[i]);
                    }
            }
        }
        private ComposerPreservedInputReference LegacyPreservationReference()
        {
            Require(JsonTokenType.StartObject);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int schema = 0, phase = -1; long originalRevision = 0; long? expectedRevision = null;
            string? identity = null, digest = null, originalId = null, expectedId = null, pending = null;
            while (Next() != JsonTokenType.EndObject)
            {
                var key = Property(seen); Next();
                switch (key)
                {
                    case "schemaversion": schema = Integer(); break;
                    case "archiverecordidentity": identity = ReferenceText(32); break;
                    case "pairsha256": digest = ReferenceText(64); break;
                    case "originalrecoveryid": originalId = ReferenceText(4096); break;
                    case "originalrevision": originalRevision = Long(); break;
                    case "expectedarchiverecordidentity": expectedId = reader.TokenType == JsonTokenType.Null ? null : ReferenceText(32); break;
                    case "expectedarchiverevision": expectedRevision = reader.TokenType == JsonTokenType.Null ? null : Long(); break;
                    case "phase": phase = Integer(); break;
                    case "pendingcurrentbase64":
                        if (reader.TokenType != JsonTokenType.Null)
                        {
                            Require(JsonTokenType.String);
                            if (reader.ValueIsEscaped || reader.ValueSpan.Length > ComposerPreservedInputContract.MaximumPendingCurrentBase64Characters) throw Limit();
                            pending = reader.GetString() ?? throw Invalid();
                        }
                        break;
                    default: throw Invalid();
                }
            }
            if (seen.Count != 9 || identity is null || digest is null || originalId is null) throw Invalid();
            var reference = new ComposerPreservedInputReference(schema, identity, digest, originalId,
                originalRevision, expectedId, expectedRevision, (ComposerPreservedInputPhase)phase, pending);
            ComposerPreservedInputContract.ValidateReference(reference, ct);
            return reference;
        }
        private string ReferenceText(int maximum)
        {
            Require(JsonTokenType.String);
            if (reader.ValueSpan.Length > checked(maximum * 6)) throw Limit();
            var value = reader.GetString() ?? throw Invalid();
            Scalar(value, maximum, ct);
            return value; // Capability metadata has its own bound, not the raw-input text budget.
        }
        private IReadOnlyList<ComposerRecoveryAttachment> Attachments()
        {
            Require(JsonTokenType.StartArray); var items = new List<ComposerRecoveryAttachment>();
            while (Next() != JsonTokenType.EndArray)
            {
                if (items.Count == DraftRequestCapture.MaximumAttachments) throw Limit();
                Require(JsonTokenType.StartObject); var seen = new HashSet<string>(StringComparer.Ordinal);
                string? name = null, type = null; byte[]? bytes = null;
                while (Next() != JsonTokenType.EndObject)
                {
                    var key = Property(seen); Next();
                    switch (key)
                    {
                        case "filename": name = Text(4096); break;
                        case "contenttype": type = Text(4096); break;
                        case "content": bytes = Binary((int)Math.Min(DraftRequestCapture.MaximumAttachmentBytes, DraftRequestCapture.MaximumAggregateAttachmentBytes - attachmentBytes)); attachmentBytes += bytes.Length; break;
                        default: Skip(); break;
                    }
                }
                if (name is null || string.IsNullOrWhiteSpace(type) || bytes is null) throw Invalid();
                items.Add(new(name, type, bytes));
            }
            return Array.AsReadOnly(items.ToArray());
        }
        private PreparedComposerDraft? Draft()
        {
            if (reader.TokenType == JsonTokenType.Null) return null;
            Require(JsonTokenType.StartObject); var seen = new HashSet<string>(StringComparer.Ordinal);
            QueuedMailOperation? operation = null; string? folder = null;
            while (Next() != JsonTokenType.EndObject)
            {
                var key = Property(seen); Next();
                if (key == "operation") operation = Operation(); else if (key == "draftfolderid") folder = Text(4096); else Skip();
            }
            if (operation is null || folder is null) throw Invalid();
            Identity(folder); return new(operation, folder);
        }
        private PreparedScheduledSend? ScheduledSend()
        {
            if (reader.TokenType == JsonTokenType.Null) return null;
            Require(JsonTokenType.StartObject); var seen = new HashSet<string>(StringComparer.Ordinal);
            QueuedMailOperation? operation = null; int phase = -1; string? incarnation = null;
            while (Next() != JsonTokenType.EndObject)
            {
                var key = Property(seen); Next();
                if (key == "operation") operation = Operation(); else if (key == "phase") phase = Integer();
                else if (key == "accountincarnationid") incarnation = Text(4096); else Skip();
            }
            if (operation is null || phase is < 0 or > 1 || incarnation is null) throw Invalid();
            Identity(incarnation); return new PreparedScheduledSend(operation, (ScheduledSendPhase)phase, incarnation);
        }
        private QueuedMailOperation? Operation()
        {
            if (reader.TokenType == JsonTokenType.Null) return null;
            Require(JsonTokenType.StartObject); var seen = new HashSet<string>(StringComparer.Ordinal);
            string? id = null, account = null, message = null, payload = null, error = null, generation = null;
            string queue = "pending"; int kind = -1, attempt = 0; DateTimeOffset created = default;
            QueueCreationIdentity? creationIdentity = null; int? undoWindowSeconds = null;
            DateTimeOffset? last = null, available = null, lease = null; bool review = false, conflict = false, paused = false, undo = false;
            while (Next() != JsonTokenType.EndObject)
            {
                var key = Property(seen); Next();
                switch (key)
                {
                    case "id": id = Text(4096); break; case "kind": kind = Integer(); break;
                    case "accountid": account = Text(4096); break; case "messageid": message = OptionalText(4096); break;
                    case "createdat": created = Instant(); break;
                    case "serializedpayload": payload = Text(DraftRequestCapture.MaximumJsonBytes, payload: true); break;
                    case "attemptcount": attempt = Integer(); break; case "lastattemptat": last = OptionalInstant(); break;
                    case "lasterror": error = OptionalText(4096); break; case "availableat": available = OptionalInstant(); break;
                    case "replayleaseexpiresat": lease = OptionalInstant(); break; case "requiresreview": review = Boolean(); break;
                    case "hasconflict": conflict = Boolean(); break; case "ispaused": paused = Boolean(); break;
                    case "isawaitingundowindow": undo = Boolean(); break; case "undopresentationgeneration": generation = OptionalText(4096); break;
                    case "queuestatus": queue = Text(4096); break;
                    case "undowindowseconds": undoWindowSeconds = Integer(); break;
                    case "creationidentity": creationIdentity = ReadCreationIdentity(); break;
                    default: Skip(); break;
                }
            }
            if (id is null || account is null || payload is null || kind < 0 || !seen.Contains("createdat")) throw Invalid();
            var operation = new QueuedMailOperation(id, (MessageOperationKind)kind, account, message, created, payload, attempt,
                last, error, available, lease, review, conflict, paused, undo, generation, queue)
            { CreationIdentity = creationIdentity, UndoWindowSeconds = undoWindowSeconds };
            ValidateOperation(operation, ct); return operation;
        }
        private QueueCreationIdentity? ReadCreationIdentity()
        {
            if (reader.TokenType == JsonTokenType.Null) return null;
            Require(JsonTokenType.StartObject); var seen = new HashSet<string>(StringComparer.Ordinal);
            string? account = null, incarnation = null, provider = null, address = null;
            string? issuer = null, subject = null, tenant = null, generation = null, digest = null;
            while (Next() != JsonTokenType.EndObject)
            {
                var key = Property(seen); Next();
                switch (key)
                {
                    case "accountid": account = Text(4096); break;
                    case "accountincarnationid": incarnation = Text(4096); break;
                    case "providerkind": provider = Text(64); break;
                    case "primaryaddress": address = Text(4096); break;
                    case "principalissuer": issuer = OptionalText(4096); break;
                    case "principalsubject": subject = OptionalText(4096); break;
                    case "principaltenantid": tenant = OptionalText(4096); break;
                    case "imapwritergeneration": generation = OptionalText(4096); break;
                    case "imapauthoritydigest": digest = OptionalText(4096); break;
                    default: throw Invalid();
                }
            }
            if (account is null || incarnation is null || provider is null || address is null ||
                !Enum.TryParse<MailProviderKind>(provider, ignoreCase: false, out var kind) ||
                !Enum.IsDefined(kind) || kind.ToString() != provider) throw Invalid();
            return new QueueCreationIdentity(account, incarnation, kind, address,
                issuer, subject, tenant, generation, digest);
        }
        private string Property(HashSet<string> seen)
        {
            Require(JsonTokenType.PropertyName); var name = Text(256, property: true).ToLowerInvariant();
            if (!seen.Add(name)) throw Invalid(); return name;
        }
        private string? OptionalText(int cap) => reader.TokenType == JsonTokenType.Null ? null : Text(cap);
        private string Text(int cap, bool payload = false, bool property = false)
        {
            using var temporary = ProfileDocumentBufferScope.ReserveOptional();
            if (temporary is not null)
            {
                try { return TextWithOwnedScratch(cap, payload, property, temporary); }
                catch (Exception body) { temporary.RecordBodyFailure(body); throw; }
            }

            Require(property ? JsonTokenType.PropertyName : JsonTokenType.String);
            var byteCap = payload ? DraftRequestCapture.MaximumJsonBytes : checked(cap * 4);
            var scratch = new byte[Math.Min(reader.ValueSpan.Length, byteCap)];
            try
            {
                var count = reader.CopyString(scratch);
                var value = Utf8.GetString(scratch.AsSpan(0, count));
                if (value.Length > cap) throw Limit();
                if (!payload && !property)
                {
                    if (value.Length > DraftRequestCapture.MaximumTextCharacters - textCharacters) throw Limit();
                    textCharacters += value.Length;
                }
                return value;
            }
            finally { CryptographicOperations.ZeroMemory(scratch); }
        }
        private byte[] Binary(int cap, ProfileDocumentBufferScope? returnedBufferOwner = null)
        {
            using var temporary = ProfileDocumentBufferScope.ReserveOptional();
            if (temporary is not null)
            {
                try { return BinaryWithOwnedScratch(cap, returnedBufferOwner, temporary); }
                catch (Exception body) { temporary.RecordBodyFailure(body); throw; }
            }

            Require(JsonTokenType.String);
            var encodedCap = checked(((cap + 2) / 3) * 4);
            var scratch = new byte[Math.Min(reader.ValueSpan.Length, encodedCap)];
            try
            {
                var count = reader.CopyString(scratch);
                var source = scratch.AsSpan(0, count);
                if (count % 4 != 0) throw Invalid();
                var padding = count == 0 ? 0 : source[^1] != '=' ? 0 : count > 1 && source[^2] == '=' ? 2 : 1;
                for (var i = 0; i < count - padding; i++)
                {
                    if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                    if (Base64Value(source[i]) < 0) throw Invalid();
                }
                if (padding > 0 && (count < 4 || (padding == 2 ? (Base64Value(source[^3]) & 15) != 0 : (Base64Value(source[^2]) & 3) != 0))) throw Invalid();
                var size = checked(count / 4 * 3 - padding);
                if (size > cap) throw Limit();
                var result = new byte[size]; owned.Add(result);
                if (Base64.DecodeFromUtf8(source, result, out var consumed, out var written) != OperationStatus.Done || consumed != count || written != size) throw Invalid();
                ct.ThrowIfCancellationRequested(); return result;
            }
            finally { CryptographicOperations.ZeroMemory(scratch); }
        }

        private string TextWithOwnedScratch(int cap, bool payload, bool property, ProfileDocumentBufferScope temporary)
        {
            Require(property ? JsonTokenType.PropertyName : JsonTokenType.String);
            var byteCap = payload ? DraftRequestCapture.MaximumJsonBytes : checked(cap * 4);
            var scratchLength = Math.Min(reader.ValueSpan.Length, byteCap);
            var scratch = temporary.Produce(() => new byte[scratchLength]);
            try
            {
                var count = reader.CopyString(scratch);
                var value = Utf8.GetString(scratch.AsSpan(0, count));
                if (value.Length > cap) throw Limit();
                if (!payload && !property)
                {
                    if (value.Length > DraftRequestCapture.MaximumTextCharacters - textCharacters) throw Limit();
                    textCharacters += value.Length;
                }
                return value;
            }
            catch (Exception body)
            {
                var classified = PublicParserFailure(body);
                temporary.RecordBodyFailure(classified);
                throw; // Successful scratch retirement keeps Document's original later cancellation check.
            }
            finally { temporary.Clear(scratch); }
        }

        private byte[] BinaryWithOwnedScratch(int cap, ProfileDocumentBufferScope? returnedBufferOwner, ProfileDocumentBufferScope temporary)
        {
            Require(JsonTokenType.String);
            var encodedCap = checked(((cap + 2) / 3) * 4);
            var scratchLength = Math.Min(reader.ValueSpan.Length, encodedCap);
            var scratch = temporary.Produce(() => new byte[scratchLength]);
            try
            {
                var count = reader.CopyString(scratch);
                var source = scratch.AsSpan(0, count);
                if (count % 4 != 0) throw Invalid();
                var padding = count == 0 ? 0 : source[^1] != '=' ? 0 : count > 1 && source[^2] == '=' ? 2 : 1;
                for (var i = 0; i < count - padding; i++)
                {
                    if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                    if (Base64Value(source[i]) < 0) throw Invalid();
                }
                if (padding > 0 && (count < 4 || (padding == 2 ? (Base64Value(source[^3]) & 15) != 0 : (Base64Value(source[^2]) & 3) != 0))) throw Invalid();
                var size = checked(count / 4 * 3 - padding);
                if (size > cap) throw Limit();
                var result = returnedBufferOwner is null
                    ? attachmentOutput is null ? new byte[size] : attachmentOutput.Allocate(size)
                    : returnedBufferOwner.Produce(() => new byte[size]);
                if (ownedPhysicalParents.Length != 0) ownedPhysicalParents[owned.Count] = returnedBufferOwner;
                owned.Add(result);
                if (Base64.DecodeFromUtf8(source, result, out var consumed, out var written) != OperationStatus.Done || consumed != count || written != size) throw Invalid();
                ct.ThrowIfCancellationRequested(); return result;
            }
            catch (Exception body)
            {
                var classified = PublicParserFailure(body);
                temporary.RecordBodyFailure(classified);
                throw; // Successful scratch retirement keeps Document's original later cancellation check.
            }
            finally { temporary.Clear(scratch); }
        }
        private Exception PublicParserFailure(Exception error)
        {
            // Classify the actual outward A before any cached scratch/array zero B.
            // This is the same mapping used by the original Document catch.
            try
            {
                if (error is JsonException or ArgumentException or InvalidOperationException or FormatException)
                {
                    ct.ThrowIfCancellationRequested();
                    return new InvalidDataException("The composer recovery document is malformed and was preserved.", error);
                }
                return error;
            }
            catch (Exception classificationFailure)
            {
                // Cancellation or failure producing the wrapper is itself the
                // original public A and must also precede physical cleanup.
                return classificationFailure;
            }
        }
        private static int Base64Value(byte b) => b is >= (byte)'A' and <= (byte)'Z' ? b - 'A' :
            b is >= (byte)'a' and <= (byte)'z' ? b - 'a' + 26 : b is >= (byte)'0' and <= (byte)'9' ? b - '0' + 52 : b == '+' ? 62 : b == '/' ? 63 : -1;
        private DateTimeOffset? OptionalInstant() => reader.TokenType == JsonTokenType.Null ? null : Instant();
        private DateTimeOffset Instant()
        {
            Require(JsonTokenType.String); if (reader.ValueSpan.Length > 384 || !reader.TryGetDateTimeOffset(out var value)) throw Invalid(); return value;
        }
        private int Integer() { var value = Long(); return value is >= int.MinValue and <= int.MaxValue ? (int)value : throw Invalid(); }
        private long Long() { Require(JsonTokenType.Number); return reader.TryGetInt64(out var value) ? value : throw Invalid(); }
        private bool Boolean() => reader.TokenType switch { JsonTokenType.True => true, JsonTokenType.False => false, _ => throw Invalid() };
        private bool Read() { ct.ThrowIfCancellationRequested(); if (++tokens > MaximumTokens) throw Limit(); return reader.Read(); }
        private JsonTokenType Next() => Read() ? reader.TokenType : throw Invalid();
        private void Require(JsonTokenType type) { if (reader.TokenType != type) throw Invalid(); }
        private void Skip()
        {
            if (reader.TokenType is not (JsonTokenType.StartArray or JsonTokenType.StartObject)) return;
            var depth = reader.CurrentDepth;
            while (true)
            {
                var type = Next();
                if (reader.CurrentDepth == depth && (type is JsonTokenType.EndArray or JsonTokenType.EndObject)) return;
            }
        }
    }

    internal sealed class CappedOutput(int maximum, CancellationToken ct) : Stream
    {
        private byte[] buffer = [];
        private readonly ProfileDocumentBufferScope? actualBuffers = ProfileDocumentBufferScope.ReserveOptional();
        private int length;
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => length; public override long Position { get => length; set => throw new NotSupportedException(); }
        public override void Flush() => ct.ThrowIfCancellationRequested();
        public override void Write(byte[] value, int offset, int count) => Write(value.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> value)
        {
            if (actualBuffers is not null)
            {
                try { WriteWithOwnedBuffers(value, actualBuffers); return; }
                catch (Exception body) { actualBuffers.RecordBodyFailure(body); throw; }
            }

            ct.ThrowIfCancellationRequested(); if (value.Length > maximum - length) throw Limit();
            var required = length + value.Length;
            if (required > buffer.Length)
            {
                var next = new byte[Math.Min(maximum, Math.Max(required, Math.Max(4096, buffer.Length * 2)))];
                buffer.AsSpan(0, length).CopyTo(next); CryptographicOperations.ZeroMemory(buffer); buffer = next;
            }
            value.CopyTo(buffer.AsSpan(length)); length = required;
        }
        private void WriteWithOwnedBuffers(ReadOnlySpan<byte> value, ProfileDocumentBufferScope actualBuffers)
        {
            ct.ThrowIfCancellationRequested(); if (value.Length > maximum - length) throw Limit();
            var required = length + value.Length;
            if (required > buffer.Length)
            {
                var capacity = Math.Min(maximum, Math.Max(required, Math.Max(4096, buffer.Length * 2)));
                var next = actualBuffers.Produce(() => new byte[capacity]);
                buffer.AsSpan(0, length).CopyTo(next);
                if (buffer.Length != 0) actualBuffers.Clear(buffer);
                else CryptographicOperations.ZeroMemory(buffer); // immutable empty initial buffer
                buffer = next;
            }
            value.CopyTo(buffer.AsSpan(length)); length = required;
        }
        internal bool ContentEquals(ReadOnlySpan<byte> expected) =>
            buffer.AsSpan(0, length).SequenceEqual(expected);
        internal string ContentSha256()
        {
            ct.ThrowIfCancellationRequested();
            return ManagedDigest(buffer.AsSpan(0, length));
        }
        internal byte[] CopyBytes(ProfileDocumentBufferScope? returnedBufferOwner = null)
        {
            if (actualBuffers is not null && returnedBufferOwner is null)
                throw new InvalidOperationException("The selected recovery output has no actual receiving buffer owner.");
            return returnedBufferOwner is null ? buffer.AsSpan(0, length).ToArray()
                : returnedBufferOwner.Produce(() => buffer.AsSpan(0, length).ToArray());
        }
        protected override void Dispose(bool disposing)
        {
            if (actualBuffers is not null)
            {
                actualBuffers.Dispose(); // zero/close through the exact cached inner physical owner
                buffer = []; length = 0; base.Dispose(disposing); return;
            }
            CryptographicOperations.ZeroMemory(buffer); buffer = []; length = 0; base.Dispose(disposing);
        }
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
    private static InvalidDataException Invalid() => new("Composer recovery is malformed or unsupported; the original record was preserved.");
    private static InvalidDataException Limit() => new("Composer recovery exceeds its admitted limits; the original record was preserved.");
    private static async Task<byte[]> ReadFileAsyncWithOwnedBuffers(
        string path, CancellationToken ct, ProfileDocumentBufferScope returnedBufferOwner,
        ProfileDocumentBufferScope temporary)
    {
        using var outputOwner = ProfileDocumentPhysicalScope<CappedOutput>.Acquire(() => new CappedOutput(MaximumEnvelopeBytes, ct));
        var output = outputOwner.Actual;
        try
        {
            var chunk = temporary.Produce(() => new byte[64 * 1024]);
            ProfileDocumentPhysicalScope<FileStream>? inputOwner = null;
            Exception? primary = null;
            try
            {
                inputOwner = ProfileDocumentPhysicalScope<FileStream>.Acquire(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
                var input = inputOwner.Actual;
                while (true)
                {
                    var count = await input.ReadAsync(chunk, ct);
                    if (count == 0) break;
                    output.Write(chunk.AsSpan(0, count));
                }
            }
            catch (Exception error)
            {
                primary = error;
                temporary.RecordBodyFailure(error);
                inputOwner?.RecordBodyFailure(error);
                throw;
            }
            finally
            {
                temporary.Clear(chunk);
                if (inputOwner is not null)
                    try { await inputOwner.DisposeAsync(); }
                    catch (Exception error) { if (primary is null) ExceptionDispatchInfo.Capture(error).Throw(); }
            }
            ct.ThrowIfCancellationRequested();
            return output.CopyBytes(returnedBufferOwner);
        }
        catch (Exception bodyFailure)
        {
            outputOwner.RecordBodyFailure(bodyFailure);
            throw;
        }
    }

}
