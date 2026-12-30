namespace Tapal.Core.Contracts;

// Historical closed data only. Neither parsing nor a completed table issues a
// source lease, relationship mapping, Prepared artifact or restore permission.
public enum ProfileTransferSqlTableArchiveRecordKind : byte { SqlRow = 1, QueuedRow = 2 }
public sealed record ProfileTransferSqlTableArchiveHeader(string TableName,
    string SourceSchemaSha256, int SourceCatalog, ProfileTransferSqlTableArchiveRecordKind RecordKind)
{
    // A declared portable grammar, independent of the unchanged physical SQL catalogue.
    public bool UsesTrackedSendSyntax { get; init; }
}
public sealed record ProfileTransferSqlTableArchiveSummary(ProfileTransferSqlTableArchiveHeader Header,
    long EmittedRows, long EmittedPages, long CanonicalRecordBytes, long EncodedBytes,
    ProfileTransferSqlTableObservation SourceObservation);

/// <summary>One borrowed decoded record. Its actual projection remains owned by
/// the caller through every awaited consumer; this object cannot retire it.</summary>
public sealed class ProfileTransferSqlTableArchiveRecord
{
    internal ProfileTransferSqlTableArchiveRecord(ProfileTransferSqlArchiveRow? row,
        ProfileTransferQueuedArchiveEntry? queued, ProfileTransferSqlTableArchiveSummary? terminal)
    { SqlRow = row; QueuedRow = queued; Terminal = terminal; }
    public ProfileTransferSqlArchiveRow? SqlRow { get; }
    public ProfileTransferQueuedArchiveEntry? QueuedRow { get; }
    public ProfileTransferSqlTableArchiveSummary? Terminal { get; }
}
