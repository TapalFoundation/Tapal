using System.Runtime.ExceptionServices;

namespace Tapal.Platform;

public sealed partial class WindowsCredentialManagerSecretStore
{
    private readonly object physicalCreationGate = new();
    private readonly HashSet<PlatformSecretCreationOperation> physicalCreations = new();

    internal PlatformSecretCreationOperation ReservePhysicalCreation(string name)
    {
        DesktopSecretCreationLock.RequirePhysicalPlatform();
        if (!OperatingSystem.IsWindows() || lookup != LookupSecret || write != WriteSecret)
            throw new PlatformNotSupportedException("The configured Windows creation has no qualified physical owner.");
        lock (physicalCreationGate)
        {
            if (physicalCreations.Count == 64) throw new InvalidOperationException("The Windows selected creation limit is held.");
            var actual = new PlatformSecretCreationOperation(name, CreatePhysicalSecretAsync, ConfirmPhysicalCreation);
            physicalCreations.Add(actual);
            return actual;
        }
    }

    private void ConfirmPhysicalCreation(PlatformSecretCreationOperation actual)
    {
        lock (physicalCreationGate)
            if (!physicalCreations.Remove(actual)) throw new InvalidOperationException("The actual Windows creation owner is unconfirmed.");
    }

    private async Task<string> CreatePhysicalSecretAsync(PlatformSecretCreationOperation operation,
        string name, string candidate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(candidate);
        var targetName = TargetName(name);
        var actualLock = new DesktopSecretCreationLock.PhysicalLock(operation,
            "windows-credential-manager", "", targetName.ToUpperInvariant(), creationLockDirectory);
        operation.RetainActual(actualLock, lower: true);
        await actualLock.AcquireAsync(cancellationToken).ConfigureAwait(false);
        var holder = new CreationReadReceiver();
        var child = operation.Reserve(_ => holder.Actual is null ? ValueTask.CompletedTask : holder.Actual.DisposeAsync());
        lock (selectedPhysicalReadGate)
        {
            if (selectedPhysicalReads.Count == MaximumSelectedPhysicalReads)
                throw new InvalidOperationException("The Windows selected secret read limit is held.");
            holder.Actual = new PlatformSecretReadOperation(name, async (actual, accountName, token) =>
            {
                var value = await ReadPhysicalSecretAsync(actual, accountName, token).ConfigureAwait(false);
                if (value is not null) operation.ObserveProduced(value);
                return value;
            }, ConfirmPhysicalReadRetirement);
            selectedPhysicalReads.Add(holder.Actual);
        }
        Exception? first = null;
        string? existing = null;
        try { existing = await holder.Actual.ReadAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception error) { operation.RecordBodyFailure(error); first = error; }
        try { await child.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { operation.RecordRetirementFailure(error); first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        if (existing is not null) return existing;
        cancellationToken.ThrowIfCancellationRequested();
        ValidatePublication(candidate);
        await WritePhysicalSecretAsync(operation, targetName, candidate).ConfigureAwait(false);
        return candidate;
    }

    private sealed class CreationReadReceiver { internal PlatformSecretReadOperation? Actual; }
}
