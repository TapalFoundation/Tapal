// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private static async Task RequireNoUnsettledMailCleaningForAccountRemovalAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId, CancellationToken token)
    {
        // The original removal/archive transaction owns this scalar read. Use
        // the same settled-child/member facts as the live cohort owner, across
        // this owning account only. A parent phase alone is not entered work.
        // Imported rows have no current publisher or effect invocation: their
        // old phase/receipt/cleanup flags remain removable historical DATA.
        if (await ScalarAsync<long>(connection, $$"""
            SELECT EXISTS(SELECT 1 FROM mail_cleaning_cohorts p
                WHERE p.owner_account_id=$account COLLATE BINARY AND p.phase!='ImportedInert' AND
                    (EXISTS(SELECT 1 FROM mail_cleaning_cohort_batches b WHERE b.cohort_id=p.id AND
                        (b.phase!='Settled' OR b.file_retirement_known!=1 OR b.physical_settlement_known!=1 OR
                            b.receipt_json IS NULL OR b.receipt_sha256 IS NULL)) OR
                     EXISTS(SELECT 1 FROM mail_cleaning_cohort_members m WHERE m.cohort_id=p.id AND
                        (m.cleanup_held!=0 OR m.outcome='EffectUnconfirmed' OR
                            (m.operation_id IS NOT NULL AND m.physical_settlement_known!=1) OR
                            (p.row_action_format=2 AND
                                ({{OriginalCleaningReadMemberDebtSql}}))))));
            """, token, transaction, ("$account", accountId)).ConfigureAwait(false) != 0)
            throw new InvalidOperationException("Account changes are held because recorded mail actions still need to settle.");
    }
}
