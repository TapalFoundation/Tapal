// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.App.Services;

// The fixed Calendar contract selects the shared inert outer history codec.
// Its schema1 field order/wire policy and original filename/key/AAD are retained.
internal static class CalendarUnfinishedWorkDocumentCodec
{
    internal const int SchemaVersion = ConditionalPrivateJsonDocumentCodec<CalendarUnfinishedWorkPayload>.SchemaVersion;
    internal static ConditionalPrivateJsonDocumentCodec<CalendarUnfinishedWorkPayload> Codec { get; } = new(
        CalendarUnfinishedWorkCodec.CaptureImmutablePayload, CalendarUnfinishedWorkCodec.Encode,
        static bytes => CalendarUnfinishedWorkCodec.Decode(bytes), CalendarUnfinishedWorkContract.MaximumPayloadUtf8Bytes,
        static options => AppJsonSerializer.TypeInfo<ConditionalPrivateJsonDocument>(options),
        static options => AppJsonSerializer.TypeInfo<EncryptedPrivateJsonDocument>(options));
}
