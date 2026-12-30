// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using System.Text;
using Innvt.Framework.Core.Lifetime;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private const string MailSubscriptionMetricsDateFunction = "tapal_mail_subscription_utc_ticks";
    // The ORIGINAL view owns MIME provenance and content invalidation. Its two
    // evidence branches are disjoint. This product relation never parses MIME.
    private const string MailSubscriptionMetricsRelation = """
        FROM selected_message_mime_list_evidence e
        JOIN messages m ON m.id COLLATE BINARY=e.message_id
        JOIN accounts a ON a.id COLLATE BINARY=m.account_id
        LEFT JOIN message_row_incarnations v ON v.message_id COLLATE BINARY=m.id
        WHERE e.observed_list_id COLLATE NOCASE=$list
            AND m.account_id COLLATE BINARY=$account
            AND a.account_incarnation_id COLLATE BINARY=$accountIncarnation
        """;
    public Task<MailSubscriptionLocalMetricsObservation> ReadMailSubscriptionLocalMetricsAsync(
        MailSubscriptionEntryVersion expected, PageRequest folderPage, CancellationToken cancellationToken)
    {
        var captured = CaptureMailSubscriptionVersion(expected);
        ArgumentNullException.ThrowIfNull(folderPage);
        if (folderPage.Offset < 0 || folderPage.Limit is < 1 or > MailSubscriptionLocalMetricsLimits.MaximumFolderPageSize)
            throw new ArgumentException("Choose a bounded local-folder page.", nameof(folderPage));
        var page = folderPage with { };
        cancellationToken.ThrowIfCancellationRequested();
        // As in the original Calendar query: Microsoft.Data.Sqlite can perform
        // native work synchronously. Return and retain this actual unwrapped
        // full Task; no connection/reader/UI callback is borrowed across it.
        return Task.Run(() => ReadMailSubscriptionLocalMetricsCoreAsync(captured, page, cancellationToken), cancellationToken);
    }

    private Task<MailSubscriptionLocalMetricsObservation> ReadMailSubscriptionLocalMetricsCoreAsync(
        MailSubscriptionEntryVersion expected, PageRequest page, CancellationToken token)
    {
        var projection = new MailSubscriptionMetricsProjection(token);
        return RunMailSubscriptionTransactionAsync(false, async (connection, transaction, epoch, cancellation) =>
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                MailSubscriptionLocalMetricsObservation Unavailable(MailSubscriptionLocalMetricsDisposition reason) =>
                    new(reason, expected, now);
                if (epoch != expected.DatabaseEpoch)
                    return Unavailable(MailSubscriptionLocalMetricsDisposition.OriginalChanged);
                var saved = await ReadMailSubscriptionByIdAsync(connection, transaction, epoch, expected.EntryId, cancellation).ConfigureAwait(false);
                if (saved is null || saved.Version != expected)
                    return Unavailable(MailSubscriptionLocalMetricsDisposition.OriginalChanged);
                // Syntax eligibility grants no MIME/source authority. Do not
                // turn an unsupported inert identity into false-zero activity.
                if (!ObservedMailingListIdentity.IsSupported(saved.Entry.ListId))
                    return Unavailable(MailSubscriptionLocalMetricsDisposition.ListIdentityUnavailable);
                if (!saved.SourceOriginMatchesCurrentDatabase)
                    return Unavailable(MailSubscriptionLocalMetricsDisposition.HistoricalScope);
                if (!saved.AccountCurrent)
                    return Unavailable(MailSubscriptionLocalMetricsDisposition.AccountScopeUnavailable);
                var encoding = (await ScalarAsync<string>(connection, "PRAGMA encoding;", cancellation, transaction).ConfigureAwait(false)) switch
                {
                    "UTF-8" => ProfileLogicalSqlTextEncoding.Utf8,
                    "UTF-16le" => ProfileLogicalSqlTextEncoding.Utf16LittleEndian,
                    "UTF-16be" => ProfileLogicalSqlTextEncoding.Utf16BigEndian,
                    _ => throw InvalidMailSubscriptionMetric()
                };
                var entry = saved.Entry;
                (string Name, object? Value)[] scope = [("$account", entry.AccountId),
                    ("$accountIncarnation", entry.AccountIncarnationId), ("$list", entry.ListId)];
                var account = await ReadMailSubscriptionMetricRowsAsync(connection, transaction, projection, """
                    SELECT a.is_enabled, typeof(a.is_enabled),
                        (SELECT COUNT(*) FROM messages m WHERE m.account_id COLLATE BINARY=a.id),
                        (SELECT COUNT(*) FROM messages m WHERE m.account_id COLLATE BINARY=a.id
                            AND EXISTS(SELECT 1 FROM selected_message_mime_list_evidence e
                                WHERE e.message_id COLLATE BINARY=m.id))
                    FROM accounts a WHERE a.id COLLATE BINARY=$account
                        AND a.account_incarnation_id COLLATE BINARY=$accountIncarnation LIMIT 2;
                    """, 2, static reader =>
                    {
                        if (reader.GetString(1) != "integer" || reader.GetInt64(0) is not (0 or 1)) throw InvalidMailSubscriptionMetric();
                        return (Enabled: reader.GetInt64(0) == 1, Total: MailSubscriptionMetricCount(reader, 2),
                            Known: MailSubscriptionMetricCount(reader, 3));
                    }, cancellation, scope).ConfigureAwait(false);
                if (account.Count != 1 || account[0].Known > account[0].Total) throw InvalidMailSubscriptionMetric();
                var date = $"{MailSubscriptionMetricsDateFunction}(CASE WHEN typeof(m.has_known_date)='integer' AND m.has_known_date=1 " +
                    "AND typeof(m.date_utc)='text' AND length(CAST(m.date_utc AS BLOB)) BETWEEN 1 AND 132 THEN m.date_utc ELSE NULL END)";
                var sql = "WITH matched AS (SELECT m.id,m.is_read,m.folder_id,m.account_id,v.message_id AS incarnation_message," +
                    "v.incarnation," + date + " AS utc_ticks " + MailSubscriptionMetricsRelation + ") " + """
                    SELECT COUNT(*),
                        COALESCE(SUM(CASE WHEN typeof(is_read)='integer' AND is_read=1 THEN 1 ELSE 0 END),0),
                        COALESCE(SUM(CASE WHEN typeof(is_read)='integer' AND is_read=0 THEN 1 ELSE 0 END),0),
                        COUNT(utc_ticks),MIN(utc_ticks),MAX(utc_ticks),
                        COALESCE(SUM(CASE WHEN utc_ticks BETWEEN $start30 AND $now THEN 1 ELSE 0 END),0),
                        COALESCE(SUM(CASE WHEN utc_ticks BETWEEN $start90 AND $now THEN 1 ELSE 0 END),0),
                        COALESCE(SUM(CASE WHEN utc_ticks>$now THEN 1 ELSE 0 END),0),
                        COALESCE(SUM(CASE WHEN typeof(id)='text' AND length(id) BETWEEN 1 AND 1000
                            AND length(CAST(id AS BLOB)) BETWEEN 1 AND 4000 AND instr(id,char(0))=0
                            AND typeof(incarnation_message)='text' AND incarnation_message COLLATE BINARY=id
                            AND typeof(incarnation)='text' AND length(incarnation)=32
                            AND incarnation NOT GLOB '*[^0-9a-f]*' THEN 0 ELSE 1 END),0),
                        COALESCE(SUM(CASE WHEN EXISTS(SELECT 1 FROM folders owner
                            WHERE typeof(owner.id)='text' AND typeof(folder_id)='text' AND CAST(owner.id AS BLOB)=CAST(folder_id AS BLOB)
                                AND owner.account_id COLLATE BINARY=matched.account_id)
                            THEN 0 ELSE 1 END),0)
                    FROM matched;
                    """;
                var nowTicks = now.UtcTicks;
                var aggregates = await ReadMailSubscriptionMetricRowsAsync(connection, transaction, projection, sql, 1,
                    static reader =>
                    {
                        var total = MailSubscriptionMetricCount(reader, 0); var read = MailSubscriptionMetricCount(reader, 1);
                        var unread = MailSubscriptionMetricCount(reader, 2); var dated = MailSubscriptionMetricCount(reader, 3);
                        var old = MailSubscriptionMetricDate(reader, 4); var recent = MailSubscriptionMetricDate(reader, 5);
                        var d30 = MailSubscriptionMetricCount(reader, 6); var d90 = MailSubscriptionMetricCount(reader, 7);
                        var future = MailSubscriptionMetricCount(reader, 8); var badIdentity = MailSubscriptionMetricCount(reader, 9);
                        var unresolved = MailSubscriptionMetricCount(reader, 10);
                        RequireMailSubscriptionMetricCounts(total, read, unread);
                        if (badIdentity != 0 || dated > total || d30 > d90 || d90 > dated || future > dated || checked(future + d90) > dated ||
                            unresolved > total || (dated == 0) != (old is null && recent is null) ||
                            dated > 0 && (old is null || recent is null || old.Value > recent.Value)) throw InvalidMailSubscriptionMetric();
                        return (Total: total, Read: read, Unread: unread, Dated: dated, Oldest: old, Newest: recent,
                            Days30: d30, Days90: d90, Future: future, Unresolved: unresolved);
                    }, cancellation, [.. scope, ("$now", nowTicks),
                        ("$start30", Math.Max(0, nowTicks - TimeSpan.TicksPerDay * 30L)),
                        ("$start90", Math.Max(0, nowTicks - TimeSpan.TicksPerDay * 90L))]).ConfigureAwait(false);
                if (aggregates.Count != 1 || aggregates[0].Total > account[0].Known) throw InvalidMailSubscriptionMetric();
                var value = aggregates[0];
                // Actual current folders, not the one historical SourceFolderId.
                // No GROUP_CONCAT, materialized all-message spool or cached folder counts.
                var folderRelation = "FROM folders f WHERE typeof(f.id)='text' AND f.account_id COLLATE BINARY=$account AND EXISTS(SELECT 1 " +
                    MailSubscriptionMetricsRelation + " AND typeof(m.folder_id)='text' AND CAST(m.folder_id AS BLOB)=CAST(f.id AS BLOB) AND m.account_id COLLATE BINARY=f.account_id)";
                var count = await ScalarAsync<long>(connection, "SELECT COUNT(*) " + folderRelation + ";",
                    cancellation, transaction, scope).ConfigureAwait(false);
                if (count < 0 || count > value.Total - value.Unresolved) throw InvalidMailSubscriptionMetric();
                var folderSql = $"""
                    SELECT CAST(f.id AS BLOB),typeof(f.id),length(CAST(f.id AS BLOB)),
                        CASE WHEN typeof(f.name)='text' AND length(CAST(f.name AS BLOB)) BETWEEN 0 AND $nameMaximum
                            THEN CAST(f.name AS BLOB) ELSE NULL END,
                        typeof(f.name),length(CAST(f.name AS BLOB)),
                        (SELECT COUNT(*) {MailSubscriptionMetricsRelation}
                            AND typeof(m.folder_id)='text' AND CAST(m.folder_id AS BLOB)=CAST(f.id AS BLOB)),
                        (SELECT COALESCE(SUM(CASE WHEN typeof(m.is_read)='integer' AND m.is_read=1 THEN 1 ELSE 0 END),0)
                            {MailSubscriptionMetricsRelation} AND typeof(m.folder_id)='text' AND CAST(m.folder_id AS BLOB)=CAST(f.id AS BLOB)),
                        (SELECT COALESCE(SUM(CASE WHEN typeof(m.is_read)='integer' AND m.is_read=0 THEN 1 ELSE 0 END),0)
                            {MailSubscriptionMetricsRelation} AND typeof(m.folder_id)='text' AND CAST(m.folder_id AS BLOB)=CAST(f.id AS BLOB))
                    {folderRelation} ORDER BY CAST(f.id AS BLOB) LIMIT $limit OFFSET $offset;
                    """;
                var folders = await ReadMailSubscriptionMetricRowsAsync(connection, transaction, projection, folderSql,
                    page.Limit + 1, reader =>
                    {
                        if (reader.GetString(1) != "text" || reader.GetInt64(2) is < 1 or > MailSubscriptionCatalogueStorageFormat.MaximumSourceFolderIdEncodedBytes)
                            throw InvalidMailSubscriptionMetric();
                        var idBytes = reader.GetInt64(2);
                        var nameBytes = reader.GetString(4) == "text" && !reader.IsDBNull(5) &&
                            reader.GetInt64(5) is >= 0 and <= MailSubscriptionLocalMetricsLimits.MaximumFolderNameEncodedBytes
                            ? reader.GetInt64(5) : (long?)null;
                        projection.AdmitFolderText(idBytes, nameBytes ?? 0);
                        // The BLOB transport is selected in the actual DB encoding.
                        // No GetString fallback, SQL substr or replacement equality.
                        var id = ReadMailSubscriptionMetricTextBlob(reader, 0, idBytes, encoding,
                            MailSubscriptionCatalogueStorageFormat.MaximumSourceFolderIdCharacters);
                        if (string.IsNullOrWhiteSpace(id) || id.Contains('\0')) throw InvalidMailSubscriptionMetric();
                        string? name = null; var elided = false;
                        if (nameBytes is { } count && !reader.IsDBNull(3))
                        {
                            try
                            {
                                var complete = ReadMailSubscriptionMetricTextBlob(reader, 3, count, encoding,
                                    MailSubscriptionLocalMetricsLimits.MaximumFolderNameSourceCharacters);
                                if (!complete.Contains('\0'))
                                {
                                    var end = 0; var scalars = 0;
                                    foreach (var rune in complete.EnumerateRunes())
                                    {
                                        if (scalars == MailSubscriptionLocalMetricsLimits.MaximumFolderLabelScalars) { elided = true; break; }
                                        end += rune.Utf16SequenceLength; scalars++;
                                    }
                                    name = elided ? complete[..end] : complete;
                                }
                            }
                            catch (DecoderFallbackException) { /* Explicit unavailable name; counts/identity survive. Literal U+FFFD is valid. */ }
                        }
                        var total = MailSubscriptionMetricCount(reader, 6); var read = MailSubscriptionMetricCount(reader, 7);
                        var unread = MailSubscriptionMetricCount(reader, 8);
                        RequireMailSubscriptionMetricCounts(total, read, unread);
                        if (total == 0 || total > value.Total) throw InvalidMailSubscriptionMetric();
                        return new MailSubscriptionFolderMetrics(id, name, elided,
                            total, read, unread, checked(total - read - unread));
                    }, cancellation, [.. scope, ("$nameMaximum", MailSubscriptionLocalMetricsLimits.MaximumFolderNameEncodedBytes),
                        ("$limit", page.Limit + 1), ("$offset", page.Offset)]).ConfigureAwait(false);
                var expectedRows = (int)Math.Min((long)page.Limit + 1, Math.Max(0, count - page.Offset));
                if (folders.Count != expectedRows) throw InvalidMailSubscriptionMetric();
                var more = folders.Count > page.Limit;
                if (more) folders.RemoveAt(folders.Count - 1);
                var metrics = new MailSubscriptionLocalMetrics(account[0].Enabled, value.Total, value.Read, value.Unread,
                    checked(value.Total - value.Read - value.Unread), value.Dated, checked(value.Total - value.Dated),
                    value.Oldest, value.Newest, value.Days30, value.Days90, value.Future, value.Unresolved,
                    account[0].Total, account[0].Known, checked(account[0].Total - account[0].Known));
                return new MailSubscriptionLocalMetricsObservation(MailSubscriptionLocalMetricsDisposition.CompleteLocalSnapshot,
                    expected, now, metrics, new PageResult<MailSubscriptionFolderMetrics>(Array.AsReadOnly(folders.ToArray()),
                        page.Offset, page.Limit, count, more));
            }
            catch { projection.ThrowIfFailed(); throw; }
        }, token, projection.Register);
    }

    private sealed class MailSubscriptionMetricsProjection(CancellationToken token)
    {
        private readonly OperationLocalExceptionKeeper first = new();
        private long folderTextBytes;
        internal Exception? FirstFailure => first.FirstFailure;
        internal void ThrowIfFailed()
        { if (first.FirstFailure is { } error) ExceptionDispatchInfo.Capture(error).Throw(); }
        internal void CheckReadStep() { ThrowIfFailed(); token.ThrowIfCancellationRequested(); }
        internal void Register(SqliteConnection connection) => connection.CreateFunction<string?, long?>(
            MailSubscriptionMetricsDateFunction, raw =>
            {
                try
                {
                    ThrowIfFailed(); token.ThrowIfCancellationRequested();
                    return MailSubscriptionCatalogueStorageFormat.TryParseStoredInstant(raw, out var value) ? value.UtcTicks : null;
                }
                catch (Exception error)
                { var original = first.RetainFirst(error); ProfileMutationDomain.RecordCurrentBodyFailure(original); throw; }
            }, isDeterministic: true);
        internal void AdmitFolderText(long idBytes, long labelBytes)
        {
            // Actual encoded field-count admission. This is not a managed/native
            // allocator reservation or a theorem about SQLite planner memory.
            folderTextBytes = checked(folderTextBytes + 2 * checked(idBytes + labelBytes));
            if (folderTextBytes > MailSubscriptionLocalMetricsLimits.MaximumRetainedProjectionAllowanceBytes)
                throw InvalidMailSubscriptionMetric();
        }
    }

    private static Task<List<T>> ReadMailSubscriptionMetricRowsAsync<T>(SqliteConnection connection,
        SqliteTransaction transaction, MailSubscriptionMetricsProjection projection, string sql, int maximumRows,
        Func<SqliteDataReader,T> capture, CancellationToken token, params (string Name, object? Value)[] values)
    {
        if (maximumRows is < 1 or > MailSubscriptionLocalMetricsLimits.MaximumFolderPageSize + 1)
            throw new ArgumentOutOfRangeException(nameof(maximumRows));
        return ReadLocalProfileRowsAsync(connection, transaction, sql, capture, maximumRows, token, values,
            projection.CheckReadStep, () => projection.FirstFailure,
            "The complete original local metrics read exceeded its admitted window.");
    }

    private static string ReadMailSubscriptionMetricTextBlob(SqliteDataReader reader, int ordinal,
        long expectedBytes, ProfileLogicalSqlTextEncoding encoding, int maximumCharacters)
    {
        if (expectedBytes < 0 || expectedBytes > MailSubscriptionCatalogueStorageFormat.MaximumSourceFolderIdEncodedBytes ||
            reader.IsDBNull(ordinal) || reader.GetFieldType(ordinal) != typeof(byte[])) throw InvalidMailSubscriptionMetric();
        // Same-row SQL type/native-length/cap admission precedes this direct
        // BLOB array factory. Computed columns must not use GetBytes/GetStream
        // origin-table metadata; strict char admission precedes string factories.
        var bytes = reader.GetFieldValue<byte[]>(ordinal);
        try
        {
            if (bytes.LongLength != expectedBytes) throw InvalidMailSubscriptionMetric();
            return DecodeLocalProfileStoredText(bytes, encoding, maximumCharacters);
        }
        finally { Array.Clear(bytes); } // Clear captured bytes; do not claim GC reclamation.
    }

    private static long MailSubscriptionMetricCount(SqliteDataReader reader, int ordinal)
    {
        var value = reader.GetInt64(ordinal);
        if (value < 0) throw InvalidMailSubscriptionMetric();
        return value;
    }
    private static DateTimeOffset? MailSubscriptionMetricDate(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        var ticks = reader.GetInt64(ordinal);
        if (ticks < DateTimeOffset.MinValue.UtcTicks || ticks > DateTimeOffset.MaxValue.UtcTicks) throw InvalidMailSubscriptionMetric();
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }
    private static void RequireMailSubscriptionMetricCounts(long total, long read, long unread)
    { if (read > total || unread > total || checked(read + unread) > total) throw InvalidMailSubscriptionMetric(); }
    private static InvalidDataException InvalidMailSubscriptionMetric() =>
        new("The complete original local Mail Subscriptions observation is unavailable. Preserve the database and refresh.");
}
