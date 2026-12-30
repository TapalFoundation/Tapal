using System.Runtime.ExceptionServices;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.App.Services;

/// <summary>Configured source and copied-output custody for profile capture.
/// This foundation supplies no whole Prepared result, destination or restore grant.</summary>
public sealed partial class ProfileExportCoordinator : IAsyncDisposable
{
    private readonly ProfileMutationDomain domain;
    private readonly object gate = new();
    private readonly Operation?[] operations = new Operation?[16];
    private Sources? sources;
    private Task? close, closeRunner, actualCaptureWorkerQuiescence;
    private bool closing;
    private Exception? firstRetirement;
    private static readonly AsyncLocal<Frame?> current = new();
    private sealed class Frame(ProfileExportCoordinator sourceOwner, object actual, Frame? parent)
    {
        internal readonly ProfileExportCoordinator SourceOwner = sourceOwner;
        internal readonly object Actual = actual;
        internal readonly Frame? Parent = parent;
        internal bool Live;
        internal Frame(Operation owner, Frame? parent) : this(owner.owner, owner, parent) { }
    }
    private sealed record Sources(SqliteLocalMailStore Mail, SqliteLocalTaskStore Tasks,
        ProfileDocumentCapture Documents, ContactProviderPhotoService Photos,
        BackgroundSyncRuntime Worker, IPlatformServices Platform, ProfileSoundAssetCapture? Sound);

    // Pure memory; selected composition retains this before BuildCore/DI/header
    // callbacks. Actual read authority still comes only from configured issuers.
    public ProfileExportCoordinator(ProfileMutationDomain actualDomain) =>
        domain = actualDomain ?? throw new ArgumentNullException(nameof(actualDomain));

    public void BindConfiguredSources(SqliteLocalMailStore actualMail, SqliteLocalTaskStore actualTasks,
        ProfileDocumentCapture actualDocuments, ContactProviderPhotoService actualPhotos,
        BackgroundSyncRuntime actualWorker, IPlatformServices actualPlatform, ProfileSoundAssetCapture? actualSound)
    {
        ArgumentNullException.ThrowIfNull(actualMail); ArgumentNullException.ThrowIfNull(actualTasks);
        ArgumentNullException.ThrowIfNull(actualDocuments); ArgumentNullException.ThrowIfNull(actualPhotos);
        ArgumentNullException.ThrowIfNull(actualWorker); ArgumentNullException.ThrowIfNull(actualPlatform);
        lock (gate)
        {
            if (closing || sources is not null) throw Held();
            sources = new(actualMail, actualTasks, actualDocuments, actualPhotos, actualWorker, actualPlatform, actualSound);
        }
    }
    // Internal source capture; the UI route below supplies no destination or
    // Prepared authority. Existing explicit-budget callers keep their policy.
    internal Task<CopiedCapture> CaptureFoundationAsync(ProfileManagedBlobSourceRead.CensusBudget finiteMailboxCensus,
        CancellationToken token, ProfileManagedBlobSourceRead.CensusBudget? finitePhotoCensus = null,
        PhotoContextSpool.Budget? finitePhotoTapes = null, long finiteManagedPayloadBytes = 0,
        ProfileTransferMailOutcomeHistoryBudget? finiteMailOutcomeHistory = null,
        ProfileManagedBlobSourceRead.CensusBudget? finiteHistoricalCensus = null,
        SqliteLocalMailStore.ProfileRecoveryRootCapture.HistoricalSqlReadBudget? finiteHistoricalSql = null,
        int finiteHistoricalEpisodes = 0)
    {
        var actual = ReserveFoundationOperation(finiteMailboxCensus, token, finitePhotoCensus,
            finitePhotoTapes, finiteManagedPayloadBytes, finiteMailOutcomeHistory,
            finiteHistoricalCensus, finiteHistoricalSql, finiteHistoricalEpisodes);
        return actual.Start();
    }
    private Operation ReserveFoundationOperation(ProfileManagedBlobSourceRead.CensusBudget finiteMailboxCensus,
        CancellationToken token, ProfileManagedBlobSourceRead.CensusBudget? finitePhotoCensus,
        PhotoContextSpool.Budget? finitePhotoTapes, long finiteManagedPayloadBytes,
        ProfileTransferMailOutcomeHistoryBudget? finiteMailOutcomeHistory,
        ProfileManagedBlobSourceRead.CensusBudget? finiteHistoricalCensus,
        SqliteLocalMailStore.ProfileRecoveryRootCapture.HistoricalSqlReadBudget? finiteHistoricalSql,
        int finiteHistoricalEpisodes)
    {
        RequireNotCurrentCaptureProducer(); domain.RequireNotCurrentDomainProducer(); token.ThrowIfCancellationRequested();
        Operation actual;
        lock (gate)
        {
            if (closing || sources is null || firstRetirement is not null) throw Held();
            var slot = Array.FindIndex(operations, static value => value is null);
            if (slot < 0) throw Held();
            actual = new Operation(this, sources, finiteMailboxCensus, token, finitePhotoCensus, finitePhotoTapes, finiteManagedPayloadBytes, finiteMailOutcomeHistory, finiteHistoricalCensus, finiteHistoricalSql, finiteHistoricalEpisodes);
            operations[slot] = actual; // Before registry/pause/read/stage factories.
        }
        return actual;
    }
    // Finite product policy, consumed by the original Census, SQL borrower,
    // Photo spool and cumulative Registry schedule before their factories.
    // These are refusal ceilings, not a claim that every combination fits or
    // that the CLR's transient heap is fully described by payload charges.
    internal Task<CopiedCapture> CaptureConfiguredSourceReadinessAsync(bool includeHistoricalSources,
        CancellationToken token, out IAsyncDisposable? actualOwnership)
    {
        actualOwnership = null;
        const long MiB = 1024L * 1024;
        const int depth = 64;
        const long mailboxNames = 16 * MiB, photoNames = 4 * MiB;
        const long contentWorking = 2L * 65536 + 256 + 80 + 32;
        // Retained root/name receivers, bounded traversal frames, copied content
        // slabs and per-leaf graph allowance stay inside the real census charge.
        var mailboxWorking = checked(2 * mailboxNames + 4 * 65536 +
            512L * (depth + 1) + contentWorking + 16384);
        var photoWorking = checked(2 * photoNames + 4 * 65536 + 512L * 33);
        var mailbox = new ProfileManagedBlobSourceRead.CensusBudget(depth, depth + 4,
            65536, mailboxNames, mailboxWorking)
            { MaximumFiles = 32768, MaximumPhysicalBytes = 4L * 1024 * MiB };
        var photo = new ProfileManagedBlobSourceRead.CensusBudget(32, 36,
            16384, photoNames, photoWorking)
            { MaximumFiles = 8192, MaximumPhysicalBytes = 512 * MiB };
        var tapes = new PhotoContextSpool.Budget(64 * MiB, 65536, 64 * MiB, 65536, 256);
        var historical = includeHistoricalSources ? mailbox with { } : null;
        var historicalSql = includeHistoricalSources ?
            new SqliteLocalMailStore.ProfileRecoveryRootCapture.HistoricalSqlReadBudget(1, 8, 8 * MiB)
                { UsesTrackedSendPortableSyntax = true } : null;
        // The shared graph/page workspace is another finite ceiling. The
        // unchanged Registry debits each actual owner/slot and can refuse sooner.
        var projectedSqlReadPeak = checked(ProfileTransferQueuedProjection.MaximumSqlRecordReadBytes +
            2L * ProfileTransferQueuedProjection.MaximumSqlRecordWireBytes +
            64L * ProfileLogicalSqlLimits.MaximumColumns + 8192 +
            (3L * 4096 + 8L * ProfileLogicalSqlLimits.MaximumColumns + 128) * IntPtr.Size);
        var managed = checked(64 * MiB + projectedSqlReadPeak + mailboxWorking + photoWorking +
            (historical?.MaximumWorkingBytes ?? 0) + (historicalSql?.MaximumWorkingBytes ?? 0));
        var actual = ReserveFoundationOperation(mailbox, token, photo, tapes, managed,
            null, historical, historicalSql, includeHistoricalSources ? 8 : 0);
        actualOwnership = actual; // Same original operation, before Start can throw or run.
        return actual.Start();
    }
    // Explicit internal canonical-current source route. It is still not a
    // whole Prepared export; unsupported legacy/removal/history forms hold it.
    internal Task<CopiedCapture> CaptureCanonicalCurrentFoundationAsync(
        ProfileManagedBlobSourceRead.CensusBudget finiteMailboxCensus,
        ProfileManagedBlobSourceRead.CensusBudget finitePhotoCensus,
        PhotoContextSpool.Budget finitePhotoTapes, long finiteManagedPayloadBytes, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(finitePhotoCensus); ArgumentNullException.ThrowIfNull(finitePhotoTapes);
        if (finiteManagedPayloadBytes <= 0) throw Held();
        return CaptureFoundationAsync(finiteMailboxCensus, token, finitePhotoCensus, finitePhotoTapes, finiteManagedPayloadBytes);
    }
    public void RequireNotCurrentCaptureProducer()
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (frame.Live && ReferenceEquals(frame.SourceOwner, this)) throw Held();
    }
    public ValueTask DisposeAsync()
    {
        RequireNotCurrentCaptureProducer(); domain.RequireNotCurrentDomainProducer();
        TaskCompletionSource start, completion; Operation?[] retained;
        lock (gate)
        {
            if (close is not null) return new(close);
            closing = true; retained = operations.ToArray();
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            close = completion.Task; closeRunner = CloseCoreAsync(start.Task, retained, completion);
        }
        start.TrySetResult(); return new(completion.Task);
    }
    private async Task CloseCoreAsync(Task start, Operation?[] retained, TaskCompletionSource completion)
    {
        Exception? first = null;
        try
        {
            await start.ConfigureAwait(false);
            if (composerCloseCoverage is { } coverage)
                try { await coverage.ReleaseAndJoinAsync(shutdown: true).ConfigureAwait(false); }
                catch (Exception error) { first ??= error; lock (gate) firstRetirement ??= error; }
            foreach (var actual in retained)
                if (actual is not null) try { await actual.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; lock (gate) firstRetirement ??= error; }
            if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
        }
        catch (Exception error) { lock (gate) firstRetirement ??= error; completion.TrySetException(first ?? error); }
    }
    private Task? captureWorkerQuiescenceRunner, actualCapturedWorkerQuiesce;
    private Task StopCapturedWorkerForCompositionCloseAsync(BackgroundSyncRuntime actualWorker,
        BackgroundSyncRuntime.ProfileCaptureWorkerPause actualPause)
    {
        // Real Source-issued pause provides the synchronous self/ancestor guard
        // before any Quiesce callback. Its join is not the encompassing capture.
        var actualDrain = actualPause.JoinAsync(CancellationToken.None);
        TaskCompletionSource start, completion;
        lock (gate)
        {
            if (!closing) return Task.CompletedTask;
            if (sources is null || !ReferenceEquals(sources.Worker, actualWorker)) throw Held();
            if (actualCaptureWorkerQuiescence is not null) return actualCaptureWorkerQuiescence;
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actualCaptureWorkerQuiescence = completion.Task;
            captureWorkerQuiescenceRunner = StopCapturedWorkerCoreAsync(start.Task, actualWorker, actualDrain, completion);
        }
        start.TrySetResult(); return completion.Task;
    }
    private async Task StopCapturedWorkerCoreAsync(Task start, BackgroundSyncRuntime actualWorker,
        Task actualDrain, TaskCompletionSource completion)
    {
        try
        {
            await start.ConfigureAwait(false);
            // Quiesce revokes the actual pause's resume under its lifecycle gate.
            // Stop joins only its own worker drain, which does not join capture.
            actualCapturedWorkerQuiesce = actualWorker.QuiesceAsync(CancellationToken.None);
            await actualCapturedWorkerQuiesce.ConfigureAwait(false); await actualDrain.ConfigureAwait(false); completion.TrySetResult();
        }
        catch (Exception error) { lock (gate) firstRetirement ??= error; completion.TrySetException(error); }
    }
    private void ForgetClosed(Operation actual)
    {
        lock (gate)
            for (var i = 0; i < operations.Length; i++)
                if (ReferenceEquals(operations[i], actual)) { operations[i] = null; return; }
    }

    // Actual owner remains strongly held by the coordinator. These copied facts
    // are inert; this result cannot be supplied as a Prepared or source issuer.
    internal sealed class CopiedCapture : IAsyncDisposable
    {
        private readonly IAsyncDisposable operation;
        internal CopiedCapture(IAsyncDisposable operation, ProfileExportAssetLedger.CapturedSqlNamespace sqlNamespace,
            ProfileManagedBlobSourceRead.CensusObservation mailboxCensus)
        { this.operation = operation; SqlNamespace = sqlNamespace; MailboxCensus = mailboxCensus; }
        internal ProfileExportAssetLedger.CapturedSqlNamespace SqlNamespace { get; }
        internal ProfileManagedBlobSourceRead.CensusObservation MailboxCensus { get; }
        internal long? CanonicalCurrentPhotoPairs { get; init; }
        internal ProfileExportPrivateStage.StageFact? SourceObservationStage { get; set; }
        internal ProfileTransferCaptureSummary? SourceObservationSummary { get; set; }
        // Recovery, complete historical relationship resolution, every provider/
        // native host and matching restore remain open. DocumentAsset sound
        // links are inert captured data, never complete source/Prepared authority.
        internal bool CompleteConfiguredSourceCoverage => false;
        internal IReadOnlyList<string> RemainingSourceIntegration => Array.AsReadOnly(new[]
        {
            "Same-source historical relationship lookup and asynchronous scoped resolution",
            "Same-capture published Mail body correspondence and portable recovery policy",
            CanonicalCurrentPhotoPairs is null ? "Photo sidecar/provider-URI versus SQL cache-path pairing and current/history disposition" :
                "Photo legacy/removal/history/control/unpublished forms beyond canonical current Gmail pairs",
            "Historical Recovery engine/VFS/Data admissions and aggregate current/history capacity",
            "Imported notification sound physical source support on every target host",
            SourceObservationStage is null ? "Whole captured-observation source item" :
                "Unqualified Recovery/history and matching TPCA0002 restore of captured relations",
            "Prepared ownership, destination and matching restore"
        });
        public ValueTask DisposeAsync() => operation.DisposeAsync();
    }
    private sealed partial class Operation : IAsyncDisposable
    {
        internal readonly ProfileExportCoordinator owner;
        private readonly Sources sources;
        private readonly ProfileManagedBlobSourceRead.CensusBudget mailboxBudget;
        private readonly CancellationToken callerToken;
        private readonly ProfileManagedBlobSourceRead.CensusBudget? photoBudget;
        private readonly PhotoContextSpool.Budget? photoTapeBudget;
        private readonly long managedMemoryBudget;
        private readonly ProfileTransferMailOutcomeHistoryBudget? historyBudget;
        private readonly ProfileTransferMailOutcomeHistoryCredits? historyCredits;
        private readonly ProfileManagedBlobSourceRead.CensusBudget? historicalBudget;
        private readonly SqliteLocalMailStore.ProfileRecoveryRootCapture.HistoricalSqlReadBudget? historicalSqlBudget;
        private readonly int maximumHistoricalEpisodes, maximumCaptureItems;
        private readonly long historicalPackMaximum;
        private SqliteLocalMailStore.ProfileRecoveryRootCapture? historicalRoot;
        private Task? actualHistoricalRun, actualHistoricalClose;
        private ProfileManagedBlobSourceRead.CensusObservation? historicalCensus;
        private ProfileExportOutputRegistry.MailOutcomeHistoryOwnership? historyOwnership;
        private SqliteLocalMailStore.ProfileMailOutcomeHistoryCapture? history;
        private Task? actualHistory,actualHistoryClose;
        private PhotoContextSpool? photoSpool;
        private IAsyncDisposable? photoSqlContext;
        private Tapal.Data.Store.IProfilePhotoSourcePathMapping? photoMapping;
        private ProfileExportOutputRegistry.ProjectedSqlTableRead? contactRows, accountRows;
        private ProfileExportOutputRegistry.AssetPackProducer? managedPack, photoPack;
        private ProfileExportAssetLedger.LedgerReader.CapturedKeyGroup? photoGroup;
        private long photoGroupReferences, actualPhotoPairs, actualPhotoOccurrenceBindings, actualPhotoReceiptAppends;
        private Task? actualPhotoWork, actualPhotoGroupClose, actualPhotoPackClose, actualPhotoSpoolClose;
        private ContactProviderPhotoService.PhotoImageMaterialCaptureResult? imageInventory;
        private ContactProviderPhotoService.PhotoAuthenticatedSidecarMaterialCaptureResult? sidecarInventory;
        private readonly object gate = new();
        private readonly TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<CopiedCapture> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task producerRunner, closeRunner;
        private Task? producerBody;
        private CancellationTokenSource? cancellation;
        private BackgroundSyncRuntime.ProfileCaptureWorkerPause? workerPause;
        private IProfileMutationPause? pause;
        private ProfileMutationReadLease? mailRead, taskRead, photoRead, soundRead;
        private ProfileExportOutputRegistry? registry;
        private ProfileExportAssetLedger? ledger;
        private ProfileExportAssetLedger.GlobalCapturePhase? phase;
        private ProfileExportAssetUnion? union;
        private SqliteLocalMailStore.ProfilePortableMailCapture? sql;
        private SqliteLocalMailStore.ProfileManagedAssetCapture? managed;
        private ProfileSoundAssetCapture.ArchiveOperation? sound;
        private ProfileExportOutputRegistry.StageProducer? taskStage;
        private ProfileTransferTaskArchiveContainerCodec.Writer? taskWriter;
        private SqliteLocalTaskStore.TaskCreationCapture? taskCreationRelations;
        private Task? actualTaskCreationObservation;
        private bool taskHeader, closing, started;
        private long actualTaskRowCount;
        private Task? sourceClose, sourceCloseRunner, actualPause, actualWorkerJoin, actualSqlStart, actualDocuments, actualTasks;
        private Task? actualReferences, actualNative, actualMaterials, actualSoundRun, actualSoundUse, actualMerge;
        private Task? actualTaskCreate, actualTaskWrite, actualTaskSeal, actualRules, actualCopiedWrite;
        private Task? actualUnionClose, actualPhaseClose, actualLedgerClose, actualRegistryClose;
        private Task? actualSqlClose, actualManagedClose, actualSoundClose, actualPauseClose, actualWorkerClose, actualWorkerCompositionClose;
        private readonly Task?[] readCloses = new Task?[4];
        private readonly byte[] copiedSoundKey = new byte[102];
        private Exception? firstBody, retirement;
        internal ProfileExportAssetLedger.CapturedSqlNamespace? copiedNamespace;
        internal ProfileManagedBlobSourceRead.CensusObservation? mailboxCensus;

        internal Operation(ProfileExportCoordinator owner, Sources sources,
            ProfileManagedBlobSourceRead.CensusBudget mailboxBudget, CancellationToken token,
            ProfileManagedBlobSourceRead.CensusBudget? photoBudget, PhotoContextSpool.Budget? photoTapeBudget,
            long managedMemoryBudget, ProfileTransferMailOutcomeHistoryBudget? historyBudget,
            ProfileManagedBlobSourceRead.CensusBudget? historicalBudget,
            SqliteLocalMailStore.ProfileRecoveryRootCapture.HistoricalSqlReadBudget? historicalSqlBudget,
            int maximumHistoricalEpisodes)
        {
            this.owner = owner; this.sources = sources; this.mailboxBudget = mailboxBudget with { }; callerToken = token;
            if ((photoBudget is null) != (photoTapeBudget is null) || photoBudget is not null && managedMemoryBudget <= 0) throw Held();
            this.photoBudget = photoBudget is null ? null : photoBudget with { };
            this.photoTapeBudget = photoTapeBudget is null ? null : photoTapeBudget with { };
            this.managedMemoryBudget = managedMemoryBudget;
            this.historyBudget=historyBudget is null?null:historyBudget with { };
            if(historyBudget is not null)
            {if(photoBudget is null||photoTapeBudget is null)throw Held();historyCredits=historyBudget.RequireFiniteCredits();if(historyCredits.SourcePeak>managedMemoryBudget)throw Held();
             if(historyBudget.BodyCoverage is { } body&&body.MaximumBodyFiles>mailboxBudget.MaximumEntries)throw Held();}
            if ((historicalBudget is null) != (historicalSqlBudget is null) ||
                historicalBudget is null && maximumHistoricalEpisodes != 0) throw Held();
            maximumCaptureItems = 224;
            if (historicalBudget is not null)
            {
                // Explicit TPCA14 selection only. Legacy history/body routes
                // retain their original fixed source roster and format.
                if (photoBudget is null || historyBudget is not null || maximumHistoricalEpisodes is < 0 or > 126 ||
                    historicalSqlBudget!.MaximumLiveStatements <= 0 || historicalSqlBudget.MaximumOwnedArrays < 4 ||
                    historicalSqlBudget.MaximumWorkingBytes < 0 || historicalBudget.MaximumWorkingBytes < 0 ||
                    historicalBudget.MaximumOpenFileDescriptors <= 0 || historicalBudget.MaximumPhysicalBytes is not { } physical ||
                    physical < 0 || historicalBudget.MaximumFiles is not { } files || files < 0) throw Held();
                historicalPackMaximum = checked(106L + 104L * files + physical + 5L * (physical / 65536 + files));
                if (historicalPackMaximum > ProfileTransferEnvelopeLimits.MaximumPayloadBytes) throw Held();
                maximumCaptureItems = checked(224 + MailFutureRoutingLedgerStorageFormat.SelectedTableCount * maximumHistoricalEpisodes + 1);
                if (maximumCaptureItems > ProfileTransferEnvelopeLimits.MaximumItems) throw Held();
                this.historicalBudget = historicalBudget with { };
                this.historicalSqlBudget = historicalSqlBudget with { };
                this.maximumHistoricalEpisodes = maximumHistoricalEpisodes;
            }
            producerRunner = ProduceAsync(); closeRunner = CloseAsync(); // Both blocked before actual owner publication.
        }
        internal Task<CopiedCapture> Start()
        {
            lock (gate) { if (closing || started) throw Held(); started = true; }
            start.TrySetResult(); return completion.Task;
        }
        private void Body(Exception error)
        { if (registry?.IsRecordedCaptureRetirement(error) == true) { Retirement(error); return; } lock (gate) firstBody ??= error; }
        private void Retirement(Exception error) { lock (gate) retirement ??= error; }
        private async Task ProduceAsync()
        {
            try { producerBody = ProduceBodyAsync(); await producerBody.ConfigureAwait(false); }
            catch (Exception error) { Body(error); completion.TrySetException(error); }
        }
        private async Task ProduceBodyAsync()
        {
            await start.Task.ConfigureAwait(false);
            var frame = new Frame(this, current.Value) { Live = true }; current.Value = frame;
            CopiedCapture? result = null; Exception? first = null;
            try
            {
                lock (gate)
                {
                    if (closing) throw Held();
                    cancellation = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
                }
                var token = cancellation.Token;
                var budget = new ProfileExportAssetLedger.AssetLedgerBudget();
                var archiveNamespace = ProfileExportAssetUnion.NewItemId();
                registry = historicalBudget is not null ? ProfileExportOutputRegistry.ReserveScopedCapture(maximumCaptureItems,
                    checked(maximumCaptureItems - 224 + 256 + photoBudget!.MaximumOpenFileDescriptors +
                        mailboxBudget.MaximumOpenFileDescriptors + historicalBudget.MaximumOpenFileDescriptors),
                    ProfileTransferEnvelopeLimits.MaximumBundleBytes, 2 * ProfileTransferEnvelopeLimits.MaximumBundleBytes,
                    managedMemoryBudget, SqliteLocalMailStore.GetProfilePortableSqlAssociationSpoolBudget(), budget,
                    new[] { new ProfileExportOutputRegistry.ScopedSourceBudget(sources.Photos, 5, photoBudget.MaximumEntries,
                        photoBudget.MaximumSourceNameBytes, photoBudget.MaximumWorkingBytes, photoBudget.MaximumOpenFileDescriptors),
                        new ProfileExportOutputRegistry.ScopedSourceBudget(sources.Mail, 1, historicalBudget.MaximumEntries,
                        historicalBudget.MaximumSourceNameBytes, historicalBudget.MaximumWorkingBytes, historicalBudget.MaximumOpenFileDescriptors) },
                    Body, Retirement) : historyBudget is not null ? ProfileExportOutputRegistry.ReserveScopedCapture(224,
                    checked(256+photoBudget!.MaximumOpenFileDescriptors+mailboxBudget.MaximumOpenFileDescriptors+historyBudget.MaximumOpenDescriptors),
                    ProfileTransferEnvelopeLimits.MaximumBundleBytes,2*ProfileTransferEnvelopeLimits.MaximumBundleBytes,managedMemoryBudget,
                    SqliteLocalMailStore.GetProfilePortableSqlAssociationSpoolBudget(),budget,
                    new[]{new ProfileExportOutputRegistry.ScopedSourceBudget(sources.Photos,5,photoBudget.MaximumEntries,photoBudget.MaximumSourceNameBytes,photoBudget.MaximumWorkingBytes,photoBudget.MaximumOpenFileDescriptors),
                        new ProfileExportOutputRegistry.ScopedSourceBudget(sources.Mail,1,historyBudget.MaximumTopLevelEntries,historyBudget.MaximumSourceNameBytes,historyBudget.MaximumCensusWorkingBytes,3)},Body,Retirement) :
                photoBudget is null ? ProfileExportOutputRegistry.ReserveCapture(224, 232,
                    ProfileTransferEnvelopeLimits.MaximumBundleBytes, 2 * ProfileTransferEnvelopeLimits.MaximumBundleBytes,
                    Body, Retirement, SqliteLocalMailStore.GetProfilePortableSqlAssociationSpoolBudget(), budget) :
                    ProfileExportOutputRegistry.ReserveScopedCapture(224, checked(256 + photoBudget.MaximumOpenFileDescriptors + mailboxBudget.MaximumOpenFileDescriptors),
                        ProfileTransferEnvelopeLimits.MaximumBundleBytes, 2 * ProfileTransferEnvelopeLimits.MaximumBundleBytes,
                        managedMemoryBudget, SqliteLocalMailStore.GetProfilePortableSqlAssociationSpoolBudget(), budget,
                        new[] { new ProfileExportOutputRegistry.ScopedSourceBudget(sources.Photos, 5,
                            photoBudget.MaximumEntries, photoBudget.MaximumSourceNameBytes, photoBudget.MaximumWorkingBytes,
                            photoBudget.MaximumOpenFileDescriptors) }, Body, Retirement);
                ReserveCaptureObservations();
                if(historyBudget is not null)historyOwnership=registry.ReserveMailOutcomeHistoryOwnership(sources.Mail,historyBudget,
                    new(ProfileExportAssetUnion.NewItemId(),ProfileTransferPayloadKind.PortableAssetPack,1,historyCredits!.PackUpper),archiveNamespace);
                await ObserveDeclaredSourcesAsync(token).ConfigureAwait(false);
                if (photoBudget is not null) photoSpool = registry.ReservePhotoContextSpool(sources.Photos,
                    archiveNamespace, photoTapeBudget!);
                ledger = registry.ReserveAssetLedger(budget);
                if (observations is not null) ledger.ReserveDocumentSoundAliases();
                phase = ledger.ReserveGlobalCapturePhase(registry);
                union = ProfileExportAssetUnion.Reserve(registry, ledger, phase, Body, Retirement);
                if (observations is { } sourceObservations) union.BindCopiedPayloadObserver(sourceObservations.ObserveCopiedDocumentAsync);
                workerPause = sources.Worker.ReserveProfileCapturePause();
                actualWorkerJoin = workerPause.JoinAsync(token); await actualWorkerJoin.ConfigureAwait(false);
                var admitted = owner.domain.PauseWritersAsync(token); actualPause = admitted;
                // Retain the issued pause even if external cancellation arrives
                // during its real physical acquisition; admission itself settles.
                pause = await admitted.ConfigureAwait(false); token.ThrowIfCancellationRequested();
                mailRead = sources.Mail.RetainProfileCaptureRead(owner.domain, pause);
                if (historicalBudget is not null)
                {
                    historicalRoot = sources.Mail.ReserveHistoricalRecoveryRootCapture(mailRead, historicalBudget,
                        registry, maximumHistoricalEpisodes, consumeConfiguredCensusCapacity: true);
                    var observer = observations ?? throw Held();
                    historicalRoot.BindConfiguredCaptureObservationConsumers(observer.ObserveHistoricalRosterAsync,
                        observer.DeclareHistoricalEpisodeAsync, observer.StartHistoricalEpisodeAsync, observer.ObserveHistoricalPayloadAsync,
                        observer.ObserveHistoricalTableAsync, observer.ObserveHistoricalSourceAsync,
                        observer.ObserveHistoricalRelationAsync, observer.ObserveHistoricalPackAsync,
                        observer.ObserveHistoricalRecordAsync);
                }
                if(historyOwnership is not null)
                {history=sources.Mail.ReserveMailOutcomeHistoryCapture(mailRead,registry,historyOwnership);
                 await (observations??throw Held()).Receiver.DeclareActualPackPayloadAsync(this,history.ActualPack,8,0,1,token).ConfigureAwait(false);}
                taskRead = sources.Tasks.RetainProfileCaptureRead(owner.domain, pause);
                if (observations is not null)
                    taskCreationRelations = sources.Tasks.ReserveTaskCreationCapture(taskRead, union.OutputResources, registry);
                photoRead = sources.Photos.RetainProfileCaptureRead(pause);
                if (sources.Sound is { } actualSound) soundRead = actualSound.RetainCaptureRead(pause);
                var plans = SqliteLocalMailStore.GetProfilePortableSqlCaptureTableNames()
                    .Select(name => new SqliteLocalMailStore.ProfilePortableMailTablePlan(name, ProfileExportAssetUnion.NewItemId(),
                        ProfileTransferEnvelopeLimits.MaximumPayloadBytes)).ToArray();
                sql = sources.Mail.ReserveProfilePortableSqlCaptureWithAssociationLedger(mailRead, registry, plans);
                if (observations is { } sqlObservations)
                    sources.Mail.BindProfileCaptureObservationConsumers(sql, registry, sqlObservations.ObserveSqlSourceAsync,
                        sqlObservations.ObserveSqlPayloadAsync, sqlObservations.ObserveSqlTableAsync, sqlObservations.ObserveSqlRelationAsync);
                if (photoSpool is not null)
                {
                    photoMapping = sources.Photos.ReserveProfilePhotoRootMapping(photoRead);
                    photoSqlContext = sources.Mail.ReserveCurrentPhotoSourceContext(sql, registry, photoSpool, photoMapping);
                }
                if(historyBudget?.BodyCoverage is not null)
                {
                    managed=sources.Mail.ReserveProfileManagedAssetCaptureWithBodyCoverage(mailRead,pause,registry,ledger,sql,mailboxBudget,
                        new(ProfileExportAssetUnion.NewItemId(),ProfileTransferPayloadKind.PortableAssetPack,1,historyCredits!.BodyCoverage!.BodyPackUpper),archiveNamespace,history??throw Held());
                }
                else
                {
                managed = sources.Mail.ReserveProfileManagedAssetCaptureWithCapturedUnion(mailRead, pause, registry, ledger,
                    sql, mailboxBudget, new(ProfileExportAssetUnion.NewItemId(), ProfileTransferPayloadKind.PortableAssetPack, 1,
                        ProfileTransferEnvelopeLimits.MaximumPayloadBytes), archiveNamespace);
                }
                managedPack = managed.ActualCapturePack;
                if (observations is { } managedObservations)
                {
                    await managedObservations.Receiver.DeclareActualPackPayloadAsync(this, managed.ActualCapturePack, 4, 0, 1, token).ConfigureAwait(false);
                    managed.BindActualClosedRecordObserver(managedObservations.ObserveClosedManagedAsync);
                    if(historyBudget?.BodyCoverage is not null)
                        await managedObservations.Receiver.SelectMailBodyCoverageAsync(this,(history??throw Held()).ActualPack,managed.ActualCapturePack,token).ConfigureAwait(false);
                }
                if (sources.Sound is { } configuredSound)
                    sound = configuredSound.ReserveArchiveCapture(soundRead!, registry, ledger);
                if (photoSpool is not null)
                { actualPhotoWork = photoSpool.CreateAsync(token); await actualPhotoWork.ConfigureAwait(false); }
                actualSqlStart = sql.StartAsync(token); await actualSqlStart.ConfigureAwait(false);
                actualDocuments = sources.Documents.CaptureForAssetTransferAsync(pause, registry, ledger, union.OutputResources,
                    (entry, _, ct) => union.CopyDocumentAsync(entry, ct),
                    (entry, _, _) => { union.CopyComposer(entry); return Task.CompletedTask; }, token, photoSpool, observations is null ? null : observations.ObserveRawDocumentsAsync);
                await actualDocuments.ConfigureAwait(false);
                taskStage = registry.ReserveCaptureItem(new(ProfileExportAssetUnion.NewItemId(),
                    ProfileTransferPayloadKind.PortableConfigurationArchive, 1, ProfileTransferTaskArchiveContainerCodec.MaximumContainerBytes));
                actualTaskCreate = taskStage.CreateAsync(token); await actualTaskCreate.ConfigureAwait(false);
                taskWriter = ProfileTransferTaskArchiveContainerCodec.CreateWriter(taskStage.WriteAsync);
                actualTasks = sources.Tasks.CaptureTaskForPortableTransferAsync(taskRead, union.OutputResources,
                    async (rows, projection, ct) =>
                    {
                        if (!taskHeader)
                        { actualTaskWrite = taskWriter.WriteHeaderAsync(projection, ct); await actualTaskWrite.ConfigureAwait(false); taskHeader = true; }
                        actualTaskWrite = taskWriter.WritePageAsync(projection, rows, ct); await actualTaskWrite.ConfigureAwait(false);
                        actualTaskRowCount = checked(actualTaskRowCount + rows.Count);
                    }, async (metadata, projection, ct) =>
                    {
                        if (!taskHeader)
                        { actualTaskWrite = taskWriter.WriteHeaderAsync(projection, ct); await actualTaskWrite.ConfigureAwait(false); taskHeader = true; }
                        if (observations is { } taskObservations)
                            await taskObservations.ObserveTaskMetadataAsync(metadata, ct).ConfigureAwait(false);
                        actualTaskWrite = taskWriter.WriteMetadataAndTerminalAsync(projection, union.CopyTaskMetadata(metadata), ct);
                        await actualTaskWrite.ConfigureAwait(false);
                    }, token, taskCreationRelations);
                await actualTasks.ConfigureAwait(false);
                actualTaskSeal = taskStage.SealAsync(token); await actualTaskSeal.ConfigureAwait(false);
                if (observations is { } taskPayloadObservations)
                {
                    await taskPayloadObservations.DeclareTaskAsync(token).ConfigureAwait(false);
                    await taskPayloadObservations.DeclareLateTaskMetadataAsync(token).ConfigureAwait(false);
                    if (taskCreationRelations is not null)
                    {
                        actualTaskCreationObservation = taskCreationRelations.ReplayCapturedCoordinatesAsync(
                            taskPayloadObservations.ObserveTaskCreationAsync, token);
                        await actualTaskCreationObservation.ConfigureAwait(false);
                    }
                }
                actualRules = sql.CaptureRulesArchiveAsync(ProfileExportAssetUnion.NewItemId(),
                    ProfileTransferEnvelopeLimits.MaximumPayloadBytes, null, token);
                await actualRules.ConfigureAwait(false);
                if (observations is { } rulesObservations)
                {
                    await sources.Mail.ObserveProfileRulesArchiveAsync(sql, rulesObservations.ObserveRulesAsync, token).ConfigureAwait(false);
                    await sources.Mail.ObserveProfileRulesEpisodeTargetsAsync(sql, registry!, rulesObservations.Receiver,
                        this, rulesObservations.ActualRulesGroup, token).ConfigureAwait(false);
                    await sources.Mail.ObserveProfileRulesEpisodeCorrespondenceAsync(sql,
                        rulesObservations.ObserveRulesCorrespondenceSummaryAsync,
                        rulesObservations.ObserveRulesCoordinateAsync, token).ConfigureAwait(false);
                }
                // Contribution copies the same Result and then physically closes
                // SQL and its scratch. It cannot seal other source receivers.
                union.RequireActualSoundSource(sound is not null);
                await union.CloseReferenceReceiverAsync().ConfigureAwait(false);
                actualReferences = managed.PrepareGlobalReferencesAsync(phase, token); await actualReferences.ConfigureAwait(false);
                copiedNamespace = managed.CopiedSqlNamespace ?? throw Held(); union.CopySqlNamespace(copiedNamespace);
                if (photoSpool is not null)
                {
                    // These read issuers join the already cached genuine SQL
                    // physical close and its real runner. No SQLite read reopens.
                    contactRows = await sources.Mail.ReserveProfileProjectedSqlTableReadAsync(sql, "contacts", token).ConfigureAwait(false);
                    accountRows = await sources.Mail.ReserveProfileProjectedSqlTableReadAsync(sql, "accounts", token).ConfigureAwait(false);
                    actualPhotoWork = contactRows.BuildRowIndexAsync(token); await actualPhotoWork.ConfigureAwait(false);
                    actualPhotoWork = accountRows.BuildRowIndexAsync(token); await actualPhotoWork.ConfigureAwait(false);
                    actualPhotoWork = photoSpool.FreezeContextsAndPrepareDirectoryAsync(token); await actualPhotoWork.ConfigureAwait(false);
                    // Real sealed copied documents are written once before their
                    // ItemID/terminal can participate in a metadata graph.
                    actualCopiedWrite = union.WriteCopiedDocumentsAsync(token); await actualCopiedWrite.ConfigureAwait(false);
                }
                if (historicalRoot is { } selectedHistoricalRoot)
                {
                    // The global-phase current contribution above only copied
                    // and closed SQL/spool. The installed combined driver binds
                    // its real Root5 pack before the genuine shared seal.
                    var run = selectedHistoricalRoot.RunCanonicalHistoricalPortableSqlWithOwnedBlobMaterialAsync(
                        historicalSqlBudget ?? throw Held(),
                        static (_, _, names) => names.Select(name => new SqliteLocalMailStore.ProfilePortableMailTablePlan(
                            name, ProfileExportAssetUnion.NewItemId(), ProfileTransferEnvelopeLimits.MaximumPayloadBytes)).ToArray(),
                        static (_, _, _, _) => Task.CompletedTask, static (_, _, _, _) => Task.CompletedTask,
                        ledger, phase, new(ProfileExportAssetUnion.NewItemId(), ProfileTransferPayloadKind.PortableAssetPack,
                            1, historicalPackMaximum), archiveNamespace, null, token);
                    actualHistoricalRun = run;
                    historicalCensus = await run.ConfigureAwait(false);
                    // A missing root completes only through the actual Census absence/close
                    // branch and the same retained Root5 pack's real finish/physical close.
                }
                actualNative = phase.SealReferencesAndEnterMaterialsAsync(token); await actualNative.ConfigureAwait(false);
                if(historyBudget?.BodyCoverage is not null)
                {
                    var selectedHistory=history??throw Held();var selectedObservations=observations??throw Held();
                    actualHistory=phase.RunMaterialContributionAsync(async _=>{await selectedHistory.RunReceiptPhaseAsync(selectedObservations.ObserveClosedHistoryAsync,token).ConfigureAwait(false);return true;},token);
                    await actualHistory.ConfigureAwait(false);
                    await selectedObservations.Receiver.CompleteMailReceiptTargetsAsync(this,selectedHistory.ActualPack,token).ConfigureAwait(false);
                    actualMaterials=managed.RunGlobalContributionAsync(phase,token);await actualMaterials.ConfigureAwait(false);
                    mailboxCensus=managed.KnownCensus??throw Held();
                    await managed.DisposeAsync().ConfigureAwait(false);
                    actualHistory=phase.RunMaterialContributionAsync(async _=>{await selectedHistory.CompleteBodyCoverageAsync(managed,token).ConfigureAwait(false);return true;},token);
                    await actualHistory.ConfigureAwait(false);
                }
                else
                {
                actualMaterials = managed.RunGlobalContributionAsync(phase, token); await actualMaterials.ConfigureAwait(false);
                mailboxCensus = managed.KnownCensus ?? throw Held();
                if(history is not null)
                {actualHistory=phase.RunMaterialContributionAsync(async _=>{await history.RunAsync((record,ct)=>(observations??throw Held()).ObserveClosedHistoryAsync(record,ct),token).ConfigureAwait(false);return true;},token);
                 await actualHistory.ConfigureAwait(false);}
                }
                if (photoSpool is not null)
                {
                    actualPhotoWork = RunCanonicalPhotosAsync(archiveNamespace, token);
                    await actualPhotoWork.ConfigureAwait(false);
                }
                if (sound is { } actualSoundArchive)
                {
                    var actualSoundCensus = actualSoundArchive.RunAsync(token); actualSoundRun = actualSoundCensus;
                    observedSoundCensus = await actualSoundCensus.ConfigureAwait(false);
                    actualSoundUse = phase.RunMaterialContributionAsync(async reader =>
                    {
                        return await actualSoundArchive.RunRetainedOutputUseAsync(async (group, ct) =>
                        {
                            while (await reader.ReadNextSourceAsync(ct).ConfigureAwait(false) is { } record)
                            {
                                if (observations is { } soundRelations && record.Occurrence is {
                                    Source.Root: ProfileExportAssetLedger.RootKind.ImportedNotificationSounds })
                                    await soundRelations.ObserveSoundOccurrenceAsync(reader, record, ct).ConfigureAwait(false);
                                if (record.Occurrence is not { Presence: ProfileExportAssetLedger.Presence.Value,
                                    Source.Root: ProfileExportAssetLedger.RootKind.ImportedNotificationSounds,
                                    Type: ProfileExportAssetLedger.AssetType.ImportedWave } layout) continue;
                                // Exact source name comparison is performed by
                                // the real Ledger append against the actual group.
                                var name = await ReadSoundKeyAsync(reader, record.Location, layout, ct).ConfigureAwait(false);
                                NotificationSoundAssets.ProfileSoundCapture.SoundOutput? match = null;
                                for (var i = 0; i < group.OutputCount; i++)
                                    if (string.Equals(group.GetOutput(i).SourceLeafName, name, StringComparison.Ordinal)) match = group.GetOutput(i);
                                if (match is null) throw new InvalidDataException("A required captured sound has no actual retained sound item.");
                                await ledger.AppendSoundMatchedReceiptAsync(record.Location, match,
                                    checked(record.Location.TapeOffset + 48 + layout.KeyLength), ct).ConfigureAwait(false);
                                observations?.NoteMatchedSound(group, match);
                            }
                            if (observations is { } soundObservations)
                                for (var index = 0; index < group.OutputCount; index++)
                                {
                                    var output = group.GetOutput(index);
                                    await soundObservations.Receiver.DeclareActualSoundPayloadAsync(this, output, 7, ct).ConfigureAwait(false);
                                    await soundObservations.Receiver.AppendActualClosedSoundTargetAsync(this, output,
                                        soundObservations.SoundDisposition(index), ct).ConfigureAwait(false);
                                }
                            return true;
                        }, token).ConfigureAwait(false);
                    }, token);
                    await actualSoundUse.ConfigureAwait(false);
                    actualSoundClose = sound.DisposeAsync().AsTask(); await actualSoundClose.ConfigureAwait(false);
                }
                // No source-facing pack/record/SQL/Sound borrower is live here.
                // Exactly one global final indexed receipt merge follows them.
                actualMerge = phase.FinishAllReceiptsAsync(token); await actualMerge.ConfigureAwait(false);
                if (observations is { } finalRelations)
                {
                    actualObservationReader = ledger.RunRetainedUseAsync(async reader =>
                    { await finalRelations.CopyFinalAliasesAndModelOccurrencesAsync(reader, token).ConfigureAwait(false); return true; }, token);
                    await actualObservationReader.ConfigureAwait(false);
                    actualObservationReader = ledger.RunRetainedUseAsync(async reader =>
                    { await finalRelations.CopyDocumentSoundRelationsAsync(reader, token).ConfigureAwait(false); return true; }, token);
                    await actualObservationReader.ConfigureAwait(false);
                    actualObservationReader = ledger.RunRetainedUseAsync(async reader =>
                    { await finalRelations.CopyDocumentModelOccurrencesAsync(reader, token).ConfigureAwait(false); return true; }, token);
                    await actualObservationReader.ConfigureAwait(false);
                }
                if (photoSpool is null)
                { actualCopiedWrite = union.WriteCopiedDocumentsAsync(token); await actualCopiedWrite.ConfigureAwait(false); }
                result = new(this, copiedNamespace, mailboxCensus)
                { CanonicalCurrentPhotoPairs = photoSpool is null ? null : actualPhotoPairs };
            }
            catch (Exception error) { first = error; Body(error); }
            try { await CloseSourcesAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; Retirement(error); }
            if (first is null && result is not null)
                try
                {
                    await FinishCaptureObservationsAsync(CancellationToken.None).ConfigureAwait(false);
                    result.SourceObservationStage = observationStage; result.SourceObservationSummary = observationSummary;
                }
                catch (Exception error) { first = error; if (registry?.IsRecordedCaptureRetirement(error) == true) Retirement(error); else Body(error); }
            current.Value = frame.Parent; frame.Live = false;
            if (first is null && result is not null) completion.TrySetResult(result);
            else completion.TrySetException(first ?? Held());
        }
        private async Task RunCanonicalPhotosAsync(string archiveNamespace, CancellationToken token)
        {
            var actualSpool = photoSpool ?? throw Held(); var actualRegistry = registry ?? throw Held();
            var actualPhase = phase ?? throw Held(); var actualContacts = contactRows ?? throw Held();
            // One actual source pass binds genuine occurrence offsets and signed
            // RowIDs to the already validated complete TPST row boundaries.
            await actualPhase.RunMaterialContributionAsync(async reader =>
            {
                await actualSpool.RunCopiedReadAsync(sources.Photos, async (context, cancellation) =>
                {
                    while (await context.ReadNextCurrentSqlPhotoOccurrenceBindingAsync(reader, (query, bytes, _) =>
                    {
                        if (query.Route != 2)
                            throw new NotSupportedException("The photo source includes removal or historical occurrences outside this canonical current route.");
                        actualContacts.ObserveCurrentPhotoOccurrence(query, actualSpool, bytes);
                        actualPhotoOccurrenceBindings = checked(actualPhotoOccurrenceBindings + 1);
                        return Task.CompletedTask;
                    }, cancellation).ConfigureAwait(false)) { }
                }, token).ConfigureAwait(false);
                return true;
            }, token).ConfigureAwait(false);
            photoPack = actualRegistry.ReserveAssetPack(new(ProfileExportAssetUnion.NewItemId(),
                ProfileTransferPayloadKind.PortableAssetPack, 1, ProfileTransferEnvelopeLimits.MaximumPayloadBytes),
                new(archiveNamespace, ProfileTransferAssetRootKind.ContactPhotoCache));
            if (observations is { } photoObservations)
                await photoObservations.Receiver.DeclareActualPackPayloadAsync(this, photoPack, 5, 0, 1, token).ConfigureAwait(false);
            await photoPack.CreateAsync(token).ConfigureAwait(false);
            await actualPhase.RunMaterialContributionAsync(async reader =>
            {
                imageInventory = await sources.Photos.CaptureProfileClosedImageMaterialsAsync(photoRead!, photoBudget!,
                    actualRegistry, actualSpool,
                    _ => photoPack.ReserveRecord(new(photoPack.recordCount, ProfileTransferAssetType.PhotoImage,
                        photoGroupReferences == 0 ? ProfileTransferAssetReferenceDisposition.Unreferenced :
                            ProfileTransferAssetReferenceDisposition.Current, 1), 5L * 1024 * 1024), token,
                    async (entry, record, cancellation) =>
                    {
                        var group = photoGroup ?? throw Held();
                        Exception? first = null;
                        try
                        {
                            if (observations is { } imageObservations)
                                await imageObservations.ObserveClosedPhotoAsync(record, cancellation).ConfigureAwait(false);
                            while (await group.ReadNextAsync(cancellation).ConfigureAwait(false) is { } occurrence)
                            {
                                if (occurrence.Occurrence is not { Type: ProfileExportAssetLedger.AssetType.PhotoImage }) throw Held();
                                await group.AppendAssociatedActualRecordAsync(record, cancellation).ConfigureAwait(false);
                                actualPhotoReceiptAppends = checked(actualPhotoReceiptAppends + 1);
                            }
                        }
                        catch (Exception error) { first = error; }
                        try { actualPhotoGroupClose = group.DisposeAsync().AsTask(); await actualPhotoGroupClose.ConfigureAwait(false); }
                        catch (Exception error) { first ??= error; Retirement(error); }
                        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                        photoGroup = null;
                    }, async (entry, actualSourceKey, cancellation) =>
                    {
                        // The real native leaf supplies its configured absolute
                        // key while still borrowed. Root2's SQL scalar tape stays
                        // raw and its existing binary search compares that key.
                        photoGroup = reader.ReserveCapturedRootKeyGroup(actualPhase,
                            ProfileExportAssetLedger.RootKind.ContactPhotoCache, actualSourceKey);
                        await photoGroup.PrepareAsync(cancellation).ConfigureAwait(false);
                        photoGroupReferences = 0;
                        while (await photoGroup.ReadNextAsync(cancellation).ConfigureAwait(false) is { } occurrence)
                        {
                            if (occurrence.Occurrence is not { Type: ProfileExportAssetLedger.AssetType.PhotoImage })
                                throw new NotSupportedException("The captured native photo has historical/removal references outside canonical current capture.");
                            photoGroupReferences = checked(photoGroupReferences + 1);
                        }
                        await photoGroup.RewindAsync(cancellation).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                return true;
            }, token).ConfigureAwait(false);
            // Pin the same operation's received inventory only after its actual
            // material contribution joined. Missing data stays held, never empty.
            var actualImageInventory = imageInventory ?? throw Held();
            // This is only an actual missing-join hold, never a receipt issuer.
            // The ordinary final Ledger merge does not require Root2 receipts.
            // Canonical spelling/case variants or absent native files therefore
            // cannot disappear from this opt-in current-photo source result.
            if (actualPhotoOccurrenceBindings != actualPhotoReceiptAppends)
                throw new NotSupportedException("The captured current photo references have an unmatched configured-path or native association.");
            // Source-facing image record tasks and their actual receipt borrowers
            // have joined before tape4's immutable kind32 prefix is checkpointed.
            await actualSpool.PrepareLiveClosedImageDirectoryAsync(sources.Photos, token).ConfigureAwait(false);
            sidecarInventory = await sources.Photos.CaptureProfileAuthenticatedSidecarMaterialsAsync(photoRead!, photoBudget!,
                actualRegistry, actualSpool, async (sidecar, cancellation) =>
                {
                    await sources.Photos.CaptureCanonicalCurrentPhotoPairAsync(photoRead!, actualRegistry, actualSpool,
                        sidecar, actualContacts, accountRows!, union!, photoPack, cancellation,
                        observations is null ? null : observations.ObserveClosedPhotoAsync).ConfigureAwait(false);
                    actualPhotoPairs = checked(actualPhotoPairs + 1);
                }, token).ConfigureAwait(false);
            if (sidecarInventory.PendingOtherFiles != 0 || actualPhotoPairs != sidecarInventory.ActualAuthenticatedSidecars ||
                actualImageInventory.ActualInventory.ObservedFiles != sidecarInventory.ActualInventory.ObservedFiles ||
                actualImageInventory.ActualClosedImages != sidecarInventory.PendingImages ||
                actualImageInventory.ActualInventory.ObservedPhysicalBytes != sidecarInventory.ActualInventory.ObservedPhysicalBytes)
                throw new NotSupportedException("The observed photo inventory includes controls, legacy or unsupported files requiring a separate captured-history route.");
            await actualSpool.FreezeMaterialsAndPrepareDirectoryAsync(token).ConfigureAwait(false);
            await photoPack.FinishAsync(token).ConfigureAwait(false);
            actualPhotoPackClose = photoPack.DisposeAsync().AsTask(); await actualPhotoPackClose.ConfigureAwait(false);
        }
        private async Task<string> ReadSoundKeyAsync(ProfileExportAssetLedger.LedgerReader reader,
            ProfileExportAssetLedger.OccurrenceLocator source, ProfileExportAssetLedger.OccurrenceLayout layout, CancellationToken token)
        {
            if (layout.KeyLength <= 0 || layout.KeyLength > 102) throw Held();
            // This fixed copied destination belongs to this active producer;
            // no borrowed tape memory survives its awaited read/decode.
            var buffer = copiedSoundKey;
            try
            {
                var length = checked((int)layout.KeyLength);
                if (await reader.ReadKeyOrTupleChunkAsync(source, 0, buffer.AsMemory(0, length), token).ConfigureAwait(false) != length) throw Held();
                Encoding encoding = layout.Encoding switch
                {
                    ProfileExportAssetLedger.KeyEncoding.Utf8 => new UTF8Encoding(false, true),
                    ProfileExportAssetLedger.KeyEncoding.Utf16LittleEndian => new UnicodeEncoding(false, false, true),
                    ProfileExportAssetLedger.KeyEncoding.Utf16BigEndian => new UnicodeEncoding(true, false, true),
                    _ => throw Held()
                };
                return encoding.GetString(buffer, 0, length);
            }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer); }
        }
        private Task CloseSourcesAsync()
        {
            TaskCompletionSource admission, completion;
            lock (gate)
            {
                if (sourceClose is not null) return sourceClose;
                admission = new(TaskCreationOptions.RunContinuationsAsynchronously);
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                sourceClose = completion.Task; sourceCloseRunner = CloseSourcesCoreAsync(admission.Task, completion);
            }
            admission.TrySetResult(); return completion.Task;
        }
        private async Task CloseSourcesCoreAsync(Task admission, TaskCompletionSource completion)
        {
            await admission.ConfigureAwait(false);
            try { await CloseSourcesBodyAsync().ConfigureAwait(false); completion.TrySetResult(); }
            catch (Exception error) { Retirement(error); completion.TrySetException(error); }
        }
        private async Task CloseSourcesBodyAsync()
        {
            Exception? first = null;
            async Task Join(Func<Task> admission, Action<Task> retain)
            {
                try { var actual = admission(); retain(actual); await actual.ConfigureAwait(false); }
                catch (Exception error) { first ??= error; Retirement(error); }
            }
            if (historicalRoot is not null) await Join(() => historicalRoot.DisposeAsync().AsTask(), actual => actualHistoricalClose = actual).ConfigureAwait(false);
            if (history is not null) await Join(() => history.DisposeAsync().AsTask(), actual => actualHistoryClose = actual).ConfigureAwait(false);
            if (managed is not null) await Join(() => managed.DisposeAsync().AsTask(), actual => actualManagedClose = actual).ConfigureAwait(false);
            if (managedPack is not null) await Join(() => managedPack.DisposeAsync().AsTask(), actual => actualManagedClose = actual).ConfigureAwait(false);
            if (sql is not null) await Join(() => sql.DisposeAsync().AsTask(), actual => actualSqlClose = actual).ConfigureAwait(false);
            if (sound is not null) await Join(() => sound.DisposeAsync().AsTask(), actual => actualSoundClose = actual).ConfigureAwait(false);
            if (photoGroup is not null) await Join(() => photoGroup.DisposeAsync().AsTask(), actual => actualPhotoGroupClose = actual).ConfigureAwait(false);
            if (photoPack is not null) await Join(() => photoPack.DisposeAsync().AsTask(), actual => actualPhotoPackClose = actual).ConfigureAwait(false);
            if (photoSpool is not null) await Join(() => photoSpool.DisposeAsync().AsTask(), actual => actualPhotoSpoolClose = actual).ConfigureAwait(false);
            if (contactRows is not null) await Join(() => contactRows.DisposeAsync().AsTask(), actual => actualPhotoWork = actual).ConfigureAwait(false);
            if (accountRows is not null) await Join(() => accountRows.DisposeAsync().AsTask(), actual => actualPhotoWork = actual).ConfigureAwait(false);
            if (workerPause is not null)
                await Join(() => owner.StopCapturedWorkerForCompositionCloseAsync(sources.Worker, workerPause),
                    actual => actualWorkerCompositionClose = actual).ConfigureAwait(false);
            var reads = new[] { mailRead, taskRead, photoRead, soundRead };
            for (var i = 0; i < reads.Length; i++) if (reads[i] is { } actualRead)
            { var slot = i; await Join(() => actualRead.DisposeAsync().AsTask(), actual => readCloses[slot] = actual).ConfigureAwait(false); }
            // A failed physical read keeps the actual exclusions and worker
            // pause under this operation. No nominal flag can release them.
            if (first is null && pause is not null)
                await Join(() => pause.DisposeAsync().AsTask(), actual => actualPauseClose = actual).ConfigureAwait(false);
            if (first is null && workerPause is not null)
                await Join(() => workerPause.DisposeAsync().AsTask(), actual => actualWorkerClose = actual).ConfigureAwait(false);
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        public ValueTask DisposeAsync()
        {
            owner.RequireNotCurrentCaptureProducer(); owner.domain.RequireNotCurrentDomainProducer();
            lock (gate)
            {
                if (!closing) { closing = true; start.TrySetResult(); closeStart.TrySetResult(); }
            }
            return new(closed.Task);
        }
        private async Task CloseAsync()
        {
            Exception? first = null;
            try
            {
                await closeStart.Task.ConfigureAwait(false);
                CancellationTokenSource? actualCancellation; lock (gate) actualCancellation = cancellation;
                try { actualCancellation?.Cancel(); } catch (Exception error) { first = error; Retirement(error); }
                await producerRunner.ConfigureAwait(false);
                await CloseSourcesAsync().ConfigureAwait(false);
                // Source retirement must be genuine before retiring copied
                // buffers/tapes/output dependencies. Failures retain all fields.
                if (observations is not null)
                { actualObservationClose ??= observations.Receiver.DisposeAsync().AsTask(); await actualObservationClose.ConfigureAwait(false); }
                if (union is not null) { actualUnionClose = union.DisposeAsync().AsTask(); await actualUnionClose.ConfigureAwait(false); }
                if (phase is not null) { actualPhaseClose = phase.DisposeAsync().AsTask(); await actualPhaseClose.ConfigureAwait(false); }
                if (ledger is not null) { actualLedgerClose = ledger.DisposeAsync().AsTask(); await actualLedgerClose.ConfigureAwait(false); }
                if (registry is not null) { actualRegistryClose = registry.DisposeAsync().AsTask(); await actualRegistryClose.ConfigureAwait(false); }
                cancellation?.Dispose();
                lock (gate) first ??= retirement;
            }
            catch (Exception error) { first ??= error; Retirement(error); }
            if (first is null) { owner.ForgetClosed(this); closed.TrySetResult(); }
            else closed.TrySetException(first);
        }
    }
    private static InvalidOperationException Held() => new("The configured capture owner, source roster or known physical retirement is unavailable.");
}
