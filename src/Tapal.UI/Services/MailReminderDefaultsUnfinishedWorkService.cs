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

internal static class MailReminderDefaultsUnfinishedWorkDocumentCodec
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
    internal const int SchemaVersion = ConditionalPrivateJsonDocumentCodec<FormRecoveryPayload<MailReminderDefaultsUnfinishedInput>>.SchemaVersion;
    internal static ConditionalPrivateJsonDocumentCodec<FormRecoveryPayload<MailReminderDefaultsUnfinishedInput>> Codec { get; } = new(
        MailReminderDefaultsUnfinishedWorkContract.Capture,
        Encode,
        static bytes => AppJsonSerializer.DecodeCapturedDocument<FormRecoveryPayload<MailReminderDefaultsUnfinishedInput>>(bytes,
            MailReminderDefaultsUnfinishedWorkContract.Capture, Options,
            MailReminderDefaultsUnfinishedWorkContract.MaximumPayloadUtf8Bytes),
        MailReminderDefaultsUnfinishedWorkContract.MaximumPayloadUtf8Bytes,
        static options => AppJsonSerializer.TypeInfo<ConditionalPrivateJsonDocument>(options),
        static options => AppJsonSerializer.TypeInfo<EncryptedPrivateJsonDocument>(options));

    private static byte[] Encode(FormRecoveryPayload<MailReminderDefaultsUnfinishedInput> source) =>
        AppJsonSerializer.EncodeCapturedDocument(source, MailReminderDefaultsUnfinishedWorkContract.Capture,
            Options, MailReminderDefaultsUnfinishedWorkContract.MaximumPayloadUtf8Bytes);

    // Caller constructs the complete prospective raw/actions/common submission
    // payload before creating its original receiver or releasing any producer.
    internal static void PreflightCompleteProspectivePayload(FormRecoveryPayload<MailReminderDefaultsUnfinishedInput> prospective)
    {
        var bytes = Encode(prospective);
        Array.Clear(bytes);
    }

    internal static bool EquivalentPayload(FormRecoveryPayload<MailReminderDefaultsUnfinishedInput> left,
        FormRecoveryPayload<MailReminderDefaultsUnfinishedInput> right)
    {
        byte[]? first = null, second = null;
        try { first = Encode(left); second = Encode(right); return first.AsSpan().SequenceEqual(second); }
        finally { if (first is not null) Array.Clear(first); if (second is not null) Array.Clear(second); }
    }
}

public sealed class MailReminderDefaultsUnfinishedWorkService
{
    private readonly EncryptedPrivateJsonFileStore.ConditionalDocument<FormRecoveryPayload<MailReminderDefaultsUnfinishedInput>> conditional;
    public MailReminderDefaultsUnfinishedWorkService(IPlatformServices platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var file = new EncryptedPrivateJsonFileStore(platform,
            Path.Combine(platform.Paths.ConfigDirectory, MailReminderDefaultsUnfinishedWorkContract.FileName),
            MailReminderDefaultsUnfinishedWorkContract.EncryptionKeyName,
            MailReminderDefaultsUnfinishedWorkContract.EncryptionContext, this);
        conditional = file.CreateConditionalDocument(this, MailReminderDefaultsUnfinishedWorkDocumentCodec.Codec,
            MailReminderDefaultsUnfinishedWorkContract.MaximumEncryptedFileBytes);
    }
    internal IConditionalDocumentStore<FormRecoveryPayload<MailReminderDefaultsUnfinishedInput>> Store => conditional.Store;
    internal bool IsConfiguredForCurrentProfile => conditional.IsConfiguredForCurrentProfile;
    public void ConfigureConditionalDocument(ProfileMutationDomain originalDomain, IProfileMutationParticipant originalParticipant) =>
        conditional.Configure(originalDomain, originalParticipant);
}
