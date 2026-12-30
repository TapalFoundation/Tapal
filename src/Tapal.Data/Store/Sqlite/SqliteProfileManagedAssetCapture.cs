using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Data.Store.Blob;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    /// <summary>Inert comparison/classification only. No root/path/source ordinal,
    /// producer, permission or completeness member is caller supplied.</summary>
    public sealed record ProfileManagedAssetLeafPlan(ProfileTransferAssetType Type,
        ProfileTransferAssetReferenceDisposition Disposition, long? ExpectedPlaintextLength = null,
        string? ExpectedPlaintextSha256 = null);

    public ProfileManagedAssetCapture ReserveProfileManagedAssetCapture(ProfileMutationReadLease actualMailRead,
        IProfileMutationPause actualPause, ProfileExportOutputRegistry actualRegistry, ProfileExportAssetLedger actualLedger,
        ProfileManagedBlobSourceRead.CensusBudget finiteCensusBudget,
        ProfileExportOutputRegistry.CaptureStageDeclaration packDeclaration,
        string archiveOperationNamespace)
    {
        ArgumentNullException.ThrowIfNull(actualMailRead); ArgumentNullException.ThrowIfNull(actualPause);
        ArgumentNullException.ThrowIfNull(actualRegistry); ArgumentNullException.ThrowIfNull(actualLedger);
        actualMailRead.RequireCurrentOwnership(ProfileMutationParticipant ?? throw ManagedAssetHeld(), this);
        actualLedger.RequireOutputRegistry(actualRegistry);
        if (options.RequiredExistingProfile is null) throw ManagedAssetHeld();
        var actual = new ProfileManagedAssetCapture(this, actualMailRead, actualRegistry, actualLedger);
        actualMailRead.RetainPhysicalOwner(actual); // Real issuer/child before any preparation/native effect.
        try { actual.Prepare(actualPause, finiteCensusBudget, packDeclaration, archiveOperationNamespace); return actual; }
        catch (Exception error) { actual.ObserveBody(error); actual.FinishPreparation(); actual.StartClose(); throw; }
    }
    /// <summary>Same privately registered Store/read SQL capture. Declarations
    /// and aliases remain data; this foundation issues no whole-profile grant.</summary>
    public ProfileManagedAssetCapture ReserveProfileManagedAssetCaptureWithCapturedUnion(ProfileMutationReadLease actualMailRead,
        IProfileMutationPause actualPause, ProfileExportOutputRegistry actualRegistry, ProfileExportAssetLedger actualLedger,
        ProfilePortableMailCapture actualSqlCapture, ProfileManagedBlobSourceRead.CensusBudget finiteRootBudget,
        ProfileExportOutputRegistry.CaptureStageDeclaration packDeclaration, string archiveOperationNamespace)
    {
        ArgumentNullException.ThrowIfNull(actualMailRead); ArgumentNullException.ThrowIfNull(actualPause);
        ArgumentNullException.ThrowIfNull(actualRegistry); ArgumentNullException.ThrowIfNull(actualLedger);
        if (actualSqlCapture is not PortableMailCaptureOwner sqlOwner) throw ManagedAssetHeld();
        RequirePortableMailOwner(sqlOwner);
        if (!ReferenceEquals(sqlOwner.read, actualMailRead) || !ReferenceEquals(sqlOwner.registry, actualRegistry)) throw ManagedAssetHeld();
        actualMailRead.RequireCurrentOwnership(ProfileMutationParticipant ?? throw ManagedAssetHeld(), this);
        actualLedger.RequireOutputRegistry(actualRegistry);
        if (options.RequiredExistingProfile is null) throw ManagedAssetHeld();
        var actual = new ProfileManagedAssetCapture(this, actualMailRead, actualRegistry, actualLedger);
        actualMailRead.RetainPhysicalOwner(actual);
        try
        {
            actual.ReserveCapturedUnion(sqlOwner);
            actual.Prepare(actualPause, actual.ReserveCapturedUnionWorking(finiteRootBudget), packDeclaration, archiveOperationNamespace);
            return actual;
        }
        catch (Exception error) { actual.ObserveBody(error); actual.FinishPreparation(); actual.StartClose(); throw; }
    }

    public ProfileManagedAssetCapture ReserveProfileManagedAssetCaptureWithBodyCoverage(ProfileMutationReadLease actualMailRead,
        IProfileMutationPause actualPause,ProfileExportOutputRegistry actualRegistry,ProfileExportAssetLedger actualLedger,
        ProfilePortableMailCapture actualSqlCapture,ProfileManagedBlobSourceRead.CensusBudget finiteRootBudget,
        ProfileExportOutputRegistry.CaptureStageDeclaration packDeclaration,string archiveNamespace,ProfileMailOutcomeHistoryCapture actualHistory)
    {
        ArgumentNullException.ThrowIfNull(actualHistory);
        var selectedBudget=finiteRootBudget with {MaximumFiles=actualHistory.BodyPolicy.MaximumBodyFiles,MaximumPhysicalBytes=actualHistory.BodyPolicy.MaximumBodyPhysicalInputBytes};
        var actual=ReserveProfileManagedAssetCaptureWithCapturedUnion(actualMailRead,actualPause,actualRegistry,actualLedger,actualSqlCapture,selectedBudget,packDeclaration,archiveNamespace);
        try{actual.BindBodyHistory(actualHistory);return actual;}
        catch(Exception error){actual.ObserveBody(error);actual.StartClose();throw;}
    }

    private static InvalidOperationException ManagedAssetHeld() => new("The actual configured managed-asset source or supported leaf plan is held.");

    /// <summary>Actual Store-issued source foundation. The real callback returns
    /// classification data only; whole union/aliases/coverage/Prepared are absent.</summary>
    public sealed partial class ProfileManagedAssetCapture : IAsyncDisposable
    {
        private readonly SqliteLocalMailStore store;
        private readonly ProfileMutationReadLease mailRead;
        private readonly ProfileExportOutputRegistry registry;
        private readonly ProfileExportAssetLedger ledger;
        private readonly object gate = new();
        private static readonly AsyncLocal<DriverFrame?> current = new();
        private readonly TaskCompletionSource prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task closeRunner;
        private ProfileMutationReadLease? blobRead;
        private AttachmentBlobStore.ConfiguredManagedRootCensus? census;
        private ProfileExportOutputRegistry.AssetPackProducer? pack;
        private Task? outer, body, packCreate;
        private Task<ProfileManagedBlobSourceRead.CensusObservation>? censusProducer;
        private Task<ProfileExportPrivateStage.StageFact>? packFinish;
        private PlanInvocation? currentPlan;
        private AttachmentBlobStore.BorrowedManagedBlobContent? content;
        private long recordOrdinal;
        private bool sealedBody;
        private ProfileMailOutcomeHistoryCapture? bodyHistory;
        private long bodyFiles,bodyPhysical,bodyPlaintext;
        public Action<ProfileTransferCapturePackTarget>? ActualBodyTargetRetention {get;private set;}
        internal void BindBodyHistory(ProfileMailOutcomeHistoryCapture actual)
        {
            if(bodyHistory is not null||body is not null||capturedUnion is null||census is null||blobRead is null||pack is null)throw ManagedAssetHeld();
            actual.BindManagedBody(this,store,mailRead,registry,pack);bodyHistory=actual;
            census.BindBodyHistory(actual);ActualBodyTargetRetention=RetainActualBodyTarget;
        }
        internal bool MatchesHistoryBodyLeaf(ProfileMailOutcomeHistoryCapture actual,object exactLeaf,
            ProfileManagedBlobSourceRead.CensusEntry entry,FileStream file,ProfileManagedBlobSourceRead.Census.LeafResources resources,string finalKey)
        {
            var union=capturedUnion??throw ManagedAssetHeld();RequireCapturedBody(union);
            if(!ReferenceEquals(bodyHistory,actual))throw ManagedAssetHeld();
            return union.MatchesHistoryBodyLeaf(exactLeaf,entry,file,resources,finalKey);
        }
        private void RetainActualBodyTarget(ProfileTransferCapturePackTarget target)
        {
            var union=capturedUnion??throw ManagedAssetHeld();RequireCapturedBody(union);
            union.RetainHistoryBodyTarget(bodyHistory??throw ManagedAssetHeld(),target);
        }
        internal void RequireClosedBodyCoverage(ProfileMailOutcomeHistoryCapture actual)
        {
            if(!ReferenceEquals(bodyHistory,actual)||closed.Task is not { IsCompletedSuccessfully:true }||KnownCensus is null||KnownPack is null||
                census is null||!census.SharedBodyKeyRetired||firstBody is not null||retirement is not null||bodyFiles>actual.BodyPolicy.MaximumBodyFiles||
                bodyPlaintext>actual.BodyPolicy.MaximumBodyPlaintextBytes||bodyPhysical>actual.BodyPolicy.MaximumBodyPhysicalInputBytes)throw ManagedAssetHeld();
        }
        private Exception? firstBody, retirement;
        public ProfileManagedBlobSourceRead.CensusObservation? KnownCensus { get; private set; }
        public ProfileExportPrivateStage.StageFact? KnownPack { get; private set; }
        internal ProfileManagedAssetCapture(SqliteLocalMailStore store, ProfileMutationReadLease mailRead,
            ProfileExportOutputRegistry registry, ProfileExportAssetLedger ledger)
        { this.store = store; this.mailRead = mailRead; this.registry = registry; this.ledger = ledger; closeRunner = CloseAsync(); }
        internal void Prepare(IProfileMutationPause actualPause, ProfileManagedBlobSourceRead.CensusBudget budget,
            ProfileExportOutputRegistry.CaptureStageDeclaration declaration, string archiveNamespace)
        {
            try
            {
                ledger.RequireOutputRegistry(registry);
                blobRead = store.blobStore.RetainManagedAssetRead(mailRead.Domain, actualPause);
                mailRead.RetainPhysicalOwner(blobRead);
                census = store.blobStore.ReserveManagedRootCensus(blobRead, budget, registry, ledger);
                pack = registry.ReserveAssetPack(declaration, new(archiveNamespace, ProfileTransferAssetRootKind.ManagedMailboxBlob));
            }
            finally { prepared.TrySetResult(); }
        }
        internal void FinishPreparation() => prepared.TrySetResult();
        private sealed class DriverFrame(ProfileManagedAssetCapture owner, DriverFrame? parent)
        { internal readonly ProfileManagedAssetCapture Owner = owner; internal readonly DriverFrame? Parent = parent; internal bool Live; internal Task? Actual; }
        public Task<ProfileExportPrivateStage.StageFact> RunAsync(
            Func<ProfileManagedBlobSourceRead.CensusEntry, CancellationToken, Task<ProfileManagedAssetLeafPlan?>> actualLeafPlan,
            CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(actualLeafPlan); RequireNotCurrentProducer();
            mailRead.RequireCurrentOwnership(store.ProfileMutationParticipant ?? throw ManagedAssetHeld(), store);
            TaskCompletionSource start; Task<ProfileExportPrivateStage.StageFact> actual;
            lock (gate)
            {
                token.ThrowIfCancellationRequested(); if (capturedUnion is not null || sealedBody || outer is not null || !prepared.Task.IsCompletedSuccessfully) throw ManagedAssetHeld();
                start = new(TaskCreationOptions.RunContinuationsAsynchronously); actual = RunOuterAsync(start.Task, actualLeafPlan, token); outer = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<ProfileExportPrivateStage.StageFact> RunOuterAsync(Task start,
            Func<ProfileManagedBlobSourceRead.CensusEntry, CancellationToken, Task<ProfileManagedAssetLeafPlan?>> planner, CancellationToken token)
        {
            Exception? first = null; ProfileExportPrivateStage.StageFact? result = null;
            try
            {
                await start.ConfigureAwait(false);
                result = await mailRead.RunRetainedAsync(store.ProfileMutationParticipant ?? throw ManagedAssetHeld(), store,
                    () => BeginBody(planner, token), token).ConfigureAwait(false);
            }
            catch (Exception error) { first = error; ObserveBody(error); }
            try { await DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; ObserveRetirement(error); }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result ?? throw ManagedAssetHeld();
        }
        private Task<ProfileExportPrivateStage.StageFact> BeginBody(
            Func<ProfileManagedBlobSourceRead.CensusEntry, CancellationToken, Task<ProfileManagedAssetLeafPlan?>> planner, CancellationToken token)
        {
            TaskCompletionSource start; Task<ProfileExportPrivateStage.StageFact> actual;
            lock (gate)
            {
                if (sealedBody || body is not null) throw ManagedAssetHeld();
                var frame = new DriverFrame(this, current.Value); start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = ProduceAsync(frame, start.Task, planner, token); frame.Actual = actual; body = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<ProfileExportPrivateStage.StageFact> ProduceAsync(DriverFrame frame, Task start,
            Func<ProfileManagedBlobSourceRead.CensusEntry, CancellationToken, Task<ProfileManagedAssetLeafPlan?>> planner, CancellationToken token)
        {
            Exception? first = null; ProfileExportPrivateStage.StageFact? result = null;
            try
            {
                await start.ConfigureAwait(false); frame.Live = true; current.Value = frame;
                packCreate = (pack ?? throw ManagedAssetHeld()).CreateAsync(token); await packCreate.ConfigureAwait(false);
                censusProducer = (census ?? throw ManagedAssetHeld()).RunAsync(async (entry, file, resources, cancellation) =>
                {
                    if (entry.Directory) return;
                    if (file is null || entry.PhysicalLength < 0) throw ManagedAssetHeld();
                    // Preheld actual callback/task/frame. A null/unsupported plan
                    // holds the operation; no default orphan/current declaration.
                    var invocation = new PlanInvocation(this, entry, planner, cancellation); currentPlan = invocation;
                    resources.Retain(invocation); var plan = await invocation.StartAsync().ConfigureAwait(false);
                    if (plan is null || !Enum.IsDefined(plan.Disposition) ||
                        !Tapal.Core.Domain.ProfileTransferAssetPackCodec.TypeAllowed(ProfileTransferAssetRootKind.ManagedMailboxBlob, plan.Type)) throw ManagedAssetHeld();
                    var maximum = Math.Min(entry.PhysicalLength, ProfileTransferEnvelopeLimits.MaximumPayloadBytes);
                    var actualRecord = pack.ReserveRecord(new(recordOrdinal, plan.Type, plan.Disposition, 1), maximum);
                    resources.Retain(actualRecord);
                    content = census.ReserveBorrowedContent(entry, file, resources, maximum, actualRecord,
                        plan.ExpectedPlaintextLength, plan.ExpectedPlaintextSha256);
                    await content.CaptureAsync(cancellation).ConfigureAwait(false);
                    recordOrdinal = checked(recordOrdinal + 1);
                }, token);
                KnownCensus = await censusProducer.ConfigureAwait(false);
                packFinish = pack.FinishAsync(token); result = KnownPack = await packFinish.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; ObserveBody(error); }
            finally
            {
                try { current.Value = frame.Parent; } catch (Exception error) { first ??= error; ObserveRetirement(error); }
                frame.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result ?? throw ManagedAssetHeld();
        }
        internal void RequireCapturedStagingLeaf(object exactLeaf,AttachmentBlobStore exactBlob,
            AttachmentBlobStore.ConfiguredManagedRootCensus exactCensus,ProfileMutationReadLease exactRead,
            ProfileManagedBlobSourceRead.CensusEntry exactEntry,FileStream exactFile,
            ProfileManagedBlobSourceRead.Census.LeafResources exactResources,
            ProfileExportOutputRegistry.AssetPackProducer.RecordProducer exactRecord,int mode,string finalKey,ProfileManagedBlobSourceRead.Census.BorrowedLeafRead exactInput)
        {
            var union=capturedUnion ?? throw ManagedAssetHeld(); RequireCapturedBody(union);
            if (!ReferenceEquals(store.blobStore,exactBlob) || !ReferenceEquals(census,exactCensus) || !ReferenceEquals(blobRead,exactRead)) throw ManagedAssetHeld();
            union.RequireStagingLeaf(exactLeaf,exactEntry,exactFile,exactResources,exactRecord,mode,finalKey,exactInput);
        }
        private CapturedManagedAssetUnion? capturedUnion;
        internal void RequireCapturedUnionIdentity(SqliteLocalMailStore exactStore, ProfileMutationReadLease exactRead,
            ProfileExportOutputRegistry exactRegistry, ProfileExportAssetLedger exactLedger)
        {
            if (capturedUnion is null || !ReferenceEquals(store, exactStore) || !ReferenceEquals(mailRead, exactRead) ||
                !ReferenceEquals(registry, exactRegistry) || !ReferenceEquals(ledger, exactLedger)) throw ManagedAssetHeld();
        }
        internal void ReserveCapturedUnion(ProfilePortableMailCapture actualSqlCapture)
        {
            if (capturedUnion is not null || actualSqlCapture is not PortableMailCaptureOwner actualSqlOwner) throw ManagedAssetHeld();
            store.RequirePortableMailOwner(actualSqlOwner);
            var actual = new CapturedManagedAssetUnion(this, actualSqlOwner); capturedUnion = actual;
            actual.ReserveAssociation(); // Slot is already held before real child admission.
        }
        internal ProfileManagedBlobSourceRead.CensusBudget ReserveCapturedUnionWorking(ProfileManagedBlobSourceRead.CensusBudget original) =>
            (capturedUnion ?? throw ManagedAssetHeld()).ReserveWorking(original);
        private void RequireCapturedBody(CapturedManagedAssetUnion exact)
        {
            if (!ReferenceEquals(capturedUnion, exact)) throw ManagedAssetHeld();
            mailRead.RequireCurrentOwnership(store.ProfileMutationParticipant ?? throw ManagedAssetHeld(), store);
            for (var frame = current.Value; frame is not null; frame = frame.Parent)
                if (frame.Live && ReferenceEquals(frame.Owner, this)) return;
            throw ManagedAssetHeld();
        }
        private ProfileExportAssetLedger.GlobalCapturePhase? globalPhase;
        private Task? globalReferences, globalReferenceRunner;
        public ProfileExportAssetLedger.CapturedSqlNamespace? CopiedSqlNamespace { get; private set; }
        public Task PrepareGlobalReferencesAsync(ProfileExportAssetLedger.GlobalCapturePhase actualPhase, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(actualPhase); RequireNotCurrentProducer();
            actualPhase.RequireLedger(ledger, registry);
            mailRead.RequireCurrentOwnership(store.ProfileMutationParticipant ?? throw ManagedAssetHeld(), store);
            TaskCompletionSource start, completion;
            lock (gate)
            {
                if (globalReferences is not null)
                { if (!ReferenceEquals(globalPhase, actualPhase)) throw ManagedAssetHeld(); return globalReferences; }
                if (capturedUnion is null || sealedBody || outer is not null || !prepared.Task.IsCompletedSuccessfully) throw ManagedAssetHeld();
                globalPhase = actualPhase;
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                globalReferences = completion.Task; globalReferenceRunner = PrepareGlobalCoreAsync(start.Task, completion, token);
            }
            start.TrySetResult(); return completion.Task;
        }
        private async Task PrepareGlobalCoreAsync(Task start, TaskCompletionSource completion, CancellationToken token)
        {
            var frame = new DriverFrame(this, current.Value);
            try
            {
                await start.ConfigureAwait(false);
                var actual = mailRead.RunRetainedAsync(store.ProfileMutationParticipant ?? throw ManagedAssetHeld(), store, async () =>
                {
                    frame.Live = true; current.Value = frame;
                    try { await capturedUnion!.PrepareCopiedReferencesAsync(token).ConfigureAwait(false); return true; }
                    finally { frame.Live = false; current.Value = frame.Parent; }
                }, token);
                frame.Actual = actual; await actual.ConfigureAwait(false); completion.TrySetResult();
            }
            catch (Exception error) { ObserveBody(error); completion.TrySetException(error); }
        }
        public Task<ProfileExportPrivateStage.StageFact> RunGlobalContributionAsync(
            ProfileExportAssetLedger.GlobalCapturePhase actualPhase, CancellationToken token)
        {
            actualPhase.RequireLedger(ledger, registry); actualPhase.RequireMaterialPhase(ledger);
            lock (gate)
                if (!ReferenceEquals(globalPhase, actualPhase) || globalReferences is not { IsCompletedSuccessfully: true }) throw ManagedAssetHeld();
            return RunCapturedUnionAsync(token);
        }
        public Task<ProfileExportPrivateStage.StageFact> RunCapturedUnionAsync(CancellationToken token)
        {
            RequireNotCurrentProducer(); mailRead.RequireCurrentOwnership(store.ProfileMutationParticipant ?? throw ManagedAssetHeld(), store);
            TaskCompletionSource start; Task<ProfileExportPrivateStage.StageFact> actual;
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (capturedUnion is null || sealedBody || outer is not null || !prepared.Task.IsCompletedSuccessfully) throw ManagedAssetHeld();
                if (globalPhase is { } configuredPhase)
                {
                    if (globalReferences is not { IsCompletedSuccessfully: true }) throw ManagedAssetHeld();
                    configuredPhase.RequireMaterialPhase(ledger);
                }
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = RunCapturedOuterAsync(start.Task, token); outer = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<ProfileExportPrivateStage.StageFact> RunCapturedOuterAsync(Task start, CancellationToken token)
        {
            Exception? first = null; ProfileExportPrivateStage.StageFact? result = null;
            try
            {
                await start.ConfigureAwait(false);
                result = await mailRead.RunRetainedAsync(store.ProfileMutationParticipant ?? throw ManagedAssetHeld(), store,
                    () => BeginCapturedBody(token), token).ConfigureAwait(false);
            }
            catch (Exception error) { first = error; ObserveBody(error); }
            try { await DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; ObserveRetirement(error); }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result ?? throw ManagedAssetHeld();
        }
        private Task<ProfileExportPrivateStage.StageFact> BeginCapturedBody(CancellationToken token)
        {
            TaskCompletionSource start; Task<ProfileExportPrivateStage.StageFact> actual;
            lock (gate)
            {
                if (capturedUnion is null || sealedBody || body is not null) throw ManagedAssetHeld();
                var frame = new DriverFrame(this, current.Value); start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = ProduceCapturedAsync(frame, start.Task, token); frame.Actual = actual; body = actual;
            }
            start.TrySetResult(); return actual;
        }
        private Task<ProfileExportPrivateStage.StageFact>? ledgerConsumer;
        private async Task<ProfileExportPrivateStage.StageFact> ProduceCapturedAsync(DriverFrame frame, Task start, CancellationToken token)
        {
            Exception? first = null; ProfileExportPrivateStage.StageFact? result = null;
            try
            {
                await start.ConfigureAwait(false); frame.Live = true; current.Value = frame;
                var actualUnion = capturedUnion ?? throw ManagedAssetHeld();
                if (globalPhase is null) await actualUnion.PrepareCopiedReferencesAsync(token).ConfigureAwait(false);
                else if (globalReferences is not { IsCompletedSuccessfully: true }) throw ManagedAssetHeld();
                Task<ProfileExportPrivateStage.StageFact> Borrower(ProfileExportAssetLedger.LedgerReader reader) => ProduceMaterialAsync(reader);
                async Task<ProfileExportPrivateStage.StageFact> ProduceMaterialAsync(ProfileExportAssetLedger.LedgerReader reader)
                {
                    try
                    {
                        await actualUnion.PrepareIndexedReaderAsync(reader, token).ConfigureAwait(false);
                        packCreate = (pack ?? throw ManagedAssetHeld()).CreateAsync(token); await packCreate.ConfigureAwait(false);
                        censusProducer = (census ?? throw ManagedAssetHeld()).RunAsync(async (entry, file, resources, cancellation) =>
                        {
                            if (entry.Directory) return;
                            if (file is null || entry.PhysicalLength < 0) throw ManagedAssetHeld();
                            if(bodyHistory is { } history)
                            {
                                bodyFiles=checked(bodyFiles+1);bodyPhysical=checked(bodyPhysical+entry.PhysicalLength);
                                if(bodyFiles>history.BodyPolicy.MaximumBodyFiles||bodyPhysical>history.BodyPolicy.MaximumBodyPhysicalInputBytes)throw ManagedAssetHeld();
                            }
                            var leaf = actualUnion.ReserveCurrentLeaf(reader, entry, file, resources);
                            resources.Retain(leaf); // Concrete source binding before query/content/record effects.
                            var plan = await leaf.StartPlanAsync(cancellation).ConfigureAwait(false);
                            var maximum = Math.Min(entry.PhysicalLength, ProfileTransferEnvelopeLimits.MaximumPayloadBytes);
                            var matchedHistory=false;
                            if(bodyHistory is { } selected)
                            {
                                maximum=Math.Min(maximum,checked(selected.BodyPolicy.MaximumBodyPlaintextBytes-bodyPlaintext));
                                if(selected.PrebindBodyLeaf(this,leaf,entry,file,resources,plan.Type) is { } expected)
                                {
                                    if(plan.ExpectedPlaintextLength is { } oldLength&&oldLength!=expected.Length||plan.ExpectedPlaintextSha256 is { } oldSha&&oldSha!=expected.Sha)throw ManagedAssetHeld();
                                    matchedHistory=true;plan=plan with {ExpectedPlaintextLength=expected.Length,ExpectedPlaintextSha256=expected.Sha};
                                }
                            }
                            var record = pack.ReserveRecord(new(recordOrdinal, plan.Type, plan.Disposition, 1), maximum);
                            leaf.RetainRecord(record); resources.Retain(record);
                            content = leaf.HasCapturedWriterContent ? census.ReserveBorrowedStagingContent(entry,file,resources,maximum,record,
                                leaf.ReserveStagingBinding(record),plan.ExpectedPlaintextLength,plan.ExpectedPlaintextSha256,matchedHistory) :
                                census.ReserveBorrowedContent(entry, file, resources, maximum, record,
                                    plan.ExpectedPlaintextLength, plan.ExpectedPlaintextSha256,matchedHistory);
                            leaf.RetainContent(content);
                            var copied=await content.CaptureAsync(cancellation).ConfigureAwait(false);
                            if(bodyHistory is not null){bodyPlaintext=checked(bodyPlaintext+copied.PlaintextLength);if(bodyPlaintext>bodyHistory.BodyPolicy.MaximumBodyPlaintextBytes)throw ManagedAssetHeld();}
                            await leaf.AssociateClosedRecordAsync(cancellation).ConfigureAwait(false);
                            await leaf.DisposeAsync().ConfigureAwait(false);
                            recordOrdinal = checked(recordOrdinal + 1);
                        }, token);
                        KnownCensus = await censusProducer.ConfigureAwait(false);
                        // Census Run joins the real strategy/descriptor/debits;
                        // its known observation alone is never that retirement.
                        await census.DisposeAsync().ConfigureAwait(false);
                        await actualUnion.FinishIndexedReaderAsync(reader, token).ConfigureAwait(false);
                        packFinish = pack.FinishAsync(token); var actualKnown = await packFinish.ConfigureAwait(false);
                        KnownPack = actualKnown; return actualKnown;
                    }
                    catch (Exception error) { ObserveBody(error); throw; } // raw A before Ledger/Spool enclosing cleanup
                }
                ledgerConsumer = globalPhase is null ? ledger.RunRetainedUseAsync(Borrower, token) :
                    globalPhase.RunMaterialContributionAsync(Borrower, token);
                result = await ledgerConsumer.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; ObserveBody(error); }
            finally
            {
                try { current.Value = frame.Parent; } catch (Exception error) { first ??= error; ObserveRetirement(error); }
                frame.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result ?? throw ManagedAssetHeld();
        }
        internal sealed class CapturedManagedAssetUnion : IAsyncDisposable
        {
            private const long WorkingBytes = 131440; // 2*65536+256+80+32, charged before the census factory.
            private readonly ProfileManagedAssetCapture? owner;
            private readonly PortableMailCaptureOwner? sqlOwner;
            private readonly ProfileRecoveryRootCapture? historicalRoot;
            private readonly ProfileExportAssetLedger? historicalLedger;
            private readonly ProfileExportOutputRegistry? historicalRegistry;
            private readonly ProfileExportAssetLedger.GlobalCapturePhase? historicalPhase;
            private ProfileManagedAssetCapture CurrentOwner => owner ?? throw ManagedAssetHeld();
            private ProfileExportAssetLedger Ledger => owner?.ledger ?? historicalLedger ?? throw ManagedAssetHeld();
            private ProfileExportOutputRegistry Registry => owner?.registry ?? historicalRegistry ?? throw ManagedAssetHeld();
            private bool Historical => historicalRoot is not null;
            private void RequireBody()
            { if (owner is { } actual) actual.RequireCapturedBody(this); else historicalRoot!.RequireHistoricalMaterialDriver(this); }
            private void ObserveBody(Exception error)
            { if (owner is { } actual) actual.ObserveBody(error); else historicalRoot!.ObserveHistoricalMaterialBody(error); }
            private void RequireWriterDestination(ProfileExportAssetLedger.SourceSlot source)
            {
                if (owner is not null) sqlOwner!.RequireCapturedUnionCopiedWriterDestination(Ledger,Registry);
                else historicalRoot!.RequireHistoricalMaterialWriterDestination(this,source);
            }
            private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task closeRunner;
            private readonly object unionGate = new();
            private ProfilePortableSqlAssociationRead? association;
            private Task? copy, associationClose, sqlClose, seal, native, indexed, final;
            private LeafAssociation? leaf;
            internal bool MatchesHistoryBodyLeaf(object exactLeaf,ProfileManagedBlobSourceRead.CensusEntry entry,
                FileStream file,ProfileManagedBlobSourceRead.Census.LeafResources resources,string finalKey)
            {
                if (!ReferenceEquals(leaf,exactLeaf) || leaf is null) throw ManagedAssetHeld();
                return leaf.MatchesHistoryLeaf(entry,file,resources,finalKey);
            }
            internal void RetainHistoryBodyTarget(ProfileMailOutcomeHistoryCapture actual,ProfileTransferCapturePackTarget target)
            {
                var current = leaf ?? throw ManagedAssetHeld();
                current.RetainHistoryTarget(actual,target);
            }
            private byte[]? firstChunk, secondChunk, tuple, observationCopy, rowCopy;
            private bool workingReserved, closing;
            private Exception? retirement;
            internal CapturedManagedAssetUnion(ProfileManagedAssetCapture owner, ProfilePortableMailCapture actualSql)
            { this.owner = owner; sqlOwner = actualSql as PortableMailCaptureOwner ?? throw ManagedAssetHeld(); closeRunner = CloseAsync(); }
            internal CapturedManagedAssetUnion(ProfileRecoveryRootCapture root, ProfileExportAssetLedger ledger,
                ProfileExportOutputRegistry registry,ProfileExportAssetLedger.GlobalCapturePhase actualPhase)
            { historicalRoot = root; historicalLedger = ledger; historicalRegistry = registry; historicalPhase=actualPhase; closeRunner = CloseAsync(); }
            private void AllocateWorking()
            { firstChunk = new byte[65536]; secondChunk = new byte[65536]; tuple = new byte[256]; observationCopy = new byte[80]; rowCopy = new byte[32]; }
            internal void ReserveHistoricalWorking()
            {
                lock (unionGate)
                {
                    if (!Historical || workingReserved || closing) throw ManagedAssetHeld();
                    Registry.ReserveHistoricalSourceOwnership(checked(WorkingBytes + 8192), 128);
                    workingReserved = true;
                    AllocateWorking();
                }
            }
            internal async Task PrepareHistoricalReaderAsync(ProfileExportAssetLedger.LedgerReader reader,CancellationToken token)
            {
                RequireBody();
                if (!Historical || !workingReserved || closing || indexed is not null) throw ManagedAssetHeld();
                indexed = reader.PrepareCapturedUnionIndexesAsync(token); await indexed.ConfigureAwait(false);
            }
            internal async Task CaptureHistoricalLeafAsync(string episode,ProfileExportAssetLedger.LedgerReader reader,
                ProfileManagedBlobSourceRead.CensusEntry entry,FileStream file,ProfileManagedBlobSourceRead.Census.LeafResources resources,
                ProfileExportOutputRegistry.AssetPackProducer actualPack,long ordinal,CancellationToken token)
            {
                RequireBody();
                if (!Historical || entry.Directory || entry.PhysicalLength < 0) throw ManagedAssetHeld();
                var actualInput=historicalRoot!.ReserveHistoricalMaterialPlanningInput(this,entry,file,resources);
                actualInput.ReserveWorkingBytes(16384); // Before the real leaf/frame/task/plan/record graph.
                var actualLeaf=ReserveCurrentLeaf(reader,entry,file,resources); resources.Retain(actualLeaf);
                var plan=await actualLeaf.StartPlanAsync(token).ConfigureAwait(false);
                var maximum=Math.Min(entry.PhysicalLength,ProfileTransferEnvelopeLimits.MaximumPayloadBytes);
                var actualRecord=actualPack.ReserveRecord(new(ordinal,ProfileTransferAssetType.HistoricalBlob,
                    plan.Disposition,1),maximum);
                actualLeaf.RetainRecord(actualRecord); // The retained leaf owns failures before the original content issuer retains the record.
                var actualContent=historicalRoot.ReserveHistoricalBorrowedBlobContent(episode,entry,file,resources,
                    reader,maximum,actualRecord,plan.ExpectedPlaintextLength,plan.ExpectedPlaintextSha256,
                    actualLeaf.IsStaging ? actualLeaf : null);
                actualLeaf.RetainContent(actualContent);
                await actualContent.CaptureAsync(token).ConfigureAwait(false);
                await actualLeaf.AssociateClosedRecordAsync(token).ConfigureAwait(false);
                await actualLeaf.DisposeAsync().ConfigureAwait(false);
            }
            internal void RequireStagingLeaf(object exactLeaf,ProfileManagedBlobSourceRead.CensusEntry exactEntry,FileStream exactFile,
                ProfileManagedBlobSourceRead.Census.LeafResources exactResources,ProfileExportOutputRegistry.AssetPackProducer.RecordProducer exactRecord,
                int mode,string finalKey,ProfileManagedBlobSourceRead.Census.BorrowedLeafRead exactInput)
            {
                if (!ReferenceEquals(leaf,exactLeaf) || leaf is null) throw ManagedAssetHeld();
                sqlOwner!.RequireCapturedUnionCopiedWriterDestination(Ledger,Registry);
                leaf.RequireStagingBinding(exactEntry,exactFile,exactResources,exactRecord,mode,finalKey,exactInput);
            }
            internal void ReserveAssociation() => association = sqlOwner!.ReserveCapturedUnionAssociation(CurrentOwner, Ledger);
            internal ProfileManagedBlobSourceRead.CensusBudget ReserveWorking(ProfileManagedBlobSourceRead.CensusBudget original)
            {
                lock (unionGate)
                {
                    if (workingReserved || original.MaximumWorkingBytes < WorkingBytes || closing) throw ManagedAssetHeld();
                    workingReserved = true; // Finite root credit consumed BEFORE every actual destination allocation/factory.
                    AllocateWorking();
                }
                return original with { MaximumWorkingBytes = original.MaximumWorkingBytes - WorkingBytes };
            }
            internal async Task PrepareCopiedReferencesAsync(CancellationToken token)
            {
                RequireBody();
                if (!workingReserved || copy is not null || association is null) throw ManagedAssetHeld();
                copy = association.CopyToAssetLedgerAsync(token); await copy.ConfigureAwait(false);
                if (CurrentOwner.globalPhase is not null) CurrentOwner.CopiedSqlNamespace = association.CopyCapturedNamespaceObservation();
                associationClose = CloseAssociationAsync(association); await associationClose.ConfigureAwait(false);
                sqlClose = CloseSqlAsync(sqlOwner!); await sqlClose.ConfigureAwait(false);
                // The genuine same SQL physical lifetime is closed BEFORE shared
                // native phase admission. This union is not a Result child.
                if (CurrentOwner.globalPhase is null)
                {
                    seal = Ledger.SealReferencesAsync(token); await seal.ConfigureAwait(false);
                    native = Ledger.BeginMatchedReceiptsAsync(token); await native.ConfigureAwait(false);
                }
            }
            internal async Task PrepareIndexedReaderAsync(ProfileExportAssetLedger.LedgerReader reader, CancellationToken token)
            {
                RequireBody();
                if (sqlClose is not { IsCompletedSuccessfully: true }) throw ManagedAssetHeld();
                if (CurrentOwner.globalPhase is { } actualGlobal) actualGlobal.RequireMaterialPhase(Ledger);
                else if (native is not { IsCompletedSuccessfully: true }) throw ManagedAssetHeld();
                indexed = reader.PrepareCapturedUnionIndexesAsync(token); await indexed.ConfigureAwait(false);
            }
            internal LeafAssociation ReserveCurrentLeaf(ProfileExportAssetLedger.LedgerReader reader,
                ProfileManagedBlobSourceRead.CensusEntry entry, FileStream file, ProfileManagedBlobSourceRead.Census.LeafResources resources)
            {
                RequireBody(); if (closing || indexed is not { IsCompletedSuccessfully: true }) throw ManagedAssetHeld();
                leaf?.RequireClosed(); var actual = new LeafAssociation(this, reader, entry, file, resources); leaf = actual; return actual;
            }
            internal async Task FinishIndexedReaderAsync(ProfileExportAssetLedger.LedgerReader reader, CancellationToken token)
            {
                RequireBody(); leaf?.RequireClosed();
                // One immutable source pass while the real dense parent tape is
                // still readable. The following phase reset never destroys a
                // context needed for classifying a value-bearing source pointer.
                while (await reader.ReadNextSourceAsync(token).ConfigureAwait(false) is { } captured)
                {
                    if (captured.Occurrence is { Presence: ProfileExportAssetLedger.Presence.Value } layout &&
                        layout.Source.Root == (Historical ? ProfileExportAssetLedger.RootKind.HistoricalRecovery : ProfileExportAssetLedger.RootKind.ManagedMailboxBlob) &&
                        layout.Source.Carrier == ProfileExportAssetLedger.CarrierKind.Sql)
                        _ = await ClassifyAsync(reader, captured.Location, layout, null, token).ConfigureAwait(false);
                }
                if (Historical || CurrentOwner.globalPhase is not null) return; // One original global merge after every actual material borrower closes.
                final = reader.FinishCapturedUnionReceiptsAsync(token); await final.ConfigureAwait(false);
                // Complete exact source/match traversal: current-valued missing
                // content holds; historical/intents/null/empty stay on immutable0.
                ProfileExportAssetLedger.SortedRecord? pending = null;
                while ((pending ?? await reader.ReadNextSortedAsync(token).ConfigureAwait(false)) is { } item)
                {
                    pending = null; if (item.Receipt is not null) throw ManagedAssetHeld();
                    var next = await reader.ReadNextSortedAsync(token).ConfigureAwait(false);
                    var matched = next is { Receipt: not null } candidate && candidate.Source.TapeOffset == item.Source.TapeOffset;
                    if (!matched)
                    {
                        if (await IsRequiredCurrentSqlAsync(reader, item.Source, token).ConfigureAwait(false))
                            throw new InvalidDataException("A captured current SQL content pointer has no actual authenticated native content.");
                        pending = next;
                    }
                }
            }
            private async Task<bool> IsRequiredCurrentSqlAsync(ProfileExportAssetLedger.LedgerReader reader,
                ProfileExportAssetLedger.OccurrenceLocator source, CancellationToken token)
            {
                var layout = await reader.ReadCapturedOccurrenceLayoutAsync(source, token).ConfigureAwait(false);
                if (layout.Source.Root != ProfileExportAssetLedger.RootKind.ManagedMailboxBlob || layout.Source.Carrier != ProfileExportAssetLedger.CarrierKind.Sql) return false;
                await ReadTupleAsync(reader, source, layout, token).ConfigureAwait(false);
                // Every value-bearing source/context was already validated
                // before the selected dense-tape reset; these three closed
                // persisted-pointer routes alone require native content.
                return tuple![83] is 1 or 10 or 11;
            }
            internal async Task ReadTupleAsync(ProfileExportAssetLedger.LedgerReader reader,
                ProfileExportAssetLedger.OccurrenceLocator source, ProfileExportAssetLedger.OccurrenceLayout layout, CancellationToken token)
            {
                var historicalCatalog=Historical ? historicalRoot!.RequireHistoricalMaterialSource(this,layout.Source) : 0;
                if (layout.TupleLength != 256 || (Historical ? layout.Source.Root != ProfileExportAssetLedger.RootKind.HistoricalRecovery :
                    layout.Source.Ordinal != 0 || layout.Source.Root != ProfileExportAssetLedger.RootKind.ManagedMailboxBlob) ||
                    layout.Source.Carrier != ProfileExportAssetLedger.CarrierKind.Sql) throw ManagedAssetHeld();
                var tupleBytes = tuple ?? throw ManagedAssetHeld();
                var amount = await reader.ReadKeyOrTupleChunkAsync(source, layout.KeyLength, tupleBytes, token).ConfigureAwait(false);
                if (amount != 256 || !(Historical ? tupleBytes.AsSpan(0,8).SequenceEqual("TSAC0002"u8) &&
                    BinaryPrimitives.ReadInt32LittleEndian(tupleBytes.AsSpan(16))==historicalCatalog : tupleBytes.AsSpan(0, 8).SequenceEqual("TSAC0001"u8)) ||
                    (!Historical && BinaryPrimitives.ReadInt64LittleEndian(tupleBytes.AsSpan(8)) != layout.CarrierOrdinal) ||
                    BinaryPrimitives.ReadInt64LittleEndian(tupleBytes.AsSpan(24)) < 0 || tupleBytes[83] > 24 ||
                    tupleBytes.AsSpan(80, 3).IndexOfAnyExcept((byte)0) >= 0 || tupleBytes.AsSpan(84).IndexOfAnyExcept((byte)0) >= 0) throw ManagedAssetHeld();
                if(Historical)historicalRoot!.RequireHistoricalMaterialRow(this,layout.Source,
                    BinaryPrimitives.ReadInt64LittleEndian(tupleBytes.AsSpan(8)),layout.CarrierOrdinal);
            }
            private static async Task CloseAssociationAsync(ProfilePortableSqlAssociationRead actual) => await actual.DisposeAsync().ConfigureAwait(false);
            private static async Task CloseSqlAsync(PortableMailCaptureOwner actual) => await actual.DisposeAsync().ConfigureAwait(false);
            private void ObserveRetirement(Exception error)
            {
                lock (unionGate) retirement ??= error;
                if (owner is { } actual) actual.ObserveRetirement(error); else historicalRoot!.ObserveHistoricalMaterialRetirement(error);
            }
            public ValueTask DisposeAsync()
            {
                if (owner is { } actual) actual.RequireNotCurrentProducer(); else historicalRoot!.RequireNotCurrentProducer();
                leaf?.RequireNotCurrent();
                lock (unionGate) closing = true; closeStart.TrySetResult(); return new(closed.Task);
            }
            private async Task CloseAsync()
            {
                Exception? first = null;
                try
                {
                    await closeStart.Task.ConfigureAwait(false);
                    if (copy is not null) try { await copy.ConfigureAwait(false); } catch { }
                    if (leaf is not null) try { await leaf.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; ObserveRetirement(error); }
                    if (association is not null)
                        try { associationClose ??= CloseAssociationAsync(association); await associationClose.ConfigureAwait(false); }
                        catch (Exception error) { first ??= error; ObserveRetirement(error); }
                    if (sqlOwner is not null)
                        try { sqlClose ??= CloseSqlAsync(sqlOwner); await sqlClose.ConfigureAwait(false); }
                        catch (Exception error) { first ??= error; ObserveRetirement(error); }
                    if (owner is { } actualOwner)
                    {
                        if (actualOwner.ledgerConsumer is not null) try { await actualOwner.ledgerConsumer.ConfigureAwait(false); } catch { }
                        lock (actualOwner.gate) first ??= actualOwner.retirement;
                    }
                    else historicalRoot!.RequireHistoricalMaterialRetirement();
                    lock (unionGate) first ??= retirement;
                    if (first is null)
                    {
                        Ledger.RequireCapturedUnionCopiedSettlement();
                        Zero(ref firstChunk); Zero(ref secondChunk); Zero(ref tuple); Zero(ref observationCopy); Zero(ref rowCopy);
                    }
                }
                catch (Exception error) { first ??= error; ObserveRetirement(error); }
                if (first is null) closed.TrySetResult(); else closed.TrySetException(first);
            }
            private static void Zero(ref byte[]? slot)
            { if (slot is { } actual) CryptographicOperations.ZeroMemory(actual); slot = null; }
            private readonly record struct Semantics(bool Current, bool Historical, long? Length,
                bool HasDigest, ulong D0, ulong D1, ulong D2, ulong D3)
            {
                internal ProfileExportAssetLedger.CapturedWriterObservation? Writer { get; init; }
                internal bool CompletedHistoricalStaging { get; init; }
            }
            private static string TableName(int catalog, int ordinal)
            {
                if (catalog <= 0 || ordinal < 0) throw ManagedAssetHeld(); var index = 0;
                foreach (var definition in ProfileSqlTablesForCatalog(catalog))
                    if (definition.MinimumCatalog <= catalog)
                    { if (index++ == ordinal) return definition.Name; }
                throw ManagedAssetHeld();
            }
            private static string RouteTable(byte route) => route switch
            {
                0 => "account_removal_photo_pointer_entries", 1 => "attachments", 2 => "contacts",
                3 => "deferred_blob_deletion_candidates", 4 => "draft_publication_blobs", 5 or 6 => "generic_blob_publications",
                7 => "generic_blob_retirement_observations", 8 => "local_import_blob_publications", 9 => "local_import_message_creations",
                10 => "messages", 11 => "mime_parts", 12 => "provider_content_previous_attachments",
                13 or 14 => "provider_content_previous_messages", 15 => "provider_content_previous_parts",
                16 => "provider_content_publication_blobs", 17 or 18 => "restore_import_quarantine_items", 19 or 20 => "restore_import_quarantine_items_v8", 21 or 22 => "restore_import_quarantine_items_v9", 23 or 24 => "restore_import_quarantine_items_v10", _ => throw ManagedAssetHeld()
            };
            private static ProfileExportAssetLedger.AssetType RouteType(byte route) => route switch
            {
                0 => ProfileExportAssetLedger.AssetType.RemovalOrHistoricalPhoto, 2 => ProfileExportAssetLedger.AssetType.PhotoImage,
                1 or 4 or 11 or 12 or 15 => ProfileExportAssetLedger.AssetType.Attachment,
                5 or 6 or 17 or 18 or 19 or 20 or 21 or 22 => ProfileExportAssetLedger.AssetType.GenericContent,
                9 or 10 or 13 or 14 => ProfileExportAssetLedger.AssetType.RawMime,
                3 or 7 or 8 or 16 => ProfileExportAssetLedger.AssetType.PublicationOrHistoricalBlob, _ => throw ManagedAssetHeld()
            };
            private static string RouteColumn(byte route) => route switch
            {
                0 => "raw_photo_uri", 2 => "photo_uri", 5 or 17 or 19 or 21 or 23 => "spool_storage_key", 6 => "final_storage_key",
                9 => "raw_storage_key", 10 or 13 => "raw_mime_storage_key", 14 => "creation_raw_storage_key", _ => "storage_key"
            };
            private static void CheckScalars(uint flags, long length, ulong d0, ulong d1, ulong d2, ulong d3, int state)
            {
                if ((flags & ~511U) != 0 || (flags & 7) is not (1 or 2 or 4) || (flags & 56) is not (8 or 16 or 32) ||
                    (flags & 448) is not (64 or 128 or 256) || (flags & 1) != 0 && length < 0 || (flags & 1) == 0 && length != -1 ||
                    (flags & 8) == 0 && (d0 | d1 | d2 | d3) != 0 || (flags & 64) == 0 && state != 0 ||
                    (flags & (4 | 32 | 256)) != 0) throw ManagedAssetHeld();
            }
            private async Task<Semantics> ClassifyAsync(ProfileExportAssetLedger.LedgerReader reader,
                ProfileExportAssetLedger.OccurrenceLocator source, ProfileExportAssetLedger.OccurrenceLayout layout,
                ProfileTransferAssetType? actualMaterial, CancellationToken token)
            {
                await ReadTupleAsync(reader, source, layout, token).ConfigureAwait(false);
                var bytes = tuple!; var route = bytes[83]; var catalog = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16));
                var table = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(20));
                var name = TableName(catalog, table); var columns = Tapal.Core.Domain.ProfileTransferSqlCarrierPolicy.Specification(name, catalog).Columns;
                if (name != RouteTable(route) || layout.Type != (Historical ? ProfileExportAssetLedger.AssetType.HistoricalBlob : RouteType(route)) || layout.FieldOrdinal >= columns.Count ||
                    columns[layout.FieldOrdinal].Name != RouteColumn(route)) throw ManagedAssetHeld();
                var flags = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(32)); var state = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(36));
                var length = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(40));
                var d0 = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(48)); var d1 = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(56));
                var d2 = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(64)); var d3 = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(72));
                CheckScalars(flags, length, d0, d1, d2, d3, state);
                var root = await reader.ReadCapturedRowContextAsync(layout.CarrierOrdinal, token).ConfigureAwait(false);
                ProfileExportAssetLedger.CapturedRowContext first = default, second = default, firstNext = default, secondNext = default;
                if (root.FirstParent is { } a)
                { first = await reader.ReadCapturedRowContextAsync(a.ParentLocator, token).ConfigureAwait(false); RequireFamily(first, a); }
                if (root.SecondParent is { } b)
                { second = await reader.ReadCapturedRowContextAsync(b.ParentLocator, token).ConfigureAwait(false); RequireFamily(second, b); }
                if (first.FirstParent is { } aa)
                {
                    if (first.SecondParent is not null || aa.ParentLocator == layout.CarrierOrdinal || root.SecondParent?.ParentLocator == aa.ParentLocator) throw ManagedAssetHeld();
                    firstNext = await reader.ReadCapturedRowContextAsync(aa.ParentLocator, token).ConfigureAwait(false); RequireFamily(firstNext, aa);
                    if (firstNext.FirstParent is not null || firstNext.SecondParent is not null) throw ManagedAssetHeld();
                }
                if (second.FirstParent is { } bb)
                {
                    if (second.SecondParent is not null || bb.ParentLocator == layout.CarrierOrdinal || root.FirstParent?.ParentLocator == bb.ParentLocator ||
                        first.FirstParent?.ParentLocator == bb.ParentLocator) throw ManagedAssetHeld();
                    secondNext = await reader.ReadCapturedRowContextAsync(bb.ParentLocator, token).ConfigureAwait(false); RequireFamily(secondNext, bb);
                    if (secondNext.FirstParent is not null || secondNext.SecondParent is not null) throw ManagedAssetHeld();
                }
                static void RequireFamily(ProfileExportAssetLedger.CapturedRowContext context, ProfileExportAssetLedger.ParentEdgeData edge)
                {
                    if (context.Observation is not { } observed || observed.GlobalRow != edge.ParentLocator || observed.Family != edge.Family) throw ManagedAssetHeld();
                }
                bool hasDraft = false, hasProvider = false, hasPlan = false, hasMessage = false;
                void Observe(ProfileExportAssetLedger.CapturedParentObservation? data)
                {
                    if (data is not { } observation) return;
                    if (observation.Source != layout.Source) throw ManagedAssetHeld();
                    var parentName = TableName(catalog, observation.TableOrdinal);
                    CheckScalars(observation.Flags, observation.ExpectedLength, observation.Digest0, observation.Digest1, observation.Digest2, observation.Digest3, observation.InertState);
                    // Only comparison-bearing same-content plans are joined. A
                    // message/account aggregate never imposes a different asset's size.
                    if (parentName is "draft_publications" or "provider_content_publications")
                    {
                        if ((observation.Flags & 64) == 0 || observation.InertState is not (1 or 2 or 3)) throw ManagedAssetHeld();
                        hasDraft |= parentName == "draft_publications"; hasProvider |= parentName == "provider_content_publications";
                    }
                    if (parentName == "messages") hasMessage = true;
                    if (parentName == "generic_blob_publication_plans")
                    {
                        hasPlan = true;
                        if ((observation.Flags & 1) == 0 || (observation.Flags & 8) == 0) throw ManagedAssetHeld();
                        if ((flags & 1) != 0 && length != observation.ExpectedLength || (flags & 8) != 0 &&
                            (d0 != observation.Digest0 || d1 != observation.Digest1 || d2 != observation.Digest2 || d3 != observation.Digest3)) throw ManagedAssetHeld();
                        flags |= 1 | 8; flags &= ~(2U | 16U); length = observation.ExpectedLength;
                        d0 = observation.Digest0; d1 = observation.Digest1; d2 = observation.Digest2; d3 = observation.Digest3;
                    }
                }
                Observe(root.Observation); Observe(first.Observation); Observe(second.Observation); Observe(firstNext.Observation); Observe(secondNext.Observation);
                if ((route is 1 or 11) && !hasMessage) throw ManagedAssetHeld();
                if (route == 4 && !hasDraft || route == 16 && !hasProvider) throw ManagedAssetHeld();
                if (route == 3 && ((flags & 64) == 0 || state != 7)) throw ManagedAssetHeld();
                if (route == 8 && ((flags & 64) == 0 || state is not (6 or 2))) throw ManagedAssetHeld();
                if (route is 5 or 6)
                {
                    if ((flags & 64) == 0 || state is not (4 or 5 or 2 or 3) || (state is 5 or 2) && !hasPlan || state == 4 && hasPlan) throw ManagedAssetHeld();
                    // Only the privately copied same-Store row can select a
                    // writer-derived staging reader. Historical policy1 remains held.
                    if (root.Writer is { } binding)
                    {
                        RequireWriterDestination(layout.Source);
                        if (binding.Catalog!=catalog || binding.TableOrdinal!=table || binding.GlobalRow!=layout.CarrierOrdinal ||
                            binding.SourceRowOrdinal!=BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(24)) || binding.Match!=1 ||
                            (Historical ? binding.Mode != 2 : binding.Mode is not (0 or 2)) || binding.Material is not (1 or 2) ||
                            (route==5 ? binding.Spool.TapeOffset : binding.Final.TapeOffset)!=source.TapeOffset ||
                            actualMaterial is { } actualKind && (int)actualKind != binding.Material) throw ManagedAssetHeld();
                    }
                    else if (route==5 && actualMaterial is not null) throw ManagedAssetHeld();
                }
                if (route is 17 or 18 or 19 or 20 or 21 or 22 or 23 or 24)
                {
                    // Exact appended102 table and both original GenericContent
                    // occurrence operands; actual quarantine material is Attachment.
                    // This actual copied row/config binding supplies the original
                    // staging reader, including strict current-format admission.
                    if ((route is 23 or 24 ? catalog is not (111 or 112 or 113 or 114 or 115 or 116 or 117) : route is 21 or 22 ? catalog is not (110 or 111 or 112 or 113 or 114 or 115 or 116 or 117) : route is 19 or 20 ? catalog is not (109 or 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117) : catalog is not (102 or 103 or 104 or 105 or 106 or 107 or 108 or 109 or 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117)) || (flags & 64) == 0 || state != 2 || root.Writer is not { } binding)
                        throw ManagedAssetHeld();
                    RequireWriterDestination(layout.Source);
                    if (binding.Catalog != catalog || binding.TableOrdinal != table || binding.GlobalRow != layout.CarrierOrdinal ||
                        binding.SourceRowOrdinal != BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(24)) ||
                        binding.Mode != 2 || binding.Match != 1 || binding.Material != 1 ||
                        (route is 17 or 19 or 21 or 23 ? binding.Spool.TapeOffset : binding.Final.TapeOffset) != source.TapeOffset ||
                        actualMaterial is { } actualKind && actualKind != ProfileTransferAssetType.Attachment)
                        throw ManagedAssetHeld();
                }
                if (actualMaterial is { } material &&
                    (RouteType(route) == ProfileExportAssetLedger.AssetType.Attachment && material != ProfileTransferAssetType.Attachment ||
                     RouteType(route) == ProfileExportAssetLedger.AssetType.RawMime && material != ProfileTransferAssetType.RawMime)) throw ManagedAssetHeld();
                return new(!Historical && route is (1 or 10 or 11), Historical || route is not (1 or 10 or 11), (flags & 1) != 0 ? length : null,
                    (flags & 8) != 0, d0, d1, d2, d3)
                {
                    Writer=root.Writer,
                    CompletedHistoricalStaging=Historical && route==5 && state is (5 or 3) && hasPlan &&
                        (flags & (1 | 8))==(1 | 8) && root.Writer is { Mode:2, Match:1 }
                };
            }
            private static string DigestText(ulong d0, ulong d1, ulong d2, ulong d3)
            {
                // Exact Source7 scalar digest order; only 64 bounded characters.
                Span<byte> bytes = stackalloc byte[32]; BinaryPrimitives.WriteUInt64LittleEndian(bytes, d0);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], d1); BinaryPrimitives.WriteUInt64LittleEndian(bytes[16..], d2);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes[24..], d3); return Convert.ToHexStringLower(bytes);
            }
            internal sealed class LeafAssociation : IAsyncDisposable
            {
                private readonly CapturedManagedAssetUnion union;
                private readonly ProfileExportAssetLedger.LedgerReader reader;
                private readonly ProfileManagedBlobSourceRead.CensusEntry entry;
                private readonly FileStream file;
                private readonly ProfileManagedBlobSourceRead.Census.LeafResources resources;
                private readonly TaskCompletionSource<bool> start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
                private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                private readonly Task<ProfileManagedAssetLeafPlan> plan;
                private readonly Task closeRunner;
                private static readonly AsyncLocal<LeafFrame?> currentLeaf = new();
                private readonly LeafFrame frame;
                private ProfileExportAssetLedger.LedgerReader.CapturedKeyGroup? group;
                private ProfileExportOutputRegistry.AssetPackProducer.RecordProducer? record;
                private AttachmentBlobStore.BorrowedManagedBlobContent? content;
                private Task? command, association, contentClose, recordClose, groupClose;
                private Exception? retirement;
                private readonly object leafGate = new();
                private bool closing;
                private ProfileManagedAssetLeafPlan? knownPlan;
                internal bool IsStaging => entry.RelativeComponents.Count==2 && entry.RelativeComponents[0]==".staging" || IsHistoricalStaging;
                private bool IsHistoricalStaging => union.Historical && entry.RelativeComponents.Count==4 &&
                    entry.RelativeComponents[0].Length==60 && entry.RelativeComponents[1]=="blobs" && entry.RelativeComponents[2]==".staging";
                internal bool HasCapturedWriterContent => stagingMode is (0 or 2); // Only populated from the genuine copied same-row writer below.
                private int stagingMode=-1;
                private string? stagingFinalKey;
                private ProfileManagedBlobSourceRead.Census.BorrowedLeafRead? stagingRead;
                private AttachmentBlobStore.CapturedStagingSourceBinding? stagingBinding;
                private sealed class LeafFrame(LeafAssociation owner, LeafFrame? parent)
                { internal readonly LeafAssociation Owner = owner; internal readonly LeafFrame? Parent = parent; internal bool Live; }
                internal LeafAssociation(CapturedManagedAssetUnion union, ProfileExportAssetLedger.LedgerReader reader,
                    ProfileManagedBlobSourceRead.CensusEntry entry, FileStream file, ProfileManagedBlobSourceRead.Census.LeafResources resources)
                {
                    this.union = union; this.reader = reader; this.entry = entry; this.file = file; this.resources = resources;
                    frame = new(this, currentLeaf.Value); plan = ProducePlanAsync(); closeRunner = CloseAsync();
                }
                private void RequireCurrentDriver()
                {
                    union.RequireBody();
                    if (!ReferenceEquals(union.leaf, this) || closing || entry.Directory || entry.PhysicalLength < 0 || file is null || resources is null) throw ManagedAssetHeld();
                }
                internal Task<ProfileManagedAssetLeafPlan> StartPlanAsync(CancellationToken token)
                { RequireCurrentDriver(); token.ThrowIfCancellationRequested(); lock (leafGate) actualToken = token; start.TrySetResult(true); return plan; }
                private CancellationToken actualToken;
                private async Task<ProfileManagedAssetLeafPlan> ProducePlanAsync()
                {
                    Exception? first = null; ProfileManagedAssetLeafPlan? result = null;
                    try
                    {
                        if (!await start.Task.ConfigureAwait(false)) throw ManagedAssetHeld();
                        frame.Live = true; currentLeaf.Value = frame; RequireCurrentDriver(); var token = actualToken;
                        ProfileTransferAssetType? selectedMaterial=IsStaging ? null : Material(entry.RelativeComponents,union.Historical ? 2 : 0);
                        if (IsStaging)
                        {
                            var name=entry.RelativeComponents[union.Historical ? 3 : 1];
                            if (name.Length!=60 || !name.StartsWith("generic-publication-",StringComparison.Ordinal) || !name.EndsWith(".capture",StringComparison.Ordinal)) throw ManagedAssetHeld();
                            for (var i=20;i<52;i++) if (name[i] is not (>= '0' and <= '9' or >= 'a' and <= 'f')) throw ManagedAssetHeld();
                            stagingRead=union.Historical ? union.historicalRoot!.ReserveHistoricalMaterialPlanningInput(union,entry,file,resources) :
                                union.CurrentOwner.census!.ReserveStagingPlanningInput(entry,file,resources);
                            if(!union.Historical)resources.Retain(stagingRead); // Historical issuer already retains the same node-issued input.
                        }
                        group = union.Historical ? reader.ReserveCapturedRootKeyGroup(union.historicalPhase??throw ManagedAssetHeld(),ProfileExportAssetLedger.RootKind.HistoricalRecovery,entry.RelativeComponents) :
                            reader.ReserveCapturedMailboxKeyGroup(entry.RelativeComponents);
                        command = group.PrepareAsync(token); await command.ConfigureAwait(false);
                        bool current = false, historical = false, hasDigest = false; long? length = null; ulong d0 = 0, d1 = 0, d2 = 0, d3 = 0;
                        while (await group.ReadNextAsync(token).ConfigureAwait(false) is { } occurrence)
                        {
                            var layout = occurrence.Occurrence ?? throw ManagedAssetHeld();
                            var semantic = await union.ClassifyAsync(reader, occurrence.Location, layout, selectedMaterial, token).ConfigureAwait(false);
                            if (IsHistoricalStaging && !semantic.CompletedHistoricalStaging) throw ManagedAssetHeld();
                            if (IsStaging || semantic.Writer is not null)
                            {
                                if (semantic.Writer is not { } writer || (IsStaging ? writer.Spool.TapeOffset : writer.Final.TapeOffset)!=occurrence.Location.TapeOffset) throw ManagedAssetHeld();
                                if (stagingRead is null)
                                {
                                    stagingRead=union.Historical ? union.historicalRoot!.ReserveHistoricalMaterialPlanningInput(union,entry,file,resources) :
                                        union.CurrentOwner.census!.ReserveStagingPlanningInput(entry,file,resources);
                                    if(!union.Historical)resources.Retain(stagingRead); // Historical issuer already retained this exact one input.
                                }
                                var observedMaterial=(ProfileTransferAssetType)writer.Material;
                                if (selectedMaterial is { } priorMaterial && priorMaterial!=observedMaterial || stagingMode!=-1 && stagingMode!=writer.Mode) throw ManagedAssetHeld();
                                selectedMaterial=observedMaterial; stagingMode=writer.Mode;
                                var finalLayout=await reader.ReadCapturedOccurrenceLayoutAsync(writer.Final,token).ConfigureAwait(false);
                                if (finalLayout.Presence!=ProfileExportAssetLedger.Presence.Value || finalLayout.CarrierOrdinal!=layout.CarrierOrdinal ||
                                    finalLayout.Type!=(union.Historical ? ProfileExportAssetLedger.AssetType.HistoricalBlob : ProfileExportAssetLedger.AssetType.GenericContent) || finalLayout.KeyLength is <1 or >152) throw ManagedAssetHeld();
                                var firstChunk = union.firstChunk ?? throw ManagedAssetHeld();
                                var count=await reader.ReadKeyOrTupleChunkAsync(writer.Final,0,firstChunk.AsMemory(0,(int)finalLayout.KeyLength),token).ConfigureAwait(false);
                                if (count!=finalLayout.KeyLength) throw ManagedAssetHeld();
                                System.Text.Encoding decoder=finalLayout.Encoding switch
                                {
                                    ProfileExportAssetLedger.KeyEncoding.Utf8=>new System.Text.UTF8Encoding(false,true),
                                    ProfileExportAssetLedger.KeyEncoding.Utf16LittleEndian=>new System.Text.UnicodeEncoding(false,false,true),
                                    ProfileExportAssetLedger.KeyEncoding.Utf16BigEndian=>new System.Text.UnicodeEncoding(true,false,true),
                                    _=>throw ManagedAssetHeld()
                                };
                                if (stagingFinalKey is null)
                                {
                                    var characters=decoder.GetCharCount(firstChunk,0,count);
                                    stagingRead!.ReserveWorkingBytes(checked(2L*characters));
                                    var final=decoder.GetString(firstChunk,0,count);
                                    if (!ValidFinalKey(final,observedMaterial)) throw ManagedAssetHeld(); stagingFinalKey=final;
                                }
                                else
                                {
                                    var sourceEncoding=finalLayout.Encoding switch
                                    {
                                        ProfileExportAssetLedger.KeyEncoding.Utf8=>ProfileLogicalSqlTextEncoding.Utf8,
                                        ProfileExportAssetLedger.KeyEncoding.Utf16LittleEndian=>ProfileLogicalSqlTextEncoding.Utf16LittleEndian,
                                        ProfileExportAssetLedger.KeyEncoding.Utf16BigEndian=>ProfileLogicalSqlTextEncoding.Utf16BigEndian,
                                        _=>throw ManagedAssetHeld()
                                    };
                                    if (!AttachmentBlobStore.CapturedTextEquals(firstChunk.AsSpan(0,count),sourceEncoding,stagingFinalKey)) throw ManagedAssetHeld();
                                }
                            }
                            if (!IsStaging && stagingFinalKey is not null && !MatchesCurrentFinalLeaf(stagingFinalKey)) throw ManagedAssetHeld();
                            current |= semantic.Current; historical |= semantic.Historical;
                            if (semantic.Length is { } observed)
                            { if (length is { } prior && prior != observed) throw ManagedAssetHeld(); length = observed; }
                            if (semantic.HasDigest)
                            {
                                if (hasDigest && (d0 != semantic.D0 || d1 != semantic.D1 || d2 != semantic.D2 || d3 != semantic.D3)) throw ManagedAssetHeld();
                                hasDigest = true; d0 = semantic.D0; d1 = semantic.D1; d2 = semantic.D2; d3 = semantic.D3;
                            }
                        }
                        var disposition = current ? historical ? ProfileTransferAssetReferenceDisposition.CurrentAndHistorical : ProfileTransferAssetReferenceDisposition.Current :
                            historical ? ProfileTransferAssetReferenceDisposition.Historical : ProfileTransferAssetReferenceDisposition.Unreferenced;
                        if (IsHistoricalStaging && (stagingMode!=2 || stagingFinalKey is null || length is null || !hasDigest || !historical)) throw ManagedAssetHeld();
                        result = knownPlan = new(selectedMaterial ?? throw ManagedAssetHeld(), disposition, length, hasDigest ? DigestText(d0, d1, d2, d3) : null);
                    }
                    catch (Exception error) { first = error; union.ObserveBody(error); }
                    finally
                    {
                        try { currentLeaf.Value = frame.Parent; } catch (Exception error) { first ??= error; RecordRetirement(error); }
                        frame.Live = false;
                    }
                    if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result ?? throw ManagedAssetHeld();
                }
                private static bool ValidFinalKey(string key,ProfileTransferAssetType type)
                {
                    var prefix=type==ProfileTransferAssetType.RawMime ? "raw/generic-raw-" : "attachments/generic-attachment-";
                    var suffix=type==ProfileTransferAssetType.RawMime ? ".eml" : "/content.blob";
                    if (key.Length!=prefix.Length+32+suffix.Length || !key.StartsWith(prefix,StringComparison.Ordinal) || !key.EndsWith(suffix,StringComparison.Ordinal)) return false;
                    foreach(var c in key.AsSpan(prefix.Length,32)) if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
                    return true;
                }
                internal bool MatchesHistoryLeaf(ProfileManagedBlobSourceRead.CensusEntry actualEntry,FileStream actualFile,
                    ProfileManagedBlobSourceRead.Census.LeafResources actualResources,string finalKey)
                {
                    RequireCurrentDriver();
                    if(!ReferenceEquals(entry,actualEntry)||!ReferenceEquals(file,actualFile)||!ReferenceEquals(resources,actualResources))throw ManagedAssetHeld();
                    return !IsStaging&&ValidFinalKey(finalKey,(knownPlan??throw ManagedAssetHeld()).Type)&&MatchesCurrentFinalLeaf(finalKey);
                }
                internal void RetainHistoryTarget(ProfileMailOutcomeHistoryCapture actual,ProfileTransferCapturePackTarget target)
                {
                    RequireCurrentDriver();var actualRecord=record??throw ManagedAssetHeld();var summary=actualRecord.RequireClosedSummary(union.Registry);var reference=actualRecord.Reference;
                    if(!ReferenceEquals(union.CurrentOwner.bodyHistory,actual)||content?.KnownContent is not { } fact||target.ManifestItemId!=reference.PackItemId||
                        target.OperationNamespace!=reference.ArchiveOperationNamespace||target.Root!=reference.Root||target.RecordOrdinal!=summary.Header.RecordOrdinal||
                        target.Type!=summary.Header.Type||target.Schema!=summary.Header.PortableContentSchemaVersion||target.Disposition!=summary.Header.ReferenceDisposition||
                        target.PlaintextLength!=summary.Terminal.ActualPlaintextLength||target.PlaintextSha256!=summary.Terminal.PlaintextSha256)throw ManagedAssetHeld();
                    actual.RetainActualBodyTarget(union.CurrentOwner,this,entry,file,resources,target,fact);
                }
                private bool MatchesCurrentFinalLeaf(string finalKey)
                {
                    var at=0;
                    for (var index=union.Historical ? 2 : 0;index<entry.RelativeComponents.Count;index++)
                    {
                        var component=entry.RelativeComponents[index];
                        if (at!=0) { if (at>=finalKey.Length || finalKey[at++]!='/') return false; }
                        if (component.Length>finalKey.Length-at || !finalKey.AsSpan(at,component.Length).SequenceEqual(component.AsSpan())) return false;
                        at=checked(at+component.Length);
                    }
                    return at==finalKey.Length;
                }
                // The retained binding is usable only for this exact live source
                // tuple. The same private mode/final-AAD context covers staging
                // and writer2 final content; ordinary unbound readers stay exact.
                internal AttachmentBlobStore.CapturedStagingSourceBinding ReserveStagingBinding(ProfileExportOutputRegistry.AssetPackProducer.RecordProducer actualRecord)
                {
                    RequireCurrentDriver();
                    if (!HasCapturedWriterContent || stagingBinding is not null || !ReferenceEquals(record,actualRecord) || stagingFinalKey is null || stagingMode is not (0 or 2) ||
                        !IsStaging && !MatchesCurrentFinalLeaf(stagingFinalKey)) throw ManagedAssetHeld();
                    stagingBinding=union.CurrentOwner.store.blobStore.ReserveCapturedStagingSourceBinding(union.CurrentOwner,this,
                        union.CurrentOwner.census!,union.CurrentOwner.blobRead!,entry,file,resources,actualRecord,stagingMode,stagingFinalKey,stagingRead ?? throw ManagedAssetHeld());
                    return stagingBinding;
                }
                internal void RequireStagingBinding(ProfileManagedBlobSourceRead.CensusEntry exactEntry,FileStream exactFile,
                    ProfileManagedBlobSourceRead.Census.LeafResources exactResources,ProfileExportOutputRegistry.AssetPackProducer.RecordProducer exactRecord,int mode,string finalKey,ProfileManagedBlobSourceRead.Census.BorrowedLeafRead exactInput)
                {
                    RequireCurrentDriver();
                    if (plan is not { IsCompletedSuccessfully:true } || !HasCapturedWriterContent || !ReferenceEquals(entry,exactEntry) || !ReferenceEquals(file,exactFile) ||
                        !ReferenceEquals(resources,exactResources) || !ReferenceEquals(record,exactRecord) || !ReferenceEquals(stagingRead,exactInput) || mode!=stagingMode || finalKey!=stagingFinalKey ||
                        !IsStaging && !MatchesCurrentFinalLeaf(finalKey)) throw ManagedAssetHeld();
                }
                // This privately completed leaf, rather than a scalar path/key,
                // supplies historical staging authority to the original content engine.
                internal string RequireHistoricalStagingBinding(ProfileRecoveryRootCapture exactRoot,
                    ProfileManagedBlobSourceRead.CensusEntry exactEntry,FileStream exactFile,
                    ProfileManagedBlobSourceRead.Census.LeafResources exactResources,
                    ProfileExportOutputRegistry.AssetPackProducer.RecordProducer exactRecord,
                    ProfileManagedBlobSourceRead.Census.BorrowedLeafRead exactInput,
                    long? expectedLength,string? expectedSha)
                {
                    RequireCurrentDriver();
                    if (!IsHistoricalStaging || !ReferenceEquals(union.historicalRoot,exactRoot) ||
                        plan is not { IsCompletedSuccessfully:true } || stagingMode!=2 || stagingFinalKey is null ||
                        knownPlan is not { ExpectedPlaintextLength: not null, ExpectedPlaintextSha256: not null } ||
                        !ReferenceEquals(entry,exactEntry) || !ReferenceEquals(file,exactFile) ||
                        !ReferenceEquals(resources,exactResources) || !ReferenceEquals(record,exactRecord) ||
                        !ReferenceEquals(stagingRead,exactInput) || expectedLength!=knownPlan.ExpectedPlaintextLength ||
                        expectedSha!=knownPlan.ExpectedPlaintextSha256 || !ValidFinalKey(stagingFinalKey,knownPlan.Type)) throw ManagedAssetHeld();
                    exactInput.RequireCurrent(); return stagingFinalKey;
                }
                private static ProfileTransferAssetType Material(IReadOnlyList<string> components,int offset=0)
                {
                    if (components.Any(static part => part == ".staging")) throw ManagedAssetHeld();
                    var componentCount=components.Count-offset;
                    if (offset is not (0 or 2) || componentCount<1 || offset==2 && (components[0].Length!=60 || components[1]!="blobs")) throw ManagedAssetHeld();
                    if (componentCount == 2 && components[offset] == "raw" && components[offset+1].EndsWith(".eml", StringComparison.Ordinal)) return ProfileTransferAssetType.RawMime;
                    if (componentCount == 3 && components[offset] == "attachments") return ProfileTransferAssetType.Attachment;
                    if (componentCount != 1) throw ManagedAssetHeld();
                    var key = components[offset]; if (key.Length > 4096 || key.Contains('/') || key.Contains(':')) throw ManagedAssetHeld();
                    var raw = key.StartsWith("raw\\", StringComparison.Ordinal); var attachment = key.StartsWith("attachments\\", StringComparison.Ordinal);
                    var start = 0; var count = 0;
                    for (var at = 0; at <= key.Length; at++)
                    {
                        if (at != key.Length && key[at] != '\\') continue;
                        var length = at - start;
                        if (count != 0)
                        {
                            if (length is <= 0 or > 255 || length == 1 && key[start] == '.' || length == 2 && key[start] == '.' && key[start + 1] == '.') throw ManagedAssetHeld();
                            for (var i = start; i < at; i++) if (!char.IsLetterOrDigit(key[i]) && key[i] is not ('.' or '-' or '_' or ' ')) throw ManagedAssetHeld();
                        }
                        count++; start = at + 1;
                    }
                    if (count == 2 && raw && key.EndsWith(".eml", StringComparison.Ordinal)) return ProfileTransferAssetType.RawMime;
                    if (count == 3 && attachment) return ProfileTransferAssetType.Attachment;
                    throw ManagedAssetHeld();
                }
                internal void RetainRecord(ProfileExportOutputRegistry.AssetPackProducer.RecordProducer actual)
                { RequireCurrentDriver(); if (record is not null || plan is not { IsCompletedSuccessfully: true }) throw ManagedAssetHeld(); record = actual; }
                internal void RetainContent(AttachmentBlobStore.BorrowedManagedBlobContent actual)
                { RequireCurrentDriver(); if (content is not null || record is null) throw ManagedAssetHeld(); content = actual; }
                internal Task AssociateClosedRecordAsync(CancellationToken token)
                {
                    RequireCurrentDriver(); RequireNotCurrent(); lock (leafGate)
                    {
                        if (association is not null) return association;
                        var admission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var actual = AssociateAsync(admission.Task, token); association = actual; admission.TrySetResult(); return actual;
                    }
                }
                private async Task AssociateAsync(Task admission, CancellationToken token)
                {
                    Exception? first = null;
                    try
                    {
                        await admission.ConfigureAwait(false); frame.Live = true; currentLeaf.Value = frame; RequireCurrentDriver();
                        contentClose = CloseContentAsync(content ?? throw ManagedAssetHeld());
                        try { await contentClose.ConfigureAwait(false); } catch (Exception error) { RecordRetirement(error); throw; }
                        recordClose = CloseRecordAsync(record ?? throw ManagedAssetHeld());
                        try { await recordClose.ConfigureAwait(false); } catch (Exception error) { RecordRetirement(error); throw; }
                        if (knownPlan is null || content!.KnownContent is not { } known) throw ManagedAssetHeld();
                        if (knownPlan.ExpectedPlaintextLength is { } length && length != known.PlaintextLength ||
                            knownPlan.ExpectedPlaintextSha256 is { } sha && sha != known.PlaintextSha256) throw ManagedAssetHeld();
                        if (union.owner?.actualClosedRecordConsumer is { } observer)
                        { command = observer(record!, token); await command.ConfigureAwait(false); }
                        command = group!.RewindAsync(token); await command.ConfigureAwait(false);
                        while (await group.ReadNextAsync(token).ConfigureAwait(false) is not null)
                        { command = group.AppendAssociatedActualRecordAsync(record!, token); await command.ConfigureAwait(false); }
                    }
                    catch (Exception error) { first = error; if (!ReferenceEquals(error, retirement)) union.ObserveBody(error); }
                    finally
                    {
                        try { currentLeaf.Value = frame.Parent; } catch (Exception error) { first ??= error; RecordRetirement(error); }
                        frame.Live = false;
                    }
                    if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                }
                internal void RequireNotCurrent()
                { for (var active = currentLeaf.Value; active is not null; active = active.Parent) if (active.Live && ReferenceEquals(active.Owner, this)) throw ManagedAssetHeld(); }
                private void RecordRetirement(Exception error) { lock (leafGate) retirement ??= error; union.ObserveRetirement(error); }
                public ValueTask DisposeAsync()
                { RequireNotCurrent(); lock (leafGate) closing = true; start.TrySetResult(false); closeStart.TrySetResult(); return new(closed.Task); }
                private async Task CloseAsync()
                {
                    Exception? first = null;
                    try
                    {
                        await closeStart.Task.ConfigureAwait(false); try { await plan.ConfigureAwait(false); } catch { }
                        if (association is not null) try { await association.ConfigureAwait(false); } catch { }
                        if (content is not null)
                            try { contentClose ??= CloseContentAsync(content); await contentClose.ConfigureAwait(false); }
                            catch (Exception error) { first ??= error; RecordRetirement(error); }
                        if (record is not null)
                            try { recordClose ??= CloseRecordAsync(record); await recordClose.ConfigureAwait(false); }
                            catch (Exception error) { first ??= error; RecordRetirement(error); }
                        if (group is not null)
                            try { groupClose ??= CloseGroupAsync(group); await groupClose.ConfigureAwait(false); }
                            catch (Exception error) { first ??= error; RecordRetirement(error); }
                        lock (leafGate) first ??= retirement;
                    }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                    if (first is null) closed.TrySetResult(); else closed.TrySetException(first);
                }
                internal void RequireClosed() { lock (leafGate) if (!closed.Task.IsCompletedSuccessfully || retirement is not null) throw ManagedAssetHeld(); }
                private static async Task CloseContentAsync(AttachmentBlobStore.BorrowedManagedBlobContent actual) => await actual.DisposeAsync().ConfigureAwait(false);
                private static async Task CloseRecordAsync(ProfileExportOutputRegistry.AssetPackProducer.RecordProducer actual) => await actual.DisposeAsync().ConfigureAwait(false);
                private static async Task CloseGroupAsync(ProfileExportAssetLedger.LedgerReader.CapturedKeyGroup actual) => await actual.DisposeAsync().ConfigureAwait(false);
            }
        }

        private sealed class PlanInvocation : IAsyncDisposable
        {
            private readonly ProfileManagedAssetCapture owner;
            private readonly ProfileManagedBlobSourceRead.CensusEntry entry;
            private readonly Func<ProfileManagedBlobSourceRead.CensusEntry, CancellationToken, Task<ProfileManagedAssetLeafPlan?>> callback;
            private readonly CancellationToken token;
            private readonly TaskCompletionSource<bool> start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task<ProfileManagedAssetLeafPlan?> actual;
            private readonly Task closeRunner;
            private Task<ProfileManagedAssetLeafPlan?>? actualCallback;
            private static readonly AsyncLocal<PlanFrame?> currentPlan = new();
            private readonly PlanFrame frame;
            private Exception? retirement;
            private sealed class PlanFrame(PlanInvocation owner, PlanFrame? parent)
            { internal readonly PlanInvocation Owner = owner; internal readonly PlanFrame? Parent = parent; internal bool Live; }
            internal PlanInvocation(ProfileManagedAssetCapture owner, ProfileManagedBlobSourceRead.CensusEntry entry,
                Func<ProfileManagedBlobSourceRead.CensusEntry, CancellationToken, Task<ProfileManagedAssetLeafPlan?>> callback, CancellationToken token)
            {
                this.owner = owner; this.entry = entry; this.callback = callback; this.token = token;
                frame = new(this, currentPlan.Value); actual = ProduceAsync(); closeRunner = CloseAsync();
            }
            internal Task<ProfileManagedAssetLeafPlan?> StartAsync() { start.TrySetResult(true); return actual; }
            private async Task<ProfileManagedAssetLeafPlan?> ProduceAsync()
            {
                Exception? first = null; ProfileManagedAssetLeafPlan? result = null;
                try
                {
                    if (!await start.Task.ConfigureAwait(false)) return null;
                    token.ThrowIfCancellationRequested(); frame.Live = true; currentPlan.Value = frame;
                    actualCallback = callback(entry, token); ArgumentNullException.ThrowIfNull(actualCallback);
                    result = await actualCallback.ConfigureAwait(false);
                }
                catch (Exception error) { first = error; owner.ObserveBody(error); }
                finally
                {
                    try { currentPlan.Value = frame.Parent; } catch (Exception error) { first ??= error; retirement ??= error; owner.ObserveRetirement(error); }
                    frame.Live = false;
                }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result;
            }
            public ValueTask DisposeAsync()
            {
                for (var active = currentPlan.Value; active is not null; active = active.Parent)
                    if (active.Live && ReferenceEquals(active.Owner, this)) throw ManagedAssetHeld();
                start.TrySetResult(false); closeStart.TrySetResult(); return new(closed.Task);
            }
            private async Task CloseAsync()
            {
                Exception? first = null;
                try
                {
                    await closeStart.Task.ConfigureAwait(false);
                    try { await actual.ConfigureAwait(false); } catch { }
                    if (retirement is { } error) ExceptionDispatchInfo.Capture(error).Throw();
                }
                catch (Exception error) { first = error; owner.ObserveRetirement(error); }
                if (first is null) closed.TrySetResult(); else closed.TrySetException(first);
            }
        }
        internal void ObserveBody(Exception error)
        {
            if (registry.IsRecordedCaptureRetirement(error)) { ObserveRetirement(error); return; }
            lock (gate) firstBody ??= error; try { mailRead.RecordBodyFailure(error); } catch { }
        }
        private void ObserveRetirement(Exception error) { lock (gate) retirement ??= error; try { mailRead.RecordRetirementFailure(error); } catch { } }
        private void RequireNotCurrentProducer()
        {
            for (var frame = current.Value; frame is not null; frame = frame.Parent) if (frame.Live && ReferenceEquals(frame.Owner, this)) throw ManagedAssetHeld();
            census?.RequireNotCurrentProducer();
        }
        internal void StartClose() { lock (gate) sealedBody = true; closeStart.TrySetResult(); }
        public ValueTask DisposeAsync() { RequireNotCurrentProducer(); StartClose(); return new(closed.Task); }
        private async Task CloseAsync()
        {
            Exception? first = null;
            try
            {
                await closeStart.Task.ConfigureAwait(false); await prepared.Task.ConfigureAwait(false);
                if (globalReferenceRunner is not null) try { await globalReferenceRunner.ConfigureAwait(false); } catch { }
                Task? actual; lock (gate) actual = body; if (actual is not null) try { await actual.ConfigureAwait(false); } catch { }
                if (capturedUnion is not null)
                {
                    if (census is not null) try { await census.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception error) { first ??= error; ObserveRetirement(error); }
                    try { await capturedUnion.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; ObserveRetirement(error); }
                    lock (gate) first ??= retirement;
                }
                else
                {
                if (census is not null) await census.DisposeAsync().ConfigureAwait(false);
                lock (gate) first = retirement;
                }
                // Parent Mail/Blob reads and output pack/Registry remain separate
                // actual owners. No encompassing producer is joined from this child.
            }
            catch (Exception error) { first ??= error; ObserveRetirement(error); }
            if (first is null) closed.TrySetResult(); else closed.TrySetException(first);
        }
    }
}
