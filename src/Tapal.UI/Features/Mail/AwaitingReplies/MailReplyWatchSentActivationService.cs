// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Core.Lifetime;
using System.Diagnostics;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.Graph;

namespace Tapal.App.Services;

// The local catch-up stays inside the existing worker; the Graph association
// joins the same lifetime from its already admitted normal account sync.
// A transport response is a candidate; only a separately committed, unique
// and complete local Sent/raw original may become a reply watch.
public sealed class MailReplyWatchSentActivationService : IAsyncDisposable, IGraphTrackedSentConsumer
{
    private readonly object gate = new();
    private readonly AsyncLocal<InvocationMarker<MailReplyWatchSentActivationService>?> current = new();
    private CatchUpFlight? flight;
    private Task? close;
    private bool closed;
    private sealed class CatchUpFlight
    {
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? Full;
        internal Task? AccountTask;
        internal bool ExpectedCallerCancellation;
        internal Exception? SetupFailure;
        internal GraphTrackedSentReadOutcome? LastGraphRead;
        internal Exception? FirstGraphReadFailure;
        internal Exception? GraphReadRegistrationFailure;
    }
    private readonly IMailQueryService query;
    private readonly MailReminderService reminders;
    private readonly IProviderObservedGmailSentStore? observedSent;
    private readonly IProviderObservedSentStore? commonSent;
    private readonly IMailSourceLifetimeVerificationService? verifier;
    private readonly TapalApplicationExtent extent;

    public MailReplyWatchSentActivationService(IMailQueryService query, ILocalMailStore store,
        MailReminderService reminders, TapalApplicationExtent extent)
    {
        if (!ReferenceEquals(query, store))
            throw new ArgumentException("Sent checking requires one original mail store owner.");
        this.query = query;
        this.reminders = reminders;
        this.extent = extent;
        observedSent = store as IProviderObservedGmailSentStore;
        commonSent = store as IProviderObservedSentStore;
        verifier = store as IMailSourceLifetimeVerificationService;
    }

    public bool IsEnabled => extent.Availability(TapalAppEffect.PersonalInformation).IsAvailable &&
        (observedSent is not null || commonSent is not null) && verifier is not null;

    internal Task CatchUpAsync(
        Func<QueueCreationIdentity, Func<Func<Task<bool>>, Task<bool>>, CancellationToken, Task<bool>> accountScope,
        CancellationToken callerToken)
    {
        ArgumentNullException.ThrowIfNull(accountScope);
        return StartOriginalFlight((reserved, token) => RunCatchUpCoreAsync(reserved, accountScope, token), callerToken);
    }

    private Task StartOriginalFlight(Func<CatchUpFlight, CancellationToken, Task> actualBody,
        CancellationToken callerToken)
    {
        if (!IsEnabled) return Task.CompletedTask;
        var reserved = new CatchUpFlight();
        lock (gate)
        {
            if (flight is { } prior && !HasGraphReadDebt(prior) &&
                (prior.Full is { IsCompletedSuccessfully: true } ||
                 prior is { Full: { IsCanceled: true }, ExpectedCallerCancellation: true, SetupFailure: null }))
                flight = null;
            if (closed || flight is not null) return Task.CompletedTask;
            flight = reserved;
        }
        try
        {
            var full = RunCatchUpFlightAsync(reserved, actualBody, callerToken);
            reserved.Full = full;
            return full;
        }
        catch (Exception setup)
        {
            reserved.SetupFailure = setup;
            throw;
        }
        finally { reserved.Start.TrySetResult(); }
    }

    private async Task RunCatchUpFlightAsync(CatchUpFlight reserved,
        Func<CatchUpFlight, CancellationToken, Task> actualBody, CancellationToken callerToken)
    {
        await reserved.Start.Task.ConfigureAwait(false);
        var prior = current.Value;
        var invocation = new InvocationMarker<MailReplyWatchSentActivationService>(this);
        current.Value = invocation;
        try { await actualBody(reserved, callerToken).ConfigureAwait(false); }
        finally { invocation.End(); current.Value = prior; }
    }

    private async Task RunCatchUpCoreAsync(CatchUpFlight reserved,
        Func<QueueCreationIdentity, Func<Func<Task<bool>>, Task<bool>>, CancellationToken, Task<bool>> accountScope,
        CancellationToken callerToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        var token = budget.Token;
        try
        {
            callerToken.ThrowIfCancellationRequested();
            var snapshot = await reminders.ReadPendingSentWorkSnapshotAsync(token);
            var candidates = snapshot.Records
                .Where(item => item.CreationIdentity.ProviderKind == MailProviderKind.Gmail &&
                    item.State == MailReplyWatchPendingSentState.ResponseObserved)
                .OrderBy(item => item.OperationId, StringComparer.Ordinal).ToArray();
            if (candidates.Length == 0)
            {
                callerToken.ThrowIfCancellationRequested();
                return;
            }
            var next = Array.FindIndex(candidates, item =>
                string.CompareOrdinal(item.OperationId, snapshot.LastVisitedOperationId) > 0);
            if (next < 0) next = 0;
            for (var count = 0; count < Math.Min(8, candidates.Length); count++)
            {
                token.ThrowIfCancellationRequested();
                var candidate = candidates[(next + count) % candidates.Length];
                // Persist the fair page position before an account refusal. An
                // unknown document write is never skipped or replaced by a
                // newer cursor; the existing worker joins the full task.
                var cursorWritten = await reminders.AdvancePendingSentCursorAsync(candidate, token);
                callerToken.ThrowIfCancellationRequested();
                if (!cursorWritten) return;
                var accountTask = accountScope(candidate.CreationIdentity,
                    stillCurrent => TryActivateAsync(candidate, stillCurrent, token), token);
                reserved.AccountTask = accountTask ?? throw new InvalidOperationException(
                    "The original Sent-account turn returned no actual task.");
                await reserved.AccountTask.ConfigureAwait(false);
                callerToken.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested &&
            budget.IsCancellationRequested)
        {
            // The cooperative 30-second local budget has ended. Each awaited
            // child has already joined; the next ordinary worker step resumes.
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            reserved.ExpectedCallerCancellation = true;
            callerToken.ThrowIfCancellationRequested();
            throw;
        }
        if (callerToken.IsCancellationRequested)
        {
            reserved.ExpectedCallerCancellation = true;
            callerToken.ThrowIfCancellationRequested();
        }
    }

    Task IGraphTrackedSentConsumer.ObserveTrackedSentAsync(QueueCreationIdentity originalAccount,
        Func<TrackedSendIntent, Action<GraphTrackedSentReadOutcome>, CancellationToken,
            Task<GraphTrackedSentReadOutcome>> originalRead,
        Func<CancellationToken, Task<bool>> originalCurrent, CancellationToken callerToken)
    {
        ArgumentNullException.ThrowIfNull(originalRead); ArgumentNullException.ThrowIfNull(originalCurrent);
        if (originalAccount.ProviderKind != MailProviderKind.MicrosoftGraph || commonSent is null)
            return Task.CompletedTask;
        return StartOriginalFlight(async (reserved, originalToken) =>
        {
            // Stop NEW candidate admissions at a monotonic cooperative
            // budget. Finish each admitted candidate's metadata, translation
            // and local activation under their original deadlines/currentness.
            // No timer cancellation can masquerade as a retired response.
            var started = Stopwatch.GetTimestamp();
            var token = originalToken;
            bool WithinBudget() => Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                for (var count = 0; count < 8 && WithinBudget(); count++)
                {
                    token.ThrowIfCancellationRequested();
                    async Task<bool> Current() => IsEnabled && await originalCurrent(token);
                    var position = new MailReplyWatchMutationObservation();
                    var pick = reminders.TakeNextGraphSentCheckAsync(originalAccount, visited, Current, position, token);
                    position.FullTask = pick;
                    reserved.AccountTask = pick;
                    var candidate = await pick.ConfigureAwait(false);
                    if (candidate is null) return;
                    visited.Add(candidate.OperationId);
                    if (!await Current()) return;
                    GraphTrackedSentReadOutcome? retainedRead = null;
                    void RetainOriginalRead(GraphTrackedSentReadOutcome actual)
                    {
                        // Field-only original sink; no UI/profile/logging callout.
                        // Capture before lower request/cleanup can execute.
                        if (actual.OriginalOperationId != candidate.OperationId || actual.OriginalAccount != originalAccount ||
                            retainedRead is not null && !ReferenceEquals(retainedRead, actual) ||
                            HasGraphReadDebt(reserved) && !ReferenceEquals(reserved.LastGraphRead, actual))
                        {
                            var failure = reserved.GraphReadRegistrationFailure ??= new InvalidOperationException(
                                "The original Sent lookup result owner changed.");
                            throw failure;
                        }
                        retainedRead = actual;
                        reserved.LastGraphRead = actual;
                    }
                    var actualRead = originalRead(candidate, RetainOriginalRead, token);
                    reserved.AccountTask = actualRead;
                    var readOutcome = await actualRead.ConfigureAwait(false);
                    if (!ReferenceEquals(retainedRead, readOutcome))
                    {
                        var failure = reserved.GraphReadRegistrationFailure ??= new InvalidOperationException(
                            "The original Sent lookup did not return its retained result.");
                        throw failure;
                    }
                    reserved.FirstGraphReadFailure ??= readOutcome.Failure;
                    if (readOutcome.Disposition == GraphTrackedSentReadDisposition.Issued)
                    {
                        var lower = readOutcome.ActualLowerTask;
                        if (lower is null || !lower.IsCompletedSuccessfully ||
                            !ReferenceEquals(lower.GetAwaiter().GetResult(), readOutcome))
                        {
                            var failure = reserved.GraphReadRegistrationFailure ??= new InvalidOperationException(
                                "The actual original Sent lookup task return is unconfirmed.");
                            throw failure;
                        }
                    }
                    else if (readOutcome.ActualLowerTask is not null)
                    {
                        var failure = reserved.GraphReadRegistrationFailure ??= new InvalidOperationException(
                            "An unissued Sent lookup cannot supply a lower task.");
                        throw failure;
                    }
                    if (HasGraphReadDebt(reserved)) ThrowGraphReadHeld(reserved);
                    token.ThrowIfCancellationRequested();
                    // Passive refusal/error data cannot activate. Do not add
                    // a fallible profile read merely to discard that data.
                    if (readOutcome.SourceUnavailable ||
                        readOutcome.Disposition == GraphTrackedSentReadDisposition.NotIssued ||
                        readOutcome.Failure is not null) return;
                    if (!await Current()) return;
                    if (readOutcome.Identity is not { } identity) continue;
                    var actualActivation = TryActivateAsync(MailReplyWatchSendRequest.From(candidate), Current, token, identity);
                    reserved.AccountTask = actualActivation;
                    await actualActivation.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (originalToken.IsCancellationRequested && !HasGraphReadDebt(reserved))
            { reserved.ExpectedCallerCancellation = true; throw; }
        }, callerToken);
    }

    internal void RequireIndependentShutdown()
    {
        if (current.Value?.IsActiveFor(this) == true)
            throw new InvalidOperationException("A Sent-check callback cannot close its own owner.");
    }

    public Task CloseAsync()
    {
        RequireIndependentShutdown();
        lock (gate)
        {
            closed = true;
            return close ??= JoinClosedAsync(flight);
        }
    }

    private static async Task JoinClosedAsync(CatchUpFlight? actual)
    {
        if (actual is null) return;
        await actual.Start.Task.ConfigureAwait(false);
        if (actual.Full is { } full)
        {
            try { await full.ConfigureAwait(false); }
            catch (OperationCanceledException) when (full.IsCanceled &&
                actual.ExpectedCallerCancellation && actual.SetupFailure is null && !HasGraphReadDebt(actual)) { }
        }
        if (HasGraphReadDebt(actual)) ThrowGraphReadHeld(actual);
        // Full awaits its actual account child before it can retire. Retain the
        // child alias for diagnosis, without reclassifying a joined budget stop.
        if (actual.SetupFailure is { } setup)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(setup).Throw();
    }

    private static bool HasGraphReadDebt(CatchUpFlight actual) =>
        actual.GraphReadRegistrationFailure is not null || actual.LastGraphRead?.HasRetirementDebt == true;

    private static void ThrowGraphReadHeld(CatchUpFlight actual) =>
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(
            actual.FirstGraphReadFailure ?? actual.LastGraphRead?.Failure ??
            actual.GraphReadRegistrationFailure ?? actual.LastGraphRead?.RetirementFailure ??
            new InvalidOperationException("The original Sent lookup retirement is unconfirmed.")).Throw();

    public ValueTask DisposeAsync() => new(CloseAsync());

    private async Task<bool> TryActivateAsync(MailReplyWatchSendRequest pending,
        Func<Task<bool>> accountStillCurrent, CancellationToken token, GraphTrackedSentIdentity? graphIdentity = null)
    {
        var gmailResponse = pending.Legacy?.GmailResponseMessageId ?? pending.Tracked?.GmailResponseMessageId;
        var response = graphIdentity?.RestId ?? gmailResponse;
        if (!IsEnabled || verifier is null || response is null || !await accountStillCurrent()) return false;
        if (pending.CreationIdentity.ProviderKind == MailProviderKind.MicrosoftGraph &&
            (graphIdentity is null || pending.Tracked?.Graph?.ImmutableId != graphIdentity.ImmutableId || commonSent is null)) return false;
        var observed = await ObserveOriginalAsync();
        if (observed.Kind == ProviderObservedSentKind.Ambiguous)
            return await accountStillCurrent() &&
                await reminders.MarkPendingSentManualReviewAsync(pending, token);
        if (observed.Kind != ProviderObservedSentKind.UniqueComplete ||
            observed.Source is not { } original || observed.RawPointerWitness is not { } pointer ||
            observed.RawSha256 is not { } rawSha) return false;
        if (!await accountStillCurrent()) return false;
        var parsed = await SelectedMessageMimeSecurityReader.ObserveReplyHeadersAsync(query,
            original.AccountId, original.MessageId, original.MessageLocalIncarnationToken,
            pointer, token);
        var operationIdentity = ProviderOperationIdentity.FromQueueOperation(pending.OperationId);
        if (!await accountStillCurrent()) return false;
        if (parsed is null || parsed.RawSha256 != rawSha ||
            parsed.ClientOperationId != operationIdentity ||
            parsed.ReplyHeaders.MessageId != (graphIdentity?.InternetMessageId ?? ProviderOperationIdentity.ToMessageId(operationIdentity)))
            return await accountStillCurrent() &&
                await reminders.MarkPendingSentManualReviewAsync(pending, token);
        MailReplyWatchSource source;
        try { source = MailReplyWatchInput.Capture(original, parsed, DateTimeOffset.UtcNow); }
        catch (ArgumentException)
        {
            return await accountStillCurrent() &&
                await reminders.MarkPendingSentManualReviewAsync(pending, token);
        }

        async Task<bool> OriginalStillCurrent()
        {
            if (!IsEnabled || !await accountStillCurrent()) return false;
            var fresh = await ObserveOriginalAsync();
            return await accountStillCurrent() &&
                fresh.Kind == ProviderObservedSentKind.UniqueComplete &&
                fresh.Source == original && fresh.RawPointerWitness == pointer &&
                fresh.RawSha256 == rawSha;
        }
        async Task<ProviderObservedSentReceipt> ObserveOriginalAsync()
        {
            if (commonSent is not null)
                return await commonSent.ObserveUniqueCompleteSentAsync(pending.OperationId,
                    pending.CreationIdentity, response, token);
            if (observedSent is null || pending.CreationIdentity.ProviderKind != MailProviderKind.Gmail)
                throw new InvalidOperationException("The original local Sent observer is unavailable.");
            var old = await observedSent.ObserveUniqueCompleteGmailSentAsync(pending.OperationId,
                pending.CreationIdentity, response, token);
            return new((ProviderObservedSentKind)old.Kind, old.Source, old.RawPointerWitness,
                old.RawSha256, old.AccountName, old.Subject);
        }
        var mutation = new MailReplyWatchMutationObservation();
        var result = await reminders.ActivateObservedSentWatchAsync(pending, source,
            observed.AccountName ?? string.Empty, observed.Subject ?? string.Empty,
            verifier, OriginalStillCurrent, mutation, token);
        return result.Written;
    }
}
