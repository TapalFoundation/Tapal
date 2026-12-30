using System.Text.Json;
using SelectedCodec = Tapal.App.Services.AccountCredentialRegistryV1SelectedRecordCodec;

namespace Tapal.App.Services;

// Inert parsed-value grammar. This has no store, key, anchor, configuration or
// backend dependency and cannot authenticate or authorize a credential action.
internal static class AccountCredentialRegistryV1ManagedRecordCodec
{
    internal enum State
    {
        CandidateReserved, CandidateWriteUncertain, CandidateComplete,
        SelectionPending, RefreshPending, RefreshUncertain,
        GenerationUpdatePending, RemovalAdmissionPending, RemovalAdmitted,
        Retiring, TombstonedRetained
    }

    internal enum EntryState { Unregistered, Reserved, WritePending, WriteUncertain, Present, Retained }

    internal sealed record Identity(
        string RecordId, string AccountId, string AccountIncarnationId,
        string ProviderProfileId, string AuthenticationKind, string CredentialUserName,
        string BaseSecretName, string SelectionId, string SelectionGeneration,
        string WriterGeneration, SelectedCodec.Principal Principal);

    internal sealed record Entry(string Role, string Name, string? PublicationGeneration,
        string? BackendVersion, string? PendingPublicationGeneration, EntryState State);

    internal abstract record Intent;
    internal sealed record CandidateIntent(string IssuerId, string AttemptId,
        string ExpectedConfigRevision) : Intent;
    internal sealed record SelectionIntent(string ExpectedConfigRevision,
        string ProposedConfigRevision, string? OldRecordId,
        string ProposedWriterGeneration) : Intent;
    internal sealed record RefreshIntent(string OperationId, string ExpectedConfigRevision,
        string SelectedWriterGeneration) : Intent;
    internal sealed record GenerationIntent(string ExpectedConfigRevision,
        string ProposedConfigRevision, string NewWriterGeneration) : Intent;
    internal sealed record CredentialWitness(string ProviderProfileId, string AuthenticationKind,
        string CredentialUserName, string SecretName);
    internal sealed record FrozenEntry(string Role, string PublicationGeneration, string BackendVersion);
    internal sealed record RemovalIntent(string OperationId, string LocalGeneration, string Mode,
        string ExpectedConfigRevision, string PendingConfigRevision,
        string ReviewedWriterGeneration, string RemovalWriterGeneration,
        CredentialWitness CredentialWitness, FrozenEntry[] FrozenEntries, string? SqlStage) : Intent;
    internal sealed record RetirementIntent(string? ReplacementRecordId, string? RemovalOperationId,
        string SourceSelectionId, string SourceSelectionGeneration) : Intent;
    internal sealed record Record(Identity Identity, State State, Entry[] Entries, Intent Intent);

    // The complete root caller must first run the bounded lexical pre-scan.
    internal static Record Bind(JsonElement value)
    {
        SelectedCodec.RequireShape(value, "recordId", "accountId", "accountIncarnationId",
            "providerProfileId", "authenticationKind", "credentialUserName", "baseSecretName",
            "selectionId", "selectionGeneration", "writerGeneration", "principal",
            "state", "entries", "intent");
        var accountId = SelectedCodec.RequireManagedReference(value.GetProperty("accountId"));
        if (accountId.Trim() != accountId || accountId.Any(char.IsControl)) throw Unsupported();
        var profile = SelectedCodec.RequireManagedReference(value.GetProperty("providerProfileId"));
        var authentication = SelectedCodec.RequireString(value.GetProperty("authenticationKind"));
        if (authentication is not ("basicPassword" or "appPassword" or "oauth2Bearer")) throw Unsupported();
        var principal = SelectedCodec.BindPrincipal(value.GetProperty("principal"));
        if ((profile == "microsoft-graph" && principal.Kind != "microsoft") ||
            (profile == "gmail" && principal.Kind != "google") ||
            (principal.Kind == "microsoft" && profile != "microsoft-graph") ||
            (principal.Kind == "google" && profile != "gmail")) throw Unsupported();
        var identity = new Identity(
            SelectedCodec.RequireGuid(value.GetProperty("recordId")), accountId,
            SelectedCodec.RequireGuid(value.GetProperty("accountIncarnationId")), profile,
            authentication, SelectedCodec.RequireManagedReference(value.GetProperty("credentialUserName")),
            SelectedCodec.RequireManagedName(value.GetProperty("baseSecretName")),
            SelectedCodec.RequireGuid(value.GetProperty("selectionId")),
            SelectedCodec.RequireGuid(value.GetProperty("selectionGeneration")),
            SelectedCodec.RequireGuid(value.GetProperty("writerGeneration")), principal);
        var state = ParseState(SelectedCodec.RequireString(value.GetProperty("state")));
        var entries = BindEntries(value.GetProperty("entries"), identity);
        var intent = BindIntent(value.GetProperty("intent"), state);
        ValidateTuple(identity, state, entries, intent);
        return new Record(identity, state, entries, intent);
    }

    private static Entry[] BindEntries(JsonElement value, Identity identity)
    {
        var roles = identity.AuthenticationKind == "oauth2Bearer"
            ? new[] { "access", "refresh", "metadata" } : new[] { "password" };
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != roles.Length) throw Unsupported();
        var entries = new Entry[roles.Length];
        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            SelectedCodec.RequireShape(item, "role", "name", "publicationGeneration",
                "backendVersion", "pendingPublicationGeneration", "entryState");
            var role = SelectedCodec.RequireString(item.GetProperty("role"));
            var name = SelectedCodec.RequireManagedName(item.GetProperty("name"));
            var expectedName = index switch
            {
                1 => identity.BaseSecretName + ".refresh",
                2 => identity.BaseSecretName + ".metadata",
                _ => identity.BaseSecretName
            };
            SelectedCodec.RequireManagedName(expectedName);
            if (role != roles[index] || name != expectedName) throw Unsupported();
            var publication = OptionalGuid(item.GetProperty("publicationGeneration"));
            var backendValue = item.GetProperty("backendVersion");
            var backend = backendValue.ValueKind == JsonValueKind.Null
                ? null : SelectedCodec.RequireBackendVersion(backendValue);
            var pending = OptionalGuid(item.GetProperty("pendingPublicationGeneration"));
            var state = ParseEntryState(SelectedCodec.RequireString(item.GetProperty("entryState")));
            if ((publication is null) != (backend is null) ||
                (pending is not null && pending == publication)) throw Unsupported();
            switch (state)
            {
                case EntryState.Unregistered or EntryState.Reserved:
                    if (publication is not null || pending is not null) throw Unsupported();
                    break;
                case EntryState.WritePending or EntryState.WriteUncertain:
                    if (pending is null) throw Unsupported();
                    break;
                case EntryState.Present or EntryState.Retained:
                    if (publication is null || pending is not null) throw Unsupported();
                    break;
                default: throw Unsupported();
            }
            entries[index++] = new Entry(role, name, publication, backend, pending, state);
        }
        return entries;
    }

    private static Intent BindIntent(JsonElement value, State state)
    {
        switch (state)
        {
            case State.CandidateReserved or State.CandidateWriteUncertain or State.CandidateComplete:
                Shape(value, "candidate", "kind", "issuerId", "attemptId", "expectedConfigRevision");
                return new CandidateIntent(GuidField(value, "issuerId"), GuidField(value, "attemptId"),
                    GuidField(value, "expectedConfigRevision"));
            case State.SelectionPending:
                Shape(value, "selection", "kind", "expectedConfigRevision", "proposedConfigRevision",
                    "oldRecordId", "proposedWriterGeneration");
                return new SelectionIntent(GuidField(value, "expectedConfigRevision"),
                    GuidField(value, "proposedConfigRevision"), OptionalGuid(value.GetProperty("oldRecordId")),
                    GuidField(value, "proposedWriterGeneration"));
            case State.RefreshPending or State.RefreshUncertain:
                Shape(value, "refresh", "kind", "operationId", "expectedConfigRevision", "selectedWriterGeneration");
                return new RefreshIntent(GuidField(value, "operationId"), GuidField(value, "expectedConfigRevision"),
                    GuidField(value, "selectedWriterGeneration"));
            case State.GenerationUpdatePending:
                Shape(value, "generation", "kind", "expectedConfigRevision", "proposedConfigRevision", "newWriterGeneration");
                return new GenerationIntent(GuidField(value, "expectedConfigRevision"),
                    GuidField(value, "proposedConfigRevision"), GuidField(value, "newWriterGeneration"));
            case State.RemovalAdmissionPending or State.RemovalAdmitted:
                Shape(value, "removal", "kind", "operationId", "localGeneration", "mode",
                    "expectedConfigRevision", "pendingConfigRevision", "reviewedWriterGeneration",
                    "removalWriterGeneration", "credentialWitness", "frozenEntries", "sqlStage");
                var mode = SelectedCodec.RequireString(value.GetProperty("mode"));
                if (mode is not ("keepLocalArchive" or "deleteLocalData")) throw Unsupported();
                var witnessValue = value.GetProperty("credentialWitness");
                SelectedCodec.RequireShape(witnessValue, "providerProfileId", "authenticationKind", "credentialUserName", "secretName");
                var witness = new CredentialWitness(
                    SelectedCodec.RequireManagedReference(witnessValue.GetProperty("providerProfileId")),
                    SelectedCodec.RequireString(witnessValue.GetProperty("authenticationKind")),
                    SelectedCodec.RequireManagedReference(witnessValue.GetProperty("credentialUserName")),
                    SelectedCodec.RequireManagedName(witnessValue.GetProperty("secretName")));
                var frozenValue = value.GetProperty("frozenEntries");
                if (frozenValue.ValueKind != JsonValueKind.Array || frozenValue.GetArrayLength() is not (1 or 3)) throw Unsupported();
                var frozen = new FrozenEntry[frozenValue.GetArrayLength()];
                var index = 0;
                foreach (var item in frozenValue.EnumerateArray())
                {
                    SelectedCodec.RequireShape(item, "role", "publicationGeneration", "backendVersion");
                    frozen[index++] = new FrozenEntry(SelectedCodec.RequireString(item.GetProperty("role")),
                        GuidField(item, "publicationGeneration"), SelectedCodec.RequireBackendVersion(item.GetProperty("backendVersion")));
                }
                var sqlValue = value.GetProperty("sqlStage");
                var sqlStage = sqlValue.ValueKind == JsonValueKind.Null ? null : SelectedCodec.RequireString(sqlValue);
                return new RemovalIntent(GuidField(value, "operationId"), GuidField(value, "localGeneration"), mode,
                    GuidField(value, "expectedConfigRevision"), GuidField(value, "pendingConfigRevision"),
                    GuidField(value, "reviewedWriterGeneration"), GuidField(value, "removalWriterGeneration"), witness, frozen, sqlStage);
            case State.Retiring or State.TombstonedRetained:
                Shape(value, "retirement", "kind", "replacementRecordId", "removalOperationId",
                    "sourceSelectionId", "sourceSelectionGeneration");
                return new RetirementIntent(OptionalGuid(value.GetProperty("replacementRecordId")),
                    OptionalGuid(value.GetProperty("removalOperationId")), GuidField(value, "sourceSelectionId"),
                    GuidField(value, "sourceSelectionGeneration"));
            default: throw Unsupported();
        }
    }

    private static void ValidateTuple(Identity identity, State state, Entry[] entries, Intent intent)
    {
        bool All(EntryState expected) => entries.All(entry => entry.State == expected);
        bool HasPending() => entries.Any(entry => entry.State is EntryState.WritePending or EntryState.WriteUncertain);
        switch (state)
        {
            case State.CandidateReserved:
                if (!All(EntryState.Reserved)) throw Unsupported();
                break;
            case State.CandidateWriteUncertain:
                if (!HasPending() || entries.Any(entry => entry.State is not
                        (EntryState.Reserved or EntryState.WritePending or EntryState.WriteUncertain or EntryState.Present)))
                    throw Unsupported();
                break;
            case State.CandidateComplete:
                if (!All(EntryState.Present)) throw Unsupported();
                break;
            case State.SelectionPending:
                var selection = (SelectionIntent)intent;
                if (!All(EntryState.Present) || selection.ExpectedConfigRevision == selection.ProposedConfigRevision ||
                    selection.OldRecordId == identity.RecordId) throw Unsupported();
                break;
            case State.RefreshPending or State.RefreshUncertain:
                var refresh = (RefreshIntent)intent;
                if (identity.AuthenticationKind != "oauth2Bearer" || !HasPending() ||
                    entries.Any(entry => entry.State is not (EntryState.Present or EntryState.WritePending or EntryState.WriteUncertain)) ||
                    refresh.SelectedWriterGeneration != identity.WriterGeneration) throw Unsupported();
                break;
            case State.GenerationUpdatePending:
                var generation = (GenerationIntent)intent;
                if (!All(EntryState.Present) || generation.ExpectedConfigRevision == generation.ProposedConfigRevision ||
                    generation.NewWriterGeneration == identity.WriterGeneration) throw Unsupported();
                break;
            case State.RemovalAdmissionPending or State.RemovalAdmitted:
                var removal = (RemovalIntent)intent;
                var admitted = state == State.RemovalAdmitted;
                if (!All(EntryState.Present) || removal.ExpectedConfigRevision == removal.PendingConfigRevision ||
                    removal.ReviewedWriterGeneration == removal.RemovalWriterGeneration ||
                    identity.WriterGeneration != (admitted ? removal.RemovalWriterGeneration : removal.ReviewedWriterGeneration) ||
                    (admitted ? removal.SqlStage != "mutationAdmitted" : removal.SqlStage is not null) ||
                    removal.CredentialWitness != new CredentialWitness(identity.ProviderProfileId,
                        identity.AuthenticationKind, identity.CredentialUserName, identity.BaseSecretName) ||
                    removal.FrozenEntries.Length != entries.Length) throw Unsupported();
                for (var index = 0; index < entries.Length; index++)
                    if (removal.FrozenEntries[index] != new FrozenEntry(entries[index].Role,
                            entries[index].PublicationGeneration!, entries[index].BackendVersion!)) throw Unsupported();
                break;
            case State.Retiring or State.TombstonedRetained:
                var retirement = (RetirementIntent)intent;
                if (!All(state == State.Retiring ? EntryState.Present : EntryState.Retained) ||
                    (retirement.ReplacementRecordId is null) == (retirement.RemovalOperationId is null) ||
                    retirement.ReplacementRecordId == identity.RecordId ||
                    retirement.SourceSelectionId != identity.SelectionId ||
                    retirement.SourceSelectionGeneration != identity.SelectionGeneration) throw Unsupported();
                break;
            default: throw Unsupported();
        }
    }

    internal static void Write(RegistryV1CanonicalUtf8Writer writer, Record value)
    {
        var identity = value.Identity;
        writer.WriteByte((byte)'{');
        StringProperty(writer, "recordId", identity.RecordId);
        StringProperty(writer, "accountId", identity.AccountId, true);
        StringProperty(writer, "accountIncarnationId", identity.AccountIncarnationId, true);
        StringProperty(writer, "providerProfileId", identity.ProviderProfileId, true);
        StringProperty(writer, "authenticationKind", identity.AuthenticationKind, true);
        StringProperty(writer, "credentialUserName", identity.CredentialUserName, true);
        StringProperty(writer, "baseSecretName", identity.BaseSecretName, true);
        StringProperty(writer, "selectionId", identity.SelectionId, true);
        StringProperty(writer, "selectionGeneration", identity.SelectionGeneration, true);
        StringProperty(writer, "writerGeneration", identity.WriterGeneration, true);
        Property(writer, "principal", true); SelectedCodec.Write(writer, identity.Principal);
        StringProperty(writer, "state", StateName(value.State), true);
        Property(writer, "entries", true); writer.WriteByte((byte)'[');
        for (var index = 0; index < value.Entries.Length; index++)
        {
            if (index > 0) writer.WriteByte((byte)',');
            var entry = value.Entries[index];
            writer.WriteByte((byte)'{');
            StringProperty(writer, "role", entry.Role);
            StringProperty(writer, "name", entry.Name, true);
            StringProperty(writer, "publicationGeneration", entry.PublicationGeneration, true);
            StringProperty(writer, "backendVersion", entry.BackendVersion, true);
            StringProperty(writer, "pendingPublicationGeneration", entry.PendingPublicationGeneration, true);
            StringProperty(writer, "entryState", EntryStateName(entry.State), true);
            writer.WriteByte((byte)'}');
        }
        writer.WriteByte((byte)']');
        Property(writer, "intent", true); WriteIntent(writer, value.Intent);
        writer.WriteByte((byte)'}');
    }

    private static void WriteIntent(RegistryV1CanonicalUtf8Writer writer, Intent value)
    {
        writer.WriteByte((byte)'{');
        switch (value)
        {
            case CandidateIntent candidate:
                StringProperty(writer, "kind", "candidate");
                StringProperty(writer, "issuerId", candidate.IssuerId, true);
                StringProperty(writer, "attemptId", candidate.AttemptId, true);
                StringProperty(writer, "expectedConfigRevision", candidate.ExpectedConfigRevision, true);
                break;
            case SelectionIntent selection:
                StringProperty(writer, "kind", "selection");
                StringProperty(writer, "expectedConfigRevision", selection.ExpectedConfigRevision, true);
                StringProperty(writer, "proposedConfigRevision", selection.ProposedConfigRevision, true);
                StringProperty(writer, "oldRecordId", selection.OldRecordId, true);
                StringProperty(writer, "proposedWriterGeneration", selection.ProposedWriterGeneration, true);
                break;
            case RefreshIntent refresh:
                StringProperty(writer, "kind", "refresh");
                StringProperty(writer, "operationId", refresh.OperationId, true);
                StringProperty(writer, "expectedConfigRevision", refresh.ExpectedConfigRevision, true);
                StringProperty(writer, "selectedWriterGeneration", refresh.SelectedWriterGeneration, true);
                break;
            case GenerationIntent generation:
                StringProperty(writer, "kind", "generation");
                StringProperty(writer, "expectedConfigRevision", generation.ExpectedConfigRevision, true);
                StringProperty(writer, "proposedConfigRevision", generation.ProposedConfigRevision, true);
                StringProperty(writer, "newWriterGeneration", generation.NewWriterGeneration, true);
                break;
            case RemovalIntent removal:
                StringProperty(writer, "kind", "removal");
                StringProperty(writer, "operationId", removal.OperationId, true);
                StringProperty(writer, "localGeneration", removal.LocalGeneration, true);
                StringProperty(writer, "mode", removal.Mode, true);
                StringProperty(writer, "expectedConfigRevision", removal.ExpectedConfigRevision, true);
                StringProperty(writer, "pendingConfigRevision", removal.PendingConfigRevision, true);
                StringProperty(writer, "reviewedWriterGeneration", removal.ReviewedWriterGeneration, true);
                StringProperty(writer, "removalWriterGeneration", removal.RemovalWriterGeneration, true);
                Property(writer, "credentialWitness", true); writer.WriteByte((byte)'{');
                StringProperty(writer, "providerProfileId", removal.CredentialWitness.ProviderProfileId);
                StringProperty(writer, "authenticationKind", removal.CredentialWitness.AuthenticationKind, true);
                StringProperty(writer, "credentialUserName", removal.CredentialWitness.CredentialUserName, true);
                StringProperty(writer, "secretName", removal.CredentialWitness.SecretName, true);
                writer.WriteByte((byte)'}');
                Property(writer, "frozenEntries", true); writer.WriteByte((byte)'[');
                for (var index = 0; index < removal.FrozenEntries.Length; index++)
                {
                    if (index > 0) writer.WriteByte((byte)',');
                    var frozen = removal.FrozenEntries[index];
                    writer.WriteByte((byte)'{');
                    StringProperty(writer, "role", frozen.Role);
                    StringProperty(writer, "publicationGeneration", frozen.PublicationGeneration, true);
                    StringProperty(writer, "backendVersion", frozen.BackendVersion, true);
                    writer.WriteByte((byte)'}');
                }
                writer.WriteByte((byte)']');
                StringProperty(writer, "sqlStage", removal.SqlStage, true);
                break;
            case RetirementIntent retirement:
                StringProperty(writer, "kind", "retirement");
                StringProperty(writer, "replacementRecordId", retirement.ReplacementRecordId, true);
                StringProperty(writer, "removalOperationId", retirement.RemovalOperationId, true);
                StringProperty(writer, "sourceSelectionId", retirement.SourceSelectionId, true);
                StringProperty(writer, "sourceSelectionGeneration", retirement.SourceSelectionGeneration, true);
                break;
            default: throw Unsupported();
        }
        writer.WriteByte((byte)'}');
    }

    internal static void Property(RegistryV1CanonicalUtf8Writer writer, string name, bool comma = false)
    {
        if (comma) writer.WriteByte((byte)',');
        writer.WriteString(name); writer.WriteByte((byte)':');
    }

    internal static void StringProperty(RegistryV1CanonicalUtf8Writer writer, string name,
        string? value, bool comma = false)
    {
        Property(writer, name, comma);
        if (value is null) writer.WriteRaw("null"u8);
        else writer.WriteString(value);
    }

    private static void Shape(JsonElement value, string kind, params string[] names)
    {
        SelectedCodec.RequireShape(value, names);
        if (SelectedCodec.RequireString(value.GetProperty("kind")) != kind) throw Unsupported();
    }

    private static string GuidField(JsonElement value, string name) => SelectedCodec.RequireGuid(value.GetProperty(name));
    private static string? OptionalGuid(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null ? null : SelectedCodec.RequireGuid(value);

    internal static State ParseState(string value) => value switch
    {
        "CandidateReserved" => State.CandidateReserved,
        "CandidateWriteUncertain" => State.CandidateWriteUncertain,
        "CandidateComplete" => State.CandidateComplete,
        "SelectionPending" => State.SelectionPending,
        "RefreshPending" => State.RefreshPending,
        "RefreshUncertain" => State.RefreshUncertain,
        "GenerationUpdatePending" => State.GenerationUpdatePending,
        "RemovalAdmissionPending" => State.RemovalAdmissionPending,
        "RemovalAdmitted" => State.RemovalAdmitted,
        "Retiring" => State.Retiring,
        "TombstonedRetained" => State.TombstonedRetained,
        _ => throw Unsupported()
    };

    internal static string StateName(State value) => value switch
    {
        State.CandidateReserved => "CandidateReserved",
        State.CandidateWriteUncertain => "CandidateWriteUncertain",
        State.CandidateComplete => "CandidateComplete",
        State.SelectionPending => "SelectionPending",
        State.RefreshPending => "RefreshPending",
        State.RefreshUncertain => "RefreshUncertain",
        State.GenerationUpdatePending => "GenerationUpdatePending",
        State.RemovalAdmissionPending => "RemovalAdmissionPending",
        State.RemovalAdmitted => "RemovalAdmitted",
        State.Retiring => "Retiring",
        State.TombstonedRetained => "TombstonedRetained",
        _ => throw Unsupported()
    };

    private static EntryState ParseEntryState(string value) => value switch
    {
        "unregistered" => EntryState.Unregistered,
        "reserved" => EntryState.Reserved,
        "writePending" => EntryState.WritePending,
        "writeUncertain" => EntryState.WriteUncertain,
        "present" => EntryState.Present,
        "retained" => EntryState.Retained,
        _ => throw Unsupported()
    };

    private static string EntryStateName(EntryState value) => value switch
    {
        EntryState.Unregistered => "unregistered",
        EntryState.Reserved => "reserved",
        EntryState.WritePending => "writePending",
        EntryState.WriteUncertain => "writeUncertain",
        EntryState.Present => "present",
        EntryState.Retained => "retained",
        _ => throw Unsupported()
    };

    private static InvalidDataException Unsupported() =>
        new("The account-credential registry v1 managed state or intent is unsupported.");
}
