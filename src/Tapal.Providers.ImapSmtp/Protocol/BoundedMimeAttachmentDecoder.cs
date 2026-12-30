using System.Security.Cryptography;
using MimePart = MimeKit.MimePart;
using Tapal.Core.Domain;

namespace Tapal.Providers.ImapSmtp.Protocol;

internal static class BoundedMimeAttachmentDecoder
{
    internal static byte[] Decode(MimePart part, int maximumBytes, CancellationToken cancellationToken)
    {
        Validate(part, maximumBytes, cancellationToken);
        if (part.Content is null) return [];

        using var output = new BoundedOutput(maximumBytes, cancellationToken);
        part.Content.DecodeTo(output);
        return output.CopyBytes();
    }

    internal static async Task<byte[]> DecodeAsync(MimePart part, int maximumBytes, CancellationToken cancellationToken)
    {
        Validate(part, maximumBytes, cancellationToken);
        if (part.Content is null) return [];

        using var output = new BoundedOutput(maximumBytes, cancellationToken);
        await part.Content.DecodeToAsync(output, cancellationToken).ConfigureAwait(false);
        return output.CopyBytes();
    }

    private static void Validate(MimePart part, int maximumBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumBytes, ProviderContentPayloadLimits.MaximumAttachmentBytes);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private sealed class BoundedOutput(int maximumBytes, CancellationToken cancellationToken) : Stream
    {
        private byte[] buffer = [];
        private int length;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => length;
        public override long Position
        {
            get => length;
            set => throw new NotSupportedException();
        }

        public override void Flush() => cancellationToken.ThrowIfCancellationRequested();

        public override void Write(byte[] bytes, int offset, int count) =>
            Write(bytes.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> bytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bytes.Length > maximumBytes - length)
                throw new InvalidDataException("The decoded MIME attachment exceeds its admitted byte limit.");
            var required = length + bytes.Length;
            if (required > buffer.Length)
            {
                var capacity = Math.Min(maximumBytes,
                    Math.Max(required, Math.Max(4096, buffer.Length * 2)));
                var replacement = new byte[capacity];
                buffer.AsSpan(0, length).CopyTo(replacement);
                CryptographicOperations.ZeroMemory(buffer);
                buffer = replacement;
            }
            bytes.CopyTo(buffer.AsSpan(length));
            length = required;
        }

        public override Task WriteAsync(byte[] bytes, int offset, int count, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Write(bytes, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Write(bytes.Span);
            return ValueTask.CompletedTask;
        }

        public override void WriteByte(byte value)
        {
            Span<byte> one = stackalloc byte[1];
            one[0] = value;
            Write(one);
        }

        internal byte[] CopyBytes()
        {
            cancellationToken.ThrowIfCancellationRequested();
            var copy = new byte[length];
            buffer.AsSpan(0, length).CopyTo(copy);
            if (!cancellationToken.IsCancellationRequested) return copy;
            CryptographicOperations.ZeroMemory(copy);
            throw new OperationCanceledException(cancellationToken);
        }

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
