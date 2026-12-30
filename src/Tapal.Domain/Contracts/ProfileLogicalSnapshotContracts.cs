namespace Tapal.Core.Contracts;

/// <summary>Mail SQL observations only. No instance is an export/profile/continuity receipt or a live owner.</summary>
public static class ProfileLogicalSqlLimits
{
    public const int LegacyMaximumTables = 128;
    public const int MaximumTables = 129;
    public static int MaximumTablesForCatalog(int? sourceCatalog) => Tapal.Core.Domain.StopRetentionAndVcardOriginFormat.IsSourceCatalog(sourceCatalog) ? Tapal.Core.Domain.StopRetentionAndVcardOriginFormat.SelectedTableCount : Tapal.Core.Domain.MailSubscriptionCurrentActionsFormat.IsSourceCatalog(sourceCatalog) ? Tapal.Core.Domain.MailCleaningCohortStorageFormat.SelectedTableCount : Tapal.Core.Domain.MailCleaningCohortStorageFormat.IsSourceCatalog(sourceCatalog) ? Tapal.Core.Domain.MailCleaningCohortStorageFormat.SelectedTableCount : (sourceCatalog is 118 or 119 || Tapal.Core.Domain.MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(sourceCatalog)) ? Tapal.Core.Domain.MailFutureRoutingLedgerStorageFormat.SelectedTableCount : sourceCatalog is 116 or 117 ? MaximumTables : LegacyMaximumTables;
    public const int MaximumColumns = 256;
    public const int MaximumRowsPerPage = 512;
    public const long MaximumRows = 10_000_000;
    public const int MaximumScalarBytes = 64 * 1024 * 1024;
    public const int MaximumPageBytes = 64 * 1024 * 1024;
    public const long MaximumAggregateBytes = 1024L * 1024 * 1024;
    public const int MaximumSectionBytes = 1024 * 1024;
}

public enum ProfileLogicalSqlReadState { Unobserved = 0, Unavailable = 1, Incomplete = 2, Complete = 3 }
public enum ProfileLogicalSqlFault { Ownership = 0, Schema = 1, UnsupportedCatalog = 2, Corrupt = 3, Capacity = 4, Read = 5, Cancelled = 6, Consumer = 7 }
public enum ProfileLogicalSqlCellKind { Null = 0, Integer = 1, Real = 2, TextBytes = 3, Blob = 4 }
public enum ProfileLogicalSqlTableClass { Persisted = 0, DerivedCountOnly = 1 }
public enum ProfileLogicalSqlTextEncoding { Utf8 = 0, Utf16LittleEndian = 1, Utf16BigEndian = 2 }
[Flags]
public enum ProfileLogicalSqlReferenceKind { None = 0, ForeignRow = 1, DirectBlobKey = 2, SerializedOrInlineCarrier = 4, InertPathOrProviderRoute = 8 }

/// <summary>Raw SQLite TEXT is stored as exact bytes, validated in its observed encoding, and distinguished from a blob or NULL.</summary>
public sealed class ProfileLogicalSqlCell
{
    internal ProfileLogicalSqlCell(ProfileLogicalSqlCellKind kind, long number, byte[] bytes)
    { Kind = kind; NumberBits = number; Buffer = bytes; Bytes = Array.AsReadOnly(bytes); }
    public ProfileLogicalSqlCellKind Kind { get; }
    public long NumberBits { get; }
    public IReadOnlyList<byte> Bytes { get; }
    internal byte[] Buffer { get; }
}

public sealed record ProfileLogicalSqlColumn(string Name, string DeclaredType, int PrimaryKeyOrder,
    ProfileLogicalSqlReferenceKind ReferenceKind, string? ReferencedTable);

public sealed class ProfileLogicalSqlTable
{
    internal ProfileLogicalSqlTable(int ordinal, string name, bool rowId,
        ProfileLogicalSqlTableClass classification, string schemaSha, ProfileLogicalSqlColumn[] columns)
    { Ordinal = ordinal; Name = name; HasSourceRowId = rowId; Classification = classification;
      SchemaSha256 = schemaSha; Columns = Array.AsReadOnly(columns); }
    public int Ordinal { get; }
    public string Name { get; }
    public bool HasSourceRowId { get; }
    public ProfileLogicalSqlTableClass Classification { get; }
    public string SchemaSha256 { get; }
    public IReadOnlyList<ProfileLogicalSqlColumn> Columns { get; }
}

public sealed class ProfileLogicalSqlRow
{
    internal ProfileLogicalSqlRow(long? rowId, ProfileLogicalSqlCell[] values)
    { SourceRowId = rowId; Values = Array.AsReadOnly(values); }
    public long? SourceRowId { get; }
    public IReadOnlyList<ProfileLogicalSqlCell> Values { get; }
}

/// <summary>A finite owned data page. Its raw cells must be retired after its borrowers; it supplies no capture rights.</summary>
public sealed class ProfileLogicalSqlPage
{
    internal ProfileLogicalSqlPage(ProfileLogicalSqlTable table, ProfileLogicalSqlTextEncoding textEncoding, long pageOrdinal, long firstRow,
        ProfileLogicalSqlRow[] rows)
    { Table = table; TextEncoding = textEncoding; PageOrdinal = pageOrdinal; FirstRowOrdinal = firstRow; Rows = Array.AsReadOnly(rows); }
    public ProfileLogicalSqlTable Table { get; }
    public ProfileLogicalSqlTextEncoding TextEncoding { get; }
    public long PageOrdinal { get; }
    public long FirstRowOrdinal { get; }
    public IReadOnlyList<ProfileLogicalSqlRow> Rows { get; }
}

public sealed record ProfileLogicalSqlTableObservation(ProfileLogicalSqlTable Table, long ObservedRowCount,
    long ObservedRawBytes, long DeliveredRowCount, long DeliveredPageCount, long DeliveredEncodedBytes,
    string? DeliveredPageSequenceSha256, long DirectBlobCarrierCount, long SerializedOrInlineCarrierCount);

/// <summary>
/// Closed historical MAIL-SQL data. Complete claims only this section's read coverage;
/// parse success never proves physical origin, cross-store coherence or permission.
/// Raw references/payloads are retained, not resolved into a complete blob/profile set.
/// Credentials/keys are not queried. P2/P3 must classify raw user/audit payloads before any export.
/// </summary>
public sealed class ProfileLogicalSqlSection
{
    internal ProfileLogicalSqlSection(ProfileLogicalSqlReadState state, ProfileLogicalSqlFault? fault,
        int? catalog, string? schemaSha, string? epoch, long? head, ProfileLogicalSqlTextEncoding? textEncoding, ProfileLogicalSqlTableObservation[] tables)
    { ReadState = state; Fault = fault; ObservedCatalogCount = catalog; ObservedSchemaSha256 = schemaSha;
      ObservedDatabaseEpoch = epoch; ObservedJournalHeadRevision = head; ObservedTextEncoding = textEncoding; Tables = Array.AsReadOnly(tables); }
    public ProfileLogicalSqlReadState ReadState { get; }
    public ProfileLogicalSqlFault? Fault { get; }
    public int? ObservedCatalogCount { get; }
    public string? ObservedSchemaSha256 { get; }
    public string? ObservedDatabaseEpoch { get; }
    public long? ObservedJournalHeadRevision { get; }
    public ProfileLogicalSqlTextEncoding? ObservedTextEncoding { get; }
    public IReadOnlyList<ProfileLogicalSqlTableObservation> Tables { get; }
    public bool RequiresIndependentTaskDocumentBlobAndQuiescenceCapture => true;
}
