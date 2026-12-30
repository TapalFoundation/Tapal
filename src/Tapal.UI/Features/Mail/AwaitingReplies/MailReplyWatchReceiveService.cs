// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Core.Lifetime;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mime;

namespace Tapal.App.Services;

/// <summary>
/// Positive checks for original provider Inbox commits and bounded local catch-up.
/// Durable product progress stays in the original reminder document; this owner
/// adds no queue, timer, provider fetch, negative-reply or coverage authority.
/// The original provider awaits each complete task; App closes this admission
/// and joins actual tasks before profile/source/provider ownership may close.
/// </summary>
public sealed class MailReplyWatchReceiveService : IProviderReceivedOriginalConsumer, IAsyncDisposable
{
    private readonly IMailQueryService query;
    private readonly MailReminderService reminders;
    private readonly IMailSourceLifetimeVerificationService? verifier;
    private readonly IProviderCommittedOriginalVerificationStore? originalVerifier;
    private readonly TapalApplicationExtent extent;
    private readonly IProviderReplyWatchCatchUpStore? catchUpStore;
    private readonly MailReplyWatchPositiveAlertService? positiveAlerts;
    private readonly MailReminderNotificationScheduler? deadlineScheduler;
    private readonly OperationAdmission admission = new(2);
    private readonly object gate = new();
    private readonly ReceiveAttempt?[] attempts = new ReceiveAttempt?[2];
    private readonly AsyncLocal<InvocationMarker<MailReplyWatchReceiveService>?> current = new();
    private bool closed;
    private Task? close;
    private CatchUpFlight? catchUpFlight;

    private sealed class CatchUpFlight
    {
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? Full;
        internal CancellationTokenSource? Budget;
        internal bool BudgetDisposed, ExpectedCallerCancellation;
        internal Exception? Failure, CleanupFailure;
    }

    public MailReplyWatchReceiveService(IMailQueryService query, ILocalMailStore store,
        MailReminderService reminders, TapalApplicationExtent extent,
        MailReplyWatchPositiveAlertService? positiveAlerts = null,
        MailReminderNotificationScheduler? deadlineScheduler = null)
    {
        if (!ReferenceEquals(query, store))
            throw new ArgumentException("Reply checking requires the same original mail query/store owner.");
        this.query = query; this.reminders = reminders; this.extent = extent;
        this.positiveAlerts = positiveAlerts;
        this.deadlineScheduler = deadlineScheduler;
        verifier = store as IMailSourceLifetimeVerificationService;
        originalVerifier = store as IProviderCommittedOriginalVerificationStore;
        catchUpStore = store as IProviderReplyWatchCatchUpStore;
    }

    public bool IsEnabled => extent.Availability(TapalAppEffect.PersonalInformation).IsAvailable &&
        verifier is not null && originalVerifier is not null;

    private sealed class ReceiveAttempt(ProviderCommittedInboxOriginal? original, int slot,
        IReadOnlySet<string>? excluded = null,
        Func<MailSourceLifetimeClaim, Func<Task<ProviderReplyWatchCheckResult>>, CancellationToken, Task<ProviderReplyWatchCheckResult>>? accountScope = null)
    {
        internal readonly ProviderCommittedInboxOriginal? Original = original;
        internal readonly IReadOnlySet<string>? Excluded = excluded;
        internal readonly Func<MailSourceLifetimeClaim, Func<Task<ProviderReplyWatchCheckResult>>, CancellationToken, Task<ProviderReplyWatchCheckResult>>? AccountScope = accountScope;
        internal readonly MailReplyWatchMutationObservation TurnMutation = new();
        internal MailReplyWatchTurn? Turn;
        internal Task<MailReplyWatchTurn?>? TurnRead;
        internal Task<ProviderReplyWatchCheckResult>? AccountTask;
        internal Task<ProviderReplyWatchCatchUpPage>? PageRead;
        internal Task<MailReplyWatchProgress?>? CursorWrite;
        internal readonly int Slot = slot;
        internal Task<ProviderReplyWatchCheckResult>? Full;
        // One original can match up to eight watched sources. Retain every
        // native return independently; a later held match cannot erase an
        // earlier known device response, even if route cleanup faults.
        internal readonly Task<MailReplyWatchPositiveAlertResult>?[] AlertTasks =
            new Task<MailReplyWatchPositiveAlertResult>?[ProviderReplyWatchCheckResult.MaximumComparedWatches];
        internal readonly MailReplyWatchPositiveAlertResult?[] AlertResults =
            new MailReplyWatchPositiveAlertResult?[ProviderReplyWatchCheckResult.MaximumComparedWatches];
        internal readonly MailReplyWatchNativeOutcome[] AlertNativeOutcomes =
            new MailReplyWatchNativeOutcome[ProviderReplyWatchCheckResult.MaximumComparedWatches];
        internal readonly Task<ReplyWatchDeadlineReconciliation>?[] DeadlineReconciliations =
            new Task<ReplyWatchDeadlineReconciliation>?[ProviderReplyWatchCheckResult.MaximumComparedWatches];
        internal readonly ReplyWatchDeadlineReconciliationObservation?[] DeadlineObservations =
            new ReplyWatchDeadlineReconciliationObservation?[ProviderReplyWatchCheckResult.MaximumComparedWatches];
        internal Task<SelectedMessageMimeSecurityReceipt?>? IncomingRead;
        internal Task<SelectedMessageMimeSecurityReceipt?>? WatchedRead;
        internal Task<IReadOnlyList<MailReplyWatch>>? DocumentRead;
        internal CancellationTokenSource? Deadline;
        internal bool DeadlineDisposeReturned;
        internal readonly MailReplyWatchMatchAttempt?[] Matches = new MailReplyWatchMatchAttempt?[ProviderReplyWatchCheckResult.MaximumComparedWatches];
        internal int Reads, Compared, Observed;
        internal Exception? SetupFailure, Failure, CleanupFailure;
        internal bool HasUnsettledPublication => Unsettled(TurnMutation) ||
            Matches.Any(match => match is not null && (Unsettled(match.Mutation) ||
                match.ProgressMutation is { } progress && Unsettled(progress)));
        internal bool ManagedDocumentsReturned => Returned(TurnMutation) &&
            Matches.All(match => match is null || Returned(match.Mutation) &&
                (match.ProgressMutation is null || Returned(match.ProgressMutation)));
        private static bool Returned(MailReplyWatchMutationObservation mutation) =>
            mutation.RetirementFailure is null && mutation.ReportingFailure is null &&
            (mutation.ProfileSettlement.ActualWriter is null || mutation.ProfileSettlement.ManagedWriterRetirementConfirmed);
        private static bool Unsettled(MailReplyWatchMutationObservation mutation) =>
            mutation.Publications.Any(publication => publication.WriteEntered) &&
            (!mutation.ProfileSettlement.ManagedWriterRetirementConfirmed &&
             !mutation.ProfileSettlement.KnownOrdinaryUnbound ||
             mutation.Publications.Any(publication => publication.WriteEntered &&
                 (!publication.WriteReturned ||
                  (publication.Purpose is MailReplyWatchPublicationPurpose.ReplyWatches or
                      MailReplyWatchPublicationPurpose.ReplyWatchProgress) && !publication.ReadbackReturned)));
    }

    // Both live and bounded catch-up use this same original Full-task child.
    // Its fixed match slot retains the native return before a later receipt or
    // route-retirement fault can prevent the result task from returning.
    private async Task<bool> AlertReturnedPositiveAsync(ReceiveAttempt attempt,
        ProviderCommittedInboxOriginal original, MailReplyWatch positive, int matchSlot,
        CancellationToken token)
    {
        var held = false;
        Exception? first = null;
        try
        {
            if (positiveAlerts is not null)
            {
                attempt.AlertTasks[matchSlot] = positiveAlerts.TryShowReturnedPositiveAsync(original, positive,
                    outcome => attempt.AlertNativeOutcomes[matchSlot] = outcome, token);
                var result = await attempt.AlertTasks[matchSlot]!.ConfigureAwait(false);
                attempt.AlertResults[matchSlot] = result;
                if (result.ReceiptFailure is { } receiptFailure)
                    attempt.CleanupFailure ??= receiptFailure;
                held = result.NativeOutcome != MailReplyWatchNativeOutcome.Accepted || !result.ReceiptConfirmed;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { first = error; held = true; }
        try
        {
            if (deadlineScheduler is not null)
            {
                // The positive Doc24 write has fully returned. Attempt the
                // independent old-deadline cancellation even when the
                // immediate alert failed, retaining both original children.
                var observation = new ReplyWatchDeadlineReconciliationObservation();
                attempt.DeadlineObservations[matchSlot] = observation;
                attempt.DeadlineReconciliations[matchSlot] = deadlineScheduler
                    .ReconcileReplyWatchDeadlinesAsync(observation, token);
                observation.Full = attempt.DeadlineReconciliations[matchSlot];
                var deadlines = await attempt.DeadlineReconciliations[matchSlot]!.ConfigureAwait(false);
                held |= !deadlines.Reconciled;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { if (first is null) first = error; else attempt.CleanupFailure ??= error; held = true; }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        return held;
    }

    public Task<ProviderReplyWatchCheckResult> ConsumeAsync(
        ProviderCommittedInboxOriginal original, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(original);
        return StartAttempt(original,null,null,cancellationToken,out _);
    }

    internal Task CatchUpAsync(
        Func<MailSourceLifetimeClaim, Func<Task<ProviderReplyWatchCheckResult>>, CancellationToken, Task<ProviderReplyWatchCheckResult>> runUnderOriginalAccount,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runUnderOriginalAccount);
        if (!IsEnabled || catchUpStore is null) return Task.CompletedTask;
        var flight=new CatchUpFlight();
        lock (gate)
        {
            // Observe terminal completion outside the flight body before replacing
            // its actual task alias; independent Close must always be able to join it.
            if (catchUpFlight is { } previous && previous.Full is { IsCompleted: true } full &&
                previous.Failure is null && previous.CleanupFailure is null && previous.BudgetDisposed &&
                (full.IsCompletedSuccessfully || full.IsCanceled && previous.ExpectedCallerCancellation))
                catchUpFlight=null;
            if (closed || catchUpFlight is not null) return Task.CompletedTask;
            catchUpFlight=flight;
        }
        try
        {
            var actual=RunCatchUpFlightAsync(flight,runUnderOriginalAccount,cancellationToken);
            flight.Full=actual;
            return actual;
        }
        catch (Exception setup) { flight.Failure=setup; throw; }
        finally { flight.Start.TrySetResult(); }
    }

    private async Task RunCatchUpFlightAsync(CatchUpFlight flight,
        Func<MailSourceLifetimeClaim, Func<Task<ProviderReplyWatchCheckResult>>, CancellationToken, Task<ProviderReplyWatchCheckResult>> runUnderOriginalAccount,
        CancellationToken callerToken)
    {
        await flight.Start.Task.ConfigureAwait(false);
        var prior=current.Value; var invocation=new InvocationMarker<MailReplyWatchReceiveService>(this);
        current.Value=invocation;
        Exception? first=null;
        try
        {
            flight.Budget=CancellationTokenSource.CreateLinkedTokenSource(callerToken);
            flight.Budget.CancelAfter(TimeSpan.FromSeconds(ProviderReplyWatchCheckResult.MaximumSeconds));
            var visited=new HashSet<string>(StringComparer.Ordinal);
            for (var turn=0;turn<8;turn++)
            {
                RequireCaller();
                if (flight.Budget.IsCancellationRequested) break;
                var actual=StartAttempt(null,visited.ToHashSet(StringComparer.Ordinal),runUnderOriginalAccount,
                    flight.Budget.Token,out var attempt);
                await actual.ConfigureAwait(false); // Includes all actual children and cleanup after timeout request.
                RequireCaller(); // The child may normally return Incomplete after joining a cancelled last turn.
                if (attempt?.Turn is not { } selected || !visited.Add(selected.Watch.Id)) break;
            }
        }
        catch (OperationCanceledException) when (flight.Budget?.IsCancellationRequested==true && !callerToken.IsCancellationRequested)
        { /* Own overall budget stops intake; the original awaited turn has settled. */ }
        catch (Exception error)
        {
            first=error;
            if (error is not OperationCanceledException cancelled || !flight.ExpectedCallerCancellation ||
                cancelled.CancellationToken != callerToken || !callerToken.IsCancellationRequested)
                flight.Failure=error;
        }
        finally
        {
            try { flight.Budget?.Dispose(); flight.BudgetDisposed=true; }
            catch (Exception cleanup) { flight.CleanupFailure=cleanup; first ??= cleanup; }
            invocation.End(); current.Value=prior;
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        RequireCaller();

        void RequireCaller()
        {
            if (!callerToken.IsCancellationRequested) return;
            flight.ExpectedCallerCancellation=true;
            callerToken.ThrowIfCancellationRequested();
        }
    }

    private Task<ProviderReplyWatchCheckResult> StartAttempt(ProviderCommittedInboxOriginal? original,
        IReadOnlySet<string>? excluded,
        Func<MailSourceLifetimeClaim, Func<Task<ProviderReplyWatchCheckResult>>, CancellationToken, Task<ProviderReplyWatchCheckResult>>? accountScope,
        CancellationToken cancellationToken, out ReceiveAttempt? retained)
    {
        retained = null;
        if (!IsEnabled)
            return Task.FromResult(new ProviderReplyWatchCheckResult(ProviderReplyWatchCheckKind.Held, 0, 0));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        OperationAdmission.Reservation reservation;
        ReceiveAttempt attempt;
        lock (gate)
        {
            // At most two original candidates are retained, including failures.
            // A held publication blocks new automatic work instead of replaying it.
            if (closed || attempts.Any(value => value?.Failure is not null ||
                    value?.SetupFailure is not null || value?.CleanupFailure is not null))
                return Task.FromResult(new ProviderReplyWatchCheckResult(ProviderReplyWatchCheckKind.Held, 0, 0));
            var slot = Array.FindIndex(attempts, value => value is null);
            if (slot < 0) return Task.FromResult(new ProviderReplyWatchCheckResult(ProviderReplyWatchCheckKind.Held, 0, 0));
            attempt = new ReceiveAttempt(original, slot, excluded, accountScope); // Allocate before reserving an actual-task slot.
            if (!admission.TryReserve(out reservation!))
                return Task.FromResult(new ProviderReplyWatchCheckResult(ProviderReplyWatchCheckKind.Held, 0, 0));
            attempts[slot] = attempt;
            retained = attempt;
        }
        Task<ProviderReplyWatchCheckResult> actual;
        try
        {
            actual = RunAsync(start.Task, attempt, cancellationToken);
            attempt.Full = actual;
            try { reservation.Bind(actual); }
            catch (Exception setup)
            {
                attempt.SetupFailure = setup;
                // Only the exact same original task may retry observer binding.
                try { reservation.Bind(actual); }
                catch (Exception later) { attempt.CleanupFailure = later; }
            }
        }
        catch (Exception setup)
        {
            attempt.SetupFailure = setup;
            try { reservation.AbandonBeforeTask(); }
            catch (Exception cleanup) { attempt.CleanupFailure ??= cleanup; }
            throw;
        }
        finally { start.TrySetResult(); }
        return actual;
    }

    private async Task<ProviderReplyWatchCheckResult> RunAsync(Task start, ReceiveAttempt attempt,
        CancellationToken callerToken)
    {
        await start.ConfigureAwait(false);
        var prior = current.Value;
        var invocation = new InvocationMarker<MailReplyWatchReceiveService>(this);
        current.Value = invocation;
        CancellationTokenSource? deadline = null;
        var result = new ProviderReplyWatchCheckResult(ProviderReplyWatchCheckKind.Held, 0, 0);
        try
        {
            if (attempt.SetupFailure is { } setup) throw setup;
            deadline = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
            attempt.Deadline = deadline;
            deadline.CancelAfter(TimeSpan.FromSeconds(ProviderReplyWatchCheckResult.MaximumSeconds));
            result = attempt.Original is null
                ? await CheckNextWatchTurnAsync(attempt,deadline.Token).ConfigureAwait(false)
                : await CheckOriginalAsync(attempt, deadline.Token).ConfigureAwait(false);
        }
        catch (MailReplyWatchProgressCapacityException) when (
            !attempt.HasUnsettledPublication && attempt.ManagedDocumentsReturned)
        {
            // A known prepublication capacity refusal with actual managed
            // retirement can be reconsidered after entered data changes.
            result = new(ProviderReplyWatchCheckKind.Held,attempt.Compared,attempt.Observed);
        }
        catch (OperationCanceledException) when (
            (callerToken.IsCancellationRequested || deadline?.IsCancellationRequested == true) &&
            !attempt.HasUnsettledPublication)
        {
            // The actual child has returned and all using/finally scopes ran.
            // A deadline request alone never releases a still-running child.
            result = new(ProviderReplyWatchCheckKind.Incomplete, attempt.Compared, attempt.Observed);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            attempt.Failure ??= failure;
            result = new(ProviderReplyWatchCheckKind.Held, attempt.Compared, attempt.Observed);
        }
        catch (Exception fatal)
        {
            attempt.Failure ??= fatal;
            throw;
        }
        finally
        {
            try { attempt.Deadline?.Dispose(); attempt.DeadlineDisposeReturned = true; }
            catch (Exception cleanup) { attempt.CleanupFailure ??= cleanup; }
            invocation.End(); current.Value = prior;
            lock (gate)
                if (attempt.Failure is null && attempt.SetupFailure is null && attempt.CleanupFailure is null &&
                    attempt.DeadlineDisposeReturned && ReferenceEquals(attempts[attempt.Slot], attempt))
                    attempts[attempt.Slot] = null;
        }
        return attempt.CleanupFailure is null ? result :
            new(ProviderReplyWatchCheckKind.Held, attempt.Compared, attempt.Observed);
    }

    private async Task<ProviderReplyWatchCheckResult> CheckOriginalAsync(ReceiveAttempt attempt,
        CancellationToken token)
    {
        var original = attempt.Original!;
        token.ThrowIfCancellationRequested();
        if (!extent.Availability(TapalAppEffect.PersonalInformation).IsAvailable ||
            !MailReplyWatchInput.Claim(original.Source))
            return new(ProviderReplyWatchCheckKind.Held, 0, 0);
        // Reserve the first read before invoking the actual reader. Its sink
        // enforces the 8 MiB ceiling before growth, even if claimed size is stale.
        attempt.Reads = 1;
        attempt.IncomingRead = ReadBoundedOriginalAsync(original.Source, original.RawPointerWitness, token);
        var incoming = await attempt.IncomingRead.ConfigureAwait(false);
        if (incoming is null || incoming.RawSha256 != original.RawSha256 ||
            incoming.RawBytes != original.RawBytes || !incoming.ReplyHeaders.IsKnown)
            return new(ProviderReplyWatchCheckKind.Held, 0, 0);
        attempt.DocumentRead = reminders.ListReplyWatchesAsync(token);
        var watches = await attempt.DocumentRead.ConfigureAwait(false);
        var held = false;
        foreach (var watch in watches)
        {
            token.ThrowIfCancellationRequested();
            if (watch.State != MailReplyWatchState.Waiting ||
                watch.Source.Claim.AccountId != original.Source.AccountId ||
                watch.Source.Claim.AccountIncarnationId != original.Source.AccountIncarnationId ||
                !MayReferToWatch(incoming.ReplyHeaders,watch.Source.InternetMessageId)) continue;
            if (attempt.Compared == ProviderReplyWatchCheckResult.MaximumComparedWatches)
                return new(ProviderReplyWatchCheckKind.Incomplete, attempt.Compared, attempt.Observed);
            var match = new MailReplyWatchMatchAttempt(new MailReplyWatchMutationObservation());
            attempt.Matches[attempt.Compared++] = match; // Retain before any source or mutation entry.
            bool StillAdmitted() => !token.IsCancellationRequested &&
                extent.Availability(TapalAppEffect.PersonalInformation).IsAvailable;
            Task<SelectedMessageMimeSecurityReceipt?> ReadWatched()
            {
                if (attempt.Reads >= ProviderReplyWatchCheckResult.MaximumOriginalReads)
                    throw new InvalidOperationException("The original reply-check read budget was exhausted.");
                attempt.Reads++;
                return ReadBoundedOriginalAsync(watch.Source.Claim, watch.Source.RawPointerWitness, token);
            }
            async Task<bool> AdmitOriginalAsync()
            {
                if (!StillAdmitted()) return false;
                var actual = originalVerifier!.VerifyReceivedReplyOriginalsAsync(original,
                    watch.Source.Claim, watch.Source.RawPointerWitness, token);
                return await actual.ConfigureAwait(false) && StillAdmitted();
            }
            // Reuse the SAME actually returned incoming read task; it carries
            // bounded immutable parser facts, not a fabricated completed read.
            match.FullTask = MailReplyWatchMatcher.MatchAsync(reminders, watch,
                original.Source, original.RawPointerWitness, verifier!, ReadWatched,
                () => attempt.IncomingRead!, StillAdmitted, AdmitOriginalAsync, match, token,
                expectedIncomingRawSha256: original.RawSha256,
                publishPositive: observation => reminders.ObserveReceivedReplyAsync(watch,original,observation,
                    verifier!,AdmitOriginalAsync,match.Mutation,token));
            var matched = await match.FullTask.ConfigureAwait(false);
            if (match.ReturnedWrite is { Written: true, Watch: { } positive })
            {
                attempt.Observed++;
                if (await AlertReturnedPositiveAsync(attempt, original, positive,
                        attempt.Compared - 1, token).ConfigureAwait(false)) held = true;
            }
            else if (matched.Kind is MailReplyWatchMatchKind.SourceHeld or
                     MailReplyWatchMatchKind.ChangedOrLimit or MailReplyWatchMatchKind.Superseded)
                held = true;
        }
        return new(held ? ProviderReplyWatchCheckKind.Held : ProviderReplyWatchCheckKind.CheckedPositiveOnly,
            attempt.Compared, attempt.Observed);

    }

    private static bool MayReferToWatch(MimeReplyHeaderObservation headers,string messageId) =>
        headers.InReplyTo is { } parent ? string.Equals(parent,messageId,StringComparison.Ordinal) :
            headers.References.Any(reference=>string.Equals(reference,messageId,StringComparison.Ordinal));

    private async Task<ProviderReplyWatchCheckResult> CheckNextWatchTurnAsync(ReceiveAttempt attempt,CancellationToken token)
    {
        if (catchUpStore is null || attempt.AccountScope is null || attempt.Excluded is null)
            return new(ProviderReplyWatchCheckKind.Held,0,0);
        attempt.TurnRead=reminders.TakeNextReplyWatchTurnAsync(attempt.Excluded,attempt.TurnMutation,token);
        attempt.Turn=await attempt.TurnRead.ConfigureAwait(false);
        if (attempt.Turn is not { } turn) return new(ProviderReplyWatchCheckKind.CheckedPositiveOnly,0,0);
        if (turn.Progress.WatchVersion!=turn.Watch.Version || turn.Progress.PendingReply is { Applied:false })
            return new(ProviderReplyWatchCheckKind.Held,0,0);
        attempt.AccountTask=attempt.AccountScope(turn.Watch.Source.Claim,
            ()=>CheckWatchTurnUnderAccountAsync(attempt,turn,token),token) ??
            throw new InvalidOperationException("The original local account scope returned no task.");
        return await attempt.AccountTask.ConfigureAwait(false);
    }

    private async Task<ProviderReplyWatchCheckResult> CheckWatchTurnUnderAccountAsync(
        ReceiveAttempt attempt,MailReplyWatchTurn turn,CancellationToken token)
    {
        var watch=turn.Watch; var progress=turn.Progress;
        bool Current()=>!token.IsCancellationRequested && extent.Availability(TapalAppEffect.PersonalInformation).IsAvailable;
        if (!Current()) return new(ProviderReplyWatchCheckKind.Held,0,0);
        attempt.PageRead=catchUpStore!.ReadReplyWatchCatchUpPageAsync(watch.Source.Claim,progress.LastCommitOrder,token);
        var page=await attempt.PageRead.ConfigureAwait(false);
        if (page.HighWater is < 0 or > MailReplyWatchProgressInput.MaximumOrder ||
            page.Originals.Count>ProviderReplyWatchCheckResult.MaximumCandidatesPerProviderInvocation)
            throw new InvalidDataException("The local reply-check page exceeds its bounds.");
        attempt.Reads=1;
        attempt.WatchedRead=ReadBoundedOriginalAsync(watch.Source.Claim,watch.Source.RawPointerWitness,token);
        var sent=await attempt.WatchedRead.ConfigureAwait(false);
        if (!Current() || sent is null || !MailReplyWatchInput.Matches(watch.Source,sent))
            return new(ProviderReplyWatchCheckKind.Held,0,0); // Cursor remains before the original.
        if (page.CursorOutsideHistory || page.Originals.Count==0)
        {
            var mutation=new MailReplyWatchMutationObservation();
            var holder=new MailReplyWatchMatchAttempt(new MailReplyWatchMutationObservation()) { ProgressMutation=mutation };
            attempt.Matches[0]=holder;
            var cursor=page.CursorOutsideHistory ? progress.LastCommitOrder : page.HighWater;
            attempt.CursorWrite=reminders.AdvanceReplyWatchProgressAsync(watch,progress,cursor,
                page.CursorOutsideHistory,page.OrderUnavailable,Current,mutation,token);
            mutation.FullTask=attempt.CursorWrite;
            var returned=await attempt.CursorWrite.ConfigureAwait(false);
            return new(returned is null || page.CursorOutsideHistory || page.OrderUnavailable
                ? ProviderReplyWatchCheckKind.Held : ProviderReplyWatchCheckKind.CheckedPositiveOnly,0,0);
        }
        foreach (var original in page.Originals)
        {
            token.ThrowIfCancellationRequested();
            var match=new MailReplyWatchMatchAttempt(new MailReplyWatchMutationObservation());
            attempt.Matches[attempt.Compared++]=match;
            if (attempt.Reads>=ProviderReplyWatchCheckResult.MaximumOriginalReads)
                return new(ProviderReplyWatchCheckKind.Incomplete,attempt.Compared,attempt.Observed);
            attempt.Reads++;
            attempt.IncomingRead=ReadBoundedOriginalAsync(original.Source,original.RawPointerWitness,token);
            var incoming=await attempt.IncomingRead.ConfigureAwait(false);
            async Task<bool> AdmitPairAsync()
            {
                if (!Current()) return false;
                var actual=originalVerifier!.VerifyReceivedReplyOriginalsAsync(original,
                    watch.Source.Claim,watch.Source.RawPointerWitness,token);
                match.Mutation.AdmissionTasks.Add(actual);
                return await actual.ConfigureAwait(false) && Current();
            }
            var unknown=incoming is null || incoming.RawSha256!=original.RawSha256 ||
                incoming.RawBytes!=original.RawBytes || !incoming.ReplyHeaders.IsKnown;
            if (!unknown && MayReferToWatch(incoming!.ReplyHeaders,watch.Source.InternetMessageId))
            {
                // Both are the SAME actually returned bounded original tasks.
                match.FullTask=MailReplyWatchMatcher.MatchAsync(reminders,watch,original.Source,
                    original.RawPointerWitness,verifier!,()=>attempt.WatchedRead!,()=>attempt.IncomingRead!,
                    Current,AdmitPairAsync,match,token,expectedIncomingRawSha256:original.RawSha256,
                    publishPositive: observation=>reminders.ObserveReceivedReplyAsync(watch,original,observation,
                        verifier!,AdmitPairAsync,match.Mutation,token));
                var matched=await match.FullTask.ConfigureAwait(false);
                if (match.ReturnedWrite is { Written:true })
                {
                    attempt.Observed++;
                    if (match.ReturnedWrite.Watch is { } positive &&
                        await AlertReturnedPositiveAsync(attempt,original,positive,
                            attempt.Compared-1,token).ConfigureAwait(false))
                        return new(ProviderReplyWatchCheckKind.Held,attempt.Compared,attempt.Observed);
                    return new(ProviderReplyWatchCheckKind.CheckedPositiveOnly,attempt.Compared,attempt.Observed);
                }
                if (match.Mutation.Publications.Any(publication=>publication.WriteEntered))
                    return new(ProviderReplyWatchCheckKind.Held,attempt.Compared,attempt.Observed);
                unknown=matched.Kind!=MailReplyWatchMatchKind.Written;
            }
            // An unrelated comparison is not negative evidence. Current exact
            // originals are checked before a plain cursor advance; all other
            // cases require an explicit persisted Unknown/gap or no advance.
            if (!unknown) unknown=!await AdmitPairAsync().ConfigureAwait(false);
            var checkpoint=new MailReplyWatchMutationObservation(); match.ProgressMutation=checkpoint;
            attempt.CursorWrite=reminders.AdvanceReplyWatchProgressAsync(watch,progress,original.CommitOrder,
                unknown,page.OrderUnavailable,Current,checkpoint,token);
            checkpoint.FullTask=attempt.CursorWrite;
            var next=await attempt.CursorWrite.ConfigureAwait(false);
            if (next is null) return new(ProviderReplyWatchCheckKind.Held,attempt.Compared,attempt.Observed);
            progress=next;
        }
        return new(page.HasMore ? ProviderReplyWatchCheckKind.Incomplete :
            progress.FirstUnknownCommitOrder is not null || progress.OrderUnavailable
                ? ProviderReplyWatchCheckKind.Held : ProviderReplyWatchCheckKind.CheckedPositiveOnly,
            attempt.Compared,attempt.Observed);
    }

    private Task<SelectedMessageMimeSecurityReceipt?> ReadBoundedOriginalAsync(
        MailSourceLifetimeClaim source, string pointer, CancellationToken token) =>
        SelectedMessageMimeSecurityReader.ObserveReplyHeadersAsync(query, source.AccountId,
            source.MessageId, source.MessageLocalIncarnationToken, pointer, token,
            maximumRawBytes: ProviderReplyWatchCheckResult.MaximumOriginalRawBytes);

    internal void RequireIndependentShutdown()
    {
        if (current.Value?.IsActiveFor(this) == true)
            throw new InvalidOperationException("An original reply-check callback cannot close its encompassing owner.");
    }

    public Task CloseAsync()
    {
        RequireIndependentShutdown();
        lock (gate)
        {
            closed = true;
            return close ??= JoinClosedAsync(admission.CloseAdmission(),catchUpFlight);
        }
    }

    private async Task JoinClosedAsync(Task actualDrain,CatchUpFlight? flight)
    {
        await actualDrain.ConfigureAwait(false);
        Exception? first = null;
        if (flight is not null) await flight.Start.Task.ConfigureAwait(false);
        if (flight?.Full is { } actualFlight)
            try { await actualFlight.ConfigureAwait(false); }
            catch (OperationCanceledException) when (actualFlight.IsCanceled &&
                flight.ExpectedCallerCancellation && flight.Failure is null &&
                flight.CleanupFailure is null && flight.BudgetDisposed)
            { /* The exact caller cancellation was requested after the actual joined child returned. */ }
            catch (Exception error) { first=error; }
        first ??= flight?.Failure ?? flight?.CleanupFailure;
        ReceiveAttempt? firstAttempt, secondAttempt;
        lock (gate) { firstAttempt = attempts[0]; secondAttempt = attempts[1]; }
        await JoinOriginalAsync(firstAttempt).ConfigureAwait(false);
        await JoinOriginalAsync(secondAttempt).ConfigureAwait(false);
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();

        async Task JoinOriginalAsync(ReceiveAttempt? attempt)
        {
            if (attempt?.Full is { } actual)
                try { await actual.ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
            first ??= attempt?.Failure ?? attempt?.SetupFailure ?? attempt?.CleanupFailure;
        }
    }

    public ValueTask DisposeAsync() => new(CloseAsync());
}
