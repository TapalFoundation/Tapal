namespace Tapal.Core.Contracts;

// Pure historical data. Neither a relationship, parsed outcome, source observation
// nor this archive supplies a source read, Rules Apply/Undo or Prepared issuer.
public enum ProfileTransferRulesRelationKind : byte
{ RulesEpisode, RulesUndoEpisode, QueuedOperationEpisode, ImportRun, Account, Message, Folder, Thread }

// RawSourceKey is confined to an actual retained capture mapping. It is never
// written by this codec, including when the historical relationship is unresolved.
public sealed record ProfileTransferRulesRelationshipKey(ProfileTransferRulesRelationKind Kind,
    string RawSourceKey, int SourceEpisodeOrdinal, string SourceFieldPath);

public sealed class ProfileTransferRulesArchiveEpisode
{
    internal ProfileTransferRulesArchiveEpisode(int sourceOrdinal, ProfileTransferDocumentValue content)
    { SourceOrdinal = sourceOrdinal; Content = content; }
    public int SourceOrdinal { get; }
    public ProfileTransferDocumentValue Content { get; }
}

public sealed class ProfileTransferRulesArchiveData
{
    internal ProfileTransferRulesArchiveData(RuleOriginalSourceSqlReadState readState,
        int? maximumFormat, string? catalogSha256, long? historicalHead, int? observedRowCount,
        RuleOriginalSourceSqlFault? fault, ProfileTransferDocumentExcludedPresence epochPresence,
        ProfileTransferRulesArchiveEpisode[] episodes)
    {
        ReadState = readState; MaximumObservedRosterFormat = maximumFormat;
        SourceCatalogSha256 = catalogSha256; HistoricalJournalHead = historicalHead;
        ObservedRowCount = observedRowCount; SourceFault = fault;
        SourceEpochExcludedPresence = epochPresence; Episodes = Array.AsReadOnly(episodes);
    }
    public int FormatVersion => 1;
    public int? SourceCatalogVersion {get;internal init;}
    public RuleOriginalSourceSqlReadState ReadState { get; }
    public int? MaximumObservedRosterFormat { get; }
    public string? SourceCatalogSha256 { get; }
    public long? HistoricalJournalHead { get; }
    public int? ObservedRowCount { get; }
    public RuleOriginalSourceSqlFault? SourceFault { get; }
    public ProfileTransferDocumentExcludedPresence SourceEpochExcludedPresence { get; }
    public IReadOnlyList<ProfileTransferRulesArchiveEpisode> Episodes { get; }
}
