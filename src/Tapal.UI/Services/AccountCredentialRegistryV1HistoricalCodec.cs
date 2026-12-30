using System.Text;
using System.Text.Json;

namespace Tapal.App.Services;

// Deliberately narrow record-aware stage: revision-1 upgradePending with only
// historical holds. It is uncalled and cannot report registry authority.
internal static class AccountCredentialRegistryV1HistoricalCodec
{
    internal sealed record Principal(
        string Kind, string? TenantId, string? UserObjectId,
        string? Issuer, string? PairwiseSubject, string? Subject);

    internal sealed record Hold(
        string RecordId, string AccountId, string? AccountIncarnationId,
        string ProviderProfileId, string AuthenticationKind,
        string CredentialUserName, string BaseSecretName,
        string? WriterGeneration, Principal Principal, string State);

    internal sealed record UpgradePending(
        string AuthorityEpoch, string DocumentRevision,
        string PayloadDigest, string ProposedConfigRevision, Hold[] Records);

    // This is a strict binder and parsed-value canonical writer only for the
    // explicitly named subset. All active/managed states are refused.
    internal static void RequireCanonicalHistoricalUpgradePending(ReadOnlyMemory<byte> payload)
    {
        AccountCredentialRegistryV1RawCodec.RequireBoundedCanonicalLexicalPayload(payload);
        using var json = JsonDocument.Parse(payload,
            new JsonDocumentOptions { MaxDepth = 12 });
        var value = Bind(json.RootElement);
        var writer = new RegistryV1CanonicalUtf8Writer();
        Write(writer, value);
        if (!writer.WrittenSpan.SequenceEqual(payload.Span))
            throw Unsupported();
    }

    internal static UpgradePending Bind(JsonElement root)
    {
        RequireShape(root, "schemaVersion", "authorityEpoch", "revision",
            "previousDigest", "phase", "configuration", "upgradePublication", "records");
        if (RequireUInt64(root.GetProperty("schemaVersion")) != 1 ||
            RequireUInt64(root.GetProperty("revision")) != 1 ||
            RequireString(root.GetProperty("phase")) != "upgradePending")
            throw Unsupported();
        RequireNull(root.GetProperty("previousDigest"));

        var configuration = root.GetProperty("configuration");
        RequireShape(configuration, "schemaVersion", "documentRevision",
            "payloadDigest", "authorityRevision", "authorityDigest");
        if (RequireUInt64(configuration.GetProperty("schemaVersion")) != 2)
            throw Unsupported();
        RequireNull(configuration.GetProperty("authorityRevision"));
        RequireNull(configuration.GetProperty("authorityDigest"));

        var publication = root.GetProperty("upgradePublication");
        RequireShape(publication, "proposedConfigRevision");
        var records = root.GetProperty("records");
        if (records.ValueKind != JsonValueKind.Array || records.GetArrayLength() > 16_384)
            throw Unsupported();

        var holds = new Hold[records.GetArrayLength()];
        string? previousId = null;
        var accountIds = new HashSet<string>(StringComparer.Ordinal);
        var incarnationIds = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var record in records.EnumerateArray())
        {
            var hold = BindHold(record);
            if (previousId is not null &&
                StringComparer.Ordinal.Compare(previousId, hold.RecordId) >= 0)
                throw Unsupported();
            if (!accountIds.Add(hold.AccountId) ||
                (hold.AccountIncarnationId is not null &&
                 !incarnationIds.Add(hold.AccountIncarnationId)))
                throw Unsupported();
            previousId = hold.RecordId;
            holds[index++] = hold;
        }

        return new UpgradePending(
            RequireGuid(root.GetProperty("authorityEpoch")),
            RequireGuid(configuration.GetProperty("documentRevision")),
            RequireDigest(configuration.GetProperty("payloadDigest")),
            RequireGuid(publication.GetProperty("proposedConfigRevision")),
            holds);
    }

    // Composition callers must first run the bounded canonical lexical scan.
    internal static Hold BindHold(JsonElement value)
    {
        RequireShape(value, "recordId", "accountId", "accountIncarnationId",
            "providerProfileId", "authenticationKind", "credentialUserName",
            "baseSecretName", "selectionId", "selectionGeneration",
            "writerGeneration", "principal", "state", "entries", "intent");
        var accountId = RequireString(value.GetProperty("accountId"));
        if (string.IsNullOrWhiteSpace(accountId) || accountId.Length > 4096 ||
            accountId.Trim() != accountId || accountId.Any(char.IsControl))
            throw Unsupported();
        var kind = RequireString(value.GetProperty("authenticationKind"));
        if (kind is not ("basicPassword" or "appPassword" or "oauth2Bearer"))
            throw Unsupported();
        var state = RequireString(value.GetProperty("state"));
        if (state is not ("LegacyUnregisteredHold" or "RestoredUnregisteredHold"))
            throw Unsupported();
        RequireNull(value.GetProperty("selectionId"));
        RequireNull(value.GetProperty("selectionGeneration"));
        RequireNull(value.GetProperty("intent"));
        var entries = value.GetProperty("entries");
        if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() != 0)
            throw Unsupported();

        var incarnationId = RequireOptionalGuid(value.GetProperty("accountIncarnationId"));
        var profileId = RequireString(value.GetProperty("providerProfileId"));
        var principal = BindPrincipal(value.GetProperty("principal"));
        if ((profileId == "microsoft-graph" && incarnationId is not null) !=
                (principal.Kind == "microsoft") ||
            (profileId == "gmail" && incarnationId is not null) !=
                (principal.Kind == "google") ||
            (principal.Kind == "microsoft" && profileId != "microsoft-graph") ||
            (principal.Kind == "google" && profileId != "gmail"))
            throw Unsupported();

        return new Hold(
            RequireGuid(value.GetProperty("recordId")), accountId,
            incarnationId,
            profileId,
            kind,
            RequireString(value.GetProperty("credentialUserName")),
            RequireString(value.GetProperty("baseSecretName")),
            RequireOptionalGuid(value.GetProperty("writerGeneration")),
            principal,
            state);
    }

    private static Principal BindPrincipal(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("kind", out var kindElement))
            throw Unsupported();
        var kind = RequireString(kindElement);
        switch (kind)
        {
            case "none":
                RequireShape(value, "kind");
                return new Principal(kind, null, null, null, null, null);
            case "microsoft":
                RequireShape(value, "kind", "tenantId", "userObjectId",
                    "issuer", "pairwiseSubject");
                var tenantId = RequireCanonicalGuidD(value.GetProperty("tenantId"));
                var userObjectId = RequireCanonicalGuidD(value.GetProperty("userObjectId"));
                var issuer = RequireString(value.GetProperty("issuer"));
                if (issuer != $"https://login.microsoftonline.com/{tenantId}/v2.0")
                    throw Unsupported();
                return new Principal(kind,
                    tenantId,
                    userObjectId,
                    issuer,
                    RequireOptionalString(value.GetProperty("pairwiseSubject")), null);
            case "google":
                RequireShape(value, "kind", "issuer", "subject");
                var googleIssuer = RequireString(value.GetProperty("issuer"));
                var subject = RequireString(value.GetProperty("subject"));
                if (googleIssuer != "https://accounts.google.com" ||
                    subject.Length is < 1 or > 255 ||
                    subject.Any(character => character is < '!' or > '~'))
                    throw Unsupported();
                return new Principal(kind, null, null,
                    googleIssuer, null, subject);
            default:
                throw Unsupported();
        }
    }

    internal static void Write(RegistryV1CanonicalUtf8Writer writer, UpgradePending value)
    {
        writer.WriteByte((byte)'{');
        Property(writer, "schemaVersion"); writer.WriteUInt64(1);
        Property(writer, "authorityEpoch", comma: true); writer.WriteString(value.AuthorityEpoch);
        Property(writer, "revision", comma: true); writer.WriteUInt64(1);
        Property(writer, "previousDigest", comma: true); writer.WriteRaw("null"u8);
        Property(writer, "phase", comma: true); writer.WriteString("upgradePending");
        Property(writer, "configuration", comma: true);
        writer.WriteByte((byte)'{');
        Property(writer, "schemaVersion"); writer.WriteUInt64(2);
        Property(writer, "documentRevision", comma: true); writer.WriteString(value.DocumentRevision);
        Property(writer, "payloadDigest", comma: true); writer.WriteString(value.PayloadDigest);
        Property(writer, "authorityRevision", comma: true); writer.WriteRaw("null"u8);
        Property(writer, "authorityDigest", comma: true); writer.WriteRaw("null"u8);
        writer.WriteByte((byte)'}');
        Property(writer, "upgradePublication", comma: true);
        writer.WriteByte((byte)'{');
        Property(writer, "proposedConfigRevision"); writer.WriteString(value.ProposedConfigRevision);
        writer.WriteByte((byte)'}');
        Property(writer, "records", comma: true);
        writer.WriteByte((byte)'[');
        for (var index = 0; index < value.Records.Length; index++)
        {
            if (index > 0) writer.WriteByte((byte)',');
            Write(writer, value.Records[index]);
        }
        writer.WriteByte((byte)']');
        writer.WriteByte((byte)'}');
    }

    internal static void Write(RegistryV1CanonicalUtf8Writer writer, Hold value)
    {
        writer.WriteByte((byte)'{');
        Property(writer, "recordId"); writer.WriteString(value.RecordId);
        Property(writer, "accountId", comma: true); writer.WriteString(value.AccountId);
        Property(writer, "accountIncarnationId", comma: true);
        WriteOptionalString(writer, value.AccountIncarnationId);
        Property(writer, "providerProfileId", comma: true); writer.WriteString(value.ProviderProfileId);
        Property(writer, "authenticationKind", comma: true); writer.WriteString(value.AuthenticationKind);
        Property(writer, "credentialUserName", comma: true); writer.WriteString(value.CredentialUserName);
        Property(writer, "baseSecretName", comma: true); writer.WriteString(value.BaseSecretName);
        Property(writer, "selectionId", comma: true); writer.WriteRaw("null"u8);
        Property(writer, "selectionGeneration", comma: true); writer.WriteRaw("null"u8);
        Property(writer, "writerGeneration", comma: true);
        WriteOptionalString(writer, value.WriterGeneration);
        Property(writer, "principal", comma: true);
        Write(writer, value.Principal);
        Property(writer, "state", comma: true); writer.WriteString(value.State);
        Property(writer, "entries", comma: true); writer.WriteRaw("[]"u8);
        Property(writer, "intent", comma: true); writer.WriteRaw("null"u8);
        writer.WriteByte((byte)'}');
    }

    private static void Write(RegistryV1CanonicalUtf8Writer writer, Principal value)
    {
        writer.WriteByte((byte)'{');
        Property(writer, "kind"); writer.WriteString(value.Kind);
        if (value.Kind == "microsoft")
        {
            Property(writer, "tenantId", comma: true); writer.WriteString(value.TenantId!);
            Property(writer, "userObjectId", comma: true); writer.WriteString(value.UserObjectId!);
            Property(writer, "issuer", comma: true); writer.WriteString(value.Issuer!);
            Property(writer, "pairwiseSubject", comma: true);
            WriteOptionalString(writer, value.PairwiseSubject);
        }
        else if (value.Kind == "google")
        {
            Property(writer, "issuer", comma: true); writer.WriteString(value.Issuer!);
            Property(writer, "subject", comma: true); writer.WriteString(value.Subject!);
        }
        writer.WriteByte((byte)'}');
    }

    private static void Property(RegistryV1CanonicalUtf8Writer writer, string name,
        bool comma = false)
    {
        if (comma) writer.WriteByte((byte)',');
        writer.WriteString(name);
        writer.WriteByte((byte)':');
    }

    private static void WriteOptionalString(RegistryV1CanonicalUtf8Writer writer, string? value)
    {
        if (value is null) writer.WriteRaw("null"u8);
        else writer.WriteString(value);
    }

    private static void RequireShape(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw Unsupported();
        var iterator = value.EnumerateObject();
        foreach (var name in names)
            if (!iterator.MoveNext() ||
                !string.Equals(iterator.Current.Name, name, StringComparison.Ordinal))
                throw Unsupported();
        if (iterator.MoveNext()) throw Unsupported();
    }

    private static ulong RequireUInt64(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out var result)
            ? result : throw Unsupported();

    private static void RequireNull(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Null) throw Unsupported();
    }

    private static string RequireString(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
            throw Unsupported();
        var result = value.GetString() ?? throw Unsupported();
        if (Encoding.UTF8.GetByteCount(result) > 16_384)
            throw Unsupported();
        return result;
    }

    private static string? RequireOptionalString(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null ? null : RequireString(value);

    private static string RequireGuid(JsonElement value)
    {
        var text = RequireString(value);
        if (text.Length != 32 ||
            text.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            !Guid.TryParseExact(text, "N", out var guid) || guid == Guid.Empty)
            throw Unsupported();
        return text;
    }

    private static string? RequireOptionalGuid(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null ? null : RequireGuid(value);

    private static string RequireCanonicalGuidD(JsonElement value)
    {
        var text = RequireString(value);
        if (!Guid.TryParseExact(text, "D", out var guid) || guid == Guid.Empty ||
            !string.Equals(guid.ToString("D"), text, StringComparison.Ordinal))
            throw Unsupported();
        return text;
    }

    private static string RequireDigest(JsonElement value)
    {
        var text = RequireString(value);
        if (text.Length != 71 || !text.StartsWith("sha256:", StringComparison.Ordinal) ||
            text.Skip(7).Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw Unsupported();
        return text;
    }

    private static InvalidDataException Unsupported() =>
        new("The account-credential registry v1 historical upgrade is unsupported.");
}
