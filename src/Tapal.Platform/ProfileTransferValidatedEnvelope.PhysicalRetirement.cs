using System.Runtime.ExceptionServices;
using System.Security.Cryptography;

namespace Tapal.Platform;

public sealed partial class ProfileTransferValidatedEnvelope
{
    private readonly object sourceRetirementGate = new();
    private TaskCompletionSource? sourceRetirementStart;
    private Task? sourceResourcesClose;
    private ValueTask actualEncryptedStageRetirement;
    private Exception? firstSourceRetirementFailure;
    private bool encryptedStageRetirementAttempted, encryptedStageRetirementReturned,
        encryptedStageRetirementSettled, readGateRetirementSettled, sourceResourcesRetired;

    // This observes only this actual owner's cached resource runner. An outward
    // historical producer A may still fault the inherited public Close even
    // after physical success. Neither this observation nor the closed ACK grants
    // source payload reuse, target mutation, or restore/import permission.
    internal bool ActualEnvelopeResourceRetirementConfirmed
    {
        get
        {
            lock (sourceRetirementGate)
                return sourceResourcesClose is { IsCompletedSuccessfully: true } && sourceResourcesRetired &&
                    encryptedStageRetirementAttempted && encryptedStageRetirementReturned &&
                    encryptedStageRetirementSettled && readGateRetirementSettled && firstSourceRetirementFailure is null &&
                    encryptedStage is null && envelopeKey is null && header is null && manifestHash is null;
        }
    }
    internal Exception? FirstActualEnvelopeResourceRetirementFailure
    {
        get { lock (sourceRetirementGate) return firstSourceRetirementFailure; }
    }

    private Task RetireActualEnvelopeResourcesAsync()
    {
        TaskCompletionSource start; Task actual;
        lock (sourceRetirementGate)
        {
            if (sourceResourcesClose is not null) return sourceResourcesClose;
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = CloseActualEnvelopeResourcesAsync(start.Task);
            sourceRetirementStart = start;
            sourceResourcesClose = actual;
        }
        // The exact close promise and barrier are held before any native close,
        // gate disposal, key zero, or source-alias retirement can begin.
        start.TrySetResult();
        return actual;
    }

    private async Task CloseActualEnvelopeResourcesAsync(Task start)
    {
        await start.ConfigureAwait(false);
        try
        {
            var actualStage = encryptedStage ?? throw new InvalidOperationException("The actual encrypted source staging is unavailable.");
            encryptedStageRetirementAttempted = true;
            // Keep the exact original stage even when this real factory throws
            // before returning its ValueTask. A returned join is consumed once;
            // later callers await the cached encompassing resource promise.
            actualEncryptedStageRetirement = actualStage.DisposeAsync();
            encryptedStageRetirementReturned = true;
            await actualEncryptedStageRetirement.ConfigureAwait(false);
            encryptedStageRetirementSettled = true;

            // Inherited Close has already joined every admitted extraction and
            // the genuine transferred-source drain before reaching this runner.
            // Do not dispose this gate, zero keys, or sever the source on an
            // uncertain stage join. A gate failure likewise retains all aliases.
            readGate.Dispose();
            readGateRetirementSettled = true;
            if (envelopeKey is { } key) CryptographicOperations.ZeroMemory(key);
            if (header is { } oldHeader) CryptographicOperations.ZeroMemory(oldHeader);
            if (manifestHash is { } hash) CryptographicOperations.ZeroMemory(hash);
            lock (sourceRetirementGate)
            {
                encryptedStage = null;
                envelopeKey = header = manifestHash = null;
                sourceResourcesRetired = true;
            }
        }
        catch (Exception error)
        {
            lock (sourceRetirementGate) firstSourceRetirementFailure ??= error;
            ExceptionDispatchInfo.Capture(error).Throw();
            throw;
        }
    }
}
