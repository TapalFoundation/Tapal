// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

/// <summary>ONE current122 logical field/framing policy over the original three
/// roles. Native physical storage, serializer/parser peaks and retained working
/// loans remain separate. Compiled column views supply every identifier.</summary>
internal static class SqliteSubscriptionCurrentActionCharges
{
    internal static readonly string[] ParentTextColumns = TextColumns(MailSubscriptionCurrentActionsTransferFormat.CohortColumns);
    internal static readonly string[] MemberTextColumns = TextColumns(MailSubscriptionCurrentActionsTransferFormat.MemberColumns);
    internal static readonly string[] BatchTextColumns = TextColumns(MailSubscriptionCurrentActionsTransferFormat.BatchColumns);
    internal static readonly long ParentFramingBytes = Framing(MailSubscriptionCurrentActionsTransferFormat.CohortColumns);
    internal static readonly long MemberFramingBytes = Framing(MailSubscriptionCurrentActionsTransferFormat.MemberColumns);
    internal static readonly long BatchFramingBytes = Framing(MailSubscriptionCurrentActionsTransferFormat.BatchColumns);
    internal static readonly string ParentSql = FieldChargeSql("p.",MailSubscriptionCurrentActionsTransferFormat.CohortColumns,ParentTextColumns);
    internal static readonly string MemberSql = FieldChargeSql("m.",MailSubscriptionCurrentActionsTransferFormat.MemberColumns,MemberTextColumns);
    internal static readonly string BatchSql = FieldChargeSql("b.",MailSubscriptionCurrentActionsTransferFormat.BatchColumns,BatchTextColumns);

    private static long Framing(IReadOnlyList<ProfileLogicalSqlColumn> columns) =>
        checked(columns.Count*5L+columns.Count(column=>column.DeclaredType=="integer")*8L);
    private static string[] TextColumns(IReadOnlyList<ProfileLogicalSqlColumn> columns) =>
        columns.Where(column=>column.DeclaredType=="text").Select(column=>column.Name).ToArray();
    // Original fixed-role charge grammar, shared by original runtime aggregates
    // and the selected migration/receiver. Never caller SQL or a new SQL parser.
    private static string FieldChargeSql(string prefix,IReadOnlyList<ProfileLogicalSqlColumn> columns,string[] texts) =>
        Framing(columns).ToString(CultureInfo.InvariantCulture)+"+"+
        string.Join("+",texts.Select(name=>"coalesce(length(CAST("+prefix+name+" AS BLOB)),0)"));

    internal static long LegacyParentAdditionalFramingBytes =>
        ParentFramingBytes-Framing(MailCleaningCohortTransferFormat.CohortColumns);
    internal static long LegacyBatchAdditionalFramingBytes =>
        BatchFramingBytes-Framing(MailCleaningCohortTransferFormat.BatchColumns);
    internal static long LegacyMemberAdditionalLogicalBytes(Encoding encoding) => checked(
        MemberFramingBytes-Framing(MailCleaningCohortTransferFormat.MemberColumns)+
        encoding.GetByteCount("NotRequested")+encoding.GetByteCount("NotQueued"));

    internal static long InitialMemberLogicalBytes(string parent,string message,string incarnation,Encoding encoding,
        bool read,bool move) => checked(MemberFramingBytes+encoding.GetByteCount(parent)+encoding.GetByteCount(message)+
            encoding.GetByteCount(incarnation)+encoding.GetByteCount("Unreviewed")+
            encoding.GetByteCount(move?"Unentered":"Excluded")+encoding.GetByteCount(read?"Unentered":"NotRequested")+
            encoding.GetByteCount("NotQueued"));

    // Consumed by the original initializer/forward dependency guard BEFORE
    // snapshot creation or DROP. Actual old values/caches are qualified, then
    // target defaults/framing are charged. No byte row or graph materializes.
    internal static string MigrationCapacityPredicateSql
    {
        get
        {
            var budget=MailCleaningCohortStorageFormat.SelectedBudget;
            var oldParent=FieldChargeSql("p.",MailCleaningCohortTransferFormat.CohortColumns,TextColumns(MailCleaningCohortTransferFormat.CohortColumns));
            var oldMember=FieldChargeSql("m.",MailCleaningCohortTransferFormat.MemberColumns,TextColumns(MailCleaningCohortTransferFormat.MemberColumns));
            var oldBatch=FieldChargeSql("b.",MailCleaningCohortTransferFormat.BatchColumns,TextColumns(MailCleaningCohortTransferFormat.BatchColumns));
            static string N(long value)=>value.ToString(CultureInfo.InvariantCulture);
            return "WITH parent_cost AS (SELECT count(*) AS n,coalesce(sum("+oldParent+"+"+N(LegacyParentAdditionalFramingBytes)+"),0) AS bytes FROM mail_cleaning_cohorts p),"+
                "member_cost AS (SELECT count(*) AS n,coalesce(sum("+oldMember+"+"+
                    N(MemberFramingBytes-Framing(MailCleaningCohortTransferFormat.MemberColumns))+"+length(CAST('NotRequested' AS BLOB))+length(CAST('NotQueued' AS BLOB))),0) AS bytes FROM mail_cleaning_cohort_members m),"+
                "batch_cost AS (SELECT count(*) AS n,coalesce(sum("+oldBatch+"+"+N(LegacyBatchAdditionalFramingBytes)+"),0) AS bytes,"+
                    "coalesce(sum(length(intent_json)),0) AS intents,coalesce(sum(length(receipt_json)),0) AS receipts FROM mail_cleaning_cohort_batches b) "+
                "SELECT CASE WHEN p.n<="+N(budget.MaximumCohorts)+" AND m.n<="+N(budget.MaximumMembers)+" AND b.n<="+N(budget.MaximumBatches)+
                " AND p.bytes<="+N(budget.MaximumParentBytes)+" AND m.bytes<="+N(budget.MaximumMemberBytes)+" AND b.bytes<="+N(budget.MaximumBatchBytes)+
                " AND b.intents<="+N(budget.MaximumIntentBytes)+" AND b.receipts<="+N(budget.MaximumReceiptBytes)+
                " AND p.bytes+m.bytes+b.bytes+b.intents+b.receipts<="+N(budget.MaximumStoredBytes)+
                " AND NOT EXISTS(SELECT 1 FROM mail_cleaning_cohorts p WHERE typeof(p.header_bytes)!='integer' OR p.header_bytes!=("+oldParent+") "+
                    "OR typeof(p.member_bytes)!='integer' OR p.member_bytes!=(SELECT coalesce(sum("+oldMember+"),0) FROM mail_cleaning_cohort_members m WHERE m.cohort_id=p.id))"+
                " AND NOT EXISTS(SELECT 1 FROM mail_cleaning_cohort_batches b WHERE typeof(b.header_bytes)!='integer' OR b.header_bytes!=("+oldBatch+") "+
                    "OR typeof(b.intent_json) NOT IN('null','blob') OR typeof(b.receipt_json) NOT IN('null','blob')) "+
                "THEN 1 ELSE 0 END FROM parent_cost p,member_cost m,batch_cost b;";
        }
    }

    // Every old row survives with new defaults. Cached counters are repriced
    // from actual native values, not trusted as free capacity. The enclosing
    // original migration transaction rolls back on any unchanged class limit.
    internal static string RepriceMigrationSql =>
        "UPDATE mail_cleaning_cohort_batches AS b SET header_bytes=("+BatchSql+");\n"+
        "UPDATE mail_cleaning_cohorts AS p SET header_bytes=("+ParentSql+"),member_bytes="+
        "(SELECT coalesce(sum("+MemberSql+"),0) FROM mail_cleaning_cohort_members m WHERE m.cohort_id=p.id);\n";
}
