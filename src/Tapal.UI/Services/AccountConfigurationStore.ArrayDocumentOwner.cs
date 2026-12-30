using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed partial class AccountConfigurationStore
{
    // Owns both supported decrypted payload roots and the one publication path.
    private sealed class AccountArrayDocumentOwner(EncryptedPrivateJsonFileStore privateFileStore)
    {
        internal Task<AccountConfigurationPayload?> ReadForMutationAsync(
            CancellationToken cancellationToken) =>
            privateFileStore.LoadAsync<AccountConfigurationPayload>(
                AppJsonSerializer.TypeInfo<AccountConfigurationPayload>(JsonOptions),
                ConfigurationPayloadIsValid,
                // The generic loader must not migrate before the owner can
                // compare the current array and return the published revision.
                // ReadDocumentUnlockedAsync promotes legacy arrays once while
                // the configuration process lock is held.
                static (_, _) => Task.CompletedTask,
                cancellationToken,
                MaximumAccountConfigurationFileBytes,
                rawJsonValidator: RequireUniqueJsonMembers);

        internal Task<AccountConfigurationPayload?> ReadForRestoredObservationAsync(
            CancellationToken cancellationToken) =>
            privateFileStore.LoadAsync(
                AppJsonSerializer.TypeInfo<AccountConfigurationPayload>(JsonOptions),
                ConfigurationPayloadIsValid,
                static (_, _) => Task.CompletedTask,
                cancellationToken,
                MaximumAccountConfigurationFileBytes,
                rawJsonValidator: RequireUniqueJsonMembers);

        // Recovery discovery cannot promote a plaintext or encrypted legacy
        // array into evidence for an operation whose caller lost its identity.
        internal Task<AccountConfigurationPayload?> ReadForAuthenticatedRecoveryObservationAsync(
            CancellationToken cancellationToken) =>
            privateFileStore.LoadAuthenticatedAsync(
                AppJsonSerializer.TypeInfo<AccountConfigurationPayload>(JsonOptions),
                AuthenticatedRecoveryPayloadIsValid,
                cancellationToken,
                MaximumAccountConfigurationFileBytes,
                // All private documents use this exact five-member AES-GCM
                // envelope. The validator rejects plaintext and unknown fields.
                ContactMergeRecoveryJsonValidator.ValidateEnvelope,
                RequireBoundedAuthenticatedRecoveryJson);

        // Read-only credential-authority prerequisite. Digest the exact decrypted
        // schema-2 bytes inside the authenticated loader's raw callback; the
        // loader clears that buffer before this method returns.
        internal async Task<(string Revision, string Digest)?> ReadExactAuthenticatedSchema2DigestAsync(
            CancellationToken cancellationToken)
        {
            string? payloadDigest = null;
            var payload = await privateFileStore.LoadAuthenticatedAsync(
                AppJsonSerializer.TypeInfo<AccountConfigurationPayload>(JsonOptions),
                AuthenticatedRecoveryPayloadIsValid,
                cancellationToken,
                MaximumAccountConfigurationFileBytes,
                ValidateExactSchema2Envelope,
                json =>
                {
                    RequireBoundedAuthenticatedRecoveryJson(json);
                    using var hasherOwner = ProfileDocumentPhysicalScope<IncrementalHash>.Acquire(() => IncrementalHash.CreateHash(HashAlgorithmName.SHA256));
                    var hasher = hasherOwner.Actual;
                    try
                    {
                        hasher.AppendData(ExactConfigurationDigestDomain);
                        hasher.AppendData(json.Span);
                        payloadDigest = "sha256:" +
                            Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                    }
                    catch (Exception bodyFailure)
                    {
                        hasherOwner.RecordBodyFailure(bodyFailure);
                        throw;
                    }
                },
                classifyUnavailableKeyRead: true);

            if (payload is null) return null;
            if (payloadDigest is null)
                throw new InvalidDataException(
                    "The authenticated account configuration digest is unavailable.");
            return (payload.Document.DocumentRevision, payloadDigest);
        }

        private static readonly byte[] ExactConfigurationDigestDomain =
            Encoding.ASCII.GetBytes("Tapal.AccountConfiguration.Payload.v1\0");

        private static void ValidateExactSchema2Envelope(ReadOnlyMemory<byte> json)
        {
            try
            {
                ContactMergeRecoveryJsonValidator.ValidateEnvelope(json);
            }
            catch (FormatException exception)
            {
                // GetInt32 can reject an out-of-range numeric envelope version
                // before the authenticated loader reaches its typed binding.
                throw new InvalidDataException(
                    "The authenticated account configuration envelope is malformed.", exception);
            }
        }

        private static bool AuthenticatedRecoveryPayloadIsValid(AccountConfigurationPayload candidate) =>
            !candidate.IsLegacyArray &&
            candidate.Document is { } document &&
            ConfigurationDocumentIsValid(document) &&
            document.ExtensionData is not { Count: > 0 } &&
            document.Accounts.All(account =>
                account.ExtensionData is not { Count: > 0 }) &&
            document.TerminalRemovalReceipts.All(receipt =>
                receipt.ExtensionData is not { Count: > 0 });

        internal Task<byte[]> EncryptForPublicationAsync(
            AccountConfigurationDocument document,
            CancellationToken cancellationToken, ProfileDocumentBufferScope? returnedBufferOwner = null)
        {
            return privateFileStore.EncryptToUtf8JsonAsync(
                new AccountConfigurationPayload(document, false),
                AppJsonSerializer.TypeInfo<AccountConfigurationPayload>(JsonOptions),
                cancellationToken, returnedBufferOwner);
        }

        private static void RequireUniqueJsonMembers(ReadOnlyMemory<byte> json)
        {
            using var documentOwner = ProfileDocumentPhysicalScope<JsonDocument>.Acquire(() => JsonDocument.Parse(json));
            var document = documentOwner.Actual;
            try
            {
                RequireUniqueMembers(document.RootElement);
                RequireSupportedNestedMembers(document.RootElement);
            }
            catch (Exception documentBodyFailure)
            {
                documentOwner.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }

        private static void RequireBoundedAuthenticatedRecoveryJson(ReadOnlyMemory<byte> json)
        {
            const int maximumTokens = 1_000_000;
            const int maximumDepth = 32;
            const int maximumStringBytes = 4 * 1024 * 1024;
            const int maximumArrayItems = 4096;
            const int maximumObjectMembers = 128;

            var reader = new Utf8JsonReader(json.Span,
                new JsonReaderOptions { MaxDepth = maximumDepth });
            var tokens = 0;
            while (reader.Read())
            {
                if (++tokens > maximumTokens ||
                    ((reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName) &&
                     reader.ValueSpan.Length > maximumStringBytes))
                    throw new InvalidDataException(
                        "The account-removal recovery document exceeds its supported shape.");
            }

            using var documentOwner = ProfileDocumentPhysicalScope<JsonDocument>.Acquire(() => JsonDocument.Parse(json,
                new JsonDocumentOptions { MaxDepth = maximumDepth }));
            var document = documentOwner.Actual;
            try
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException(
                        "An authenticated current account configuration document is required.");
                RequireBoundedRecoveryShape(root, maximumArrayItems, maximumObjectMembers);
                RequireUniqueMembers(root);
                var names = root.EnumerateObject().Select(property => property.Name).ToArray();
                if (names.Length != 4 ||
                    names.Any(name => name is not ("schemaVersion" or "documentRevision" or
                        "accounts" or "terminalRemovalReceipts")) ||
                    !TryGetMember(root, "schemaVersion", out var schema) ||
                    schema.ValueKind != JsonValueKind.Number ||
                    !schema.TryGetInt32(out var version) || version != AccountConfigurationSchemaVersion ||
                    !TryGetMember(root, "documentRevision", out var revision) ||
                    revision.ValueKind != JsonValueKind.String ||
                    !TryGetMember(root, "accounts", out var accounts) ||
                    accounts.ValueKind != JsonValueKind.Array ||
                    accounts.GetArrayLength() > MaximumConfiguredAccounts ||
                    !TryGetMember(root, "terminalRemovalReceipts", out var receipts) ||
                    receipts.ValueKind != JsonValueKind.Array ||
                    receipts.GetArrayLength() > MaximumTerminalReceipts)
                    throw new InvalidDataException(
                        "The account-removal recovery document is not a supported current schema.");
                RequireSupportedNestedMembers(root);
            }
            catch (Exception bodyFailure)
            {
                documentOwner.RecordBodyFailure(bodyFailure);
                throw;
            }
        }

        private static void RequireBoundedRecoveryShape(JsonElement value, int maximumArrayItems,
            int maximumObjectMembers)
        {
            if (value.ValueKind == JsonValueKind.Array)
            {
                if (value.GetArrayLength() > maximumArrayItems)
                    throw new InvalidDataException("The account-removal recovery array exceeds its limit.");
                foreach (var item in value.EnumerateArray())
                    RequireBoundedRecoveryShape(item, maximumArrayItems, maximumObjectMembers);
            }
            else if (value.ValueKind == JsonValueKind.Object)
            {
                var members = 0;
                foreach (var member in value.EnumerateObject())
                {
                    if (++members > maximumObjectMembers)
                        throw new InvalidDataException("The account-removal recovery object exceeds its limit.");
                    RequireBoundedRecoveryShape(member.Value, maximumArrayItems, maximumObjectMembers);
                }
            }
        }

        // The account itself retains unknown members through JsonExtensionData.
        // Its recognized nested records do not: reject an unknown nested member
        // before a legacy migration, generation repair, or ordinary write can
        // deserialize and silently erase it. The generated metadata supplies
        // each record's actual JSON names, including the configured Web casing.
        private static void RequireSupportedNestedMembers(JsonElement root)
        {
            JsonElement accounts;
            if (root.ValueKind == JsonValueKind.Array)
                accounts = root;
            else if (root.ValueKind == JsonValueKind.Object &&
                TryGetMember(root, "accounts", out var member))
                accounts = member;
            else
                return; // The outer encrypted envelope has no accounts member.

            if (accounts.ValueKind != JsonValueKind.Array)
                return; // Typed validation rejects an unsupported document.
            if (root.ValueKind == JsonValueKind.Object)
                RequireMembers(root, "schemaVersion", "documentRevision", "accounts", "terminalRemovalReceipts");

            var accountType = AppJsonSerializer.TypeInfo<StoredImapSmtpAccount>(JsonOptions);
            foreach (var account in accounts.EnumerateArray())
            {
                if (account.ValueKind == JsonValueKind.Object)
                    RequireObjectMembers(account, accountType, allowUnknownMembers: true);
            }
            if (root.ValueKind == JsonValueKind.Object &&
                TryGetMember(root, "terminalRemovalReceipts", out var receipts) &&
                receipts.ValueKind == JsonValueKind.Array)
            {
                var receiptType = AppJsonSerializer.TypeInfo<AccountConfigurationTerminalReceipt>(JsonOptions);
                foreach (var receipt in receipts.EnumerateArray())
                    if (receipt.ValueKind == JsonValueKind.Object)
                    {
                        RequireMembers(receipt, "accountId", "operationId", "localGeneration", "mode",
                            "accountIncarnationId", "reviewedProviderProfileId", "reviewedPrimaryAddress",
                            "reviewedWriterGeneration", "removalWriterGeneration", "credentialWitness",
                            "completionEvidenceDigest", "completedAtUtc");
                        // An explicit null would be omitted by the new optional
                        // member on an ordinary write; leave that receipt intact.
                        if (TryGetMember(receipt, "reviewedProviderKind", out var reviewedKind) &&
                            reviewedKind.ValueKind == JsonValueKind.Null)
                            throw new InvalidDataException(
                                "The terminal reviewed provider kind is malformed and was left unchanged.");
                        if (TryGetMember(receipt, "principalSnapshot", out var snapshot))
                        {
                            // An explicit null cannot become an omitted legacy
                            // field on the next ordinary document publication.
                            if (snapshot.ValueKind != JsonValueKind.Object)
                                throw new InvalidDataException(
                                    "The terminal principal snapshot is malformed and was left unchanged.");
                            RequireMembers(snapshot, "schemaVersion", "microsoftPrincipal", "googlePrincipal");
                            var snapshotType = AppJsonSerializer.TypeInfo<AccountConfigurationTerminalPrincipalSnapshot>(JsonOptions);
                            var modeled = JsonSerializer.Deserialize(snapshot.GetRawText(), snapshotType) ??
                                throw new InvalidDataException(
                                    "The terminal principal snapshot could not be bound and was left unchanged.");
                            using var roundTripOwner = ProfileDocumentPhysicalScope<JsonDocument>.Acquire(() => JsonDocument.Parse(JsonSerializer.Serialize(modeled, snapshotType)));
                            var roundTrip = roundTripOwner.Actual;
                            try
                            {
                                if (!JsonElement.DeepEquals(snapshot, roundTrip.RootElement))
                                    throw new InvalidDataException(
                                        "The terminal principal snapshot would change during publication.");
                            }
                            catch (Exception documentBodyFailure)
                            {
                                roundTripOwner.RecordBodyFailure(documentBodyFailure);
                                throw;
                            }
                        }
                        RequireObjectMembers(receipt, receiptType, allowUnknownMembers: true);
                    }
            }
        }

        private static void RequireMembers(JsonElement value, params string[] names)
        {
            foreach (var name in names)
                if (!TryGetMember(value, name, out _))
                    throw new InvalidDataException(
                        "The account configuration document is missing a required member and was left unchanged.");
        }

        private static bool TryGetMember(JsonElement value, string name, out JsonElement member)
        {
            foreach (var property in value.EnumerateObject())
            {
                if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                member = property.Value;
                return true;
            }
            member = default;
            return false;
        }

        private static void RequireObjectMembers(JsonElement value, JsonTypeInfo typeInfo,
            bool allowUnknownMembers = false)
        {
            List<JsonProperty>? readOnlyMembers = null;
            foreach (var property in value.EnumerateObject())
            {
                var modeled = typeInfo.Properties.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, property.Name, StringComparison.OrdinalIgnoreCase));
                if (modeled is null)
                {
                    if (allowUnknownMembers)
                        continue;
                    throw new InvalidDataException(
                        "The account configuration contains an unrecognized nested JSON member and was left unchanged.");
                }

                RequireNestedMember(property.Value, modeled.PropertyType);
                if (modeled.Set is null)
                    (readOnlyMembers ??= []).Add(property);
            }
            if (readOnlyMembers is null) return;

            // A modeled getter can be emitted by an older writer but ignored
            // while reading. Carry it only when this binary recomputes the
            // exact same JSON value; otherwise a rewrite would silently alter
            // a security-relevant value it did not bind.
            var rebound = JsonSerializer.Deserialize(value.GetRawText(), typeInfo) ??
                throw new InvalidDataException("A computed account configuration value is unsupported.");
            using var roundTripOwner = ProfileDocumentPhysicalScope<JsonDocument>.Acquire(() => JsonDocument.Parse(JsonSerializer.Serialize(rebound, typeInfo)));
            var roundTrip = roundTripOwner.Actual;
            try
            {
                foreach (var property in readOnlyMembers)
                {
                    if (!TryGetMember(roundTrip.RootElement, property.Name, out var recomputed) ||
                        !JsonElement.DeepEquals(property.Value, recomputed))
                        throw new InvalidDataException(
                            "A computed account configuration value would change during publication.");
                }
            }
            catch (Exception documentBodyFailure)
            {
                roundTripOwner.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }

        private static void RequireNestedMember(JsonElement value, Type memberType)
        {
            if (memberType == typeof(SyncPolicy))
                RequireKnownObject<SyncPolicy>(value);
            else if (memberType == typeof(MailSpecialFolderViewPolicy))
            {
                RequireKnownObject<MailSpecialFolderViewPolicy>(value);
                if (value.ValueKind == JsonValueKind.Object)
                    RequireMembers(value, "showSentFolder", "showDraftsFolder",
                        "includeJunkInAllMail", "includeTrashInAllMail");
            }
            else if (memberType == typeof(SyncHealth))
                RequireKnownObject<SyncHealth>(value);
            else if (memberType == typeof(ProviderSyncSummary))
                RequireKnownObject<ProviderSyncSummary>(value);
            else if (memberType == typeof(ProviderContentSyncOutcomes))
                RequireKnownObject<ProviderContentSyncOutcomes>(value);
            else if (memberType == typeof(ProviderContactFolderSelection))
                RequireKnownObject<ProviderContactFolderSelection>(value);
            else if (memberType == typeof(MicrosoftOAuthPrincipal))
                RequireKnownObject<MicrosoftOAuthPrincipal>(value);
            else if (memberType == typeof(GoogleOAuthPrincipal))
                RequireKnownObject<GoogleOAuthPrincipal>(value);
            else if (memberType == typeof(PendingAccountRemoval))
                RequireKnownObject<PendingAccountRemoval>(value);
            else if (memberType == typeof(PendingRemovalCredentialWitness))
                RequireKnownObject<PendingRemovalCredentialWitness>(value);
            else if (memberType == typeof(AccountConfigurationTerminalPrincipalSnapshot))
                RequireKnownObject<AccountConfigurationTerminalPrincipalSnapshot>(value);
            else if (memberType == typeof(NotificationSoundSelection))
                RequireKnownObject<NotificationSoundSelection>(value);
            else if (memberType == typeof(IReadOnlyList<MailIdentity>))
            {
                RequireKnownArray<MailIdentity>(value);
                if (value.ValueKind == JsonValueKind.Array)
                    foreach (var identity in value.EnumerateArray())
                        if (TryGetMember(identity, "recipientDefaultsContractVersion", out var contract) &&
                            (contract.ValueKind != JsonValueKind.Number || !contract.TryGetInt32(out var version) ||
                             version != MailIdentity.CurrentRecipientDefaultsContractVersion))
                            throw new InvalidDataException("The identity defaults contract is unsupported and was left unchanged.");
            }
            else if (memberType == typeof(IReadOnlyList<MailIdentityRecipientDefaults>))
            {
                if (value.ValueKind == JsonValueKind.Array &&
                    value.GetArrayLength() > MailIdentityRecipientDefaults.MaximumRecipientDefaultsItems)
                    throw new InvalidDataException("The identity defaults collection exceeds the existing identity recovery capacity.");
                RequireKnownArray<MailIdentityRecipientDefaults>(value);
            }
            else if (memberType == typeof(IReadOnlyList<SyncHealthTimelineEntry>))
                RequireKnownArray<SyncHealthTimelineEntry>(value);
            else if (memberType != typeof(IReadOnlyList<string>) &&
                     memberType != typeof(Dictionary<string, JsonElement>) &&
                     (value.ValueKind == JsonValueKind.Object || value.ValueKind == JsonValueKind.Array))
                throw new InvalidDataException(
                    "The account configuration contains an unsupported nested JSON shape and was left unchanged.");
        }

        private static void RequireKnownArray<T>(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Null)
                return;
            if (value.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("The account configuration contains an invalid nested JSON array.");
            foreach (var item in value.EnumerateArray())
                RequireKnownObject<T>(item);
        }

        private static void RequireKnownObject<T>(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Null)
                return;
            if (value.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The account configuration contains an invalid nested JSON object.");
            RequireObjectMembers(value, AppJsonSerializer.TypeInfo<T>(JsonOptions));
        }

        private static void RequireUniqueMembers(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                // Web JSON property binding is case-insensitive. Either an
                // exact duplicate or a case collision could select one value
                // and erase the other during a later account publication.
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                        throw new InvalidDataException(
                            "The account configuration contains duplicate JSON members and was left unchanged.");
                    RequireUniqueMembers(property.Value);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                    RequireUniqueMembers(item);
            }
        }
    }
}
