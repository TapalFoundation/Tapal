using System.Text.Json;
using System.Text.Json.Serialization;
using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Abstractions.Persistence;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Core.Contracts;

namespace Tapal.App.Services;

// App-owned wire policy over the actual existing generated capture algorithm.
internal static class ComposerTemplateMetadataUnfinishedWorkDocumentCodec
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

    internal const int SchemaVersion = ConditionalPrivateJsonDocumentCodec<FormRecoveryPayload<ComposerTemplateMetadataUnfinishedInput>>.SchemaVersion;
    internal static ConditionalPrivateJsonDocumentCodec<FormRecoveryPayload<ComposerTemplateMetadataUnfinishedInput>> Codec { get; } = new(
        ComposerTemplateMetadataUnfinishedWorkContract.Capture, Encode,
        static bytes => AppJsonSerializer.DecodeCapturedDocument<FormRecoveryPayload<ComposerTemplateMetadataUnfinishedInput>>(bytes,
            ComposerTemplateMetadataUnfinishedWorkContract.Capture, Options,
            ComposerTemplateMetadataUnfinishedWorkContract.MaximumPayloadBytes),
        ComposerTemplateMetadataUnfinishedWorkContract.MaximumPayloadBytes,
        static options => AppJsonSerializer.TypeInfo<ConditionalPrivateJsonDocument>(options),
        static options => AppJsonSerializer.TypeInfo<EncryptedPrivateJsonDocument>(options));

    private static byte[] Encode(FormRecoveryPayload<ComposerTemplateMetadataUnfinishedInput> source) =>
        AppJsonSerializer.EncodeCapturedDocument(source, ComposerTemplateMetadataUnfinishedWorkContract.Capture,
            Options, ComposerTemplateMetadataUnfinishedWorkContract.MaximumPayloadBytes);

    internal static void PreflightCompleteProspectivePayload(
        FormRecoveryPayload<ComposerTemplateMetadataUnfinishedInput> prospective)
    {
        var bytes = Encode(prospective);
        Array.Clear(bytes);
    }

    internal static bool EquivalentPayload(FormRecoveryPayload<ComposerTemplateMetadataUnfinishedInput> left,
        FormRecoveryPayload<ComposerTemplateMetadataUnfinishedInput> right)
    {
        byte[]? first = null, second = null;
        try { first = Encode(left); second = Encode(right); return first.AsSpan().SequenceEqual(second); }
        finally { if (first is not null) Array.Clear(first); if (second is not null) Array.Clear(second); }
    }
}

public sealed class ComposerTemplateMetadataUnfinishedWorkService
{
    private readonly EncryptedPrivateJsonFileStore.ConditionalDocument<FormRecoveryPayload<ComposerTemplateMetadataUnfinishedInput>> conditional;
    public ComposerTemplateMetadataUnfinishedWorkService(IPlatformServices platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var file = new EncryptedPrivateJsonFileStore(platform,
            Path.Combine(platform.Paths.ConfigDirectory, ComposerTemplateMetadataUnfinishedWorkContract.FileName),
            ComposerTemplateMetadataUnfinishedWorkContract.EncryptionKeyName,
            ComposerTemplateMetadataUnfinishedWorkContract.EncryptionContext, this);
        conditional = file.CreateConditionalDocument(this, ComposerTemplateMetadataUnfinishedWorkDocumentCodec.Codec,
            ComposerTemplateMetadataUnfinishedWorkContract.MaximumEncryptedBytes);
    }
    internal IConditionalDocumentStore<FormRecoveryPayload<ComposerTemplateMetadataUnfinishedInput>> Store => conditional.Store;
    internal bool IsConfiguredForCurrentProfile => conditional.IsConfiguredForCurrentProfile;
    public void ConfigureConditionalDocument(ProfileMutationDomain originalDomain, IProfileMutationParticipant originalParticipant) =>
        conditional.Configure(originalDomain, originalParticipant);
}
