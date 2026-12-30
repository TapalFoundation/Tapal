// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json;
using System.Text.Json.Serialization;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Abstractions.Recovery;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Core.Contracts;

namespace Tapal.App.Services;

internal static class ReplyDeadlineUnfinishedWorkDocumentCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 24
    };
    internal const int SchemaVersion = ConditionalPrivateJsonDocumentCodec<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>>.SchemaVersion;
    internal static ConditionalPrivateJsonDocumentCodec<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>> Codec { get; } = new(
        ReplyDeadlineUnfinishedWorkContract.Capture,
        Encode,
        static bytes => AppJsonSerializer.DecodeCapturedDocument<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>>(bytes,
            ReplyDeadlineUnfinishedWorkContract.Capture, Options,
            ReplyDeadlineUnfinishedWorkContract.MaximumPayloadUtf8Bytes),
        ReplyDeadlineUnfinishedWorkContract.MaximumPayloadUtf8Bytes,
        static options => AppJsonSerializer.TypeInfo<ConditionalPrivateJsonDocument>(options),
        static options => AppJsonSerializer.TypeInfo<EncryptedPrivateJsonDocument>(options));

    private static byte[] Encode(FormRecoveryPayload<ReplyDeadlineUnfinishedInput> original) =>
        AppJsonSerializer.EncodeCapturedDocument(original, ReplyDeadlineUnfinishedWorkContract.Capture,
            Options, ReplyDeadlineUnfinishedWorkContract.MaximumPayloadUtf8Bytes);

    internal static void PreflightCompleteProspectivePayload(FormRecoveryPayload<ReplyDeadlineUnfinishedInput> prospective)
    {
        var bytes = Encode(prospective);
        Array.Clear(bytes);
    }

    internal static bool EquivalentPayload(FormRecoveryPayload<ReplyDeadlineUnfinishedInput> left,
        FormRecoveryPayload<ReplyDeadlineUnfinishedInput> right)
    {
        byte[]? first = null, second = null;
        try { first = Encode(left); second = Encode(right); return first.AsSpan().SequenceEqual(second); }
        finally { if (first is not null) Array.Clear(first); if (second is not null) Array.Clear(second); }
    }
}

public sealed class ReplyDeadlineUnfinishedWorkService
{
    private readonly EncryptedPrivateJsonFileStore.ConditionalDocument<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>> conditional;
    public ReplyDeadlineUnfinishedWorkService(IPlatformServices platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var file = new EncryptedPrivateJsonFileStore(platform,
            Path.Combine(platform.Paths.ConfigDirectory, ReplyDeadlineUnfinishedWorkContract.FileName),
            ReplyDeadlineUnfinishedWorkContract.EncryptionKeyName,
            ReplyDeadlineUnfinishedWorkContract.EncryptionContext, this);
        conditional = file.CreateConditionalDocument(this, ReplyDeadlineUnfinishedWorkDocumentCodec.Codec,
            ReplyDeadlineUnfinishedWorkContract.MaximumEncryptedFileBytes);
    }
    internal IConditionalDocumentStore<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>> Store => conditional.Store;
    internal bool IsConfiguredForCurrentProfile => conditional.IsConfiguredForCurrentProfile;
    public void ConfigureConditionalDocument(ProfileMutationDomain originalDomain, IProfileMutationParticipant originalParticipant) =>
        conditional.Configure(originalDomain, originalParticipant);
}
