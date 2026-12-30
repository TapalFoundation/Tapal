using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Tapal.Core.Domain;

/// <summary>
/// Single-consumer local-draft capture. Capture before the first caller await;
/// dispose after serializing the original intent. Do not mutate inputs during
/// Capture or overlap Serialize/Dispose calls. Owned attachment arrays are
/// never exposed. This is payload admission, not address/send-readiness validation.
/// </summary>
public sealed class DraftRequestCapture : IDisposable
{
    public const int MaximumJsonBytes = 64 * 1024 * 1024;
    public const int MaximumTextCharacters = 4 * 1024 * 1024;
    public const int MaximumAttachmentBytes = 25 * 1024 * 1024;
    public const int MaximumAggregateAttachmentBytes = 32 * 1024 * 1024;
    public const int MaximumAttachments = 256;
    public const int MaximumRecipients = 1024;
    public const int MaximumReferenceCharacters = 4096;
    public const int MaximumOrdinaryCharacters = 65536;

    private readonly SendMailRequest request;
    private readonly int textCharacters;
    private bool disposed;

    private DraftRequestCapture(SendMailRequest request, int textCharacters)
    {
        this.request = request;
        this.textCharacters = textCharacters;
    }

    public string Subject => request.Subject;

    public static DraftRequestCapture Capture(SendMailRequest source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        var textCharacters = 0;
        var recipientCount = 0;
        var from = Text(source.From, MaximumOrdinaryCharacters);
        var subject = Text(source.Subject, MaximumOrdinaryCharacters);
        var plain = Text(source.PlainTextBody, MaximumTextCharacters);
        var html = source.HtmlBody is null ? null : Text(source.HtmlBody, MaximumTextCharacters);
        var clientId = source.ClientOperationId is null ? null : Text(source.ClientOperationId, MaximumOrdinaryCharacters);
        var to = Addresses(source.To);
        var cc = Addresses(source.Cc);
        var bcc = Addresses(source.Bcc);
        if (source.Attachments is null) throw Malformed();
        var count = source.Attachments.Count;
        if (count is < 0 or > MaximumAttachments) throw Limit();
        // Admit all metadata and lengths before any attachment clone. Strings
        // are immutable; the second pass copies only these captured array refs.
        var original = new RemoteAttachment[count];
        var aggregate = 0;
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attachment = source.Attachments[index];
            if (attachment is null || attachment.Content is null) throw Malformed();
            var name = Text(attachment.FileName, MaximumReferenceCharacters);
            var mediaType = Text(attachment.ContentType, MaximumReferenceCharacters);
            if (string.IsNullOrWhiteSpace(mediaType)) throw Malformed();
            if (attachment.Content.Length > MaximumAttachmentBytes ||
                attachment.Content.Length > MaximumAggregateAttachmentBytes - aggregate) throw Limit();
            aggregate += attachment.Content.Length;
            original[index] = new(name, mediaType, attachment.Content);
        }
        if (source.Attachments.Count != count) throw Malformed();
        var owned = new RemoteAttachment[count];
        var buffers = new byte[count][];
        var transferred = false;
        try
        {
            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attachment = original[index];
                var bytes = new byte[attachment.Content.Length];
                buffers[index] = bytes;
                attachment.Content.AsSpan().CopyTo(bytes);
                cancellationToken.ThrowIfCancellationRequested();
                owned[index] = new(attachment.FileName, attachment.ContentType, bytes);
            }
            var result = new DraftRequestCapture(new(from, to, cc, bcc, subject, plain, html,
                Array.AsReadOnly(owned), clientId), textCharacters);
            cancellationToken.ThrowIfCancellationRequested();
            transferred = true;
            return result;
        }
        finally
        {
            if (!transferred)
                foreach (var bytes in buffers)
                    if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }

        string Text(string? value, int maximum)
        {
            ValidateText(value, maximum, cancellationToken);
            if (value!.Length > MaximumTextCharacters - textCharacters) throw Limit();
            textCharacters += value.Length;
            return value;
        }

        IReadOnlyList<string> Addresses(IReadOnlyList<string>? values)
        {
            if (values is null) throw Malformed();
            var length = values.Count;
            if (length < 0 || length > MaximumRecipients - recipientCount) throw Limit();
            recipientCount += length;
            var result = new string[length];
            for (var index = 0; index < length; index++) result[index] = Text(values[index], MaximumReferenceCharacters);
            if (values.Count != length) throw Malformed();
            return Array.AsReadOnly(result);
        }
    }

    /// <summary>
    /// Produces the existing generated provider-neutral JSON representation.
    /// The retained UTF8 output is capped before each write; all owned UTF8
    /// buffers are cleared. The returned immutable string cannot be zeroed.
    /// Serializer scratch and caller input are not a total-process heap bound.
    /// </summary>
    public string Serialize(string draftsFolderProviderPath, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ValidateText(draftsFolderProviderPath, MaximumReferenceCharacters, cancellationToken);
        if (string.IsNullOrWhiteSpace(draftsFolderProviderPath)) throw Malformed();
        if (draftsFolderProviderPath.Length > MaximumTextCharacters - textCharacters) throw Limit();
        using var output = new BoundedJsonOutput(cancellationToken);
        JsonSerializer.Serialize(output, new SaveDraftOperation(request, draftsFolderProviderPath),
            DomainJsonSerializerContext.Default.SaveDraftOperation);
        cancellationToken.ThrowIfCancellationRequested();
        var result = output.ReadString();
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    /// <summary>
    /// Produces the existing provider-neutral Send JSON from the same privately
    /// captured request. The bounded output and owned-byte disposal rules match
    /// local draft serialization; no send or queue effect occurs here.
    /// </summary>
    public string SerializeSend(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        using var output = new BoundedJsonOutput(cancellationToken);
        JsonSerializer.Serialize(output, request, DomainJsonSerializerContext.Default.SendMailRequest);
        cancellationToken.ThrowIfCancellationRequested();
        var result = output.ReadString();
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var attachment in request.Attachments) CryptographicOperations.ZeroMemory(attachment.Content);
    }

    private static void ValidateText(string? value, int maximum, CancellationToken token)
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

    private sealed class BoundedJsonOutput(CancellationToken token) : Stream
    {
        private byte[] buffer = [];
        private int length;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => length;
        public override long Position { get => length; set => throw new NotSupportedException(); }
        public override void Flush() => token.ThrowIfCancellationRequested();
        public override void Write(byte[] bytes, int offset, int count) => Write(bytes.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> bytes)
        {
            token.ThrowIfCancellationRequested();
            if (bytes.Length > MaximumJsonBytes - length) throw Limit();
            var required = length + bytes.Length;
            if (required > buffer.Length)
            {
                var capacity = Math.Min(MaximumJsonBytes, Math.Max(required, Math.Max(4096, buffer.Length * 2)));
                var replacement = new byte[capacity];
                buffer.AsSpan(0, length).CopyTo(replacement);
                CryptographicOperations.ZeroMemory(buffer);
                buffer = replacement;
            }
            bytes.CopyTo(buffer.AsSpan(length));
            length = required;
        }
        public string ReadString() => new UTF8Encoding(false, true).GetString(buffer.AsSpan(0, length));
        protected override void Dispose(bool disposing)
        {
            CryptographicOperations.ZeroMemory(buffer);
            buffer = [];
            length = 0;
            base.Dispose(disposing);
        }
        public override int Read(byte[] bytes, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
