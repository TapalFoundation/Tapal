// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Exact additional origin view; malformed/partial is state2, never the
    // historical independent all-NULL state0. CASE bounds precede GetString.
    private static class SubscriptionActionQueueProjection
    {
        internal static readonly string Sql=Build();
        private static string Build()
        {
            const string hex=" NOT GLOB '*[^0-9a-f]*'";
            static string ReadId(string name)=>"typeof("+name+")='text' AND length("+name+")=41 AND substr("+name+",1,9)='markread-' AND substr("+name+",10) NOT GLOB '*[^0-9a-f]*'";
            (string Name,string Bound)[] columns=
            [
                ("subscription_action_format","typeof(subscription_action_format)='integer' AND subscription_action_format=2"),
                ("subscription_cohort_id","typeof(subscription_cohort_id)='text' AND length(subscription_cohort_id)=32 AND subscription_cohort_id"+hex),
                ("subscription_batch_id","typeof(subscription_batch_id)='text' AND length(subscription_batch_id)=32 AND subscription_batch_id"+hex),
                ("subscription_member_ordinal","typeof(subscription_member_ordinal)='integer' AND subscription_member_ordinal>=0"),
                ("subscription_requested_actions","typeof(subscription_requested_actions)='integer' AND subscription_requested_actions IN(1,2,3)"),
                ("subscription_action_leg","typeof(subscription_action_leg)='text' AND subscription_action_leg IN('Read','Move')"),
                ("subscription_read_operation_id",ReadId("subscription_read_operation_id")),
                ("subscription_move_operation_id","typeof(subscription_move_operation_id)='text' AND length(subscription_move_operation_id) BETWEEN 32 AND 40 AND length(CAST(subscription_move_operation_id AS BLOB))<=160"),
                ("subscription_required_read_operation_id",ReadId("subscription_required_read_operation_id"))
            ];
            var allNull=string.Join(" AND ",columns.Select(column=>column.Name+" IS NULL"));
            var required=string.Join(" AND ",columns.Take(6).Select(column=>"("+column.Bound+")"));
            var optional=string.Join(" AND ",columns.Skip(6).Select(column=>"("+column.Name+" IS NULL OR ("+column.Bound+"))"));
            var exactId="((subscription_action_leg='Read' AND id=subscription_read_operation_id) OR (subscription_action_leg='Move' AND id=subscription_move_operation_id))";
            var payloadBound="CASE WHEN typeof(payload)='text' AND length(payload) BETWEEN 1 AND 65536 THEN length(CAST(payload AS BLOB))<=65536 ELSE 0 END=1";
            return string.Join(",",columns.Select(column=>"CASE WHEN "+column.Bound+" THEN "+column.Name+" ELSE NULL END AS "+column.Name))+ ","+
                "CASE WHEN "+allNull+" THEN 0 WHEN "+required+" AND "+optional+" AND "+exactId+" AND ("+payloadBound+") THEN 1 ELSE 2 END AS subscription_action_projection_state";
        }
    }

    private static MailSubscriptionCurrentActionQueueOrigin? ReadSubscriptionActionQueueOrigin(SqliteDataReader reader,MessageOperationKind kind)
    {
        // Base original queue columns0..27 are unchanged. This projection is
        // emitted by the SAME original creation-identity view for every reader.
        if(reader.GetFieldType(37)!=typeof(long) || reader.GetInt64(37) is not (0 or 1))
            throw new InvalidDataException("The subscription queue origin is malformed or incomplete.");
        if(reader.GetInt64(37)==0)
        {
            for(var at=28;at<37;at++)if(!reader.IsDBNull(at))throw InvalidFrozenCleaningProjection();
            return null;
        }
        string? Optional(int at)=>reader.IsDBNull(at)?null:reader.GetString(at);
        var leg=reader.GetString(33);
        if(!Enum.TryParse<MailSubscriptionCurrentActionLeg>(leg,out var actionLeg) || actionLeg.ToString()!=leg)
            throw InvalidFrozenCleaningProjection();
        var value=new MailSubscriptionCurrentActionQueueOrigin(reader.GetInt32(28),reader.GetString(29),reader.GetString(30),reader.GetInt64(31),
            (MailSubscriptionCurrentActions)reader.GetInt32(32),actionLeg,Optional(34),Optional(35),Optional(36));
        if(!MailSubscriptionCurrentActionsFormat.IsQueueOrigin(value,reader.GetString(0),kind))throw InvalidFrozenCleaningProjection();
        return value;
    }

    // Additional explicit typed dependency inside the ORIGINAL native claim.
    // Independent all-NULL entries retain their old policy. Neither created_at,
    // a generic completed flag, a missing predecessor nor ImportedInert permits
    // the combined Move. Member PK+exact typed origins supply the join; no index.
    private const string CandidateSubscriptionActionWitnessSql="""
        ((candidate.subscription_action_format IS NULL AND candidate.subscription_cohort_id IS NULL AND
          candidate.subscription_batch_id IS NULL AND candidate.subscription_member_ordinal IS NULL AND
          candidate.subscription_requested_actions IS NULL AND candidate.subscription_action_leg IS NULL AND
          candidate.subscription_read_operation_id IS NULL AND candidate.subscription_move_operation_id IS NULL AND
          candidate.subscription_required_read_operation_id IS NULL) OR
         (candidate.subscription_action_format=2 AND candidate.rules_origin_format=0 AND
          CASE WHEN typeof(candidate.payload)='text' AND length(candidate.payload) BETWEEN 1 AND 65536
               THEN length(CAST(candidate.payload AS BLOB))<=65536 ELSE 0 END=1 AND EXISTS(
            SELECT 1 FROM mail_cleaning_cohorts p
              JOIN mail_cleaning_cohort_members m ON m.cohort_id=p.id AND m.ordinal=candidate.subscription_member_ordinal
              JOIN mail_cleaning_cohort_batches b ON b.cohort_id=p.id AND b.id=candidate.subscription_batch_id
            WHERE p.id=candidate.subscription_cohort_id AND p.row_action_format=2 AND p.phase!='ImportedInert'
              AND p.source_account_id=candidate.account_id AND p.requested_actions=candidate.subscription_requested_actions
              AND m.message_id=candidate.message_id AND m.batch_id=b.id AND b.row_action_format=2
              AND p.source_account_incarnation=candidate.creation_incarnation_id AND p.source_provider_kind=candidate.creation_provider_kind
              AND EXISTS(SELECT 1 FROM account_removal_generations lifetime WHERE lifetime.account_id=p.source_account_id
                  AND lifetime.generation=p.source_account_generation)
              AND EXISTS(SELECT 1 FROM message_row_incarnations incarnation WHERE incarnation.message_id=m.message_id
                  AND incarnation.incarnation=m.message_incarnation)
              AND EXISTS(SELECT 1 FROM messages current_message JOIN message_folder_placements placement ON placement.message_id=current_message.id
                  WHERE current_message.id=m.message_id AND current_message.account_id=p.source_account_id
                    AND (((p.requested_actions & 2)!=0 AND current_message.folder_id=b.destination_folder_id
                          AND placement.generation=m.committed_placement_generation) OR
                         (p.requested_actions=1 AND current_message.folder_id=p.source_folder_id
                          AND placement.generation=m.read_source_placement_generation)))
              AND b.phase='Settled' AND b.file_publication_known=1 AND b.file_retirement_known=1 AND b.physical_settlement_known=1
              AND m.cleanup_held=0 AND m.read_cleanup_held=0 AND m.read_provider_cleanup_held=0
              AND ((p.requested_actions IN(1,3) AND m.read_operation_id=candidate.subscription_read_operation_id
                    AND m.read_queue_operation_id=m.read_operation_id AND m.read_physical_settlement_known=1
                    AND m.read_local_outcome IN('AlreadyRead','Committed')) OR
                   (p.requested_actions=2 AND candidate.subscription_read_operation_id IS NULL))
              AND ((p.requested_actions IN(2,3) AND m.operation_id=candidate.subscription_move_operation_id
                    AND m.queue_operation_id=m.operation_id AND m.physical_settlement_known=1 AND m.outcome='ProviderQueued') OR
                   (p.requested_actions=1 AND candidate.subscription_move_operation_id IS NULL))
              AND ((candidate.subscription_action_leg='Read' AND candidate.kind='MarkRead' AND
                    candidate.id=m.read_queue_operation_id AND candidate.subscription_required_read_operation_id IS NULL) OR
                   (candidate.subscription_action_leg='Move' AND candidate.kind IN('Move','Archive','Delete') AND candidate.id=m.queue_operation_id AND
                    ((p.requested_actions=2 AND candidate.subscription_required_read_operation_id IS NULL) OR
                     (p.requested_actions=3 AND candidate.subscription_required_read_operation_id=m.read_operation_id
                      AND m.read_provider_observation IN('Acknowledged','PresentRead') AND m.read_provider_terminal_known=1
                      AND m.read_provider_retirement_known=1
                      AND EXISTS(SELECT 1 FROM messages actual_message WHERE actual_message.id=m.message_id
                          AND actual_message.account_id=p.source_account_id
                          AND COALESCE(actual_message.provider_message_id,actual_message.id)=m.read_provider_message_id COLLATE BINARY)
                      AND (p.source_provider_kind!='ImapSmtp' OR EXISTS(SELECT 1 FROM provider_message_locations actual_route
                          WHERE actual_route.account_id=p.source_account_id AND actual_route.message_id=m.message_id
                            AND actual_route.folder_provider_path=m.read_provider_folder_path COLLATE BINARY
                            AND actual_route.provider_message_id=m.read_provider_message_id COLLATE BINARY
                            AND actual_route.uid_validity=m.read_provider_uid_validity
                            AND m.read_provider_uid_validity BETWEEN 1 AND 4294967295
                            AND actual_route.pending_operation_id IS NULL AND actual_route.pending_destination_path IS NULL
                            AND (SELECT count(*) FROM (SELECT 1 FROM provider_message_locations same_route
                                WHERE same_route.account_id=actual_route.account_id AND
                                    same_route.folder_provider_path=actual_route.folder_provider_path COLLATE BINARY AND
                                    same_route.provider_message_id=actual_route.provider_message_id COLLATE BINARY AND
                                    same_route.uid_validity=actual_route.uid_validity LIMIT 2))=1))
                      AND EXISTS(SELECT 1 FROM operation_queue predecessor
                        WHERE predecessor.id=m.read_operation_id AND predecessor.status='completed'
                          AND predecessor.kind='MarkRead' AND predecessor.account_id=candidate.account_id AND predecessor.message_id=candidate.message_id
                          AND predecessor.subscription_action_format=2 AND predecessor.subscription_action_leg='Read'
                          AND predecessor.subscription_cohort_id=p.id AND predecessor.subscription_batch_id=b.id
                          AND predecessor.subscription_member_ordinal=m.ordinal AND predecessor.subscription_requested_actions=p.requested_actions
                          AND predecessor.subscription_read_operation_id=m.read_operation_id AND predecessor.subscription_move_operation_id=m.operation_id
                          AND predecessor.subscription_required_read_operation_id IS NULL))))))))
        """;
}
