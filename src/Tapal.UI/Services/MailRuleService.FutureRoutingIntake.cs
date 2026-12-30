// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed partial class MailRuleService
{
    // Nonauthority scheduling coordinates only. Never evict unresolved requests
    // or physical debt to make room. The ledger's actual limits remain separate.
    private readonly object futureIntakeGate = new();
    private readonly Dictionary<string, FutureIntakeAccount> futureIntakeAccounts = new(StringComparer.Ordinal);
    private int futureIntakeScanPositions;

    private sealed class FutureIntakeAccount(IMailFutureRoutingLedgerStore store)
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal readonly IMailFutureRoutingLedgerStore Store = store;
        internal readonly Dictionary<string, uint> AfterUid = new(StringComparer.Ordinal);
        internal int ActivationOffset;
        internal int MatchingOffset;
        internal string? OutstandingExecutionId;
        internal MailFutureRuleExecutionReadRequest? OutstandingExecution;
        internal MailFutureRoutingPageRequest? Outstanding;
        internal Exception? FirstFailure;
        internal bool ReconciliationAttempted;
        internal MailFutureRoutingIntakeObservation Observation = new(MailFutureRoutingIntakeDisposition.Unavailable);
    }

    internal MailFutureRoutingIntakeObservation? ObserveFutureRoutingIntake(string accountId)
    {
        lock (futureIntakeGate)
            return futureIntakeAccounts.TryGetValue(accountId, out var state) ? Volatile.Read(ref state.Observation) : null;
    }

    internal async Task<MailFutureRoutingIntakeObservation> RunFutureRoutingIntakeAsync(
        string accountId, AccountConfigurationStore accountOwner, CancellationToken token)
    {
        if (!MailFutureRoutingLedgerStorageFormat.IsSupportedReference(accountId))
            throw new ArgumentException("Choose one current future-intake account.", nameof(accountId));
        if (futureRoutingStoreFactory is null || futureRoutingAccountIssuerFactory is null)
            return new(MailFutureRoutingIntakeDisposition.Unavailable);
        var store = futureRoutingStoreFactory();
        var issuer = futureRoutingAccountIssuerFactory();
        if (!ReferenceEquals(issuer, accountOwner))
            return new(MailFutureRoutingIntakeDisposition.Unavailable);
        FutureIntakeAccount state;
        lock (futureIntakeGate)
        {
            if (!futureIntakeAccounts.TryGetValue(accountId, out state!))
            {
                // Reserve the complete bounded state BEFORE any file/provider/SQL entry.
                if (futureIntakeAccounts.Count >= MailFutureRoutingLedgerLimits.MaximumActivations)
                    return new(MailFutureRoutingIntakeDisposition.CapacityHeld);
                state = new FutureIntakeAccount(store);
                futureIntakeAccounts.Add(accountId, state);
            }
        }
        await state.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(state.Store, store))
                return SetFutureIntakeObservation(state, new(MailFutureRoutingIntakeDisposition.SourceHeld, state.Outstanding));
            if (state.FirstFailure is not null)
            {
                // A latest-receipt read can establish SQL acknowledgement only.
                // It cannot forgive the original raw failure/physical cleanup debt.
                if (state.Outstanding is { } outstanding && !state.ReconciliationAttempted)
                {
                    state.ReconciliationAttempted = true;
                    var read = await store.ReadFutureRoutingActivationsAsync(new(accountId, outstanding.ActivationId),
                        new(0, 1), token).ConfigureAwait(false);
                    var reconciledActual = read.Rows.Items.SingleOrDefault();
                    var exact = reconciledActual is { PageCommittedRevision: { } committed } &&
                        read.DatabaseEpoch == outstanding.ExpectedDatabaseEpoch &&
                        reconciledActual.SourceDatabaseEpoch == outstanding.ExpectedDatabaseEpoch &&
                        reconciledActual.PageId == outstanding.PageId &&
                        reconciledActual.PageRequestSha256 == MailFutureRoutingLedgerStorageFormat.CreatePageRequestFingerprint(outstanding) &&
                        reconciledActual.PageExpectedRevision == outstanding.ExpectedRevision &&
                        committed == checked(outstanding.ExpectedRevision + 1) && reconciledActual.Revision >= committed;
                    return SetFutureIntakeObservation(state, state.Observation with { ExactLatestReceiptObserved = exact });
                }
                return state.Observation;
            }

            SetFutureIntakeObservation(state, new(MailFutureRoutingIntakeDisposition.Unavailable));
            // A page's entire enclosing profile/account/file operation settles
            // BEFORE a separately admitted NoMatch operation may start.
            var page = await RunFutureIntakePhaseAsync(state, accountId, accountOwner, issuer, null, token).ConfigureAwait(false);
            if (page.Ledger is null)
                return SetFutureIntakeObservation(state, new(page.Disposition, state.Outstanding));
            var knownPage = page.Ledger;
            state.Outstanding = null; // Only the actual fully settled call delivered this result.
            var observation = SetFutureIntakeObservation(state, new(
                knownPage.Disposition == MailFutureRoutingMutationDisposition.CapacityHeld
                    ? MailFutureRoutingIntakeDisposition.CapacityHeld : MailFutureRoutingIntakeDisposition.PageObserved,
                DeliveredPage: SummarizeFutureIntakeLeg(knownPage)));
            if (knownPage.Disposition is not (MailFutureRoutingMutationDisposition.PageAcknowledged or
                    MailFutureRoutingMutationDisposition.NoNewPage or MailFutureRoutingMutationDisposition.CapacityHeld) ||
                knownPage.Activation is not { } activation)
                return observation;
            // CapacityHeld is an original pre-write refusal, not an uncertain
            // commit. NoNewPage is a genuine current provider observation.
            var noMatch = await RunFutureIntakePhaseAsync(state, accountId, accountOwner, issuer, activation.Id, token)
                .ConfigureAwait(false);
            if (noMatch.Ledger is not { } terminal)
                return SetFutureIntakeObservation(state, observation with { Disposition = noMatch.Disposition });
            if (terminal.Disposition == MailFutureRoutingMutationDisposition.TerminalWorkAcknowledged)
            {
                if (terminal.TerminalReachedEnd) state.AfterUid[activation.Id] = 0;
                else if (terminal.TerminalLastExaminedUid is { } last) state.AfterUid[activation.Id] = last;
            }
            observation=SetFutureIntakeObservation(state, observation with
                { Disposition = MailFutureRoutingIntakeDisposition.NoMatchLegObserved, DeliveredNoMatch = SummarizeFutureIntakeLeg(terminal) });
            var matching=await RunFutureIntakePhaseAsync(state,accountId,accountOwner,issuer,state.OutstandingExecution?.ActivationId??activation.Id,token,matching:true).ConfigureAwait(false);
            // Release request custody only after the ENTIRE original phase
            // (profile/file/account/provider/SQL and cleanup) returned, and only
            // for known pre-entry or an actually delivered provider terminal leg.
            if(matching.Execution?.Disposition==MailFutureRuleExecutionDisposition.NotEntered || matching.Replay is {Processed:1,Succeeded:1,Failed:0})
            {state.OutstandingExecution=null;state.OutstandingExecutionId=null;}
            return SetFutureIntakeObservation(state,observation with
            {
                DeliveredMatching=matching.Execution is not { } actual ? null : new(actual.ExecutionId,actual.Disposition,
                    actual.LocalResult?.Disposition,matching.Replay?.Processed,matching.Replay?.Succeeded,matching.Replay?.Failed),
                OutstandingExecutionId=state.OutstandingExecutionId
            });
        }
        finally { state.Gate.Release(); }
    }

    // Only called AFTER the actual original operation fully returned. This
    // projection is inert diagnostic DATA; it cannot certify an undelivered ACK.
    private static MailFutureRoutingIntakeLeg SummarizeFutureIntakeLeg(MailFutureRoutingMutationResult result) =>
        new(result.Disposition, result.Activation?.Id, result.Activation?.Revision,
            result.ObservedPositiveUids, result.RetiredWorkRows, result.Capacity, result.RequiredCapacity,
            result.TerminalExaminedRows, result.TerminalLastExaminedUid, result.TerminalReachedEnd);

    private static MailFutureRoutingIntakeObservation SetFutureIntakeObservation(
        FutureIntakeAccount state, MailFutureRoutingIntakeObservation observation)
    { Volatile.Write(ref state.Observation, observation); return observation; }

    private sealed record FutureIntakePhase(MailFutureRoutingIntakeDisposition Disposition,
        MailFutureRoutingMutationResult? Ledger = null,MailFutureRuleExecutionResult? Execution=null,
        ProviderOperationReplaySummary? Replay=null);

    private async Task<FutureIntakePhase> RunFutureIntakePhaseAsync(FutureIntakeAccount state, string accountId,
        AccountConfigurationStore accountOwner, IRetainedMailFutureRoutingObservationIssuer issuer,
        string? terminalActivationId, CancellationToken token,bool matching=false)
    {
        FutureIntakePhase? result = null;
        // Four physical cleanup observations at most: account, file, profile
        // drain and profile disposal. Allocation precedes physical/callback entry.
        var cleanup = new List<Exception>(4);
        var settlement = new ProfileDocumentMutationOwnership.MutationSettlement();
        Exception? producerFailure = null;
        try
        {
            var actual = ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this,
                () => Task.Run(async () => result = await RunFutureIntakeFileCoreAsync(state, accountId,
                    accountOwner, issuer, terminalActivationId, cleanup, token,matching).ConfigureAwait(false), token),
                token, settlement);
            await actual.ConfigureAwait(false); // Full unwrapped operation, including original retirement.
        }
        catch (Exception rawFirst)
        {
            producerFailure = settlement.BodyFailure;
            if (settlement.DrainFailure is { } drain) cleanup.Add(drain);
            if (settlement.DisposeFailure is { } dispose) cleanup.Add(dispose);
            state.FirstFailure ??= rawFirst;
            SetFutureIntakeObservation(state, new(MailFutureRoutingIntakeDisposition.OutcomeOrCleanupHeld,
                state.Outstanding, state.Observation.DeliveredPage, state.Observation.DeliveredNoMatch,
                FirstFailure: state.FirstFailure, CleanupFailures: Array.AsReadOnly(cleanup.ToArray()))
                { ProducerFailure = producerFailure,OutstandingExecutionId=state.OutstandingExecutionId,
                    DeliveredMatching=state.Observation.DeliveredMatching });
            // Keep the actual original FIRST. A typed inner ACK/cleanup wrapper
            // may have been replaced by the original physical owner; do not infer ACK.
            ExceptionDispatchInfo.Capture(rawFirst).Throw();
            throw;
        }
        return result ?? throw new InvalidOperationException("The original intake phase returned no observation.");
    }

    private async Task<FutureIntakePhase> RunFutureIntakeFileCoreAsync(FutureIntakeAccount state, string accountId,
        AccountConfigurationStore accountOwner, IRetainedMailFutureRoutingObservationIssuer issuer,
        string? terminalActivationId, List<Exception> cleanup, CancellationToken token,bool matching=false)
    {
        MailRuleDocumentLease? file = null;
        MailRuleDocumentAdmission? admission = null;
        IQueueCreationIdentityAdmission? account = null;
        Exception? first = null;
        FutureIntakePhase? result = null;
        try
        {
            // SAME original file -> fresh genuine account writer -> provider full
            // retirement -> Data. No ordinary sync writer is reacquired recursively.
            file = await MailRuleDocumentLease.AcquireAsync(DefaultRulesPath, token, this).ConfigureAwait(false);
            var exactFile = file;
            result = await exactFile.RunRetainedAsync(async () =>
            {
                var current = await ReadFutureFileUnderLeaseAsync(token).ConfigureAwait(false);
                // The worker never creates/upgrades/enables an absent or legacy definition.
                if (current is null || current.SchemaVersion != CurrentSchemaVersion)
                    return new FutureIntakePhase(MailFutureRoutingIntakeDisposition.DefinitionHeld);
                var snapshot = CaptureRuleAdmissionSnapshot(current);
                admission = new MailRuleDocumentAdmission(this, snapshot, exactFile);
                var observed = await state.Store.ReadFutureRoutingActivationsAsync(new(accountId, terminalActivationId),
                    new(terminalActivationId is null ? state.ActivationOffset : 0,
                        terminalActivationId is null ? MailFutureRoutingLedgerLimits.MaximumPageSize : 1), token).ConfigureAwait(false);
                if (observed.Rows.Total > MailFutureRoutingLedgerLimits.MaximumActivations)
                    return new FutureIntakePhase(MailFutureRoutingIntakeDisposition.CapacityHeld);
                MailFutureRoutingActivation? activation = null;
                if (terminalActivationId is not null) activation = observed.Rows.Items.SingleOrDefault();
                else
                {
                    // Choose at most ONE Active row from this bounded page, then
                    // check its real definition. A held first row does not pin rotation.
                    for (var i = 0; i < observed.Rows.Items.Count; i++)
                    {
                        var item = observed.Rows.Items[i];
                        if (item.Phase != MailFutureRoutingPhase.Active) continue;
                        activation = item;
                        state.ActivationOffset = checked(state.ActivationOffset + i + 1);
                        break;
                    }
                    if (activation is null) state.ActivationOffset = checked(state.ActivationOffset + observed.Rows.Items.Count);
                    if (state.ActivationOffset >= observed.Rows.Total || observed.Rows.Items.Count == 0)
                        state.ActivationOffset = 0;
                }
                if (activation is null || activation.Phase != MailFutureRoutingPhase.Active)
                    return new FutureIntakePhase(MailFutureRoutingIntakeDisposition.NoEligibleActivation);
                if (activation.OwnerAccountId != accountId || activation.Scope.AccountId != accountId ||
                    activation.SourceDatabaseEpoch != observed.DatabaseEpoch)
                    return new FutureIntakePhase(MailFutureRoutingIntakeDisposition.SourceHeld);
                var rules = snapshot.Rules.Where(rule => rule.Id == activation.RuleId).Take(2).ToArray();
                if (rules.Length != 1 || !rules[0].IsEnabled || !FutureOperationalDefinitionMatches(rules[0], activation))
                    return new FutureIntakePhase(MailFutureRoutingIntakeDisposition.DefinitionHeld);
                lock (futureIntakeGate)
                {
                    if (!state.AfterUid.ContainsKey(activation.Id))
                    {
                        if (futureIntakeScanPositions >= MailFutureRoutingLedgerLimits.MaximumActivations)
                            return new FutureIntakePhase(MailFutureRoutingIntakeDisposition.CapacityHeld);
                        state.AfterUid.Add(activation.Id, 0);
                        futureIntakeScanPositions++;
                    }
                }
                var selected = await issuer.CaptureCurrentSelectionAsync(accountId, token).ConfigureAwait(false);
                account = await issuer.AcquireSameSelectedAdmissionAsync(selected, token).ConfigureAwait(false);
                if (account.Identity.ProviderKind != MailProviderKind.ImapSmtp ||
                    account.Identity.AccountId != activation.Scope.AccountId ||
                    account.Identity.AccountIncarnationId != activation.Scope.AccountIncarnationId)
                    return new FutureIntakePhase(MailFutureRoutingIntakeDisposition.SourceHeld);
                // Verify actual configuration under THAT retained writer too.
                var configured = (await accountOwner.ListAsync(token).ConfigureAwait(false))
                    .Where(value => value.AccountId == accountId).Take(2).ToArray();
                if (configured.Length != 1 || configured[0].PendingRemoval is not null ||
                    AccountConfigurationStore.IsConnectionVerificationHeld(configured[0]) ||
                    !(configured[0].SyncPolicy?.IsEnabled ?? true) ||
                    configured[0].AccountIncarnationId != activation.Scope.AccountIncarnationId)
                    return new FutureIntakePhase(MailFutureRoutingIntakeDisposition.AccountHeld);
                if(matching)
                {
                    // One bounded window, then ONE selected positive UID. Counts
                    // cover the original relation; no executable truncated roster.
                    var work=await state.Store.ReadFutureRoutingWorkAsync(new(activation.Id),
                        new(state.MatchingOffset,MailFutureRoutingLedgerLimits.MaximumPageSize),token).ConfigureAwait(false);
                    if(work.DatabaseEpoch!=observed.DatabaseEpoch)return new FutureIntakePhase(MailFutureRoutingIntakeDisposition.SourceHeld);
                    MailFutureRoutingWork? selectedWork=null;
                    for(var i=0;i<work.Rows.Items.Count;i++)
                    {
                        var value=work.Rows.Items[i];
                        if(value.State is not (MailFutureRoutingWorkState.PendingProof or MailFutureRoutingWorkState.SourceHeld or MailFutureRoutingWorkState.ExecutionLinked))continue;
                        selectedWork=value;state.MatchingOffset=checked(state.MatchingOffset+i+1);break;
                    }
                    if(selectedWork is null)state.MatchingOffset=checked(state.MatchingOffset+work.Rows.Items.Count);
                    if(state.MatchingOffset>=work.Rows.Total || work.Rows.Items.Count==0)state.MatchingOffset=0;
                    if(selectedWork is null)return new FutureIntakePhase(MailFutureRoutingIntakeDisposition.NoEligibleActivation);
                    if(state.OutstandingExecution is null)
                    {
                        state.OutstandingExecutionId=selectedWork.ExecutionId??Guid.NewGuid().ToString("N");
                        state.OutstandingExecution=new(activation.Id,selectedWork.ObservedUid,activation.Revision,selectedWork.Revision,
                            observed.DatabaseEpoch,snapshot.Generation,snapshot.Fingerprint);
                    }
                    // Exact immutable request/ID is retained before original
                    // native Prepared, SQL reservation, marker or provider entry.
                    var actual=await state.Store.ExecuteFutureRuleAsync(state.OutstandingExecutionId!,state.OutstandingExecution,
                        admission,account,token).ConfigureAwait(false);
                    state.OutstandingExecutionId=actual.ExecutionId;
                    SetFutureIntakeObservation(state,state.Observation with{OutstandingExecutionId=actual.ExecutionId,
                        DeliveredMatching=new(actual.ExecutionId,actual.Disposition,actual.LocalResult?.Disposition,null,null,null)});
                    ProviderOperationReplaySummary? replay=null;
                    if(actual.Disposition is MailFutureRuleExecutionDisposition.OriginalAcknowledgedLocal or MailFutureRuleExecutionDisposition.ExistingOriginal)
                        replay=await accountOwner.ReplayFutureOriginalUnderAdmissionAsync(account,admission,actual.ExecutionId,token).ConfigureAwait(false);
                    // Only the delivered full original calls reached here. Raw
                    // FIRST/physical failure retains the exact outstanding ID.
                    if(replay is not null)SetFutureIntakeObservation(state,state.Observation with{DeliveredMatching=
                        new(actual.ExecutionId,actual.Disposition,actual.LocalResult?.Disposition,replay.Processed,replay.Succeeded,replay.Failed)});
                    return new FutureIntakePhase(MailFutureRoutingIntakeDisposition.PageObserved,Execution:actual,Replay:replay);
                }
                MailFutureRoutingMutationResult ledger;
                if (terminalActivationId is null)
                {
                    if (state.Outstanding is not null)
                        return new FutureIntakePhase(MailFutureRoutingIntakeDisposition.OutcomeOrCleanupHeld);
                    // The exact complete request is retained BEFORE actual store entry.
                    state.Outstanding = new(activation.Id, activation.Revision, Guid.NewGuid().ToString("N"),
                        snapshot.Generation, snapshot.Fingerprint, observed.DatabaseEpoch);
                    ledger = await state.Store.CommitFutureRoutingPageAsync(state.Outstanding, admission, account, token)
                        .ConfigureAwait(false);
                }
                else
                {
                    // Fresh current revision/file/epoch for the independent pressure
                    // leg; never rewrite/replay an older outstanding page request.
                    var terminal = new MailFutureRoutingTerminalRequest(activation.Id, activation.Revision,
                        MailFutureRoutingLedgerLimits.MaximumPageSize, snapshot.Generation, snapshot.Fingerprint,
                        observed.DatabaseEpoch) { AfterUid = state.AfterUid[activation.Id] };
                    ledger = await state.Store.RetireFutureRoutingTerminalWorkAsync(terminal, admission, account, token)
                        .ConfigureAwait(false);
                }
                return new FutureIntakePhase(MailFutureRoutingIntakeDisposition.PageObserved, ledger);
            }, token).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; file?.RecordBodyFailure(error); }
        finally
        {
            if (account is not null)
                try { await account.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { cleanup.Add(error); first ??= error; }
            // One owner for the SAME descriptor. Keep it until all actual Data and
            // provider operations have completed, including physical settlement.
            try
            {
                if (admission is not null) await admission.DisposeAsync().ConfigureAwait(false);
                else if (file is not null) await file.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error) { cleanup.Add(error); first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result ?? throw new InvalidOperationException("The original intake file operation returned no result.");
    }
}
