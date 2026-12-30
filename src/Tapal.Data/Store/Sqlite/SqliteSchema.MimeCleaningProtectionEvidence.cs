// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string MimeCleaningProtectionEvidenceMigrationId = "0120_mime_cleaning_protection_evidence";
    public static string MimeCleaningProtectionEvidenceMigrationSql => """
        ALTER TABLE message_mime_list_evidence ADD COLUMN cleaning_list_id TEXT NULL;
        ALTER TABLE message_mime_list_evidence ADD COLUMN cleaning_list_unsubscribe TEXT NULL;
        ALTER TABLE message_mime_list_evidence ADD COLUMN cleaning_raw_sha256 TEXT NULL
            CHECK((cleaning_list_id IS NULL AND cleaning_list_unsubscribe IS NULL AND cleaning_raw_sha256 IS NULL) OR
                (typeof(cleaning_list_id)='text' AND typeof(cleaning_list_unsubscribe)='text'
                 AND length(cleaning_list_id) BETWEEN 1 AND $HEADER_CHARS$
                 AND length(cleaning_list_unsubscribe)<= $HEADER_CHARS$
                 AND length(cleaning_list_id)+length(cleaning_list_unsubscribe)<= $HEADER_CHARS$
                 AND length(CAST(cleaning_list_id AS BLOB))+length(CAST(cleaning_list_unsubscribe AS BLOB))<= $HEADER_BYTES$
                 AND instr(cleaning_list_id,char(0))=0 AND instr(cleaning_list_unsubscribe,char(0))=0
                 AND typeof(cleaning_raw_sha256)='text' AND length(cleaning_raw_sha256)=64
                 AND instr(cleaning_raw_sha256,char(0))=0 AND cleaning_raw_sha256 NOT GLOB '*[^0-9a-f]*'));
        ALTER TABLE provider_content_publications ADD COLUMN cleaning_protection_evidence_sha256 TEXT NULL
            CHECK(cleaning_protection_evidence_sha256 IS NULL OR
                (typeof(cleaning_protection_evidence_sha256)='text' AND length(cleaning_protection_evidence_sha256)=64
                 AND instr(cleaning_protection_evidence_sha256,char(0))=0 AND cleaning_protection_evidence_sha256 NOT GLOB '*[^0-9a-f]*'));
        CREATE TRIGGER provider_content_cleaning_new_plan
        BEFORE INSERT ON provider_content_publications WHEN NEW.cleaning_protection_evidence_sha256 IS NULL
        BEGIN SELECT RAISE(ABORT,'A new provider plan requires bound optional cleaning inputs.'); END;
        CREATE TRIGGER provider_content_cleaning_immutable
        BEFORE UPDATE OF cleaning_protection_evidence_sha256 ON provider_content_publications
        WHEN NEW.cleaning_protection_evidence_sha256 IS NOT OLD.cleaning_protection_evidence_sha256
        BEGIN SELECT RAISE(ABORT,'A provider cleaning input digest cannot change.'); END;
        """.Replace("$HEADER_CHARS$",MimeCleaningProtectionEvidenceFormat.MaximumHeaderCharacters.ToString(CultureInfo.InvariantCulture),StringComparison.Ordinal)
            .Replace("$HEADER_BYTES$",MimeCleaningProtectionEvidenceFormat.MaximumHeaderEncodedBytes.ToString(CultureInfo.InvariantCulture),StringComparison.Ordinal);

    public static string BuildMimeCleaning120RestoreSchema() => BuildFutureRuleExecution119RestoreSchema()
        .Replace("source_catalog<=119","source_catalog<=120",StringComparison.Ordinal)
        .Replace("source_catalog BETWEEN 94 AND 119","source_catalog BETWEEN 94 AND 120",StringComparison.Ordinal)
        .Replace("source_catalog IN(118,119)","source_catalog IN(118,119,120)",StringComparison.Ordinal);

    // Exact trusted source operands only; no caller SQL, schema inference or
    // executing query is accepted by this fixed-purpose source emitter.
    public static string BuildMimeCleaning120EvidenceTableSchema()
    {
        var table = Cleaning120FixedTable(MessageMimeListEvidenceMigrationSql,"message_mime_list_evidence",true);
        table = Cleaning120AppendColumn(table,Cleaning120FixedColumn(LocalImportMimeListEvidenceMigrationSql,"message_mime_list_evidence","local_import_creation_token"));
        table = Cleaning120AppendColumn(table,Cleaning120FixedColumn(LocalImportMimeListEvidenceMigrationSql,"message_mime_list_evidence","local_import_raw_sha256"));
        foreach (var column in new[]{"cleaning_list_id","cleaning_list_unsubscribe","cleaning_raw_sha256"})
            table = Cleaning120AppendColumn(table,Cleaning120FixedColumn(MimeCleaningProtectionEvidenceMigrationSql,"message_mime_list_evidence",column));
        return table;
    }
    public static string BuildMimeCleaning120PublicationTableSchema()
    {
        var table = Cleaning120FixedTable(Pop3ContentRouteMigrationSql,"provider_content_publications_upgrade38",false)
            .Replace("CREATE TABLE provider_content_publications_upgrade38", "CREATE TABLE provider_content_publications",StringComparison.Ordinal);
        table=Cleaning120AppendColumn(table,Cleaning120FixedColumn(MessageMimeListEvidenceMigrationSql,"provider_content_publications","list_evidence_sha256"));
        foreach(var column in new[]{"reply_watch_origin_version","reply_watch_message_incarnation","reply_watch_commit_order"})
            table=Cleaning120AppendColumn(table,Cleaning120FixedColumn(ReplyWatchPublicationLineageMigrationSql,"provider_content_publications",column));
        table=Cleaning120AppendColumn(table,Cleaning120FixedColumn(MessageMimeImportanceEvidenceMigrationSql,"provider_content_publications","importance_evidence_sha256"));
        return Cleaning120AppendColumn(table,Cleaning120FixedColumn(MimeCleaningProtectionEvidenceMigrationSql,"provider_content_publications","cleaning_protection_evidence_sha256"));
    }
    private static string Cleaning120FixedTable(string original,string name,bool withoutRowId)
    {
        var marker="CREATE TABLE "+name+" (";var at=original.IndexOf(marker,StringComparison.Ordinal);
        var end=at<0?-1:original.IndexOf(withoutRowId?") WITHOUT ROWID;":"\n);",at,StringComparison.Ordinal);
        // Fixed source indentation is already stripped by the raw-string literal.
        if(!withoutRowId && end<0)end=original.IndexOf("\n        );",at,StringComparison.Ordinal);
        if(at<0 || end<at)throw new InvalidOperationException("The original cleaning table source changed.");
        return original[at..(end+(withoutRowId?") WITHOUT ROWID;".Length:original[end..].IndexOf(';')+1))];
    }
    private static string Cleaning120FixedColumn(string original,string table,string column)
    {
        var marker="ALTER TABLE "+table+" ADD COLUMN "+column+" ";var at=original.IndexOf(marker,StringComparison.Ordinal);
        var end=at<0?-1:original.IndexOf(';',at);
        if(at<0 || end<at || original.IndexOf(marker,at+1,StringComparison.Ordinal)>=0)
            throw new InvalidOperationException("The original cleaning column source changed.");
        return original[(at+marker.Length-column.Length-1)..end];
    }
    private static string Cleaning120AppendColumn(string table,string column)
    {
        var check=table.StartsWith("CREATE TABLE provider_content_publications (",StringComparison.Ordinal)
            ? table.IndexOf("\n    CHECK(planned_blob_count = attachment_count + 1),",StringComparison.Ordinal) : -1;
        var end=check>=0?check:table.LastIndexOf(')');
        if(end<0)throw new InvalidOperationException("The original cleaning table boundary changed.");
        if(check>=0)return table.Insert(check,"\n    "+column+",");
        return table.Insert(end,",\n    "+column+"\n");
    }
    public static string BuildMimeCleaningProtectionEvidenceMigrationSql()
    {
        string[] tables=["restore_import_items_v10","restore_import_quarantine_items_v10",
            "restore_import_item_observations_v10","restore_import_typed_identity_maps_v10"];
        var sql=new System.Text.StringBuilder();
        foreach(var table in tables)sql.Append("CREATE TABLE tapal_").Append(table).Append("_snapshot120 AS SELECT * FROM ").Append(table).AppendLine(";");
        foreach(var table in tables.Reverse())sql.Append("DROP TABLE ").Append(table).AppendLine(";");
        sql.AppendLine(BuildMimeCleaning120RestoreSchema());
        foreach(var table in tables)sql.Append("INSERT INTO ").Append(table).Append(" SELECT * FROM tapal_").Append(table).AppendLine("_snapshot120;");
        foreach(var table in tables.Reverse())sql.Append("DROP TABLE tapal_").Append(table).AppendLine("_snapshot120;");
        sql.AppendLine(MimeCleaningProtectionEvidenceMigrationSql);return sql.ToString();
    }
}

public sealed partial class SqliteLocalMailStore
{
    private async Task RequireMimeCleaning120MigrationDependenciesAsync(SqliteConnection connection,
        SqliteTransaction transaction,CancellationToken token)
    {
        // SAME four-table FK-ON/unknown-edge refusal, before any destructive DDL.
        await RequireFuture119MigrationDependenciesAsync(connection,transaction,token).ConfigureAwait(false);
        var source=new MicrosoftProfileSqlQuery(connection,transaction);
        source.ReserveOwned(4096,128);
        var metadata=await ReadLocalProfileRowsAsync(connection,transaction,"""
            SELECT name,typeof(sql),length(CAST(sql AS BLOB)) FROM sqlite_schema
            WHERE type='table' AND name IN('message_mime_list_evidence','provider_content_publications') ORDER BY name;
            """,reader=>(Name:reader.GetString(0),Type:reader.GetString(1),Bytes:reader.IsDBNull(2)?-1L:reader.GetInt64(2)),3,token);
        if(metadata.Count!=2 || metadata.Any(value=>value.Type!="text" || value.Bytes<1 || value.Bytes>SelectedSchemaObjectSqlLimit))
            throw SelectedMigrationHeld();
        var total=checked(metadata.Sum(value=>value.Bytes));
        // Native lengths precede both SQL text factories and the original token
        // lists/hash readback. Exact current size, no inherited/refunded credit.
        source.ReserveOwned(checked(64L*total+65536),checked((int)(8L*total+1024)));
        var rows=await ReadLocalProfileRowsAsync(connection,transaction,"""
            SELECT name,CASE WHEN typeof(sql)='text' AND length(CAST(sql AS BLOB)) BETWEEN 1 AND 131072 THEN sql ELSE NULL END
            FROM sqlite_schema WHERE type='table' AND name IN('message_mime_list_evidence','provider_content_publications') ORDER BY name;
            """,reader=>(Name:reader.GetString(0),Sql:reader.IsDBNull(1)?null:reader.GetString(1)),3,token);
        if(rows.Count!=2)throw SelectedMigrationHeld();
        foreach(var row in rows)
            if(row.Sql is null || ProfileSqlTokenSha(row.Sql,source:source)!=ProfileTransferSqlCarrierPolicy.Specification(row.Name,119).SchemaSha256)
                throw SelectedMigrationHeld();
    }
}
