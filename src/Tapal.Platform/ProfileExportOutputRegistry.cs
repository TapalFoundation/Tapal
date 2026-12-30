using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Domain;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>
/// Actual finite custody of one closed staged-output set. This is not a profile
/// issuer: caller plans, measured facts and the final acknowledgement are data.
/// The caller retains this memory-only reservation before any slot is created.
/// </summary>
public sealed partial class ProfileExportOutputRegistry : IAsyncDisposable
{
    public sealed record StageDeclaration(string ItemId, ProfileTransferPayloadKind Kind,
        int PayloadSchemaVersion, long ExpectedPlaintextLength);

    // Closed metadata and a per-file ceiling; only this registry's actual stage
    // producer can establish the final bytes. This data cannot adopt a stage.
    public sealed record CaptureStageDeclaration(string ItemId, ProfileTransferPayloadKind Kind,
        int PayloadSchemaVersion, long MaximumPlaintextLength);

    public sealed record ReferenceSpoolBudget(long MaximumRowTapeBytes, long MaximumIndexTapeBytes);

    private ReferenceSpoolBudget? referenceSpoolBudget;
    private ProfileExportReferenceSpool? referenceSpool;
    private ProfileExportAssetLedger.AssetLedgerBudget? assetLedgerBudget;
    private ProfileExportAssetLedger? assetLedger;
    private bool sharedCaptureCredits;
    private long sharedSqlScratchCredit, sharedAssetScratchCredit;
    private readonly object gate = new();
    private readonly StageEntry[] stages;
    private readonly StageEntry[]? captureStages;
    private readonly HashSet<string>? captureIds;
    private readonly long maximumCaptureBytes, maximumCaptureDiskBytes;
    private int captureCount, captureObservations;
    private long chargedCaptureBytes, chargedCaptureChunks;
    private bool captureFrozen;
    private int StageCount => captureStages is null ? stages.Length : captureCount;
    private StageEntry StageAt(int index) => captureStages is { } captured ? captured[index] : stages[index];
    private readonly Action<Exception> recordBody, recordRetirement;
    private static readonly AsyncLocal<Frame?> current = new();
    private EnvelopeEntry? envelope;
    private Task? close;
    private bool closing;
    private Exception? firstBodyFailure, firstRetirementFailure;

    private ProfileExportOutputRegistry(StageDeclaration[] declarations,
        Action<Exception> body, Action<Exception> retirement)
    {
        recordBody = body; recordRetirement = retirement;
        stages = new StageEntry[declarations.Length];
        for (var i = 0; i < stages.Length; i++)
        {
            var entry = new StageEntry(this, i, declarations[i]);
            entry.Stage = ProfileExportPrivateStage.Reserve(declarations[i].ExpectedPlaintextLength,
                RecordBodyFailure, RecordRetirementFailure);
            stages[i] = entry; // All actual slots precede the public reservation.
        }
    }

    /// <summary>Closed data/budget validation and memory only; no SDK factory.</summary>
    public static ProfileExportOutputRegistry Reserve(IReadOnlyList<StageDeclaration> closedDeclarations,
        int maximumOpenFileDescriptors, long maximumStagedPlaintextBytes, long maximumWorkingDiskBytes,
        Action<Exception> recordBodyFailure, Action<Exception> recordPhysicalRetirementFailure)
    {
        ArgumentNullException.ThrowIfNull(closedDeclarations);
        ArgumentNullException.ThrowIfNull(recordBodyFailure);
        ArgumentNullException.ThrowIfNull(recordPhysicalRetirementFailure);
        var count = closedDeclarations.Count;
        if (count < 1 || count > ProfileTransferEnvelopeLimits.MaximumItems ||
            maximumOpenFileDescriptors < 2 || count + 1 > maximumOpenFileDescriptors ||
            maximumStagedPlaintextBytes < 0 || maximumStagedPlaintextBytes > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
            maximumWorkingDiskBytes < 0 || maximumWorkingDiskBytes > 2 * ProfileTransferEnvelopeLimits.MaximumBundleBytes)
            throw Invalid();
        var manifestBytes = checked(84L + 80L * count);
        if (manifestBytes > ProfileTransferEnvelopeLimits.MaximumManifestBytes) throw Invalid();
        var copy = new StageDeclaration[count];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        long bytes = 0, chunks = 0; var observations = 0;
        for (var i = 0; i < count; i++)
        {
            var item = closedDeclarations[i] ?? throw Invalid();
            if (item.ItemId is null || item.ItemId.Length != 64 ||
                !item.ItemId.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ||
                !ids.Add(item.ItemId) || !Enum.IsDefined(item.Kind) || !ProfileTransferManifestCodec.SupportsPayloadSchema(item.Kind, item.PayloadSchemaVersion) ||
                item.ExpectedPlaintextLength < 0 || item.ExpectedPlaintextLength > ProfileTransferEnvelopeLimits.MaximumPayloadBytes)
                throw Invalid();
            if (item.Kind == ProfileTransferPayloadKind.SourceSnapshotObservations)
            {
                observations++;
                if (item.ExpectedPlaintextLength == 0) throw Invalid();
            }
            bytes = checked(bytes + item.ExpectedPlaintextLength);
            chunks = checked(chunks + (item.ExpectedPlaintextLength + ProfileTransferEnvelopeLimits.PlaintextChunkBytes - 1) /
                ProfileTransferEnvelopeLimits.PlaintextChunkBytes);
            if (bytes > maximumStagedPlaintextBytes || chunks > ProfileTransferEnvelopeLimits.MaximumChunks) throw Invalid();
            copy[i] = item with { };
        }
        // Includes the actual output descriptor and full encrypted framing;
        // independent payload, item and chunk maxima are not combined blindly.
        var encodedBytes = checked(bytes + 40L * chunks + manifestBytes + 224);
        if (observations != 1 || encodedBytes > ProfileTransferEnvelopeLimits.MaximumBundleBytes ||
            checked(bytes + encodedBytes) > maximumWorkingDiskBytes)
            throw Invalid();
        return new(copy, recordBodyFailure, recordPhysicalRetirementFailure);
    }

    private ProfileExportOutputRegistry(int maximumItems, long maximumPlaintextBytes,
        long maximumWorkingDiskBytes, Action<Exception> body, Action<Exception> retirement,
        IReadOnlyList<ScopedSourceBudget>? finiteSources = null,
        int maximumOpenFileDescriptors = 0, long maximumManagedPayloadBytes = 0)
    {
        recordBody = body; recordRetirement = retirement;
        stages = [];
        if (finiteSources is not null)
            scopedSchedule = CaptureResourceSchedule.Reserve(this, finiteSources,
                maximumOpenFileDescriptors, maximumManagedPayloadBytes, maximumWorkingDiskBytes, maximumItems);
        // The actual scoped schedule owns these complete controls before any
        // backing, item or private-stage factory. Unscoped callers stay literal.
        captureStages = new StageEntry[maximumItems];
        captureIds = new HashSet<string>(maximumItems, StringComparer.Ordinal);
        if (scopedSchedule is not null) scopedPayloadSlots.EnsureCapacity(maximumItems);
        maximumCaptureBytes = maximumPlaintextBytes;
        maximumCaptureDiskBytes = maximumWorkingDiskBytes;
    }

    /// <summary>Reserves bounded memory, descriptor and disk credits before capture effects.</summary>
    public static ProfileExportOutputRegistry ReserveCapture(int maximumItems,
        int maximumOpenFileDescriptors, long maximumStagedPlaintextBytes, long maximumWorkingDiskBytes,
        Action<Exception> recordBodyFailure, Action<Exception> recordPhysicalRetirementFailure)
    {
        ValidateCaptureReservation(maximumItems, maximumOpenFileDescriptors, maximumStagedPlaintextBytes,
            maximumWorkingDiskBytes, recordBodyFailure, recordPhysicalRetirementFailure);
        return new(maximumItems, maximumStagedPlaintextBytes, maximumWorkingDiskBytes,
            recordBodyFailure, recordPhysicalRetirementFailure);
    }
    private static void ValidateCaptureReservation(int maximumItems,
        int maximumOpenFileDescriptors, long maximumStagedPlaintextBytes, long maximumWorkingDiskBytes,
        Action<Exception> recordBodyFailure, Action<Exception> recordPhysicalRetirementFailure)
    {
        ArgumentNullException.ThrowIfNull(recordBodyFailure);
        ArgumentNullException.ThrowIfNull(recordPhysicalRetirementFailure);
        if (maximumItems < 1 || maximumItems > ProfileTransferEnvelopeLimits.MaximumItems ||
            maximumOpenFileDescriptors < 2 || (long)maximumItems + 1 > maximumOpenFileDescriptors ||
            checked(84L + 80L * maximumItems) > ProfileTransferEnvelopeLimits.MaximumManifestBytes ||
            maximumStagedPlaintextBytes <= 0 || maximumStagedPlaintextBytes > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
            maximumWorkingDiskBytes < 0 || maximumWorkingDiskBytes > 2 * ProfileTransferEnvelopeLimits.MaximumBundleBytes ||
            maximumWorkingDiskBytes < 84L + 80L + 224)
            throw Invalid();
    }

    /// <summary>Reserves three private scratch descriptors and their complete byte ceilings
    /// before delegating to the unchanged output reservation. Scratch is not an archive item.</summary>
    public static ProfileExportOutputRegistry ReserveCapture(int maximumItems,
        int maximumOpenFileDescriptors, long maximumStagedPlaintextBytes, long maximumWorkingDiskBytes,
        Action<Exception> recordBodyFailure, Action<Exception> recordPhysicalRetirementFailure,
        ReferenceSpoolBudget privateReferenceBudget)
    {
        ArgumentNullException.ThrowIfNull(privateReferenceBudget);
        if (privateReferenceBudget.MaximumRowTapeBytes < 0 ||
            privateReferenceBudget.MaximumRowTapeBytes > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
            privateReferenceBudget.MaximumIndexTapeBytes < 0 ||
            privateReferenceBudget.MaximumIndexTapeBytes > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
            maximumOpenFileDescriptors < 5 || maximumWorkingDiskBytes < 0 ||
            maximumWorkingDiskBytes > 2 * ProfileTransferEnvelopeLimits.MaximumBundleBytes) throw Invalid();
        var scratchBytes = checked(privateReferenceBudget.MaximumRowTapeBytes +
            2 * privateReferenceBudget.MaximumIndexTapeBytes);
        if (scratchBytes > maximumWorkingDiskBytes) throw Invalid();
        var owner = ReserveCapture(maximumItems, maximumOpenFileDescriptors - 3,
            maximumStagedPlaintextBytes, maximumWorkingDiskBytes - scratchBytes,
            recordBodyFailure, recordPhysicalRetirementFailure);
        owner.referenceSpoolBudget = privateReferenceBudget with { };
        return owner;
    }

    /// <summary>Reserves the real SQL and four-tape phases in the same finite disk/FD budget.
    /// These ceilings are credits, not allocation or source/coverage permission.</summary>
    public static ProfileExportOutputRegistry ReserveCapture(int maximumItems,
        int maximumOpenFileDescriptors, long maximumStagedPlaintextBytes, long maximumWorkingDiskBytes,
        Action<Exception> recordBodyFailure, Action<Exception> recordPhysicalRetirementFailure,
        ReferenceSpoolBudget privateReferenceBudget, ProfileExportAssetLedger.AssetLedgerBudget privateAssetBudget)
    {
        ArgumentNullException.ThrowIfNull(privateReferenceBudget); ArgumentNullException.ThrowIfNull(privateAssetBudget);
        privateAssetBudget.Validate();
        if (privateReferenceBudget.MaximumRowTapeBytes < 0 ||
            privateReferenceBudget.MaximumRowTapeBytes > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
            privateReferenceBudget.MaximumIndexTapeBytes < 0 ||
            privateReferenceBudget.MaximumIndexTapeBytes > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
            (long)maximumItems + 8 > maximumOpenFileDescriptors) throw Invalid();
        var sqlCredit = checked(privateReferenceBudget.MaximumRowTapeBytes + 2 * privateReferenceBudget.MaximumIndexTapeBytes);
        if (checked(maximumStagedPlaintextBytes + sqlCredit + privateAssetBudget.SourceScratchCeiling) > maximumWorkingDiskBytes ||
            checked(maximumStagedPlaintextBytes + privateAssetBudget.NativeScratchCeiling) > maximumWorkingDiskBytes) throw Invalid();
        var owner = ReserveCapture(maximumItems, maximumOpenFileDescriptors - 7, maximumStagedPlaintextBytes,
            maximumWorkingDiskBytes, recordBodyFailure, recordPhysicalRetirementFailure);
        owner.referenceSpoolBudget = privateReferenceBudget with { };
        owner.assetLedgerBudget = privateAssetBudget with { };
        owner.sharedSqlScratchCredit = sqlCredit; owner.sharedAssetScratchCredit = privateAssetBudget.SourceScratchCeiling;
        owner.sharedCaptureCredits = true;
        return owner;
    }
    public ProfileExportAssetLedger ReserveAssetLedger(ProfileExportAssetLedger.AssetLedgerBudget finiteBudget)
    {
        RequireNotCurrentProducer();
        try
        {
            ArgumentNullException.ThrowIfNull(finiteBudget);
            lock (gate)
            {
                if (!sharedCaptureCredits || assetLedgerBudget != finiteBudget || assetLedger is not null ||
                    closing || captureFrozen || envelope is not null || firstBodyFailure is not null || firstRetirementFailure is not null)
                    throw Invalid();
                var actual = new ProfileExportAssetLedger(this, finiteBudget);
                assetLedger = actual; // All memory-only tape/buffer slots before first factory.
                return actual;
            }
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }
    internal void RequireAssetLedgerSpool(ProfileExportAssetLedger actual, ProfileExportReferenceSpool spool)
    {
        lock (gate) if (!ReferenceEquals(assetLedger, actual) || !ReferenceEquals(actual.PhysicalSpool, spool)) throw Invalid();
    }
    internal void EnterAssetNativePhase(ProfileExportAssetLedger actual)
    {
        lock (gate)
        {
            if (!sharedCaptureCredits || !ReferenceEquals(assetLedger, actual) || assetLedgerBudget is not { } budget ||
                referenceSpool is not { } sql || closing || captureFrozen || envelope is not null ||
                firstBodyFailure is not null || firstRetirementFailure is not null) throw Invalid();
            // Exact real SQL file/consumer/command cached close; neither a caller
            // flag nor a faulted task returns descriptor or disk credits.
            sql.RequireConfirmedPhysicalRetirement();
            historicalReferenceSpool?.RequireConfirmedPhysicalRetirement();
            if (scopedSchedule is null && checked(chargedCaptureBytes + budget.NativeScratchCeiling) > maximumCaptureDiskBytes) throw Invalid();
            sharedSqlScratchCredit = 0; sharedAssetScratchCredit = budget.NativeScratchCeiling;
        }
    }
    private void RequireEnvelopeSharedCredits()
    {
        if (!sharedCaptureCredits) return;
        (referenceSpool ?? throw Invalid()).RequireConfirmedPhysicalRetirement();
        (assetLedger ?? throw Invalid()).RequireConfirmedPhysicalRetirement();
        RequirePrivateContextsRetiredForEnvelope();
        sharedSqlScratchCredit = 0; sharedAssetScratchCredit = 0;
        var encoded = checked(chargedCaptureBytes + 40L * chargedCaptureChunks + 84L + 80L * captureCount + 224);
        if (checked(chargedCaptureBytes + encoded) > maximumCaptureDiskBytes) throw Invalid();
    }

    /// <summary>Issues one actual memory-only child after its finite credits have been reserved.</summary>
    public ProfileExportReferenceSpool ReserveReferenceSpool()
    {
        RequireNotCurrentProducer();
        lock (gate)
        {
            if (referenceSpoolBudget is not { } budget || referenceSpool is not null ||
                closing || captureFrozen || envelope is not null || firstBodyFailure is not null || firstRetirementFailure is not null)
                throw Invalid();
            var actual = new ProfileExportReferenceSpool(this, budget);
            referenceSpool = actual; // All stage slots precede publication or any physical effect.
            return actual;
        }
    }
    internal void RequireReferenceSpool(ProfileExportReferenceSpool actual)
    {
        lock (gate) if (!ReferenceEquals(referenceSpool, actual)) throw Invalid();
    }

    /// <summary>Reserves the exact registered slot before Create or any source callback.</summary>
    public StageProducer ReserveCaptureItem(CaptureStageDeclaration declaration)
    {
        try { return ReserveCaptureItemCore(declaration); }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }

    private StageProducer ReserveCaptureItemCore(CaptureStageDeclaration declaration)
    {
        RequireNotCurrentProducer(); ArgumentNullException.ThrowIfNull(declaration);
        lock (gate)
        {
            if (captureStages is not { } captured || captureIds is not { } ids || captureFrozen ||
                closing || envelope is not null || firstBodyFailure is not null || firstRetirementFailure is not null ||
                captureCount >= captured.Length || declaration.ItemId is null || declaration.ItemId.Length != 64 ||
                !declaration.ItemId.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ||
                ids.Contains(declaration.ItemId) || !Enum.IsDefined(declaration.Kind) || !ProfileTransferManifestCodec.SupportsPayloadSchema(declaration.Kind, declaration.PayloadSchemaVersion) ||
                declaration.MaximumPlaintextLength < 0 || declaration.MaximumPlaintextLength > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
                declaration.Kind == ProfileTransferPayloadKind.SourceSnapshotObservations &&
                (captureObservations != 0 || declaration.MaximumPlaintextLength == 0))
                throw Invalid();
            RequireCaptureBudget(checked(captureCount + 1), chargedCaptureBytes, chargedCaptureChunks);
            // All fallible allocation precedes plain publication of the actual
            // slot. No physical factory or caller callback runs inside this gate.
            var metadata = new StageDeclaration(declaration.ItemId, declaration.Kind,
                declaration.PayloadSchemaVersion, declaration.MaximumPlaintextLength);
            var entry = new StageEntry(this, captureCount, metadata, captured: true);
            entry.Stage = ProfileExportPrivateStage.ReserveCaptured(declaration.MaximumPlaintextLength,
                RecordBodyFailure, RecordRetirementFailure);
            RegisterScopedPayload(entry);
            if (!ids.Add(declaration.ItemId)) throw Invalid();
            captured[captureCount] = entry;
            captureCount++;
            if (declaration.Kind == ProfileTransferPayloadKind.SourceSnapshotObservations) captureObservations++;
            return entry.Producer;
        }
    }

    internal void ReserveDocumentSoundAliasOwnership(ProfileExportAssetLedger actual)
    {
        lock (gate)
        {
            if (!ReferenceEquals(assetLedger, actual) || scopedSchedule is not { } schedule || closing ||
                captureFrozen || envelope is not null || firstBodyFailure is not null || firstRetirementFailure is not null) throw Invalid();
            // Namespace strings (including construction overlap), fixed eight
            // output identities/aliases and serial copied scalar DTOs/controls.
            // Conservatively held for Registry lifetime, never returned by GC.
            schedule.ReserveCopiedDocumentOwnership(8192, 128);
        }
    }
    internal void ReserveCopiedDocumentOwnership(long bytes, int destinations)
    {
        if (bytes < 0 || destinations < 0) throw Invalid();
        lock (gate)
        {
            if (closing || captureFrozen || envelope is not null) throw Invalid();
            scopedSchedule?.ReserveCopiedDocumentOwnership(bytes, destinations);
        }
    }
    // Distinct fixed Rules source-coordinate arrays/serial observer controls,
    // charged before factories. This admission supplies no source or receiver.
    internal void ReserveRulesEpisodeCorrespondenceOwnership(long bytes, int destinations)
    {
        if (bytes < 0 || destinations < 0) throw Invalid();
        lock (gate)
        {
            if (closing || captureFrozen || envelope is not null || firstBodyFailure is not null ||
                firstRetirementFailure is not null || scopedSchedule is not { } schedule) throw Invalid();
            schedule.ReserveCopiedDocumentOwnership(bytes, destinations);
            // Conservative persistent credit stays through actual Registry close.
        }
    }
    /// <summary>Memory-only real pack and stage reservation. Header data alone cannot
    /// adopt a source, match a receipt or issue a complete profile.</summary>
    public AssetPackProducer ReserveAssetPack(CaptureStageDeclaration declaration, ProfileTransferAssetPackHeader header)
    {
        RequireNotCurrentProducer(); ArgumentNullException.ThrowIfNull(declaration);
        ProfileTransferAssetPackCodec.ValidateHeader(header);
        if (declaration.Kind != ProfileTransferPayloadKind.PortableAssetPack || declaration.PayloadSchemaVersion != 1 ||
            declaration.MaximumPlaintextLength < 106) throw Invalid();
        lock (gate)
        {
            for (var i = 0; i < StageCount; i++)
                if (StageAt(i).Pack is { } prior && (prior.header.Root == header.Root ||
                    !string.Equals(prior.header.ArchiveOperationNamespace, header.ArchiveOperationNamespace, StringComparison.Ordinal))) throw Invalid();
            var stage = ReserveCaptureItem(declaration);
            var actual = new AssetPackProducer(stage.entry, header with { });
            stage.entry.Pack = actual; // Strong slot before any stage/hash/sink factory.
            return actual;
        }
    }
    internal bool HasAssetPacks { get { lock (gate) { for (var i = 0; i < StageCount; i++) if (StageAt(i).Pack is not null) return true; return false; } } }
    internal ProfileTransferAssetRecordReference PackReference(ProfileTransferAssetRootKind root, long ordinal, ProfileTransferAssetType type)
    {
        lock (gate)
        {
            for (var i = 0; i < StageCount; i++)
                if (StageAt(i).Pack is { } pack && pack.header.Root == root && ordinal >= 0 && ordinal < pack.recordCount)
                    return new(StageAt(i).Declaration.ItemId, pack.header.ArchiveOperationNamespace, root, ordinal, type);
            throw Invalid();
        }
    }
    internal void RequireExactAssetLedger(ProfileExportAssetLedger actual)
    { lock (gate) if (!ReferenceEquals(assetLedger, actual) || closing || envelope is not null) throw Invalid(); }

    /// <summary>A genuine registered pack owns its full stage separately from
    /// the finite current source-facing record child. No caller supplies an issuer.</summary>
    public sealed class AssetPackProducer : IAsyncDisposable
    {
        private readonly StageEntry entry;
        private readonly object gate = new();
        private static readonly AsyncLocal<PackFrame?> currentPack = new();
        private byte[]? control;
        private ProfileTransferAssetPackCodec.Writer? writer;
        private Task? create, last, close, closeRunner;
        private Task<ProfileExportPrivateStage.StageFact>? finish;
        private Task? stageTask;
        private RecordProducer? record;
        internal long recordCount;
        private Exception? body, retirement;
        private bool closing;
        internal readonly ProfileTransferAssetPackHeader header;
        public ProfileTransferAssetPackSummary? KnownSummary { get; private set; }
        public ProfileExportPrivateStage.StageFact? KnownStage { get; private set; }
        internal AssetPackProducer(StageEntry entry, ProfileTransferAssetPackHeader header) { this.entry = entry; this.header = header; }
        private sealed class PackFrame(AssetPackProducer owner, PackFrame? parent)
        { internal readonly AssetPackProducer Owner = owner; internal readonly PackFrame? Parent = parent; internal bool Live; internal Task? Actual, Body; }
        public Task CreateAsync(CancellationToken token)
        {
            lock (gate)
            {
                if (create is not null) return create;
                return create = RunAsync(async () =>
                {
                    control = new byte[ProfileTransferAssetPackCodec.ControlBytes];
                    writer = ProfileTransferAssetPackCodec.CreateWriter(header, control);
                    stageTask = entry.Producer.CreateAsync(token); await stageTask.ConfigureAwait(false);
                    stageTask = writer.WriteHeaderAsync(CopyToStageAsync, token); await stageTask.ConfigureAwait(false);
                    return true;
                }, token);
            }
        }
        public RecordProducer ReserveRecord(ProfileTransferAssetRecordHeader declared, long maximumPlaintextBytes)
        {
            RequireNotCurrentUse(); ProfileTransferAssetPackCodec.ValidateRecord(header.Root, declared);
            lock (gate)
            {
                entry.Owner.RequireStage(entry);
                if (closing || finish is not null || create is not { IsCompletedSuccessfully: true } || body is not null || retirement is not null ||
                    last is { IsCompleted: false } || declared.RecordOrdinal != recordCount || maximumPlaintextBytes < 0 ||
                    maximumPlaintextBytes > ProfileTransferEnvelopeLimits.MaximumPayloadBytes) throw Invalid();
                if (record is { } previous) _ = previous.RequireClosedKnown(entry.Owner);
                var actual = new RecordProducer(this, declared with { }, maximumPlaintextBytes);
                record = actual; return actual; // Actual fixed child/resources before key/source/hash/IO.
            }
        }
        internal StageProducer RequireCaptureObservationStage(ProfileExportOutputRegistry exact)
        {
            RequireNotCurrentUse();
            lock (gate)
            {
                if (!ReferenceEquals(entry.Owner, exact) || closing || finish is not null ||
                    body is not null || retirement is not null || recordCount != 0) throw Invalid();
                exact.RequireStage(entry);
                if (!ReferenceEquals(entry.Pack, this)) throw Invalid();
                return entry.Producer;
            }
        }
        internal long RequireClosedCaptureObservationPack(ProfileExportOutputRegistry exact)
        {
            RequireNotCurrentUse();
            lock (gate)
            {
                exact.RequireStage(entry);
                if (!ReferenceEquals(entry.Owner, exact) || !ReferenceEquals(entry.Pack, this) ||
                    finish is not { IsCompletedSuccessfully: true } || close is not { IsCompletedSuccessfully: true } ||
                    body is not null || retirement is not null ||
                    KnownSummary is not { } summary || KnownStage is not { } stage || !ReferenceEquals(stage, entry.Fact) ||
                    summary.Header != header || summary.Terminal.RecordCount != recordCount ||
                    summary.Terminal.CompleteEncodedPackLength != stage.PlaintextLength) throw Invalid();
                return recordCount;
            }
        }
        internal void RequireActualCapturedReference(ProfileExportOutputRegistry exact,
            ProfileTransferAssetRecordReference reference)
        {
            RequireNotCurrentUse();
            lock (gate)
            {
                if (!ReferenceEquals(entry.Owner, exact) || closing || create is not { IsCompletedSuccessfully: true } ||
                    finish is not null || reference.PackItemId != entry.Declaration.ItemId ||
                    reference.ArchiveOperationNamespace != header.ArchiveOperationNamespace || reference.Root != header.Root ||
                    reference.RecordOrdinal < 0 || reference.RecordOrdinal >= recordCount) throw Invalid();
                entry.Owner.RequireStage(entry);
            }
        }
        public Task<ProfileExportPrivateStage.StageFact> FinishAsync(CancellationToken token)
        {
            RequireNotCurrentUse();
            lock (gate)
            {
                if (finish is not null) return finish;
                if (create is not { IsCompletedSuccessfully: true }) throw Invalid();
                if (record is { } previous) _ = previous.RequireClosedKnown(entry.Owner);
                return finish = RunAsync(async () =>
                {
                    KnownSummary = await writer!.EndPackAsync(CopyToStageAsync, token).ConfigureAwait(false);
                    var actual = entry.Producer.SealAsync(token); stageTask = actual;
                    KnownStage = await actual.ConfigureAwait(false);
                    if (KnownStage.PlaintextLength != KnownSummary.Terminal.CompleteEncodedPackLength) throw Invalid();
                    return KnownStage;
                }, token);
            }
        }
        private async Task CopyToStageAsync(ReadOnlyMemory<byte> borrowed, CancellationToken token)
        {
            // StageProducer/Stage independently copy before SDK output. No
            // source-facing borrowed array is an output file dependency.
            stageTask = entry.Producer.WriteAsync(borrowed, token); await stageTask.ConfigureAwait(false);
        }
        private Task<T> RunAsync<T>(Func<Task<T>> body, CancellationToken token)
        {
            RequireNotCurrentUse(); TaskCompletionSource start; Task<T> actual; PackFrame frame;
            lock (gate)
            {
                token.ThrowIfCancellationRequested(); entry.Owner.RequireStage(entry);
                if (closing || this.body is not null || retirement is not null || last is { IsCompleted: false }) throw Invalid();
                frame = new(this, currentPack.Value); start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = ProduceAsync(frame, start.Task, body); frame.Actual = actual; frame.Live = true; last = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<T> ProduceAsync<T>(PackFrame frame, Task start, Func<Task<T>> action)
        {
            Exception? first = null; T result = default!;
            try { await start.ConfigureAwait(false); currentPack.Value = frame; var actual = action(); frame.Body = actual; result = await actual.ConfigureAwait(false); }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                try { currentPack.Value = frame.Parent; } catch (Exception error) { first ??= error; RecordRetirement(error); }
                frame.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result;
        }
        internal void RequireNotCurrentUse()
        {
            for (var frame = currentPack.Value; frame is not null; frame = frame.Parent)
                if (frame.Live && ReferenceEquals(frame.Owner, this)) throw Invalid();
            record?.RequireNotCurrentUse();
        }
        private void RecordBody(Exception error) { lock (gate) body ??= error; entry.Owner.RecordBodyFailure(error); }
        private void RecordRetirement(Exception error) { lock (gate) retirement ??= error; entry.Owner.RecordRetirementFailure(error); }
        public ValueTask DisposeAsync()
        {
            RequireNotCurrentUse(); TaskCompletionSource start, completion; Task? actual;
            lock (gate)
            {
                if (close is not null) return new(close);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously); completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = last; closing = true; close = completion.Task;
                closeRunner = CloseAsync(start.Task, actual, record, completion);
            }
            start.TrySetResult(); return new(completion.Task);
        }
        private async Task CloseAsync(Task start, Task? actual, RecordProducer? child, TaskCompletionSource completion)
        {
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false);
                if (actual is not null) try { await actual.ConfigureAwait(false); } catch { }
                if (child is not null) await child.DisposeAsync().ConfigureAwait(false);
                lock (gate) first = retirement;
                if (first is null && control is { } bytes) { CryptographicOperations.ZeroMemory(bytes); control = null; }
            }
            catch (Exception error) { first ??= error; RecordRetirement(error); }
            if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
        }
        /// <summary>Source-facing close only: joins actual copied writes and its
        /// own hash/arrays, never full Stage, Registry, Census, Read or parent.</summary>
        public sealed class RecordProducer : IAsyncDisposable
        {
            private readonly AssetPackProducer pack;
            private readonly ProfileTransferAssetRecordHeader header;
            private readonly long maximum;
            private readonly object gate = new();
            private static readonly AsyncLocal<RecordFrame?> currentRecord = new();
            private Task? create, last, close, closeRunner, actualWrite, hashFactory, hashClose;
            private Task<ProfileTransferAssetRecordTerminal>? finish;
            private byte[]? chunk, digest;
            private IncrementalHash? hash;
            private bool hashAttempted, hashReturned, closing;
            private int buffered;
            private long length, chunks;
            private Exception? firstBody, firstRetirement;
            public ProfileTransferAssetRecordTerminal? KnownTerminal { get; private set; }
            public ProfileTransferAssetRecordReference Reference { get; }
            internal RecordProducer(AssetPackProducer pack, ProfileTransferAssetRecordHeader header, long maximum)
            {
                this.pack = pack; this.header = header; this.maximum = maximum;
                Reference = new(pack.entry.Declaration.ItemId, pack.header.ArchiveOperationNamespace, pack.header.Root, header.RecordOrdinal, header.Type);
            }
            private sealed class RecordFrame(RecordProducer owner, RecordFrame? parent)
            { internal readonly RecordProducer Owner = owner; internal readonly RecordFrame? Parent = parent; internal bool Live; internal Task? Actual, Body; }
            public Task CreateAsync(CancellationToken token)
            {
                lock (pack.gate) lock (gate)
                {
                    if (create is not null) return create;
                    return create = RunAsync(async () =>
                    {
                        chunk = new byte[65536]; digest = new byte[32];
                        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        hashFactory = CreateHashAsync(start.Task); start.TrySetResult(); await hashFactory.ConfigureAwait(false);
                        actualWrite = pack.writer!.BeginRecordAsync(header, pack.CopyToStageAsync, token); await actualWrite.ConfigureAwait(false);
                        return true;
                    }, token);
                }
            }
            private async Task CreateHashAsync(Task start)
            {
                await start.ConfigureAwait(false);
                try { hashAttempted = true; hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); ArgumentNullException.ThrowIfNull(hash); hashReturned = true; }
                catch (Exception error) { RecordBody(error); throw; }
            }
            public Task WriteAsync(ReadOnlyMemory<byte> borrowed, CancellationToken token) => RunAsync(async () =>
            {
                if (create is not { IsCompletedSuccessfully: true } || finish is not null || borrowed.Length > 65536 || borrowed.Length > maximum - length) throw Invalid();
                var offset = 0;
                while (offset < borrowed.Length)
                {
                    var amount = Math.Min(chunk!.Length - buffered, borrowed.Length - offset);
                    borrowed.Span.Slice(offset, amount).CopyTo(chunk.AsSpan(buffered));
                    hash!.AppendData(chunk.AsSpan(buffered, amount)); buffered += amount; length = checked(length + amount); offset += amount;
                    if (buffered == chunk.Length) await FlushAsync(token).ConfigureAwait(false);
                }
                return true;
            }, token);
            private async Task FlushAsync(CancellationToken token)
            {
                if (buffered == 0) return;
                actualWrite = pack.writer!.WriteCanonicalChunkAsync(chunk!.AsMemory(0, buffered), pack.CopyToStageAsync, token);
                await actualWrite.ConfigureAwait(false); chunks = checked(chunks + 1); buffered = 0;
            }
            public Task<ProfileTransferAssetRecordTerminal> FinishAsync(CancellationToken token)
            {
                RequireNotCurrentUse();
                lock (pack.gate) lock (gate)
                {
                    if (finish is not null) return finish;
                    if (create is not { IsCompletedSuccessfully: true }) throw Invalid();
                    return finish = RunAsync(async () =>
                    {
                        await FlushAsync(token).ConfigureAwait(false);
                        if (hash!.GetHashAndReset(digest!) != 32) throw Invalid();
                        var known = new ProfileTransferAssetRecordTerminal(header.RecordOrdinal, length, chunks, Convert.ToHexStringLower(digest!));
                        KnownTerminal = known; // Known actual digest/count precedes later sink/context B.
                        actualWrite = pack.writer!.EndRecordAsync(known, pack.CopyToStageAsync, token); await actualWrite.ConfigureAwait(false);
                        lock (pack.gate) pack.recordCount = checked(pack.recordCount + 1);
                        return known;
                    }, token);
                }
            }
            public Task<ProfileTransferAssetRecordTerminal> SealAsync(CancellationToken token) => FinishAsync(token);
            internal ProfileTransferAssetRecordTerminal RequireClosedKnown(ProfileExportOutputRegistry exact)
            {
                if (!ReferenceEquals(pack.entry.Owner, exact)) throw Invalid();
                RequireClosed(); if (finish is not { IsCompletedSuccessfully: true } || KnownTerminal is null) throw Invalid();
                return KnownTerminal;
            }
            /// <summary>Inert archive syntax from this exact closed record. The
            /// retained header and actual terminal never authorize source access.</summary>
            internal ProfileTransferAssetRecordSummary RequireClosedSummary(ProfileExportOutputRegistry exactRegistry)
            {
                var actualTerminal = RequireClosedKnown(exactRegistry);
                return new(header, actualTerminal);
            }
            internal (StageProducer Stage, ProfileTransferAssetRecordHeader Header, ProfileTransferAssetRecordTerminal Terminal)
                RequireCurrentClosedCaptureObservation(ProfileExportOutputRegistry exactRegistry)
            {
                RequireNotCurrentUse();
                lock (pack.gate) lock (gate)
                {
                    exactRegistry.RequireStage(pack.entry);
                    var terminal = RequireClosedKnown(exactRegistry);
                    if (!ReferenceEquals(pack.entry.Pack, pack) || !ReferenceEquals(pack.record, this) ||
                        pack.closing || pack.finish is not null || pack.body is not null || pack.retirement is not null ||
                        firstBody is not null || firstRetirement is not null ||
                        pack.recordCount != checked(header.RecordOrdinal + 1) || terminal.RecordOrdinal != header.RecordOrdinal ||
                        pack.create is not { IsCompletedSuccessfully: true }) throw Invalid();
                    return (pack.entry.Producer, header, terminal);
                }
            }
            public void RequireRegistry(ProfileExportOutputRegistry exactRegistry)
            { if (!ReferenceEquals(pack.entry.Owner, exactRegistry)) throw Invalid(); }
            private Task<T> RunAsync<T>(Func<Task<T>> action, CancellationToken token)
            {
                RequireNotCurrentUse(); TaskCompletionSource start; Task<T> actual; RecordFrame frame;
                lock (pack.gate) lock (gate)
                {
                    token.ThrowIfCancellationRequested(); pack.entry.Owner.RequireStage(pack.entry);
                    if (!ReferenceEquals(pack.record, this) || pack.closing || pack.finish is not null || pack.body is not null || pack.retirement is not null ||
                        closing || firstBody is not null || firstRetirement is not null || last is { IsCompleted: false }) throw Invalid();
                    frame = new(this, currentRecord.Value); start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    actual = ProduceAsync(frame, start.Task, action); frame.Actual = actual; frame.Live = true; last = actual;
                }
                start.TrySetResult(); return actual;
            }
            private async Task<T> ProduceAsync<T>(RecordFrame frame, Task start, Func<Task<T>> action)
            {
                Exception? first = null; T result = default!;
                try { await start.ConfigureAwait(false); currentRecord.Value = frame; var actual = action(); frame.Body = actual; result = await actual.ConfigureAwait(false); }
                catch (Exception error) { first = error; RecordBody(error); }
                finally
                {
                    try { currentRecord.Value = frame.Parent; } catch (Exception error) { first ??= error; RecordRetirement(error); }
                    frame.Live = false;
                }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result;
            }
            internal void RequireNotCurrentUse()
            { for (var frame = currentRecord.Value; frame is not null; frame = frame.Parent) if (frame.Live && ReferenceEquals(frame.Owner, this)) throw Invalid(); }
            internal void RequireClosed()
            { lock (gate) if (close is not { IsCompletedSuccessfully: true } || firstRetirement is not null) throw Invalid(); }
            private void RecordBody(Exception error) { lock (gate) firstBody ??= error; pack.RecordBody(error); }
            private void RecordRetirement(Exception error) { lock (gate) firstRetirement ??= error; pack.RecordRetirement(error); }
            public ValueTask DisposeAsync()
            {
                RequireNotCurrentUse(); TaskCompletionSource start, completion; Task? actual;
                lock (gate)
                {
                    if (close is not null) return new(close);
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously); completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    actual = last; closing = true; close = completion.Task;
                    closeRunner = CloseAsync(start.Task, actual, completion);
                }
                start.TrySetResult(); return new(completion.Task);
            }
            private async Task CloseAsync(Task start, Task? actual, TaskCompletionSource completion)
            {
                Exception? first = null;
                try
                {
                    await start.ConfigureAwait(false);
                    if (actual is not null) try { await actual.ConfigureAwait(false); } catch { }
                    if (actualWrite is not null) try { await actualWrite.ConfigureAwait(false); } catch { }
                    if (hashFactory is not null) try { await hashFactory.ConfigureAwait(false); } catch { }
                    var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); hashClose = released.Task;
                    try
                    {
                        if (hash is { } helper) { helper.Dispose(); hash = null; }
                        else if (hashAttempted && !hashReturned) throw Invalid();
                        released.TrySetResult();
                    }
                    catch (Exception error) { RecordRetirement(error); released.TrySetException(error); }
                    await hashClose.ConfigureAwait(false);
                    lock (gate) if (firstRetirement is { } debt) ExceptionDispatchInfo.Capture(debt).Throw();
                    if (chunk is { } bytes) { CryptographicOperations.ZeroMemory(bytes); chunk = null; }
                    if (digest is { } result) { CryptographicOperations.ZeroMemory(result); digest = null; }
                }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
            }
        }
    }

    private readonly record struct CaptureCharge(long EntryBytes, long EntryChunks, long AllBytes, long AllChunks);
    private CaptureCharge? PrepareCaptureCharge(StageEntry entry, int? writeLength)
    {
        if (!entry.Captured || writeLength is not { } length) return null;
        if (length < 0 || length > ProfileTransferEnvelopeLimits.PlaintextChunkBytes) throw Invalid();
        var bytes = checked(entry.ChargedBytes + length);
        if (bytes > entry.Declaration.ExpectedPlaintextLength) throw Invalid();
        var chunks = checked((bytes + ProfileTransferEnvelopeLimits.PlaintextChunkBytes - 1) /
            ProfileTransferEnvelopeLimits.PlaintextChunkBytes);
        var allBytes = checked(chargedCaptureBytes + length);
        var allChunks = checked(chargedCaptureChunks + chunks - entry.ChargedChunks);
        RequireCaptureBudget(captureCount, allBytes, allChunks, entry, bytes, chunks);
        ReserveScopedPayloadGrowth(entry, bytes);
        return new CaptureCharge(bytes, chunks, allBytes, allChunks);
    }
    private void RequireCaptureBudget(int count, long bytes, long chunks,
        StageEntry? prospectiveEntry = null, long prospectiveEntryBytes = 0, long prospectiveEntryChunks = 0)
    {
        if (mailOutcomeHistoryOwnership is { } history)
        {
            history.RequireRegistry(this);
            var entryBytes = ReferenceEquals(prospectiveEntry, history.Entry) ? prospectiveEntryBytes : history.Entry.ChargedBytes;
            var entryChunks = ReferenceEquals(prospectiveEntry, history.Entry) ? prospectiveEntryChunks : history.Entry.ChargedChunks;
            if (entryBytes < 0 || entryBytes > history.Credits.PackUpper || entryChunks < 0 || entryChunks > history.EnvelopeChunks) throw Invalid();
            if (!history.Settled)
            {
                bytes = checked(bytes + history.Credits.PackUpper - entryBytes);
                chunks = checked(chunks + history.EnvelopeChunks - entryChunks);
            }
            if(history.Credits.BodyCoverage is { } body)
            {
                var bodyEntry=history.BodyEntry;var actualBytes=bodyEntry is null?0:ReferenceEquals(prospectiveEntry,bodyEntry)?prospectiveEntryBytes:bodyEntry.ChargedBytes;
                var actualChunks=bodyEntry is null?0:ReferenceEquals(prospectiveEntry,bodyEntry)?prospectiveEntryChunks:bodyEntry.ChargedChunks;
                var maximumChunks=checked((body.BodyPackUpper+65535)/65536);
                if(actualBytes<0||actualBytes>body.BodyPackUpper||actualChunks<0||actualChunks>maximumChunks)throw Invalid();
                bytes=checked(bytes+body.BodyPackUpper-actualBytes);chunks=checked(chunks+maximumChunks-actualChunks);
            }
            count = Math.Max(count, captureStages?.Length ?? throw Invalid());
            var heldEncoded = checked(bytes + 40L * chunks + 84L + 80L * count + 224);
            if (bytes > maximumCaptureBytes || chunks > ProfileTransferEnvelopeLimits.MaximumChunks ||
                heldEncoded > ProfileTransferEnvelopeLimits.MaximumBundleBytes) throw Invalid();
            (scopedSchedule ?? throw Invalid()).ReserveMailHistoryEnvelopeGrowth(heldEncoded);
        }
        var encoded = checked(bytes + 40L * chunks + 84L + 80L * count + 224);
        if (bytes > maximumCaptureBytes || chunks > ProfileTransferEnvelopeLimits.MaximumChunks ||
            encoded > ProfileTransferEnvelopeLimits.MaximumBundleBytes ||
            (scopedSchedule is not null ? false : sharedCaptureCredits
                ? checked(bytes + sharedSqlScratchCredit + sharedAssetScratchCredit) > maximumCaptureDiskBytes
                : checked(bytes + encoded) > maximumCaptureDiskBytes)) throw Invalid();
    }
    private void FreezeCaptureStages()
    {
        mailOutcomeHistoryOwnership?.RequireSettled(this);
        if (captureStages is null) return;
        long bytes = 0, chunks = 0;
        for (var i = 0; i < captureCount; i++)
        {
            var entry = StageAt(i);
            if (entry.LastProducer is { Active: true } || entry.LastProducer?.Actual is not { IsCompletedSuccessfully: true } ||
                entry.Fact is not { } actual || actual.PlaintextLength != entry.ChargedBytes ||
                actual.PlaintextLength > entry.Declaration.ExpectedPlaintextLength) throw Invalid();
            bytes = checked(bytes + actual.PlaintextLength);
            chunks = checked(chunks + (actual.PlaintextLength + ProfileTransferEnvelopeLimits.PlaintextChunkBytes - 1) /
                ProfileTransferEnvelopeLimits.PlaintextChunkBytes);
        }
        if (captureObservations != 1 || bytes != chargedCaptureBytes || chunks != chargedCaptureChunks) throw Invalid();
        RequireCaptureBudget(captureCount, bytes, chunks);
    }

    public int Count
    {
        get
        {
            if (captureStages is null) return stages.Length;
            lock (gate) return captureCount;
        }
    }
    public StageProducer GetProducer(int index)
    {
        lock (gate)
        {
            if (closing || (uint)index >= (uint)StageCount) throw Invalid();
            return StageAt(index).Producer;
        }
    }

    /// <summary>Only this privately issued producer can access its actual stage.</summary>
    public sealed class StageProducer
    {
        internal readonly StageEntry entry;
        internal StageProducer(StageEntry entry) => this.entry = entry;
        public Task CreateAsync(CancellationToken token) => entry.Owner.RunStageAsync(entry,
            async () => { entry.Owner.RequireScopedPayloadFactory(entry); await entry.Stage.CreateAsync(token).ConfigureAwait(false); return true; }, token);
        public Task WriteAsync(ReadOnlyMemory<byte> borrowedChunk, CancellationToken token) => entry.Owner.RunStageAsync(entry,
            async () => { await entry.Stage.WriteAsync(borrowedChunk, token).ConfigureAwait(false); return true; }, token,
            capturedWriteLength: borrowedChunk.Length);
        public Task<ProfileExportPrivateStage.StageFact> SealAsync(CancellationToken token) => entry.Owner.RunStageAsync(entry,
            async () =>
            {
                var fact = await entry.Stage.SealAsync(token).ConfigureAwait(false);
                entry.Fact = fact; // Actual known result, before any later cleanup.
                return fact;
            }, token);
    }

    internal sealed class StageEntry
    {
        internal readonly ProfileExportOutputRegistry Owner;
        internal readonly int Index;
        internal readonly StageDeclaration Declaration;
        internal readonly StageProducer Producer;
        internal readonly bool Captured;
        internal AssetPackProducer? Pack;
        internal ProjectedSqlTableRead? ProjectedRead;
        internal bool ProjectedOwnerAdmitted;
        internal long ChargedBytes, ChargedChunks;
        internal ProfileExportPrivateStage Stage = null!;
        internal ProfileExportPrivateStage.StageFact? Fact;
        internal Frame? LastProducer;
        internal ProfileTransferOwnedFile? FileOwner;
        internal StageEntry(ProfileExportOutputRegistry owner, int index, StageDeclaration declaration, bool captured = false)
        { Owner = owner; Index = index; Declaration = declaration; Captured = captured; Producer = new(this); }
        internal void RequireExact(ProfileExportPrivateStage actualStage, ProfileTransferOwnedFile actualFile)
        {
            Owner.RequireStage(this);
            if (!ReferenceEquals(Stage, actualStage) || !ReferenceEquals(FileOwner, actualFile)) throw Invalid();
        }
    }

    internal sealed class Frame(ProfileExportOutputRegistry owner, Frame? parent, EnvelopeEntry? envelope, bool retirement)
    {
        internal readonly ProfileExportOutputRegistry Owner = owner;
        internal readonly Frame? Parent = parent;
        internal readonly EnvelopeEntry? Envelope = envelope;
        internal readonly bool Retirement = retirement;
        internal bool Active;
        internal Task? Actual, ActualBody;
    }

    private void RequireStage(StageEntry entry)
    {
        if (!ReferenceEquals(entry.Owner, this) || (uint)entry.Index >= (uint)StageCount ||
            !ReferenceEquals(StageAt(entry.Index), entry)) throw Invalid();
    }
    private Task<T> RunStageAsync<T>(StageEntry entry, Func<Task<T>> producer, CancellationToken token,
        int? capturedWriteLength = null)
    {
        if (!entry.Captured) return RunStageCoreAsync(entry, producer, token, capturedWriteLength);
        try { return RunStageCoreAsync(entry, producer, token, capturedWriteLength); }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }
    private Task<T> RunStageCoreAsync<T>(StageEntry entry, Func<Task<T>> producer, CancellationToken token,
        int? capturedWriteLength)
    {
        RequireNotCurrentProducer(); token.ThrowIfCancellationRequested();
        TaskCompletionSource start; Task<T> actual; Frame frame;
        lock (gate)
        {
            RequireStage(entry);
            if (closing || envelope is not null || captureFrozen || firstBodyFailure is not null || firstRetirementFailure is not null ||
                entry.ProjectedRead is not null ||
                entry.LastProducer is { Active: true } || entry.LastProducer?.Actual is { IsCompleted: false }) throw Invalid();
            var charge = PrepareCaptureCharge(entry, capturedWriteLength);
            frame = new(this, current.Value, null, false);
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = RunActualAsync(frame, start.Task, producer);
            if (charge is { } reserved)
            {
                // Retain admitted growth even on failed/partial native writes.
                entry.ChargedBytes = reserved.EntryBytes; entry.ChargedChunks = reserved.EntryChunks;
                chargedCaptureBytes = reserved.AllBytes; chargedCaptureChunks = reserved.AllChunks;
            }
            frame.Actual = actual; frame.Active = true; entry.LastProducer = frame;
        }
        start.TrySetResult(); return actual;
    }
    private async Task<T> RunActualAsync<T>(Frame frame, Task start, Func<Task<T>> producer)
    {
        await start.ConfigureAwait(false); Exception? first = null; T? result = default;
        try
        {
            current.Value = frame;
            var actual = producer(); frame.ActualBody = actual;
            result = await actual.ConfigureAwait(false);
        }
        catch (Exception error) { first = error; RecordBodyFailure(error); }
        finally
        {
            try { current.Value = frame.Parent; }
            catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            lock (gate) frame.Active = false; // Exact task remains retained through settlement.
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result!;
    }

    /// <summary>
    /// Owns the output after the actual retained entry is admitted, including a later handoff failure. Source binding is historical
    /// data; complete-profile issuing/coverage belongs to the actual assembler.
    /// </summary>
    public ProfileTransferOperation<ProfileTransferAcknowledgement> StartEnvelope(
        ProfileTransferSourceBinding source, ProfileTransferOwnedFile ownedUnpublishedOutput,
        ProfileTransferKey borrowedUserRecoveryKey, CancellationToken token)
    {
        RequireNotCurrentProducer(); token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(ownedUnpublishedOutput);
        ArgumentNullException.ThrowIfNull(borrowedUserRecoveryKey);
        lock (gate)
        {
            if (closing || envelope is not null || firstBodyFailure is not null || firstRetirementFailure is not null) throw Invalid();
            mailOutcomeHistoryOwnership?.RequireSettled(this);
            for (var i = 0; i < StageCount; i++) StageAt(i).Pack?.RequireNotCurrentUse();
            referenceSpool?.RequireConfirmedPhysicalRetirement();
            for (var i = 0; i < StageCount; i++) StageAt(i).ProjectedRead?.RequireConfirmedBorrowerClose();
            RequireCaptureObservationsRetiredForEnvelope();
            RequireEnvelopeSharedCredits();
            FreezeCaptureStages();
            var items = new ProfileTransferItem[StageCount];
            for (var i = 0; i < StageCount; i++)
            {
                var entry = StageAt(i);
                if (entry.LastProducer is { Active: true } || entry.LastProducer?.Actual is not { IsCompletedSuccessfully: true } ||
                    entry.Fact is not { } fact || fact.PlaintextLength !=
                    (entry.Captured ? entry.ChargedBytes : entry.Declaration.ExpectedPlaintextLength)) throw Invalid();
                items[i] = new(entry.Declaration.ItemId, entry.Declaration.Kind, entry.Declaration.PayloadSchemaVersion,
                    fact.PlaintextLength, fact.PlaintextSha256);
            }
            var manifest = new ProfileTransferManifest(source, items,usesTrackedSendSyntax:
                items.Any(item => item.Kind == ProfileTransferPayloadKind.SourceSnapshotObservations &&
                    ProfileTransferCaptureArchiveCodec.HasTrackedSendSyntax(item.PayloadSchemaVersion)));
            ProfileTransferManifestCodec.Validate(manifest); // Pure complete preflight, no output write.
            if (captureStages is not null) captureFrozen = true;
            ownedUnpublishedOutput.RequireBindableOutput();
            var admitted = new EnvelopeEntry(this, manifest, ownedUnpublishedOutput, borrowedUserRecoveryKey);
            envelope = admitted; // All registry/working/output ownership precedes take and E7 factories.
            try
            {
                ownedUnpublishedOutput.BindEnvelopeOutput(admitted);
                var sources = new ProfileTransferSourceItem[StageCount];
                for (var i = 0; i < StageCount; i++)
                {
                    var entry = StageAt(i);
                    var owner = ProfileTransferOwnedFile.ReserveStagedSource(entry, admitted);
                    entry.FileOwner = owner; entry.Stage.BindEnvelopeOwner(entry, owner);
                    sources[i] = new(items[i], owner);
                }
                admitted.Sources = new(sources);
                admitted.Operation = ProfileTransferEnvelopeCodec.StartStagedWrite(admitted, token);
                admitted.ActualProducer = admitted.Operation.ProducerSettlement;
                admitted.Start.TrySetResult(); return admitted.Operation;
            }
            catch (Exception error)
            {
                admitted.RecordBody(error); admitted.Start.TrySetException(error);
                // The exact unstarted/failed entry, stages and output remain held.
                throw;
            }
        }
    }

    internal sealed class EnvelopeEntry
    {
        internal readonly ProfileExportOutputRegistry Owner;
        internal readonly ProfileTransferManifest Manifest;
        internal readonly ProfileTransferOwnedFile Output;
        internal readonly ProfileTransferKey Key;
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ProfileTransferEnvelopeCodec.StagedWriteResources Resources;
        internal ProfileTransferSourceSet? Sources;
        internal ProfileTransferOperation<ProfileTransferAcknowledgement>? Operation;
        internal Task? ActualProducer, ActualBody;
        internal Frame? Frame;
        internal ProfileTransferAcknowledgement? Known;
        internal Exception? FirstBody, FirstRetirement;
        internal EnvelopeEntry(ProfileExportOutputRegistry owner, ProfileTransferManifest manifest,
            ProfileTransferOwnedFile output, ProfileTransferKey key)
        { Owner = owner; Manifest = manifest; Output = output; Key = key; Resources = new(this); }
        internal void RequireRegistered()
        { lock (Owner.gate) if (!ReferenceEquals(Owner.envelope, this)) throw Invalid(); }
        internal void RequireNotCurrentProducer() => Owner.RequireNotCurrentProducer();
        internal void RequireFileRetirement()
        {
            RequireRegistered();
            for (var frame = current.Value; frame is not null; frame = frame.Parent)
                if (ReferenceEquals(frame.Owner, Owner) && frame.Active &&
                    (frame.Retirement || ReferenceEquals(frame.Envelope, this))) return;
            throw Invalid();
        }
        internal Task<ProfileTransferAcknowledgement> RunAsync(Func<Task<ProfileTransferAcknowledgement>> producer)
        {
            RequireRegistered();
            var frame = new Frame(Owner, current.Value, this, false);
            var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = Owner.RunActualAsync(frame, admitted.Task, producer);
            Frame = frame; frame.Actual = actual; frame.Active = true; ActualBody = actual;
            admitted.TrySetResult(); return actual;
        }
        internal void RecordBody(Exception error) { FirstBody ??= error; Owner.RecordBodyFailure(error); }
        internal void RecordRetirement(Exception error) { FirstRetirement ??= error; Owner.RecordRetirementFailure(error); }
        internal void RecordKnown(ProfileTransferAcknowledgement known) => Known = known;
    }

    internal void RecordBodyFailure(Exception error)
    { lock (gate) firstBodyFailure ??= error; try { recordBody(error); } catch { } }
    internal void RecordRetirementFailure(Exception error)
    { lock (gate) firstRetirementFailure ??= error; try { recordRetirement(error); } catch { } }
    private void RequireNotCurrentProducer()
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, this) && frame.Active) throw Invalid();
    }
    public ValueTask DisposeAsync()
    {
        captureObservationReceiver?.RequireNotCurrentUse();
        photoContextSpool?.RequireNotCurrentUse();
        historicalReferenceSpool?.RequireNotCurrentUse();
        referenceSpool?.RequireNotCurrentUse(); // Reject the actual child-to-parent close before cache admission.
        assetLedger?.RequireNotCurrentUse();
        for (var i = 0; i < StageCount; i++)
        {
            StageAt(i).Pack?.RequireNotCurrentUse();
            StageAt(i).ProjectedRead?.RequireNotCurrentUse();
        }
        RequireNotCurrentProducer();
        TaskCompletionSource start; Task actual;
        lock (gate)
        {
            if (close is not null) return new(close);
            // Reserve snapshots and blocked actual close before publishing admission.
            var producers = new Task?[StageCount];
            for (var i = 0; i < StageCount; i++) producers[i] = StageAt(i).LastProducer?.Actual;
            var selectedEnvelope = envelope;
            var frame = new Frame(this, current.Value, selectedEnvelope, true);
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = CloseActualAsync(frame, start.Task, producers, selectedEnvelope);
            frame.Actual = actual; frame.Active = true; closing = true; close = actual;
        }
        start.TrySetResult(); return new(actual);
    }
    private async Task CloseActualAsync(Frame frame, Task start, Task?[] producers, EnvelopeEntry? selectedEnvelope)
    {
        await start.ConfigureAwait(false); Exception? first = null;
        try
        {
            current.Value = frame;
            foreach (var actual in producers)
                if (actual is not null) try { await actual.ConfigureAwait(false); } catch { /* Historical A retained separately. */ }
            if (selectedEnvelope?.ActualProducer is { } actualEnvelope)
                try { await actualEnvelope.ConfigureAwait(false); } catch { /* Real entry stores A and known ACK before B. */ }
            // Exact staged-row consumers settle and their projections retire
            // before any private material owner or payload descriptor can close.
            for (var i = 0; i < producers.Length; i++)
                if (StageAt(i).ProjectedRead is { } projected)
                    try { await projected.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            if (selectedEnvelope is not null)
            {
                try { await selectedEnvelope.Resources.CloseAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            }
            // Genuine historical SDK/native/file/map/SHM owners settle before
            // source/key copies or persistent Registry capacity can retire.
            try { await CloseActualHistoricalNamespaceAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            if (captureObservationReceiver is { } observations)
            {
                try { await observations.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            }
            if (photoContextSpool is { } photo)
            {
                try { await photo.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            }
            if (historicalReferenceSpool is { } historyScratch)
            {
                try { await historyScratch.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            }
            if (assetLedger is { } assets)
            {
                try { await assets.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            }
            if (referenceSpool is { } scratch)
            {
                // Actual scratch consumers settle before the child closes. Its cached
                // failure stays held while independent output retirements are attempted.
                try { await scratch.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            }
            try { await CloseScopedOrphanReferencesAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            // Independent stage owners are all attempted; no source lease or
            // enclosing output consumer is joined by a producer/child owner.
            for (var i = producers.Length - 1; i >= 0; i--)
            {
                try
                {
                    var entry = StageAt(i);
                    if (entry.Pack is { } pack)
                    {
                        try { await pack.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
                    }
                    if (entry.FileOwner is { } owner && selectedEnvelope is not null)
                        await owner.RetireSelectedAsync(selectedEnvelope).ConfigureAwait(false);
                    else await entry.Stage.DisposeAsync().ConfigureAwait(false);
                    NoteScopedPayloadPhysicalClose(entry);
                }
                catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            }
            if (selectedEnvelope is not null)
                try { await selectedEnvelope.Output.RetireSelectedAsync(selectedEnvelope).ConfigureAwait(false); }
                catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            if (scopedSchedule is { } schedule)
                try { await schedule.CloseUnactivatedSlotsAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            lock (gate) first ??= firstRetirementFailure;
        }
        catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
        finally
        {
            try { current.Value = frame.Parent; }
            catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            lock (gate) frame.Active = false;
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private static InvalidOperationException Invalid() => new("The actual staged export owner or finite budget is unavailable.");
}
