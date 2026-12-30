// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // The source decoder separately owns its row and UTF16 strings. These
    // cumulative target credits fund every new ID, record, command/parameter,
    // async control and native readback string, including a refusing read.
    // Readback may materialize at most its admitted encoded-byte cap per field;
    // no per-row return or GC event refunds the original target admission.
    internal static long MailSubscriptionRestoreWorkingCharge(ProfileTransferRestoreInputSession.PeerImportPlan plan) =>
        checked(plan.MailSubscriptionRows * (2L * (2L * 4000 + MailSubscriptionCatalogueStorageFormat.MaximumSourceFolderIdEncodedBytes + 4L * 128 +
            MailSubscriptionCatalogueLimits.MaximumListIdEncodedBytes + 2L * 132 + 132 + 4000 + 128) +
            20L * 1024 + 576L * IntPtr.Size));

    private async Task ImportSupportedMailSubscriptionAsync(SqliteConnection connection, SqliteTransaction transaction,
        RestoreAttemptWrite exact, ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed,
        ProfileTransferSqlArchiveRow row,
        Dictionary<ProfileTransferRestoreInputSession.MailRestoreRoot, RestoredMailRoot> roots,
        Action requireCurrent, CancellationToken token)
    {
        var entry = borrowed.RequireCurrentImportRow(exact.Plan, row);
        if (!entry.MailSubscriptions || entry.Quarantine || entry.Table is not { } table || row.SourceCatalog is not (116 or 117 or 118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog) ||
            row.SourceCatalog != exact.Plan.SourceCatalog || row.TableName != MailSubscriptionCatalogueStorageFormat.TableName ||
            row.SourceRowId.HasValue != table.HasRowId)
            throw InvalidPeerRestore();
        var policy = ProfileTransferSqlCarrierPolicy.Specification(row.TableName, row.SourceCatalog);
        if (row.SourceSchemaSha256 != policy.SchemaSha256 || row.Fields.Count != policy.Columns.Count) throw InvalidPeerRestore();
        for (var index = 0; index < row.Fields.Count; index++)
            if (row.Fields[index].Name != policy.Columns[index].Name ||
                row.Fields[index].Value.Disposition != policy.Columns[index].Disposition) throw InvalidPeerRestore();
        string Text(string name, int characters, int encodedBytes)
        {
            var value = PeerRestoreText(row, name);
            if (value.Length is 0 || value.Length > characters ||
                (table.Encoding == ProfileLogicalSqlTextEncoding.Utf8 ? Encoding.UTF8.GetByteCount(value) : 2L * value.Length) > encodedBytes)
                throw InvalidPeerRestore();
            return value;
        }
        var originalId = Text("id", 32, 128);
        var originalAccount = Text("account_id", MailSubscriptionCatalogueStorageFormat.MaximumSourceIdCharacters, 4000);
        var incarnation = Text("account_incarnation_id", 32, 128);
        var list = Text("list_id", MailSubscriptionCatalogueLimits.MaximumListIdCharacters,
            MailSubscriptionCatalogueLimits.MaximumListIdEncodedBytes);
        var sourceEpoch = Text("source_database_epoch", 32, 128);
        var message = Text("source_message_id", MailSubscriptionCatalogueStorageFormat.MaximumSourceIdCharacters, 4000);
        var generation = Text("source_message_incarnation", 32, 128);
        var folder = Text("source_folder_id", MailSubscriptionCatalogueStorageFormat.MaximumSourceFolderIdCharacters,
            MailSubscriptionCatalogueStorageFormat.MaximumSourceFolderIdEncodedBytes);
        if (!MailSubscriptionCatalogueStorageFormat.TryParseStoredInstant(Text("saved_at_utc", 33, 132), out var saved) ||
            !MailSubscriptionCatalogueStorageFormat.TryParseStoredInstant(Text("observed_at_utc", 33, 132), out var observed))
            throw InvalidPeerRestore();
        MailSubscriptionUserMark? mark = null;
        if (row.SourceCatalog is 117 or 118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog)
        {
            var rawState = PeerRestoreField(row, "user_mark_state");
            MailSubscriptionTrackingState? state = rawState.Kind == ProfileTransferSqlValueKind.Null ? null :
                (MailSubscriptionTrackingState)PeerRestoreInteger(row, "user_mark_state", 0, 4);
            string? Optional(string name, int characters, int encodedBytes) =>
                PeerRestoreField(row, name).Kind == ProfileTransferSqlValueKind.Null ? null : Text(name, characters, encodedBytes);
            if (!MailSubscriptionCatalogueStorageFormat.TryCaptureStoredUserMark(state,
                Optional("user_marked_at_utc", 33, 132),
                Optional("user_mark_account_id", MailSubscriptionCatalogueStorageFormat.MaximumSourceIdCharacters, 4000),
                Optional("user_mark_database_epoch", 32, 128), out mark)) throw InvalidPeerRestore();
        }
        var original = new MailSubscriptionEntry(originalId, originalAccount, incarnation, list, sourceEpoch,
            message, generation, folder, saved, observed, PeerRestoreInteger(row, "revision", 1, long.MaxValue - 1)) { UserMark = mark };
        if (!MailSubscriptionCatalogueStorageFormat.IsValidStoredEntry(original)) throw InvalidPeerRestore();
        RestoredMailRoot? parent = null;
        foreach (var candidate in roots.Values)
            if (candidate.Original.Account is { } account && candidate.Original.Source == table.SourceId &&
                candidate.Original.Catalog == row.SourceCatalog && account.Id == originalAccount)
            { if (parent is not null) throw InvalidPeerRestore(); parent = candidate; }
        // The owning account follows the real typed archive-account mapping.
        // Its NULL active incarnation cannot validate this historical source.
        // Missing/ambiguous/unwritten parents fail the encompassing transaction.
        if (parent is null || !parent.Written || parent.Original.Account is not { } captured ||
            await ReadExactRestoredArchiveAccountAsync(connection, transaction,
                captured with { Id = parent.Id }, token).ConfigureAwait(false) != 1) throw InvalidPeerRestore();
        borrowed.RequireCurrentImportRow(exact.Plan, row); requireCurrent();
        var id = NewPeerIdentity();
        if (id == originalId) throw InvalidPeerRestore();
        var restored = original with { Id = id, AccountId = parent.Id, Revision = 1 };
        await WriteLocalProfileRowAsync(connection, transaction, """
            INSERT INTO mail_subscription_entries(id,account_id,account_incarnation_id,list_id,source_database_epoch,
                source_message_id,source_message_incarnation,source_folder_id,saved_at_utc,observed_at_utc,revision,
                user_mark_state,user_marked_at_utc,user_mark_account_id,user_mark_database_epoch)
            VALUES($id,$account,$incarnation,$list,$source,$message,$generation,$folder,$saved,$observed,1,
                $markState,$markedAt,$markAccount,$markEpoch);
            """, "The original target did not retain its one inert saved-list row.", token,
            ("$id",id),("$account",parent.Id),("$incarnation",incarnation),("$list",list),("$source",sourceEpoch),
            ("$message",message),("$generation",generation),("$folder",folder),
            ("$saved",FormatInstant(saved)),("$observed",FormatInstant(observed)),
            ("$markState",mark is null ? null : (int)mark.State),
            ("$markedAt",mark is null ? null : FormatInstant(mark.MarkedAtUtc)),
            ("$markAccount",mark?.AccountId),("$markEpoch",mark?.DatabaseEpoch)).ConfigureAwait(false);
        var current = await ReadMailSubscriptionByIdAsync(connection, transaction, exact.TargetEpoch, id, token).ConfigureAwait(false);
        if (current is null || current.Entry != restored || current.AccountCurrent ||
            current.Version != new MailSubscriptionEntryVersion(exact.TargetEpoch, id, 1)) throw InvalidPeerRestore();
        borrowed.RequireCurrentImportRow(exact.Plan, row); requireCurrent();
        // The item is acknowledged by the original dispatcher only after all
        // real rows/readbacks. No catalogue row has downstream identity users,
        // so no fabricated provider-lifetime map or new map kind is written.
    }
}
