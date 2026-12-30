using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

public sealed partial class ProfileExportOutputRegistry
{
    private CaptureObservations? captureObservationReceiver;
    private MailOutcomeHistoryOwnership? mailOutcomeHistoryOwnership;
    // A genuine Registry-issued prepaid arena. Policy values remain data;
    // only this retained issuer can bind its one selected source child.
    public sealed class MailOutcomeHistoryOwnership
    {
        private readonly ProfileExportOutputRegistry registry;
        private readonly object selectedOwner;
        private object? source;
        public ProfileTransferMailOutcomeHistoryBudget Policy { get; }
        public ProfileTransferMailOutcomeHistoryCredits Credits { get; }
        public string PackItemId => Entry.Declaration.ItemId;
        public string ArchiveNamespace => Pack.header.ArchiveOperationNamespace;
        internal AssetPackProducer Pack { get; }
        internal StageEntry Entry { get; }
        internal long EnvelopeChunks { get; }
        internal bool Settled { get; private set; }
        internal StageEntry? BodyEntry { get; private set; }
        private object? actualBodySource;
        internal void BindBodyPack(ProfileExportOutputRegistry actualRegistry,object actualOwner,object actualSource,AssetPackProducer actualPack)
        {
            lock(registry.gate)
            {
                RequireRegistry(actualRegistry);
                if(Credits.BodyCoverage is not { } body || !ReferenceEquals(actualOwner,selectedOwner) || actualBodySource is not null ||
                    actualPack.header.Root!=ProfileTransferAssetRootKind.ManagedMailboxBlob)throw Invalid();
                var stage=actualPack.RequireCaptureObservationStage(registry);
                if(stage.entry.Declaration.ExpectedPlaintextLength!=body.BodyPackUpper || !registry.scopedPayloadSlots.TryGetValue(stage.entry,out var slot))throw Invalid();
                (registry.scopedSchedule??throw Invalid()).BindMailBodyPayloadCapacity(slot,stage.entry,body.BodyPackUpper);
                BodyEntry=stage.entry;actualBodySource=actualSource;
            }
        }
        internal void RequireBodySource(ProfileExportOutputRegistry actualRegistry,object actualOwner,object actualSource)
        {RequireRegistry(actualRegistry);if(!ReferenceEquals(selectedOwner,actualOwner)||!ReferenceEquals(actualBodySource,actualSource)||BodyEntry is null)throw Invalid();}
        // The real source arena was charged once while unfrozen. This fixed
        // debit leaves its remaining actor bytes/reference destinations explicit.
        internal long SourceActorCreditRemaining { get; }
        internal long SourceReferenceCreditRemaining { get; }
        internal MailOutcomeHistoryOwnership(ProfileExportOutputRegistry registry,object owner,
            ProfileTransferMailOutcomeHistoryBudget policy,ProfileTransferMailOutcomeHistoryCredits credits,
            AssetPackProducer pack,StageEntry entry,long actorCreditRemaining,long referenceCreditRemaining)
        {this.registry=registry;selectedOwner=owner;Policy=policy;Credits=credits;Pack=pack;Entry=entry;
         EnvelopeChunks=checked((credits.PackUpper+65535)/65536);SourceActorCreditRemaining=actorCreditRemaining;SourceReferenceCreditRemaining=referenceCreditRemaining;}
        internal void RequireRegistry(ProfileExportOutputRegistry actual)
        {if(!ReferenceEquals(registry,actual)||!ReferenceEquals(registry.mailOutcomeHistoryOwnership,this))throw Invalid();registry.RequireStage(Entry);}
        internal void RequireSettled(ProfileExportOutputRegistry actual)
        {RequireRegistry(actual);if(!Settled)throw Invalid();}
        internal void SettleSource(ProfileExportOutputRegistry actualRegistry,object actualOwner,object actualSource)
        {
            lock(registry.gate)
            {
                RequireSource(actualRegistry,actualOwner,actualSource);RequireRegistry(actualRegistry);
                // Existing pack issuer verifies its actual terminal, stage and
                // successful cached receiver close; no saved fact can settle it.
                Pack.RequireClosedCaptureObservationPack(registry);
                if(registry.firstRetirementFailure is not null)throw Invalid();
                Settled=true;
            }
        }
        internal void BindSource(ProfileExportOutputRegistry actualRegistry,object actualOwner,object actualSource)
        {
            lock(registry.gate)
            {if(!ReferenceEquals(registry,actualRegistry)||!ReferenceEquals(selectedOwner,actualOwner)||source is not null)throw Invalid();source=actualSource;}
        }
        internal void RequireSource(ProfileExportOutputRegistry actualRegistry,object actualOwner,object actualSource)
        {if(!ReferenceEquals(registry,actualRegistry)||!ReferenceEquals(selectedOwner,actualOwner)||!ReferenceEquals(source,actualSource))throw Invalid();}
    }
    public MailOutcomeHistoryOwnership ReserveMailOutcomeHistoryOwnership(object actualConfiguredOwner,
        ProfileTransferMailOutcomeHistoryBudget policy,CaptureStageDeclaration declaration,string archiveNamespace)
    {
        ArgumentNullException.ThrowIfNull(actualConfiguredOwner);ArgumentNullException.ThrowIfNull(policy);
        var credits=policy.RequireFiniteCredits();
        lock(gate)
        {
            if(mailOutcomeHistoryOwnership is not null)throw Invalid();
            (scopedSchedule??throw Invalid()).RequireMailHistorySelectedOwner(actualConfiguredOwner);
            ReserveHistoricalSourceOwnership(checked(credits.SourcePeak-credits.ReferenceDestinations*IntPtr.Size),
                checked((int)credits.ReferenceDestinations)); // Actual cumulative charge while still unfrozen.
            // Pre-pause pure admission includes full prospective item framing,
            // independently of the actual n/sum discovered by the census.
            var maximumItems=captureStages?.Length??throw Invalid();
            var envelopeChunks=checked((credits.PackUpper+65535)/65536);
            var bodyUpper=credits.BodyCoverage?.BodyPackUpper??0;var bodyChunks=checked((bodyUpper+65535)/65536);
            var heldBytes=checked(chargedCaptureBytes+credits.PackUpper+bodyUpper);var heldChunks=checked(chargedCaptureChunks+envelopeChunks+bodyChunks);
            RequireCaptureBudget(maximumItems,heldBytes,heldChunks);
            var heldEnvelope=checked(heldBytes+40L*heldChunks+84L+80L*maximumItems+224);
            (scopedSchedule??throw Invalid()).ReserveMailHistoryEnvelopeGrowth(heldEnvelope);
            if(credits.BodyCoverage is not null)(scopedSchedule??throw Invalid()).ReserveMailBodyPayloadCapacity(bodyUpper);
            if(declaration.MaximumPlaintextLength!=credits.PackUpper)throw Invalid();
            const long actorSlice=262144,tokenPayload=4096,tokenReferences=64;
            var tokenCredit=checked(tokenPayload+tokenReferences*IntPtr.Size);
            if(tokenCredit>actorSlice||tokenReferences>credits.ReferenceDestinations)throw Invalid();
            var actorRemaining=checked(actorSlice-tokenCredit);var referenceRemaining=checked(credits.ReferenceDestinations-tokenReferences); // Actual4608 debit before token/pack owner factories.
            var pack=ReserveAssetPack(declaration,new(archiveNamespace,ProfileTransferAssetRootKind.MailOutcomeHistory));
            var stage=pack.RequireCaptureObservationStage(this);
            ReserveScopedPayloadGrowth(stage.entry,credits.PackUpper); // Real existing disk high-water arena; no second engine.
            var actual=new MailOutcomeHistoryOwnership(this,actualConfiguredOwner,policy with { },credits,pack,stage.entry,actorRemaining,referenceRemaining);
            mailOutcomeHistoryOwnership=actual; // Persistent actual entry credit precedes every source/pack factory.
            return actual;
        }
    }


    // Finite storage ceilings, not source membership or complete-profile facts.
    internal sealed record CaptureObservationsBudget(long MaximumFactRecords,
        long MaximumTargets, long MaximumAliasRecords, int MaximumPayloadGroups)
    {
        internal void Validate()
        {
            if (MaximumFactRecords < 0 || MaximumTargets < 0 || MaximumAliasRecords < 0 ||
                MaximumAliasRecords > MaximumFactRecords || MaximumPayloadGroups < 1 ||
                checked(MaximumFactRecords * CaptureObservations.RecordBytes) > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
                checked(MaximumTargets * CaptureObservations.RecordBytes) > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
                checked(MaximumAliasRecords * CaptureObservations.AliasIndexBytes) > ProfileTransferEnvelopeLimits.MaximumPayloadBytes)
                throw Invalid();
        }
    }

    // This exact receiver is retained before source factories. Its operation
    // identity never grants a DB/file read, target effect or Prepared status.
    internal CaptureObservations ReserveCaptureObservations(object exactOperation,
        CaptureStageDeclaration outputDeclaration, ProfileTransferCaptureHeader header,
        CaptureObservationsBudget budget, bool bindActualHistoricalRoster = false)
    {
        RequireNotCurrentProducer();
        ArgumentNullException.ThrowIfNull(exactOperation); ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(outputDeclaration);
        budget.Validate(); _ = ProfileTransferCaptureArchiveCodec.MeasureHeader(header);
        if (bindActualHistoricalRoster && (ProfileTransferCaptureArchiveCodec.InheritedSyntaxSchema(header.SchemaVersion) != 14 || header.DeclaredSourceCount is < 8 or > 134))
            throw Invalid();
        lock (gate)
        {
            if (captureStages is null || scopedSchedule is not { } schedule || captureObservationReceiver is not null ||
                closing || captureFrozen || envelope is not null || captureCount != 0 ||
                firstBodyFailure is not null || firstRetirementFailure is not null ||
                outputDeclaration.Kind != ProfileTransferPayloadKind.SourceSnapshotObservations ||
                outputDeclaration.PayloadSchemaVersion != header.SchemaVersion ||
                outputDeclaration.MaximumPlaintextLength < ProfileTransferCaptureArchiveCodec.HeaderBytes + ProfileTransferCaptureArchiveCodec.MeasureTerminal(header.SchemaVersion))
                throw Invalid();
            // All requested group capacities, four FileStream copy buffers,
            // codec/measurer state, decoder strings/DTOs, merge frames and
            // serial actors are charged before any receiver/array factory.
            schedule.ReserveCaptureObservationOwner(budget.MaximumPayloadGroups, header.SchemaVersion);
            var output = ReserveCaptureItem(outputDeclaration);
            var actual = new CaptureObservations(this, schedule, exactOperation, output, header with { }, budget with { }, bindActualHistoricalRoster);
            captureObservationReceiver = actual;
            actual.RegisterSlots();
            return actual;
        }
    }

    private void RequireCaptureObservationReceiver(CaptureObservations actual, object operation, bool retirement = false)
    {
        lock (gate)
        {
            if (!ReferenceEquals(captureObservationReceiver, actual) || !actual.IsOperation(operation) ||
                (!retirement && (closing || captureFrozen || envelope is not null ||
                    firstBodyFailure is not null || firstRetirementFailure is not null))) throw Invalid();
        }
    }

    private void RequireCaptureObservationsRetiredForEnvelope() =>
        captureObservationReceiver?.RequireConfirmedPhysicalRetirement();

    internal sealed partial class CaptureObservations : IAsyncDisposable
    {
        internal const int RecordBytes = ProfileTransferCaptureArchiveCodec.MaximumControlBytes;
        internal const int AliasIndexBytes = 32;
        private const int FactTape = 0, TargetTape = 1, AliasFirst = 2, AliasSecond = 3;
        private readonly ProfileExportOutputRegistry registry;
        private readonly CaptureResourceSchedule schedule;
        private readonly object operation;
        private readonly StageProducer output;
        private ProfileTransferCaptureHeader header;
        private readonly int maximumDeclaredSources;
        private readonly bool bindActualHistoricalRoster;
        private bool actualHistoricalRosterBound;
        private readonly CaptureObservationsBudget budget;
        private readonly object receiverGate = new();
        private static readonly AsyncLocal<ObservationFrame?> currentObservation = new();
        private FileStream?[]? files = new FileStream?[4];
        private SlotReservation?[]? slots = new SlotReservation?[4];
        private readonly bool[] attempted = new bool[4], returned = new bool[4];
        private readonly Task?[] fileClose = new Task?[4];
        private PayloadBinding?[]? groups;
        private readonly uint[] packGroups;
        private readonly uint[] soundGroups = new uint[8];
        private byte[]? recordControl = new byte[RecordBytes], writerControl = new byte[RecordBytes];
        private byte[]? aliasLeft = new byte[AliasIndexBytes], aliasRight = new byte[AliasIndexBytes], aliasWrite = new byte[AliasIndexBytes];
        private byte[]? eofControl = new byte[1];
        private readonly CopiedOutputBridge bridge;
        private ProfileTransferCaptureArchiveCodec.Writer? writer;
        private ProfileTransferCaptureArchiveCodec.Measurer? measurer;
        private Task? command, close, closeRunner, nativeOperation, stageOperation, writerClose;
        private bool closing, frozen, finishing, physicallyClosed;
        private Exception? bodyFailure, retirementFailure;
        private uint groupCount;
        private long factCount, targetCount, aliasCount, retainedEncodedBytes;
        private int sortedAliasTape = AliasFirst;
        internal ProfileTransferCaptureSummary? KnownSummary { get; private set; }
        internal ProfileExportPrivateStage.StageFact? KnownStage { get; private set; }

        internal CaptureObservations(ProfileExportOutputRegistry registry, CaptureResourceSchedule schedule,
            object operation, StageProducer output, ProfileTransferCaptureHeader header, CaptureObservationsBudget budget, bool bindActualHistoricalRoster)
        {
            this.registry = registry; this.schedule = schedule; this.operation = operation;
            this.output = output; this.header = header; this.budget = budget;
            this.bindActualHistoricalRoster = bindActualHistoricalRoster;
            maximumDeclaredSources = header.DeclaredSourceCount;
            actualHistoricalRosterBound = !bindActualHistoricalRoster;
            packGroups = new uint[ProfileTransferCaptureArchiveCodec.HasMailOutcomeHistorySyntax(header.SchemaVersion) ? 7 : 6];
            groups = new PayloadBinding?[budget.MaximumPayloadGroups];
            bridge = new(this, output);
        }
        private PayloadBinding? mailCoverageBinding;
        private long mailAttemptPrefixCount=-1,mailFinalCoverageTarget=-1;
        private sealed class PayloadBinding(StageEntry entry, uint ordinal, ushort source,
            ProfileTransferCaptureGroupKind kind, ProfileTransferCaptureSelector selector,
            long first, long count, ProfileTransferDocumentRole role)
        {
            internal readonly StageEntry Entry = entry;
            internal readonly uint Ordinal = ordinal;
            internal readonly ushort Source = source;
            internal readonly ProfileTransferCaptureGroupKind Kind = kind;
            internal readonly ProfileTransferCaptureSelector Selector = selector;
            internal readonly long First = first, Count = count;
            internal readonly ProfileTransferDocumentRole Role = role;
            internal NotificationSoundAssets.ProfileSoundCapture.SoundOutput? Sound;
            internal RulesEpisodeTargets? Rules;
            internal long FirstTarget = -1, TargetCount;
        }
        private sealed class ObservationFrame(CaptureObservations owner, ObservationFrame? parent, bool retirement)
        {
            internal readonly CaptureObservations Owner = owner;
            internal readonly ObservationFrame? Parent = parent;
            internal readonly bool Retirement = retirement;
            internal bool Live;
            internal Task? Actual, Callback;
        }
        internal bool IsOperation(object exact) => ReferenceEquals(operation, exact);
        internal void RegisterSlots()
        {
            var held = slots ?? throw Invalid();
            held[FactTape] = schedule.RegisterSlot(this, SlotKind.CaptureObservationFacts, checked(budget.MaximumFactRecords * RecordBytes), 1);
            held[TargetTape] = schedule.RegisterSlot(this, SlotKind.CaptureObservationTargets, checked(budget.MaximumTargets * RecordBytes), 1);
            held[AliasFirst] = schedule.RegisterSlot(this, SlotKind.CaptureObservationAliasFirst, checked(budget.MaximumAliasRecords * AliasIndexBytes), 1);
            held[AliasSecond] = schedule.RegisterSlot(this, SlotKind.CaptureObservationAliasSecond, checked(budget.MaximumAliasRecords * AliasIndexBytes), 1);
        }
        internal void RequireNotCurrentUse()
        {
            for (var frame = currentObservation.Value; frame is not null; frame = frame.Parent)
                if (frame.Live && ReferenceEquals(frame.Owner, this)) throw Invalid();
        }
        private void RequireCurrentCommand()
        {
            var frame = currentObservation.Value;
            if (frame is null || !frame.Live || frame.Retirement || !ReferenceEquals(frame.Owner, this)) throw Invalid();
            registry.RequireCaptureObservationReceiver(this, operation);
        }
        private Task<T> RunAsync<T>(object exactOperation, Func<Task<T>> action, CancellationToken token)
        {
            RequireNotCurrentUse(); ArgumentNullException.ThrowIfNull(action); token.ThrowIfCancellationRequested();
            TaskCompletionSource start; Task<T> actual; ObservationFrame frame;
            registry.RequireCaptureObservationReceiver(this, exactOperation);
            lock (receiverGate)
            {
                if (closing || frozen || bodyFailure is not null || retirementFailure is not null || command is { IsCompleted: false }) throw Invalid();
                frame = new(this, currentObservation.Value, false);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = RunActualAsync(frame, start.Task, action); frame.Actual = actual; frame.Live = true; command = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<T> RunActualAsync<T>(ObservationFrame frame, Task start, Func<Task<T>> action)
        {
            T result = default!; Exception? first = null;
            try
            {
                await start.ConfigureAwait(false); currentObservation.Value = frame;
                var actual = action(); frame.Callback = actual; result = await actual.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; RecordActualFailure(error); }
            finally
            {
                try { currentObservation.Value = frame.Parent; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                frame.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result;
        }
        private void RecordBody(Exception error)
        { lock (receiverGate) bodyFailure ??= error; registry.RecordBodyFailure(error); }
        private void RecordRetirement(Exception error)
        { lock (receiverGate) retirementFailure ??= error; registry.RecordRetirementFailure(error); }
        private bool IsActualRetirement(Exception error)
        { lock (receiverGate) if (ReferenceEquals(retirementFailure, error)) return true; return registry.IsRecordedCaptureRetirement(error); }
        private void RecordActualFailure(Exception error)
        { if (IsActualRetirement(error)) RecordRetirement(error); else RecordBody(error); }

        internal Task BindActualHistoricalRosterAsync(object exactOperation, int actualEpisodeCount, CancellationToken token) =>
            RunAsync(exactOperation, () =>
            {
                if (!bindActualHistoricalRoster || actualHistoricalRosterBound || ProfileTransferCaptureArchiveCodec.InheritedSyntaxSchema(header.SchemaVersion) != 14 ||
                    actualEpisodeCount < 0 || checked(8 + actualEpisodeCount) > maximumDeclaredSources) throw Invalid();
                header = header with { DeclaredSourceCount = checked(8 + actualEpisodeCount) };
                actualHistoricalRosterBound = true;
                return Task.FromResult(true);
            }, token);

        internal Task AppendCapturedRecordAsync(object exactOperation, ProfileTransferCaptureRecord copiedSyntax,
            CancellationToken token) => RunAsync(exactOperation, async () =>
        {
            if (copiedSyntax is ProfileTransferCaptureTarget or ProfileTransferCapturePayloadDeclaration ||
                copiedSyntax is ProfileTransferCaptureAliasDefinition { ExactImportedSoundLeaf: not null }) throw Invalid();
            _ = ProfileTransferCaptureArchiveCodec.MeasureRecord(copiedSyntax, header.SchemaVersion);
            if (copiedSyntax is ProfileTransferCaptureAliasDefinition alias && (alias.TargetOrdinal < 0 || alias.TargetOrdinal >= targetCount)) throw Invalid();
            await AppendFactAsync(copiedSyntax, token).ConfigureAwait(false); return true;
        }, token);

        internal Task<uint> DeclareActualPayloadAsync(object exactOperation, StageProducer actualItem,
            ushort sourceId, ProfileTransferCaptureGroupKind kind, ProfileTransferCaptureSelector selector,
            long first, long count, ProfileTransferDocumentRole role, CancellationToken token) =>
            RunAsync(exactOperation, () => DeclarePayloadAsync(actualItem, sourceId, kind, selector, first, count, role, token), token);

        internal Task<uint> DeclareActualPackPayloadAsync(object exactOperation, AssetPackProducer actualPack,
            ushort sourceId, long first, long count, CancellationToken token, ProfileTransferDocumentRole role = ProfileTransferDocumentRole.Current) => RunAsync(exactOperation, async () =>
        {
            ArgumentNullException.ThrowIfNull(actualPack);
            var actualItem = actualPack.RequireCaptureObservationStage(registry);
            if (first != 0 || count != 1) throw Invalid();
            var root = (int)actualPack.header.Root;
            if ((uint)root >= (uint)packGroups.Length || packGroups[root] != 0) throw Invalid();
            var group = await DeclarePayloadAsync(actualItem, sourceId, ProfileTransferCaptureGroupKind.AssetPack,
                ProfileTransferCaptureSelector.WholeItem, first, count, role, token).ConfigureAwait(false);
            packGroups[root] = group; return group;
        }, token);

        internal Task<uint> DeclareActualSoundPayloadAsync(object exactOperation,
            NotificationSoundAssets.ProfileSoundCapture.SoundOutput actualSound, ushort sourceId,
            CancellationToken token) => RunAsync(exactOperation, async () =>
        {
            ArgumentNullException.ThrowIfNull(actualSound);
            var actualItem = actualSound.RequireCaptureObservationStage(registry);
            var index = actualSound.Index; if ((uint)index >= (uint)soundGroups.Length || soundGroups[index] != 0) throw Invalid();
            var group = await DeclarePayloadAsync(actualItem, sourceId, ProfileTransferCaptureGroupKind.SoundItem,
                ProfileTransferCaptureSelector.WholeItem, 0, 1, ProfileTransferDocumentRole.Current, token).ConfigureAwait(false);
            RequireGroup(group).Sound = actualSound; soundGroups[index] = group; return group;
        }, token);

        private async Task<uint> DeclarePayloadAsync(StageProducer actualItem, ushort sourceId,
            ProfileTransferCaptureGroupKind kind, ProfileTransferCaptureSelector selector, long first,
            long count, ProfileTransferDocumentRole role, CancellationToken token)
        {
            RequireCurrentCommand(); ArgumentNullException.ThrowIfNull(actualItem);
            var entry = actualItem.entry; registry.RequireStage(entry);
            if (!ReferenceEquals(entry.Owner, registry) || ReferenceEquals(actualItem, output) ||
                sourceId >= header.DeclaredSourceCount || sourceId >= 8 && bindActualHistoricalRoster && !actualHistoricalRosterBound ||
                groups is not { } held || groupCount >= held.Length ||
                entry.Declaration.Kind == ProfileTransferPayloadKind.SourceSnapshotObservations) throw Invalid();
            for (var index = 0; index < groupCount; index++)
                if (held[index] is { } prior && ReferenceEquals(prior.Entry, entry) && prior.Selector == selector &&
                    prior.First == first && prior.Count == count && prior.Role == role) throw Invalid();
            var ordinal = checked(groupCount + 1);
            var declaration = new ProfileTransferCapturePayloadDeclaration(sourceId, kind, ordinal,
                entry.Declaration.ItemId, entry.Declaration.Kind, entry.Declaration.PayloadSchemaVersion,
                selector, first, count, role);
            _ = ProfileTransferCaptureArchiveCodec.MeasureRecord(declaration, header.SchemaVersion);
            // The full finite group object/ref capacity was admitted before the
            // receiver constructor; this is copied descriptor data, not a read.
            var binding = new PayloadBinding(entry, ordinal, sourceId, kind, selector, first, count, role);
            await AppendFactAsync(declaration, token).ConfigureAwait(false);
            held[groupCount] = binding; groupCount = ordinal; return ordinal;
        }
        private PayloadBinding RequireGroup(uint ordinal)
        {
            if (ordinal == 0 || ordinal > groupCount || groups is not { } held || held[ordinal - 1] is not { } binding || binding.Ordinal != ordinal) throw Invalid();
            registry.RequireStage(binding.Entry); return binding;
        }

        internal Task<long> AppendActualClosedPackTargetAsync(object exactOperation,
            AssetPackProducer.RecordProducer actualRecord, CancellationToken token) =>
            AppendActualClosedPackTargetAsync(exactOperation,actualRecord,null,token);
        internal Task<long> AppendActualClosedPackTargetAsync(object exactOperation,
            AssetPackProducer.RecordProducer actualRecord,Action<ProfileTransferCapturePackTarget>? retainActualTarget,CancellationToken token) => RunAsync(exactOperation, async () =>
        {
            ArgumentNullException.ThrowIfNull(actualRecord);
            var subject = actualRecord.RequireCurrentClosedCaptureObservation(registry);
            var reference = actualRecord.Reference; var root = (int)reference.Root;
            if ((uint)root >= (uint)packGroups.Length) throw Invalid();
            var binding = RequireGroup(packGroups[root]);
            if (!ReferenceEquals(binding.Entry.Producer, subject.Stage) || binding.Kind != ProfileTransferCaptureGroupKind.AssetPack ||
                subject.Header.RecordOrdinal != binding.TargetCount || subject.Terminal.RecordOrdinal != subject.Header.RecordOrdinal ||
                (!ReferenceEquals(binding,mailCoverageBinding) && binding.TargetCount != 0 && checked(binding.FirstTarget + binding.TargetCount) != targetCount)) throw Invalid();
            if(ReferenceEquals(binding,mailCoverageBinding))
            {
                if(!ProfileTransferCaptureArchiveCodec.HasMailOutcomeBodyCoverageSyntax(header.SchemaVersion) || retainActualTarget is null)throw Invalid();
                if(subject.Header.Type==ProfileTransferAssetType.MailOutcomeHistory)
                {if(mailAttemptPrefixCount>=0 || binding.TargetCount!=0&&checked(binding.FirstTarget+binding.TargetCount)!=targetCount)throw Invalid();}
                else if(subject.Header.Type==ProfileTransferAssetType.MailOutcomeBodyCoverage)
                {
                    var bodyBinding=RequireGroup(packGroups[1]);var bodyPack=bodyBinding.Entry.Pack??throw Invalid();
                    var bodyCount=bodyPack.RequireClosedCaptureObservationPack(registry);
                    if(mailAttemptPrefixCount<0||mailFinalCoverageTarget>=0||binding.TargetCount!=mailAttemptPrefixCount||
                        bodyBinding.TargetCount!=bodyCount||targetCount!=checked(binding.FirstTarget+mailAttemptPrefixCount+bodyCount))throw Invalid();
                }
                else throw Invalid();
            }
            var target = new ProfileTransferCapturePackTarget(targetCount, binding.Ordinal, binding.Entry.Declaration.ItemId,
                reference.ArchiveOperationNamespace, reference.Root, subject.Header.RecordOrdinal, subject.Header.Type,
                subject.Header.PortableContentSchemaVersion, subject.Terminal.ActualPlaintextLength,
                subject.Terminal.PlaintextSha256, subject.Header.ReferenceDisposition);
            var ordinal = await AppendTargetAsync(target, token).ConfigureAwait(false);
            if (binding.TargetCount == 0 && (!ReferenceEquals(binding,mailCoverageBinding) || subject.Header.Type == ProfileTransferAssetType.MailOutcomeHistory)) binding.FirstTarget = ordinal;
            if(ordinal!=target.TargetOrdinal)throw Invalid();
            binding.TargetCount = checked(binding.TargetCount + 1);
            if(ReferenceEquals(binding,mailCoverageBinding)&&subject.Header.Type==ProfileTransferAssetType.MailOutcomeBodyCoverage)mailFinalCoverageTarget=ordinal;
            retainActualTarget?.Invoke(target);return ordinal;
        }, token);

        internal Task<bool> SelectMailBodyCoverageAsync(object exactOperation,AssetPackProducer actualHistory,AssetPackProducer actualBody,CancellationToken token)=>
            RunAsync(exactOperation,()=>
            {
                if(!ProfileTransferCaptureArchiveCodec.HasMailOutcomeBodyCoverageSyntax(header.SchemaVersion))throw Invalid();var history=RequireGroup(packGroups[6]);var body=RequireGroup(packGroups[1]);
                if(ReferenceEquals(history,mailCoverageBinding)||history.TargetCount!=0||body.TargetCount!=0||
                    !ReferenceEquals(history.Entry.Pack,actualHistory)||!ReferenceEquals(body.Entry.Pack,actualBody))throw Invalid();
                mailCoverageBinding=history;return Task.FromResult(true);
            },token);
        internal Task<bool> CompleteMailReceiptTargetsAsync(object exactOperation,AssetPackProducer actualHistory,CancellationToken token)=>
            RunAsync(exactOperation,()=>
            {
                var history=RequireGroup(packGroups[6]);if(!ProfileTransferCaptureArchiveCodec.HasMailOutcomeBodyCoverageSyntax(header.SchemaVersion)||!ReferenceEquals(history,mailCoverageBinding)||mailAttemptPrefixCount>=0||
                    !ReferenceEquals(history.Entry.Pack,actualHistory))throw Invalid();
                if(history.TargetCount==0)history.FirstTarget=targetCount; // Genuine empty prefix boundary before body append, not a predicted coverage target.
                if(checked(history.FirstTarget+history.TargetCount)!=targetCount)throw Invalid();
                mailAttemptPrefixCount=history.TargetCount;return Task.FromResult(true);
            },token);
        internal Task<long> AppendActualClosedSoundTargetAsync(object exactOperation,
            NotificationSoundAssets.ProfileSoundCapture.SoundOutput actualSound,
            ProfileTransferAssetReferenceDisposition disposition, CancellationToken token) => RunAsync(exactOperation, async () =>
        {
            ArgumentNullException.ThrowIfNull(actualSound); var known = actualSound.RequireClosedKnown(registry);
            PayloadBinding? binding = null;
            for (uint ordinal = 1; ordinal <= groupCount; ordinal++)
            {
                var candidate = RequireGroup(ordinal);
                if (ReferenceEquals(candidate.Sound, actualSound)) { binding = candidate; break; }
            }
            if (binding is null || binding.TargetCount != 0 || binding.Entry.Index != known.ItemOrdinal ||
                binding.Entry.Declaration.ItemId != known.ItemId || binding.Kind != ProfileTransferCaptureGroupKind.SoundItem) throw Invalid();
            // Disposition is inert captured policy data. WAV/length/hash/Stage
            // provenance comes only from the genuine successfully closed owner.
            var target = new ProfileTransferCaptureSoundTarget(targetCount, binding.Ordinal, known.ItemId,
                known.Kind, known.PayloadSchemaVersion, known.PlaintextLength, known.PlaintextSha256, disposition);
            var result = await AppendTargetAsync(target, token).ConfigureAwait(false);
            binding.FirstTarget = result; binding.TargetCount = 1; return result;
        }, token);

        // A copied alias DTO cannot issue this witness. The same live actual
        // Ledger command/receipt/closed output and the registered persisted
        // SoundTarget must all agree before this receiver builds its own syntax.
        internal Task<long> AppendActualDocumentSoundLeafAliasAsync(object exactOperation,
            ProfileExportAssetLedger.LedgerReader.DocumentSoundLeafBorrow actualBorrow,
            ushort documentNamespaceOrdinal, CancellationToken token) => RunAsync(exactOperation, async () =>
        {
            ArgumentNullException.ThrowIfNull(actualBorrow);
            if (!ProfileTransferCaptureArchiveCodec.HasImportedSoundLeafSyntax(header.SchemaVersion)) throw Invalid();
            actualBorrow.RequireActualSource(registry);
            var actualSound = actualBorrow.RequireActualOutput(registry);
            var known = actualSound.RequireClosedKnown(registry);
            var index = actualSound.Index;
            if ((uint)index >= (uint)soundGroups.Length || soundGroups[index] == 0) throw Invalid();
            var binding = RequireGroup(soundGroups[index]);
            if (!ReferenceEquals(binding.Sound, actualSound) || binding.Kind != ProfileTransferCaptureGroupKind.SoundItem ||
                binding.TargetCount != 1 || binding.FirstTarget < 0 || binding.Entry.Index != known.ItemOrdinal ||
                binding.Entry.Declaration.ItemId != known.ItemId) throw Invalid();
            var stored = await ReadRecordAsync(TargetTape, binding.FirstTarget, targetCount, token).ConfigureAwait(false);
            try
            {
                if (stored is not ProfileTransferCaptureSoundTarget target || target.TargetOrdinal != binding.FirstTarget ||
                    target.PayloadGroup != binding.Ordinal || target.ManifestItemId != known.ItemId ||
                    target.ManifestKind != known.Kind || target.Schema != known.PayloadSchemaVersion ||
                    target.CanonicalWaveLength != known.PlaintextLength || target.CanonicalWaveSha256 != known.PlaintextSha256) throw Invalid();
                var syntax = new ProfileTransferCaptureAliasDefinition(ProfileTransferCaptureAliasSpace.DocumentAsset,
                    (byte)ProfileTransferCaptureDocumentAssetKind.ImportedNotificationSound, documentNamespaceOrdinal,
                    actualBorrow.CopyActualAliasOrdinal(registry), target.TargetOrdinal)
                { ExactImportedSoundLeaf = actualBorrow.CopyExactImportedSoundLeaf(registry) };
                _ = ProfileTransferCaptureArchiveCodec.MeasureRecord(syntax, header.SchemaVersion);
                await AppendFactAsync(syntax, token).ConfigureAwait(false);
                return target.TargetOrdinal;
            }
            finally { stored = null; ClearRecordControl(); }
        }, token);

        internal Task<long> AppendOmissionTargetAsync(object exactOperation, ProfileTransferCaptureTargetTag tag,
            ProfileTransferCaptureDisposition reason, ProfileTransferDocumentExcludedPresence presence,
            CancellationToken token) => RunAsync(exactOperation, () =>
                AppendTargetAsync(new ProfileTransferCaptureOmissionTarget(targetCount, tag, reason, presence), token), token);

        internal Task<long> ReadActualPackTargetOrdinalAsync(object exactOperation,
            ProfileTransferAssetRecordReference copiedReference, CancellationToken token) => RunAsync(exactOperation, async () =>
        {
            ArgumentNullException.ThrowIfNull(copiedReference); var root = (int)copiedReference.Root;
            if ((uint)root >= (uint)packGroups.Length) throw Invalid();
            var binding = RequireGroup(packGroups[root]); var pack = binding.Entry.Pack ?? throw Invalid();
            var actualCount = pack.RequireClosedCaptureObservationPack(registry);
            if (binding.TargetCount != actualCount || copiedReference.RecordOrdinal < 0 ||
                copiedReference.RecordOrdinal >= binding.TargetCount || binding.FirstTarget < 0) throw Invalid();
            var ordinal = checked(binding.FirstTarget + copiedReference.RecordOrdinal);
            var stored = await ReadRecordAsync(TargetTape, ordinal, targetCount, token).ConfigureAwait(false);
            try
            {
                if (stored is not ProfileTransferCapturePackTarget target || target.TargetOrdinal != ordinal ||
                    target.PayloadGroup != binding.Ordinal || target.ManifestItemId != copiedReference.PackItemId ||
                    target.ManifestItemId != binding.Entry.Declaration.ItemId || target.OperationNamespace != copiedReference.ArchiveOperationNamespace ||
                    target.OperationNamespace != pack.header.ArchiveOperationNamespace || target.Root != copiedReference.Root ||
                    target.Root != pack.header.Root || target.RecordOrdinal != copiedReference.RecordOrdinal || target.Type != copiedReference.Type) throw Invalid();
                return ordinal;
            }
            finally { stored = null; ClearRecordControl(); }
        }, token);

        internal Task<long> ReadActualCoveragePackTargetOrdinalAsync(object exactOperation,ProfileTransferAssetRecordReference copiedReference,CancellationToken token)=>
            RunAsync(exactOperation,async()=>
            {
                if(!ProfileTransferCaptureArchiveCodec.HasMailOutcomeBodyCoverageSyntax(header.SchemaVersion)||copiedReference.Root!=ProfileTransferAssetRootKind.MailOutcomeHistory)throw Invalid();
                var binding=RequireGroup(packGroups[6]);var pack=binding.Entry.Pack??throw Invalid();var actualCount=pack.RequireClosedCaptureObservationPack(registry);
                if(!ReferenceEquals(binding,mailCoverageBinding)||mailAttemptPrefixCount<0||mailFinalCoverageTarget<0||binding.TargetCount!=actualCount||
                    actualCount!=checked(mailAttemptPrefixCount+1)||copiedReference.RecordOrdinal<0||copiedReference.RecordOrdinal>=actualCount)throw Invalid();
                var ordinal=copiedReference.RecordOrdinal==mailAttemptPrefixCount?mailFinalCoverageTarget:checked(binding.FirstTarget+copiedReference.RecordOrdinal);
                var stored=await ReadRecordAsync(TargetTape,ordinal,targetCount,token).ConfigureAwait(false);
                try
                {if(stored is not ProfileTransferCapturePackTarget target||target.TargetOrdinal!=ordinal||target.PayloadGroup!=binding.Ordinal||
                    target.ManifestItemId!=copiedReference.PackItemId||target.ManifestItemId!=binding.Entry.Declaration.ItemId||target.OperationNamespace!=copiedReference.ArchiveOperationNamespace||
                    target.OperationNamespace!=pack.header.ArchiveOperationNamespace||target.Root!=copiedReference.Root||target.RecordOrdinal!=copiedReference.RecordOrdinal||target.Type!=copiedReference.Type)throw Invalid();return ordinal;}
                finally{stored=null;ClearRecordControl();}
            },token);
        internal Task<long> ReadActualSoundTargetOrdinalAsync(object exactOperation,
            ProfileExportAssetLedger.SoundItemReference copiedReference, CancellationToken token) => RunAsync(exactOperation, async () =>
        {
            ArgumentNullException.ThrowIfNull(copiedReference); PayloadBinding? binding = null;
            // Eight source-issued identities, not a scan over payloads or native
            // files. The supplied copied reference grants no target membership.
            foreach (var group in soundGroups)
            {
                if (group == 0) continue;
                var candidate = RequireGroup(group); var actualSound = candidate.Sound ?? throw Invalid();
                var known = actualSound.RequireClosedKnown(registry);
                if (known.ItemOrdinal != copiedReference.ItemOrdinal) continue;
                if (binding is not null || known != copiedReference) throw Invalid(); binding = candidate;
            }
            if (binding is null || binding.TargetCount != 1 || binding.FirstTarget < 0 ||
                binding.Kind != ProfileTransferCaptureGroupKind.SoundItem) throw Invalid();
            var ordinal = binding.FirstTarget; var stored = await ReadRecordAsync(TargetTape, ordinal, targetCount, token).ConfigureAwait(false);
            try
            {
                if (stored is not ProfileTransferCaptureSoundTarget target || target.TargetOrdinal != ordinal ||
                    target.PayloadGroup != binding.Ordinal || target.ManifestItemId != binding.Entry.Declaration.ItemId ||
                    target.ManifestItemId != copiedReference.ItemId || target.ManifestKind != copiedReference.Kind ||
                    target.Schema != copiedReference.PayloadSchemaVersion || target.CanonicalWaveLength != copiedReference.PlaintextLength ||
                    target.CanonicalWaveSha256 != copiedReference.PlaintextSha256) throw Invalid();
                return ordinal;
            }
            finally { stored = null; ClearRecordControl(); }
        }, token);

        private async Task AppendFactAsync(ProfileTransferCaptureRecord syntax, CancellationToken token)
        {
            RequireCurrentCommand(); token.ThrowIfCancellationRequested();
            if (factCount >= budget.MaximumFactRecords) throw Invalid();
            if (syntax is ProfileTransferCaptureAliasDefinition && aliasCount >= budget.MaximumAliasRecords) throw Invalid();
            var frame = recordControl ?? throw Invalid(); CryptographicOperations.ZeroMemory(frame);
            var encoded = ProfileTransferCaptureArchiveCodec.EncodeRecord(syntax, frame, header.SchemaVersion);
            if (encoded < 9 || encoded > RecordBytes) throw Invalid();
            ReserveEncodedRecordBytes(encoded);
            var actualSlot = factCount;
            await WriteAtAsync(FactTape, checked(actualSlot * RecordBytes), frame, token).ConfigureAwait(false);
            factCount = checked(factCount + 1);
            if (syntax is ProfileTransferCaptureAliasDefinition alias)
            {
                var index = aliasWrite ?? throw Invalid();
                EncodeAliasIndex(new(alias.AliasSpace, alias.RelationKind, alias.NamespaceOrdinal,
                    alias.CanonicalPositiveOrdinal, actualSlot, alias.TargetOrdinal), index);
                await WriteAtAsync(AliasFirst, checked(aliasCount * AliasIndexBytes), index, token).ConfigureAwait(false);
                aliasCount = checked(aliasCount + 1); CryptographicOperations.ZeroMemory(index);
            }
            ClearRecordControl();
        }
        private async Task<long> AppendTargetAsync(ProfileTransferCaptureTarget actualTarget, CancellationToken token)
        {
            RequireCurrentCommand(); token.ThrowIfCancellationRequested();
            if (targetCount >= budget.MaximumTargets || actualTarget.TargetOrdinal != targetCount) throw Invalid();
            if(ProfileTransferCaptureArchiveCodec.HasMailOutcomeBodyCoverageSyntax(header.SchemaVersion)&&packGroups[6]!=0)
            {
                var history=RequireGroup(packGroups[6]);
                if(ReferenceEquals(history,mailCoverageBinding)&&mailAttemptPrefixCount>=0&&mailFinalCoverageTarget<0)
                {
                    if(actualTarget is not ProfileTransferCapturePackTarget packTarget)throw Invalid();
                    var body=RequireGroup(packGroups[1]);
                    if(packTarget.Root==ProfileTransferAssetRootKind.ManagedMailboxBlob)
                    {if(packTarget.PayloadGroup!=body.Ordinal||targetCount!=checked(history.FirstTarget+mailAttemptPrefixCount+body.TargetCount))throw Invalid();}
                    else if(packTarget.Root!=ProfileTransferAssetRootKind.MailOutcomeHistory||packTarget.Type!=ProfileTransferAssetType.MailOutcomeBodyCoverage||packTarget.PayloadGroup!=history.Ordinal)throw Invalid();
                }
            }
            var bytes = recordControl ?? throw Invalid(); CryptographicOperations.ZeroMemory(bytes);
            var encoded = ProfileTransferCaptureArchiveCodec.EncodeRecord(actualTarget, bytes, header.SchemaVersion);
            if (encoded < 9 || encoded > RecordBytes) throw Invalid();
            ReserveEncodedRecordBytes(encoded);
            var ordinal = targetCount;
            await WriteAtAsync(TargetTape, checked(ordinal * RecordBytes), bytes, token).ConfigureAwait(false);
            targetCount = checked(targetCount + 1); ClearRecordControl(); return ordinal;
        }
        private void ReserveEncodedRecordBytes(int encodedBytes)
        {
            var next = checked(retainedEncodedBytes + encodedBytes);
            if (checked(next + ProfileTransferCaptureArchiveCodec.HeaderBytes + ProfileTransferCaptureArchiveCodec.MeasureTerminal(header.SchemaVersion)) >
                output.entry.Declaration.ExpectedPlaintextLength) throw Invalid();
            retainedEncodedBytes = next; // Conservative actual retained syntax includes duplicate aliases.
        }
        private SlotReservation RequireTapeSlot(int index) => slots is { } held &&
            (uint)index < (uint)held.Length && held[index] is { } slot ? slot : throw Invalid();
        private FileStream RequireFile(int index)
        {
            RequireCurrentCommand();
            var held = files ?? throw Invalid();
            if ((uint)index >= (uint)held.Length) throw Invalid();
            if (held[index] is { } existing) return existing;
            if (attempted[index]) throw Invalid();
            var slot = RequireTapeSlot(index);
            schedule.RequireCaptureObservationFactory(slot, this);
            attempted[index] = true; // Exact factory debt retained before SDK entry.
            var actual = ProfileTransferEnvelopeWire.CreatePrivateStage();
            held[index] = actual; returned[index] = true; return actual;
        }
        private async Task WriteAtAsync(int tape, long offset, ReadOnlyMemory<byte> actualOwnedBytes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); RequireCurrentCommand();
            var end = checked(offset + actualOwnedBytes.Length);
            schedule.ReserveSlotGrowth(RequireTapeSlot(tape), end); // Before factory, seek or growth.
            var actual = RequireFile(tape); actual.Position = offset;
            nativeOperation = actual.WriteAsync(actualOwnedBytes, CancellationToken.None).AsTask();
            await nativeOperation.ConfigureAwait(false);
        }
        private async Task ExactReadAsync(int tape, long offset, Memory<byte> actualOwnedDestination, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); RequireCurrentCommand();
            var actual = RequireFile(tape); actual.Position = offset; var copied = 0;
            while (copied < actualOwnedDestination.Length)
            {
                token.ThrowIfCancellationRequested();
                var issued = actual.ReadAsync(actualOwnedDestination[copied..], CancellationToken.None).AsTask();
                nativeOperation = issued; var count = await issued.ConfigureAwait(false);
                if (count <= 0 || count > actualOwnedDestination.Length - copied) throw new EndOfStreamException("The retained capture observation prefix is truncated.");
                copied += count;
            }
        }
        private async Task FlushTapeAsync(int tape, long expectedLength, bool requireEof, CancellationToken token)
        {
            RequireCurrentCommand(); token.ThrowIfCancellationRequested();
            if (files is not { } held || held[tape] is not { } actual)
            {
                if (expectedLength != 0 || attempted[tape]) throw Invalid();
                return;
            }
            nativeOperation = actual.FlushAsync(CancellationToken.None); await nativeOperation.ConfigureAwait(false);
            if (actual.Length != expectedLength) throw Invalid();
            if (!requireEof) return;
            actual.Position = expectedLength;
            var destination = eofControl ?? throw Invalid();
            var read = actual.ReadAsync(destination, CancellationToken.None).AsTask(); nativeOperation = read;
            if (await read.ConfigureAwait(false) != 0) throw Invalid(); CryptographicOperations.ZeroMemory(destination);
        }
        private async Task<ProfileTransferCaptureRecord?> ReadRecordAsync(int tape, long ordinal, long actualCount, CancellationToken token)
        {
            if (ordinal < 0 || ordinal >= actualCount) throw Invalid();
            var bytes = recordControl ?? throw Invalid();
            if (!finishing) await FlushTapeAsync(tape, checked(actualCount * RecordBytes), false, token).ConfigureAwait(false);
            await ExactReadAsync(tape, checked(ordinal * RecordBytes), bytes, token).ConfigureAwait(false);
            var bodyBytes = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(1, 8));
            if (bodyBytes < 0 || bodyBytes > RecordBytes - 9) throw Invalid();
            var length = checked(9 + (int)bodyBytes);
            for (var index = length; index < bytes.Length; index++) if (bytes[index] != 0) throw Invalid();
            // Closed codec DTO/hash/string destinations are independently held
            // in the admitted serial owner peak; no raw source text is decoded.
            return ProfileTransferCaptureArchiveCodec.DecodeRecord(bytes.AsSpan(0, length), header.SchemaVersion);
        }
        private void ClearRecordControl()
        { if (recordControl is { } bytes) CryptographicOperations.ZeroMemory(bytes); }

        private readonly record struct AliasIndex(ProfileTransferCaptureAliasSpace Space, byte Kind,
            ushort Namespace, long PositiveOrdinal, long FactSlot, long TargetOrdinal);
        private static void EncodeAliasIndex(AliasIndex value, Span<byte> destination)
        {
            destination.Clear(); destination[0] = (byte)value.Space; destination[1] = value.Kind;
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(2, 2), value.Namespace);
            BinaryPrimitives.WriteInt64BigEndian(destination.Slice(4, 8), value.PositiveOrdinal);
            BinaryPrimitives.WriteInt64BigEndian(destination.Slice(12, 8), value.FactSlot);
            BinaryPrimitives.WriteInt64BigEndian(destination.Slice(20, 8), value.TargetOrdinal);
        }
        private AliasIndex DecodeAliasIndex(ReadOnlySpan<byte> value)
        {
            if (value.Length != AliasIndexBytes || value[28] != 0 || value[29] != 0 || value[30] != 0 || value[31] != 0) throw Invalid();
            var result = new AliasIndex((ProfileTransferCaptureAliasSpace)value[0], value[1],
                BinaryPrimitives.ReadUInt16BigEndian(value.Slice(2, 2)), BinaryPrimitives.ReadInt64BigEndian(value.Slice(4, 8)),
                BinaryPrimitives.ReadInt64BigEndian(value.Slice(12, 8)), BinaryPrimitives.ReadInt64BigEndian(value.Slice(20, 8)));
            if (!Enum.IsDefined(result.Space) || result.Space == ProfileTransferCaptureAliasSpace.None ||
                result.Namespace == 0 || result.PositiveOrdinal <= 0 || result.FactSlot < 0 || result.FactSlot >= factCount ||
                result.TargetOrdinal < 0 || result.TargetOrdinal >= targetCount) throw Invalid();
            return result;
        }
        private static int CompareAlias(AliasIndex left, AliasIndex right)
        {
            var order = left.Space.CompareTo(right.Space); if (order != 0) return order;
            order = left.Kind.CompareTo(right.Kind); if (order != 0) return order;
            order = left.Namespace.CompareTo(right.Namespace); if (order != 0) return order;
            return left.PositiveOrdinal.CompareTo(right.PositiveOrdinal);
        }
        private async Task<AliasIndex> ReadAliasIndexAsync(int tape, long ordinal, byte[] owned, CancellationToken token)
        {
            if (ordinal < 0 || ordinal >= aliasCount) throw Invalid();
            await ExactReadAsync(tape, checked(ordinal * AliasIndexBytes), owned, token).ConfigureAwait(false);
            return DecodeAliasIndex(owned);
        }
        private async Task SortAliasesAsync(CancellationToken token)
        {
            await FlushTapeAsync(AliasFirst, checked(aliasCount * AliasIndexBytes), true, token).ConfigureAwait(false);
            if (aliasCount <= 1) { sortedAliasTape = AliasFirst; return; }
            var from = AliasFirst; var into = AliasSecond;
            for (long width = 1; width < aliasCount; width = width > aliasCount / 2 ? aliasCount : checked(width * 2))
            {
                var destination = RequireFile(into); destination.SetLength(0); // Disk high-water remains held.
                long outputOrdinal = 0;
                for (long start = 0; start < aliasCount; start = checked(start + Math.Min(checked(width * 2), aliasCount - start)))
                {
                    var middle = checked(start + Math.Min(width, aliasCount - start));
                    var end = checked(middle + Math.Min(width, aliasCount - middle));
                    var leftOrdinal = start; var rightOrdinal = middle;
                    AliasIndex? left = null, right = null;
                    while (leftOrdinal < middle || rightOrdinal < end)
                    {
                        token.ThrowIfCancellationRequested();
                        if (left is null && leftOrdinal < middle) left = await ReadAliasIndexAsync(from, leftOrdinal, aliasLeft ?? throw Invalid(), token).ConfigureAwait(false);
                        if (right is null && rightOrdinal < end) right = await ReadAliasIndexAsync(from, rightOrdinal, aliasRight ?? throw Invalid(), token).ConfigureAwait(false);
                        AliasIndex next;
                        if (right is null || left is { } leftValue && CompareAlias(leftValue, right.Value) <= 0)
                        { next = left ?? throw Invalid(); left = null; leftOrdinal++; }
                        else { next = right.Value; right = null; rightOrdinal++; }
                        var bytes = aliasWrite ?? throw Invalid(); EncodeAliasIndex(next, bytes);
                        await WriteAtAsync(into, checked(outputOrdinal * AliasIndexBytes), bytes, token).ConfigureAwait(false);
                        outputOrdinal = checked(outputOrdinal + 1);
                    }
                }
                if (outputOrdinal != aliasCount) throw Invalid();
                await FlushTapeAsync(into, checked(aliasCount * AliasIndexBytes), true, token).ConfigureAwait(false);
                (from, into) = (into, from);
            }
            sortedAliasTape = from;
            if (aliasLeft is { } first) CryptographicOperations.ZeroMemory(first);
            if (aliasRight is { } second) CryptographicOperations.ZeroMemory(second);
            if (aliasWrite is { } copied) CryptographicOperations.ZeroMemory(copied);
        }
        private static int Phase(ProfileTransferCaptureRecord record) => record switch
        {
            ProfileTransferCaptureSourceDeclaration => 0,
            ProfileTransferCapturePayloadDeclaration or ProfileTransferCaptureTableObservation or
                ProfileTransferCaptureDocumentFact or ProfileTransferCaptureRootObservation => 1,
            ProfileTransferCaptureSqlNamespace or ProfileTransferCaptureDocumentAssetNamespace => 2,
            ProfileTransferCaptureTarget or ProfileTransferCaptureAliasDefinition => 3,
            ProfileTransferCaptureAssetOccurrence or ProfileTransferCaptureParentEdge or ProfileTransferCaptureParentObservation or
                ProfileTransferCaptureHistoricalOccurrence or ProfileTransferCaptureRulesEpisodeCorrespondence or ProfileTransferCaptureProjectionObservation or
                ProfileTransferCapturePeerMembershipWitness => 4,
            ProfileTransferCaptureSourceOutcome => 5,
            _ => throw Invalid()
        };
        private async Task ReplayAsync(Func<ProfileTransferCaptureRecord, CancellationToken, Task> actualConsumer, CancellationToken token)
        {
            // Six bounded complete passes, not a scan per image/alias. Replay
            // preserves actual insertion order inside each closed phase, except
            // the explicitly sorted aliases whose scalar index binds real slots.
            for (var phase = 0; phase <= 5; phase++)
            {
                if (phase == 3)
                {
                    for (long ordinal = 0; ordinal < targetCount; ordinal++)
                    {
                        var value = await ReadRecordAsync(TargetTape, ordinal, targetCount, token).ConfigureAwait(false);
                        try
                        {
                            if (value is not ProfileTransferCaptureTarget target || target.TargetOrdinal != ordinal) throw Invalid();
                            await actualConsumer(value, token).ConfigureAwait(false);
                        }
                        finally { value = null; ClearRecordControl(); }
                    }
                    await ReplayAliasesAsync(actualConsumer, token).ConfigureAwait(false); continue;
                }
                for (long ordinal = 0; ordinal < factCount; ordinal++)
                {
                    var value = await ReadRecordAsync(FactTape, ordinal, factCount, token).ConfigureAwait(false);
                    try
                    {
                        if (value is null) throw Invalid();
                        if (Phase(value) == phase) await actualConsumer(value, token).ConfigureAwait(false);
                    }
                    finally { value = null; ClearRecordControl(); }
                }
            }
        }
        private async Task ReplayAliasesAsync(Func<ProfileTransferCaptureRecord, CancellationToken, Task> actualConsumer, CancellationToken token)
        {
            AliasIndex? previous = null; string? previousLeaf = null;
            for (long ordinal = 0; ordinal < aliasCount; ordinal++)
            {
                var index = await ReadAliasIndexAsync(sortedAliasTape, ordinal, aliasLeft ?? throw Invalid(), token).ConfigureAwait(false);
                var value = await ReadRecordAsync(FactTape, index.FactSlot, factCount, token).ConfigureAwait(false);
                try
                {
                    if (value is not ProfileTransferCaptureAliasDefinition alias || alias.AliasSpace != index.Space ||
                        alias.RelationKind != index.Kind || alias.NamespaceOrdinal != index.Namespace ||
                        alias.CanonicalPositiveOrdinal != index.PositiveOrdinal || alias.TargetOrdinal != index.TargetOrdinal) throw Invalid();
                    if (previous is { } old)
                    {
                        var compare = CompareAlias(old, index); if (compare > 0) throw Invalid();
                        if (compare == 0)
                        {
                            if (old.TargetOrdinal != index.TargetOrdinal ||
                                !string.Equals(previousLeaf, alias.ExactImportedSoundLeaf, StringComparison.Ordinal)) throw Invalid();
                            continue; // Same copied mapping emits once, never another target.
                        }
                    }
                    await actualConsumer(value, token).ConfigureAwait(false);
                    previous = index; previousLeaf = alias.ExactImportedSoundLeaf;
                }
                finally { value = null; ClearRecordControl(); }
            }
        }

        private void RequireRegisteredTargetCoverage()
        {
            RequireCurrentCommand();
            // Equality with genuine registered outputs detects a missing last
            // record even when no receipt later looks it up. This covers only
            // these actual captured groups, never the complete source roster.
            for (uint ordinal = 1; ordinal <= groupCount; ordinal++)
            {
                var binding = RequireGroup(ordinal);
                if (binding.Kind == ProfileTransferCaptureGroupKind.AssetPack)
                {
                    var actualPack = binding.Entry.Pack ?? throw Invalid();
                    var root = (int)actualPack.header.Root;
                    var actualCount = actualPack.RequireClosedCaptureObservationPack(registry);
                    if ((uint)root >= (uint)packGroups.Length || packGroups[root] != binding.Ordinal ||
                        actualCount != binding.TargetCount ||
                        (!ReferenceEquals(binding,mailCoverageBinding)&&actualCount != 0 && (binding.FirstTarget < 0 || checked(binding.FirstTarget + actualCount) > targetCount))) throw Invalid();
                    if(ReferenceEquals(binding,mailCoverageBinding))
                    {
                        var body=RequireGroup(packGroups[1]);var actualBody=(body.Entry.Pack??throw Invalid()).RequireClosedCaptureObservationPack(registry);
                        if(!ProfileTransferCaptureArchiveCodec.HasMailOutcomeBodyCoverageSyntax(header.SchemaVersion)||root!=6||mailAttemptPrefixCount<0||mailFinalCoverageTarget<0||
                            actualCount!=checked(mailAttemptPrefixCount+1)||actualBody!=body.TargetCount||
                            mailFinalCoverageTarget!=checked(binding.FirstTarget+mailAttemptPrefixCount+actualBody)||mailFinalCoverageTarget>=targetCount||
                            actualBody!=0&&body.FirstTarget!=checked(binding.FirstTarget+mailAttemptPrefixCount))throw Invalid();
                    }
                }
                else if (binding.Kind == ProfileTransferCaptureGroupKind.RulesHistory && ProfileTransferCaptureArchiveCodec.HasRulesEpisodeSyntax(header.SchemaVersion))
                {
                    var actual = binding.Rules ?? throw Invalid();
                    actual.RequireCompleteRetiredBinding(this, binding.Entry, binding.Ordinal,
                        binding.TargetCount, binding.FirstTarget, targetCount);
                }
                else if (binding.Kind == ProfileTransferCaptureGroupKind.SoundItem)
                {
                    var actualSound = binding.Sound ?? throw Invalid();
                    var actualStage = actualSound.RequireCaptureObservationStage(registry);
                    if (!ReferenceEquals(actualStage.entry, binding.Entry) || binding.TargetCount != 1 ||
                        binding.FirstTarget < 0 || binding.FirstTarget >= targetCount) throw Invalid();
                }
            }
        }

        internal Task<ProfileExportPrivateStage.StageFact> FinishAsync(object exactOperation, CancellationToken token) =>
            RunAsync(exactOperation, () => FinishActualAsync(token), token);
        private async Task<ProfileExportPrivateStage.StageFact> FinishActualAsync(CancellationToken token)
        {
            RequireCurrentCommand();
            if (!actualHistoricalRosterBound) throw Invalid();
            finishing = true; Exception? first = null;
            ProfileExportPrivateStage.StageFact? result = null;
            try
            {
                RequireRegisteredTargetCoverage();
                // No new producer can enter while this real command owns the
                // receiver. Each prefix is physically flushed and checked at EOF.
                await FlushTapeAsync(FactTape, checked(factCount * RecordBytes), true, token).ConfigureAwait(false);
                await FlushTapeAsync(TargetTape, checked(targetCount * RecordBytes), true, token).ConfigureAwait(false);
                await SortAliasesAsync(token).ConfigureAwait(false);
                measurer = ProfileTransferCaptureArchiveCodec.CreateMeasurer(header);
                await ReplayAsync((record, _) => { measurer.AddRecord(record); return Task.CompletedTask; }, token).ConfigureAwait(false);
                var measured = measurer.Finish();
                if (measured.CompleteEncodedLength > output.entry.Declaration.ExpectedPlaintextLength) throw Invalid();
                stageOperation = output.CreateAsync(token); await stageOperation.ConfigureAwait(false);
                writer = ProfileTransferCaptureArchiveCodec.CreateWriter(header, writerControl ?? throw Invalid(), bridge);
                stageOperation = writer.WriteHeaderAsync(token); await stageOperation.ConfigureAwait(false);
                await ReplayAsync((record, cancellation) => writer.WriteRecordAsync(record, cancellation), token).ConfigureAwait(false);
                var terminal = writer.WriteTerminalAsync(token); stageOperation = terminal;
                KnownSummary = await terminal.ConfigureAwait(false); // Actual produced data before later B.
                if (KnownSummary != measured) throw Invalid();
            }
            catch (Exception error) { first = error; RecordActualFailure(error); }
            // A codec close joins only its bridge's real copied write, not the
            // encompassing Stage/receiver/Registry/coordinator lifetime.
            if (writer is { } actualWriter)
            {
                try { writerClose ??= actualWriter.DisposeAsync().AsTask(); await writerClose.ConfigureAwait(false); }
                catch (Exception error) { RecordRetirement(error); first ??= error; }
            }
            if (first is null)
            {
                try
                {
                    var actualSeal = output.SealAsync(token); stageOperation = actualSeal;
                    result = await actualSeal.ConfigureAwait(false); KnownStage = result;
                    if (KnownSummary is null || result.PlaintextLength != KnownSummary.CompleteEncodedLength ||
                        !ReferenceEquals(result, output.entry.Fact)) throw Invalid();
                }
                catch (Exception error) { first = error; RecordActualFailure(error); }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            frozen = true; return result ?? throw Invalid();
        }

        private sealed class CopiedOutputBridge(CaptureObservations owner, StageProducer stage) : IProfileTransferCaptureArchiveCopiedSink
        {
            private readonly object bridgeGate = new();
            private Task? actualCopy, joined;
            private bool closing;
            public Task WriteCopiedAsync(ReadOnlyMemory<byte> borrowedControl, CancellationToken token)
            {
                owner.RequireCurrentCommand(); token.ThrowIfCancellationRequested();
                lock (bridgeGate)
                {
                    if (!owner.finishing || closing || borrowedControl.Length > RecordBytes || actualCopy is { IsCompleted: false }) throw Invalid();
                    // Stage copies before SDK entry; its independent buffer/FD
                    // remains separately admitted by the exact Registry stage.
                    actualCopy = stage.WriteAsync(borrowedControl, token); return actualCopy;
                }
            }
            public Task JoinBorrowedMemoryAsync()
            {
                lock (bridgeGate)
                {
                    if (joined is not null) return joined;
                    closing = true; return joined = JoinActualCopyAsync(actualCopy);
                }
            }
            private async Task JoinActualCopyAsync(Task? actual)
            {
                if (actual is not null)
                    try { await actual.ConfigureAwait(false); }
                    catch (Exception error)
                    {
                        if (owner.IsActualRetirement(error)) { owner.RecordRetirement(error); throw; }
                        owner.RecordBody(error);
                    }
                // The actual Task tail settled; a historical copied-write A does
                // not become B or a successful full Stage/native retirement.
            }
        }

        public ValueTask DisposeAsync()
        {
            RequireNotCurrentUse(); registry.RequireCaptureObservationReceiver(this, operation, retirement: true);
            TaskCompletionSource start; Task? actual; ObservationFrame frame;
            lock (receiverGate)
            {
                if (close is not null) return new(close);
                actual = command; closing = true;
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                frame = new(this, currentObservation.Value, true);
                closeRunner = CloseActualAsync(frame, start.Task, actual); close = closeRunner;
                frame.Actual = closeRunner; frame.Live = true;
            }
            start.TrySetResult(); return new(closeRunner);
        }
        private async Task CloseActualAsync(ObservationFrame frame, Task start, Task? actual)
        {
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false); currentObservation.Value = frame;
                if (actual is not null) try { await actual.ConfigureAwait(false); } catch { }
                if (nativeOperation is { } native) try { await native.ConfigureAwait(false); } catch { }
                if (stageOperation is { } stage) try { await stage.ConfigureAwait(false); } catch { }
                if (writer is { } codec)
                    try { writerClose ??= codec.DisposeAsync().AsTask(); await writerClose.ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                else
                    try { await bridge.JoinBorrowedMemoryAsync().ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                // Independent file closes are all attempted. An attempted but
                // unreturned SDK factory remains a retained known physical debt.
                if (files is { } held)
                    for (var index = 0; index < held.Length; index++)
                    {
                        try
                        {
                            if (held[index] is { } file)
                            {
                                fileClose[index] ??= file.DisposeAsync().AsTask();
                                await fileClose[index]!.ConfigureAwait(false); held[index] = null;
                            }
                            else if (attempted[index] && !returned[index]) throw Invalid();
                        }
                        catch (Exception error) { first ??= error; RecordRetirement(error); }
                    }
                lock (receiverGate) first ??= retirementFailure;
                if (first is null)
                {
                    ZeroAndSever(ref recordControl); ZeroAndSever(ref writerControl);
                    ZeroAndSever(ref aliasLeft); ZeroAndSever(ref aliasRight); ZeroAndSever(ref aliasWrite); ZeroAndSever(ref eofControl);
                    if (groups is { } roster) Array.Clear(roster); groups = null; Array.Clear(packGroups); Array.Clear(soundGroups);
                    RetireRulesSourceCapacityAliases();
                    writer = null; measurer = null; files = null;
                    if (slots is { } reservations)
                        for (var index = reservations.Length - 1; index >= 0; index--)
                            if (reservations[index] is { } slot)
                            {
                                if (attempted[index]) schedule.NoteCaptureObservationPhysicalClose(slot, this);
                                else schedule.ReleaseUnactivatedSlot(slot);
                            }
                    slots = null; physicallyClosed = true;
                }
            }
            catch (Exception error) { first ??= error; RecordRetirement(error); }
            finally
            {
                try { currentObservation.Value = frame.Parent; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                frame.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        private static void ZeroAndSever(ref byte[]? owned)
        { if (owned is { } bytes) CryptographicOperations.ZeroMemory(bytes); owned = null; }
        internal void RequireActualPrivateFileClosed(SlotKind kind)
        {
            var index = kind switch
            {
                SlotKind.CaptureObservationFacts => FactTape, SlotKind.CaptureObservationTargets => TargetTape,
                SlotKind.CaptureObservationAliasFirst => AliasFirst, SlotKind.CaptureObservationAliasSecond => AliasSecond,
                _ => throw Invalid()
            };
            if (!attempted[index] || !returned[index] || fileClose[index] is not { IsCompletedSuccessfully: true } ||
                files is not null || recordControl is not null || writerControl is not null ||
                aliasLeft is not null || aliasRight is not null || aliasWrite is not null || eofControl is not null || groups is not null)
                throw Invalid();
        }
        internal void RequireConfirmedPhysicalRetirement()
        {
            lock (receiverGate)
                if (close is not { IsCompletedSuccessfully: true } || closeRunner is not { IsCompletedSuccessfully: true } ||
                    retirementFailure is not null || !physicallyClosed || slots is not null || files is not null) throw Invalid();
        }
    }

    internal sealed partial class CaptureResourceSchedule
    {
        private long mailHistoryEnvelopeHighWater,mailBodyPayloadHeld;
        private bool mailBodyPayloadReserved,mailBodyPayloadBound;
        internal void ReserveMailBodyPayloadCapacity(long amount)
        {
            lock(resourceGate)
            {if(mailBodyPayloadReserved||amount<0)throw Invalid();var next=checked(disk+amount);if(next>maximumDisk)throw Invalid();
             disk=next;mailBodyPayloadHeld=amount;mailBodyPayloadReserved=true;}
        }
        internal void BindMailBodyPayloadCapacity(SlotReservation actual,object exactOwner,long amount)
        {
            lock(resourceGate)
            {
                RequireSlot(actual);
                if(!mailBodyPayloadReserved||mailBodyPayloadBound||amount!=mailBodyPayloadHeld||!ReferenceEquals(actual.Owner,exactOwner)||
                    actual.Kind!=SlotKind.Payload||actual.HighWater!=0||actual.CurrentLength!=0||actual.FactoryAdmitted||amount>actual.Maximum)throw Invalid();
                // Transfer the already held capacity to the one original slot under the same resource gate.
                disk=checked(disk-amount);
                try{ReserveSlotGrowth(actual,amount);}catch{disk=checked(disk+amount);throw;}
                mailBodyPayloadHeld=0;mailBodyPayloadBound=true;
            }
        }
        internal void RequireMailHistorySelectedOwner(object actual)
        {
            lock(resourceGate)
            {foreach(var selected in sources)if(selected.SourceRole==1&&ReferenceEquals(selected.RegisteredSourceOwner,actual))return;throw Invalid();}
        }
        internal void ReserveMailHistoryEnvelopeGrowth(long requested)
        {
            if(requested<0)throw Invalid();
            lock(resourceGate)
            {
                var high=Math.Max(mailHistoryEnvelopeHighWater,requested);
                var next=checked(disk+high-mailHistoryEnvelopeHighWater);
                if(next>maximumDisk)throw Invalid();
                disk=next;mailHistoryEnvelopeHighWater=high;
                // Virtual final-envelope overlap stays Registry-owned. Actual
                // source/stage close does not return this logical high-water.
            }
        }
        private bool captureObservationOwnerAdmitted;
        internal void ReserveCaptureObservationOwner(int maximumGroups, int schema)
        {
            if (maximumGroups < 1) throw Invalid();
            var inheritedSchema = ProfileTransferCaptureArchiveCodec.InheritedSyntaxSchema(schema);
            lock (resourceGate)
            {
                if (captureObservationOwnerAdmitted) throw Invalid();
                // Explicit requested group array/objects and held finite actor,
                // SDK-copy, codec, decoded-hash/model and merge-frame allowance.
                // Includes the namespace-kind and fifteen-counter arrays (4216 bytes per State)
                // and the fixed eight-entry sound lookup alongside existing actors.
                // These conservative payload/ref credits remain Registry-owned;
                // no CLR/OS allocator or GC-reclamation assertion is made.
                // Schema3 separately admits the serial source leaf view,
                // decoded leaf plus previous-dedup leaf, transient alias/target
                // models and callback/control references before their factories.
                // Old syntax retains its prior allowances plus the explicit control delta below.
                var leafBytes = inheritedSchema is 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16 ? 4096L : 0L;
                var leafDestinations = inheritedSchema is 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16 ? 32L : 0L;
                // Schema4's one genuine Rules bridge/frame/target decoder is
                // distinct from the inherited schema3 leaf overlap. Credit is
                // preheld before the Data source creates its bridge/delegates.
                var rulesBytes = inheritedSchema is 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16 ? 16384L : 0L;
                var rulesReferences = inheritedSchema is 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16 ? 128L : 0L;
                // TPCA5's extra count, larger controls/bridges, three fixed
                // identity strings and eight appended group slots are distinct.
                var peerBytes = inheritedSchema is 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16 ? 16384L : 0L;
                var peerReferences = inheritedSchema is 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16 ? 128L : 0L;
                // Every private format now uses the149-byte maximum slot. This
                // small delta covers both controls, two copied bridge buffers
                // and two fifteen-counter states even when reading old syntax.
                const long formatControlDelta = 4L * (ProfileTransferCaptureArchiveCodec.MaximumControlBytes -
                    ProfileTransferCaptureArchiveCodec.ControlBytes) + 2L * sizeof(long);
                var bytes = checked(131072L + formatControlDelta + 160L * maximumGroups + (ProfileTransferCaptureArchiveCodec.HasMailOutcomeHistorySyntax(schema) ? sizeof(uint) : 0) + leafBytes + rulesBytes + peerBytes);
                var destinations = checked(1024L + 4L * maximumGroups + leafDestinations + rulesReferences + peerReferences);
                var credit = checked(bytes + destinations * IntPtr.Size);
                if (checked(memory + credit) > maximumMemory ||
                    checked(references + destinations) > maximumMemory / IntPtr.Size) throw Invalid();
                memory += credit; references += destinations; captureObservationOwnerAdmitted = true;
            }
        }
        internal void RequireCaptureObservationFactory(SlotReservation actual, CaptureObservations receiver)
        {
            lock (resourceGate)
            {
                RequireSlot(actual);
                if (!captureObservationOwnerAdmitted || !ReferenceEquals(actual.Owner, receiver) || actual.Stage is not null ||
                    actual.FactoryAdmitted || actual.Kind is not (SlotKind.CaptureObservationFacts or SlotKind.CaptureObservationTargets or
                        SlotKind.CaptureObservationAliasFirst or SlotKind.CaptureObservationAliasSecond)) throw Invalid();
                actual.FactoryAdmitted = true;
            }
        }
        internal void NoteCaptureObservationPhysicalClose(SlotReservation actual, CaptureObservations receiver)
        {
            receiver.RequireActualPrivateFileClosed(actual.Kind);
            lock (resourceGate)
            {
                RequireSlot(actual);
                if (!ReferenceEquals(actual.Owner, receiver) || !actual.FactoryAdmitted || actual.Stage is not null) throw Invalid();
                disk -= actual.HighWater; descriptors -= actual.Descriptors;
                actual.Retired = true; RemoveSlot(actual);
                // Actor and logical fixed capacities stay admitted for this
                // Registry lifetime; only actual private FD/disk credits return.
            }
        }
    }
}
