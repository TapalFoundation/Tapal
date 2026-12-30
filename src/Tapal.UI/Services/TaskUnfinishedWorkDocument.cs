// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tapal.App.Services;

internal static class TaskUnfinishedWorkCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 16
    };
    internal static byte[] Encode(TaskUnfinishedWorkPayload payload) =>
        AppJsonSerializer.EncodeCapturedDocument(payload, TaskUnfinishedWorkContract.Capture,
            Options, TaskUnfinishedWorkContract.MaximumPayloadUtf8Bytes);
    internal static TaskUnfinishedWorkPayload Decode(ReadOnlySpan<byte> authenticatedPlaintext) =>
        AppJsonSerializer.DecodeCapturedDocument<TaskUnfinishedWorkPayload>(authenticatedPlaintext, TaskUnfinishedWorkContract.Capture,
            Options, TaskUnfinishedWorkContract.MaximumPayloadUtf8Bytes);
}

// The same schema1 inert outer history as Journal. No duplicated wire algorithm.
internal static class TaskUnfinishedWorkDocumentCodec
{
    internal const int SchemaVersion = ConditionalPrivateJsonDocumentCodec<TaskUnfinishedWorkPayload>.SchemaVersion;
    internal static ConditionalPrivateJsonDocumentCodec<TaskUnfinishedWorkPayload> Codec { get; } = new(
        TaskUnfinishedWorkContract.Capture, TaskUnfinishedWorkCodec.Encode,
        static bytes => TaskUnfinishedWorkCodec.Decode(bytes), TaskUnfinishedWorkContract.MaximumPayloadUtf8Bytes,
        static options => AppJsonSerializer.TypeInfo<ConditionalPrivateJsonDocument>(options),
        static options => AppJsonSerializer.TypeInfo<EncryptedPrivateJsonDocument>(options));
}
