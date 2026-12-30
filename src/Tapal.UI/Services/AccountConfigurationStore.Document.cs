using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

// The decrypted payload changes independently of the authenticated envelope.
internal sealed record AccountConfigurationDocument(
    int SchemaVersion,
    string DocumentRevision,
    IReadOnlyList<StoredImapSmtpAccount> Accounts,
    IReadOnlyList<AccountConfigurationTerminalReceipt> TerminalRemovalReceipts)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

// A future coordinator may append a receipt only after its cross-store admission.
// No current path constructs or publishes one.
internal sealed record AccountConfigurationTerminalPrincipalSnapshot(
    int SchemaVersion,
    MicrosoftOAuthPrincipal? MicrosoftPrincipal,
    GoogleOAuthPrincipal? GooglePrincipal);

internal sealed record AccountConfigurationTerminalReceipt(
    string AccountId,
    Guid OperationId,
    string LocalGeneration,
    AccountRemovalSqlMode Mode,
    string? AccountIncarnationId,
    string ReviewedProviderProfileId,
    string ReviewedPrimaryAddress,
    string ReviewedWriterGeneration,
    string RemovalWriterGeneration,
    PendingRemovalCredentialWitness CredentialWitness,
    string CompletionEvidenceDigest,
    DateTimeOffset CompletedAtUtc)
{
    // Absent on older v2 receipts. Keep their serialized shape unchanged on
    // ordinary writes; recovery holds them instead of inventing principals.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AccountConfigurationTerminalPrincipalSnapshot? PrincipalSnapshot { get; init; }

    // Older receipts have no explicit reviewed kind. Do not add a null
    // member on ordinary publication; hold them during exact recovery.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MailProviderKind? ReviewedProviderKind { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

[JsonConverter(typeof(AccountConfigurationPayloadConverter))]
internal sealed record AccountConfigurationPayload(AccountConfigurationDocument Document, bool IsLegacyArray);

internal sealed class AccountConfigurationPayloadConverter : JsonConverter<AccountConfigurationPayload>
{
    public AccountConfigurationPayloadConverter() { }

    public override AccountConfigurationPayload? Read(ref Utf8JsonReader reader, Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var parsedOwner = ProfileDocumentPhysicalScope<JsonDocument>.ReserveFactory();
        try
        {
            parsedOwner.EstablishActual(JsonDocument.ParseValue(ref reader));
            var parsed = parsedOwner.Actual;
            var root = parsed.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                var accounts = JsonSerializer.Deserialize(root.GetRawText(),
                    AppJsonSerializer.TypeInfo<StoredImapSmtpAccount[]>(AccountConfigurationStore.ConfigurationJsonOptions));
                return accounts is null ? null : new AccountConfigurationPayload(
                    new AccountConfigurationDocument(2, string.Empty, accounts, []), true);
            }
            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonException("The account configuration payload root is unsupported.");
            var document = JsonSerializer.Deserialize(root.GetRawText(),
                AppJsonSerializer.TypeInfo<AccountConfigurationDocument>(AccountConfigurationStore.ConfigurationJsonOptions));
            return document is null ? null : new AccountConfigurationPayload(document, false);
        }
        catch (Exception bodyFailure)
        {
            parsedOwner.RecordBodyFailure(bodyFailure);
            throw;
        }
    }

    public override void Write(Utf8JsonWriter writer, AccountConfigurationPayload value,
        JsonSerializerOptions options)
    {
        if (value.IsLegacyArray)
            throw new NotSupportedException("A legacy account array requires a full-document publication.");
        JsonSerializer.Serialize(writer, value.Document,
            AppJsonSerializer.TypeInfo<AccountConfigurationDocument>(AccountConfigurationStore.ConfigurationJsonOptions));
    }
}

public sealed partial class AccountConfigurationStore
{
    internal static JsonSerializerOptions ConfigurationJsonOptions => JsonOptions;
    private const int AccountConfigurationSchemaVersion = 2;
    private const int TerminalPrincipalSnapshotSchemaVersion = 1;
    private const int MaximumAccountConfigurationFileBytes = 32 * 1024 * 1024;
    private const int MaximumConfiguredAccounts = 4096;
    private const int MaximumTerminalReceipts = 4096;
    private const string MissingUnprovenRevision = "missing";

    private static AccountConfigurationDocument EmptyUnprovenDocument() =>
        new(AccountConfigurationSchemaVersion, MissingUnprovenRevision, [], []);

    private static bool ConfigurationPayloadIsValid(AccountConfigurationPayload payload) =>
        payload.IsLegacyArray
            ? payload.Document.Accounts is { Count: <= MaximumConfiguredAccounts } legacy &&
              AccountsAreValid(legacy.ToArray()) && legacy.All(account => IsBoundedArchiveAccountId(account.AccountId))
            : ConfigurationDocumentIsValid(payload.Document);

    private static bool ConfigurationDocumentIsValid(AccountConfigurationDocument document)
    {
        if (document.SchemaVersion != AccountConfigurationSchemaVersion ||
            !IsCanonicalNonemptyGuid(document.DocumentRevision) ||
            document.Accounts is not { Count: <= MaximumConfiguredAccounts } accounts ||
            document.TerminalRemovalReceipts is not { Count: <= MaximumTerminalReceipts } receipts ||
            !AccountsAreValid(accounts.ToArray()) ||
            accounts.Any(account => !IsBoundedArchiveAccountId(account.AccountId)) ||
            receipts.Any(receipt => receipt is null || !TerminalReceiptIsValid(receipt)))
            return false;

        var accountIds = accounts.Select(account => account.AccountId).ToHashSet(StringComparer.Ordinal);
        var receiptIds = new HashSet<string>(StringComparer.Ordinal);
        var operationIds = new HashSet<Guid>();
        foreach (var receipt in receipts)
        {
            if (accountIds.Contains(receipt.AccountId) || !receiptIds.Add(receipt.AccountId) ||
                !operationIds.Add(receipt.OperationId))
                return false;
        }
        return accounts.All(account => account.PendingRemoval is not { } pending ||
            !operationIds.Contains(pending.OperationId));
    }

    private static bool TerminalReceiptIsValid(AccountConfigurationTerminalReceipt receipt) =>
        IsBoundedArchiveAccountId(receipt.AccountId) &&
        receipt.OperationId != Guid.Empty &&
        IsCanonicalNonemptyGuid(receipt.LocalGeneration) &&
        Enum.IsDefined(receipt.Mode) &&
        (receipt.AccountIncarnationId is null || IsCanonicalNonemptyGuid(receipt.AccountIncarnationId)) &&
        BoundedCredentialReference(receipt.ReviewedProviderProfileId) &&
        BoundedCredentialReference(receipt.ReviewedPrimaryAddress) &&
        IsCanonicalNonemptyGuid(receipt.ReviewedWriterGeneration) &&
        IsCanonicalNonemptyGuid(receipt.RemovalWriterGeneration) &&
        receipt.ReviewedWriterGeneration != receipt.RemovalWriterGeneration &&
        CredentialWitnessIsValid(receipt.CredentialWitness) &&
        receipt.CredentialWitness.ProviderProfileId == receipt.ReviewedProviderProfileId &&
        (receipt.ReviewedProviderKind is null ||
         (receipt.ReviewedProviderKind is { } reviewedKind &&
          Enum.IsDefined(reviewedKind) &&
          RecognizedRemovalProfileKind(receipt.ReviewedProviderProfileId) == reviewedKind)) &&
        (receipt.PrincipalSnapshot is null || TerminalPrincipalSnapshotIsValid(receipt)) &&
        receipt.CompletionEvidenceDigest is { Length: 71 } digest &&
        digest.StartsWith("sha256:", StringComparison.Ordinal) &&
        digest.Skip(7).All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f') &&
        receipt.CompletedAtUtc.Offset == TimeSpan.Zero &&
        receipt.CompletedAtUtc.Year >= 2000 &&
        receipt.CompletedAtUtc <= DateTimeOffset.UtcNow.AddDays(1);

    private static bool TerminalPrincipalSnapshotIsValid(AccountConfigurationTerminalReceipt receipt)
    {
        var snapshot = receipt.PrincipalSnapshot!;
        var microsoft = snapshot.MicrosoftPrincipal;
        var google = snapshot.GooglePrincipal;
        return snapshot.SchemaVersion == TerminalPrincipalSnapshotSchemaVersion &&
            (microsoft is null ||
             (receipt.ReviewedProviderProfileId == "microsoft-graph" &&
              receipt.AccountIncarnationId is not null &&
              Guid.TryParseExact(microsoft.TenantId, "D", out var tenant) && tenant != Guid.Empty &&
              microsoft.TenantId == tenant.ToString("D") &&
              Guid.TryParseExact(microsoft.UserObjectId, "D", out var user) && user != Guid.Empty &&
              microsoft.UserObjectId == user.ToString("D") &&
              microsoft.Issuer == $"https://login.microsoftonline.com/{tenant:D}/v2.0")) &&
            (receipt.ReviewedProviderProfileId != "microsoft-graph" ||
             receipt.AccountIncarnationId is null || microsoft is not null) &&
            (google is null ||
             (receipt.ReviewedProviderProfileId == "gmail" &&
              receipt.AccountIncarnationId is not null && google.IsValid)) &&
            (receipt.ReviewedProviderProfileId != "gmail" ||
             receipt.AccountIncarnationId is null || google is not null);
    }

    private static bool ExtensionDataEqual(
        Dictionary<string, JsonElement>? first, Dictionary<string, JsonElement>? second)
    {
        if ((first?.Count ?? 0) != (second?.Count ?? 0)) return false;
        if (first is null) return true;
        return first.All(pair => second!.TryGetValue(pair.Key, out var value) &&
            JsonElement.DeepEquals(pair.Value, value));
    }

    private static bool SameTerminalReceipt(AccountConfigurationTerminalReceipt first,
        AccountConfigurationTerminalReceipt second) =>
        first with { ExtensionData = null } == second with { ExtensionData = null } &&
        ExtensionDataEqual(first.ExtensionData, second.ExtensionData);

    private static void RequirePreservedDocumentState(AccountConfigurationDocument previous,
        AccountConfigurationDocument proposed)
    {
        if (proposed.DocumentRevision != previous.DocumentRevision)
            throw new InvalidDataException("The account configuration revision changed before publication.");
        if (!ExtensionDataEqual(previous.ExtensionData, proposed.ExtensionData))
            throw new InvalidDataException("Unknown configuration document fields cannot be changed by an ordinary writer.");
        foreach (var receipt in previous.TerminalRemovalReceipts)
        {
            var retained = proposed.TerminalRemovalReceipts.FirstOrDefault(candidate =>
                candidate.AccountId == receipt.AccountId);
            if (retained is null || !SameTerminalReceipt(receipt, retained))
                throw new InvalidDataException("A terminal configuration receipt cannot be removed or changed.");
        }
        if (proposed.TerminalRemovalReceipts.Count != previous.TerminalRemovalReceipts.Count)
            throw new NotSupportedException("Terminal configuration receipt publication awaits the cross-store coordinator.");
    }

    private static void RequireCurrentDocumentMatches(AccountConfigurationDocument previous,
        AccountConfigurationPayload? currentPayload)
    {
        if (currentPayload is null)
        {
            if (previous.DocumentRevision == MissingUnprovenRevision && previous.Accounts.Count == 0 &&
                previous.TerminalRemovalReceipts.Count == 0) return;
        }
        else if (currentPayload.IsLegacyArray)
        {
            // The generic loader leaves the legacy array unchanged. The
            // locked full-document publisher promotes it only while its
            // account array remains exactly the one observed under this lock.
            if (previous.DocumentRevision.Length == 0 &&
                previous.TerminalRemovalReceipts.Count == 0 &&
                currentPayload.Document.TerminalRemovalReceipts.Count == 0 &&
                SerializedAccountsEqual(previous.Accounts, currentPayload.Document.Accounts))
                return;
        }
        else if (previous.DocumentRevision == currentPayload.Document.DocumentRevision &&
            SerializedDocumentsEqual(previous, currentPayload.Document))
            return;

        throw new InvalidDataException(
            "The account configuration changed before publication and was left unchanged.");
    }

    private static bool SerializedAccountsEqual(IReadOnlyList<StoredImapSmtpAccount> first,
        IReadOnlyList<StoredImapSmtpAccount> second)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                return SerializedAccountsEqualWithOwnedBuffers(first, second, buffers);
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        var typeInfo = AppJsonSerializer.TypeInfo<StoredImapSmtpAccount[]>(ConfigurationJsonOptions);
        var left = JsonSerializer.SerializeToUtf8Bytes(first.ToArray(), typeInfo);
        var right = JsonSerializer.SerializeToUtf8Bytes(second.ToArray(), typeInfo);
        try { return left.AsSpan().SequenceEqual(right); }
        finally
        {
            CryptographicOperations.ZeroMemory(left);
            CryptographicOperations.ZeroMemory(right);
        }
    }

    private static bool SerializedDocumentsEqual(AccountConfigurationDocument first,
        AccountConfigurationDocument second)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                return SerializedDocumentsEqualWithOwnedBuffers(first, second, buffers);
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        var typeInfo = AppJsonSerializer.TypeInfo<AccountConfigurationDocument>(ConfigurationJsonOptions);
        var left = JsonSerializer.SerializeToUtf8Bytes(first, typeInfo);
        var right = JsonSerializer.SerializeToUtf8Bytes(second, typeInfo);
        try { return left.AsSpan().SequenceEqual(right); }
        finally
        {
            CryptographicOperations.ZeroMemory(left);
            CryptographicOperations.ZeroMemory(right);
        }
    }

    private static void RequireNoTerminalReceipt(AccountConfigurationDocument document, string accountId)
    {
        if (document.TerminalRemovalReceipts.Any(receipt =>
                string.Equals(receipt.AccountId, accountId, StringComparison.Ordinal)))
            throw new InvalidOperationException("The account ID has an immutable terminal removal receipt.");
    }

    private async Task<IReadOnlyList<StoredImapSmtpAccount>> ReadAccountsWithTerminalFenceAsync(
        string accountId, CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            var document = await ReadDocumentUnlockedAsync(cancellationToken);
            RequireNoTerminalReceipt(document, accountId);
            return document.Accounts;
        }
        finally
        {
            mutationGate.Release();
        }
    }
    private static bool SerializedAccountsEqualWithOwnedBuffers(
        IReadOnlyList<StoredImapSmtpAccount> first, IReadOnlyList<StoredImapSmtpAccount> second,
        ProfileDocumentBufferScope buffers)
    {
        var typeInfo = AppJsonSerializer.TypeInfo<StoredImapSmtpAccount[]>(ConfigurationJsonOptions);
        var left = buffers.Produce(() => JsonSerializer.SerializeToUtf8Bytes(first.ToArray(), typeInfo));
        var right = buffers.Produce(() => JsonSerializer.SerializeToUtf8Bytes(second.ToArray(), typeInfo));
        try { return left.AsSpan().SequenceEqual(right); }
        catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        finally
        {
            buffers.Clear(left);
            buffers.Clear(right);
        }
    }

    private static bool SerializedDocumentsEqualWithOwnedBuffers(
        AccountConfigurationDocument first, AccountConfigurationDocument second, ProfileDocumentBufferScope buffers)
    {
        var typeInfo = AppJsonSerializer.TypeInfo<AccountConfigurationDocument>(ConfigurationJsonOptions);
        var left = buffers.Produce(() => JsonSerializer.SerializeToUtf8Bytes(first, typeInfo));
        var right = buffers.Produce(() => JsonSerializer.SerializeToUtf8Bytes(second, typeInfo));
        try { return left.AsSpan().SequenceEqual(right); }
        catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        finally
        {
            buffers.Clear(left);
            buffers.Clear(right);
        }
    }

}
