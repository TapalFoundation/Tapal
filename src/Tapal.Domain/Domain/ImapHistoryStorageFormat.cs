// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

// Closed source-only history shape, never provider or target activation authority.
public static class ImapHistoryStorageFormat
{
    public const string SessionsTableFingerprint = "892941c1926e4683551f964ae9e411a6a58557d03910961920e11fa956f95be4";
    public static IReadOnlyList<ProfileLogicalSqlColumn> SessionsColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("session_id","text",1,ProfileLogicalSqlReferenceKind.None,null),
        new("source_profile_epoch","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("account_id","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("account_incarnation_id","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("local_folder_id","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("folder_provider_path","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("writer_generation","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("target_activation","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("revision","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("phase","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("uid_validity","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("high_water_exclusive","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("scanned_through_uid","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("created_at","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("updated_at","text",0,ProfileLogicalSqlReferenceKind.None,null),
    ]);
    public const string IntervalsTableFingerprint = "a9206572337e22c388efe61357896b08a2386217079995eaaa73d607e029dc6e";
    public static IReadOnlyList<ProfileLogicalSqlColumn> IntervalsColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("session_id","text",1,ProfileLogicalSqlReferenceKind.ForeignRow,"imap_history_sessions"),
        new("page_id","text",2,ProfileLogicalSqlReferenceKind.ForeignRow,"imap_history_intervals"),
        new("row_kind","integer",3,ProfileLogicalSqlReferenceKind.None,null),
        new("observed_uid","integer",4,ProfileLogicalSqlReferenceKind.None,null),
        new("expected_revision","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("uid_validity","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("high_water_exclusive","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("after_uid","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("through_uid","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("observed_uids","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("observed_count","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("applied_count","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("not_applied_count","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("incoming_summary_id","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("decline_reason","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("candidate_message_id","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("parent_kind","integer",0,ProfileLogicalSqlReferenceKind.ForeignRow,"imap_history_intervals"),
        new("parent_uid","integer",0,ProfileLogicalSqlReferenceKind.ForeignRow,"imap_history_intervals"),
        new("resolution_page_id","text",0,ProfileLogicalSqlReferenceKind.ForeignRow,"imap_history_intervals"),
        new("resolution_kind","integer",0,ProfileLogicalSqlReferenceKind.ForeignRow,"imap_history_intervals"),
        new("resolution_uid","integer",0,ProfileLogicalSqlReferenceKind.ForeignRow,"imap_history_intervals"),
        new("observed_at","text",0,ProfileLogicalSqlReferenceKind.None,null),
    ]);
}
