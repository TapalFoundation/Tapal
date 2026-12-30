// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store;

public sealed partial class OwnedRuleSupportedRestoreTargetLease
{
    private Task<SupportedRestoreComposerPublicationObservation>? retainedComposerImport;
    private ISupportedRestoreComposerTarget? composerTarget;
    public SupportedRestoreComposerPublicationObservation? ActualComposerPublication => composerTarget?.ActualPublication;
    public Task? ActualComposerPhysicalSettlement => composerTarget?.ActualPhysicalSettlement;

    // Explicit finite partial restoration into THIS original fresh fenced target.
    // It never clears the whole-profile hold, selects the profile, replays any
    // provider operation or derives target write authority from source metadata.
    public Task<SupportedRestoreComposerPublicationObservation> ImportPreparedComposerAsync(CancellationToken token)
    {
        RequireNotCurrentPreparation();
        lock (gate)
        {
            if (retainedComposerImport is { } original) return original;
            token.ThrowIfCancellationRequested();
            if (preparedInput is null || retainedPreparation?.IsCompletedSuccessfully != true ||
                !OwnsActualResources || !OwnsCurrentFence || failedAdmission is not null ||
                retainedPeerImport is not null || retainedDurableImport is not null || retainedApplicability is not null)
                throw RuleFreshProfileCreator.Held();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            retainedComposerImport = ImportPreparedComposerActualAsync(start.Task, token);
            start.TrySetResult(); return retainedComposerImport;
        }
    }

    private async Task<SupportedRestoreComposerPublicationObservation> ImportPreparedComposerActualAsync(
        Task start, CancellationToken token)
    {
        var acquired = false; Exception? first = null; SupportedRestoreComposerPublicationObservation? result = null;
        try
        {
            await start.ConfigureAwait(false);
            await readGate.WaitAsync(CancellationToken.None).ConfigureAwait(false); acquired = true;
            var held = preparedInput ?? throw RuleFreshProfileCreator.Held();
            var actualSource = source ?? throw RuleFreshProfileCreator.Held();
            RequireCurrentPeerImport(held, actualSource);
            result = await creator.RootOwnership.RunRetainedAsync(async () =>
            {
                RequireCurrentPeerImport(held, actualSource); token.ThrowIfCancellationRequested();
                var carrier = held.RequireOriginalComposerCarrier();
                composerTarget = creator.CreateActualComposerTarget(selection,
                    () => RequireCurrentPeerImport(held, actualSource));
                var actual = composerTarget;
                await actual.ImportOnceAsync(carrier, (main, archive, cancellation) =>
                    held.ConsumeOriginalComposerOnceAsync(carrier, main, archive, cancellation), token).ConfigureAwait(false);
                RequireCurrentPeerImport(held, actualSource);
                if (actual.ActualPublication is not { State: SupportedRestoreComposerPublicationState.Completed } publication ||
                    !ReferenceEquals(publication.Carrier, carrier) || actual.ActualPhysicalSettlement?.IsCompletedSuccessfully != true)
                    throw RuleFreshProfileCreator.Held();
                return publication;
            }).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; Record(error); }
        finally
        {
            if (acquired) try { readGate.Release(); }
                catch (Exception error) { first ??= error; Record(error); creator.RootOwnership.RecordRetirementFailure(error); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result ?? throw RuleFreshProfileCreator.Held();
    }
}
