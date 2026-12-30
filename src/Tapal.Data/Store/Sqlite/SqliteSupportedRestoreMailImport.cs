// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Mail;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private sealed record RestoredMailRoot(ProfileTransferRestoreInputSession.MailRestoreRoot Original, string Id)
    { internal bool Written; }
    internal static long MailRestoreWorkingCharge(ProfileTransferRestoreInputSession.PeerImportPlan plan) =>
        checked(SupportedRestoreStorageFormat.RequiredMainRestoreBytes +
            (plan.MailRoots.Count == 0 ? 0 : 16L * 1024 + plan.MailRoots.Count * 1024L + plan.MailReceiverBytes) +
            plan.MailAssetReceiverBytes + plan.HistoricalReceiverBytes + MailSubscriptionRestoreWorkingCharge(plan) + plan.FutureRoutingReceiverBytes +
            (plan.HasMailCleaningCohorts ? 128L*1024 + plan.CleaningCohortReceiverBytes : 0));
    private static Dictionary<ProfileTransferRestoreInputSession.MailRestoreRoot, RestoredMailRoot>
        CreateRestoredMailRoots(ProfileTransferRestoreInputSession.PeerImportPlan plan, CancellationToken token)
    {
        if (plan.MailRoots.Count > ProfileTransferRestoreInputSession.MaximumMailRestoreRoots) throw InvalidPeerRestore();
        var roots = new Dictionary<ProfileTransferRestoreInputSession.MailRestoreRoot, RestoredMailRoot>(plan.MailRoots.Count);
        foreach (var original in plan.MailRoots)
        {
            token.ThrowIfCancellationRequested(); var id = Guid.NewGuid().ToString("N");
            if (id == original.Id || roots.Values.Any(root => root.Id == id) || !roots.TryAdd(original, new(original, id)))
                throw InvalidPeerRestore();
        }
        return roots;
    }
    private static void RequireSupportedMailAssetChild(ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed,
        ProfileTransferRestoreInputSession.PeerImportPlan plan, ProfileTransferSqlArchiveRow row, CancellationToken token)
    {
        plan.RequireMailAssetFileMainOutcome();
        var entry = borrowed.RequireCurrentImportRow(plan, row);
        var root = borrowed.RequireCurrentMailRoot(plan, row);
        if (!entry.MailChildren || entry.Quarantine || root.Child is not { } captured ||
            !MailRestoreProjection.TryCaptureAssetChild(row, token, out var observed) || observed != captured)
            throw InvalidPeerRestore();
        var bindings = 0;
        foreach (var use in plan.MailAssetUses) if (ReferenceEquals(use.Row, root)) bindings++;
        if (bindings != 1) throw InvalidPeerRestore();
        // This actual child row is verified here; its SQL destination is owned
        // by the one original full-message Core callback, never a second writer.
    }
    private static void ConfigureMailRestoreForeignKeys(SqliteConnection actual, SqliteConnection owned,
        Action requireCurrent, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); requireCurrent();
        if (!ReferenceEquals(actual, owned)) throw InvalidPeerRestore();
        var command = AcquireProfileSqlPhysicalResource(() => actual.CreateCommand());
        using var physical = RetainProfileSqlResourceSynchronously(command);
        try
        {
            command.CommandText = "PRAGMA foreign_keys = ON;"; command.ExecuteNonQuery();
            command.CommandText = "PRAGMA foreign_keys;";
            if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 1)
                throw InvalidPeerRestore();
            token.ThrowIfCancellationRequested(); requireCurrent();
        }
        catch (Exception error)
        { physical.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
    }
    private static Task<long> ReadExactRestoredArchiveAccountAsync(SqliteConnection connection,
        SqliteTransaction transaction, MailAccount account, CancellationToken token) => ScalarAsync<long>(connection, """
        SELECT count(*) FROM accounts WHERE typeof(id)='text' AND id=$id COLLATE BINARY
            AND typeof(display_name)='text' AND display_name=$display COLLATE BINARY
            AND typeof(primary_address)='text' AND primary_address=$address COLLATE BINARY
            AND typeof(provider_kind)='text' AND provider_kind=$provider COLLATE BINARY
            AND typeof(is_enabled)='integer' AND is_enabled=0 AND account_incarnation_id IS NULL;
        """, token, transaction, ("$id",account.Id),("$display",account.DisplayName),
        ("$address",account.PrimaryAddress),("$provider",account.ProviderKind.ToString()));
    private static Task<long> ReadExactRestoredArchiveFolderAsync(SqliteConnection connection,
        SqliteTransaction transaction, MailFolder folder, CancellationToken token) => ScalarAsync<long>(connection,"""
        SELECT count(*) FROM folders f WHERE typeof(f.id)='text' AND f.id=$id COLLATE BINARY
            AND typeof(f.account_id)='text' AND f.account_id=$account COLLATE BINARY
            AND typeof(f.name)='text' AND f.name=$name COLLATE BINARY
            AND typeof(f.kind)='text' AND f.kind=$kind COLLATE BINARY AND f.provider_path IS NULL
            AND typeof(f.total_count)='integer' AND f.total_count=(SELECT count(*) FROM messages m
                WHERE m.account_id=f.account_id AND m.folder_id=f.id)
            AND typeof(f.unread_count)='integer' AND f.unread_count=(SELECT count(*) FROM messages m
                WHERE m.account_id=f.account_id AND m.folder_id=f.id AND m.is_read=0);
        """,token,transaction,("$id",folder.Id),("$account",folder.AccountId),("$name",folder.Name),("$kind",folder.Kind.ToString()));
    private async Task ImportSupportedLocalMailRootAsync(SqliteConnection connection, SqliteTransaction transaction,
        RestoreAttemptWrite exact, ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed,
        ProfileTransferSqlArchiveRow row,
        Dictionary<ProfileTransferRestoreInputSession.MailRestoreRoot, RestoredMailRoot> roots,
        Action requireCurrent, CancellationToken token)
    {
        var entry = borrowed.RequireCurrentImportRow(exact.Plan, row);
        var original = borrowed.RequireCurrentMailRoot(exact.Plan, row);
        if (entry.Quarantine || original.Catalog != exact.Plan.SourceCatalog || original.Source != exact.Plan.SourceId ||
            !roots.TryGetValue(original, out var mapped) || !ReferenceEquals(mapped.Original, original) || mapped.Written)
            throw InvalidPeerRestore();
        var charge = MailRestoreProjection.RequiredReceiverBytes(row);
        if (charge < 0 || charge > entry.MailReceiverAdmitted - entry.MailReceiverClaimed) throw InvalidPeerRestore();
        entry.MailReceiverClaimed = checked(entry.MailReceiverClaimed + charge);
        if (!MailRestoreProjection.TryCapture(row, token, out var account, out var folder) ||
            account != original.Account || folder != original.Folder) throw InvalidPeerRestore();
        borrowed.RequireCurrentMailRoot(exact.Plan, row); requireCurrent();
        if (account is not null)
        {
            if (!entry.MailAccounts || account.IsEnabled || account.AccountIncarnationId is not null ||
                await ScalarAsync<long>(connection, """
                SELECT (SELECT count(*) FROM accounts WHERE id=$id COLLATE BINARY)+
                    (SELECT count(*) FROM imap_destination_scan_intents WHERE account_id IS $id);
                """, token, transaction, ("$id",mapped.Id)).ConfigureAwait(false) != 0) throw InvalidPeerRestore();
            borrowed.RequireCurrentMailRoot(exact.Plan, row); requireCurrent();
            var target = account with { Id = mapped.Id };
            await WriteAccountMetadataRowAsync(connection, transaction, target, false, token).ConfigureAwait(false);
            if (await ScalarAsync<long>(connection,"SELECT changes();",token,transaction).ConfigureAwait(false) != 1 ||
                await ReadExactRestoredArchiveAccountAsync(connection,transaction,target,token).ConfigureAwait(false) != 1)
                throw InvalidPeerRestore();
            borrowed.RequireCurrentMailRoot(exact.Plan, row); requireCurrent(); mapped.Written = true;
            await RecordSupportedRestoreTypedMapAsync(connection,transaction,exact,borrowed,row,
                8,account.Id,null,null,null,false,null,target.Id,null,token).ConfigureAwait(false);
        }
        else
        {
            if (!entry.MailFolders || folder is null) throw InvalidPeerRestore();
            RestoredMailRoot? parent = null;
            foreach (var candidate in roots.Values)
                if (candidate.Original.Account is { } sourceAccount && candidate.Original.Source == original.Source &&
                    sourceAccount.Id == folder.AccountId)
                { if (parent is not null) throw InvalidPeerRestore(); parent = candidate; }
            // Pre-resolution alone is not a target FK effect. The authentic
            // parent must have completed its original INSERT and raw readback.
            if (parent is null || !parent.Written || parent.Original.Account is not { } capturedParent ||
                await ReadExactRestoredArchiveAccountAsync(connection,transaction,
                    capturedParent with { Id = parent.Id },token).ConfigureAwait(false) != 1 ||
                await ScalarAsync<long>(connection,"SELECT count(*) FROM folders WHERE id=$id COLLATE BINARY;",
                    token,transaction,("$id",mapped.Id)).ConfigureAwait(false) != 0) throw InvalidPeerRestore();
            borrowed.RequireCurrentMailRoot(exact.Plan, row); requireCurrent();
            var target = folder with { Id = mapped.Id, AccountId = parent.Id };
            await WriteLocalImportFolderMetadataRowAsync(connection,transaction,parent.Id,target,false,token).ConfigureAwait(false);
            if (await ScalarAsync<long>(connection,"SELECT changes();",token,transaction).ConfigureAwait(false) != 1 ||
                await ScalarAsync<long>(connection,"""
                SELECT count(*) FROM folders WHERE typeof(id)='text' AND id=$id COLLATE BINARY
                    AND typeof(account_id)='text' AND account_id=$account COLLATE BINARY
                    AND typeof(name)='text' AND name=$name COLLATE BINARY
                    AND typeof(kind)='text' AND kind=$kind COLLATE BINARY AND provider_path IS NULL
                    AND typeof(total_count)='integer' AND total_count=0 AND typeof(unread_count)='integer' AND unread_count=0;
                """,token,transaction,("$id",target.Id),("$account",target.AccountId),("$name",target.Name),
                    ("$kind",target.Kind.ToString())).ConfigureAwait(false) != 1) throw InvalidPeerRestore();
            borrowed.RequireCurrentMailRoot(exact.Plan, row); requireCurrent(); mapped.Written = true;
            await RecordSupportedRestoreTypedMapAsync(connection,transaction,exact,borrowed,row,
                9,folder.Id,null,null,folder.AccountId,false,null,target.Id,null,token,targetParent:parent.Id).ConfigureAwait(false);
        }
    }
}
