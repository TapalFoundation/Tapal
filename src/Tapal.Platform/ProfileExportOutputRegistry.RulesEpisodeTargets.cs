using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

public sealed partial class ProfileExportOutputRegistry
{
    // Narrow Data-private issuer bridge. The caller-facing Data wrapper accepts
    // no validator/DTO source issuer. Its genuine sealed owner supplies these
    // fixed guards only after its actual read/slot/frame/receiver/seal checks.
    // This bridge grants no DB read, source, alias, target import or Prepared.
    internal sealed class RulesEpisodeTargets : IAsyncDisposable
    {
        private readonly CaptureObservations receiver;
        private readonly object operation;
        private readonly StageProducer stage;
        internal readonly ProfileExportPrivateStage.StageFact seal;
        internal readonly uint group;
        private readonly int producedCount;
        private ProfileTransferRulesEpisodeSourceBorrow? sourceBorrow;
        private ProfileTransferRulesArchiveData? data;
        private Task? append, close;
        private Exception? physicalFailure;
        private bool retired;
        internal RulesEpisodeTargets(CaptureObservations receiver, object operation, StageProducer stage,
            ProfileExportPrivateStage.StageFact seal, uint group, ProfileTransferRulesEpisodeSourceBorrow actualBorrow)
        {
            this.receiver = receiver; this.operation = operation; this.stage = stage; this.seal = seal;
            this.group = group; sourceBorrow = actualBorrow;
            data = actualBorrow.CopyActualProduced(receiver.ActualRulesRegistry, receiver, stage, seal, group);
            producedCount = data.Episodes.Count;
        }
        private void RequireSourceCurrent() => (sourceBorrow ?? throw Invalid()).RequireCurrent(
            receiver.ActualRulesRegistry, receiver, stage, seal, group);
        private void RequireSourceSettled()
        { sourceBorrow?.RequireSettled(receiver.ActualRulesRegistry, receiver, stage, seal, group); }
        internal bool PhysicalRetirementConfirmed => retired && physicalFailure is null;
        internal bool IsKnownRetirement(Exception error) => ReferenceEquals(physicalFailure, error);
        internal Task AppendActualEpisodesAsync(CancellationToken token)
        {
            if (append is not null || close is not null || data is null) throw Invalid();
            RequireSourceCurrent(); return append = AppendCoreAsync(token);
        }
        private async Task AppendCoreAsync(CancellationToken token)
        {
            for (var index = 0; index < producedCount; index++)
            {
                RequireSourceCurrent(); var episode = data!.Episodes[index];
                if (episode.SourceOrdinal != index) throw Invalid();
                var format = ProfileTransferRulesArchiveCodec.CopyEpisodeRosterFormat(episode);
                await receiver.AppendActualRulesEpisodeAsync(operation, this, index, format, token).ConfigureAwait(false);
            }
        }
        internal void RequireActualCurrent(CaptureObservations exact, StageEntry entry, uint ordinal,
            int episode, byte format)
        {
            if (!ReferenceEquals(receiver, exact) || !ReferenceEquals(stage.entry, entry) || group != ordinal ||
                close is not null || data is null || sourceBorrow is null || episode < 0 || episode >= producedCount)
                throw Invalid();
            RequireSourceCurrent();
            var actual = data.Episodes[episode];
            if (actual.SourceOrdinal != episode || ProfileTransferRulesArchiveCodec.CopyEpisodeRosterFormat(actual) != format ||
                !ReferenceEquals(entry.Fact, seal)) throw Invalid();
        }
        internal void RequireCompleteRetiredBinding(CaptureObservations exact, StageEntry entry,
            uint ordinal, long actualCount, long first, long total)
        {
            if (!PhysicalRetirementConfirmed || !ReferenceEquals(receiver, exact) ||
                !ReferenceEquals(stage.entry, entry) || ordinal != group || !ReferenceEquals(entry.Fact, seal) ||
                actualCount != producedCount ||
                (producedCount == 0 ? first != -1 : first < 0 || checked(first + producedCount) > total)) throw Invalid();
        }
        internal Task<long> ReadActualTargetOrdinalAsync(int episode, byte format, CancellationToken token)
        {
            if (!PhysicalRetirementConfirmed || episode < 0 || episode >= producedCount) throw Invalid();
            return receiver.ReadActualRulesTargetOrdinalAsync(operation, this, episode, format, token);
        }
        public ValueTask DisposeAsync()
        {
            // The genuine source wrapper must settle its encompassing frame
            // before requesting close; this prevents a callback self-join.
            if (close is not null) return new(close);
            try { RequireSourceSettled(); }
            catch (Exception error)
            { physicalFailure ??= error; close = Task.FromException(error); return new(close); }
            return new(close = CloseCoreAsync());
        }
        private async Task CloseCoreAsync()
        {
            try
            {
                if (append is { } actual)
                    try { await actual.ConfigureAwait(false); }
                    catch (Exception error)
                    { if (receiver.IsRulesBridgeRetirement(error)) physicalFailure ??= error; }
                RequireSourceSettled();
                if (receiver.KnownRulesBridgeRetirement is { } actualB) physicalFailure ??= actualB;
                if (physicalFailure is { } physical) ExceptionDispatchInfo.Capture(physical).Throw();
                data = null; sourceBorrow = null;
                retired = true;
            }
            catch (Exception error) { physicalFailure ??= error; throw; }
        }
    }

    internal sealed partial class CaptureObservations
    {
        private uint rulesSourceCapacityGroup;
        private StageProducer? rulesSourceCapacityStage;
        private ProfileExportPrivateStage.StageFact? rulesSourceCapacitySeal;
        private bool rulesSourceBridgeBound;
        internal ProfileExportOutputRegistry ActualRulesRegistry => registry;
        // Capacity only: no source/data/target issuer is created here. The true
        // Data owner calls this before its TCS/frame/delegate/token factories.
        // One schema4 receiver admits exactly one such actor cohort; a failure
        // does not refund/reset the slot. Foreign input groups are unaffected.
        internal void ReserveRulesEpisodeSourceCapacity(object exactOperation, StageProducer actualStage,
            ProfileExportPrivateStage.StageFact actualSeal, uint actualGroup)
        {
            RequireNotCurrentUse(); registry.RequireCaptureObservationReceiver(this, exactOperation);
            lock (receiverGate)
            {
                if (!ProfileTransferCaptureArchiveCodec.HasRulesEpisodeSyntax(header.SchemaVersion) || closing || frozen || bodyFailure is not null || retirementFailure is not null ||
                    command is { IsCompleted: false } || rulesSourceCapacityGroup != 0) throw Invalid();
                var binding = RequireGroup(actualGroup);
                if (!ReferenceEquals(binding.Entry.Producer, actualStage) || !ReferenceEquals(binding.Entry.Fact, actualSeal) ||
                    binding.Rules is not null || binding.TargetCount != 0 || binding.Kind != ProfileTransferCaptureGroupKind.RulesHistory ||
                    binding.Selector != ProfileTransferCaptureSelector.WholeItem || binding.First != 0 || binding.Count != 1 ||
                    binding.Entry.Declaration.Kind != ProfileTransferPayloadKind.WholeOriginalHistoryArchive ||
                    binding.Entry.Declaration.PayloadSchemaVersion != 1) throw Invalid();
                rulesSourceCapacityGroup = actualGroup; rulesSourceCapacityStage = actualStage; rulesSourceCapacitySeal = actualSeal;
            }
        }
        private void RetireRulesSourceCapacityAliases()
        { rulesSourceCapacityStage = null; rulesSourceCapacitySeal = null; }
        internal bool IsRulesBridgeRetirement(Exception error) => IsActualRetirement(error);
        internal Exception? KnownRulesBridgeRetirement => retirementFailure;
        // Internal construction is only reached from the true Data-private
        // owner after source checks; fixed source guards are called before any
        // bridge factory/effect and held through exact source-frame settlement.
        internal RulesEpisodeTargets BindActualRulesEpisodeSource(object exactOperation,
            StageProducer actualStage, ProfileExportPrivateStage.StageFact actualSeal,
            uint actualGroup, ProfileTransferRulesEpisodeSourceBorrow actualBorrow)
        {
            ArgumentNullException.ThrowIfNull(actualBorrow);
            actualBorrow.RequireCurrent(registry, this, actualStage, actualSeal, actualGroup);
            var actualData = actualBorrow.CopyActualProduced(registry, this, actualStage, actualSeal, actualGroup);
            registry.RequireCaptureObservationReceiver(this, exactOperation);
            lock (receiverGate)
            {
                if (!ProfileTransferCaptureArchiveCodec.HasRulesEpisodeSyntax(header.SchemaVersion) || closing || frozen || bodyFailure is not null || retirementFailure is not null ||
                    command is { IsCompleted: false } || rulesSourceBridgeBound || rulesSourceCapacityGroup != actualGroup ||
                    !ReferenceEquals(rulesSourceCapacityStage, actualStage) || !ReferenceEquals(rulesSourceCapacitySeal, actualSeal)) throw Invalid();
                var binding = RequireGroup(actualGroup);
                if (binding.Rules is not null || binding.TargetCount != 0 ||
                    !ReferenceEquals(binding.Entry.Producer, actualStage) || !ReferenceEquals(binding.Entry.Fact, actualSeal) ||
                    binding.Kind != ProfileTransferCaptureGroupKind.RulesHistory ||
                    binding.Selector != ProfileTransferCaptureSelector.WholeItem || binding.First != 0 || binding.Count != 1 ||
                    binding.Entry.Declaration.Kind != ProfileTransferPayloadKind.WholeOriginalHistoryArchive ||
                    binding.Entry.Declaration.PayloadSchemaVersion != 1 || actualData.Episodes.Count > RuleOriginalExecutionCodec.MaximumSourceSqlRows)
                    throw Invalid();
                rulesSourceBridgeBound = true; // Consume before the bridge factory; no retry/refund.
                var actual = new RulesEpisodeTargets(this, exactOperation, actualStage, actualSeal, actualGroup,
                    actualBorrow);
                binding.Rules = actual; return actual;
            }
        }
        internal Task<long> AppendActualRulesEpisodeAsync(object exactOperation, RulesEpisodeTargets actual,
            int episode, byte format, CancellationToken token) => RunAsync(exactOperation, async () =>
        {
            var binding = RequireGroup(actual.group);
            if (!ReferenceEquals(binding.Rules, actual) || binding.TargetCount != episode ||
                (binding.TargetCount != 0 && checked(binding.FirstTarget + binding.TargetCount) != targetCount)) throw Invalid();
            actual.RequireActualCurrent(this, binding.Entry, binding.Ordinal, episode, format);
            var target = new ProfileTransferCaptureRulesEpisodeTarget(targetCount, binding.Ordinal,
                binding.Entry.Declaration.ItemId, 1, episode, format, actual.seal.PlaintextLength, actual.seal.PlaintextSha256);
            var ordinal = await AppendTargetAsync(target, token).ConfigureAwait(false);
            if (binding.TargetCount == 0) binding.FirstTarget = ordinal;
            binding.TargetCount = checked(binding.TargetCount + 1); return ordinal;
        }, token);
        internal Task<long> ReadActualRulesTargetOrdinalAsync(object exactOperation, RulesEpisodeTargets actual,
            int episode, byte format, CancellationToken token) => RunAsync(exactOperation, async () =>
        {
            var binding = RequireGroup(actual.group);
            if (!ReferenceEquals(binding.Rules, actual)) throw Invalid();
            actual.RequireCompleteRetiredBinding(this, binding.Entry, binding.Ordinal, binding.TargetCount, binding.FirstTarget, targetCount);
            var ordinal = checked(binding.FirstTarget + episode);
            var stored = await ReadRecordAsync(TargetTape, ordinal, targetCount, token).ConfigureAwait(false);
            try
            {
                if (stored is not ProfileTransferCaptureRulesEpisodeTarget target || target.TargetOrdinal != ordinal ||
                    target.PayloadGroup != binding.Ordinal || target.ManifestItemId != binding.Entry.Declaration.ItemId ||
                    target.Schema != 1 || target.EpisodeOrdinal != episode || target.RosterFormat != format ||
                    target.PlaintextLength != actual.seal.PlaintextLength || target.PlaintextSha256 != actual.seal.PlaintextSha256) throw Invalid();
                return ordinal;
            }
            finally { stored = null; ClearRecordControl(); }
        }, token);
    }
}
