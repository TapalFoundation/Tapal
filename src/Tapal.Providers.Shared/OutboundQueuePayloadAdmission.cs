using System.Security.Cryptography;
using System.Text.Json;
using Tapal.Core.Domain;

namespace Tapal.Providers.Shared;

// Linked into the three mail-provider projects. A queue payload must serialize
// from private, bounded attachment bytes rather than caller-owned mutable arrays.
internal static class OutboundQueuePayloadAdmission
{
    internal readonly record struct AttachmentFields(
        string? Id, string? FileName, string? ContentType, byte[]? Content);

    internal sealed class Lists<TAttachment> : IDisposable where TAttachment : class
    {
        private readonly byte[][] ownedContents;
        private bool disposed;

        internal Lists(string[] to, string[] cc, string[] bcc,
            TAttachment[] attachments, byte[][] ownedContents)
        {
            To = to;
            Cc = cc;
            Bcc = bcc;
            Attachments = attachments;
            this.ownedContents = ownedContents;
        }

        internal string[] To { get; }
        internal string[] Cc { get; }
        internal string[] Bcc { get; }
        internal TAttachment[] Attachments { get; }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            foreach (var content in ownedContents)
                CryptographicOperations.ZeroMemory(content);
        }
    }

    internal static void AdmitAccountId(string? accountId, CancellationToken token)
    {
        ValidateScalar(accountId, DraftRequestCapture.MaximumReferenceCharacters, token);
        if (string.IsNullOrWhiteSpace(accountId)) throw Malformed();
    }

    internal static Lists<TAttachment> Capture<TAttachment>(
        string? from, IReadOnlyList<string>? to, IReadOnlyList<string>? cc,
        IReadOnlyList<string>? bcc, string? subject, string? plainTextBody,
        string? htmlBody, string? clientOperationId,
        IReadOnlyList<TAttachment>? attachments,
        Func<TAttachment, AttachmentFields> describeAttachment,
        Func<AttachmentFields, TAttachment> createAttachment,
        bool requireAttachmentId, string? draftsFolderProviderPath,
        bool requireDraftsFolder, CancellationToken token)
        where TAttachment : class
    {
        ArgumentNullException.ThrowIfNull(describeAttachment);
        ArgumentNullException.ThrowIfNull(createAttachment);
        token.ThrowIfCancellationRequested();
        var textCharacters = 0;
        var recipientCount = 0;
        var attachmentBytes = 0;
        // This exceeds the fixed punctuation/property-name cost of all three
        // current DTOs, including one comma/bracket per recipient and every
        // attachment member. Text and base64 values are counted separately.
        long maximumEncodedBytes = 4096;

        Text(from, DraftRequestCapture.MaximumOrdinaryCharacters);
        Text(subject, DraftRequestCapture.MaximumOrdinaryCharacters);
        Text(plainTextBody, DraftRequestCapture.MaximumTextCharacters);
        if (htmlBody is not null) Text(htmlBody, DraftRequestCapture.MaximumTextCharacters);
        if (clientOperationId is not null)
            Text(clientOperationId, DraftRequestCapture.MaximumOrdinaryCharacters);
        if (requireDraftsFolder)
        {
            Text(draftsFolderProviderPath, DraftRequestCapture.MaximumReferenceCharacters);
            if (string.IsNullOrWhiteSpace(draftsFolderProviderPath)) throw Malformed();
        }

        var capturedTo = Addresses(to);
        var capturedCc = Addresses(cc);
        var capturedBcc = Addresses(bcc);
        if (attachments is null) throw Malformed();
        var count = attachments.Count;
        if (count is < 0 or > DraftRequestCapture.MaximumAttachments) throw Limit();
        maximumEncodedBytes += count * 512L;
        if (maximumEncodedBytes > DraftRequestCapture.MaximumJsonBytes) throw Limit();
        var capturedFields = new AttachmentFields[count];
        for (var index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            var attachment = attachments[index];
            if (attachment is null) throw Malformed();
            var fields = describeAttachment(attachment);
            if (requireAttachmentId) Text(fields.Id, DraftRequestCapture.MaximumReferenceCharacters);
            Text(fields.FileName, DraftRequestCapture.MaximumReferenceCharacters);
            Text(fields.ContentType, DraftRequestCapture.MaximumReferenceCharacters);
            if (string.IsNullOrWhiteSpace(fields.ContentType) || fields.Content is null) throw Malformed();
            var byteCount = fields.Content.Length;
            if (byteCount > DraftRequestCapture.MaximumAttachmentBytes ||
                byteCount > DraftRequestCapture.MaximumAggregateAttachmentBytes - attachmentBytes) throw Limit();
            attachmentBytes += byteCount;
            maximumEncodedBytes += 4L * ((byteCount + 2L) / 3) + 2;
            if (maximumEncodedBytes > DraftRequestCapture.MaximumJsonBytes) throw Limit();
            capturedFields[index] = fields;
        }
        if (attachments.Count != count) throw Malformed();
        token.ThrowIfCancellationRequested();
        var capturedAttachments = new TAttachment[count];
        var ownedContents = new byte[count][];
        var transferred = false;
        try
        {
            for (var index = 0; index < count; index++)
            {
                token.ThrowIfCancellationRequested();
                var fields = capturedFields[index];
                var source = fields.Content!;
                var content = new byte[source.Length];
                ownedContents[index] = content;
                source.AsSpan().CopyTo(content);
                token.ThrowIfCancellationRequested();
                capturedAttachments[index] = createAttachment(fields with { Content = content }) ?? throw Malformed();
            }
            token.ThrowIfCancellationRequested();
            var result = new Lists<TAttachment>(capturedTo, capturedCc, capturedBcc, capturedAttachments, ownedContents);
            transferred = true;
            return result;
        }
        finally
        {
            if (!transferred)
                foreach (var content in ownedContents)
                    if (content is not null) CryptographicOperations.ZeroMemory(content);
        }

        string[] Addresses(IReadOnlyList<string>? values)
        {
            if (values is null) throw Malformed();
            var length = values.Count;
            if (length < 0 || length > DraftRequestCapture.MaximumRecipients - recipientCount) throw Limit();
            recipientCount += length;
            maximumEncodedBytes += length * 32L;
            if (maximumEncodedBytes > DraftRequestCapture.MaximumJsonBytes) throw Limit();
            var result = new string[length];
            for (var index = 0; index < length; index++)
            {
                token.ThrowIfCancellationRequested();
                var address = values[index];
                Text(address, DraftRequestCapture.MaximumReferenceCharacters);
                result[index] = address;
            }
            if (values.Count != length) throw Malformed();
            return result;
        }

        void Text(string? value, int maximum)
        {
            ValidateScalar(value, maximum, token);
            if (value!.Length > DraftRequestCapture.MaximumTextCharacters - textCharacters) throw Limit();
            textCharacters += value.Length;
            // JsonEncodedText uses the same default JSON encoder as these
            // generated contracts. The +2 accounts for value quotes.
            maximumEncodedBytes += JsonEncodedText.Encode(value).EncodedUtf8Bytes.Length + 2L;
            if (maximumEncodedBytes > DraftRequestCapture.MaximumJsonBytes) throw Limit();
            token.ThrowIfCancellationRequested();
        }
    }

    internal static void VerifySerializedLength(string json, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (json.Length > DraftRequestCapture.MaximumJsonBytes ||
            System.Text.Encoding.UTF8.GetByteCount(json) > DraftRequestCapture.MaximumJsonBytes)
            throw Limit();
        token.ThrowIfCancellationRequested();
    }

    private static void ValidateScalar(string? value, int maximum, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (value is null) throw Malformed();
        if (value.Length > maximum) throw Limit();
        for (var index = 0; index < value.Length; index++)
        {
            if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
            var character = value[index];
            if (char.IsLowSurrogate(character) || char.IsHighSurrogate(character) &&
                (++index >= value.Length || !char.IsLowSurrogate(value[index]))) throw Malformed();
        }
    }

    private static InvalidOperationException Malformed() =>
        new("The outgoing mail payload is malformed or uses an unsupported representation. No operation was created.");
    private static InvalidOperationException Limit() =>
        new("The outgoing mail request exceeds the local payload limits. No operation was created.");
}
