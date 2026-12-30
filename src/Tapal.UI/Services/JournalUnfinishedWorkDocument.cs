// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.App.Services;

// The fixed Journal contract selects the shared inert outer history codec.
// Its schema1 field order/wire policy and original filename/key/AAD are retained.
internal static class JournalUnfinishedWorkDocumentCodec
{
    internal const int SchemaVersion = ConditionalPrivateJsonDocumentCodec<JournalUnfinishedWorkPayload>.SchemaVersion;
    internal static ConditionalPrivateJsonDocumentCodec<JournalUnfinishedWorkPayload> Codec { get; } = new(
        JournalUnfinishedWorkCodec.CaptureImmutablePayload, JournalUnfinishedWorkCodec.Encode,
        static bytes => JournalUnfinishedWorkCodec.Decode(bytes), JournalUnfinishedWorkContract.MaximumPayloadUtf8Bytes,
        static options => AppJsonSerializer.TypeInfo<ConditionalPrivateJsonDocument>(options),
        static options => AppJsonSerializer.TypeInfo<EncryptedPrivateJsonDocument>(options));
}
