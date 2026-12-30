using System.Text.Json;
using HistoricalCodec = Tapal.App.Services.AccountCredentialRegistryV1HistoricalCodec;
using SelectedCodec = Tapal.App.Services.AccountCredentialRegistryV1SelectedRecordCodec;
using ManagedCodec = Tapal.App.Services.AccountCredentialRegistryV1ManagedRecordCodec;

namespace Tapal.App.Services;

// Complete inert wire entry: parsed shape and canonical bytes alone provide no
// authentication, current configuration binding, anchor or backend authority.
internal static class AccountCredentialRegistryV1Codec
{
    private abstract record Root;
    private sealed record UpgradeRoot(HistoricalCodec.UpgradePending Value) : Root;
    private sealed record ActiveRoot(string AuthorityEpoch, ulong Revision, string PreviousDigest,
        string DocumentRevision, string PayloadDigest, ulong AuthorityRevision,
        string AuthorityDigest, Row[] Records) : Root;

    private abstract record Row
    {
        internal abstract string RecordId { get; }
        internal abstract string AccountId { get; }
        internal abstract string? SelectionId { get; }
        internal abstract string? SelectionGeneration { get; }
        internal abstract string State { get; }
        internal abstract IEnumerable<string> ManagedNames { get; }
    }

    private sealed record SelectedRow(SelectedCodec.SelectedRecord Value) : Row
    {
        internal override string RecordId => Value.RecordId;
        internal override string AccountId => Value.AccountId;
        internal override string? SelectionId => Value.SelectionId;
        internal override string? SelectionGeneration => Value.SelectionGeneration;
        internal override string State => "Selected";
        internal override IEnumerable<string> ManagedNames => Value.Entries.Select(entry => entry.Name);
    }

    private sealed record HistoricalRow(HistoricalCodec.Hold Value) : Row
    {
        internal override string RecordId => Value.RecordId;
        internal override string AccountId => Value.AccountId;
        internal override string? SelectionId => null;
        internal override string? SelectionGeneration => null;
        internal override string State => Value.State;
        internal override IEnumerable<string> ManagedNames => [];
    }

    private sealed record ManagedRow(ManagedCodec.Record Value) : Row
    {
        internal override string RecordId => Value.Identity.RecordId;
        internal override string AccountId => Value.Identity.AccountId;
        internal override string? SelectionId => Value.Identity.SelectionId;
        internal override string? SelectionGeneration => Value.Identity.SelectionGeneration;
        internal override string State => ManagedCodec.StateName(Value.State);
        internal override IEnumerable<string> ManagedNames => Value.Entries.Select(entry => entry.Name);
    }

    // Uncalled; no parsed records or positive observation escape this entry.
    internal static void RequireCanonicalRegistry(ReadOnlyMemory<byte> payload) =>
        RequireCanonicalRegistryCore(payload, forObservation: false);

    internal static void RequireCanonicalRegistryForObservation(ReadOnlyMemory<byte> payload) =>
        RequireCanonicalRegistryCore(payload, forObservation: true);

    private static void RequireCanonicalRegistryCore(ReadOnlyMemory<byte> payload, bool forObservation)
    {
        if (forObservation)
            AccountCredentialRegistryV1RawCodec.RequireBoundedCanonicalLexicalPayloadForObservation(payload);
        else
            AccountCredentialRegistryV1RawCodec.RequireBoundedCanonicalLexicalPayload(payload);
        using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 12 });
        var value = Bind(json.RootElement);
        var writer = forObservation
            ? RegistryV1CanonicalUtf8Writer.CreateFixedCapacity()
            : new RegistryV1CanonicalUtf8Writer();
        Exception? bodyFailure = null;
        try
        {
            Write(writer, value);
            if (!(forObservation ? writer.WrittenEquals(payload.Span) :
                writer.WrittenSpan.SequenceEqual(payload.Span))) throw Unsupported();
        }
        catch (Exception error)
        {
            bodyFailure = error;
            throw;
        }
        finally
        {
            if (forObservation) writer.RetireFixedCapacity(bodyFailure);
        }
    }

    private static Root Bind(JsonElement root)
    {
        SelectedCodec.RequireShape(root, "schemaVersion", "authorityEpoch", "revision",
            "previousDigest", "phase", "configuration", "upgradePublication", "records");
        var phase = SelectedCodec.RequireString(root.GetProperty("phase"));
        if (phase == "upgradePending")
        {
            var upgrade = HistoricalCodec.Bind(root);
            if (upgrade.DocumentRevision == upgrade.ProposedConfigRevision) throw Unsupported();
            return new UpgradeRoot(upgrade);
        }
        if (phase != "active" || UInt64(root.GetProperty("schemaVersion")) != 1) throw Unsupported();
        var revision = UInt64(root.GetProperty("revision"));
        if (revision < 2 || root.GetProperty("upgradePublication").ValueKind != JsonValueKind.Null) throw Unsupported();
        var previousDigest = Digest(root.GetProperty("previousDigest"));
        var configuration = root.GetProperty("configuration");
        SelectedCodec.RequireShape(configuration, "schemaVersion", "documentRevision",
            "payloadDigest", "authorityRevision", "authorityDigest");
        if (UInt64(configuration.GetProperty("schemaVersion")) != 3) throw Unsupported();
        var authorityRevision = UInt64(configuration.GetProperty("authorityRevision"));
        var authorityDigest = Digest(configuration.GetProperty("authorityDigest"));
        if (authorityRevision == 0 || authorityRevision >= revision ||
            (authorityRevision == revision - 1 && authorityDigest != previousDigest)) throw Unsupported();
        var recordsValue = root.GetProperty("records");
        if (recordsValue.ValueKind != JsonValueKind.Array || recordsValue.GetArrayLength() > 16_384) throw Unsupported();
        var rows = new Row[recordsValue.GetArrayLength()];
        var byId = new Dictionary<string, Row>(StringComparer.Ordinal);
        var accounts = new Dictionary<string, List<Row>>(StringComparer.Ordinal);
        var selections = new HashSet<string>(StringComparer.Ordinal);
        var managedNames = new HashSet<string>(StringComparer.Ordinal);
        var foldedManagedNames = new HashSet<string>(StringComparer.Ordinal);
        var historicalNames = new HashSet<string>(StringComparer.Ordinal);
        var foldedHistoricalNames = new HashSet<string>(StringComparer.Ordinal);
        string? previousId = null;
        var index = 0;
        foreach (var item in recordsValue.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("state", out var stateValue)) throw Unsupported();
            var state = SelectedCodec.RequireString(stateValue);
            Row row = state switch
            {
                "Selected" => new SelectedRow(SelectedCodec.Bind(item)),
                "LegacyUnregisteredHold" or "RestoredUnregisteredHold" => new HistoricalRow(HistoricalCodec.BindHold(item)),
                _ => new ManagedRow(ManagedCodec.Bind(item))
            };
            if (previousId is not null && StringComparer.Ordinal.Compare(previousId, row.RecordId) >= 0) throw Unsupported();
            previousId = row.RecordId;
            if (!byId.TryAdd(row.RecordId, row) || (row.SelectionId is not null && !selections.Add(row.SelectionId))) throw Unsupported();
            if (!accounts.TryGetValue(row.AccountId, out var group)) accounts.Add(row.AccountId, group = []);
            group.Add(row);
            foreach (var name in row.ManagedNames)
                if (!managedNames.Add(name) || !foldedManagedNames.Add(FoldAscii(name))) throw Unsupported();
            if (row is HistoricalRow historical)
            {
                ReserveHistorical(historical.Value.BaseSecretName);
                if (historical.Value.AuthenticationKind == "oauth2Bearer")
                {
                    ReserveHistorical(historical.Value.BaseSecretName + ".refresh");
                    ReserveHistorical(historical.Value.BaseSecretName + ".metadata");
                }
            }
            rows[index++] = row;
        }
        if (managedNames.Overlaps(historicalNames) || foldedManagedNames.Overlaps(foldedHistoricalNames)) throw Unsupported();
        ValidateGroups(accounts, byId);
        return new ActiveRoot(SelectedCodec.RequireGuid(root.GetProperty("authorityEpoch")), revision, previousDigest,
            SelectedCodec.RequireGuid(configuration.GetProperty("documentRevision")), Digest(configuration.GetProperty("payloadDigest")),
            authorityRevision, authorityDigest, rows);

        void ReserveHistorical(string name)
        {
            historicalNames.Add(name); foldedHistoricalNames.Add(FoldAscii(name));
        }
    }

    private static void ValidateGroups(Dictionary<string, List<Row>> accounts, Dictionary<string, Row> byId)
    {
        // The accepted cross-record closure defines this finite snapshot matrix.
        // Retained history and allowed tuples still prove no prior transition.
        foreach (var group in accounts.Values)
        {
            Row? current = null, candidate = null, switching = null, retiring = null;
            foreach (var row in group)
            {
                if (IsCurrent(row)) AssignUnique(ref current, row);
                else if (IsCandidate(row)) AssignUnique(ref candidate, row);
                else if (row.State == "SelectionPending") AssignUnique(ref switching, row);
                else if (row.State == "Retiring") AssignUnique(ref retiring, row);
                else if (row is not HistoricalRow && row.State != "TombstonedRetained") throw Unsupported();
                // Historical holds and tombstones remain passive reservations.
            }

            if (switching is ManagedRow pending)
            {
                if (current is not null || candidate is not null) throw Unsupported();
                var intent = (ManagedCodec.SelectionIntent)pending.Value.Intent;
                if (intent.OldRecordId is null)
                {
                    if (retiring is not null) throw Unsupported();
                    if (group.OfType<ManagedRow>().Any(row => row.State == "TombstonedRetained" &&
                            row.Value.Identity.AccountIncarnationId == pending.Value.Identity.AccountIncarnationId)) throw Unsupported();
                    // Claimed first selection only: an external exact config
                    // observation must still prove there is no old binding.
                }
                else
                {
                    if (!byId.TryGetValue(intent.OldRecordId, out var old) || old.AccountId != pending.AccountId) throw Unsupported();
                    if (old is HistoricalRow historical)
                    {
                        if (retiring is not null || (historical.Value.AccountIncarnationId is not null &&
                                historical.Value.AccountIncarnationId != pending.Value.Identity.AccountIncarnationId)) throw Unsupported();
                        // Historical absence of identity is not replaced with
                        // the candidate's identity or turned into custody.
                    }
                    else if (old is ManagedRow managedOld && ReferenceEquals(retiring, old))
                    {
                        var retirement = (ManagedCodec.RetirementIntent)managedOld.Value.Intent;
                        if (retirement.ReplacementRecordId != pending.RecordId || retirement.RemovalOperationId is not null ||
                            OwnerIdentity(old) != OwnerIdentity(pending)) throw Unsupported();
                    }
                    else throw Unsupported();
                }
            }
            else if (retiring is ManagedRow removing)
            {
                var intent = (ManagedCodec.RetirementIntent)removing.Value.Intent;
                if (intent.RemovalOperationId is null || current is not null) throw Unsupported();
                if (candidate is not null && OwnerIdentity(removing) != OwnerIdentity(candidate)) throw Unsupported();
                // An existing candidate remains only structurally held. Its
                // creation-before-removal and admission need prior history.
            }
            else if (current is not null && candidate is not null && OwnerIdentity(current) != OwnerIdentity(candidate))
                throw Unsupported();
        }

        var replacementEdges = new Dictionary<string, string>(StringComparer.Ordinal);
        var incomingTargets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in byId.Values)
        {
            if (row is not ManagedRow { Value.Intent: ManagedCodec.RetirementIntent intent }) continue;
            if (intent.ReplacementRecordId is null) continue;
            if (!byId.TryGetValue(intent.ReplacementRecordId, out var target) ||
                target.AccountId != row.AccountId || target.SelectionId is null || target.RecordId == row.RecordId ||
                OwnerIdentity(row) != OwnerIdentity(target) || !incomingTargets.Add(target.RecordId))
                throw Unsupported();
            if (row.State == "Retiring")
            {
                if (target is not ManagedRow { Value.Intent: ManagedCodec.SelectionIntent selection } ||
                    target.State != "SelectionPending" || selection.OldRecordId != row.RecordId) throw Unsupported();
            }
            else if (!IsCurrent(target) && target.State is not ("Retiring" or "TombstonedRetained")) throw Unsupported();
            replacementEdges.Add(row.RecordId, target.RecordId);
        }
        // Iterative bounded graph walk, no recursion over up to 16,384 rows.
        var complete = new HashSet<string>(StringComparer.Ordinal);
        foreach (var origin in replacementEdges.Keys)
        {
            if (complete.Contains(origin)) continue;
            var path = new HashSet<string>(StringComparer.Ordinal);
            var next = origin;
            while (!complete.Contains(next) && replacementEdges.TryGetValue(next, out var replacement))
            {
                if (!path.Add(next)) throw Unsupported();
                next = replacement;
            }
            complete.UnionWith(path);
        }
    }

    private static void AssignUnique(ref Row? current, Row value)
    {
        if (current is not null) throw Unsupported();
        current = value;
    }

    private static bool IsCurrent(Row row) => row.State is "Selected" or "RefreshPending" or "RefreshUncertain" or
        "GenerationUpdatePending" or "RemovalAdmissionPending" or "RemovalAdmitted";
    private static bool IsCandidate(Row row) => row.State is "CandidateReserved" or "CandidateWriteUncertain" or "CandidateComplete";

    private sealed record Owner(string Incarnation, string Profile, string Authentication,
        string UserName, SelectedCodec.Principal Principal);
    private static Owner OwnerIdentity(Row row) => row switch
    {
        SelectedRow selected => new Owner(selected.Value.AccountIncarnationId, selected.Value.ProviderProfileId,
            selected.Value.AuthenticationKind, selected.Value.CredentialUserName, selected.Value.Principal),
        ManagedRow managed => new Owner(managed.Value.Identity.AccountIncarnationId, managed.Value.Identity.ProviderProfileId,
            managed.Value.Identity.AuthenticationKind, managed.Value.Identity.CredentialUserName, managed.Value.Identity.Principal),
        _ => throw Unsupported()
    };

    private static void Write(RegistryV1CanonicalUtf8Writer writer, Root value)
    {
        if (value is UpgradeRoot upgrade)
        {
            HistoricalCodec.Write(writer, upgrade.Value);
            return;
        }
        if (value is not ActiveRoot active) throw Unsupported();
        writer.WriteByte((byte)'{');
        ManagedCodec.Property(writer, "schemaVersion"); writer.WriteUInt64(1);
        ManagedCodec.StringProperty(writer, "authorityEpoch", active.AuthorityEpoch, true);
        ManagedCodec.Property(writer, "revision", true); writer.WriteUInt64(active.Revision);
        ManagedCodec.StringProperty(writer, "previousDigest", active.PreviousDigest, true);
        ManagedCodec.StringProperty(writer, "phase", "active", true);
        ManagedCodec.Property(writer, "configuration", true); writer.WriteByte((byte)'{');
        ManagedCodec.Property(writer, "schemaVersion"); writer.WriteUInt64(3);
        ManagedCodec.StringProperty(writer, "documentRevision", active.DocumentRevision, true);
        ManagedCodec.StringProperty(writer, "payloadDigest", active.PayloadDigest, true);
        ManagedCodec.Property(writer, "authorityRevision", true); writer.WriteUInt64(active.AuthorityRevision);
        ManagedCodec.StringProperty(writer, "authorityDigest", active.AuthorityDigest, true);
        writer.WriteByte((byte)'}');
        ManagedCodec.StringProperty(writer, "upgradePublication", null, true);
        ManagedCodec.Property(writer, "records", true); writer.WriteByte((byte)'[');
        for (var index = 0; index < active.Records.Length; index++)
        {
            if (index > 0) writer.WriteByte((byte)',');
            switch (active.Records[index])
            {
                case SelectedRow selected: SelectedCodec.Write(writer, selected.Value); break;
                case HistoricalRow historical: HistoricalCodec.Write(writer, historical.Value); break;
                case ManagedRow managed: ManagedCodec.Write(writer, managed.Value); break;
                default: throw Unsupported();
            }
        }
        writer.WriteByte((byte)']'); writer.WriteByte((byte)'}');
    }

    private static ulong UInt64(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out var result)
        ? result : throw Unsupported();

    private static string Digest(JsonElement value)
    {
        var text = SelectedCodec.RequireString(value);
        if (text.Length != 71 || !text.StartsWith("sha256:", StringComparison.Ordinal) ||
            text.Skip(7).Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))) throw Unsupported();
        return text;
    }

    private static string FoldAscii(string value)
    {
        var characters = value.ToCharArray();
        for (var index = 0; index < characters.Length; index++)
            if (characters[index] is >= 'A' and <= 'Z') characters[index] = (char)(characters[index] + ('a' - 'A'));
        return new string(characters);
    }

    private static InvalidDataException Unsupported() => new("The account-credential registry v1 structural document is unsupported.");
}
