using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Blob;

public sealed partial class AttachmentBlobStore
{
    private readonly object profileBindingGate = new();
    private IProfileMutationParticipant? profileParticipant;

    public void BindProfileMutationParticipant(IProfileMutationParticipant participant)
    {
        ProfileMutationDomain.RequireConfiguredParticipant(participant, this);
        lock (profileBindingGate)
        {
            if (profileParticipant is not null)
                throw new InvalidOperationException("Blob profile ownership is already configured.");
            profileParticipant = participant;
        }
    }

    private IProfileMutationWriter? ReserveProfileMutation()
    { lock (profileBindingGate) return profileParticipant?.ReserveWriter(); }

    private Task RunProfileMutationAsync(Func<Task> producer, CancellationToken cancellationToken) =>
        RunProfileMutationAsync(async () => { await producer().ConfigureAwait(false); return true; }, cancellationToken);

    private Task<T> RunProfileMutationAsync<T>(Func<Task<T>> producer, CancellationToken cancellationToken)
    {
        var intent = ReserveProfileMutation();
        return intent is null ? producer() : RunOwnedAsync(intent, producer, cancellationToken);
    }

    private static async Task<T> RunOwnedAsync<T>(IProfileMutationWriter intent,
        Func<Task<T>> producer, CancellationToken cancellationToken)
    {
        T value = default!; Exception? first = null;
        try
        {
            await intent.ActivateAsync(cancellationToken).ConfigureAwait(false);
            value = await intent.RunRetainedAsync(producer, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; intent.RecordBodyFailure(error); }
        try { await intent.DrainAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; intent.RecordRetirementFailure(error); }
        try { await intent.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return value;
    }

    private T RunProfileMutationSynchronous<T>(Func<T> producer)
    {
        var intent = ReserveProfileMutation();
        if (intent is null) return producer();
        T value = default!; Exception? first = null; IProfileMutationExecution? execution = null;
        try
        {
            if (!intent.TryActivate()) throw new IOException("The profile mutation exclusion is busy.");
            execution = intent.EnterExecution();
            value = producer();
        }
        catch (Exception error) { first = error; intent.RecordBodyFailure(error); }
        try { execution?.Dispose(); }
        catch (Exception error) { first ??= error; intent.RecordRetirementFailure(error); }
        try { intent.AbandonSynchronous(); }
        catch (Exception error) { first ??= error; intent.RecordRetirementFailure(error); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return value;
    }
}
