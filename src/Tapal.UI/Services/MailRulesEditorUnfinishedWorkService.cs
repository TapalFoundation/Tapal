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

internal static class MailRulesEditorUnfinishedWorkDocumentCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 32
    };
    internal const int SchemaVersion = ConditionalPrivateJsonDocumentCodec<FormRecoveryPayload<MailRulesEditorUnfinishedInput>>.SchemaVersion;
    internal static ConditionalPrivateJsonDocumentCodec<FormRecoveryPayload<MailRulesEditorUnfinishedInput>> Codec { get; } = new(
        MailRulesEditorUnfinishedWorkContract.Capture,
        Encode,
        static bytes => AppJsonSerializer.DecodeCapturedDocument<FormRecoveryPayload<MailRulesEditorUnfinishedInput>>(bytes,
            MailRulesEditorUnfinishedWorkContract.Capture, Options,
            MailRulesEditorUnfinishedWorkContract.MaximumPayloadUtf8Bytes),
        MailRulesEditorUnfinishedWorkContract.MaximumPayloadUtf8Bytes,
        static options => AppJsonSerializer.TypeInfo<ConditionalPrivateJsonDocument>(options),
        static options => AppJsonSerializer.TypeInfo<EncryptedPrivateJsonDocument>(options));

    private static byte[] Encode(FormRecoveryPayload<MailRulesEditorUnfinishedInput> source) =>
        AppJsonSerializer.EncodeCapturedDocument(source, MailRulesEditorUnfinishedWorkContract.Capture,
            Options, MailRulesEditorUnfinishedWorkContract.MaximumPayloadUtf8Bytes);

    // Caller constructs the complete prospective raw/actions/common submission
    // payload before creating its original receiver or releasing any producer.
    internal static void PreflightCompleteProspectivePayload(FormRecoveryPayload<MailRulesEditorUnfinishedInput> prospective)
    {
        var bytes = Encode(prospective);
        Array.Clear(bytes);
    }

    internal static bool EquivalentPayload(FormRecoveryPayload<MailRulesEditorUnfinishedInput> left,
        FormRecoveryPayload<MailRulesEditorUnfinishedInput> right)
    {
        byte[]? first = null, second = null;
        try { first = Encode(left); second = Encode(right); return first.AsSpan().SequenceEqual(second); }
        finally { if (first is not null) Array.Clear(first); if (second is not null) Array.Clear(second); }
    }
}

public sealed class MailRulesEditorUnfinishedWorkService
{
    private readonly EncryptedPrivateJsonFileStore.ConditionalDocument<FormRecoveryPayload<MailRulesEditorUnfinishedInput>> conditional;
    public MailRulesEditorUnfinishedWorkService(IPlatformServices platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var file = new EncryptedPrivateJsonFileStore(platform,
            Path.Combine(platform.Paths.ConfigDirectory, MailRulesEditorUnfinishedWorkContract.FileName),
            MailRulesEditorUnfinishedWorkContract.EncryptionKeyName,
            MailRulesEditorUnfinishedWorkContract.EncryptionContext, this);
        conditional = file.CreateConditionalDocument(this, MailRulesEditorUnfinishedWorkDocumentCodec.Codec,
            MailRulesEditorUnfinishedWorkContract.MaximumEncryptedFileBytes);
    }
    internal IConditionalDocumentStore<FormRecoveryPayload<MailRulesEditorUnfinishedInput>> Store => conditional.Store;
    internal bool IsConfiguredForCurrentProfile => conditional.IsConfiguredForCurrentProfile;
    public void ConfigureConditionalDocument(ProfileMutationDomain originalDomain, IProfileMutationParticipant originalParticipant) =>
        conditional.Configure(originalDomain, originalParticipant);
}
