using Tapal.Core.Domain;

namespace Tapal.Data.Store;

public static class OperationReplayRecovery
{
    public const int MaxReconciliationsPerRun = 5;

    public static bool RequiresManualReview(MessageOperationKind kind) =>
        kind is MessageOperationKind.Send or MessageOperationKind.SaveDraft;

    public static bool IsSubscriptionRead(QueuedMailOperation operation) =>
        operation.SubscriptionCurrentActions?.Leg==Tapal.Core.Contracts.MailSubscriptionCurrentActionLeg.Read;

    public static bool RequiresProviderStateVerification(QueuedMailOperation operation) =>
        IsSubscriptionRead(operation) || operation.AttemptCount > 0 && !RequiresManualReview(operation.Kind);

    public static bool MissingMessageSatisfiesOperation(QueuedMailOperation operation) =>
        !IsSubscriptionRead(operation) && (operation.Kind == MessageOperationKind.Delete || operation.AttemptCount > 0);

    public static string ConflictReason(MessageOperationKind kind) =>
        $"The message or destination changed at the mail service before this queued {kind} action could finish. " +
        "Tapal stopped the action and will not retry it automatically.";

    public static string ReviewReason(MessageOperationKind kind) =>
        kind == MessageOperationKind.Send
            ? "Tapal could not confirm whether this message was sent. Check Sent before discarding the local retry or sending again."
            : "Tapal could not confirm whether this draft was saved. Check Drafts before discarding the local retry or creating another draft.";
}

public enum ProviderOperationStateMatch
{
    Unknown,
    NotApplied,
    Applied
}

public sealed class ProviderOperationStateVerificationException : InvalidOperationException
{
    public ProviderOperationStateVerificationException(string provider, string operationId)
        : base(
            $"{provider} state could not be verified for recovered operation '{operationId}'. " +
            "Tapal kept the action pending without repeating it.")
    {
    }
}

public sealed class OperationReplayLeaseLostException : InvalidOperationException
{
    public OperationReplayLeaseLostException(string operationId, Exception? innerException = null)
        : base(
            $"Tapal could not retain exclusive ownership of queued operation '{operationId}'. " +
            "The provider result is uncertain and requires safe recovery.",
            innerException)
    {
    }
}

public static class OperationReplayLeaseRunner
{
    public static async Task RunAsync(
        ILocalMailStore store,
        QueuedMailOperation operation,
        string leaseOwner,
        OperationReplayLeaseOptions options,
        Func<CancellationToken, Task> providerOperation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation.Id);
        var operationId = operation.Id;
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        ArgumentNullException.ThrowIfNull(providerOperation);
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        if (OperationReplayCompletionFlight.Current is { } completion && ReferenceEquals(completion.Store, store))
        {
            if (!ReferenceEquals(completion.Claim, operation) || completion.LeaseOwner != leaseOwner)
                throw new OperationReplayLeaseLostException(operation.Id);
            await OperationReplayCompletionFlight.RunProviderAsync(completion, options, providerOperation, cancellationToken);
            return;
        }
        if (store is IClaimedProviderCompletionStore { RequiresOwnedClaimedCompletion: true })
            throw new OperationReplayLeaseLostException(operation.Id);

        // A claimed row from an injected store is not dispatch authority. The
        // provider callback starts only after a typed current-owner/lease proof.
        if (LegacySampleMailboxIdentity.IsReservedAccountId(operation.AccountId))
            throw new OperationReplayLeaseLostException(operation.Id);
        try
        {
            if (store is not IClaimedOperationReplayAdmissionStore admission ||
                !await admission.AdmitClaimedOperationReplayAsync(operation, leaseOwner, cancellationToken))
                throw new OperationReplayLeaseLostException(operation.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationReplayLeaseLostException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new OperationReplayLeaseLostException(operation.Id, exception);
        }

        using var providerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var providerTask = providerOperation(providerCancellation.Token);

        try
        {
            while (!providerTask.IsCompleted)
            {
                var renewalDelay = Task.Delay(options.RenewalInterval, cancellationToken);
                if (await Task.WhenAny(providerTask, renewalDelay) == providerTask)
                {
                    break;
                }

                await renewalDelay;
                var renewedAt = DateTimeOffset.UtcNow;
                try
                {
                    var renewed = await store.RenewClaimedOperationLeaseAsync(
                        operationId,
                        leaseOwner,
                        renewedAt,
                        renewedAt + options.Duration,
                        cancellationToken);
                    if (renewed)
                    {
                        continue;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    providerCancellation.Cancel();
                    throw;
                }
                catch (Exception exception)
                {
                    providerCancellation.Cancel();
                    await ObserveStoppedProviderAsync(providerTask);
                    throw new OperationReplayLeaseLostException(operationId, exception);
                }

                providerCancellation.Cancel();
                await ObserveStoppedProviderAsync(providerTask);
                throw new OperationReplayLeaseLostException(operationId);
            }

            await providerTask;
        }
        finally
        {
            // Retain ownership through provider cleanup, including caller cancellation.
            // The caller must not release its account gate while provider work still runs.
            await ObserveStoppedProviderAsync(providerTask);
        }
    }

    // The ID-only legacy route cannot prove the claimed account, message owner
    // or captured lease. Keep it callable for older callers but fail closed.
    public static Task RunAsync(
        ILocalMailStore store,
        string operationId,
        string leaseOwner,
        OperationReplayLeaseOptions options,
        Func<CancellationToken, Task> providerOperation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        ArgumentNullException.ThrowIfNull(providerOperation);
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException(new OperationReplayLeaseLostException(operationId));
    }

    private static async Task ObserveStoppedProviderAsync(Task providerTask)
    {
        try
        {
            await providerTask;
        }
        catch (Exception)
        {
            // Preserve the primary replay outcome while observing provider settlement.
        }
    }
}
