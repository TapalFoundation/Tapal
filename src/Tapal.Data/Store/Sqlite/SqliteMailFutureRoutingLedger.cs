// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IMailFutureRoutingLedgerStore
{
    // Purpose counters precede raw/direct-array, strict string, model, list and
    // refusing-result factories. They are payload bounds, not reservations,
    // SQL planner/native heap guarantees or GC-refunded credit.
    private sealed class FutureRoutingOutputAdmission
    {
        private long bytes,characters;
        internal void Charge(long encoded,long utf16)
        {
            if(encoded<0 || utf16<0 || encoded>MailFutureRoutingLedgerLimits.MaximumOutputEncodedBytes-bytes ||
                utf16>MailFutureRoutingLedgerLimits.MaximumOutputUtf16Characters-characters)
                throw new InvalidDataException("The future-ledger output exceeds its declared purpose policy.");
            bytes+=encoded; characters+=utf16;
        }
    }

    private const string FutureActivationProjection = """
        typeof(id),
        length(CAST(id AS BLOB)),
        CAST(id AS BLOB),
        typeof(original_activation_id),
        length(CAST(original_activation_id AS BLOB)),
        CAST(original_activation_id AS BLOB),
        typeof(owner_account_id),
        length(CAST(owner_account_id AS BLOB)),
        CAST(owner_account_id AS BLOB),
        typeof(source_account_id),
        length(CAST(source_account_id AS BLOB)),
        CAST(source_account_id AS BLOB),
        typeof(source_account_incarnation_id),
        length(CAST(source_account_incarnation_id AS BLOB)),
        CAST(source_account_incarnation_id AS BLOB),
        typeof(source_database_epoch),
        length(CAST(source_database_epoch AS BLOB)),
        CAST(source_database_epoch AS BLOB),
        typeof(observed_list_id),
        length(CAST(observed_list_id AS BLOB)),
        CAST(observed_list_id AS BLOB),
        typeof(rule_id),
        length(CAST(rule_id AS BLOB)),
        CAST(rule_id AS BLOB),
        typeof(rule_fingerprint),
        length(CAST(rule_fingerprint AS BLOB)),
        CAST(rule_fingerprint AS BLOB),
        typeof(provider_kind),
        length(CAST(provider_kind AS BLOB)),
        CAST(provider_kind AS BLOB),
        typeof(primary_address),
        length(CAST(primary_address AS BLOB)),
        CAST(primary_address AS BLOB),
        typeof(writer_generation),
        length(CAST(writer_generation AS BLOB)),
        CAST(writer_generation AS BLOB),
        typeof(imap_authority_sha256),
        length(CAST(imap_authority_sha256 AS BLOB)),
        CAST(imap_authority_sha256 AS BLOB),
        typeof(source_folder_id),
        length(CAST(source_folder_id AS BLOB)),
        CAST(source_folder_id AS BLOB),
        typeof(source_folder_provider_path),
        length(CAST(source_folder_provider_path AS BLOB)),
        CAST(source_folder_provider_path AS BLOB),
        typeof(source_uid_validity),
        source_uid_validity,
        typeof(activation_uidnext_floor),
        activation_uidnext_floor,
        typeof(destination_folder_id),
        length(CAST(destination_folder_id AS BLOB)),
        CAST(destination_folder_id AS BLOB),
        typeof(destination_folder_provider_path),
        length(CAST(destination_folder_provider_path AS BLOB)),
        CAST(destination_folder_provider_path AS BLOB),
        typeof(destination_uid_validity),
        destination_uid_validity,
        typeof(phase),
        phase,
        typeof(original_phase),
        original_phase,
        typeof(revision),
        revision,
        typeof(original_revision),
        original_revision,
        typeof(scanned_through_uid),
        scanned_through_uid,
        typeof(high_water_exclusive),
        high_water_exclusive,
        typeof(hold_reason),
        hold_reason,
        typeof(created_at),
        length(CAST(created_at AS BLOB)),
        CAST(created_at AS BLOB),
        typeof(updated_at),
        length(CAST(updated_at AS BLOB)),
        CAST(updated_at AS BLOB),
        typeof(activation_input_sha256),
        length(CAST(activation_input_sha256 AS BLOB)),
        CAST(activation_input_sha256 AS BLOB),
        typeof(base_file_generation),
        length(CAST(base_file_generation AS BLOB)),
        CAST(base_file_generation AS BLOB),
        typeof(base_file_sha256),
        length(CAST(base_file_sha256 AS BLOB)),
        CAST(base_file_sha256 AS BLOB),
        typeof(preparation_message_id),
        length(CAST(preparation_message_id AS BLOB)),
        CAST(preparation_message_id AS BLOB),
        typeof(preparation_message_incarnation),
        length(CAST(preparation_message_incarnation AS BLOB)),
        CAST(preparation_message_incarnation AS BLOB),
        typeof(preparation_content_witness),
        length(CAST(preparation_content_witness AS BLOB)),
        CAST(preparation_content_witness AS BLOB),
        typeof(preparation_raw_pointer_witness),
        length(CAST(preparation_raw_pointer_witness AS BLOB)),
        CAST(preparation_raw_pointer_witness AS BLOB),
        typeof(preparation_raw_mime_sha256),
        length(CAST(preparation_raw_mime_sha256 AS BLOB)),
        CAST(preparation_raw_mime_sha256 AS BLOB),
        typeof(published_file_generation),
        length(CAST(published_file_generation AS BLOB)),
        CAST(published_file_generation AS BLOB),
        typeof(published_file_sha256),
        length(CAST(published_file_sha256 AS BLOB)),
        CAST(published_file_sha256 AS BLOB),
        typeof(page_id),
        length(CAST(page_id AS BLOB)),
        CAST(page_id AS BLOB),
        typeof(page_request_sha256),
        length(CAST(page_request_sha256 AS BLOB)),
        CAST(page_request_sha256 AS BLOB),
        typeof(page_input_sha256),
        length(CAST(page_input_sha256 AS BLOB)),
        CAST(page_input_sha256 AS BLOB),
        typeof(page_cohort_sha256),
        length(CAST(page_cohort_sha256 AS BLOB)),
        CAST(page_cohort_sha256 AS BLOB),
        typeof(page_expected_revision),
        page_expected_revision,
        typeof(page_committed_revision),
        page_committed_revision,
        typeof(page_after_uid),
        page_after_uid,
        typeof(page_through_uid),
        page_through_uid,
        typeof(page_high_water_exclusive),
        page_high_water_exclusive,
        typeof(page_uid_validity),
        page_uid_validity,
        typeof(page_requested_span),
        page_requested_span,
        typeof(page_observed_count),
        page_observed_count
        """;

    private const string FutureActivationMetadataBytesSql = "coalesce(length(CAST(id AS BLOB)),0)+coalesce(length(CAST(original_activation_id AS BLOB)),0)+coalesce(length(CAST(owner_account_id AS BLOB)),0)+coalesce(length(CAST(source_account_id AS BLOB)),0)+coalesce(length(CAST(source_account_incarnation_id AS BLOB)),0)+coalesce(length(CAST(source_database_epoch AS BLOB)),0)+coalesce(length(CAST(observed_list_id AS BLOB)),0)+coalesce(length(CAST(rule_id AS BLOB)),0)+coalesce(length(CAST(rule_fingerprint AS BLOB)),0)+coalesce(length(CAST(provider_kind AS BLOB)),0)+coalesce(length(CAST(primary_address AS BLOB)),0)+coalesce(length(CAST(writer_generation AS BLOB)),0)+coalesce(length(CAST(imap_authority_sha256 AS BLOB)),0)+coalesce(length(CAST(source_folder_id AS BLOB)),0)+coalesce(length(CAST(source_folder_provider_path AS BLOB)),0)+(CASE WHEN source_uid_validity IS NULL THEN 0 ELSE 8 END)+(CASE WHEN activation_uidnext_floor IS NULL THEN 0 ELSE 8 END)+coalesce(length(CAST(destination_folder_id AS BLOB)),0)+coalesce(length(CAST(destination_folder_provider_path AS BLOB)),0)+(CASE WHEN destination_uid_validity IS NULL THEN 0 ELSE 8 END)+(CASE WHEN phase IS NULL THEN 0 ELSE 8 END)+(CASE WHEN original_phase IS NULL THEN 0 ELSE 8 END)+(CASE WHEN revision IS NULL THEN 0 ELSE 8 END)+(CASE WHEN original_revision IS NULL THEN 0 ELSE 8 END)+(CASE WHEN scanned_through_uid IS NULL THEN 0 ELSE 8 END)+(CASE WHEN high_water_exclusive IS NULL THEN 0 ELSE 8 END)+(CASE WHEN hold_reason IS NULL THEN 0 ELSE 8 END)+coalesce(length(CAST(created_at AS BLOB)),0)+coalesce(length(CAST(updated_at AS BLOB)),0)+coalesce(length(CAST(activation_input_sha256 AS BLOB)),0)+coalesce(length(CAST(base_file_generation AS BLOB)),0)+coalesce(length(CAST(base_file_sha256 AS BLOB)),0)+coalesce(length(CAST(preparation_message_id AS BLOB)),0)+coalesce(length(CAST(preparation_message_incarnation AS BLOB)),0)+coalesce(length(CAST(preparation_content_witness AS BLOB)),0)+coalesce(length(CAST(preparation_raw_pointer_witness AS BLOB)),0)+coalesce(length(CAST(preparation_raw_mime_sha256 AS BLOB)),0)+coalesce(length(CAST(published_file_generation AS BLOB)),0)+coalesce(length(CAST(published_file_sha256 AS BLOB)),0)+coalesce(length(CAST(page_id AS BLOB)),0)+coalesce(length(CAST(page_request_sha256 AS BLOB)),0)+coalesce(length(CAST(page_input_sha256 AS BLOB)),0)+coalesce(length(CAST(page_cohort_sha256 AS BLOB)),0)+(CASE WHEN page_expected_revision IS NULL THEN 0 ELSE 8 END)+(CASE WHEN page_committed_revision IS NULL THEN 0 ELSE 8 END)+(CASE WHEN page_after_uid IS NULL THEN 0 ELSE 8 END)+(CASE WHEN page_through_uid IS NULL THEN 0 ELSE 8 END)+(CASE WHEN page_high_water_exclusive IS NULL THEN 0 ELSE 8 END)+(CASE WHEN page_uid_validity IS NULL THEN 0 ELSE 8 END)+(CASE WHEN page_requested_span IS NULL THEN 0 ELSE 8 END)+(CASE WHEN page_observed_count IS NULL THEN 0 ELSE 8 END)";

    private const string FutureWorkProjection = """
        typeof(activation_id),
        length(CAST(activation_id AS BLOB)),
        CAST(activation_id AS BLOB),
        typeof(observed_uid),
        observed_uid,
        typeof(original_page_id),
        length(CAST(original_page_id AS BLOB)),
        CAST(original_page_id AS BLOB),
        typeof(original_page_revision),
        original_page_revision,
        typeof(revision),
        revision,
        typeof(original_revision),
        original_revision,
        typeof(state),
        state,
        typeof(original_state),
        original_state,
        typeof(source_message_id),
        length(CAST(source_message_id AS BLOB)),
        CAST(source_message_id AS BLOB),
        typeof(source_message_incarnation),
        length(CAST(source_message_incarnation AS BLOB)),
        CAST(source_message_incarnation AS BLOB),
        typeof(content_witness),
        length(CAST(content_witness AS BLOB)),
        CAST(content_witness AS BLOB),
        typeof(raw_pointer_witness),
        length(CAST(raw_pointer_witness AS BLOB)),
        CAST(raw_pointer_witness AS BLOB),
        typeof(raw_mime_sha256),
        length(CAST(raw_mime_sha256 AS BLOB)),
        CAST(raw_mime_sha256 AS BLOB),
        typeof(observed_list_id),
        length(CAST(observed_list_id AS BLOB)),
        CAST(observed_list_id AS BLOB),
        typeof(execution_id),
        length(CAST(execution_id AS BLOB)),
        CAST(execution_id AS BLOB),
        typeof(hold_reason),
        hold_reason,
        typeof(created_at),
        length(CAST(created_at AS BLOB)),
        CAST(created_at AS BLOB),
        typeof(updated_at),
        length(CAST(updated_at AS BLOB)),
        CAST(updated_at AS BLOB)
        """;

    private const string FutureWorkMetadataBytesSql = "coalesce(length(CAST(activation_id AS BLOB)),0)+(CASE WHEN observed_uid IS NULL THEN 0 ELSE 8 END)+coalesce(length(CAST(original_page_id AS BLOB)),0)+(CASE WHEN original_page_revision IS NULL THEN 0 ELSE 8 END)+(CASE WHEN revision IS NULL THEN 0 ELSE 8 END)+(CASE WHEN original_revision IS NULL THEN 0 ELSE 8 END)+(CASE WHEN state IS NULL THEN 0 ELSE 8 END)+(CASE WHEN original_state IS NULL THEN 0 ELSE 8 END)+coalesce(length(CAST(source_message_id AS BLOB)),0)+coalesce(length(CAST(source_message_incarnation AS BLOB)),0)+coalesce(length(CAST(content_witness AS BLOB)),0)+coalesce(length(CAST(raw_pointer_witness AS BLOB)),0)+coalesce(length(CAST(raw_mime_sha256 AS BLOB)),0)+coalesce(length(CAST(observed_list_id AS BLOB)),0)+coalesce(length(CAST(execution_id AS BLOB)),0)+(CASE WHEN hold_reason IS NULL THEN 0 ELSE 8 END)+coalesce(length(CAST(created_at AS BLOB)),0)+coalesce(length(CAST(updated_at AS BLOB)),0)";

    private Task<T> RunFutureRoutingTransactionAsync<T>(bool write,
        Func<SqliteConnection,SqliteTransaction,string,CancellationToken,Task<T>> body,string requestId,CancellationToken token,Action<T>? retainCommitted=null,Action? retainUncertain=null) =>
        RunLocalProfileTransactionAsync(write,body,token,null,
            static (result,failures) => result is MailFutureRoutingMutationResult known &&
                known.Disposition is MailFutureRoutingMutationDisposition.PreparedAcknowledged or
                    MailFutureRoutingMutationDisposition.PageAcknowledged or MailFutureRoutingMutationDisposition.TerminalWorkAcknowledged or
                    MailFutureRoutingMutationDisposition.ActivationAcknowledged or MailFutureRoutingMutationDisposition.RevocationAcknowledged or
                    MailFutureRoutingMutationDisposition.HoldAcknowledged
                    ? new MailFutureRoutingAcknowledgedCleanupException(known,failures) : null,
            first => { retainUncertain?.Invoke();return new MailFutureRoutingCommitUncertainException(requestId,first); },
            "The original future-routing profile identity is unavailable.",retainCommitted:retainCommitted);

    private static async Task<ProfileLogicalSqlTextEncoding> ReadFutureRoutingEncodingAsync(
        SqliteConnection connection,SqliteTransaction transaction,CancellationToken token) =>
        (await ScalarAsync<string>(connection,"PRAGMA encoding;",token,transaction).ConfigureAwait(false)) switch
        {
            "UTF-8" => ProfileLogicalSqlTextEncoding.Utf8,
            "UTF-16le" => ProfileLogicalSqlTextEncoding.Utf16LittleEndian,
            "UTF-16be" => ProfileLogicalSqlTextEncoding.Utf16BigEndian,
            _ => throw new InvalidDataException("The future-ledger source encoding is unsupported.")
        };

    private static string? FutureRoutingStoredText(SqliteDataReader reader,int at,int maximumCharacters,
        bool optional,ProfileLogicalSqlTextEncoding encoding,FutureRoutingOutputAdmission budget,bool allowEmpty=false)
    {
        var type=reader.GetString(at);
        if(type=="null" && optional && reader.IsDBNull(at+1) && reader.IsDBNull(at+2)) return null;
        if(type!="text" || reader.IsDBNull(at+1) || reader.IsDBNull(at+2)) throw InvalidFutureRoutingRow();
        var length=reader.GetInt64(at+1);
        if(length<(allowEmpty ? 0:1) || length>4L*maximumCharacters) throw InvalidFutureRoutingRow();
        // Native encoded size bounds the direct array and a conservative UTF16
        // count BEFORE either factory; strict decoder checks exact char count.
        budget.Charge(checked(2*length),length);
        var scope=ProfilePhysicalResourceScope<SourceSqlCatalogBuffer>.Create(
            () => new SourceSqlCatalogBuffer(),GetActualProfileSqlPhysicalLoan(typeof(SourceSqlCatalogBuffer)));
        Exception? first=null;
        try
        {
            var bytes=scope.Value.Bytes=reader.GetFieldValue<byte[]>(at+2);
            if(bytes.Length!=length) throw InvalidFutureRoutingRow();
            return DecodeLocalProfileStoredText(bytes,encoding,maximumCharacters);
        }
        catch(Exception error) { first=error; scope.RecordBodyFailure(error); throw; }
        finally { try { scope.Dispose(); } catch(Exception) when(first is not null)
            { /* Exact preowned physical scope retains zeroing B; preserve body A. */ } }
    }
    private static long? FutureRoutingStoredInteger(SqliteDataReader reader,int at,long minimum,long maximum,bool optional)
    {
        var type=reader.GetString(at);
        if(type=="null" && optional && reader.IsDBNull(at+1)) return null;
        if(type!="integer" || reader.IsDBNull(at+1)) throw InvalidFutureRoutingRow();
        var value=reader.GetInt64(at+1);return value>=minimum && value<=maximum ? value : throw InvalidFutureRoutingRow();
    }
    private static DateTimeOffset FutureRoutingStoredInstant(SqliteDataReader reader,int at,
        ProfileLogicalSqlTextEncoding encoding,FutureRoutingOutputAdmission budget) =>
        MailSubscriptionCatalogueStorageFormat.TryParseStoredInstant(
            FutureRoutingStoredText(reader,at,33,false,encoding,budget)!,out var instant) ? instant : throw InvalidFutureRoutingRow();
    private static InvalidDataException InvalidFutureRoutingRow() => new("A future-ledger stored projection is invalid; preserve the original database.");

    private static MailFutureRoutingActivation ProjectFutureActivation(SqliteDataReader reader,
        ProfileLogicalSqlTextEncoding encoding,FutureRoutingOutputAdmission budget)
    {
        if(reader.FieldCount!=135) throw InvalidFutureRoutingRow();
        budget.Charge(8192,8192);
        var result=new MailFutureRoutingActivation(
            new MailFutureListRoutingScope(FutureRoutingStoredText(reader,9,4096,false,encoding,budget)!,
                FutureRoutingStoredText(reader,12,32,false,encoding,budget)!,
                FutureRoutingStoredText(reader,18,253,false,encoding,budget)!,
                FutureRoutingStoredText(reader,39,4096,false,encoding,budget)!,
                FutureRoutingStoredText(reader,42,4096,false,encoding,budget)!,
                FutureRoutingStoredText(reader,49,4096,false,encoding,budget)!,
                FutureRoutingStoredText(reader,52,4096,false,encoding,budget)!),
            FutureRoutingStoredText(reader,0,32,false,encoding,budget)!,
            FutureRoutingStoredText(reader,3,32,false,encoding,budget)!,
            FutureRoutingStoredText(reader,6,4096,false,encoding,budget)!,
            FutureRoutingStoredText(reader,15,32,false,encoding,budget)!,
            FutureRoutingStoredText(reader,21,8192,false,encoding,budget)!,
            FutureRoutingStoredText(reader,24,64,false,encoding,budget)!,
            FutureRoutingStoredText(reader,27,64,false,encoding,budget)!,
            FutureRoutingStoredText(reader,30,4096,false,encoding,budget)!,
            FutureRoutingStoredText(reader,33,32,false,encoding,budget)!,
            FutureRoutingStoredText(reader,36,64,false,encoding,budget)!,
            checked((uint)FutureRoutingStoredInteger(reader,45,1,4294967295,false)!.Value),
            checked((uint)FutureRoutingStoredInteger(reader,47,1,4294967295,false)!.Value),
            checked((uint)FutureRoutingStoredInteger(reader,55,1,4294967295,false)!.Value),
            checked((MailFutureRoutingPhase)FutureRoutingStoredInteger(reader,57,0,4,false)!.Value),
            checked((MailFutureRoutingPhase)FutureRoutingStoredInteger(reader,59,0,4,false)!.Value),
            FutureRoutingStoredInteger(reader,61,1,9223372036854775806,false)!.Value,
            FutureRoutingStoredInteger(reader,63,1,9223372036854775806,false)!.Value,
            checked((uint)FutureRoutingStoredInteger(reader,65,0,4294967294,false)!.Value),
            checked((uint)FutureRoutingStoredInteger(reader,67,1,4294967295,false)!.Value),
            checked((MailFutureRoutingHold)FutureRoutingStoredInteger(reader,69,0,10,false)!.Value),
            FutureRoutingStoredInstant(reader,71,encoding,budget),
            FutureRoutingStoredInstant(reader,74,encoding,budget),
            FutureRoutingStoredText(reader,77,64,false,encoding,budget)!,
            FutureRoutingStoredText(reader,80,32,false,encoding,budget)!,
            FutureRoutingStoredText(reader,83,64,false,encoding,budget)!,
            FutureRoutingStoredText(reader,86,1000,false,encoding,budget)!,
            FutureRoutingStoredText(reader,89,32,false,encoding,budget)!,
            FutureRoutingStoredText(reader,92,64,false,encoding,budget)!,
            FutureRoutingStoredText(reader,95,64,false,encoding,budget)!,
            FutureRoutingStoredText(reader,98,64,false,encoding,budget)!,
            FutureRoutingStoredText(reader,101,32,true,encoding,budget),
            FutureRoutingStoredText(reader,104,64,true,encoding,budget),
            FutureRoutingStoredText(reader,107,32,true,encoding,budget),
            FutureRoutingStoredText(reader,110,64,true,encoding,budget),
            FutureRoutingStoredText(reader,113,64,true,encoding,budget),
            FutureRoutingStoredText(reader,116,64,true,encoding,budget),
            checked((long?)FutureRoutingStoredInteger(reader,119,1,9223372036854775806,true)),
            checked((long?)FutureRoutingStoredInteger(reader,121,1,9223372036854775806,true)),
            checked((uint?)FutureRoutingStoredInteger(reader,123,0,4294967294,true)),
            checked((uint?)FutureRoutingStoredInteger(reader,125,0,4294967294,true)),
            checked((uint?)FutureRoutingStoredInteger(reader,127,1,4294967295,true)),
            checked((uint?)FutureRoutingStoredInteger(reader,129,1,4294967295,true)),
            checked((int?)FutureRoutingStoredInteger(reader,131,1,256,true)),
            checked((int?)FutureRoutingStoredInteger(reader,133,0,256,true)));
        MailFutureRoutingLedgerStorageFormat.Validate(result); return result;
    }

    private static MailFutureRoutingWork ProjectFutureWork(SqliteDataReader reader,
        ProfileLogicalSqlTextEncoding encoding,FutureRoutingOutputAdmission budget)
    {
        if(reader.FieldCount!=47) throw InvalidFutureRoutingRow();
        budget.Charge(8192,8192);
        var result=new MailFutureRoutingWork(
            FutureRoutingStoredText(reader,0,32,false,encoding,budget)!,
            checked((uint)FutureRoutingStoredInteger(reader,3,1,4294967295,false)!.Value),
            FutureRoutingStoredText(reader,5,32,false,encoding,budget)!,
            FutureRoutingStoredInteger(reader,8,1,9223372036854775806,false)!.Value,
            FutureRoutingStoredInteger(reader,10,1,9223372036854775806,false)!.Value,
            FutureRoutingStoredInteger(reader,12,1,9223372036854775806,false)!.Value,
            checked((MailFutureRoutingWorkState)FutureRoutingStoredInteger(reader,14,0,7,false)!.Value),
            checked((MailFutureRoutingWorkState)FutureRoutingStoredInteger(reader,16,0,7,false)!.Value),
            FutureRoutingStoredText(reader,18,1000,true,encoding,budget),
            FutureRoutingStoredText(reader,21,32,true,encoding,budget),
            FutureRoutingStoredText(reader,24,64,true,encoding,budget),
            FutureRoutingStoredText(reader,27,64,true,encoding,budget),
            FutureRoutingStoredText(reader,30,64,true,encoding,budget),
            FutureRoutingStoredText(reader,33,253,true,encoding,budget),
            FutureRoutingStoredText(reader,36,32,true,encoding,budget),
            checked((MailFutureRoutingHold)FutureRoutingStoredInteger(reader,39,0,10,false)!.Value),
            FutureRoutingStoredInstant(reader,41,encoding,budget),
            FutureRoutingStoredInstant(reader,44,encoding,budget));
        MailFutureRoutingLedgerStorageFormat.Validate(result); return result;
    }

    private static async Task<MailFutureRoutingCapacity> ReadFutureRoutingCapacityAsync(
        SqliteConnection connection,SqliteTransaction transaction,CancellationToken token)
    {
        var activations=await ScalarAsync<long>(connection,"SELECT count(*) FROM rule_future_activations;",token,transaction).ConfigureAwait(false);
        var work=await ScalarAsync<long>(connection,"SELECT count(*) FROM rule_future_arrivals;",token,transaction).ConfigureAwait(false);
        var bytes=await ScalarAsync<long>(connection,"SELECT (SELECT coalesce(sum("+FutureActivationMetadataBytesSql+
            "),0) FROM rule_future_activations)+(SELECT coalesce(sum("+FutureWorkMetadataBytesSql+"),0) FROM rule_future_arrivals);",
            token,transaction).ConfigureAwait(false);
        if(activations<0 || activations>MailFutureRoutingLedgerLimits.MaximumActivations || work<0 ||
            work>MailFutureRoutingLedgerLimits.MaximumPositiveWorkRows || bytes<0 || bytes>MailFutureRoutingLedgerLimits.MaximumEncodedMetadataBytes)
            throw InvalidFutureRoutingRow();
        return new(activations,work,bytes,MailFutureRoutingLedgerLimits.MaximumActivations,
            MailFutureRoutingLedgerLimits.MaximumPositiveWorkRows,MailFutureRoutingLedgerLimits.MaximumEncodedMetadataBytes);
    }
    private static async Task<List<MailFutureRoutingActivation>> ReadFutureActivationRowsAsync(
        SqliteConnection connection,SqliteTransaction transaction,string where,int maximumRows,
        FutureRoutingOutputAdmission budget,CancellationToken token,params (string Name,object? Value)[] values)
    {
        if(maximumRows is <1 or >256) throw new ArgumentOutOfRangeException(nameof(maximumRows));
        budget.Charge(checked(4096L+maximumRows*64L),4096);
        var encoding=await ReadFutureRoutingEncodingAsync(connection,transaction,token).ConfigureAwait(false);
        return await ReadLocalProfileRowsAsync(connection,transaction,"SELECT "+FutureActivationProjection+
            " FROM rule_future_activations "+where,reader => ProjectFutureActivation(reader,encoding,budget),maximumRows,token,values,
            capacityMessage:"The future activation page exceeded its admitted size.").ConfigureAwait(false);
    }
    private static async Task<List<MailFutureRoutingWork>> ReadFutureWorkRowsAsync(
        SqliteConnection connection,SqliteTransaction transaction,string where,int maximumRows,
        FutureRoutingOutputAdmission budget,CancellationToken token,params (string Name,object? Value)[] values)
    {
        if(maximumRows is <1 or >256) throw new ArgumentOutOfRangeException(nameof(maximumRows));
        budget.Charge(checked(4096L+maximumRows*64L),4096);
        var encoding=await ReadFutureRoutingEncodingAsync(connection,transaction,token).ConfigureAwait(false);
        return await ReadLocalProfileRowsAsync(connection,transaction,"SELECT "+FutureWorkProjection+
            " FROM rule_future_arrivals "+where,reader => ProjectFutureWork(reader,encoding,budget),maximumRows,token,values,
            capacityMessage:"The future UID work page exceeded its admitted size.").ConfigureAwait(false);
    }
    private static async Task<MailFutureRoutingActivation?> ReadFutureActivationAsync(SqliteConnection connection,
        SqliteTransaction transaction,string id,FutureRoutingOutputAdmission budget,CancellationToken token)
    {
        var rows=await ReadFutureActivationRowsAsync(connection,transaction,"WHERE id=$id COLLATE BINARY LIMIT 2;",2,budget,token,("$id",id)).ConfigureAwait(false);
        return rows.Count switch {0=>null,1=>rows[0],_=>throw InvalidFutureRoutingRow()};
    }

    public Task<MailFutureRoutingObservation<MailFutureRoutingActivation>> ReadFutureRoutingActivationsAsync(
        MailFutureRoutingLedgerQuery query,PageRequest page,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(query);ArgumentNullException.ThrowIfNull(page);
        var budget=new FutureRoutingOutputAdmission();budget.Charge(16384,16384);
        if(query.OwnerAccountId is not null && !MailFutureRoutingLedgerStorageFormat.IsSupportedReference(query.OwnerAccountId) ||
            query.ActivationId is not null && !MailFutureRoutingLedgerStorageFormat.Identity(query.ActivationId) ||
            page.Offset<0 || page.Limit is <1 or >256) throw new ArgumentException("Choose one supported future-ledger page.");
        var account=query.OwnerAccountId;var id=query.ActivationId;var offset=page.Offset;var limit=page.Limit;
        return Task.Run(() => RunFutureRoutingTransactionAsync(false,async (connection,transaction,epoch,cancellation) =>
        {
            var capacity=await ReadFutureRoutingCapacityAsync(connection,transaction,cancellation).ConfigureAwait(false);
            var total=await ScalarAsync<long>(connection,"SELECT count(*) FROM rule_future_activations WHERE ($account IS NULL OR owner_account_id=$account COLLATE BINARY) AND ($id IS NULL OR id=$id COLLATE BINARY);",
                cancellation,transaction,("$account",account),("$id",id)).ConfigureAwait(false);
            var rows=await ReadFutureActivationRowsAsync(connection,transaction,
                "WHERE ($account IS NULL OR owner_account_id=$account COLLATE BINARY) AND ($id IS NULL OR id=$id COLLATE BINARY) ORDER BY id COLLATE BINARY LIMIT $limit OFFSET $offset;",
                limit,budget,cancellation,("$account",account),("$id",id),("$limit",limit),("$offset",offset)).ConfigureAwait(false);
            budget.Charge(checked(4096L+rows.Count*16L),4096);
            return new MailFutureRoutingObservation<MailFutureRoutingActivation>(epoch,
                new PageResult<MailFutureRoutingActivation>(Array.AsReadOnly(rows.ToArray()),offset,limit,total,
                    (long)offset+rows.Count<total),capacity);
        },"read",token),token);
    }
    public Task<MailFutureRoutingObservation<MailFutureRoutingWork>> ReadFutureRoutingWorkAsync(
        MailFutureRoutingWorkQuery query,PageRequest page,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(query);ArgumentNullException.ThrowIfNull(page);
        var budget=new FutureRoutingOutputAdmission();budget.Charge(16384,16384);
        if(!MailFutureRoutingLedgerStorageFormat.Identity(query.ActivationId) || page.Offset<0 || page.Limit is <1 or >256)
            throw new ArgumentException("Choose one exact activation UID-work page.");
        var id=query.ActivationId;var offset=page.Offset;var limit=page.Limit;
        return Task.Run(() => RunFutureRoutingTransactionAsync(false,async (connection,transaction,epoch,cancellation) =>
        {
            var capacity=await ReadFutureRoutingCapacityAsync(connection,transaction,cancellation).ConfigureAwait(false);
            var total=await ScalarAsync<long>(connection,"SELECT count(*) FROM rule_future_arrivals WHERE activation_id=$id COLLATE BINARY;",
                cancellation,transaction,("$id",id)).ConfigureAwait(false);
            var rows=await ReadFutureWorkRowsAsync(connection,transaction,
                "WHERE activation_id=$id COLLATE BINARY ORDER BY observed_uid LIMIT $limit OFFSET $offset;",
                limit,budget,cancellation,("$id",id),("$limit",limit),("$offset",offset)).ConfigureAwait(false);
            budget.Charge(checked(4096L+rows.Count*16L),4096);
            return new MailFutureRoutingObservation<MailFutureRoutingWork>(epoch,
                new PageResult<MailFutureRoutingWork>(Array.AsReadOnly(rows.ToArray()),offset,limit,total,
                    (long)offset+rows.Count<total),capacity);
        },"read",token),token);
    }
    private static long FutureRoutingEncodedTextBytes(string value,ProfileLogicalSqlTextEncoding encoding) =>
        encoding==ProfileLogicalSqlTextEncoding.Utf8 ? System.Text.Encoding.UTF8.GetByteCount(value) : checked(2L*value.Length);
    private static long FutureActivationEncodedBytes(MailFutureRoutingActivation value,ProfileLogicalSqlTextEncoding encoding)
    {
        long bytes=0;
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.Id,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.OriginalActivationId,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.OwnerAccountId,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.SourceAccountId,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.SourceAccountIncarnationId,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.SourceDatabaseEpoch,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.ObservedListId,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.RuleId,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.RuleFingerprint,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.ProviderKind,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.PrimaryAddress,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.WriterGeneration,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.ImapAuthoritySha256,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.SourceFolderId,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.SourceFolderProviderPath,encoding));
        bytes=checked(bytes+8);
        bytes=checked(bytes+8);
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.DestinationFolderId,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.DestinationFolderProviderPath,encoding));
        bytes=checked(bytes+8);
        bytes=checked(bytes+8);
        bytes=checked(bytes+8);
        bytes=checked(bytes+8);
        bytes=checked(bytes+8);
        bytes=checked(bytes+8);
        bytes=checked(bytes+8);
        bytes=checked(bytes+8);
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(FormatInstant(value.CreatedAt),encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(FormatInstant(value.UpdatedAt),encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.ActivationInputSha256,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.BaseFileGeneration,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.BaseFileSha256,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.PreparationMessageId,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.PreparationMessageIncarnation,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.PreparationContentWitness,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.PreparationRawPointerWitness,encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.PreparationRawMimeSha256,encoding));
        if(value.PublishedFileGeneration is { } textPublishedFileGeneration) bytes=checked(bytes+FutureRoutingEncodedTextBytes(textPublishedFileGeneration,encoding));
        if(value.PublishedFileSha256 is { } textPublishedFileSha256) bytes=checked(bytes+FutureRoutingEncodedTextBytes(textPublishedFileSha256,encoding));
        if(value.PageId is { } textPageId) bytes=checked(bytes+FutureRoutingEncodedTextBytes(textPageId,encoding));
        if(value.PageRequestSha256 is { } textPageRequestSha256) bytes=checked(bytes+FutureRoutingEncodedTextBytes(textPageRequestSha256,encoding));
        if(value.PageInputSha256 is { } textPageInputSha256) bytes=checked(bytes+FutureRoutingEncodedTextBytes(textPageInputSha256,encoding));
        if(value.PageCohortSha256 is { } textPageCohortSha256) bytes=checked(bytes+FutureRoutingEncodedTextBytes(textPageCohortSha256,encoding));
        if(value.PageExpectedRevision is not null) bytes=checked(bytes+8);
        if(value.PageCommittedRevision is not null) bytes=checked(bytes+8);
        if(value.PageAfterUid is not null) bytes=checked(bytes+8);
        if(value.PageThroughUid is not null) bytes=checked(bytes+8);
        if(value.PageHighWaterExclusive is not null) bytes=checked(bytes+8);
        if(value.PageUidValidity is not null) bytes=checked(bytes+8);
        if(value.PageRequestedSpan is not null) bytes=checked(bytes+8);
        if(value.PageObservedCount is not null) bytes=checked(bytes+8);
        return bytes;
    }
    private static async Task InsertFutureActivationAsync(SqliteConnection connection,SqliteTransaction transaction,
        MailFutureRoutingActivation value,CancellationToken token)
    {
        MailFutureRoutingLedgerStorageFormat.Validate(value);
        await WriteLocalProfileRowAsync(connection,transaction,"""
            INSERT INTO rule_future_activations(id,original_activation_id,owner_account_id,source_account_id,source_account_incarnation_id,source_database_epoch,observed_list_id,rule_id,rule_fingerprint,provider_kind,primary_address,writer_generation,imap_authority_sha256,source_folder_id,source_folder_provider_path,source_uid_validity,activation_uidnext_floor,destination_folder_id,destination_folder_provider_path,destination_uid_validity,phase,original_phase,revision,original_revision,scanned_through_uid,high_water_exclusive,hold_reason,created_at,updated_at,activation_input_sha256,base_file_generation,base_file_sha256,preparation_message_id,preparation_message_incarnation,preparation_content_witness,preparation_raw_pointer_witness,preparation_raw_mime_sha256,published_file_generation,published_file_sha256,page_id,page_request_sha256,page_input_sha256,page_cohort_sha256,page_expected_revision,page_committed_revision,page_after_uid,page_through_uid,page_high_water_exclusive,page_uid_validity,page_requested_span,page_observed_count)
            VALUES($id,$original_activation_id,$owner_account_id,$source_account_id,$source_account_incarnation_id,$source_database_epoch,$observed_list_id,$rule_id,$rule_fingerprint,$provider_kind,$primary_address,$writer_generation,$imap_authority_sha256,$source_folder_id,$source_folder_provider_path,$source_uid_validity,$activation_uidnext_floor,$destination_folder_id,$destination_folder_provider_path,$destination_uid_validity,$phase,$original_phase,$revision,$original_revision,$scanned_through_uid,$high_water_exclusive,$hold_reason,$created_at,$updated_at,$activation_input_sha256,$base_file_generation,$base_file_sha256,$preparation_message_id,$preparation_message_incarnation,$preparation_content_witness,$preparation_raw_pointer_witness,$preparation_raw_mime_sha256,$published_file_generation,$published_file_sha256,$page_id,$page_request_sha256,$page_input_sha256,$page_cohort_sha256,$page_expected_revision,$page_committed_revision,$page_after_uid,$page_through_uid,$page_high_water_exclusive,$page_uid_validity,$page_requested_span,$page_observed_count);
            ""","The original future ledger did not retain its exact activation row.",token,
            ("$id",value.Id),
            ("$original_activation_id",value.OriginalActivationId),
            ("$owner_account_id",value.OwnerAccountId),
            ("$source_account_id",value.SourceAccountId),
            ("$source_account_incarnation_id",value.SourceAccountIncarnationId),
            ("$source_database_epoch",value.SourceDatabaseEpoch),
            ("$observed_list_id",value.ObservedListId),
            ("$rule_id",value.RuleId),
            ("$rule_fingerprint",value.RuleFingerprint),
            ("$provider_kind",value.ProviderKind),
            ("$primary_address",value.PrimaryAddress),
            ("$writer_generation",value.WriterGeneration),
            ("$imap_authority_sha256",value.ImapAuthoritySha256),
            ("$source_folder_id",value.SourceFolderId),
            ("$source_folder_provider_path",value.SourceFolderProviderPath),
            ("$source_uid_validity",(long)value.SourceUidValidity),
            ("$activation_uidnext_floor",(long)value.ActivationUidnextFloor),
            ("$destination_folder_id",value.DestinationFolderId),
            ("$destination_folder_provider_path",value.DestinationFolderProviderPath),
            ("$destination_uid_validity",(long)value.DestinationUidValidity),
            ("$phase",(int)value.Phase),
            ("$original_phase",(int)value.OriginalPhase),
            ("$revision",value.Revision),
            ("$original_revision",value.OriginalRevision),
            ("$scanned_through_uid",(long)value.ScannedThroughUid),
            ("$high_water_exclusive",(long)value.HighWaterExclusive),
            ("$hold_reason",(int)value.HoldReason),
            ("$created_at",FormatInstant(value.CreatedAt)),
            ("$updated_at",FormatInstant(value.UpdatedAt)),
            ("$activation_input_sha256",value.ActivationInputSha256),
            ("$base_file_generation",value.BaseFileGeneration),
            ("$base_file_sha256",value.BaseFileSha256),
            ("$preparation_message_id",value.PreparationMessageId),
            ("$preparation_message_incarnation",value.PreparationMessageIncarnation),
            ("$preparation_content_witness",value.PreparationContentWitness),
            ("$preparation_raw_pointer_witness",value.PreparationRawPointerWitness),
            ("$preparation_raw_mime_sha256",value.PreparationRawMimeSha256),
            ("$published_file_generation",value.PublishedFileGeneration),
            ("$published_file_sha256",value.PublishedFileSha256),
            ("$page_id",value.PageId),
            ("$page_request_sha256",value.PageRequestSha256),
            ("$page_input_sha256",value.PageInputSha256),
            ("$page_cohort_sha256",value.PageCohortSha256),
            ("$page_expected_revision",value.PageExpectedRevision),
            ("$page_committed_revision",value.PageCommittedRevision),
            ("$page_after_uid",(long?)value.PageAfterUid),
            ("$page_through_uid",(long?)value.PageThroughUid),
            ("$page_high_water_exclusive",(long?)value.PageHighWaterExclusive),
            ("$page_uid_validity",(long?)value.PageUidValidity),
            ("$page_requested_span",value.PageRequestedSpan),
            ("$page_observed_count",value.PageObservedCount)).ConfigureAwait(false);
    }
    private static long FutureWorkEncodedBytes(MailFutureRoutingWork value,ProfileLogicalSqlTextEncoding encoding)
    {
        long bytes=0;
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.ActivationId,encoding));
        bytes=checked(bytes+8);
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(value.OriginalPageId,encoding));
        bytes=checked(bytes+8);
        bytes=checked(bytes+8);
        bytes=checked(bytes+8);
        bytes=checked(bytes+8);
        bytes=checked(bytes+8);
        if(value.SourceMessageId is { } textSourceMessageId) bytes=checked(bytes+FutureRoutingEncodedTextBytes(textSourceMessageId,encoding));
        if(value.SourceMessageIncarnation is { } textSourceMessageIncarnation) bytes=checked(bytes+FutureRoutingEncodedTextBytes(textSourceMessageIncarnation,encoding));
        if(value.ContentWitness is { } textContentWitness) bytes=checked(bytes+FutureRoutingEncodedTextBytes(textContentWitness,encoding));
        if(value.RawPointerWitness is { } textRawPointerWitness) bytes=checked(bytes+FutureRoutingEncodedTextBytes(textRawPointerWitness,encoding));
        if(value.RawMimeSha256 is { } textRawMimeSha256) bytes=checked(bytes+FutureRoutingEncodedTextBytes(textRawMimeSha256,encoding));
        if(value.ObservedListId is { } textObservedListId) bytes=checked(bytes+FutureRoutingEncodedTextBytes(textObservedListId,encoding));
        if(value.ExecutionId is { } textExecutionId) bytes=checked(bytes+FutureRoutingEncodedTextBytes(textExecutionId,encoding));
        bytes=checked(bytes+8);
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(FormatInstant(value.CreatedAt),encoding));
        bytes=checked(bytes+FutureRoutingEncodedTextBytes(FormatInstant(value.UpdatedAt),encoding));
        return bytes;
    }
    private static async Task InsertFutureWorkAsync(SqliteConnection connection,SqliteTransaction transaction,
        MailFutureRoutingWork value,CancellationToken token)
    {
        MailFutureRoutingLedgerStorageFormat.Validate(value);
        await WriteLocalProfileRowAsync(connection,transaction,"""
            INSERT INTO rule_future_arrivals(activation_id,observed_uid,original_page_id,original_page_revision,revision,original_revision,state,original_state,source_message_id,source_message_incarnation,content_witness,raw_pointer_witness,raw_mime_sha256,observed_list_id,execution_id,hold_reason,created_at,updated_at)
            VALUES($activation_id,$observed_uid,$original_page_id,$original_page_revision,$revision,$original_revision,$state,$original_state,$source_message_id,$source_message_incarnation,$content_witness,$raw_pointer_witness,$raw_mime_sha256,$observed_list_id,$execution_id,$hold_reason,$created_at,$updated_at);
            ""","The original future ledger did not retain its exact work row.",token,
            ("$activation_id",value.ActivationId),
            ("$observed_uid",(long)value.ObservedUid),
            ("$original_page_id",value.OriginalPageId),
            ("$original_page_revision",value.OriginalPageRevision),
            ("$revision",value.Revision),
            ("$original_revision",value.OriginalRevision),
            ("$state",(int)value.State),
            ("$original_state",(int)value.OriginalState),
            ("$source_message_id",value.SourceMessageId),
            ("$source_message_incarnation",value.SourceMessageIncarnation),
            ("$content_witness",value.ContentWitness),
            ("$raw_pointer_witness",value.RawPointerWitness),
            ("$raw_mime_sha256",value.RawMimeSha256),
            ("$observed_list_id",value.ObservedListId),
            ("$execution_id",value.ExecutionId),
            ("$hold_reason",(int)value.HoldReason),
            ("$created_at",FormatInstant(value.CreatedAt)),
            ("$updated_at",FormatInstant(value.UpdatedAt))).ConfigureAwait(false);
    }

    private static async Task<bool> MatchesFutureRoutingCurrentScopeAsync(SqliteConnection connection,SqliteTransaction transaction,
        MailFutureListRoutingScope scope,QueueCreationIdentity identity,CancellationToken token)
    {
        RequireQueueCreationIdentityShape(identity,scope.AccountId);
        if(identity.ProviderKind!=MailProviderKind.ImapSmtp || identity.AccountIncarnationId!=scope.AccountIncarnationId)
            return false;
        return await ScalarAsync<long>(connection,"""
            SELECT count(*) FROM accounts a
            JOIN folders source ON source.account_id=a.id COLLATE BINARY
            JOIN folders destination ON destination.account_id=a.id COLLATE BINARY
            WHERE a.id=$account COLLATE BINARY AND a.account_incarnation_id=$incarnation COLLATE BINARY
              AND typeof(a.is_enabled)='integer' AND a.is_enabled=1 AND a.provider_kind='ImapSmtp'
              AND a.primary_address=$address COLLATE BINARY
              AND source.id=$source COLLATE BINARY AND source.provider_path=$sourcePath COLLATE BINARY
              AND destination.id=$destination COLLATE BINARY AND destination.provider_path=$destinationPath COLLATE BINARY
              AND NOT EXISTS(SELECT 1 FROM account_removal_intents r WHERE r.account_id=a.id COLLATE BINARY)
              AND NOT EXISTS(SELECT 1 FROM restored_account_reservations r WHERE r.account_id=a.id COLLATE BINARY);
            """,token,transaction,("$account",scope.AccountId),("$incarnation",scope.AccountIncarnationId),
            ("$address",identity.PrimaryAddress),("$source",scope.SourceFolderId),("$sourcePath",scope.SourceFolderProviderPath),
            ("$destination",scope.DestinationFolderId),("$destinationPath",scope.DestinationFolderProviderPath)).ConfigureAwait(false)==1;
    }

    private async Task<MailFutureRoutingMutationResult> RunFutureRoutingDocumentOperationAsync(
        IRetainedMailRuleDocumentAdmission admission,string expectedGeneration,string expectedFingerprint,
        Func<IRetainedMailRuleDocumentOperation,Task<MailFutureRoutingMutationResult>> body)
    {
        IRetainedMailRuleDocumentOperation? document=null;Exception? first=null;MailFutureRoutingMutationResult? result=null;
        try
        {
            document=RetainRuleDocumentOperation(admission);
            result=document.Generation!=expectedGeneration || document.Fingerprint!=expectedFingerprint
                ? new(MailFutureRoutingMutationDisposition.DefinitionChanged,null,0,0,null)
                : await body(document).ConfigureAwait(false);
        }
        catch(Exception error) { first=error; }
        finally
        {
            if(document is not null) try { document.Dispose(); }
            catch(Exception cleanup)
            {
                if(first is null && result is {Disposition: MailFutureRoutingMutationDisposition.PreparedAcknowledged or
                        MailFutureRoutingMutationDisposition.PageAcknowledged or MailFutureRoutingMutationDisposition.TerminalWorkAcknowledged or
                    MailFutureRoutingMutationDisposition.ActivationAcknowledged or MailFutureRoutingMutationDisposition.RevocationAcknowledged or
                    MailFutureRoutingMutationDisposition.HoldAcknowledged})
                    first=new MailFutureRoutingAcknowledgedCleanupException(result,[cleanup]);
                else first=first is null ? cleanup : new AggregateException(first,cleanup);
            }
        }
        if(first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result ?? throw new InvalidOperationException("The original future ledger operation returned no result.");
    }

    // Opt-in admission for the SAME original resolver. Its existing defaults
    // and provider identity/upsert/FTS algorithm remain the sole engine.
    private sealed class FutureRoutingInputAdmission(string accountIncarnation,ProfileLogicalSqlTextEncoding encoding)
    {
        private readonly SelectedOriginalContentAdmission content=new(SelectedOriginalMessageReadLimits.Default);
        internal bool StartUid() => content.Charge(4096,4096);
        internal SelectedOriginalContentAdmission Content => content;
        internal bool AdmitIncoming(MailMessageSummary summary)
        {
            // A work link cannot exceed the actual1000-character stored
            // source-ID contract. Hold this positive UID before any resolver
            // or upsert factory; never write and discover this bound later.
            if(!MailFutureRoutingLedgerStorageFormat.IsSupportedReference(summary.Id,1000)) return false;
            // Cofund the ORIGINAL serializer/parameters and resolver's known
            // repeated destinations from this SAME cumulative8MiB/4MiUTF16
            // input policy, independently of the provider's mapping envelope.
            // JSON escaping has at most six output characters per input UTF16
            // code unit. This is a payload bound, never a BCL backing/heap claim.
            long encoded=0,characters=0;
            void Text(string? value)
            { if(value is null)return;encoded=checked(encoded+System.Text.Encoding.UTF8.GetByteCount(value));characters=checked(characters+value.Length); }
            Text(summary.Id);Text(summary.AccountId);Text(summary.FolderId);Text(summary.From);
            Text(summary.Subject);Text(summary.BodyPreview);Text(summary.ThreadId);Text(summary.ProviderMessageId);
            if(summary.To.Count>4096 || summary.Cc.Count>4096-summary.To.Count) return false;
            foreach(var value in summary.To)Text(value);foreach(var value in summary.Cc)Text(value);
            return content.Charge(checked(16*encoded+8192),checked(16*characters+4096));
        }

        private bool Text(SqliteDataReader reader,int at,int maximumCharacters,bool optional,out string? value)
        {
            value=null;var type=reader.GetString(at);
            if(type=="null" && optional && reader.IsDBNull(at+1) && reader.IsDBNull(at+2)) return true;
            if(type!="text" || reader.IsDBNull(at+1) || reader.IsDBNull(at+2)) return false;
            var length=reader.GetInt64(at+1);
            if(length<1 || length>4L*maximumCharacters || !content.Charge(checked(2*length),length)) return false;
            var scope=ProfilePhysicalResourceScope<SourceSqlCatalogBuffer>.Create(
                () => new SourceSqlCatalogBuffer(),GetActualProfileSqlPhysicalLoan(typeof(SourceSqlCatalogBuffer)));
            Exception? first=null;
            try
            {
                var bytes=scope.Value.Bytes=reader.GetFieldValue<byte[]>(at+2);
                if(bytes.Length!=length) return false;
                try { value=DecodeLocalProfileStoredText(bytes,encoding,maximumCharacters);return true; }
                catch(System.Text.DecoderFallbackException) { return false; }
                catch(ProfileSqlCapacityException) { return false; }
            }
            catch(Exception error) { first=error;scope.RecordBodyFailure(error);throw; }
            finally { try { scope.Dispose(); } catch(Exception) when(first is not null)
                { /* Actual scope retains zeroing B; preserve body A. */ } }
        }
        internal async Task<(bool Admitted,string? Value)> ReadIdentityAsync(SqliteCommand actual,CancellationToken token)
        {
            // One original command/WHERE/parameters; only its fixed projection
            // changes for this opted-in caller. No second lookup or SQL parser.
            var old=actual.CommandText;
            var next=old.Replace("SELECT message_id FROM", "SELECT typeof(message_id),length(CAST(message_id AS BLOB)),CAST(message_id AS BLOB) FROM",StringComparison.Ordinal);
            if(next==old) throw new InvalidOperationException("The original provider identity projection changed.");
            actual.CommandText=next;
            SqliteDataReader? reader=null;Exception? first=null;var result=(Admitted:true,Value:(string?)null);
            try
            {
                reader=await AcquireProfileSqlPhysicalResourceAsync(async () => await actual.ExecuteReaderAsync(token).ConfigureAwait(false));
                if(await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    var admitted=Text(reader,0,1000,false,out var value);
                    result=(admitted && IsExactMailSourceLifetimeId(value),value);
                    if(await reader.ReadAsync(token).ConfigureAwait(false)) throw InvalidFutureRoutingRow();
                }
            }
            catch(Exception error) { first=error;ProfileMutationDomain.RecordCurrentBodyFailure(error); }
            finally { if(reader is not null) try { await RetireProfileSqlResourceAsync(reader).ConfigureAwait(false); }
                catch(Exception cleanup) { first??=cleanup; } }
            if(first is not null) ExceptionDispatchInfo.Capture(first).Throw();return result;
        }
        internal async Task<(bool Admitted,ConfirmedProviderLocation? Value)> ReadLocationAsync(SqliteConnection connection,
            SqliteTransaction transaction,string account,string message,CancellationToken token)
        {
            var values=await ReadLocalProfileRowsAsync(connection,transaction,"""
                SELECT typeof(folder_provider_path),length(CAST(folder_provider_path AS BLOB)),CAST(folder_provider_path AS BLOB),
                    typeof(provider_message_id),length(CAST(provider_message_id AS BLOB)),CAST(provider_message_id AS BLOB),
                    typeof(uid_validity),uid_validity,
                    typeof(pending_operation_id),length(CAST(pending_operation_id AS BLOB)),CAST(pending_operation_id AS BLOB),
                    typeof(pending_destination_path),length(CAST(pending_destination_path AS BLOB)),CAST(pending_destination_path AS BLOB)
                FROM provider_message_locations WHERE account_id=$account AND message_id=$message LIMIT 2;
                """,reader =>
                {
                    if(!Text(reader,0,4096,false,out var folder) || !Text(reader,3,32,false,out var uid) ||
                        !Text(reader,8,4096,true,out var pending) || !Text(reader,11,4096,true,out var destination))
                        return (Admitted:false,Value:(ConfirmedProviderLocation?)null);
                    uint? epoch=null;var type=reader.GetString(6);
                    if(type=="integer" && !reader.IsDBNull(7) && reader.GetInt64(7) is >=1 and <=uint.MaxValue)
                        epoch=checked((uint)reader.GetInt64(7));
                    else if(type!="null" || !reader.IsDBNull(7)) return (Admitted:false,Value:(ConfirmedProviderLocation?)null);
                    if(!MailFutureRoutingLedgerStorageFormat.IsSupportedReference(folder) ||
                        !uint.TryParse(uid,System.Globalization.NumberStyles.None,CultureInfo.InvariantCulture,out var number) ||
                        number==0 || number.ToString(CultureInfo.InvariantCulture)!=uid)
                        return (Admitted:false,Value:(ConfirmedProviderLocation?)null);
                    return (Admitted:true,Value:(ConfirmedProviderLocation?)new ConfirmedProviderLocation(
                        new RemoteMessageLocation(folder!,uid!,epoch),pending,destination));
                },2,token,[("$account",account),("$message",message)]).ConfigureAwait(false);
            return values.Count switch {0=>(true,null),1=>values[0],_=>throw InvalidFutureRoutingRow()};
        }
        internal async Task<bool> AdmitSummaryAsync(SqliteConnection connection,SqliteTransaction transaction,
            string account,string message,CancellationToken token)
        {
            var stamps=await ReadLocalProfileRowsAsync(connection,transaction,"""
                SELECT typeof(m.account_id),length(CAST(m.account_id AS BLOB)),CAST(m.account_id AS BLOB),
                    typeof(v.incarnation),length(CAST(v.incarnation AS BLOB)),CAST(v.incarnation AS BLOB)
                FROM messages m LEFT JOIN message_row_incarnations v ON v.message_id=m.id
                WHERE m.id=$message COLLATE BINARY LIMIT 2;
                """,reader =>
                {
                    var ownerGood=Text(reader,0,4096,false,out var owner);
                    var incarnationGood=Text(reader,3,32,false,out var incarnation);
                    var good=ownerGood && incarnationGood;
                    return (Good:good && owner==account,Incarnation:incarnation);
                },2,token,[("$message",message)]).ConfigureAwait(false);
            if(stamps.Count==0) return true;
            if(stamps.Count!=1 || !stamps[0].Good || !IsCanonicalMailSourceAccountIncarnation(accountIncarnation) ||
                !IsValidMessageIncarnation(stamps[0].Incarnation)) return false;
            var source=new SelectedOriginalMessageSource(account,accountIncarnation,message,stamps[0].Incarnation!);
            // Conservative original full-content/children admission is explicit:
            // resolver hydrates only summary, but no later factory is unbounded.
            // ONE cumulative8MiB/4MiUTF16 policy for this complete page, no refund.
            if(await AdmitSelectedOriginalContentAsync(connection,transaction,source,content,token).ConfigureAwait(false)!=
                SelectedOriginalMessageBoundedReadStatus.Complete) return false;
            var queue=await ReadLocalProfileRowsAsync(connection,transaction,"""
                SELECT count(*),coalesce(min(CASE WHEN typeof(kind)='text' AND kind IN
                    ('Send','SaveDraft','Move','Delete','Restore','Flag','Unflag','MarkRead','MarkUnread','Archive','ApplyLabel','RemoveLabel')
                    THEN 1 ELSE 0 END),1)
                FROM operation_queue WHERE account_id=$account AND message_id=$message
                    AND status IN ('pending','paused','processing','review_required','conflict');
                """,reader => (Count:reader.GetInt64(0),Valid:reader.GetInt64(1)),1,token,
                [("$account",account),("$message",message)]).ConfigureAwait(false);
            return queue.Count==1 && queue[0].Valid==1 && queue[0].Count is >=0 and <=4096 &&
                content.Charge(checked(256*queue[0].Count),checked(64*queue[0].Count));
        }
    }

    private IRetainedMailFutureRoutingObservationIssuer RequireFutureRoutingIssuer() =>
        Volatile.Read(ref boundQueueCreationIdentityIssuer) as IRetainedMailFutureRoutingObservationIssuer ??
            throw new InvalidOperationException("This original Mail store has no future-observation issuer.");

    private static MailFutureRoutingMutationResult FutureRefusal(MailFutureRoutingMutationDisposition reason,
        MailFutureRoutingActivation? activation=null,MailFutureRoutingCapacity? capacity=null) => new(reason,activation,0,0,capacity);

    private static bool FutureIdentityMatches(MailFutureRoutingActivation value,QueueCreationIdentity identity) =>
        identity.AccountId==value.Scope.AccountId && identity.AccountIncarnationId==value.Scope.AccountIncarnationId &&
        identity.ProviderKind==MailProviderKind.ImapSmtp && identity.PrimaryAddress==value.PrimaryAddress &&
        identity.ImapWriterGeneration==value.WriterGeneration && identity.ImapAuthorityDigest==value.ImapAuthoritySha256;

    private static bool FutureDefinitionMatches(IRetainedMailRuleDocumentOperation document,MailFutureRoutingActivation value)
    {
        // The original admitted file operation is the only definition owner.
        // Imported scope, an operational hash or an interface-shaped DTO alone
        // cannot satisfy it. No new activation publisher is manufactured here.
        AdmittedMailRule? selected=null;
        foreach(var rule in document.Rules)
        {
            if(rule.Id!=value.RuleId) continue;
            if(selected is not null) return false;
            selected=rule;
        }
        return selected is {IsEnabled:true,MatchField:AdmittedMailRuleMatchField.ExactFutureListId,
            ActionKind:AdmittedMailRuleActionKind.MoveToFolder,Pattern:"",TargetId:null,TargetName:null,
            TargetProviderPath:null,TargetAccountId:null,MatchAccountId:null,MatchFolderIds:null,
            ThunderbirdImportRunFingerprint:null,ThunderbirdImportCreationToken:null,ThunderbirdImportCustody:false} &&
            selected.FutureListRoutingScope==value.Scope &&
            MailFutureRoutingLedgerStorageFormat.CreateOperationalFingerprint(selected.Id,selected.FutureListRoutingScope!,
                selected.StopProcessing)==value.RuleFingerprint;
    }

    private static void RequireFutureDocumentRequest(string generation,string fingerprint,string epoch)
    {
        if(!MailFutureRoutingLedgerStorageFormat.Identity(generation) || !MailFutureRoutingLedgerStorageFormat.Hash(fingerprint) ||
            !LocalArchiveGeneration.IsCanonical(epoch)) throw new ArgumentException("Choose exact original file and profile observations.");
    }

    // This proof uses the SAME original selected-content admission/materializers
    // in the SAME SQL snapshot. It does not parse MIME again or infer List-ID.
    // The selected evidence view admits only the original complete raw lineage.
    private async Task<(SelectedOriginalMessageSource Source,string Content,string Pointer,string Raw,string ListId,MailMessageSummary Summary)?>
        ReadFutureSourceProofAsync(SqliteConnection connection,SqliteTransaction transaction,MailFutureListRoutingScope scope,
            string messageId,string? expectedIncarnation,SelectedOriginalContentAdmission admission,
            FutureRoutingOutputAdmission output,CancellationToken token,string? observedFolderId=null)
    {
        var encoding=await ReadFutureRoutingEncodingAsync(connection,transaction,token).ConfigureAwait(false);
        output.Charge(16384,16384);
        var rows=await ReadLocalProfileRowsAsync(connection,transaction,"""
            SELECT typeof(v.incarnation),length(CAST(v.incarnation AS BLOB)),CAST(v.incarnation AS BLOB),
                typeof(e.observed_list_id),length(CAST(e.observed_list_id AS BLOB)),CAST(e.observed_list_id AS BLOB),
                typeof(coalesce(b.sha256,original.local_import_raw_sha256)),
                length(CAST(coalesce(b.sha256,original.local_import_raw_sha256) AS BLOB)),
                CAST(coalesce(b.sha256,original.local_import_raw_sha256) AS BLOB)
            FROM messages m JOIN message_row_incarnations v ON v.message_id=m.id
            JOIN selected_message_mime_list_evidence e ON e.message_id=m.id
            JOIN message_mime_list_evidence original ON original.message_id=m.id
            LEFT JOIN provider_content_publications p ON p.fetch_token=m.content_publication_token AND p.state='Committed'
            LEFT JOIN provider_content_publication_blobs b ON b.fetch_token=p.fetch_token AND b.ordinal=0
                AND b.kind='RawMime' AND b.storage_key IS m.raw_mime_storage_key
            WHERE m.id=$message COLLATE BINARY AND m.account_id=$account COLLATE BINARY
                AND m.folder_id=$folder COLLATE BINARY LIMIT 2;
            """,reader => (
                Incarnation:FutureRoutingStoredText(reader,0,32,false,encoding,output)!,
                ListId:FutureRoutingStoredText(reader,3,253,false,encoding,output)!,
                Raw:FutureRoutingStoredText(reader,6,64,false,encoding,output)!),2,token,
            [("$message",messageId),("$account",scope.AccountId),("$folder",observedFolderId??scope.SourceFolderId)]).ConfigureAwait(false);
        if(rows.Count>1) throw InvalidFutureRoutingRow();
        if(rows.Count==0) return null;
        var stamp=rows[0];
        if(!IsValidMessageIncarnation(stamp.Incarnation) || expectedIncarnation is not null && expectedIncarnation!=stamp.Incarnation ||
            !ObservedMailingListIdentity.IsSupported(stamp.ListId) || !MailFutureRoutingLedgerStorageFormat.Hash(stamp.Raw)) return null;
        if(!admission.Charge(4096,4096)) return null;
        var source=new SelectedOriginalMessageSource(scope.AccountId,scope.AccountIncarnationId,messageId,stamp.Incarnation);
        if(!await MatchesSelectedOriginalMessageSourceAsync(connection,transaction,source,token).ConfigureAwait(false) ||
            await AdmitSelectedOriginalContentAsync(connection,transaction,source,admission,token).ConfigureAwait(false)!=
                SelectedOriginalMessageBoundedReadStatus.Complete) return null;
        var summary=await ReadSummaryAsync(connection,messageId,token,transaction).ConfigureAwait(false);
        if(summary is null || summary.AccountId!=scope.AccountId || summary.FolderId!=(observedFolderId??scope.SourceFolderId) ||
            summary.LocalIncarnationToken!=stamp.Incarnation) return null;
        var message=await ReadMessageInTransactionAsync(connection,transaction,summary,token).ConfigureAwait(false);
        var rawKey=await ReadSelectedRawStorageKeyAsync(connection,transaction,scope.AccountId,messageId,token).ConfigureAwait(false);
        if(message is null || rawKey is null) return null;
        output.Charge(checked(8192L+40L*(message.Parts.Count+message.Attachments.Count)),
            checked(4096L+20L*(message.Parts.Count+message.Attachments.Count)));
        var contentWitness=SelectedOriginalMessageContentWitness.Create(message);
        if(contentWitness is null) return null;
        return (source,contentWitness,FingerprintSelectedRawPointer(rawKey),stamp.Raw,stamp.ListId,summary);
    }

    public Task<MailFutureRoutingMutationResult> PrepareFutureRoutingAsync(MailFutureRoutingPrepareRequest request,
        IRetainedMailRuleDocumentAdmission documentAdmission,IQueueCreationIdentityAdmission accountAdmission,CancellationToken token) =>
        PrepareFutureRoutingCoreAsync(request,null,documentAdmission,accountAdmission,token);
    public Task<MailFutureRoutingMutationResult> PrepareFutureRoutingPublicationAsync(MailFutureRoutingPrepareRequest request,
        IRetainedMailFutureRulePublication preparation,IRetainedMailRuleDocumentAdmission documentAdmission,
        IQueueCreationIdentityAdmission accountAdmission,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        return PrepareFutureRoutingCoreAsync(request,preparation,documentAdmission,accountAdmission,token);
    }
    private Task<MailFutureRoutingMutationResult> PrepareFutureRoutingCoreAsync(MailFutureRoutingPrepareRequest request,
        IRetainedMailFutureRulePublication? preparation,IRetainedMailRuleDocumentAdmission documentAdmission,
        IQueueCreationIdentityAdmission accountAdmission,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);ArgumentNullException.ThrowIfNull(accountAdmission);
        var output=new FutureRoutingOutputAdmission();output.Charge(1_000_000,500_000);
        RequireFutureDocumentRequest(request.ExpectedDocumentGeneration,request.ExpectedDocumentFingerprint,request.ExpectedDatabaseEpoch);
        if(!MailFutureRoutingLedgerStorageFormat.Identity(request.ActivationId) ||
            !MailFutureRoutingLedgerStorageFormat.IsSupportedReference(request.RuleId,8192) ||
            !MailFutureRoutingLedgerStorageFormat.IsSupportedScope(request.ProposedScope) ||
            !IsValidSelectedOriginalMessageSource(request.PreparationSource) ||
            request.PreparationSource.AccountId!=request.ProposedScope.AccountId ||
            request.PreparationSource.AccountIncarnationId!=request.ProposedScope.AccountIncarnationId ||
            !MailFutureRoutingLedgerStorageFormat.Hash(request.ExpectedContentWitness) ||
            !MailFutureRoutingLedgerStorageFormat.Hash(request.ExpectedRawPointerWitness) ||
            !MailFutureRoutingLedgerStorageFormat.Hash(request.ExpectedRawMimeSha256))
            throw new ArgumentException("Choose one current exact future-list preparation source.");
        var input=MailFutureRoutingLedgerStorageFormat.CreatePreparationFingerprint(request);
        var operational=MailFutureRoutingLedgerStorageFormat.CreateOperationalFingerprint(request.RuleId,request.ProposedScope,request.StopProcessing);
        var issuer=RequireFutureRoutingIssuer();
        return Task.Run(() => RunFutureRoutingDocumentOperationAsync(documentAdmission,request.ExpectedDocumentGeneration,
            request.ExpectedDocumentFingerprint,document =>
            {
                var publicationIssuer=preparation is null ? null : (ruleDocumentIssuer as IRetainedMailFutureRulePublicationIssuer ??
                    throw new InvalidOperationException("The original preparation-result owner is unavailable."));
                if(preparation is not null)
                {
                    var facts=publicationIssuer!.RequireOriginalFutureRulePublication(preparation,this,document);
                    if(facts.Observation!=MailFutureRuleFileObservation.PreparationBaseRead || facts.ActivationId!=request.ActivationId ||
                        facts.ExpectedRevision!=1 || facts.DatabaseEpoch!=request.ExpectedDatabaseEpoch ||
                        facts.BaseGeneration!=document.Generation || facts.BaseFingerprint!=document.Fingerprint ||
                        facts.CurrentGeneration!=document.Generation || facts.CurrentFingerprint!=document.Fingerprint)
                        throw new InvalidOperationException("The actual retained preparation BASE does not match this request.");
                }
                return issuer.ObserveFutureRoutingUnderAdmissionAsync(accountAdmission,
                request.ProposedScope,null,(observation,cancellation) =>
                {
                    // Consume the exact provider-request object BEFORE any
                    // equal-valued SQLite projection can replace its identity.
                    issuer.RequireOriginalFutureRoutingObservation(accountAdmission,observation,this,request.ProposedScope);
                    return RunFutureRoutingTransactionAsync(true,async (connection,transaction,epoch,currentToken) =>
                    {
                        if(epoch!=request.ExpectedDatabaseEpoch || !await MatchesFutureRoutingCurrentScopeAsync(connection,transaction,
                            request.ProposedScope,observation.Identity,currentToken).ConfigureAwait(false))
                            return FutureRefusal(MailFutureRoutingMutationDisposition.SourceChanged);
                        var capacity=await ReadFutureRoutingCapacityAsync(connection,transaction,currentToken).ConfigureAwait(false);
                        var old=await ReadFutureActivationAsync(connection,transaction,request.ActivationId,output,currentToken).ConfigureAwait(false);
                        if(old is not null) return old.ActivationInputSha256==MailFutureRoutingLedgerStorageFormat.CreateActivationInputFingerprint(
                            input,observation.Identity,old.SourceUidValidity,old.ActivationUidnextFloor,old.DestinationUidValidity) &&
                            old.BaseFileGeneration==document.Generation && old.BaseFileSha256==document.Fingerprint &&
                            old.Scope==request.ProposedScope && old.RuleId==request.RuleId && old.RuleFingerprint==operational &&
                            old.SourceDatabaseEpoch==request.ExpectedDatabaseEpoch &&
                            old.PreparationMessageId==request.PreparationSource.MessageId &&
                            old.PreparationMessageIncarnation==request.PreparationSource.MessageLocalIncarnationToken &&
                            old.PreparationContentWitness==request.ExpectedContentWitness && old.PreparationRawPointerWitness==request.ExpectedRawPointerWitness &&
                            old.PreparationRawMimeSha256==request.ExpectedRawMimeSha256 && FutureIdentityMatches(old,observation.Identity)
                            ? new(MailFutureRoutingMutationDisposition.PreparedAcknowledged,old,0,0,capacity)
                            : FutureRefusal(MailFutureRoutingMutationDisposition.Conflict,old,capacity);
                        var encoding=await ReadFutureRoutingEncodingAsync(connection,transaction,currentToken).ConfigureAwait(false);
                        var originalInput=new FutureRoutingInputAdmission(request.ProposedScope.AccountIncarnationId,encoding);
                        if(!originalInput.StartUid()) return FutureRefusal(MailFutureRoutingMutationDisposition.ProofUnavailable,null,capacity);
                        var proof=await ReadFutureSourceProofAsync(connection,transaction,request.ProposedScope,
                            request.PreparationSource.MessageId,request.PreparationSource.MessageLocalIncarnationToken,
                            originalInput.Content,output,currentToken).ConfigureAwait(false);
                        if(proof is null || proof.Value.Content!=request.ExpectedContentWitness ||
                            proof.Value.Pointer!=request.ExpectedRawPointerWitness || proof.Value.Raw!=request.ExpectedRawMimeSha256 ||
                            proof.Value.ListId!=request.ProposedScope.ObservedListId)
                            return FutureRefusal(MailFutureRoutingMutationDisposition.ProofUnavailable,null,capacity);
                        var frontier=observation.Provider;
                        var selectedLocation=await originalInput.ReadLocationAsync(connection,transaction,request.ProposedScope.AccountId,
                            request.PreparationSource.MessageId,currentToken).ConfigureAwait(false);
                        if(!selectedLocation.Admitted || selectedLocation.Value is not {PendingOperationId:null,PendingDestinationPath:null} selected ||
                            selected.Location.FolderProviderPath!=request.ProposedScope.SourceFolderProviderPath ||
                            selected.Location.UidValidity!=frontier.SourceUidValidity ||
                            !uint.TryParse(selected.Location.ProviderMessageId,NumberStyles.None,CultureInfo.InvariantCulture,out var originalUid) ||
                            originalUid==0 || originalUid>=frontier.SourceUidNext)
                            return FutureRefusal(MailFutureRoutingMutationDisposition.SourceChanged,null,capacity);
                        var now=DateTimeOffset.UtcNow;
                        var value=new MailFutureRoutingActivation(request.ProposedScope,request.ActivationId,request.ActivationId,
                            request.ProposedScope.AccountId,epoch,request.RuleId,operational,"ImapSmtp",observation.Identity.PrimaryAddress,
                            observation.Identity.ImapWriterGeneration!,observation.Identity.ImapAuthorityDigest!,frontier.SourceUidValidity,
                            frontier.SourceUidNext,frontier.DestinationUidValidity,MailFutureRoutingPhase.Prepared,MailFutureRoutingPhase.Prepared,
                            1,1,frontier.SourceUidNext-1,frontier.SourceUidNext,MailFutureRoutingHold.None,now,now,
                            MailFutureRoutingLedgerStorageFormat.CreateActivationInputFingerprint(input,observation.Identity,
                                frontier.SourceUidValidity,frontier.SourceUidNext,frontier.DestinationUidValidity),
                            document.Generation,document.Fingerprint,request.PreparationSource.MessageId,
                            request.PreparationSource.MessageLocalIncarnationToken,request.ExpectedContentWitness,request.ExpectedRawPointerWitness,
                            request.ExpectedRawMimeSha256,null,null,null,null,null,null,null,null,null,null,null,null,null,null);
                        MailFutureRoutingLedgerStorageFormat.Validate(value);
                        var bytes=FutureActivationEncodedBytes(value,encoding);
                        if(capacity.Activations>=MailFutureRoutingLedgerLimits.MaximumActivations ||
                            bytes>MailFutureRoutingLedgerLimits.MaximumEncodedMetadataBytes-capacity.EncodedMetadataBytes)
                            return FutureRefusal(MailFutureRoutingMutationDisposition.CapacityHeld,null,capacity) with {
                                RequiredCapacity=new(1,0,bytes,false)};
                        if(await ScalarAsync<long>(connection,"""
                            SELECT count(*) FROM rule_future_activations a
                            WHERE a.source_database_epoch=$epoch COLLATE BINARY AND a.source_account_id=$account COLLATE BINARY
                                AND a.source_account_incarnation_id=$incarnation COLLATE BINARY
                                AND ((a.phase IN(0,1,2) AND a.source_folder_provider_path=$path COLLATE BINARY
                                    AND a.source_uid_validity=$uidValidity AND a.observed_list_id=$list COLLATE NOCASE)
                                  OR ($publication=1 AND (a.rule_id=$rule COLLATE BINARY OR
                                        (a.source_folder_provider_path=$path COLLATE BINARY AND a.observed_list_id=$list COLLATE NOCASE))
                                    AND (a.phase IN(0,1,2) OR EXISTS(SELECT 1 FROM rule_future_arrivals w
                                        WHERE w.activation_id=a.id COLLATE BINARY AND w.state IN(3,5)))));
                            """,currentToken,transaction,("$account",value.Scope.AccountId),("$incarnation",value.Scope.AccountIncarnationId),
                                ("$list",value.Scope.ObservedListId),("$epoch",epoch),("$path",value.Scope.SourceFolderProviderPath),
                                ("$rule",value.RuleId),("$uidValidity",(long)value.SourceUidValidity),("$publication",preparation is null?0:1)).ConfigureAwait(false)!=0)
                            return FutureRefusal(MailFutureRoutingMutationDisposition.Conflict,null,capacity);
                        await InsertFutureActivationAsync(connection,transaction,value,currentToken).ConfigureAwait(false);
                        var retained=await ReadFutureActivationAsync(connection,transaction,value.Id,output,currentToken).ConfigureAwait(false);
                        if(retained!=value) throw InvalidFutureRoutingRow();
                        return new(MailFutureRoutingMutationDisposition.PreparedAcknowledged,retained,0,0,
                            await ReadFutureRoutingCapacityAsync(connection,transaction,currentToken).ConfigureAwait(false));
                    },request.ActivationId,cancellation,preparation is null ? null :
                        committed=>publicationIssuer!.RetainOriginalFutureRoutingCommit(preparation,this,committed),
                        preparation is null ? null : ()=>publicationIssuer!.RetainOriginalFutureRoutingUncertainty(preparation,this));
                },token);
            }),token);
    }

    public Task<MailFutureRoutingMutationResult> CommitFutureRoutingPageAsync(MailFutureRoutingPageRequest request,
        IRetainedMailRuleDocumentAdmission documentAdmission,IQueueCreationIdentityAdmission accountAdmission,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);ArgumentNullException.ThrowIfNull(accountAdmission);
        var output=new FutureRoutingOutputAdmission();output.Charge(1_000_000,500_000);
        RequireFutureDocumentRequest(request.ExpectedDocumentGeneration,request.ExpectedDocumentFingerprint,request.ExpectedDatabaseEpoch);
        if(!MailFutureRoutingLedgerStorageFormat.Identity(request.ActivationId) || !MailFutureRoutingLedgerStorageFormat.Identity(request.PageId) ||
            request.ExpectedRevision is <1 or >=long.MaxValue-1) throw new ArgumentException("Choose one exact original future-page request.");
        var requestHash=MailFutureRoutingLedgerStorageFormat.CreatePageRequestFingerprint(request);var issuer=RequireFutureRoutingIssuer();
        return Task.Run(() => RunFutureRoutingDocumentOperationAsync(documentAdmission,request.ExpectedDocumentGeneration,
            request.ExpectedDocumentFingerprint,async document =>
            {
                var probe=await RunFutureRoutingTransactionAsync(false,async (connection,transaction,epoch,cancellation) =>
                {
                    if(epoch!=request.ExpectedDatabaseEpoch) return null;
                    return await ReadFutureActivationAsync(connection,transaction,request.ActivationId,output,cancellation).ConfigureAwait(false);
                },request.PageId,token).ConfigureAwait(false);
                if(probe is null) return FutureRefusal(MailFutureRoutingMutationDisposition.SourceChanged);
                if(probe.Phase!=MailFutureRoutingPhase.Active || !FutureDefinitionMatches(document,probe))
                    return FutureRefusal(MailFutureRoutingMutationDisposition.DefinitionChanged,probe);
                if(probe.PageId==request.PageId)
                    return probe.PageRequestSha256==requestHash
                        ? new(MailFutureRoutingMutationDisposition.PageAcknowledged,probe,probe.PageObservedCount??0,0,null)
                        : FutureRefusal(MailFutureRoutingMutationDisposition.Conflict,probe);
                if(probe.Revision!=request.ExpectedRevision)
                    return FutureRefusal(MailFutureRoutingMutationDisposition.StaleAlreadyCovered,probe);
                var scope=probe.Scope;
                return await issuer.ObserveFutureRoutingUnderAdmissionAsync(accountAdmission,scope,
                    new(probe.SourceUidValidity,probe.HighWaterExclusive,probe.ScannedThroughUid),(observation,cancellation) =>
                    {
                        issuer.RequireOriginalFutureRoutingObservation(accountAdmission,observation,this,scope);
                        return RunFutureRoutingTransactionAsync(true,async (connection,transaction,epoch,currentToken) =>
                        {
                            var value=await ReadFutureActivationAsync(connection,transaction,request.ActivationId,output,currentToken).ConfigureAwait(false);
                            if(value is null || epoch!=request.ExpectedDatabaseEpoch || value.SourceDatabaseEpoch!=epoch || value.Scope!=scope ||
                                value.Phase!=MailFutureRoutingPhase.Active || !FutureIdentityMatches(value,observation.Identity) ||
                                !await MatchesFutureRoutingCurrentScopeAsync(connection,transaction,scope,observation.Identity,currentToken).ConfigureAwait(false))
                                return FutureRefusal(MailFutureRoutingMutationDisposition.SourceChanged,value);
                            if(!FutureDefinitionMatches(document,value)) return FutureRefusal(MailFutureRoutingMutationDisposition.DefinitionChanged,value);
                            if(value.PageId==request.PageId) return value.PageRequestSha256==requestHash
                                ? new(MailFutureRoutingMutationDisposition.PageAcknowledged,value,value.PageObservedCount??0,0,null)
                                : FutureRefusal(MailFutureRoutingMutationDisposition.Conflict,value);
                            if(value.Revision!=request.ExpectedRevision || value.ScannedThroughUid!=probe.ScannedThroughUid ||
                                value.HighWaterExclusive!=probe.HighWaterExclusive)
                                return FutureRefusal(MailFutureRoutingMutationDisposition.StaleAlreadyCovered,value);
                            if(observation.Provider.DestinationUidValidity!=value.DestinationUidValidity ||
                                observation.Provider.SourceUidValidity!=value.SourceUidValidity)
                                return FutureRefusal(MailFutureRoutingMutationDisposition.SourceChanged,value);
                            var page=observation.Provider.Page;
                            if(page is null) return FutureRefusal(MailFutureRoutingMutationDisposition.NoNewPage,value);
                            if(page.RequestedAfterUid!=value.ScannedThroughUid || page.ScannedThroughUid<=value.ScannedThroughUid ||
                                page.HighWaterExclusive<value.HighWaterExclusive || page.UidValidity!=value.SourceUidValidity ||
                                page.PositiveSnapshots.Count>256) throw InvalidFutureRoutingRow();
                            var capacity=await ReadFutureRoutingCapacityAsync(connection,transaction,currentToken).ConfigureAwait(false);
                            // Conservatively reserve the maximum emitted metadata
                            // for this COMPLETE positive cohort BEFORE identity/upsert
                            // writes. No row is emitted for absent numeric gaps.
                            var encoding=await ReadFutureRoutingEncodingAsync(connection,transaction,currentToken).ConfigureAwait(false);
                            long hashBytes=0,hashCharacters=0;
                            void HashText(string? text)
                            { if(text is null)return;hashBytes=checked(hashBytes+System.Text.Encoding.UTF8.GetByteCount(text));
                              hashCharacters=checked(hashCharacters+text.Length); }
                            foreach(var snapshot in page.PositiveSnapshots)
                            {
                                var summary=snapshot.Summary;
                                HashText(summary.Id);HashText(summary.AccountId);HashText(summary.FolderId);HashText(summary.From);
                                foreach(var valueText in summary.To)HashText(valueText);foreach(var valueText in summary.Cc)HashText(valueText);
                                HashText(summary.Subject);HashText(summary.BodyPreview);HashText(summary.ThreadId);HashText(summary.ProviderMessageId);
                                HashText(snapshot.Location.FolderProviderPath);HashText(snapshot.Location.ProviderMessageId);
                            }
                            output.Charge(checked(2*hashBytes+page.PositiveSnapshots.Count*4096L),
                                checked(hashCharacters+page.PositiveSnapshots.Count*4096L));
                            var cohort=MailFutureRoutingLedgerStorageFormat.CreatePageCohortFingerprint(page);
                            var observedNow=DateTimeOffset.UtcNow;
                            var next=value with {Revision=value.Revision+1,OriginalRevision=value.Revision+1,
                                ScannedThroughUid=page.ScannedThroughUid,HighWaterExclusive=page.HighWaterExclusive,UpdatedAt=observedNow>value.UpdatedAt ? observedNow:value.UpdatedAt,
                                PageId=request.PageId,PageRequestSha256=requestHash,PageCohortSha256=cohort,
                                PageInputSha256=MailFutureRoutingLedgerStorageFormat.CreatePageInputFingerprint(requestHash,cohort,value),
                                PageExpectedRevision=value.Revision,PageCommittedRevision=value.Revision+1,PageAfterUid=page.RequestedAfterUid,
                                PageThroughUid=page.ScannedThroughUid,PageHighWaterExclusive=page.HighWaterExclusive,PageUidValidity=page.UidValidity,
                                PageRequestedSpan=page.RequestedUidSpan,PageObservedCount=page.PositiveSnapshots.Count};
                            var metadataDelta=checked(FutureActivationEncodedBytes(next,encoding)-FutureActivationEncodedBytes(value,encoding));
                            const long maximumWorkBytes=8192; // Actual18 fields, including max4000-byte message ID and32-char incarnation, no proof yet.
                            var required=checked(metadataDelta+maximumWorkBytes*page.PositiveSnapshots.Count);
                            if(page.PositiveSnapshots.Count>MailFutureRoutingLedgerLimits.MaximumPositiveWorkRows-capacity.PositiveWorkRows ||
                                required>MailFutureRoutingLedgerLimits.MaximumEncodedMetadataBytes-capacity.EncodedMetadataBytes)
                                return FutureRefusal(MailFutureRoutingMutationDisposition.CapacityHeld,value,capacity) with {
                                    RequiredCapacity=new(0,page.PositiveSnapshots.Count,required,true)};
                            uint previous=value.ScannedThroughUid;
                            foreach(var snapshot in page.PositiveSnapshots)
                            {
                                if(!uint.TryParse(snapshot.Location.ProviderMessageId,NumberStyles.None,CultureInfo.InvariantCulture,out var uid) ||
                                    uid<=previous || uid>page.ScannedThroughUid || uid<value.ActivationUidnextFloor ||
                                    snapshot.Location.UidValidity!=value.SourceUidValidity || snapshot.Location.FolderProviderPath!=scope.SourceFolderProviderPath ||
                                    snapshot.Summary.AccountId!=scope.AccountId || snapshot.Summary.FolderId!=scope.SourceFolderId)
                                    throw InvalidFutureRoutingRow();
                                previous=uid;
                            }
                            // Preowned bounded complete decision cohort. Original
                            // identity/upsert/FTS writes are still within this one
                            // transaction and cannot publish an accepted prefix.
                            var retainedWork=new List<MailFutureRoutingWork>(page.PositiveSnapshots.Count);
                            var local=new FutureRoutingInputAdmission(scope.AccountIncarnationId,encoding);
                            foreach(var snapshot in page.PositiveSnapshots)
                            {
                                var uid=uint.Parse(snapshot.Location.ProviderMessageId,NumberStyles.None,CultureInfo.InvariantCulture);
                                ProviderSnapshotDecision? decision=null;
                                var incomingAdmitted=local.StartUid() && local.AdmitIncoming(snapshot.Summary);
                                if(incomingAdmitted) decision=await ResolveProviderSnapshotAsync(connection,transaction,snapshot.Summary,
                                    snapshot.Location,currentToken,local).ConfigureAwait(false);
                                string? message=null;string? incarnation=null;var state=MailFutureRoutingWorkState.SourceHeld;
                                if(decision is {Disposition:ProviderSnapshotDisposition.Applied,Summary:{ } summary})
                                {
                                    if(await UpsertSynchronizedSummaryAsync(connection,transaction,summary,providerIdentityResolved:true,currentToken).ConfigureAwait(false))
                                    {
                                        await RefreshSynchronizedSummaryFtsAsync(connection,transaction,bulk:false,summary.Id,currentToken).ConfigureAwait(false);
                                        message=summary.Id;
                                        incarnation=await ReadFutureMessageIncarnationAsync(connection,transaction,message,output,currentToken).ConfigureAwait(false);
                                        state=MailFutureRoutingWorkState.PendingProof;
                                    }
                                }
                                var work=new MailFutureRoutingWork(value.Id,uid,request.PageId,next.Revision,1,1,state,state,
                                    message,incarnation,null,null,null,null,null,state==MailFutureRoutingWorkState.SourceHeld
                                        ? incomingAdmitted ? MailFutureRoutingHold.SourceChanged:MailFutureRoutingHold.Capacity
                                        :MailFutureRoutingHold.ProofUnavailable,next.UpdatedAt,next.UpdatedAt);
                                if(FutureWorkEncodedBytes(work,encoding)>maximumWorkBytes) throw InvalidFutureRoutingRow();
                                retainedWork.Add(work);
                            }
                            next=next with {PageInputSha256=MailFutureRoutingLedgerStorageFormat.CreatePageInputFingerprint(requestHash,cohort,value,retainedWork)};
                            // The parent/latest receipt precedes ALL work inserts,
                            // satisfying the exact work-parent guard. Every earlier
                            // upsert/FTS write and this cursor roll back together.
                            await UpdateFuturePageAsync(connection,transaction,value,next,currentToken).ConfigureAwait(false);
                            foreach(var work in retainedWork)
                                await InsertFutureWorkAsync(connection,transaction,work,currentToken).ConfigureAwait(false);
                            var retained=await ReadFutureActivationAsync(connection,transaction,value.Id,output,currentToken).ConfigureAwait(false);
                            if(retained!=next) throw InvalidFutureRoutingRow();
                            return new(MailFutureRoutingMutationDisposition.PageAcknowledged,retained,page.PositiveSnapshots.Count,0,
                                await ReadFutureRoutingCapacityAsync(connection,transaction,currentToken).ConfigureAwait(false));
                        },request.PageId,cancellation);
                    },token).ConfigureAwait(false);
            }),token);
    }

    private static async Task<string> ReadFutureMessageIncarnationAsync(SqliteConnection connection,SqliteTransaction transaction,
        string message,FutureRoutingOutputAdmission output,CancellationToken token)
    {
        var encoding=await ReadFutureRoutingEncodingAsync(connection,transaction,token).ConfigureAwait(false);
        var rows=await ReadLocalProfileRowsAsync(connection,transaction,"""
            SELECT typeof(incarnation),length(CAST(incarnation AS BLOB)),CAST(incarnation AS BLOB)
            FROM message_row_incarnations WHERE message_id=$message COLLATE BINARY LIMIT 2;
            """,reader => FutureRoutingStoredText(reader,0,32,false,encoding,output)!,2,token,[("$message",message)]).ConfigureAwait(false);
        if(rows.Count!=1 || !IsValidMessageIncarnation(rows[0])) throw InvalidFutureRoutingRow();
        return rows[0];
    }

    private static async Task UpdateFuturePageAsync(SqliteConnection connection,SqliteTransaction transaction,
        MailFutureRoutingActivation before,MailFutureRoutingActivation after,CancellationToken token)
    {
        MailFutureRoutingLedgerStorageFormat.Validate(after);
        await WriteLocalProfileRowAsync(connection,transaction,"""
            UPDATE rule_future_activations SET revision=$revision,original_revision=$revision,
                scanned_through_uid=$through,high_water_exclusive=$high,updated_at=$now,
                page_id=$page,page_request_sha256=$request,page_input_sha256=$input,page_cohort_sha256=$cohort,
                page_expected_revision=$before,page_committed_revision=$revision,page_after_uid=$after,
                page_through_uid=$through,page_high_water_exclusive=$high,page_uid_validity=$epoch,
                page_requested_span=$span,page_observed_count=$count
            WHERE id=$id COLLATE BINARY AND revision=$before AND phase=1 AND scanned_through_uid=$after;
            ""","The original future-page compare-and-swap changed.",token,("$id",before.Id),("$before",before.Revision),
            ("$revision",after.Revision),("$through",(long)after.ScannedThroughUid),("$high",(long)after.HighWaterExclusive),
            ("$now",FormatInstant(after.UpdatedAt)),("$page",after.PageId),("$request",after.PageRequestSha256),
            ("$input",after.PageInputSha256),("$cohort",after.PageCohortSha256),("$after",(long)before.ScannedThroughUid),
            ("$epoch",(long)after.SourceUidValidity),("$span",after.PageRequestedSpan),("$count",after.PageObservedCount)).ConfigureAwait(false);
    }

    public Task<MailFutureRoutingMutationResult> RetireFutureRoutingTerminalWorkAsync(MailFutureRoutingTerminalRequest request,
        IRetainedMailRuleDocumentAdmission documentAdmission,IQueueCreationIdentityAdmission accountAdmission,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);ArgumentNullException.ThrowIfNull(accountAdmission);
        var output=new FutureRoutingOutputAdmission();output.Charge(1_000_000,500_000);
        RequireFutureDocumentRequest(request.ExpectedDocumentGeneration,request.ExpectedDocumentFingerprint,request.ExpectedDatabaseEpoch);
        if(!MailFutureRoutingLedgerStorageFormat.Identity(request.ActivationId) || request.ExpectedRevision is <1 or >=long.MaxValue-1 ||
            request.MaximumRows is <1 or >256) throw new ArgumentException("Choose one bounded original terminal-work batch.");
        var issuer=RequireFutureRoutingIssuer();
        return Task.Run(() => RunFutureRoutingDocumentOperationAsync(documentAdmission,request.ExpectedDocumentGeneration,
            request.ExpectedDocumentFingerprint,async document =>
            {
                IDisposable? account=null;Exception? first=null;MailFutureRoutingMutationResult? result=null;
                try
                {
                    // SAME genuine account operation; no network and no nested
                    // writer acquisition. It remains held through SQL retirement.
                    account=issuer.RetainOperation(accountAdmission,accountAdmission.Identity.AccountId);
                    result=await RunFutureRoutingTransactionAsync(true,async (connection,transaction,epoch,cancellation) =>
                    {
                        var activation=await ReadFutureActivationAsync(connection,transaction,request.ActivationId,output,cancellation).ConfigureAwait(false);
                        if(activation is null || epoch!=request.ExpectedDatabaseEpoch || activation.SourceDatabaseEpoch!=epoch ||
                            activation.Phase!=MailFutureRoutingPhase.Active || !FutureIdentityMatches(activation,accountAdmission.Identity) ||
                            !await MatchesFutureRoutingCurrentScopeAsync(connection,transaction,activation.Scope,accountAdmission.Identity,cancellation).ConfigureAwait(false))
                            return FutureRefusal(MailFutureRoutingMutationDisposition.SourceChanged,activation);
                        if(!FutureDefinitionMatches(document,activation)) return FutureRefusal(MailFutureRoutingMutationDisposition.DefinitionChanged,activation);
                        if(activation.Revision!=request.ExpectedRevision) return FutureRefusal(MailFutureRoutingMutationDisposition.StaleAlreadyCovered,activation);
                        var rows=await ReadFutureWorkRowsAsync(connection,transaction,
                            "WHERE activation_id=$id COLLATE BINARY AND state IN(0,1,2) AND observed_uid>$after ORDER BY observed_uid LIMIT $limit;",
                            request.MaximumRows,output,cancellation,("$id",activation.Id),("$after",(long)request.AfterUid),("$limit",request.MaximumRows)).ConfigureAwait(false);
                        var content=new SelectedOriginalContentAdmission(SelectedOriginalMessageReadLimits.Default);
                        var encoding=await ReadFutureRoutingEncodingAsync(connection,transaction,cancellation).ConfigureAwait(false);
                        var local=new FutureRoutingInputAdmission(activation.Scope.AccountIncarnationId,encoding);
                        var retired=0;var examined=0;uint? lastExamined=null;var budgetStopped=false;
                        foreach(var work in rows)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            var previousExamined=lastExamined;
                            examined++;lastExamined=work.ObservedUid;
                            if(work.Revision>=long.MaxValue-1) continue;
                            if(work.ExecutionId is not null || work.ObservedUid<activation.ActivationUidnextFloor ||
                                work.ObservedUid>activation.ScannedThroughUid) throw InvalidFutureRoutingRow();
                            // Only a currently verified positive local source can
                            // justify NoMatch retirement. A disappeared positive,
                            // missing alias, capped projection, matching List-ID,
                            // pending provider action or unknown proof stays held.
                            var message=work.SourceMessageId;
                            if(message is null)
                            {
                                var aliases=await ReadLocalProfileRowsAsync(connection,transaction,"""
                                    SELECT typeof(message_id),length(CAST(message_id AS BLOB)),CAST(message_id AS BLOB)
                                    FROM provider_message_aliases WHERE account_id=$account COLLATE BINARY AND
                                        folder_provider_path=$folder COLLATE BINARY AND provider_message_id=$uid COLLATE BINARY
                                        AND uid_validity=$epoch LIMIT 2;
                                    """,reader => FutureRoutingStoredText(reader,0,1000,false,encoding,output)!,2,cancellation,
                                    [("$account",activation.Scope.AccountId),("$folder",activation.Scope.SourceFolderProviderPath),
                                    ("$uid",work.ObservedUid.ToString(CultureInfo.InvariantCulture)),("$epoch",(long)activation.SourceUidValidity)]).ConfigureAwait(false);
                                if(aliases.Count>1) throw InvalidFutureRoutingRow();
                                if(aliases.Count==0) continue;message=aliases[0];
                            }
                            // Preserve the original input admission position. A selected but
                            // unprocessed budget tail must remain the next scan's first row.
                            if(!local.StartUid())
                            { examined--;lastExamined=previousExamined;budgetStopped=true;break; }
                            var location=await local.ReadLocationAsync(connection,transaction,activation.Scope.AccountId,message,cancellation).ConfigureAwait(false);
                            if(!location.Admitted || location.Value is not {PendingOperationId:null,PendingDestinationPath:null} current ||
                                current.Location.FolderProviderPath!=activation.Scope.SourceFolderProviderPath ||
                                current.Location.UidValidity!=activation.SourceUidValidity || current.Location.ProviderMessageId!=
                                    work.ObservedUid.ToString(CultureInfo.InvariantCulture)) continue;
                            var proof=await ReadFutureSourceProofAsync(connection,transaction,activation.Scope,message,
                                work.SourceMessageIncarnation,content,output,cancellation).ConfigureAwait(false);
                            if(proof is null || ObservedMailingListIdentity.Comparer.Equals(proof.Value.ListId,activation.Scope.ObservedListId)) continue;
                            if(work.State==MailFutureRoutingWorkState.VerifiedNoMatch &&
                                (work.ContentWitness!=proof.Value.Content || work.RawPointerWitness!=proof.Value.Pointer ||
                                    work.RawMimeSha256!=proof.Value.Raw || work.ObservedListId!=proof.Value.ListId)) continue;
                            // Current same-snapshot exact nonmatch proves no future
                            // action can be generated for this source. No caller
                            // terminal enum/known-effect claim participates.
                            var observedNow=DateTimeOffset.UtcNow;
                            await WriteLocalProfileRowAsync(connection,transaction,"""
                                UPDATE rule_future_arrivals SET revision=revision+1,original_revision=revision+1,state=2,original_state=2,
                                    source_message_id=$message,source_message_incarnation=$incarnation,content_witness=$content,
                                    raw_pointer_witness=$pointer,raw_mime_sha256=$raw,observed_list_id=$list,hold_reason=0,updated_at=$now
                                WHERE activation_id=$id COLLATE BINARY AND observed_uid=$uid AND revision=$revision
                                    AND state IN(0,1,2) AND execution_id IS NULL;
                                ""","The exact nonmatch source proof changed.",cancellation,("$id",activation.Id),("$uid",(long)work.ObservedUid),
                                ("$revision",work.Revision),("$message",proof.Value.Source.MessageId),
                                ("$incarnation",proof.Value.Source.MessageLocalIncarnationToken),("$content",proof.Value.Content),
                                ("$pointer",proof.Value.Pointer),("$raw",proof.Value.Raw),("$list",proof.Value.ListId),
                                ("$now",FormatInstant(observedNow>work.UpdatedAt ? observedNow:work.UpdatedAt))).ConfigureAwait(false);
                            await WriteLocalProfileRowAsync(connection,transaction,"""
                                DELETE FROM rule_future_arrivals WHERE activation_id=$id COLLATE BINARY AND observed_uid=$uid
                                    AND revision=$revision AND state IN(0,1,2) AND execution_id IS NULL;
                                ""","The exact proof-safe future work retirement changed.",cancellation,
                                ("$id",activation.Id),("$uid",(long)work.ObservedUid),("$revision",checked(work.Revision+1))).ConfigureAwait(false);
                            retired++;
                        }
                        return new(MailFutureRoutingMutationDisposition.TerminalWorkAcknowledged,activation,0,retired,
                            await ReadFutureRoutingCapacityAsync(connection,transaction,cancellation).ConfigureAwait(false))
                        {
                            TerminalExaminedRows=examined,TerminalLastExaminedUid=lastExamined,
                            TerminalReachedEnd=!budgetStopped && examined==rows.Count && rows.Count<request.MaximumRows
                        };
                    },request.ActivationId,token).ConfigureAwait(false);
                }
                catch(Exception error) { first=error; }
                finally { if(account is not null) try { account.Dispose(); } catch(Exception cleanup)
                    { first=first is null && result?.Disposition==MailFutureRoutingMutationDisposition.TerminalWorkAcknowledged
                        ? new MailFutureRoutingAcknowledgedCleanupException(result,[cleanup])
                        : first is null ? cleanup : new AggregateException(first,cleanup); } }
                if(first is not null) ExceptionDispatchInfo.Capture(first).Throw();return result!;
            }),token);
    }

    private static async Task RequireFutureRoutingSourceLedgerAsync(ProfileSqlBorrowedRead retained,CancellationToken token)
    {
        ProfileSqlQueryCommand? command=null;ProfileSqlQueryReader? rows=null;Exception? first=null;
        long activations=0,work=0,metadata=0;
        try
        {
            command=retained.Query.CreateCommand("SELECT (SELECT count(*) FROM rule_future_activations),"+
                "(SELECT count(*) FROM rule_future_arrivals),(SELECT coalesce(sum("+FutureActivationMetadataBytesSql+
                "),0) FROM rule_future_activations)+(SELECT coalesce(sum("+FutureWorkMetadataBytesSql+
                "),0) FROM rule_future_arrivals),"+
                "EXISTS(SELECT 1 FROM rule_future_arrivals w LEFT JOIN rule_future_activations a ON a.id=w.activation_id "+
                "WHERE a.id IS NULL OR w.observed_uid<a.activation_uidnext_floor OR w.observed_uid>a.scanned_through_uid OR "+
                "w.original_page_revision>CASE WHEN a.phase=4 THEN a.original_revision ELSE a.revision END),"+
                "EXISTS(SELECT 1 FROM rule_future_activations a LEFT JOIN accounts owner ON owner.id=a.owner_account_id WHERE owner.id IS NULL);");
            rows=await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if(!await rows.ReadAsync(token).ConfigureAwait(false)) throw new ProfileSqlMalformedException();
            for(var at=0;at<5;at++) if(rows.IsDBNull(at)) throw new ProfileSqlMalformedException();
            activations=rows.GetInt64(0);work=rows.GetInt64(1);metadata=rows.GetInt64(2);
            if(activations is <0 or >4096 || work is <0 or >8192 || metadata<0 ||
                metadata>MailFutureRoutingLedgerLimits.MaximumEncodedMetadataBytes || rows.GetInt64(3)!=0 || rows.GetInt64(4)!=0 ||
                await rows.ReadAsync(token).ConfigureAwait(false)) throw new ProfileSqlCapacityException();
        }
        catch(Exception error) { first=error;retained.Record(error,ProfileSqlClassify(error,ProfileLogicalSqlFault.Read)); }
        finally { await RetireProfileSqlHelperAsync(retained,rows,command,error=>first??=error).ConfigureAwait(false); }
        if(first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        // New purpose source validation overlaps: strict copied field bytes,
        // original decoder strings, field/row/model records, refusing paths.
        // Prepaid once from the ACTUAL original source owner; no page credit,
        // generic heap/native promise, reservation or per-row refund.
        retained.Query.ReserveOwned(checked(8L*metadata+(activations+work)*16384+16384),
            checked((int)(activations+work)*128+256));
    }
    private static void ValidateFutureRoutingSourceCells(ProfileSqlBorrowedRead retained,ProfileLogicalSqlTable table,
        IReadOnlyList<ProfileLogicalSqlCell> cells)
    {
        var policy=ProfileTransferSqlCarrierPolicy.Specification(table.Name,retained.ObservedCatalog??throw new ProfileSqlMalformedException());
        var fields=new ProfileTransferSqlField[cells.Count];
        try
        {
            for(var at=0;at<cells.Count;at++)
            {
                var cell=cells[at];var column=policy.Columns[at];ProfileTransferSqlValue value;
                if(cell.Kind==ProfileLogicalSqlCellKind.Null)
                {
                    if(!MailFutureRoutingLedgerStorageFormat.IsNullable(table.Name,column.Name)) throw new ProfileSqlMalformedException();
                    value=new(ProfileTransferSqlValueKind.Null,0,null,ProfileTransferSqlPresence.Null,column.Disposition);
                }
                else if(cell.Kind==ProfileLogicalSqlCellKind.Integer && column.DeclaredType=="integer")
                    value=new(ProfileTransferSqlValueKind.Integer,cell.NumberBits,null,ProfileTransferSqlPresence.Present,column.Disposition);
                else if(cell.Kind==ProfileLogicalSqlCellKind.TextBytes && column.DeclaredType=="text")
                {
                    var max=MailFutureRoutingLedgerStorageFormat.MaximumEncodedTextBytes(table.Name,column.Name);
                    if(cell.Bytes.Count<1 || cell.Bytes.Count>max) throw new ProfileSqlCapacityException();
                    var scope=ProfilePhysicalResourceScope<SourceSqlCatalogBuffer>.Create(()=>new SourceSqlCatalogBuffer(),
                        retained.Query.Physical??throw ProfileSqlOwnership());
                    Exception? first=null;string text;
                    try
                    { var bytes=scope.Value.Bytes=cell.Bytes.ToArray();text=DecodeLocalProfileStoredText(bytes,retained.TextEncoding!.Value,max/4); }
                    catch(Exception error) { first=error;scope.RecordBodyFailure(error);throw; }
                    finally { try { scope.Dispose(); } catch(Exception) when(first is not null)
                        { /* The actual source loan retains zeroing B; preserve A. */ } }
                    value=new(ProfileTransferSqlValueKind.Text,0,text,ProfileTransferSqlPresence.Present,column.Disposition);
                }
                else throw new ProfileSqlMalformedException();
                fields[at]=new(column.Name,value);
            }
            var row=new ProfileTransferSqlArchiveRow(table.Name,table.SchemaSha256,retained.ObservedCatalog??throw new ProfileSqlMalformedException(),0,0,null,fields);
            if(table.Name==MailFutureRoutingLedgerStorageFormat.ActivationTable)
                _=MailFutureRoutingLedgerStorageFormat.CaptureActivation(row);
            else _=MailFutureRoutingLedgerStorageFormat.CaptureWork(row);
        }
        finally { Array.Clear(fields); }
    }

    public Task<MailFutureRoutingPreparationReadResult> ReadFutureRoutingPreparationAsync(
        MailFutureRoutingPreparationReadRequest request,IQueueCreationIdentityAdmission selectedAccount,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);ArgumentNullException.ThrowIfNull(selectedAccount);
        var output=new FutureRoutingOutputAdmission();output.Charge(1_000_000,500_000);
        if(!MailFutureRoutingLedgerStorageFormat.IsSupportedScope(request.Scope) ||
            !IsValidSelectedOriginalMessageSource(request.Source) || request.Source.AccountId!=request.Scope.AccountId ||
            request.Source.AccountIncarnationId!=request.Scope.AccountIncarnationId)
            throw new ArgumentException("Choose one exact current preparation source.");
        var issuer=RequireFutureRoutingIssuer();
        return Task.Run(async () =>
        {
            IDisposable? account=null;Exception? first=null;MailFutureRoutingPreparationReadResult? result=null;
            try
            {
                account=issuer.RetainOperation(selectedAccount,request.Scope.AccountId);
                if(selectedAccount.Identity.AccountId!=request.Scope.AccountId ||
                    selectedAccount.Identity.AccountIncarnationId!=request.Scope.AccountIncarnationId)
                    result=new MailFutureRoutingPreparationReadResult(MailFutureRoutingPreparationReadStatus.SourceChanged,null);
                else result=await RunFutureRoutingTransactionAsync(false,async (connection,transaction,epoch,cancellation) =>
                {
                    if(!await MatchesFutureRoutingCurrentScopeAsync(connection,transaction,request.Scope,
                        selectedAccount.Identity,cancellation).ConfigureAwait(false))
                        return new MailFutureRoutingPreparationReadResult(MailFutureRoutingPreparationReadStatus.SourceChanged,null);
                    var proof=await ReadFutureSourceProofAsync(connection,transaction,request.Scope,request.Source.MessageId,
                        request.Source.MessageLocalIncarnationToken,new SelectedOriginalContentAdmission(SelectedOriginalMessageReadLimits.Default),
                        output,cancellation).ConfigureAwait(false);
                    if(proof is null) return new MailFutureRoutingPreparationReadResult(MailFutureRoutingPreparationReadStatus.ProofUnavailable,null);
                    if(proof.Value.Source!=request.Source || proof.Value.ListId!=request.Scope.ObservedListId)
                        return new MailFutureRoutingPreparationReadResult(MailFutureRoutingPreparationReadStatus.SourceChanged,null);
                    output.Charge(4096,4096);
                    return new MailFutureRoutingPreparationReadResult(MailFutureRoutingPreparationReadStatus.Complete,
                        new(proof.Value.Source,epoch,proof.Value.Content,proof.Value.Pointer,proof.Value.Raw,proof.Value.ListId));
                },"preparation-observation",token).ConfigureAwait(false);
            }
            catch(Exception error) { first=error;ProfileMutationDomain.RecordCurrentBodyFailure(error); }
            finally { if(account is not null) try { account.Dispose(); } catch(Exception cleanup)
                { first??=cleanup; } }
            if(first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result??throw new InvalidOperationException("The original bounded preparation read returned no result.");
        },token);
    }

    /// <summary>Consumes only the bound original file issuer's current callback, never a caller DTO as file ACK.</summary>
    public Task<MailFutureRoutingMutationResult> SettleFutureRoutingPublicationAsync(MailFutureRoutingLifecycleRequest request,
        IRetainedMailFutureRulePublication publication,IRetainedMailRuleDocumentAdmission? documentAdmission,
        IQueueCreationIdentityAdmission? accountAdmission,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);ArgumentNullException.ThrowIfNull(publication);
        var output=new FutureRoutingOutputAdmission();output.Charge(1_000_000,500_000);
        if(!MailFutureRoutingLedgerStorageFormat.Identity(request.ActivationId) || request.ExpectedRevision<1 ||
            !LocalArchiveGeneration.IsCanonical(request.ExpectedDatabaseEpoch))
            throw new ArgumentException("Choose exact original lifecycle coordinates.");
        var fileIssuer=ruleDocumentIssuer as IRetainedMailFutureRulePublicationIssuer ??
            throw new InvalidOperationException("The original future file-publication issuer is unavailable.");
        return Task.Run(async () =>
        {
            IRetainedMailRuleDocumentOperation? document=null;Exception? first=null;MailFutureRoutingMutationResult? result=null;
            try
            {
                if(documentAdmission is not null) document=RetainRuleDocumentOperation(documentAdmission);
                var facts=fileIssuer.RequireOriginalFutureRulePublication(publication,this,document);
                if(facts.Observation==MailFutureRuleFileObservation.PreparationBaseRead ||
                    facts.ActivationId!=request.ActivationId || facts.ExpectedRevision!=request.ExpectedRevision ||
                    facts.DatabaseEpoch!=request.ExpectedDatabaseEpoch || facts.CurrentGeneration!=document?.Generation ||
                    facts.CurrentFingerprint!=document?.Fingerprint)
                    throw new InvalidOperationException("The original file publication does not own these lifecycle coordinates.");
                var probe=await RunFutureRoutingTransactionAsync(false,async (connection,transaction,epoch,cancellation) =>
                    epoch!=request.ExpectedDatabaseEpoch ? null : await ReadFutureActivationAsync(connection,transaction,
                        request.ActivationId,output,cancellation).ConfigureAwait(false),request.ActivationId,token).ConfigureAwait(false);
                if(probe is null) result=FutureRefusal(MailFutureRoutingMutationDisposition.SourceChanged);
                else if(probe.Revision!=request.ExpectedRevision || facts.BaseGeneration!=probe.BaseFileGeneration ||
                    facts.BaseFingerprint!=probe.BaseFileSha256)
                    result=FutureRefusal(MailFutureRoutingMutationDisposition.Conflict,probe);
                else if(probe.Phase is MailFutureRoutingPhase.ImportedInert or MailFutureRoutingPhase.Revoked)
                    result=new(MailFutureRoutingMutationDisposition.LifecycleObserved,probe,0,0,null);
                else if(document is null || !FutureDefinitionMatches(document,probe))
                {
                    // A genuine current file read or known disabled Save stops
                    // this ledger locally. It never erases work or requires login.
                    result=await SettleFutureRoutingRowAsync(request,facts,document,null,output,token,
                        committed=>fileIssuer.RetainOriginalFutureRoutingCommit(publication,this,committed),
                        ()=>fileIssuer.RetainOriginalFutureRoutingUncertainty(publication,this)).ConfigureAwait(false);
                }
                else if(facts.Observation==MailFutureRuleFileObservation.KnownEnabledPublication ||
                    probe.Phase==MailFutureRoutingPhase.Active && accountAdmission is not null)
                {
                    if(accountAdmission is null) result=FutureRefusal(MailFutureRoutingMutationDisposition.SourceChanged,probe);
                    else
                    {
                        var issuer=RequireFutureRoutingIssuer();
                        // Use the exact provider-request Scope reference, not a
                        // reconstructed equal record, before entering Data.
                        var scope=probe.Scope;
                        result=await issuer.ObserveFutureRoutingUnderAdmissionAsync(accountAdmission,scope,null,
                            (observed,cancellation) =>
                            {
                                issuer.RequireOriginalFutureRoutingObservation(accountAdmission,observed,this,scope);
                                return SettleFutureRoutingRowAsync(request,facts,document,observed,output,cancellation,
                                    committed=>fileIssuer.RetainOriginalFutureRoutingCommit(publication,this,committed),
                                    ()=>fileIssuer.RetainOriginalFutureRoutingUncertainty(publication,this));
                            },token).ConfigureAwait(false);
                    }
                }
                else result=new(probe.Phase==MailFutureRoutingPhase.Active
                    ? MailFutureRoutingMutationDisposition.LifecycleObserved:MailFutureRoutingMutationDisposition.PublicationHeld,probe,0,0,null);
            }
            catch(Exception error) { first=error; }
            finally { if(document is not null) try { document.Dispose(); } catch(Exception cleanup)
                { first=first is null && result?.Disposition is MailFutureRoutingMutationDisposition.ActivationAcknowledged or
                        MailFutureRoutingMutationDisposition.RevocationAcknowledged or MailFutureRoutingMutationDisposition.HoldAcknowledged
                    ? new MailFutureRoutingAcknowledgedCleanupException(result!,[cleanup])
                    : first is null ? cleanup : new AggregateException(first,cleanup); } }
            if(first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result??throw new InvalidOperationException("The original future lifecycle produced no result.");
        },token);
    }

    private Task<MailFutureRoutingMutationResult> SettleFutureRoutingRowAsync(MailFutureRoutingLifecycleRequest request,
        MailFutureRulePublicationFacts facts,IRetainedMailRuleDocumentOperation? document,
        IRetainedMailFutureRoutingObservation? observation,FutureRoutingOutputAdmission output,CancellationToken token,
        Action<MailFutureRoutingMutationResult> retainCommitted,Action retainUncertain) =>
        RunFutureRoutingTransactionAsync(true,async (connection,transaction,epoch,cancellation) =>
        {
            var value=await ReadFutureActivationAsync(connection,transaction,request.ActivationId,output,cancellation).ConfigureAwait(false);
            if(value is null || epoch!=request.ExpectedDatabaseEpoch || value.SourceDatabaseEpoch!=epoch)
                return FutureRefusal(MailFutureRoutingMutationDisposition.SourceChanged,value);
            if(value.Revision!=request.ExpectedRevision || value.BaseFileGeneration!=facts.BaseGeneration ||
                value.BaseFileSha256!=facts.BaseFingerprint || value.Revision>=long.MaxValue-1)
                return FutureRefusal(MailFutureRoutingMutationDisposition.Conflict,value);
            if(value.Phase is MailFutureRoutingPhase.ImportedInert or MailFutureRoutingPhase.Revoked)
                return new(MailFutureRoutingMutationDisposition.LifecycleObserved,value,0,0,null);
            var enabled=document is not null && FutureDefinitionMatches(document,value);
            if(!enabled && facts.Observation==MailFutureRuleFileObservation.CurrentRead &&
                (value.Phase is MailFutureRoutingPhase.Prepared or MailFutureRoutingPhase.Held) && value.PublishedFileGeneration is null)
                return new(MailFutureRoutingMutationDisposition.PublicationHeld,value,0,0,null); // Crash equality/absence cannot settle publication.

            var phase=MailFutureRoutingPhase.Revoked;var hold=MailFutureRoutingHold.Stopped;
            var publishedGeneration=value.PublishedFileGeneration;var publishedFingerprint=value.PublishedFileSha256;
            var disposition=MailFutureRoutingMutationDisposition.RevocationAcknowledged;
            if(enabled)
            {
                if(observation is null) return new(MailFutureRoutingMutationDisposition.PublicationHeld,value,0,0,null);
                var provider=observation.Provider;
                var current=FutureIdentityMatches(value,observation.Identity) &&
                    await MatchesFutureRoutingCurrentScopeAsync(connection,transaction,value.Scope,observation.Identity,cancellation).ConfigureAwait(false) &&
                    provider.SourceUidValidity==value.SourceUidValidity && provider.SourceUidNext>=value.HighWaterExclusive &&
                    provider.DestinationUidValidity==value.DestinationUidValidity;
                if(!current)
                { phase=MailFutureRoutingPhase.Held;hold=MailFutureRoutingHold.SourceChanged;disposition=MailFutureRoutingMutationDisposition.HoldAcknowledged; }
                else if(facts.Observation==MailFutureRuleFileObservation.KnownEnabledPublication)
                {
                    // Only an unpublished preparation can be bound to THIS
                    // actual successful file Save. Restored/revoked or prior
                    // published Held rows need a fresh preparation/cut.
                    if(value.Phase is not (MailFutureRoutingPhase.Prepared or MailFutureRoutingPhase.Held) ||
                        value.PublishedFileGeneration is not null || value.PublishedFileSha256 is not null || value.PageId is not null)
                        return FutureRefusal(MailFutureRoutingMutationDisposition.Conflict,value);
                    var proof=await ReadFutureSourceProofAsync(connection,transaction,value.Scope,value.PreparationMessageId,
                        value.PreparationMessageIncarnation,new SelectedOriginalContentAdmission(SelectedOriginalMessageReadLimits.Default),
                        output,cancellation).ConfigureAwait(false);
                    if(proof is null || proof.Value.Content!=value.PreparationContentWitness || proof.Value.Pointer!=value.PreparationRawPointerWitness ||
                        proof.Value.Raw!=value.PreparationRawMimeSha256 || proof.Value.ListId!=value.Scope.ObservedListId)
                        return FutureRefusal(MailFutureRoutingMutationDisposition.ProofUnavailable,value);
                    var encoding=await ReadFutureRoutingEncodingAsync(connection,transaction,cancellation).ConfigureAwait(false);
                    var input=new FutureRoutingInputAdmission(value.Scope.AccountIncarnationId,encoding);
                    var location=await input.ReadLocationAsync(connection,transaction,value.Scope.AccountId,value.PreparationMessageId,cancellation).ConfigureAwait(false);
                    if(!location.Admitted || location.Value is not {PendingOperationId:null,PendingDestinationPath:null} source ||
                        source.Location.FolderProviderPath!=value.Scope.SourceFolderProviderPath ||
                        source.Location.UidValidity!=value.SourceUidValidity ||
                        !uint.TryParse(source.Location.ProviderMessageId,NumberStyles.None,CultureInfo.InvariantCulture,out var preparationUid) ||
                        preparationUid==0 || preparationUid>=value.ActivationUidnextFloor)
                        return FutureRefusal(MailFutureRoutingMutationDisposition.SourceChanged,value);
                    publishedGeneration=document!.Generation;publishedFingerprint=document.Fingerprint;
                    phase=MailFutureRoutingPhase.Active;hold=MailFutureRoutingHold.None;
                    disposition=MailFutureRoutingMutationDisposition.ActivationAcknowledged;
                }
                else if(value.Phase==MailFutureRoutingPhase.Active && value.PublishedFileGeneration is not null && value.PublishedFileSha256 is not null)
                    return new(MailFutureRoutingMutationDisposition.LifecycleObserved,value,0,0,null); // Prior persisted ACK, never new publication.
                else return new(MailFutureRoutingMutationDisposition.PublicationHeld,value,0,0,null);
            }
            output.Charge(32768,16384);
            var updated=DateTimeOffset.UtcNow;if(updated<value.UpdatedAt)updated=value.UpdatedAt;
            var revision=checked(value.Revision+1);var next=value with {Phase=phase,OriginalPhase=phase,Revision=revision,
                OriginalRevision=revision,HoldReason=hold,UpdatedAt=updated,
                PublishedFileGeneration=publishedGeneration,PublishedFileSha256=publishedFingerprint};
            MailFutureRoutingLedgerStorageFormat.Validate(next);
            var textEncoding=await ReadFutureRoutingEncodingAsync(connection,transaction,cancellation).ConfigureAwait(false);
            var needed=Math.Max(0,checked(FutureActivationEncodedBytes(next,textEncoding)-FutureActivationEncodedBytes(value,textEncoding)));
            var capacity=await ReadFutureRoutingCapacityAsync(connection,transaction,cancellation).ConfigureAwait(false);
            if(needed>MailFutureRoutingLedgerLimits.MaximumEncodedMetadataBytes-capacity.EncodedMetadataBytes)
                return FutureRefusal(MailFutureRoutingMutationDisposition.CapacityHeld,value,capacity) with {RequiredCapacity=new(0,0,needed,false)};
            await WriteLocalProfileRowAsync(connection,transaction,"""
                UPDATE rule_future_activations SET phase=$phase,original_phase=$phase,revision=$next,original_revision=$next,
                    hold_reason=$hold,updated_at=$updated,published_file_generation=$generation,published_file_sha256=$fingerprint
                WHERE id=$id COLLATE BINARY AND revision=$old AND phase<>4;
                ""","The original future lifecycle did not retain its exact row.",cancellation,
                ("$phase",(int)phase),("$next",revision),("$hold",(int)hold),("$updated",FormatInstant(next.UpdatedAt)),
                ("$generation",publishedGeneration),("$fingerprint",publishedFingerprint),("$id",value.Id),("$old",value.Revision)).ConfigureAwait(false);
            var retained=await ReadFutureActivationAsync(connection,transaction,value.Id,output,cancellation).ConfigureAwait(false);
            if(retained!=next) throw InvalidFutureRoutingRow();
            return new(disposition,retained,0,0,await ReadFutureRoutingCapacityAsync(connection,transaction,cancellation).ConfigureAwait(false));
        },request.ActivationId,token,retainCommitted,retainUncertain);

}
