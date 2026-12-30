using System.Net;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Domain;
using Tapal.Providers.Shared;

namespace Tapal.Providers.Gmail;

public sealed partial class GmailHttpApiClient : IGmailRawMimeClient
{
    private const int GmailRawJsonMaximumBytes = 96 * 1024 * 1024;
    private const int GmailRawJsonMaximumTokens = 65536;
    private static readonly UTF8Encoding GmailRawUtf8 = new(false, true);

    public Task<GmailRawMimeContent> GetRawMimeAsync(GmailAccountSettings settings, string accessToken,
        string messageId, CancellationToken cancellationToken)
        => GetRawMimeBoundedAsync(settings, accessToken, messageId,
            GmailRawMimeContent.MaximumRawBytes, GmailRawJsonMaximumBytes, cancellationToken);

    private Task<GmailRawMimeContent> GetFallbackRawMimeAsync(GmailAccountSettings settings,
        string accessToken, string messageId, CancellationToken cancellationToken)
    {
        const int envelopeOverheadBytes = 64 * 1024;
        var maximumRawBytes = ProviderOperationFallbackFingerprint.MaximumCandidateRawBytes;
        var maximumJsonBytes = ((maximumRawBytes + 2) / 3) * 4 + envelopeOverheadBytes;
        return GetRawMimeBoundedAsync(settings, accessToken, messageId,
            maximumRawBytes, maximumJsonBytes, cancellationToken);
    }

    private Task<GmailRawMimeContent> GetRawMimeBoundedAsync(GmailAccountSettings settings,
        string accessToken, string messageId, int maximumRawBytes, int maximumJsonBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        if (messageId is null || messageId.Length is 0 or > 4096 || string.IsNullOrWhiteSpace(messageId))
            throw new ArgumentException("A bounded Gmail message identity is required.", nameof(messageId));
        for (var index = 0; index < messageId.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = messageId[index];
            if (char.IsControl(value)) throw new ArgumentException("Gmail message identity contains a control character.", nameof(messageId));
            if (char.IsHighSurrogate(value))
            {
                if (++index >= messageId.Length || !char.IsLowSurrogate(messageId[index]))
                    throw new ArgumentException("Gmail message identity contains invalid Unicode.", nameof(messageId));
            }
            else if (char.IsLowSurrogate(value))
                throw new ArgumentException("Gmail message identity contains invalid Unicode.", nameof(messageId));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return GetOwnedGmailRawMimeCoreAsync(accessToken, messageId,
            maximumRawBytes, maximumJsonBytes, cancellationToken);
    }

    private async Task<GmailRawMimeContent> GetOwnedGmailRawMimeCoreAsync(string accessToken,
        string messageId, int maximumRawBytes, int maximumJsonBytes, CancellationToken ct)
    {
        HttpRequestMessage? request = null;
        HttpResponseMessage? response = null;
        Stream? source = null;
        byte[]? envelope = null;
        byte[]? candidate = null;
        Exception? failure = null;
        var transferred = false;
        try
        {
            try
            {
                request = Request(HttpMethod.Get, $"users/me/messages/{Uri.EscapeDataString(messageId)}?format=raw", accessToken);
                response = await SendAdmittedHeadersAsync(request, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!response.IsSuccessStatusCode)
                {
                    // Numeric status and Retry-After classify this outcome;
                    // provider error content can contain private mail or HTML.
                    throw GmailRawResponseFailure(response);
                }
                if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange is not null)
                    throw new InvalidDataException("Gmail returned a partial or unsupported raw-message response.");
                // Handler-decoded content is acceptable; residual encodings are
                // not JSON bytes and must not be mistaken for a complete response.
                if (response.Content.Headers.ContentEncoding.Any(value => !string.Equals(value, "identity", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Gmail raw-message transfer encoding is unsupported.");
                var declaredLength = response.Content.Headers.ContentLength;
                if (declaredLength is < 0 || declaredLength.GetValueOrDefault() > maximumJsonBytes)
                    throw new InvalidDataException("Gmail raw-message JSON exceeds its declared byte limit.");
                source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                envelope = await ReadGmailRawJsonBytesAsync(source, maximumJsonBytes, ct).ConfigureAwait(false);
                if (declaredLength is not null && declaredLength.Value != envelope.LongLength)
                    throw new InvalidDataException("Gmail raw-message JSON length does not match its declaration.");
                candidate = ParseGmailRawEnvelope(envelope, messageId, maximumRawBytes, ct);
            }
            catch (Exception error) { failure = error; }
            finally
            {
                if (envelope is not null) CryptographicOperations.ZeroMemory(envelope);
                // Ownership transfers only after all transport disposal succeeds.
                if (source is not null)
                {
                    try { await source.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { CleanupFailure(error, "Stream"); }
                }
                if (response is not null)
                {
                    try { response.Dispose(); }
                    catch (Exception error) { CleanupFailure(error, "Response"); }
                }
                if (request is not null)
                {
                    try { request.Dispose(); }
                    catch (Exception error) { CleanupFailure(error, "Request"); }
                }
            }
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            ct.ThrowIfCancellationRequested();
            var result = new GmailRawMimeContent(messageId, candidate!);
            transferred = true;
            return result;
        }
        finally
        {
            if (!transferred && candidate is not null) CryptographicOperations.ZeroMemory(candidate);
        }

        void CleanupFailure(Exception error, string resource)
        {
            if (failure is null) failure = error;
            else failure.Data["GmailRaw" + resource + "CleanupFailure"] = error.GetType().FullName;
        }
    }

    private static Exception GmailRawResponseFailure(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return new ProviderAuthenticationRejectedException("gmail", "Gmail");
        if (response.StatusCode == HttpStatusCode.NotFound)
            return new ProviderMessageNotFoundException("gmail", "Gmail");
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            return new GmailRateLimitException(response.Headers.RetryAfter?.Delta);
        // Neither reason phrase nor response content is copied into diagnostics.
        return new InvalidOperationException($"Gmail API returned HTTP {(int)response.StatusCode}. Review the account and retry.");
    }

    private static byte[] ParseGmailRawEnvelope(byte[] envelope, string requestedId,
        int maximumRawBytes, CancellationToken ct)
    {
        byte[]? decoded = null;
        var transferred = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            // Strict UTF-8 admission includes otherwise ignored envelope fields.
            // Framework scans are bounded by the envelope, not hard deadlines.
            _ = GmailRawUtf8.GetCharCount(envelope);
            ct.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> json = envelope;
            if (json.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) json = json[3..];
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 16, CommentHandling = JsonCommentHandling.Disallow });
            var tokens = 0;
            if (!ReadGmailRawJsonToken(ref reader, ref tokens, ct) || reader.TokenType != JsonTokenType.StartObject)
                throw InvalidGmailRawJson();
            var sawId = false;
            var sawRaw = false;
            var ended = false;
            while (ReadGmailRawJsonToken(ref reader, ref tokens, ct))
            {
                if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 0)
                {
                    ended = true;
                    break;
                }
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;
                if (reader.ValueSpan.Length > 4096) throw InvalidGmailRawJson();
                var isId = reader.ValueTextEquals("id");
                var isRaw = reader.ValueTextEquals("raw");
                if (!isId && !isRaw) continue;
                if (!ReadGmailRawJsonToken(ref reader, ref tokens, ct) || reader.TokenType != JsonTokenType.String)
                    throw InvalidGmailRawJson();
                if (isId)
                {
                    if (sawId || reader.ValueSpan.Length > 6 * 4096) throw InvalidGmailRawJson();
                    sawId = true;
                    if (!reader.ValueTextEquals(requestedId))
                        throw new InvalidDataException("Gmail raw-message identity does not match the requested route.");
                }
                else
                {
                    if (sawRaw) throw InvalidGmailRawJson();
                    sawRaw = true;
                    decoded = DecodeGmailRawToken(ref reader, maximumRawBytes, ct);
                }
            }
            if (!ended || !sawId || !sawRaw || ReadGmailRawJsonToken(ref reader, ref tokens, ct))
                throw InvalidGmailRawJson();
            ct.ThrowIfCancellationRequested();
            transferred = true;
            return decoded!;
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException)
        {
            throw new InvalidDataException("Gmail returned malformed raw-message JSON.");
        }
        finally { if (!transferred && decoded is not null) CryptographicOperations.ZeroMemory(decoded); }
    }

    private static bool ReadGmailRawJsonToken(ref Utf8JsonReader reader, ref int tokens, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var found = reader.Read();
        ct.ThrowIfCancellationRequested();
        if (found && ++tokens > GmailRawJsonMaximumTokens)
            throw new InvalidDataException("Gmail raw-message JSON exceeds the token limit.");
        return found;
    }

    private static byte[] DecodeGmailRawToken(ref Utf8JsonReader reader,
        int maximumRawBytes, CancellationToken ct)
    {
        if (!reader.ValueIsEscaped) return DecodeGmailRawBase64Url(reader.ValueSpan, maximumRawBytes, ct);
        // CopyString unescapes into owned UTF-8 scratch, never a mail-bearing
        // immutable managed string. A large escaped token stays envelope-bounded.
        var encodedMaximumBytes = ((maximumRawBytes + 2) / 3) * 4;
        var scratch = new byte[Math.Min(reader.ValueSpan.Length, encodedMaximumBytes)];
        try
        {
            ct.ThrowIfCancellationRequested();
            int length;
            try { length = reader.CopyString(scratch.AsSpan()); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            { throw new InvalidDataException("Gmail raw-message encoding is malformed or exceeds the encoded limit."); }
            ct.ThrowIfCancellationRequested();
            return DecodeGmailRawBase64Url(scratch.AsSpan(0, length), maximumRawBytes, ct);
        }
        finally { CryptographicOperations.ZeroMemory(scratch); }
    }

    private static byte[] DecodeGmailRawBase64Url(ReadOnlySpan<byte> encoded,
        int maximumRawBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var encodedMaximumBytes = ((maximumRawBytes + 2) / 3) * 4;
        if (encoded.Length > encodedMaximumBytes)
            throw new InvalidDataException("Gmail raw-message content exceeds the encoded byte limit.");
        var dataLength = encoded.Length;
        if (dataLength > 0 && encoded[dataLength - 1] == '=') dataLength--;
        if (dataLength > 0 && encoded[dataLength - 1] == '=') dataLength--;
        var padding = encoded.Length - dataLength;
        var remainder = dataLength % 4;
        if (padding > 2 || remainder == 1 ||
            (padding != 0 && (encoded.Length % 4 != 0 || padding != (4 - remainder) % 4)))
            throw new InvalidDataException("Gmail raw-message base64url padding is malformed.");
        var length = (dataLength / 4) * 3 + (remainder == 0 ? 0 : remainder - 1);
        if (length > maximumRawBytes)
            throw new InvalidDataException("Gmail raw-message content exceeds the decoded byte limit.");
        var output = new byte[length];
        var transferred = false;
        try
        {
            var buffer = 0;
            var bits = 0;
            var offset = 0;
            for (var index = 0; index < dataLength; index++)
            {
                if ((index & 4095) == 0) ct.ThrowIfCancellationRequested();
                var digit = GmailRawBase64Digit(encoded[index]);
                if (digit < 0) throw new InvalidDataException("Gmail raw-message base64url contains an invalid character.");
                buffer = (buffer << 6) | digit;
                bits += 6;
                if (bits >= 8)
                {
                    bits -= 8;
                    output[offset++] = (byte)(buffer >> bits);
                    buffer &= (1 << bits) - 1;
                }
            }
            if (buffer != 0 || offset != output.Length)
                throw new InvalidDataException("Gmail raw-message base64url has invalid unused bits.");
            ct.ThrowIfCancellationRequested();
            transferred = true;
            return output;
        }
        finally { if (!transferred) CryptographicOperations.ZeroMemory(output); }
    }

    private static int GmailRawBase64Digit(byte value) => value switch
    {
        >= (byte)'A' and <= (byte)'Z' => value - 'A',
        >= (byte)'a' and <= (byte)'z' => value - 'a' + 26,
        >= (byte)'0' and <= (byte)'9' => value - '0' + 52,
        (byte)'-' => 62,
        (byte)'_' => 63,
        _ => -1
    };

    private static InvalidDataException InvalidGmailRawJson() =>
        new("Gmail raw-message JSON requires one matching id and one raw string within its structural limits.");

    private static async Task<byte[]> ReadGmailRawJsonBytesAsync(Stream source,
        int maximumJsonBytes, CancellationToken ct)
    {
        var chunks = new List<(byte[] Bytes, int Count)>();
        byte[]? current = null;
        byte[]? result = null;
        var probe = new byte[1];
        var total = 0;
        try
        {
            while (total < maximumJsonBytes)
            {
                ct.ThrowIfCancellationRequested();
                current = new byte[Math.Min(64 * 1024, maximumJsonBytes - total)];
                var used = 0;
                while (used < current.Length)
                {
                    var read = await source.ReadAsync(current.AsMemory(used), ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (read == 0) break;
                    used += read;
                }
                chunks.Add((current, used));
                var capacity = current.Length;
                current = null;
                total += used;
                if (used < capacity) break;
            }
            if (total == maximumJsonBytes)
            {
                var trailing = await source.ReadAsync(probe.AsMemory(), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (trailing != 0) throw new InvalidDataException("Gmail raw-message JSON exceeds the byte limit.");
            }
            ct.ThrowIfCancellationRequested();
            result = new byte[total];
            var offset = 0;
            foreach (var chunk in chunks)
            {
                ct.ThrowIfCancellationRequested();
                chunk.Bytes.AsSpan(0, chunk.Count).CopyTo(result.AsSpan(offset));
                offset += chunk.Count;
            }
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            if (result is not null) CryptographicOperations.ZeroMemory(result);
            throw;
        }
        finally
        {
            if (current is not null) CryptographicOperations.ZeroMemory(current);
            foreach (var chunk in chunks) CryptographicOperations.ZeroMemory(chunk.Bytes);
            CryptographicOperations.ZeroMemory(probe);
        }
    }

}
