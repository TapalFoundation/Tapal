// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Innvt.Framework.Abstractions.Persistence;


namespace Tapal.App.Services;

public sealed record EncryptedPrivateJsonDocument(
    int EnvelopeVersion,
    string Algorithm,
    string Nonce,
    string Ciphertext,
    string Tag);

// Persisted inert history. No profile, live receiver, writer or native capability
// is serialized. The canonical inner recovery codec retains raw editor facts.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConditionalPrivateJsonDocument(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] string State,
    [property: JsonRequired] string RecordIdentity,
    [property: JsonRequired] long Revision,
    [property: JsonRequired] string? PayloadBase64);

internal sealed class ConditionalPrivateJsonDocumentCodec<TPayload> where TPayload : class
{
    internal const int SchemaVersion = 1;
    // Opt in only after the product has qualified an immutable, deterministic
    // decoded data model. This changes no parser or store authority.
    internal bool ReuseCanonicalRead { get; }
    private readonly Func<TPayload, TPayload> capture;
    private readonly Func<TPayload, byte[]> encode;
    private readonly Func<byte[], TPayload> decode;
    private readonly int maximumPayloadBytes;
    private readonly Func<JsonSerializerOptions, JsonTypeInfo<ConditionalPrivateJsonDocument>> metadata;
    private readonly Func<JsonSerializerOptions, JsonTypeInfo<EncryptedPrivateJsonDocument>> envelopeMetadata;
    internal ConditionalPrivateJsonDocumentCodec(Func<TPayload, TPayload> capture, Func<TPayload, byte[]> encode,
        Func<byte[], TPayload> decode, int maximumPayloadBytes,
        Func<JsonSerializerOptions, JsonTypeInfo<ConditionalPrivateJsonDocument>> metadata,
        Func<JsonSerializerOptions, JsonTypeInfo<EncryptedPrivateJsonDocument>> envelopeMetadata,
        bool reuseCanonicalRead = false)
    {
        this.capture = capture ?? throw new ArgumentNullException(nameof(capture));
        this.encode = encode ?? throw new ArgumentNullException(nameof(encode));
        this.decode = decode ?? throw new ArgumentNullException(nameof(decode));
        this.metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        this.envelopeMetadata = envelopeMetadata ?? throw new ArgumentNullException(nameof(envelopeMetadata));
        if (maximumPayloadBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumPayloadBytes));
        this.maximumPayloadBytes = maximumPayloadBytes;
        ReuseCanonicalRead = reuseCanonicalRead;
    }
    internal TPayload CaptureImmutablePayload(TPayload borrowed) => capture(borrowed);
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 16
    };
    internal JsonTypeInfo<ConditionalPrivateJsonDocument> Metadata => metadata(Options);

    internal ConditionalPrivateJsonDocument FromRecord(DocumentRecord<TPayload> record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.State == VersionedDocumentState.Absent)
            throw new InvalidDataException("Absence is an original read result, never a stored checkpoint.");
        RequireRecordFacts(record.RecordIdentity, record.Revision);
        byte[]? payload = null;
        try
        {
            if (record.State == VersionedDocumentState.Active)
                payload = encode(record.ImmutablePayload!);
            return new(SchemaVersion, record.State == VersionedDocumentState.Active ? "active" : "retired",
                record.RecordIdentity!, record.Revision!.Value, payload is null ? null : Convert.ToBase64String(payload));
        }
        finally { if (payload is not null) Array.Clear(payload); }
    }
    internal DocumentRecord<TPayload> ToRecord(ConditionalPrivateJsonDocument source)
    {
        ArgumentNullException.ThrowIfNull(source);
        RequireRecordFacts(source.RecordIdentity, source.Revision);
        if (source.SchemaVersion != SchemaVersion || source.State is not ("active" or "retired") ||
            (source.State == "active" ? source.PayloadBase64 is null : source.PayloadBase64 is not null))
            throw new InvalidDataException("The retained recovery record is unsupported. Preserve it unchanged.");
        byte[]? payload = null;
        try
        {
            TPayload? value = null;
            if (source.PayloadBase64 is { } encoded)
            {
                if (encoded.Length > 4 * ((maximumPayloadBytes + 2) / 3))
                    throw new InvalidDataException("The retained recovery payload exceeds its original bound.");
                payload = Convert.FromBase64String(encoded);
                if (Convert.ToBase64String(payload) != encoded)
                    throw new InvalidDataException("The retained recovery payload uses an unsupported encoding.");
                value = decode(payload);
            }
            return new(source.State == "active" ? VersionedDocumentState.Active : VersionedDocumentState.Retired,
                source.RecordIdentity, source.Revision, value);
        }
        catch (FormatException error)
        { throw new InvalidDataException("The retained recovery payload is malformed. Preserve it unchanged.", error); }
        finally { if (payload is not null) Array.Clear(payload); }
    }
    private static void RequireRecordFacts(string? identity, long? revision)
    {
        if (identity is null || identity.Length != 32 || revision is null or <= 0 ||
            identity.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("The retained recovery record facts are unsupported. Preserve them unchanged.");
    }
    internal bool IsValid(ConditionalPrivateJsonDocument source)
    {
        try { _ = ToRecord(source); return true; }
        catch (InvalidDataException) { return false; }
        catch (ArgumentException) { return false; }
    }
    internal void ValidatePayload(ReadOnlyMemory<byte> plaintext) =>
        _ = ReadValidatedPayload(plaintext);

    // Return the same typed record only after the original whole-wire canonical
    // comparison. Callers need no second decode; this grants no store authority.
    internal DocumentRecord<TPayload> ReadValidatedPayload(ReadOnlyMemory<byte> plaintext) =>
        ReadValidatedDocument(plaintext).Record;

    // Inert data only. The original read frame can match its actual bound DTO
    // to this exact canonical DTO and reuse the SAME validated typed record.
    // Neither value is an observation, acknowledgement, key or write capability.
    internal (ConditionalPrivateJsonDocument Document, DocumentRecord<TPayload> Record)
        ReadValidatedDocument(ReadOnlyMemory<byte> plaintext)
    {
        var parsed = JsonSerializer.Deserialize(plaintext.Span, Metadata) ??
            throw new InvalidDataException("The retained recovery record is missing.");
        var record = ToRecord(parsed);
        var canonical = JsonSerializer.SerializeToUtf8Bytes(parsed, Metadata);
        try
        {
            if (!plaintext.Span.SequenceEqual(canonical))
                throw new InvalidDataException("The retained recovery record is not the exact supported format.");
            return (parsed, record);
        }
        finally { Array.Clear(canonical); }
    }
    internal void ValidateEnvelope(ReadOnlyMemory<byte> wire)
    {
        var parsed = JsonSerializer.Deserialize(wire.Span, envelopeMetadata(Options)) ??
            throw new InvalidDataException("The retained recovery envelope is missing.");
        var canonical = JsonSerializer.SerializeToUtf8Bytes(parsed, envelopeMetadata(Options));
        try
        {
            if (!wire.Span.SequenceEqual(canonical))
                throw new InvalidDataException("The retained recovery envelope is not the exact supported format.");
        }
        finally { Array.Clear(canonical); }
    }
}
