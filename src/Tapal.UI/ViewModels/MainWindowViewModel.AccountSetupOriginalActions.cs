// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed class OriginalNonSecretSetupAction(AccountSetupOriginalActionKind kind, long ordinal,
        AccountSetupRaw entry, AccountSetupTransportRaw transport, SelectedAccountFlight account)
    {
        internal readonly AccountSetupOriginalActionKind Kind = kind;
        internal readonly long Ordinal = ordinal;
        internal readonly AccountSetupRaw Entry = entry;
        internal readonly AccountSetupTransportRaw Transport = transport;
        internal readonly SelectedAccountFlight Account = account;
        internal readonly AccountSetupActionSettlement Lease = new();
        internal FormRecoverySession<AccountSetupUnfinishedInput>? Session;
        internal FormRecoverySession<AccountSetupUnfinishedInput>.OriginalAction? Frame;
        internal OnboardingOperation? OnboardingOriginal;
        internal Task? FullTask, CoreTask, LowerTask, CompletionObserver, NativeRunner;
        internal Task<NativeMailAttemptResult>? NativeResult;
        internal NativeMailAttemptResult? ActualNativeReturn;
        internal object? ActualLowerReturn;
        internal AccountSetupSubmittedRequest? SubmittedRequest;
        internal Func<bool>? NativeVacationPurposeCurrent; // Actual live source, never serialized or recovered.
        internal bool LowerEntered, LowerReturned, FullReturned, RefusedBeforeBody, CoreEntered, NativeUnconfirmed;
        internal bool? Succeeded, ConfigurationOrCredentialUpdated;
        internal string? ReturnedAccountId;
        internal Exception? FirstFailure, LaterFailure, CoreInvocationFailure, NativeRunnerFailure, NativeResultFailure;
        internal bool HasPendingEffect => FullTask is { IsCompleted: false } || CoreTask is { IsCompleted: false } ||
            LowerTask is { IsCompleted: false } || NativeRunner is { IsCompleted: false } ||
            NativeResult is { IsCompleted: false } || Lease.AcquireTask is { IsCompleted: false } ||
            Lease.BodyTask is { IsCompleted: false } || Lease.DisposeTask is { IsCompleted: false } ||
            Lease.ActualLease is not null && !Lease.LeaseRetirementObserved;
        internal void Failed(Exception error)
        { if (FirstFailure is null) FirstFailure = error; else if (!ReferenceEquals(FirstFailure, error)) LaterFailure ??= error; }
        internal AccountSetupActionDescription Describe() => new(Ordinal, Kind, Entry, Transport,
            Account.Account?.Id, Account.Account?.AccountIncarnationId, Account.Account?.Provider,
            SubmittedRequest, LowerEntered, LowerReturned, Succeeded, ConfigurationOrCredentialUpdated, ReturnedAccountId,
            Lease.AcquireEntered, Lease.AcquireReturned, Lease.BodyReturned, Lease.LeaseRetirementObserved,
            Lease.RefusedBeforeLease || RefusedBeforeBody, FullReturned,
            NativeUnconfirmed || FirstFailure is not null || LaterFailure is not null || Lease.AcquireFailure is not null ||
            Lease.BodyFailure is not null || Lease.DisposeFailure is not null);
        internal void RetainLower(Task actual) { LowerTask = actual; }
        internal void ObserveLower(object actual)
        {
            ActualLowerReturn = actual; LowerReturned = true;
            switch (actual)
            {
                case AccountSetupResult result: Succeeded = result.Succeeded; ReturnedAccountId = result.AccountId; break;
                case Tapal.Core.Contracts.AccountProvisioningResult result:
                    Succeeded = result.Succeeded; ReturnedAccountId = result.Account?.AccountId; break;
                case AccountReconnectResult result:
                    Succeeded = result.Succeeded; ConfigurationOrCredentialUpdated = result.CredentialUpdated; break;
                case AccountTransportSecurityResult result:
                    Succeeded = result.Succeeded; ConfigurationOrCredentialUpdated = result.ConfigurationUpdated; break;
            }
        }
    }

    private Task TrackNonSecretSetupAction(AccountSetupOriginalActionKind kind,
        Func<OriginalNonSecretSetupAction, Task> originalBody, bool queueNativeReconnect = false)
    {
        if (!CanStartNonSecretSetupAction)
        {
            if (queueNativeReconnect)
                _ = QueueNativeMailAction(static () => Task.CompletedTask, "Reconnect selected account",
                    null, out _, out _, intakeRefused: true);
            return Task.CompletedTask;
        }
        // The existing scalar brackets the ONE full-frame admission, including
        // synchronous preparation callbacks. No secret value is captured here.
        var protectedEntry = (kind is AccountSetupOriginalActionKind.Connect or AccountSetupOriginalActionKind.Reconnect) ||
            AccountSetupUnfinishedWorkContract.VacationPermissionPurpose(kind) is not null;
        var custodyTransferred = false;
        if (protectedEntry) Interlocked.Increment(ref protectedCredentialActionsInProgress);
        try
        {
            var actor = statusPresentationActor; var context = accountSetupRecoveryContext;
            var inputRevision = Onboarding.SetupInputRevision;
            var reconnectInputRevision = Volatile.Read(ref selectedAccountReconnectSecretRefreshRevision);
            var accountIntent = selectedAccountSelectionIntentRevision; var accountStorage = selectedAccountStorageRevision;
            var original = new OriginalNonSecretSetupAction(kind, checked(accountSetupActionOrdinal + 1),
                Onboarding.CaptureNonSecretSetupBacking(), CaptureAccountSetupTransportRaw(), CaptureSelectedAccountFlight());
            bool OwnsOriginalEntry() => CanPresentAccountSetupRecovery && context == accountSetupRecoveryContext &&
                ReferenceEquals(actor, statusPresentationActor) && inputRevision == Onboarding.SetupInputRevision &&
                reconnectInputRevision == Volatile.Read(ref selectedAccountReconnectSecretRefreshRevision) &&
                accountIntent == selectedAccountSelectionIntentRevision && accountStorage == selectedAccountStorageRevision &&
                OwnsSelectedAccountFlight(original.Account);
            RefreshAccountSetupRecoveryInput();
            var session = accountSetupRecovery!;
            var prospectiveInput = CaptureAccountSetupUnfinishedInput(extraAction: original.Describe());
            var captured = session.Current.ImmutablePayload;
            var prospective = new FormRecoveryPayload<AccountSetupUnfinishedInput>(prospectiveInput,
                captured.HistoricalInputVersion, checked(captured.HistoricalSubmissionVersion + 1),
                captured.Submissions.Append(new FormSubmittedInput<AccountSetupUnfinishedInput>(prospectiveInput,
                    captured.HistoricalInputVersion, long.MaxValue, FormSubmissionDescription.Unknown)).ToArray());
            AccountSetupUnfinishedWorkDocumentCodec.PreflightCompleteProspectivePayload(prospective);
            accountSetupActions.Add(original);
            accountSetupRawDirty = true;
            accountSetupActionOrdinal = original.Ordinal;
            original.Session = session;
            RefreshAccountSetupRecoveryInput();
            original.Frame = session.CaptureSubmission(original);
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = RunAsync();
            original.FullTask = actual; // Same encompassing original Task BEFORE bookkeeping/queue callbacks.
            custodyTransferred = true;
            try
            {
                session.RetainActionTask(original.Frame, actual);
                var observer = ObserveNonSecretSetupActionCompletionAsync(original);
                original.CompletionObserver = observer;
                if (queueNativeReconnect)
                    _ = QueueNativeMailAction(InvokeOriginalCoreAsync, "Reconnect selected account", null,
                        out original.NativeRunner, out original.NativeResult);
                NotifyAccountSetupRecovery();
            }
            catch (Exception failure)
            { original.Failed(failure); accountSetupRecoveryFailure ??= failure; start.TrySetException(failure); throw; }
            start.TrySetResult(true);
            return actual;

            async Task InvokeOriginalCoreAsync()
            {
                try
                {
                    await start.Task;
                    // A queued delegate may only enter the captured original
                    // account/input. Equal, newer and ABA edits all refuse A.
                    if (!OwnsOriginalEntry()) { original.RefusedBeforeBody = true; return; }
                    original.CoreEntered = true;
                    var core = originalBody(original);
                    original.CoreTask = core;
                    await core;
                }
                catch (Exception failure)
                { original.CoreInvocationFailure ??= failure; original.Failed(failure); throw; }
            }

            async Task RunAsync()
            {
                Exception? firstFailure = null;
                try
                {
                    await start.Task;
                    if (queueNativeReconnect)
                    {
                        // The queue's typed result is not its full runner. This
                        // same original parent joins both, and the genuine core.
                        if (original.NativeRunner is { } runner) await runner;
                        if (original.NativeResult is { } resultTask)
                            ObserveNativeReturn(await resultTask);
                        if (original.CoreTask is { } core) await core;
                        else if (original.CoreInvocationFailure is { } invocation)
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(invocation).Throw();
                    }
                    else await InvokeOriginalCoreAsync();
                    original.FullReturned = true;
                    session.ObserveActionReturn(original.Frame!, original.ActualLowerReturn);
                }
                catch (Exception failure)
                {
                    original.Failed(failure);
                    firstFailure = original.FirstFailure ?? failure;
                    try { session.RecordActionFailure(original.Frame!, original, firstFailure); }
                    catch (Exception bookkeeping) { original.LaterFailure ??= bookkeeping; accountSetupRecoveryFailure ??= bookkeeping; }
                }
                finally
                {
                    // A thrown preparation/publication fault cannot orphan an
                    // already-created runner, result or original core Task.
                    if (queueNativeReconnect)
                    {
                        if (original.NativeRunner is { } runner)
                        {
                            try { await runner; }
                            catch (Exception failure)
                            { original.NativeRunnerFailure ??= failure; original.Failed(failure); firstFailure ??= original.FirstFailure ?? failure; }
                        }
                        if (original.NativeResult is { } resultTask)
                        {
                            try { ObserveNativeReturn(await resultTask); }
                            catch (Exception failure)
                            { original.NativeResultFailure ??= failure; original.Failed(failure); firstFailure ??= original.FirstFailure ?? failure; }
                        }
                        if (original.CoreTask is { } core)
                        {
                            try { await core; }
                            catch (Exception failure)
                            { original.CoreInvocationFailure ??= failure; original.Failed(failure); firstFailure ??= original.FirstFailure ?? failure; }
                        }
                    }
                    accountSetupOrdinaryClose = null;
                    if (protectedEntry)
                    {
                        Interlocked.Decrement(ref protectedCredentialActionsInProgress);
                        NotifyCredentialInputResolutionSafely();
                    }
                }
                if (firstFailure is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
            }

            void ObserveNativeReturn(NativeMailAttemptResult result)
            {
                original.ActualNativeReturn = result;
                original.NativeUnconfirmed = result.Disposition is NativeMailAttemptDisposition.InterruptedAfterStart or
                    NativeMailAttemptDisposition.UnconfirmedAfterStart;
                if (result.Disposition == NativeMailAttemptDisposition.HeldBeforeStart && !result.MayHaveStarted && !original.CoreEntered)
                    original.RefusedBeforeBody = true;
            }
        }
        finally
        {
            // Before a real full Task exists, synchronous preparation owns
            // release. After transfer, only that exact full Task releases it.
            if (protectedEntry && !custodyTransferred)
            {
                Interlocked.Decrement(ref protectedCredentialActionsInProgress);
                NotifyCredentialInputResolutionSafely();
            }
        }
    }

    private async Task ObserveNonSecretSetupActionCompletionAsync(OriginalNonSecretSetupAction original)
    {
        try { await original.FullTask!; }
        catch (Exception failure) { original.Failed(failure); }
        if (statusPresentationActor is { IsHeadless: true }) return;
        try
        {
            var ui = InvokeBackgroundOwnedUiTaskAsync(() =>
            {
                if (CanPresentAccountSetupRecovery)
                { RefreshAccountSetupRecoveryInput(); NotifyAccountSetupRecovery(); NotifyNativeVacation(); }
                return Task.CompletedTask;
            });
            await ui;
        }
        catch (Exception failure) { original.LaterFailure ??= failure; accountSetupRecoveryFailure ??= failure; throw; }
    }
}
