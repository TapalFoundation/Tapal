using System.Text;
using System.Text.Json;
using HistoricalHold = Tapal.App.Services.AccountCredentialRegistryV1HistoricalCodec.Hold;
using SelectedRecord = Tapal.App.Services.AccountCredentialRegistryV1SelectedRecordCodec.SelectedRecord;

namespace Tapal.App.Services;

// Uncalled composition prerequisite. Only the already reviewed Selected and
// historical-hold record grammars are admitted; every other state is refused.
// Canonical shape does not authenticate a document or grant any authority.
internal static class AccountCredentialRegistryV1ActiveRootCodec
{
    private sealed record Row(SelectedRecord? Selected, HistoricalHold? Historical)
    {
        internal string RecordId => Selected?.RecordId ?? Historical!.RecordId;
    }

    private sealed record ActiveRoot(
        string AuthorityEpoch, ulong Revision, string PreviousDigest,
        string DocumentRevision, string PayloadDigest,
        ulong AuthorityRevision, string AuthorityDigest, Row[] Records);

    internal static void RequireCanonicalActiveSelectedAndHistoricalRegistry(ReadOnlyMemory<byte> payload)
    {
        AccountCredentialRegistryV1RawCodec.RequireBoundedCanonicalLexicalPayload(payload);
        using var json = JsonDocument.Parse(payload,
            new JsonDocumentOptions { MaxDepth = 12 });
        var value = Bind(json.RootElement);
        var writer = new RegistryV1CanonicalUtf8Writer();
        Write(writer, value);
        if (!writer.WrittenSpan.SequenceEqual(payload.Span)) throw Unsupported();
    }

    private static ActiveRoot Bind(JsonElement root)
    {
        RequireShape(root, "schemaVersion", "authorityEpoch", "revision",
            "previousDigest", "phase", "configuration", "upgradePublication", "records");
        var revision = RequireUInt64(root.GetProperty("revision"));
        if (RequireUInt64(root.GetProperty("schemaVersion")) != 1 || revision < 2 ||
            RequireString(root.GetProperty("phase")) != "active" ||
            root.GetProperty("upgradePublication").ValueKind != JsonValueKind.Null)
            throw Unsupported();
        var previousDigest = RequireDigest(root.GetProperty("previousDigest"));

        var configuration = root.GetProperty("configuration");
        RequireShape(configuration, "schemaVersion", "documentRevision",
            "payloadDigest", "authorityRevision", "authorityDigest");
        if (RequireUInt64(configuration.GetProperty("schemaVersion")) != 3) throw Unsupported();
        var authorityRevision = RequireUInt64(configuration.GetProperty("authorityRevision"));
        var authorityDigest = RequireDigest(configuration.GetProperty("authorityDigest"));
        if (authorityRevision == 0 || authorityRevision >= revision ||
            (authorityRevision == revision - 1 && authorityDigest != previousDigest))
            throw Unsupported();

        var records = root.GetProperty("records");
        if (records.ValueKind != JsonValueKind.Array || records.GetArrayLength() > 16_384)
            throw Unsupported();
        var rows = new Row[records.GetArrayLength()];
        var selectedAccounts = new HashSet<string>(StringComparer.Ordinal);
        var selections = new HashSet<string>(StringComparer.Ordinal);
        var managedNames = new HashSet<string>(StringComparer.Ordinal);
        var foldedManagedNames = new HashSet<string>(StringComparer.Ordinal);
        var historicalNames = new HashSet<string>(StringComparer.Ordinal);
        var foldedHistoricalNames = new HashSet<string>(StringComparer.Ordinal);
        string? previousId = null;
        var index = 0;
        foreach (var record in records.EnumerateArray())
        {
            if (record.ValueKind != JsonValueKind.Object ||
                !record.TryGetProperty("state", out var stateValue)) throw Unsupported();
            var state = RequireString(stateValue);
            Row row;
            if (state == "Selected")
            {
                var selected = AccountCredentialRegistryV1SelectedRecordCodec.Bind(record);
                if (!selectedAccounts.Add(selected.AccountId) || !selections.Add(selected.SelectionId))
                    throw Unsupported();
                foreach (var entry in selected.Entries)
                    if (!managedNames.Add(entry.Name) || !foldedManagedNames.Add(FoldAscii(entry.Name)))
                        throw Unsupported();
                row = new Row(selected, null);
            }
            else if (state is "LegacyUnregisteredHold" or "RestoredUnregisteredHold")
            {
                var historical = AccountCredentialRegistryV1HistoricalCodec.BindHold(record);
                ReserveHistoricalName(historical.BaseSecretName);
                if (historical.AuthenticationKind == "oauth2Bearer")
                {
                    ReserveHistoricalName(historical.BaseSecretName + ".refresh");
                    ReserveHistoricalName(historical.BaseSecretName + ".metadata");
                }
                row = new Row(null, historical);
            }
            else throw Unsupported();

            if (previousId is not null && StringComparer.Ordinal.Compare(previousId, row.RecordId) >= 0)
                throw Unsupported();
            previousId = row.RecordId;
            rows[index++] = row;
        }

        // Historical duplicates remain holds. They are reservations for this
        // wire comparison only, never invented backend entries or native alias proof.
        if (managedNames.Overlaps(historicalNames) || foldedManagedNames.Overlaps(foldedHistoricalNames))
            throw Unsupported();

        return new ActiveRoot(RequireGuid(root.GetProperty("authorityEpoch")), revision, previousDigest,
            RequireGuid(configuration.GetProperty("documentRevision")),
            RequireDigest(configuration.GetProperty("payloadDigest")),
            authorityRevision, authorityDigest, rows);

        void ReserveHistoricalName(string name)
        {
            historicalNames.Add(name);
            foldedHistoricalNames.Add(FoldAscii(name));
        }
    }

    private static void Write(RegistryV1CanonicalUtf8Writer writer, ActiveRoot value)
    {
        writer.WriteByte((byte)'{');
        Property(writer, "schemaVersion"); writer.WriteUInt64(1);
        Property(writer, "authorityEpoch", true); writer.WriteString(value.AuthorityEpoch);
        Property(writer, "revision", true); writer.WriteUInt64(value.Revision);
        Property(writer, "previousDigest", true); writer.WriteString(value.PreviousDigest);
        Property(writer, "phase", true); writer.WriteString("active");
        Property(writer, "configuration", true);
        writer.WriteByte((byte)'{');
        Property(writer, "schemaVersion"); writer.WriteUInt64(3);
        Property(writer, "documentRevision", true); writer.WriteString(value.DocumentRevision);
        Property(writer, "payloadDigest", true); writer.WriteString(value.PayloadDigest);
        Property(writer, "authorityRevision", true); writer.WriteUInt64(value.AuthorityRevision);
        Property(writer, "authorityDigest", true); writer.WriteString(value.AuthorityDigest);
        writer.WriteByte((byte)'}');
        Property(writer, "upgradePublication", true); writer.WriteRaw("null"u8);
        Property(writer, "records", true);
        writer.WriteByte((byte)'[');
        for (var index = 0; index < value.Records.Length; index++)
        {
            if (index > 0) writer.WriteByte((byte)',');
            var row = value.Records[index];
            if (row.Selected is not null)
                AccountCredentialRegistryV1SelectedRecordCodec.Write(writer, row.Selected);
            else
                AccountCredentialRegistryV1HistoricalCodec.Write(writer, row.Historical!);
        }
        writer.WriteByte((byte)']');
        writer.WriteByte((byte)'}');
    }

    private static void Property(RegistryV1CanonicalUtf8Writer writer, string name, bool comma = false)
    {
        if (comma) writer.WriteByte((byte)',');
        writer.WriteString(name);
        writer.WriteByte((byte)':');
    }

    private static void RequireShape(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Unsupported();
        var iterator = value.EnumerateObject();
        foreach (var name in names)
            if (!iterator.MoveNext() || iterator.Current.Name != name) throw Unsupported();
        if (iterator.MoveNext()) throw Unsupported();
    }

    private static ulong RequireUInt64(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out var result)
            ? result : throw Unsupported();

    private static string RequireString(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) throw Unsupported();
        var text = value.GetString() ?? throw Unsupported();
        if (Encoding.UTF8.GetByteCount(text) > 16_384) throw Unsupported();
        return text;
    }

    private static string RequireGuid(JsonElement value)
    {
        var text = RequireString(value);
        if (text.Length != 32 ||
            text.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            !Guid.TryParseExact(text, "N", out var guid) || guid == Guid.Empty) throw Unsupported();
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

    private static string FoldAscii(string value)
    {
        var folded = value.ToCharArray();
        for (var index = 0; index < folded.Length; index++)
            if (folded[index] is >= 'A' and <= 'Z') folded[index] = (char)(folded[index] + ('a' - 'A'));
        return new string(folded);
    }

    private static InvalidDataException Unsupported() =>
        new("The account-credential registry v1 active Selected/historical root is unsupported.");
}
