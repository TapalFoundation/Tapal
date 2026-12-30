// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

internal static partial class ComposerRecoveryCodec
{
    // Historical canonical5 remains the legacy normalization target. Explicit7
    // is never downgraded to disguise absent/malformed provenance.
    internal static int CanonicalPayloadSchemaVersion(ComposerRecoverySnapshot snapshot) =>
        snapshot.SchemaVersion == ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion
            ? ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion
            : ComposerPreservedInputContract.CanonicalSnapshotSchemaVersion;

    private static ComposerRecipientDefaultsState? CaptureRecipientDefaults(
        ComposerRecoverySnapshot snapshot, CancellationToken token, Action<string, int>? admitText = null)
    {
        if (snapshot.SchemaVersion != ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion)
        { if (snapshot.RecipientDefaults is not null) throw Invalid(); return null; }
        if (snapshot.RecipientDefaults is not { } state)
        {
            if (!snapshot.IsRetired || !ComposerRecoveryService.IsEmptyRetiredPayload(snapshot)) throw Invalid();
            return null;
        }
        if (!state.CcEdited && snapshot.Cc != state.CcApplied ||
            !state.BccEdited && snapshot.Bcc != state.BccApplied) throw Invalid();
        return ComposerPreservedInputContract.CaptureRecipientDefaults(state,
            admitText ?? ((text, maximum) => Scalar(text, maximum, token)));
    }

    private static void WriteRecipientDefaults(Utf8JsonWriter writer, ComposerRecipientDefaultsState? state)
    {
        if (state is null) { writer.WriteNullValue(); return; }
        writer.WriteStartObject(); writer.WriteNumber("schemaVersion", state.SchemaVersion);
        writer.WriteString("accountId", state.AccountId); writer.WriteString("accountIncarnationId", state.AccountIncarnationId);
        writer.WriteString("identityId", state.IdentityId); writer.WriteString("identityIncarnationId", state.IdentityIncarnationId);
        writer.WriteString("defaultsRevision", state.DefaultsRevision);
        writer.WriteString("ccBase", state.CcBase); writer.WriteString("ccApplied", state.CcApplied);
        writer.WriteString("bccBase", state.BccBase); writer.WriteString("bccApplied", state.BccApplied);
        writer.WriteBoolean("ccEdited", state.CcEdited); writer.WriteBoolean("bccEdited", state.BccEdited);
        writer.WriteBoolean("requiresReview", state.RequiresReview); writer.WriteBoolean("defaultsSuppressed", state.DefaultsSuppressed);
        writer.WriteEndObject();
    }

    private ref partial struct Parser
    {
        private ComposerRecipientDefaultsState? RecipientDefaults()
        {
            if (reader.TokenType == JsonTokenType.Null) return null;
            Require(JsonTokenType.StartObject);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int schema = 0; string? account = null, accountIncarnation = null, identity = null,
                identityIncarnation = null, revision = null, ccBase = null, ccApplied = null, bccBase = null, bccApplied = null;
            bool ccEdited = false, bccEdited = false, review = false, suppressed = false;
            while (Next() != JsonTokenType.EndObject)
            {
                var key = Property(seen); Next();
                switch (key)
                {
                    case "schemaversion": schema = Integer(); break;
                    case "accountid": account = OptionalText(4096); break;
                    case "accountincarnationid": accountIncarnation = OptionalText(4096); break;
                    case "identityid": identity = OptionalText(4096); break;
                    case "identityincarnationid": identityIncarnation = OptionalText(4096); break;
                    case "defaultsrevision": revision = OptionalText(4096); break;
                    case "ccbase": ccBase = Text(DraftRequestCapture.MaximumTextCharacters); break;
                    case "ccapplied": ccApplied = Text(DraftRequestCapture.MaximumTextCharacters); break;
                    case "bccbase": bccBase = Text(DraftRequestCapture.MaximumTextCharacters); break;
                    case "bccapplied": bccApplied = Text(DraftRequestCapture.MaximumTextCharacters); break;
                    case "ccedited": ccEdited = Boolean(); break;
                    case "bccedited": bccEdited = Boolean(); break;
                    case "requiresreview": review = Boolean(); break;
                    case "defaultssuppressed": suppressed = Boolean(); break;
                    default: throw Invalid();
                }
            }
            if (seen.Count != 14 || schema != ComposerPreservedInputContract.RecipientDefaultsStateSchemaVersion ||
                ccBase is null || ccApplied is null || bccBase is null || bccApplied is null) throw Invalid();
            return new(schema, account, accountIncarnation, identity, identityIncarnation, revision,
                ccBase, ccApplied, bccBase, bccApplied, ccEdited, bccEdited, review, suppressed);
        }
    }
}
