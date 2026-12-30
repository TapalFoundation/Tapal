// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tapal.App.Services;

internal static class SettingsIdentityUnfinishedWorkCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        // The actual nested MailIdentity/AccountIdentityOverrides constructors
        // require every original argument, including nullable signatureHtml.
        RespectRequiredConstructorParameters = true,
        MaxDepth = 16
    };
    internal static byte[] Encode(SettingsIdentityUnfinishedWorkPayload payload) =>
        AppJsonSerializer.EncodeCapturedDocument(payload, SettingsIdentityUnfinishedWorkContract.Capture,
            Options, SettingsIdentityUnfinishedWorkContract.MaximumPayloadUtf8Bytes);
    internal static SettingsIdentityUnfinishedWorkPayload Decode(ReadOnlySpan<byte> authenticatedPlaintext) =>
        AppJsonSerializer.DecodeCapturedDocument<SettingsIdentityUnfinishedWorkPayload>(authenticatedPlaintext, SettingsIdentityUnfinishedWorkContract.Capture,
            Options, SettingsIdentityUnfinishedWorkContract.MaximumPayloadUtf8Bytes);
}

// Reuse the sole original schema1 conditional history wire algorithm. Decoded
// content remains inert input; it supplies no original account writer or ACK.
internal static class SettingsIdentityUnfinishedWorkDocumentCodec
{
    internal const int SchemaVersion = ConditionalPrivateJsonDocumentCodec<SettingsIdentityUnfinishedWorkPayload>.SchemaVersion;
    internal static ConditionalPrivateJsonDocumentCodec<SettingsIdentityUnfinishedWorkPayload> Codec { get; } = new(
        SettingsIdentityUnfinishedWorkContract.Capture, SettingsIdentityUnfinishedWorkCodec.Encode,
        static bytes => SettingsIdentityUnfinishedWorkCodec.Decode(bytes), SettingsIdentityUnfinishedWorkContract.MaximumPayloadUtf8Bytes,
        static options => AppJsonSerializer.TypeInfo<ConditionalPrivateJsonDocument>(options),
        static options => AppJsonSerializer.TypeInfo<EncryptedPrivateJsonDocument>(options));
}
