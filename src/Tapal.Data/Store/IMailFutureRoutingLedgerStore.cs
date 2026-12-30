// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store;

/// <summary>Original future ledger/local-journal transactions. File and native admissions remain mandatory; provider replay has its separate genuine claim owner.</summary>
public interface IMailFutureRoutingLedgerStore
{
    Task<MailFutureRuleExecutionPreparationResult> ReadFutureRuleExecutionPreparationAsync(
        MailFutureRuleExecutionReadRequest request, IRetainedMailRuleDocumentAdmission document,
        IQueueCreationIdentityAdmission account, CancellationToken token) =>
        Task.FromResult(new MailFutureRuleExecutionPreparationResult(MailFutureRuleExecutionPreparationDisposition.Unavailable));
    Task<MailFutureRuleExecutionResult> ExecuteFutureRuleAsync(string executionId,
        MailFutureRuleExecutionReadRequest request, IRetainedMailRuleDocumentAdmission document,
        IQueueCreationIdentityAdmission account, CancellationToken token) =>
        Task.FromResult(new MailFutureRuleExecutionResult(executionId,MailFutureRuleExecutionDisposition.NotEntered,
            PreparationHold:MailFutureRuleExecutionPreparationDisposition.Unavailable));
    Task<MailFutureRoutingObservation<MailFutureRoutingActivation>> ReadFutureRoutingActivationsAsync(
        MailFutureRoutingLedgerQuery query, PageRequest page, CancellationToken cancellationToken);
    Task<MailFutureRoutingObservation<MailFutureRoutingWork>> ReadFutureRoutingWorkAsync(
        MailFutureRoutingWorkQuery query, PageRequest page, CancellationToken cancellationToken);
    Task<MailFutureRoutingMutationResult> PrepareFutureRoutingAsync(MailFutureRoutingPrepareRequest request,
        IRetainedMailRuleDocumentAdmission documentAdmission,IQueueCreationIdentityAdmission accountAdmission,CancellationToken token);
    Task<MailFutureRoutingMutationResult> CommitFutureRoutingPageAsync(MailFutureRoutingPageRequest request,
        IRetainedMailRuleDocumentAdmission documentAdmission,IQueueCreationIdentityAdmission accountAdmission,CancellationToken token);
    Task<MailFutureRoutingMutationResult> RetireFutureRoutingTerminalWorkAsync(MailFutureRoutingTerminalRequest request,
        IRetainedMailRuleDocumentAdmission documentAdmission,IQueueCreationIdentityAdmission accountAdmission,CancellationToken token);
    Task<MailFutureRoutingPreparationReadResult> ReadFutureRoutingPreparationAsync(MailFutureRoutingPreparationReadRequest request,
        IQueueCreationIdentityAdmission selectedAccount,CancellationToken token);
    Task<MailFutureRoutingMutationResult> SettleFutureRoutingPublicationAsync(MailFutureRoutingLifecycleRequest request,
        IRetainedMailFutureRulePublication publication,IRetainedMailRuleDocumentAdmission? documentAdmission,
        IQueueCreationIdentityAdmission? accountAdmission,CancellationToken token);
    Task<MailFutureRoutingMutationResult> PrepareFutureRoutingPublicationAsync(MailFutureRoutingPrepareRequest request,
        IRetainedMailFutureRulePublication preparation,IRetainedMailRuleDocumentAdmission documentAdmission,
        IQueueCreationIdentityAdmission accountAdmission,CancellationToken token);
}
