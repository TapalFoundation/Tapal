// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

/// <summary>App-specific supplemental phase on the SAME original coordinator; legacy sync hosts need not implement it.</summary>
public interface IBackgroundFutureRoutingIntake
{
    Task<MailFutureRoutingIntakeObservation> RunFutureRoutingIntakeAsync(
        string accountId, SyncHealth completedOrdinaryHealth, CancellationToken token);
    MailFutureRoutingIntakeObservation? ObserveFutureRoutingIntake(string accountId);
}

public enum MailFutureRoutingIntakeDisposition
{
    Unavailable, AccountHeld, NoEligibleActivation, DefinitionHeld, SourceHeld,
    PageObserved, NoMatchLegObserved, CapacityHeld, OutcomeOrCleanupHeld
}

/// <summary>Small delivered leg DATA. No full Scope/source/message payload is retained by the worker diagnostic.</summary>
public sealed record MailFutureRoutingIntakeLeg(MailFutureRoutingMutationDisposition Disposition,
    string? ActivationId, long? ActivationRevision, int ObservedPositiveUids, int RetiredWorkRows,
    MailFutureRoutingCapacity? Capacity, MailFutureRoutingCapacityNeed? RequiredCapacity,
    int TerminalExaminedRows, uint? TerminalLastExaminedUid, bool TerminalReachedEnd)
{
    public override string ToString() => "Delivered intake leg data; no effect authority.";
}

/// <summary>Separate leg facts, never ordinary sync rollback, worker readiness or matched-mail/effect permission.</summary>
public sealed record MailFutureRoutingIntakeObservation(MailFutureRoutingIntakeDisposition Disposition,
    MailFutureRoutingPageRequest? OutstandingRequest = null,
    MailFutureRoutingIntakeLeg? DeliveredPage = null,
    MailFutureRoutingIntakeLeg? DeliveredNoMatch = null,
    bool ExactLatestReceiptObserved = false,
    Exception? FirstFailure = null,
    IReadOnlyList<Exception>? CleanupFailures = null)
{
    public Exception? ProducerFailure { get; init; }
    public MailFutureRuleExecutionLeg? DeliveredMatching { get; init; }
    public string? OutstandingExecutionId { get; init; }

    public override string ToString() => "Future intake observation; no matched-mail effect acknowledgement.";
}

public sealed record MailFutureRuleExecutionLeg(string ExecutionId,MailFutureRuleExecutionDisposition Disposition,
    RuleOriginalApplyDisposition? LocalDisposition,int? ProviderProcessed,int? ProviderSucceeded,int? ProviderFailed);

public sealed partial class BackgroundSyncCoordinator : IBackgroundFutureRoutingIntake
{
    private readonly Func<MailRuleService>? futureRoutingRules;
    private MailRuleService? intakeRuleService;

    public MailFutureRoutingIntakeObservation? ObserveFutureRoutingIntake(string accountId) =>
        Volatile.Read(ref intakeRuleService)?.ObserveFutureRoutingIntake(accountId);

    public async Task<MailFutureRoutingIntakeObservation> RunFutureRoutingIntakeAsync(
        string accountId, SyncHealth completedOrdinaryHealth, CancellationToken token)
    {
        // Captured process policy also applies to saved automation consumed by
        // this worker; ordinary receiving keeps its original independent path.
        if (!applicationExtent.Availability(TapalAppEffect.Automation).IsAvailable ||
            !applicationExtent.Availability(TapalAppEffect.ProviderMailChanges).IsAvailable)
            return new(MailFutureRoutingIntakeDisposition.Unavailable);
        ArgumentNullException.ThrowIfNull(completedOrdinaryHealth);
        if (!MailFutureRoutingLedgerStorageFormat.IsSupportedReference(accountId))
            throw new ArgumentException("Choose one current configured account.", nameof(accountId));
        if (futureRoutingRules is null) return new(MailFutureRoutingIntakeDisposition.Unavailable);
        // Supplemental work starts only AFTER the entire ordinary loop has settled.
        // Acquire the SAME gate afresh; no original sync writer is still nested here.
        var gate = accountSyncGates.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var configured = (await configurationStore.ListAsync(token).ConfigureAwait(false))
                .Where(value => value.AccountId == accountId).Take(2).ToArray();
            if (configured.Length != 1 || configured[0].PendingRemoval is not null ||
                AccountConfigurationStore.IsConnectionVerificationHeld(configured[0]) ||
                !(configured[0].SyncPolicy?.IsEnabled ?? true) ||
                IsNativeGmail(configured[0]) || IsNativeGraph(configured[0]) ||
                completedOrdinaryHealth.State is not (SyncHealthState.Ready or SyncHealthState.Connected))
                return ObserveFutureRoutingIntake(accountId) is { FirstFailure: not null } debt
                    ? debt : new(MailFutureRoutingIntakeDisposition.AccountHeld);
            // The facade acquires file FIRST and a NEW genuine selected writer SECOND.
            // QuiesceAccountAsync is a drain, never a continuing lease or permission.
            var rules = futureRoutingRules();
            Interlocked.CompareExchange(ref intakeRuleService, rules, null);
            if (!ReferenceEquals(Volatile.Read(ref intakeRuleService), rules))
                return new(MailFutureRoutingIntakeDisposition.Unavailable);
            return await rules.RunFutureRoutingIntakeAsync(accountId, configurationStore, token)
                .ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }
}
