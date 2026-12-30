// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Mail;

namespace Tapal.Core.Contracts;

// Explicit finite caller policy. None of these counts grants a source read,
// archive allocation, source selection, body alias or effect permission.
public sealed record ProfileTransferMailOutcomeHistoryBudget(
    long MaximumTopLevelEntries, long MaximumSourceNameBytes, long MaximumCensusWorkingBytes,
    int MaximumAttempts, int MaximumRecords, int MaximumUses, int MaximumTargetRows, int MaximumMainRows,
    int MaximumIntentBytes, int MaximumMainImageBytes,
    long MaximumAuthenticatedInputBytes, long MaximumLocalPlaintextBytes, long MaximumPortableBytes,
    long MaximumOwnedMemoryBytes, long MaximumReferenceDestinations,
    long MaximumStagingBytes, int MaximumOpenDescriptors)
{
    public ProfileTransferMailOutcomeBodyCoverageBudget? BodyCoverage { get; init; }
    public ProfileTransferMailOutcomeHistoryCredits RequireFiniteCredits() => BodyCoverage is { } body ?
        body.RequireFiniteCredits(this, RequireFactCredits()) : RequireFactCredits();
    private ProfileTransferMailOutcomeHistoryCredits RequireFactCredits()
    {
        if (MaximumTopLevelEntries is < 0 or > 1_048_576 || MaximumSourceNameBytes is < 0 or > 268_435_456 ||
            MaximumCensusWorkingBytes < 0 || MaximumAttempts is < 0 or > 4096 || MaximumAttempts > MaximumTopLevelEntries ||
            MaximumRecords is < 1 or > 129 || MaximumUses is < 1 or > 4096 || MaximumTargetRows is < 1 or > 4096 ||
            MaximumMainRows is < 1 or > 24576 || MaximumIntentBytes is < 4096 or > 16*1024*1024 ||
            MaximumMainImageBytes is < 4096 or > 64*1024*1024 || MaximumAuthenticatedInputBytes < 0 ||
            MaximumLocalPlaintextBytes < 0 || MaximumPortableBytes < 0 || MaximumOwnedMemoryBytes < 0 ||
            MaximumReferenceDestinations < 0 || MaximumStagingBytes < 0 || MaximumOpenDescriptors < 6)
            throw Invalid();
        var local = checked((long)MaximumIntentBytes + MaximumMainImageBytes + MaximumRecords*8192L + 8192L);
        var portable = checked(local + 256L*MaximumMainRows + 256L*(MaximumRecords+3) + 65536L);
        if (portable > Array.MaxLength) throw Invalid();
        var references = checked(8192L + 64L*MaximumRecords + 64L*MaximumUses + 64L*MaximumTargetRows + 128L*MaximumMainRows);
        var persistentReferences = checked(2048L + 32L*MaximumAttempts);
        var persistentBytes = checked(65536L + 4096L*MaximumAttempts);
        var sourceReferences = checked(references + persistentReferences);
        var localCodec = MailAssetRestoreOutcomeCodec.WorkingCharge(MaximumRecords,MaximumIntentBytes,MaximumMainImageBytes);
        var source = checked(MaximumCensusWorkingBytes + localCodec + 2*portable + persistentBytes +
            524288L + 131072L + 1267788L + 262144L + sourceReferences*8);
        var input = checked(516L*portable + persistentBytes + 262144L + sourceReferences*8 +
            MailAssetRestoreOutcomeCodec.TypedObservationWorkingCharge(MaximumRecords));
        var physical = checked((21*local + 41L*(MaximumRecords+3) + 176L)*MaximumAttempts);
        var plaintext = checked(local*MaximumAttempts);
        var output = checked(portable*MaximumAttempts);
        var chunks = checked(((portable+65535)/65536)*MaximumAttempts);
        var pack = checked(106L + 104L*MaximumAttempts + output + 5*chunks);
        if (source > MaximumOwnedMemoryBytes || sourceReferences > MaximumReferenceDestinations ||
            physical > MaximumAuthenticatedInputBytes || plaintext > MaximumLocalPlaintextBytes ||
            output > MaximumPortableBytes || pack > MaximumStagingBytes ||
            pack > ProfileTransferEnvelopeLimits.MaximumPayloadBytes || chunks > ProfileTransferEnvelopeLimits.MaximumChunks)
            throw Invalid();
        return new(local,portable,localCodec,source,input,sourceReferences,persistentBytes,persistentReferences,
            physical,plaintext,output,pack,chunks);
    }
    private static InvalidDataException Invalid() => new("The caller's finite Mail history capacities are unavailable.");
}
public sealed record ProfileTransferMailOutcomeHistoryCredits(long LocalBytesPerAttempt,
    long PortableBytesPerAttempt, long LocalCodecBytes, long SourcePeak, long InputPeak,
    long ReferenceDestinations, long PersistentBytes, long PersistentReferences,
    long PhysicalInputUpper, long LocalPlaintextUpper, long PortableOutputUpper, long PackUpper, long ChunkUpper)
{
    public ProfileTransferMailOutcomeBodyCoverageCredits? BodyCoverage { get; init; }
}
// Opt-in aggregate policy only. A scalar does not issue a key, source, target or close fact.
public sealed record ProfileTransferMailOutcomeBodyCoverageBudget(int MaximumExpectedRecords,
    long MaximumBodyFiles,long MaximumBodyPlaintextBytes,long MaximumBodyPhysicalInputBytes)
{
    public ProfileTransferMailOutcomeHistoryCredits RequireFiniteCredits(ProfileTransferMailOutcomeHistoryBudget policy,
        ProfileTransferMailOutcomeHistoryCredits original)
    {
        if(IntPtr.Size!=8 || MaximumExpectedRecords<0 || MaximumExpectedRecords>checked((long)policy.MaximumAttempts*policy.MaximumRecords) ||
            MaximumExpectedRecords>Array.MaxLength || MaximumBodyFiles is <0 or >1_048_576 || MaximumBodyPlaintextBytes<0 ||
            MaximumBodyPlaintextBytes>ProfileTransferEnvelopeLimits.MaximumPayloadBytes || MaximumBodyPhysicalInputBytes<0)throw Invalid();
        var j=(long)MaximumExpectedRecords;var q=checked(264L+288L*policy.MaximumAttempts+312L*j);
        var persistent=checked(65536L+4096L*j);var references=checked(2048L+64L*j);
        const long key=1263616;var keyReferences=checked((key+7)/8);
        var sourceExtra=checked(persistent+references*8+1048576+8192L*8+2*q+2*key+4*8);
        var inputExtra=checked(516*q+persistent+references*8+262144+8192L*8+4*8);
        var sourceRefs=checked(original.ReferenceDestinations+references+8192+keyReferences+4);
        var bodyPhysical=checked(21*MaximumBodyPlaintextBytes+41*MaximumBodyFiles);
        var bodyChunks=checked((MaximumBodyPlaintextBytes+65535)/65536+MaximumBodyFiles);
        var bodyPack=checked(106+104*MaximumBodyFiles+MaximumBodyPlaintextBytes+5*bodyChunks);
        var output=checked(original.PortableOutputUpper+q);
        var chunks=checked(original.ChunkUpper+(q+65535)/65536);
        var historyPack=checked(106L+104L*(policy.MaximumAttempts+1L)+output+5*chunks);
        if(q>Array.MaxLength || checked(original.SourcePeak+sourceExtra)>policy.MaximumOwnedMemoryBytes ||
            sourceRefs>policy.MaximumReferenceDestinations || bodyPhysical>MaximumBodyPhysicalInputBytes ||
            output>policy.MaximumPortableBytes || historyPack>policy.MaximumStagingBytes ||
            historyPack>ProfileTransferEnvelopeLimits.MaximumPayloadBytes || bodyPack>ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
            checked((historyPack+65535)/65536+(bodyPack+65535)/65536)>ProfileTransferEnvelopeLimits.MaximumChunks)throw Invalid();
        var credit=new ProfileTransferMailOutcomeBodyCoverageCredits(q,persistent,references,sourceExtra,inputExtra,
            sourceRefs-original.ReferenceDestinations,key,keyReferences,bodyPhysical,bodyPack,bodyChunks);
        return original with { SourcePeak=checked(original.SourcePeak+sourceExtra),InputPeak=checked(original.InputPeak+inputExtra),
            ReferenceDestinations=sourceRefs,PortableOutputUpper=output,PackUpper=historyPack,ChunkUpper=chunks,BodyCoverage=credit };
    }
    private static InvalidDataException Invalid()=>new("The caller's complete Mail body coverage capacities are unavailable.");
}
public sealed record ProfileTransferMailOutcomeBodyCoverageCredits(long CoverageUpper,long PersistentBytes,long PersistentReferences,
    long SourceExtra,long InputExtra,long ReferenceDestinations,long KeyBytes,long KeyReferences,
    long PhysicalBodyUpper,long BodyPackUpper,long BodyChunkUpper);
public sealed record ProfileTransferMailOutcomeBodyLink(int RecordIndex,ProfileTransferCapturePackTarget? BodyTarget,
    int ActualSourceFormat,int ActualSourceAuthenticated);
public sealed record ProfileTransferMailOutcomeCoverageAttempt(ProfileTransferCapturePackTarget HistoryTarget,
    IReadOnlyList<ProfileTransferMailOutcomeBodyLink> Records);
public sealed record ProfileTransferMailOutcomeCoverageSummary(long ExactEncodedLength,long DeclaredIntentRecords,
    long KnownDurableAckRecords,long LinkedIntentRecords,long LinkedKnownDurableAckRecords,
    long UnresolvedIntentRecords,long UnresolvedKnownDurableAckRecords,bool BodyInventoryClosed,
    bool BodyPackClosed,bool BodyKeyAndCryptoRetired,bool ReceiptKeyRetired,
    bool CompleteKnownDurableAckBodyCoverage,bool CompleteDeclaredIntentRecordBodyCoverage);
public sealed record ProfileTransferMailOutcomeBodyCoverageData(string HistoryPackItemId,string HistoryPackNamespace,
    IReadOnlyList<ProfileTransferMailOutcomeCoverageAttempt> Attempts,ProfileTransferMailOutcomeCoverageSummary Summary);

public enum ProfileTransferMailOutcomeRolePresence { Unobserved = 0, AuthenticatedPresent = 1, ObservedMissing = 2 }
public enum ProfileTransferMailOutcomeProjectedCellKind { Null = 0, Text = 1, Integer = 2, Omitted = 3 }
public enum ProfileTransferMailOutcomeOmissionReason { Authority = 1, PrivatePath = 2, Diagnostic = 3 }
// Projected historical data only. Local KeyConfiguration/StageKey/FinalKey
// have no replacement value in this grammar; omission bitmap is exactly7.
public sealed record ProfileTransferMailOutcomeHistoryBinding(string InstallationId,string ProfileId,
    string CreationAttemptId,string TargetEpoch,string MainAttemptId,string FenceSha256,string SourceEpoch,
    string ManifestSha256,int SourceCatalog,int ManifestItems,long ExpectedMappings,int QuarantineItems,int Records,
    int MaximumIntentBytes,int MaximumMainImageBytes,ulong OmissionBitmap)
{
    public SupportedRestoreMailAssetNativeObservationKind NativeObservationKind { get; init; }
}
public sealed record ProfileTransferMailOutcomeHistoryRecord(int Index,int ManifestOrdinal,string ItemId,
    uint PayloadGroup,string OperationNamespace,long RecordOrdinal,int Root,int Type,int Disposition,int Schema,
    long PlaintextLength,string PlaintextSha256,string PublicationToken);
public sealed record ProfileTransferMailOutcomeHistoryRole(int Slot,ProfileTransferMailOutcomeRolePresence Presence,
    long? LocalWireLength,string? LocalWireSha256);
public sealed record ProfileTransferMailOutcomeHistoryAck(int AcknowledgementOrdinal,int RecordIndex,
    string IntentSha256,string PreviousAckSha256,ulong Device,ulong Inode,ulong Owner,ulong Mode,
    ulong Volume0,ulong Volume1,string NativeObservationSha256)
{
    public SupportedRestoreMailAssetWindowsObservation? WindowsObservation { get; init; }
}
public sealed record ProfileTransferMailOutcomeHistoryCell(SupportedRestoreMailAssetCellKind OriginalKind,
    ProfileTransferMailOutcomeProjectedCellKind ProjectedKind,string? Text,long Integer,
    ProfileTransferMailOutcomeOmissionReason? OmissionReason);
public sealed record ProfileTransferMailOutcomeHistoryRow(int Table,string Key,
    IReadOnlyList<ProfileTransferMailOutcomeHistoryCell> Cells);
public sealed record ProfileTransferMailOutcomeHistoryPrecommit(string IntentSha256,string FinalAckSha256,
    IReadOnlyList<ProfileTransferMailOutcomeHistoryRow> Rows);
public sealed record ProfileTransferMailOutcomeHistoryTerminal(SupportedRestoreMailAssetMainFact Fact,
    string IntentSha256,int AcknowledgedRecords,string FinalAckSha256,string? PrecommitSha256);
public sealed record ProfileTransferMailOutcomeHistoryData(ProfileTransferMailOutcomeHistoryBinding Binding,
    IReadOnlyList<ProfileTransferMailOutcomeHistoryRecord> Records,IReadOnlyList<SupportedRestoreMailAssetUse> Uses,
    IReadOnlyList<SupportedRestoreMailAssetTargetRow> TargetRows,IReadOnlyList<ProfileTransferMailOutcomeHistoryRole> Roles,
    IReadOnlyList<ProfileTransferMailOutcomeHistoryAck> FileAcks,ProfileTransferMailOutcomeHistoryPrecommit? Precommit,
    ProfileTransferMailOutcomeHistoryTerminal? Terminal)
{
    // Receipt/native observations do not establish usable body coverage.
    public bool CompletePublishedBodyCoverage => false;
}
