using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // No callback/interface/DTO can supply the source guard. This wrapper first
    // rejects foreign capture and constructs all fixed guards in our real
    // privately sealed same-read owner. Copied coordinate/summary methods alone
    // cannot call the Registry's genuine target bridge.
    internal Task ObserveProfileRulesEpisodeTargetsAsync(ProfilePortableMailCapture capture,
        ProfileExportOutputRegistry exactRegistry, ProfileExportOutputRegistry.CaptureObservations receiver,
        object operation, uint rulesGroup, CancellationToken token)
    {
        if (capture is not PortableMailCaptureOwner actual || !ReferenceEquals(actual.Store, this)) throw SourceSnapshotHeld();
        RequirePortableMailOwner(actual);
        return actual.ObserveRulesEpisodeTargetsAsync(exactRegistry, receiver, operation, rulesGroup, token);
    }
    internal Task<long> ReadProfileRulesEpisodeTargetOrdinalAsync(ProfilePortableMailCapture capture,
        int actualEpisodeOrdinal, byte actualFormat, CancellationToken token)
    {
        if (capture is not PortableMailCaptureOwner actual || !ReferenceEquals(actual.Store, this)) throw SourceSnapshotHeld();
        RequirePortableMailOwner(actual);
        return actual.ReadRulesEpisodeTargetOrdinalAsync(actualEpisodeOrdinal, actualFormat, token);
    }

    private sealed partial class PortableMailCaptureOwner
    {
        private ProfileExportOutputRegistry.RulesEpisodeTargets? rulesTargetBridge;
        private Task? rulesTargetObservation;
        private PortableMailInvocation? rulesTargetFrame;
        private TaskCompletionSource? rulesTargetStart;
        internal Task ObserveRulesEpisodeTargetsAsync(ProfileExportOutputRegistry exactRegistry,
            ProfileExportOutputRegistry.CaptureObservations receiver, object operation, uint group, CancellationToken token)
        {
            RequireNotCurrentPortableMailProducer(this); Store.RequirePortableMailOwner(this);
            read.RequireCurrentOwnership(Store.ProfileMutationParticipant ?? throw SourceSnapshotHeld(), Store);
            lock (gate)
            {
                var slot = rulesArchive ?? throw SourceSnapshotHeld();
                if (!ReferenceEquals(registry, exactRegistry) || closing || rulesTargetObservation is not null ||
                    slot.ActualCapture is not { IsCompletedSuccessfully: true } || slot.Producer is null ||
                    slot.Receiver is null || slot.KnownData is null || slot.KnownSeal is null ||
                    !ReferenceEquals(slot.Receiver.ActualProduced, slot.KnownData)) throw SourceSnapshotHeld();
                // Reserve the receiver's one actor cohort before creating any
                // TCS/frame/delegate/token/bridge. This admission grants no source
                // or target rights; the private current-frame token supplies those.
                receiver.ReserveRulesEpisodeSourceCapacity(operation, slot.Producer, slot.KnownSeal, group);
                rulesTargetStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
                rulesTargetObservation = ObserveRulesTargetsCoreAsync(rulesTargetStart.Task, slot, receiver, operation, group, token);
                rulesTargetStart.TrySetResult(); return rulesTargetObservation;
            }
        }
        private void RequireRulesTargetSource(PortableMailInvocation frame, RulesArchiveSlot slot)
        {
            Store.RequirePortableMailOwner(this);
            read.RequireCurrentOwnership(Store.ProfileMutationParticipant ?? throw SourceSnapshotHeld(), Store);
            if (!ReferenceEquals(currentPortableMailInvocation.Value, frame) || !ReferenceEquals(frame.Owner, this) ||
                !frame.Live || closing || firstRetirementFailure is not null || !ReferenceEquals(rulesArchive, slot) ||
                slot.ActualCapture is not { IsCompletedSuccessfully: true } || slot.Producer is null || slot.KnownSeal is null ||
                slot.KnownData is null || slot.Receiver is null || !ReferenceEquals(slot.Receiver.ActualProduced, slot.KnownData) ||
                result is null || source is null || actualRulesCandidate is null) throw SourceSnapshotHeld();
        }
        private void RequireRulesTargetSettlement(PortableMailInvocation frame, RulesArchiveSlot slot)
        {
            if (ReferenceEquals(currentPortableMailInvocation.Value, frame) || frame.Live ||
                frame.ActualTask is not { IsCompleted: true } || !frame.Settlement.Task.IsCompletedSuccessfully ||
                !ReferenceEquals(frame.Owner, this) || !ReferenceEquals(rulesArchive, slot) ||
                slot.KnownData is null || slot.KnownSeal is null || slot.Receiver is null ||
                !ReferenceEquals(slot.Receiver.ActualProduced, slot.KnownData)) throw SourceSnapshotHeld();
            if (frame.RetirementFailure is { } frameB) ExceptionDispatchInfo.Capture(frameB).Throw();
            if (firstRetirementFailure is { } sourceB) ExceptionDispatchInfo.Capture(sourceB).Throw();
        }
        private async Task ObserveRulesTargetsCoreAsync(Task start, RulesArchiveSlot slot,
            ProfileExportOutputRegistry.CaptureObservations receiver, object operation, uint group, CancellationToken token)
        {
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false);
                await RunRetainedRulesSourceUseAsync(async _ =>
                {
                    var frame = currentPortableMailInvocation.Value ?? throw SourceSnapshotHeld(); rulesTargetFrame = frame;
                    RequireRulesTargetSource(frame, slot);
                    // Internal Core construction is visible to Data and existing
                    // trusted Mime, not App/Platform. This sealed borrow is never
                    // returned to the UI or minted by a caller-provided guard.
                    var borrow = new ProfileTransferRulesEpisodeSourceBorrow(registry, receiver, slot.Producer!,
                        slot.KnownSeal!, group, this, frame, slot.KnownData!,
                        () => RequireRulesTargetSource(frame, slot), () => RequireRulesTargetSettlement(frame, slot));
                    var actual = receiver.BindActualRulesEpisodeSource(operation, slot.Producer!, slot.KnownSeal!, group, borrow);
                    rulesTargetBridge = actual; // Child custody before append effects.
                    await actual.AppendActualEpisodesAsync(token).ConfigureAwait(false); return true;
                }, token).ConfigureAwait(false);
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                if (rulesTargetBridge is { } actual)
                    try { await actual.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        internal Task<long> ReadRulesEpisodeTargetOrdinalAsync(int ordinal, byte format, CancellationToken token)
        {
            Store.RequirePortableMailOwner(this);
            read.RequireCurrentOwnership(Store.ProfileMutationParticipant ?? throw SourceSnapshotHeld(), Store);
            if (closing || rulesTargetObservation is not { IsCompletedSuccessfully: true } ||
                rulesTargetBridge is not { PhysicalRetirementConfirmed: true } actual) throw SourceSnapshotHeld();
            return actual.ReadActualTargetOrdinalAsync(ordinal, format, token);
        }
        private async Task JoinRulesTargetBridgeBeforeSourceRetirementAsync()
        {
            if (rulesTargetObservation is { } actual)
                try { await actual.ConfigureAwait(false); } catch (Exception error) { RecordBody(error); }
            if (rulesTargetFrame is { } frame)
            {
                await frame.Settlement.Task.ConfigureAwait(false);
                if (frame.RetirementFailure is { } frameB) RecordRetirement(frameB);
            }
            if (rulesTargetBridge is { } bridge)
            {
                try { await bridge.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { RecordRetirement(error); }
                if (!bridge.PhysicalRetirementConfirmed)
                {
                    var physical = firstRetirementFailure ?? SourceSnapshotHeld(); RecordRetirement(physical);
                    ExceptionDispatchInfo.Capture(physical).Throw();
                }
            }
        }
    }
}
