using Tapal.Core.Domain;

namespace Tapal.Data.Store;

public static class OperationReplayRecovery
{
    public const int MaxReconciliationsPerRun = 5;

    public static bool RequiresManualReview(MessageOperationKind kind) =>
        kind is MessageOperationKind.Send or MessageOperationKind.SaveDraft;

    public static bool RequiresProviderStateVerification(QueuedMailOperation operation) =>
        operation.AttemptCount > 0 && !RequiresManualReview(operation.Kind);

    public static bool MissingMessageSatisfiesOperation(QueuedMailOperation operation) =>
        operation.Kind == MessageOperationKind.Delete || operation.AttemptCount > 0;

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

        using var providerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var providerTask = providerOperation(providerCancellation.Token);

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

    private static async Task ObserveStoppedProviderAsync(Task providerTask)
    {
        try
        {
            await providerTask;
        }
        catch (Exception)
        {
            // Lease loss is the authoritative outcome; the provider effect is uncertain.
        }
    }
}
