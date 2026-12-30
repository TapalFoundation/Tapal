using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private const int MaximumLocalArchiveAttachmentBytes = 64 * 1024 * 1024;
    private readonly object localArchiveReadGate = new();
    private LocalArchiveReadOwner?[]? localArchiveReads;

    private static bool IsBoundedArchiveText(string? value, bool allowNull = false) =>
        value is null ? allowNull : value.Length is > 0 and <= 16384 &&
            Encoding.UTF8.GetByteCount(value) <= 16384 && !value.Any(char.IsControl);

    private static bool IsArchiveAttachment(AttachmentMetadata value) =>
        IsBoundedArchiveText(value.Id) && IsBoundedArchiveText(value.StorageKey) &&
        IsBoundedArchiveText(value.FileName) && IsBoundedArchiveText(value.ContentType) &&
        IsAttachmentSourceHash(value.ContentHash) && LocalArchiveGeneration.IsCanonical(value.AttachmentRowIncarnationToken) &&
        value.SizeBytes is >= 0 and <= MaximumLocalArchiveAttachmentBytes &&
        (value.MimeMetadata is null ||
            IsBoundedArchiveText(value.MimeMetadata.ContentId, true) && IsBoundedArchiveText(value.MimeMetadata.Disposition, true));

    private static bool IsArchiveSource(LocalArchiveMessageSource source) =>
        IsBoundedArchiveText(source.AccountId) && IsBoundedArchiveText(source.MessageId) &&
        IsBoundedArchiveText(source.FolderId) && LocalArchiveGeneration.IsCanonical(source.MessageGeneration) &&
        IsBoundedArchiveText(source.RawStorageKey, true) && source.Attachments.Count <= 64 &&
        source.Attachments.All(IsArchiveAttachment) &&
        !LegacySampleMailboxIdentity.IsReservedAccountId(source.AccountId);

    // The account predicates require physical NULL, not a projected malformed
    // lifetime. Message, folder, generation and raw key share this statement.
    private const string LocalArchiveCohortSql = """
        SELECT COUNT(*) FROM accounts AS account
        JOIN messages AS message ON message.account_id COLLATE BINARY = account.id
        JOIN folders AS folder ON folder.id COLLATE BINARY = message.folder_id
          AND folder.account_id COLLATE BINARY = account.id
        JOIN message_row_incarnations AS incarnation ON incarnation.message_id COLLATE BINARY = message.id
        WHERE typeof(account.id)='text' AND account.id COLLATE BINARY=$account
          AND typeof(account.provider_kind)='text'
          AND account.provider_kind COLLATE BINARY IN ('AppleMailImport','ThunderbirdImport','Maildir')
          AND typeof(account.is_enabled)='integer' AND account.is_enabled=0
          AND account.account_incarnation_id IS NULL
          AND typeof(message.id)='text' AND message.id COLLATE BINARY=$message
          AND typeof(message.account_id)='text' AND message.account_id COLLATE BINARY=$account
          AND typeof(message.folder_id)='text' AND message.folder_id COLLATE BINARY=$folder
          AND typeof(folder.id)='text' AND folder.id COLLATE BINARY=$folder
          AND typeof(folder.account_id)='text' AND folder.account_id COLLATE BINARY=$account
          AND typeof(incarnation.message_id)='text' AND incarnation.message_id COLLATE BINARY=$message
          AND typeof(incarnation.incarnation)='text' AND incarnation.incarnation COLLATE BINARY=$generation
          AND (($raw IS NULL AND message.raw_mime_storage_key IS NULL) OR
            (typeof(message.raw_mime_storage_key)='text'
             AND length(CAST(message.raw_mime_storage_key AS BLOB)) BETWEEN 1 AND 16384
             AND message.raw_mime_storage_key COLLATE BINARY=$raw));
        """;

    private const string LocalArchiveAttachmentSql = """
        SELECT COUNT(*) FROM attachments AS attachment
        JOIN attachment_row_incarnations AS incarnation ON incarnation.attachment_id COLLATE BINARY=attachment.id
        WHERE typeof(attachment.id)='text' AND attachment.id COLLATE BINARY=$attachment
          AND typeof(attachment.message_id)='text' AND attachment.message_id COLLATE BINARY=$message
          AND typeof(incarnation.attachment_id)='text' AND incarnation.attachment_id COLLATE BINARY=$attachment
          AND typeof(incarnation.incarnation)='text' AND incarnation.incarnation COLLATE BINARY=$attachmentGeneration
          AND typeof(attachment.storage_key)='text'
          AND length(CAST(attachment.storage_key AS BLOB)) BETWEEN 1 AND 16384
          AND attachment.storage_key COLLATE BINARY=$key
          AND typeof(attachment.content_hash)='text' AND length(CAST(attachment.content_hash AS BLOB))=64
          AND attachment.content_hash COLLATE BINARY=$hash
          AND typeof(attachment.size_bytes)='integer' AND attachment.size_bytes=$size
          AND typeof(attachment.file_name)='text' AND attachment.file_name COLLATE BINARY=$name
          AND typeof(attachment.content_type)='text' AND attachment.content_type COLLATE BINARY=$type
          AND typeof(attachment.mime_metadata_known)='integer' AND attachment.mime_metadata_known=$mimeKnown
          AND (($mimeKnown=0) OR
              ((attachment.content_id IS NULL AND $contentId IS NULL) OR
                (typeof(attachment.content_id)='text' AND attachment.content_id COLLATE BINARY=$contentId))
              AND ((attachment.disposition IS NULL AND $disposition IS NULL) OR
                (typeof(attachment.disposition)='text' AND attachment.disposition COLLATE BINARY=$disposition)));
        """;

    private static (string Name, object? Value)[] ArchiveCohortParameters(LocalArchiveMessageSource source) =>
        [("$account", source.AccountId), ("$message", source.MessageId), ("$folder", source.FolderId),
         ("$generation", source.MessageGeneration), ("$raw", source.RawStorageKey)];

    private static (string Name, object? Value)[] ArchiveAttachmentParameters(LocalArchiveMessageSource source,
        AttachmentMetadata value) =>
        [("$attachment", value.Id), ("$message", source.MessageId), ("$attachmentGeneration", value.AttachmentRowIncarnationToken),
         ("$key", value.StorageKey), ("$hash", value.ContentHash), ("$size", value.SizeBytes),
         ("$name", value.FileName), ("$type", value.ContentType), ("$mimeKnown", value.MimeMetadata is null ? 0 : 1),
         ("$contentId", value.MimeMetadata?.ContentId), ("$disposition", value.MimeMetadata?.Disposition)];

    private static async Task<LocalArchiveMessageSource?> ObserveLocalArchiveSourceAsync(SqliteConnection connection,
        SqliteTransaction transaction, MailMessage message, string generation, string? rawKey, CancellationToken token)
    {
        if (message.Attachments.Count > 64) return null;
        var source = new LocalArchiveMessageSource(message.Summary.AccountId, message.Summary.Id,
            message.Summary.FolderId, generation, rawKey, message.Attachments);
        if (!IsArchiveSource(source)) return null;
        if (await ScalarAsync<long>(connection, LocalArchiveCohortSql, token, transaction,
                ArchiveCohortParameters(source)) != 1) return null;
        foreach (var attachment in source.Attachments)
            if (await ScalarAsync<long>(connection, LocalArchiveAttachmentSql, token, transaction,
                    ArchiveAttachmentParameters(source, attachment)) != 1) return null;
        return source;
    }

    public async Task<byte[]?> ReadLocalArchiveAttachmentAsync(LocalArchiveMessageSource source,
        AttachmentMetadata captured, int maximumBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(captured);
        if (maximumBytes is <= 0 or > MaximumLocalArchiveAttachmentBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        if (!initialized || !IsArchiveSource(source) || !source.MatchesAttachment(captured) ||
            captured.SizeBytes > maximumBytes) return null;
        var owner = LocalArchiveReadOwner.Reserve(this, source, captured, maximumBytes);
        Exception? first = null; byte[]? result = null;
        try { result = await owner.ReadAttachmentAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception failure) { first = failure; owner.RecordBody(failure); }
        try { await owner.DisposeAsync().ConfigureAwait(false); }
        catch (Exception failure) { first ??= failure; }
        if (first is not null)
        {
            if (result is not null) CryptographicOperations.ZeroMemory(result);
            ExceptionDispatchInfo.Capture(first).Throw();
        }
        owner.TransferCompletedOutput(result);
        return result;
    }

    public async Task<LocalArchiveRawMimeRead?> PrepareLocalArchiveRawMimeReadAsync(
        LocalArchiveMessageSource source, string rawPointerWitness, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!initialized || !IsArchiveSource(source) || source.RawStorageKey is null ||
            !IsValidSelectedRawPointerWitness(rawPointerWitness) ||
            !string.Equals(FingerprintSelectedRawPointer(source.RawStorageKey), rawPointerWitness, StringComparison.Ordinal))
            return null;
        var owner = LocalArchiveReadOwner.Reserve(this, source, null, SelectedOriginalRawMimeLimits.MaximumArtifactBytes);
        Exception? first = null;
        try
        {
            if (await owner.PrepareAsync(cancellationToken).ConfigureAwait(false))
            {
                owner.ReserveOwnership(1024, 16);
                return new LocalArchiveRawMimeRead(owner.CopyRawAsync, owner.DisposeAsync);
            }
        }
        catch (Exception failure) { first = failure; owner.RecordBody(failure); }
        try { await owner.DisposeAsync().ConfigureAwait(false); } catch (Exception failure) { first ??= failure; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return null;
    }

    // Allocation credit alone grants no selected source. This private issuer
    // binds the actual store and once-only registered producers; every SQL
    // observation rechecks the original physical NULL/local cohort.
    internal sealed class LocalArchiveReadOwner : IAsyncDisposable
    {
        private readonly SqliteLocalMailStore store;
        private readonly LocalArchiveMessageSource source;
        private readonly AttachmentMetadata? attachment;
        private readonly int maximumBytes;
        private readonly ArchiveAllocationBudget budget;
        private readonly object gate = new();
        private static readonly AsyncLocal<ArchiveReadFrame?> current = new();
        internal readonly ProfilePhysicalResourceLoan Physical;
        private ProfileOwnedDatabaseLease? lease;
        private Task<ProfileOwnedDatabaseLease>? leaseProducer;
        private ProfilePhysicalResourceScope<SqliteConnection>? connectionScope;
        private ProfilePhysicalResourceLoan? parentPhysical;
        private SqliteConnection? connection;
        private ProfileSecretRead.MutableKeyReceiver? databaseKey;
        private Task<bool>? preparation;
        private Task<byte[]?>? attachmentProducer;
        private Task? copyProducer, close;
        private Exception? firstBody, firstRetirement;
        private bool prepared;
        private byte[]? output;

        private LocalArchiveReadOwner(SqliteLocalMailStore store, LocalArchiveMessageSource source,
            AttachmentMetadata? attachment, int maximumBytes, ArchiveAllocationBudget budget)
        {
            this.store = store; this.source = source; this.attachment = attachment;
            this.maximumBytes = maximumBytes; this.budget = budget;
            Physical = new(RecordRetirement);
        }
        internal static LocalArchiveReadOwner Reserve(SqliteLocalMailStore store, LocalArchiveMessageSource source,
            AttachmentMetadata? attachment, int maximumBytes)
        {
            if (!store.initialized || !IsArchiveSource(source) ||
                store.options.DatabasePath.Length is < 1 or > 32760 ||
                store.options.BlobRoot.Length is < 1 or > 32760 ||
                store.options.EncryptionKeyName.Length is < 1 or > 16384) throw Held();
            var credit = new ArchiveAllocationBudget();
            credit.Reserve(checked(32768L + 8L * (store.options.DatabasePath.Length + store.options.BlobRoot.Length +
                store.options.EncryptionKeyName.Length) + 4L * 16384L), 1024);
            // The exact attachment array or full raw destination capacity is
            // held before any key, input, SQL or destination factory starts.
            credit.ReserveOutput(attachment?.SizeBytes ?? maximumBytes);
            lock (store.localArchiveReadGate)
            {
                store.localArchiveReads ??= new LocalArchiveReadOwner?[8];
                for (var i = 0; i < store.localArchiveReads.Length; ++i)
                    if (store.localArchiveReads[i] is null)
                    {
                        var actual = new LocalArchiveReadOwner(store, source, attachment, maximumBytes, credit);
                        store.localArchiveReads[i] = actual; return actual;
                    }
                throw Held();
            }
        }
        internal void RequireCurrent(SqliteLocalMailStore exact)
        {
            if (!ReferenceEquals(store, exact) || current.Value is not { Live: true } frame ||
                !ReferenceEquals(frame.Owner, this) || close is not null ||
                !store.initialized || !IsArchiveSource(source)) throw Held();
            lock (store.localArchiveReadGate)
                if (store.localArchiveReads is null || !store.localArchiveReads.Any(actual => ReferenceEquals(actual, this))) throw Held();
        }
        internal void RequireBlob(Blob.AttachmentBlobStore exact)
        { RequireCurrent(store); if (!ReferenceEquals(store.blobStore, exact)) throw Held(); }
        internal void ReserveOwnership(long bytes, int references) => budget.Reserve(bytes, references);
        internal PlatformHistoricalKeyInputBudget ReserveKeyBudget(ISecretStore actualStore, string exactName)
        {
            RequireCurrent(store);
            if (exactName.Length is < 1 or > 16384) throw Held();
            budget.Reserve(1024, 16);
            var provider = new ArchiveProviderBudget(budget);
            return new(actualStore, exactName, provider.Reserve);
        }
        internal void RecordBody(Exception failure)
        { firstBody ??= failure; try { lease?.RecordBodyFailure(failure); } catch (Exception) { } }
        internal void RecordRetirement(Exception failure)
        { firstRetirement ??= failure; try { lease?.RecordRetirementFailure(failure); } catch (Exception) { } }
        internal void RequireRetirement() { if (Physical.FirstRetirementFailure is { } failure) ExceptionDispatchInfo.Capture(failure).Throw(); }

        internal Task<bool> PrepareAsync(CancellationToken token)
        {
            TaskCompletionSource start;
            lock (gate)
            {
                if (preparation is not null || close is not null) throw Held();
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                preparation = PrepareCoreAsync(start.Task, token);
            }
            start.TrySetResult(); return preparation;
        }
        private async Task<bool> PrepareCoreAsync(Task start, CancellationToken token)
        {
            await start.ConfigureAwait(false); var frame = new ArchiveReadFrame(this, current.Value); current.Value = frame;
            try
            {
                RequireCurrent(store); token.ThrowIfCancellationRequested();
                budget.Reserve(1048576, 8192);
                // This exact slot/producer is registered before the existing-only
                // lease factory. No lock, directory, migration or replacement.
                leaseProducer = store.AcquireExistingOperationLeaseAsync(token);
                lease = await leaseProducer.ConfigureAwait(false);
                return await lease.RunRetainedAsync(async () =>
                {
                    using var execution = lease.EnterExecution();
                    // The real existing execution supplies this parent loan.
                    // No synthetic mutation ambient or participant is issued.
                    parentPhysical = GetActualProfileSqlPhysicalLoan(typeof(SqliteConnection));
                    parentPhysical?.Retain(Physical);
                    connection = await store.OpenRetentionPreviewConnectionAsync(token, this).ConfigureAwait(false);
                    prepared = await MatchesAsync(token).ConfigureAwait(false); return prepared;
                }, token).ConfigureAwait(false);
            }
            catch (Exception failure) { RecordBody(failure); throw; }
            finally { frame.Live = false; current.Value = frame.Parent; }
        }
        internal async Task<SqliteConnection> OpenPreviewConnectionAsync(CancellationToken token)
        {
            RequireCurrent(store);
            if (lease is null || connectionScope is not null || !File.Exists(store.options.DatabasePath)) throw Held();
            string? renderedKey = null;
            if (store.options.EncryptAtRest)
            {
                var actualStore = store.secretStore ?? throw Held();
                var inputBudget = ReserveKeyBudget(actualStore, store.options.EncryptionKeyName);
                budget.Reserve(16384, 256);
                databaseKey = new(actualStore, store.options.EncryptionKeyName, inputBudget, Physical,
                    ReserveOwnership, RecordBody, RecordRetirement, 1048576);
                await databaseKey.ProduceAsync(token).ConfigureAwait(false);
                var bytes = databaseKey.Bytes;
                // Original SQLCipher password spelling/escaping. These temporary
                // SDK strings are charged including worst quote overlap and are
                // never adopted into the long-lived derived key cache.
                budget.Reserve(checked(8192L + 16L * bytes.Length), 64);
                renderedKey = Encoding.UTF8.GetString(bytes);
            }
            budget.Reserve(1048576, 8192);
            SqliteRuntime.Initialize();
            connectionScope = ProfilePhysicalResourceScope<SqliteConnection>.Create(() => new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = store.options.DatabasePath,
                    Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString()), Physical);
            var actual = connectionScope.Value; connection = actual;
            await actual.OpenAsync(token).ConfigureAwait(false);
            if (renderedKey is not null)
            {
                await ExecuteAsync($"PRAGMA key = '{EscapePragmaString(renderedKey)}';", token).ConfigureAwait(false);
                if (await ScalarAsync("PRAGMA cipher_version;", [], token).ConfigureAwait(false) is not string version ||
                    string.IsNullOrWhiteSpace(version)) throw Held();
            }
            await ExecuteAsync("PRAGMA query_only = ON;", token).ConfigureAwait(false);
            return actual;
        }
        private async Task ExecuteAsync(string sql, CancellationToken token)
        {
            budget.Reserve(1048576, 8192);
            await using var command = ProfilePhysicalResourceScope<SqliteCommand>.Create(() =>
                new SqliteCommand(sql, connection!), Physical);
            try { await command.Value.ExecuteNonQueryAsync(token).ConfigureAwait(false); }
            catch (Exception failure) { RecordBody(failure); command.RecordBodyFailure(failure); throw; }
        }
        private async Task<object?> ScalarAsync(string sql, (string Name, object? Value)[] parameters, CancellationToken token)
        {
            budget.Reserve(1048576, 8192);
            await using var command = ProfilePhysicalResourceScope<SqliteCommand>.Create(() =>
                new SqliteCommand(sql, connection!), Physical);
            try
            {
                foreach (var parameter in parameters) command.Value.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
                return await command.Value.ExecuteScalarAsync(token).ConfigureAwait(false);
            }
            catch (Exception failure) { RecordBody(failure); command.RecordBodyFailure(failure); throw; }
        }
        private async Task<bool> MatchesAsync(CancellationToken token)
        {
            RequireCurrent(store); budget.Reserve(65536, 256);
            var parameters = ArchiveCohortParameters(source);
            var sql = LocalArchiveCohortSql;
            if (attachment is not null)
            {
                // Both selected tuples belong to one statement's SQL snapshot.
                sql = $"SELECT (({LocalArchiveCohortSql.TrimEnd().TrimEnd(';')})=1 AND " +
                    $"({LocalArchiveAttachmentSql.TrimEnd().TrimEnd(';')})=1);";
                parameters = parameters.Concat(ArchiveAttachmentParameters(source, attachment)
                    .Where(static pair => pair.Name != "$message")).ToArray();
            }
            return await ScalarAsync(sql, parameters, token).ConfigureAwait(false) is long count && count == 1;
        }
        internal Task<byte[]?> ReadAttachmentAsync(CancellationToken token)
        {
            TaskCompletionSource start;
            lock (gate)
            {
                if (attachmentProducer is not null || close is not null || attachment is null) throw Held();
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                attachmentProducer = ReadAttachmentCoreAsync(start.Task, token);
            }
            start.TrySetResult(); return attachmentProducer;
        }
        private async Task<byte[]?> ReadAttachmentCoreAsync(Task start, CancellationToken token)
        {
            await start.ConfigureAwait(false);
            if (attachment is null) throw Held();
            if (!await PrepareAsync(token).ConfigureAwait(false)) return null;
            var frame = new ArchiveReadFrame(this, current.Value); current.Value = frame;
            try
            {
                RequireCurrent(store); budget.Reserve(4096, 64);
                budget.RequireOutput(attachment.SizeBytes);
                output = new byte[checked((int)attachment.SizeBytes)];
                using var destination = new ExactArchiveByteDestination(output);
                await CopyRegisteredAsync(destination, token).ConfigureAwait(false);
                if (destination.Written != output.Length) throw Held();
                budget.Reserve(8192, 128);
                using var hashScope = ProfilePhysicalResourceScope<IncrementalHash>.Create(
                    () => IncrementalHash.CreateHash(HashAlgorithmName.SHA256), Physical);
                try
                {
                    hashScope.Value.AppendData(output);
                    var digest = hashScope.Value.GetHashAndReset();
                    try
                    {
                        if (!string.Equals(Convert.ToHexString(digest), attachment.ContentHash, StringComparison.OrdinalIgnoreCase)) throw Held();
                    }
                    finally { CryptographicOperations.ZeroMemory(digest); }
                }
                catch (Exception failure) { RecordBody(failure); hashScope.RecordBodyFailure(failure); throw; }
                return output;
            }
            catch (Exception failure) { RecordBody(failure); throw; }
            finally { frame.Live = false; current.Value = frame.Parent; }
        }
        internal Task<long> CopyRawAsync(Stream destination, CancellationToken token)
        {
            if (attachment is not null || destination is null || !destination.CanWrite) throw Held();
            return CopyRegisteredAsync(destination, token);
        }
        private Task<long> CopyRegisteredAsync(Stream destination, CancellationToken token)
        {
            TaskCompletionSource start; Task<long> actual;
            lock (gate)
            {
                if (!prepared || preparation is not { IsCompletedSuccessfully: true } || copyProducer is not null || close is not null) throw Held();
                budget.RequireOutput(attachment?.SizeBytes ?? maximumBytes);
                budget.Reserve(8192, 128);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = CopyCoreAsync(start.Task, destination, token); copyProducer = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<long> CopyCoreAsync(Task start, Stream destination, CancellationToken token)
        {
            await start.ConfigureAwait(false); var frame = new ArchiveReadFrame(this, current.Value); current.Value = frame;
            try
            {
                RequireCurrent(store);
                return await lease!.RunRetainedAsync(async () =>
                {
                    using var execution = lease.EnterExecution();
                    if (!await MatchesAsync(token).ConfigureAwait(false)) throw Held();
                    var written = await store.blobStore.CopyLocalArchiveAssetAsync(attachment?.StorageKey ?? source.RawStorageKey!,
                        destination, attachment is null ? maximumBytes : checked((int)attachment.SizeBytes), this, token).ConfigureAwait(false);
                    RequireRetirement();
                    if (!await MatchesAsync(token).ConfigureAwait(false)) throw Held();
                    return written;
                }, token).ConfigureAwait(false);
            }
            catch (Exception failure) { RecordBody(failure); throw; }
            finally { frame.Live = false; current.Value = frame.Parent; }
        }
        public ValueTask DisposeAsync()
        {
            for (var frame = current.Value; frame is not null; frame = frame.Parent)
                if (frame.Live && ReferenceEquals(frame.Owner, this)) throw Held();
            TaskCompletionSource start;
            lock (gate)
            {
                if (close is not null) return new(close);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously); close = CloseAsync(start.Task);
            }
            start.TrySetResult(); return new(close);
        }
        private async Task CloseAsync(Task start)
        {
            await start.ConfigureAwait(false);
            try
            {
                if (preparation is { } prep) try { await prep.ConfigureAwait(false); } catch (Exception) { }
                if (attachmentProducer is { } attachmentTask) try { await attachmentTask.ConfigureAwait(false); } catch (Exception) { }
                if (copyProducer is { } copy) try { await copy.ConfigureAwait(false); } catch (Exception) { }
                if (lease is null && leaseProducer is { IsCompletedSuccessfully: true } actualLease) lease = actualLease.Result;
                await Physical.DisposeAsync().ConfigureAwait(false); RequireRetirement();
                if (parentPhysical is { } parent) await parent.RetireAsync(Physical).ConfigureAwait(false);
                if (firstRetirement is not null) ExceptionDispatchInfo.Capture(firstRetirement).Throw();
                if (databaseKey is { } key) await key.DisposeAsync().ConfigureAwait(false);
                if (firstBody is not null && output is { } bytes)
                { CryptographicOperations.ZeroMemory(bytes); output = null; }
                if (lease is { } actual) await actual.DisposeAsync().ConfigureAwait(false);
                lease = null; leaseProducer = null; connection = null; connectionScope = null;
                databaseKey = null; parentPhysical = null; preparation = null;
                attachmentProducer = null; copyProducer = null; budget.Retire();
                lock (store.localArchiveReadGate)
                    for (var i = 0; i < store.localArchiveReads!.Length; ++i)
                        if (ReferenceEquals(store.localArchiveReads[i], this)) store.localArchiveReads[i] = null;
            }
            catch (Exception failure) { RecordRetirement(failure); ExceptionDispatchInfo.Capture(firstRetirement!).Throw(); }
        }
        internal void TransferCompletedOutput(byte[]? exact)
        {
            if (close is not { IsCompletedSuccessfully: true } || !ReferenceEquals(output, exact)) throw Held();
            output = null;
        }
        private static InvalidOperationException Held() => new("The original local archive source or its bounded ownership is held.");
        private sealed class ArchiveReadFrame(LocalArchiveReadOwner owner, ArchiveReadFrame? parent)
        { internal readonly LocalArchiveReadOwner Owner = owner;
          internal readonly ArchiveReadFrame? Parent = parent; internal bool Live = true; }
    }

    private sealed class ArchiveAllocationBudget
    {
        private long bytes;
        private long outputBytes;
        private int references, providerReads;
        private bool retired, outputReserved;
        private readonly object gate = new();
        internal void Reserve(long requestedBytes, int requestedReferences)
        {
            lock (gate)
            {
                if (retired || requestedBytes < 0 || requestedReferences < 0 ||
                    requestedBytes > 67108864L - bytes || requestedReferences > 1048576 - references)
                    throw new InvalidOperationException("The local archive ownership capacity is exhausted.");
                bytes = checked(bytes + requestedBytes); references = checked(references + requestedReferences);
            }
        }
        internal void ReserveOutput(long length)
        {
            lock (gate)
            {
                if (retired || outputReserved || length is < 0 or > 268435456)
                    throw new InvalidOperationException("The local archive output capacity is invalid.");
                outputBytes = length; outputReserved = true;
            }
        }
        internal void ReserveProvider()
        { lock (gate) if (retired || ++providerReads > 2) throw new InvalidOperationException("The local archive key-read capacity is exhausted."); }
        internal void Retire() { lock (gate) { retired = true; outputBytes = 0; } }
        internal void RequireOutput(long length)
        {
            lock (gate)
                if (retired || !outputReserved || length < 0 || length > outputBytes)
                    throw new InvalidOperationException("The actual archive destination has no retained capacity.");
        }
    }
    private sealed class ArchiveProviderBudget
    {
        private readonly ArchiveAllocationBudget owner;
        private long bytes;
        private int references;
        private readonly object gate = new();
        internal ArchiveProviderBudget(ArchiveAllocationBudget owner) { this.owner = owner; owner.ReserveProvider(); }
        internal void Reserve(long requestedBytes, int requestedReferences)
        {
            lock (gate)
            {
            if (requestedBytes < 0 || requestedReferences < 0 || requestedBytes > 8388608L - bytes ||
                requestedReferences > 32768 - references) throw new InvalidOperationException("The existing key provider capacity is exhausted.");
            owner.Reserve(requestedBytes, requestedReferences);
            bytes = checked(bytes + requestedBytes); references = checked(references + requestedReferences);
            }
        }
    }
    private sealed class ExactArchiveByteDestination(byte[] actual) : Stream
    {
        internal int Written { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Written;
        public override long Position { get => Written; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > actual.Length - Written) throw new InvalidDataException("The local archive attachment exceeds its exact size.");
            buffer.CopyTo(actual.AsSpan(Written)); Written += buffer.Length;
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); Write(buffer.Span); return ValueTask.CompletedTask; }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
