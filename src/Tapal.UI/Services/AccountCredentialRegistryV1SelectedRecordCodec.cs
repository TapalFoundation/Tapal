using System.Text;
using System.Text.Json;

namespace Tapal.App.Services;

// Inert managed-record prerequisite. This validates one isolated Selected record,
// not a registry document, cross-record ownership, or current credential authority.
internal static class AccountCredentialRegistryV1SelectedRecordCodec
{
    internal sealed record Principal(
        string Kind, string? TenantId, string? UserObjectId,
        string? Issuer, string? PairwiseSubject, string? Subject);

    internal sealed record Entry(
        string Role, string Name, string PublicationGeneration,
        string BackendVersion);

    internal sealed record SelectedRecord(
        string RecordId, string AccountId, string AccountIncarnationId,
        string ProviderProfileId, string AuthenticationKind,
        string CredentialUserName, string BaseSecretName,
        string SelectionId, string SelectionGeneration,
        string WriterGeneration, Principal Principal, Entry[] Entries);

    internal static void RequireCanonicalSelectedRecord(ReadOnlyMemory<byte> payload)
    {
        AccountCredentialRegistryV1RawCodec.RequireBoundedCanonicalLexicalPayload(payload);
        using var json = JsonDocument.Parse(payload,
            new JsonDocumentOptions { MaxDepth = 12 });
        var record = Bind(json.RootElement);
        var writer = new RegistryV1CanonicalUtf8Writer();
        Write(writer, record);
        if (!writer.WrittenSpan.SequenceEqual(payload.Span))
            throw Unsupported();
    }

    // Composition callers must first run the bounded canonical lexical scan.
    internal static SelectedRecord Bind(JsonElement value)
    {
        RequireShape(value, "recordId", "accountId", "accountIncarnationId",
            "providerProfileId", "authenticationKind", "credentialUserName",
            "baseSecretName", "selectionId", "selectionGeneration",
            "writerGeneration", "principal", "state", "entries", "intent");

        var accountId = RequireManagedReference(value.GetProperty("accountId"));
        if (accountId.Trim() != accountId || accountId.Any(char.IsControl))
            throw Unsupported();
        var profileId = RequireManagedReference(value.GetProperty("providerProfileId"));
        var authenticationKind = RequireString(value.GetProperty("authenticationKind"));
        if (authenticationKind is not ("basicPassword" or "appPassword" or "oauth2Bearer"))
            throw Unsupported();
        var userName = RequireManagedReference(value.GetProperty("credentialUserName"));
        var baseName = RequireManagedName(value.GetProperty("baseSecretName"));
        var principal = BindPrincipal(value.GetProperty("principal"));
        if ((profileId == "microsoft-graph" && principal.Kind != "microsoft") ||
            (profileId == "gmail" && principal.Kind != "google") ||
            (principal.Kind == "microsoft" && profileId != "microsoft-graph") ||
            (principal.Kind == "google" && profileId != "gmail") ||
            RequireString(value.GetProperty("state")) != "Selected")
            throw Unsupported();
        RequireNull(value.GetProperty("intent"));

        var entriesValue = value.GetProperty("entries");
        if (entriesValue.ValueKind != JsonValueKind.Array)
            throw Unsupported();
        var roles = authenticationKind == "oauth2Bearer"
            ? new[] { "access", "refresh", "metadata" }
            : new[] { "password" };
        if (entriesValue.GetArrayLength() != roles.Length)
            throw Unsupported();
        var entries = new Entry[roles.Length];
        var index = 0;
        foreach (var item in entriesValue.EnumerateArray())
        {
            var expectedName = index switch
            {
                1 => baseName + ".refresh",
                2 => baseName + ".metadata",
                _ => baseName
            };
            RequireManagedName(expectedName);
            entries[index] = BindEntry(item, roles[index], expectedName);
            index++;
        }

        return new SelectedRecord(
            RequireGuid(value.GetProperty("recordId")),
            accountId,
            RequireGuid(value.GetProperty("accountIncarnationId")),
            profileId, authenticationKind, userName, baseName,
            RequireGuid(value.GetProperty("selectionId")),
            RequireGuid(value.GetProperty("selectionGeneration")),
            RequireGuid(value.GetProperty("writerGeneration")),
            principal, entries);
    }

    private static Entry BindEntry(JsonElement value, string expectedRole,
        string expectedName)
    {
        RequireShape(value, "role", "name", "publicationGeneration",
            "backendVersion", "pendingPublicationGeneration", "entryState");
        var role = RequireString(value.GetProperty("role"));
        var name = RequireManagedName(value.GetProperty("name"));
        if (role != expectedRole || name != expectedName ||
            RequireString(value.GetProperty("entryState")) != "present")
            throw Unsupported();
        RequireNull(value.GetProperty("pendingPublicationGeneration"));
        return new Entry(role, name,
            RequireGuid(value.GetProperty("publicationGeneration")),
            RequireBackendVersion(value.GetProperty("backendVersion")));
    }

    internal static Principal BindPrincipal(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("kind", out var kindValue))
            throw Unsupported();
        var kind = RequireString(kindValue);
        switch (kind)
        {
            case "none":
                RequireShape(value, "kind");
                return new Principal(kind, null, null, null, null, null);
            case "microsoft":
                RequireShape(value, "kind", "tenantId", "userObjectId",
                    "issuer", "pairwiseSubject");
                var tenantId = RequireGuidD(value.GetProperty("tenantId"));
                var userObjectId = RequireGuidD(value.GetProperty("userObjectId"));
                var issuer = RequireString(value.GetProperty("issuer"));
                if (issuer != $"https://login.microsoftonline.com/{tenantId}/v2.0")
                    throw Unsupported();
                var pairwiseSubject = RequireOptionalString(value.GetProperty("pairwiseSubject"));
                if (pairwiseSubject is not null &&
                    (pairwiseSubject.Length is < 1 or > 512 ||
                     pairwiseSubject.Any(character => character is < '!' or > '~')))
                    throw Unsupported();
                return new Principal(kind, tenantId, userObjectId, issuer,
                    pairwiseSubject, null);
            case "google":
                RequireShape(value, "kind", "issuer", "subject");
                var googleIssuer = RequireString(value.GetProperty("issuer"));
                var subject = RequireString(value.GetProperty("subject"));
                if (googleIssuer != "https://accounts.google.com" ||
                    subject.Length is < 1 or > 255 ||
                    subject.Any(character => character is < '!' or > '~'))
                    throw Unsupported();
                return new Principal(kind, null, null, googleIssuer, null, subject);
            default:
                throw Unsupported();
        }
    }

    internal static void Write(RegistryV1CanonicalUtf8Writer writer, SelectedRecord value)
    {
        writer.WriteByte((byte)'{');
        Property(writer, "recordId"); writer.WriteString(value.RecordId);
        Property(writer, "accountId", true); writer.WriteString(value.AccountId);
        Property(writer, "accountIncarnationId", true); writer.WriteString(value.AccountIncarnationId);
        Property(writer, "providerProfileId", true); writer.WriteString(value.ProviderProfileId);
        Property(writer, "authenticationKind", true); writer.WriteString(value.AuthenticationKind);
        Property(writer, "credentialUserName", true); writer.WriteString(value.CredentialUserName);
        Property(writer, "baseSecretName", true); writer.WriteString(value.BaseSecretName);
        Property(writer, "selectionId", true); writer.WriteString(value.SelectionId);
        Property(writer, "selectionGeneration", true); writer.WriteString(value.SelectionGeneration);
        Property(writer, "writerGeneration", true); writer.WriteString(value.WriterGeneration);
        Property(writer, "principal", true); Write(writer, value.Principal);
        Property(writer, "state", true); writer.WriteString("Selected");
        Property(writer, "entries", true);
        writer.WriteByte((byte)'[');
        for (var index = 0; index < value.Entries.Length; index++)
        {
            if (index > 0) writer.WriteByte((byte)',');
            Write(writer, value.Entries[index]);
        }
        writer.WriteByte((byte)']');
        Property(writer, "intent", true); writer.WriteRaw("null"u8);
        writer.WriteByte((byte)'}');
    }

    private static void Write(RegistryV1CanonicalUtf8Writer writer, Entry value)
    {
        writer.WriteByte((byte)'{');
        Property(writer, "role"); writer.WriteString(value.Role);
        Property(writer, "name", true); writer.WriteString(value.Name);
        Property(writer, "publicationGeneration", true);
        writer.WriteString(value.PublicationGeneration);
        Property(writer, "backendVersion", true); writer.WriteString(value.BackendVersion);
        Property(writer, "pendingPublicationGeneration", true); writer.WriteRaw("null"u8);
        Property(writer, "entryState", true); writer.WriteString("present");
        writer.WriteByte((byte)'}');
    }

    internal static void Write(RegistryV1CanonicalUtf8Writer writer, Principal value)
    {
        writer.WriteByte((byte)'{');
        Property(writer, "kind"); writer.WriteString(value.Kind);
        if (value.Kind == "microsoft")
        {
            Property(writer, "tenantId", true); writer.WriteString(value.TenantId!);
            Property(writer, "userObjectId", true); writer.WriteString(value.UserObjectId!);
            Property(writer, "issuer", true); writer.WriteString(value.Issuer!);
            Property(writer, "pairwiseSubject", true);
            WriteOptionalString(writer, value.PairwiseSubject);
        }
        else if (value.Kind == "google")
        {
            Property(writer, "issuer", true); writer.WriteString(value.Issuer!);
            Property(writer, "subject", true); writer.WriteString(value.Subject!);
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

    private static void WriteOptionalString(RegistryV1CanonicalUtf8Writer writer,
        string? value)
    {
        if (value is null) writer.WriteRaw("null"u8);
        else writer.WriteString(value);
    }

    internal static void RequireShape(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw Unsupported();
        var iterator = value.EnumerateObject();
        foreach (var name in names)
            if (!iterator.MoveNext() || iterator.Current.Name != name)
                throw Unsupported();
        if (iterator.MoveNext()) throw Unsupported();
    }

    private static void RequireNull(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Null) throw Unsupported();
    }

    internal static string RequireString(JsonElement value)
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

    internal static string RequireManagedReference(JsonElement value)
    {
        var text = RequireString(value);
        if (text.Length == 0 || Encoding.UTF8.GetByteCount(text) > 512)
            throw Unsupported();
        return text;
    }

    internal static string RequireManagedName(JsonElement value) =>
        RequireManagedName(RequireString(value));

    internal static string RequireManagedName(string text)
    {
        if (text.Length is < 1 or > 512 ||
            text[0] == ' ' || text[^1] == ' ' ||
            text.Contains("..", StringComparison.Ordinal) ||
            text.Any(character => character is < ' ' or > '~' or '/' or '\\'))
            throw Unsupported();
        return text;
    }

    internal static string RequireGuid(JsonElement value)
    {
        var text = RequireString(value);
        if (text.Length != 32 ||
            text.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            !Guid.TryParseExact(text, "N", out var guid) || guid == Guid.Empty)
            throw Unsupported();
        return text;
    }

    private static string RequireGuidD(JsonElement value)
    {
        var text = RequireString(value);
        if (!Guid.TryParseExact(text, "D", out var guid) || guid == Guid.Empty ||
            guid.ToString("D") != text)
            throw Unsupported();
        return text;
    }

    internal static string RequireBackendVersion(JsonElement value)
    {
        var text = RequireString(value);
        if (text.Length is < 1 or > 1024 || text.Length % 4 == 1 ||
            text.Any(character => Base64UrlValue(character) < 0))
            throw Unsupported();

        // Unpadded final groups must encode whole bytes with zero unused bits.
        var tail = Base64UrlValue(text[^1]);
        if ((text.Length % 4 == 2 && (tail & 0x0f) != 0) ||
            (text.Length % 4 == 3 && (tail & 0x03) != 0))
            throw Unsupported();
        return text;
    }

    private static int Base64UrlValue(char character) => character switch
    {
        >= 'A' and <= 'Z' => character - 'A',
        >= 'a' and <= 'z' => character - 'a' + 26,
        >= '0' and <= '9' => character - '0' + 52,
        '-' => 62,
        '_' => 63,
        _ => -1
    };

    private static InvalidDataException Unsupported() =>
        new("The account-credential registry v1 managed Selected record is unsupported.");
}
