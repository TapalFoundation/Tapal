using System.Text.Json;
using System.Text.Json.Serialization;
using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Abstractions.Persistence;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Core.Contracts;

namespace Tapal.App.Services;

// App-owned wire policy over the actual existing generated capture algorithm.
internal static class AccountSetupUnfinishedWorkDocumentCodec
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

    internal const int SchemaVersion = ConditionalPrivateJsonDocumentCodec<FormRecoveryPayload<AccountSetupUnfinishedInput>>.SchemaVersion;
    internal static ConditionalPrivateJsonDocumentCodec<FormRecoveryPayload<AccountSetupUnfinishedInput>> Codec { get; } = new(
        AccountSetupUnfinishedWorkContract.Capture, Encode,
        static bytes => AppJsonSerializer.DecodeCapturedDocument<FormRecoveryPayload<AccountSetupUnfinishedInput>>(bytes,
            AccountSetupUnfinishedWorkContract.Capture, Options,
            AccountSetupUnfinishedWorkContract.MaximumPayloadBytes),
        AccountSetupUnfinishedWorkContract.MaximumPayloadBytes,
        static options => AppJsonSerializer.TypeInfo<ConditionalPrivateJsonDocument>(options),
        static options => AppJsonSerializer.TypeInfo<EncryptedPrivateJsonDocument>(options));

    private static byte[] Encode(FormRecoveryPayload<AccountSetupUnfinishedInput> source) =>
        AppJsonSerializer.EncodeCapturedDocument(source, AccountSetupUnfinishedWorkContract.Capture,
            Options, AccountSetupUnfinishedWorkContract.MaximumPayloadBytes);

    internal static void PreflightCompleteProspectivePayload(
        FormRecoveryPayload<AccountSetupUnfinishedInput> prospective)
    {
        var bytes = Encode(prospective);
        Array.Clear(bytes);
    }

    internal static bool EquivalentPayload(FormRecoveryPayload<AccountSetupUnfinishedInput> left,
        FormRecoveryPayload<AccountSetupUnfinishedInput> right)
    {
        byte[]? first = null, second = null;
        try { first = Encode(left); second = Encode(right); return first.AsSpan().SequenceEqual(second); }
        finally { if (first is not null) Array.Clear(first); if (second is not null) Array.Clear(second); }
    }
}

public sealed class AccountSetupUnfinishedWorkService
{
    private readonly EncryptedPrivateJsonFileStore.ConditionalDocument<FormRecoveryPayload<AccountSetupUnfinishedInput>> conditional;
    public AccountSetupUnfinishedWorkService(IPlatformServices platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var file = new EncryptedPrivateJsonFileStore(platform,
            Path.Combine(platform.Paths.ConfigDirectory, AccountSetupUnfinishedWorkContract.FileName),
            AccountSetupUnfinishedWorkContract.EncryptionKeyName,
            AccountSetupUnfinishedWorkContract.EncryptionContext, this);
        conditional = file.CreateConditionalDocument(this, AccountSetupUnfinishedWorkDocumentCodec.Codec,
            AccountSetupUnfinishedWorkContract.MaximumEncryptedBytes);
    }
    internal IConditionalDocumentStore<FormRecoveryPayload<AccountSetupUnfinishedInput>> Store => conditional.Store;
    internal bool IsConfiguredForCurrentProfile => conditional.IsConfiguredForCurrentProfile;
    public void ConfigureConditionalDocument(ProfileMutationDomain originalDomain, IProfileMutationParticipant originalParticipant) =>
        conditional.Configure(originalDomain, originalParticipant);
}
