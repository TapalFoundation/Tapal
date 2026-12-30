namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Only these fixed SQL aliases are accepted; no caller text enters SQL.
    // This predicate is intentionally stricter than column CHECKs. A legacy,
    // partial, malformed or identity-mismatched row stays visible for review
    // but can neither appear actionable nor be automatically claimed.
    private static string QueueCreationWitnessCurrentSql(string alias)
    {
        if (alias is not ("operation_queue" or "candidate" or "claim"))
            throw new ArgumentOutOfRangeException(nameof(alias));
        return $$"""
            typeof({{alias}}.creation_incarnation_id)='text'
            AND length({{alias}}.creation_incarnation_id)=32
            AND length(CAST({{alias}}.creation_incarnation_id AS BLOB))=32
            AND {{alias}}.creation_incarnation_id NOT GLOB '*[^0-9a-f]*'
            AND {{alias}}.creation_incarnation_id<>'00000000000000000000000000000000'
            AND typeof({{alias}}.creation_provider_kind)='text'
            AND typeof({{alias}}.creation_primary_address)='text'
            AND length({{alias}}.creation_primary_address) BETWEEN 1 AND 4096
            AND length(CAST({{alias}}.creation_primary_address AS BLOB))<=16384
            AND instr({{alias}}.creation_primary_address,char(0))=0
            AND EXISTS(SELECT 1 FROM accounts AS creation_account
                WHERE creation_account.id={{alias}}.account_id COLLATE BINARY
                  AND typeof(creation_account.is_enabled)='integer'
                  AND creation_account.is_enabled=1
                  AND creation_account.account_incarnation_id={{alias}}.creation_incarnation_id COLLATE BINARY
                  AND creation_account.provider_kind={{alias}}.creation_provider_kind COLLATE BINARY
                  AND creation_account.primary_address={{alias}}.creation_primary_address COLLATE BINARY)
            AND NOT EXISTS(SELECT 1 FROM account_removal_intents AS removing
                WHERE removing.account_id={{alias}}.account_id COLLATE BINARY)
            AND NOT EXISTS(SELECT 1 FROM restored_account_reservations AS restored
                WHERE restored.account_id={{alias}}.account_id COLLATE BINARY)
            AND (
                ({{alias}}.creation_provider_kind='Gmail' COLLATE BINARY
                 AND {{alias}}.creation_principal_issuer='https://accounts.google.com' COLLATE BINARY
                 AND typeof({{alias}}.creation_principal_subject)='text'
                 AND length({{alias}}.creation_principal_subject) BETWEEN 1 AND 255
                 AND length(CAST({{alias}}.creation_principal_subject AS BLOB))=length({{alias}}.creation_principal_subject)
                 AND {{alias}}.creation_principal_subject NOT GLOB '*[^!-~]*'
                 AND {{alias}}.creation_principal_tenant_id IS NULL
                 AND {{alias}}.creation_imap_writer_generation IS NULL
                 AND {{alias}}.creation_imap_authority_digest IS NULL)
                OR
                ({{alias}}.creation_provider_kind='MicrosoftGraph' COLLATE BINARY
                 AND typeof({{alias}}.creation_principal_tenant_id)='text'
                 AND length({{alias}}.creation_principal_tenant_id)=36
                 AND length(CAST({{alias}}.creation_principal_tenant_id AS BLOB))=36
                 AND substr({{alias}}.creation_principal_tenant_id,9,1)='-'
                 AND substr({{alias}}.creation_principal_tenant_id,14,1)='-'
                 AND substr({{alias}}.creation_principal_tenant_id,19,1)='-'
                 AND substr({{alias}}.creation_principal_tenant_id,24,1)='-'
                 AND length(replace({{alias}}.creation_principal_tenant_id,'-',''))=32
                 AND replace({{alias}}.creation_principal_tenant_id,'-','') NOT GLOB '*[^0-9a-f]*'
                 AND replace({{alias}}.creation_principal_tenant_id,'-','')<>'00000000000000000000000000000000'
                 AND {{alias}}.creation_principal_issuer=
                     ('https://login.microsoftonline.com/' || {{alias}}.creation_principal_tenant_id || '/v2.0') COLLATE BINARY
                 AND typeof({{alias}}.creation_principal_subject)='text'
                 AND length({{alias}}.creation_principal_subject)=36
                 AND length(CAST({{alias}}.creation_principal_subject AS BLOB))=36
                 AND substr({{alias}}.creation_principal_subject,9,1)='-'
                 AND substr({{alias}}.creation_principal_subject,14,1)='-'
                 AND substr({{alias}}.creation_principal_subject,19,1)='-'
                 AND substr({{alias}}.creation_principal_subject,24,1)='-'
                 AND length(replace({{alias}}.creation_principal_subject,'-',''))=32
                 AND replace({{alias}}.creation_principal_subject,'-','') NOT GLOB '*[^0-9a-f]*'
                 AND replace({{alias}}.creation_principal_subject,'-','')<>'00000000000000000000000000000000'
                 AND {{alias}}.creation_imap_writer_generation IS NULL
                 AND {{alias}}.creation_imap_authority_digest IS NULL)
                OR
                ({{alias}}.creation_provider_kind='ImapSmtp' COLLATE BINARY
                 AND {{alias}}.creation_principal_issuer IS NULL
                 AND {{alias}}.creation_principal_subject IS NULL
                 AND {{alias}}.creation_principal_tenant_id IS NULL
                 AND typeof({{alias}}.creation_imap_writer_generation)='text'
                 AND length({{alias}}.creation_imap_writer_generation)=32
                 AND length(CAST({{alias}}.creation_imap_writer_generation AS BLOB))=32
                 AND {{alias}}.creation_imap_writer_generation NOT GLOB '*[^0-9a-f]*'
                 AND {{alias}}.creation_imap_writer_generation<>'00000000000000000000000000000000'
                 AND typeof({{alias}}.creation_imap_authority_digest)='text'
                 AND length({{alias}}.creation_imap_authority_digest)=64
                 AND length(CAST({{alias}}.creation_imap_authority_digest AS BLOB))=64
                 AND {{alias}}.creation_imap_authority_digest NOT GLOB '*[^0-9a-f]*'
                 AND {{alias}}.creation_imap_authority_digest<>'0000000000000000000000000000000000000000000000000000000000000000')
            )
            """;
    }

    private static readonly string OrdinaryQueueCreationWitnessSql =
        QueueCreationWitnessCurrentSql("operation_queue");
    private static readonly string CandidateQueueCreationWitnessSql =
        QueueCreationWitnessCurrentSql("candidate");
    private static readonly string ClaimedQueueCreationWitnessSql =
        QueueCreationWitnessCurrentSql("claim");
}
