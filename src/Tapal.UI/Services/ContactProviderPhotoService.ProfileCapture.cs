using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed partial class ContactProviderPhotoService
{
    private readonly object profilePhotoGate = new();
    private PhotoSource? profilePhotoSource;

    // The selected composition retains this exact DI service before binding.
    // The root is derived from its already configured platform, never a caller path.
    public void BindProfileCapture(ProfileMutationDomain actualDomain, IProfileMutationParticipant actualParticipant)
    {
        ArgumentNullException.ThrowIfNull(actualDomain); ArgumentNullException.ThrowIfNull(actualParticipant);
        actualDomain.RequireOwnParticipant(actualParticipant, this);
        lock (profilePhotoGate)
        {
            if (profilePhotoSource is not null) throw PhotoHeld();
            profilePhotoSource = new(this, actualDomain, actualParticipant, CacheRoot());
        }
    }

    public ProfileMutationReadLease RetainProfileCaptureRead(IProfileMutationPause actualPause)
    {
        PhotoSource actual; lock (profilePhotoGate) actual = profilePhotoSource ?? throw PhotoHeld();
        return actual.RetainRead(actualPause);
    }

    // Inventory only: no metadata authentication, image decoding, SQL reference
    // union, recovery repair or complete-profile/output permission is issued.
    public Task<ProfileManagedBlobSourceRead.CensusObservation> CaptureProfilePhotoRootAsync(
        ProfileMutationReadLease actualRead, ProfileManagedBlobSourceRead.CensusBudget budget,
        Func<ProfileManagedBlobSourceRead.CensusEntry, FileStream?, ProfileManagedBlobSourceRead.Census.LeafResources,
            CancellationToken, Task> actualBorrowedConsumer, CancellationToken cancellationToken)
    {
        PhotoSource actual; lock (profilePhotoGate) actual = profilePhotoSource ?? throw PhotoHeld();
        return actual.CaptureAsync(actualRead, budget, actualBorrowedConsumer, cancellationToken);
    }

    public void RequireNotCurrentProfilePhotoProducer()
    { lock (profilePhotoGate) profilePhotoSource?.RequireNotCurrentProducer(); }

    public ValueTask DisposeAsync()
    {
        PhotoSource? actual; lock (profilePhotoGate) actual = profilePhotoSource;
        return actual is null ? ValueTask.CompletedTask : actual.DisposeAsync();
    }

    private Task<T> RunProfilePhotoMutationOrOriginalAsync<T>(Func<Task<T>> originalBody, CancellationToken token)
    {
        PhotoSource? actual; lock (profilePhotoGate) actual = profilePhotoSource;
        return actual is null ? originalBody() : actual.RunMutationAsync(originalBody, token);
    }

    private async Task<T> RunProfilePhotoAccountOperationOrOriginalAsync<T>(ProviderAccountWriterLease actualLease,
        AccountConfigurationStore actualConfiguration, string exactAccountId, Func<Task<T>> originalBody)
    {
        PhotoFrame? frame = currentPhoto.Value;
        PhotoSource? source; lock (profilePhotoGate) source = profilePhotoSource;
        if (source is null) return await originalBody();
        if (frame is null || !frame.Live || !ReferenceEquals(frame.Source, source) || frame.Mutation is null)
            throw PhotoHeld();
        var mutation = frame.Mutation;
        var scope = new AccountOperationScope(mutation);
        mutation.Loan.Retain(scope); // Before the genuine account execution factory.
        Exception? first = null; T result = default!;
        try
        {
            scope.Acquire(actualLease, actualConfiguration.Writer, exactAccountId);
            result = await originalBody().ConfigureAwait(false);
        }
        catch (Exception error) { first = error; mutation.ObserveBody(error); }
        // The real synchronous execution is restored in THIS admitted context,
        // before the enclosing await-using lease attempts its lower close.
        try { scope.RetireInCurrentContext(); }
        catch (Exception error) { mutation.ObserveRetirement(error); first ??= error; }
        try { await mutation.Loan.RetireAsync(scope).ConfigureAwait(false); }
        catch (Exception error) { mutation.ObserveRetirement(error); first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result;
    }

    private static InvalidOperationException PhotoHeld() => new("The actual configured photo ownership is held.");
    private static readonly AsyncLocal<PhotoFrame?> currentPhoto = new();
    private sealed class PhotoFrame(PhotoSource source, MutationPhysical? mutation, PhotoFrame? previous)
    {
        internal readonly PhotoSource Source = source;
        internal readonly MutationPhysical? Mutation = mutation;
        internal readonly PhotoFrame? Previous = previous;
        internal bool Live;
    }
    private interface IPhotoPhysicalChild : IAsyncDisposable { void RequireNotCurrentProducer(); }

    private sealed partial class PhotoSource(ContactProviderPhotoService owner, ProfileMutationDomain domain,
        IProfileMutationParticipant participant, string root) : IAsyncDisposable
    {
        // Matches the actual domain's 256 admitted writer/read tickets. Successful
        // children leave this finite set only after their genuine cached close.
        private const int MaximumRetainedChildren = 256;
        internal ContactProviderPhotoService ActualOwner => owner;
        internal IProfileMutationParticipant ActualParticipant => participant;
        private readonly object gate = new();
        private readonly HashSet<IPhotoPhysicalChild> children = new(ReferenceEqualityComparer.Instance);
        private Task? close, closeRunner;
        private void Retain(IPhotoPhysicalChild child)
        {
            lock (gate)
            {
                if (close is not null || children.Count >= MaximumRetainedChildren) throw PhotoHeld();
                children.Add(child);
            }
        }
        internal void Retire(IPhotoPhysicalChild child) { lock (gate) children.Remove(child); }
        internal ProfileMutationReadLease RetainRead(IProfileMutationPause pause)
        {
            lock (gate) { if (close is not null) throw PhotoHeld(); return domain.RetainCaptureRead(pause, participant, owner); }
        }
        internal Task<T> RunMutationAsync<T>(Func<Task<T>> body, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(body); token.ThrowIfCancellationRequested();
            var operation = new MutationPhysical(this);
            var outerStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var outer = operation.RunOuterAsync(outerStart.Task, body, token);
            operation.OuterRunner = outer;
            Retain(operation); // Exact body/child/runner before ReserveWriter or activation.
            try
            {
                operation.Writer = participant.ReserveWriter();
                operation.Writer.RetainPhysicalOwner(operation);
                operation.Writer.RetainPhysicalOwner(operation.Loan); // Recognized inner loan before effects.
            }
            catch (Exception error) { operation.ObserveBody(error); }
            finally { outerStart.TrySetResult(); }
            return outer;
        }
        internal async Task<ProfileManagedBlobSourceRead.CensusObservation> CaptureAsync(
            ProfileMutationReadLease read, ProfileManagedBlobSourceRead.CensusBudget budget,
            Func<ProfileManagedBlobSourceRead.CensusEntry, FileStream?, ProfileManagedBlobSourceRead.Census.LeafResources,
                CancellationToken, Task> consumer, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(read); ArgumentNullException.ThrowIfNull(consumer);
            read.RequireCurrentOwnership(participant, owner);
            var child = new CensusPhysical(this, read);
            Retain(child);
            Exception? first = null; ProfileManagedBlobSourceRead.CensusObservation? result = null;
            try
            {
                read.RetainPhysicalOwner(child); // Before pure census reservation, hence all later native effects.
                child.Reserve(root, budget);
                result = await read.RunRetainedAsync(participant, owner,
                    () => child.RunAsync(consumer, token), token).ConfigureAwait(false);
            }
            catch (Exception error) { first = error; child.ObserveBody(error); }
            finally { child.FinishReservation(); }
            try { await child.DisposeAsync().ConfigureAwait(false); Retire(child); }
            catch (Exception error) { child.ObserveRetirement(error); first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result ?? throw PhotoHeld();
        }
        internal void RequireNotCurrentProducer()
        {
            for (var frame = currentPhoto.Value; frame is not null; frame = frame.Previous)
                if (frame.Live && ReferenceEquals(frame.Source, this)) throw PhotoHeld();
            lock (gate) foreach (var child in children) child.RequireNotCurrentProducer();
        }
        public ValueTask DisposeAsync()
        {
            RequireNotCurrentProducer(); TaskCompletionSource completion, start; IPhotoPhysicalChild[] actual;
            lock (gate)
            {
                if (close is not null) return new(close);
                actual = children.ToArray();
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                close = completion.Task; closeRunner = CloseAsync(actual, start.Task, completion);
            }
            start.TrySetResult(); return new(completion.Task);
        }
        private static async Task CloseAsync(IPhotoPhysicalChild[] actual, Task start, TaskCompletionSource completion)
        {
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false);
                foreach (var child in actual)
                    try { await child.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; }
                if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
            }
            catch (Exception error) { completion.TrySetException(first ?? error); }
        }
    }

    // This child closes actual body/helpers only. It never joins its encompassing
    // runner, writer, read, source root, mutation domain or output registry.
    private sealed class MutationPhysical : IPhotoPhysicalChild
    {
        private readonly object gate = new();
        private readonly PhotoSource source;
        internal readonly ProfilePhysicalResourceLoan Loan;
        internal IProfileMutationWriter? Writer;
        internal Task? OuterRunner;
        private ProfilePhysicalResourceLoan? bodyResources;
        private Task? bodyRunner;
        private readonly TaskCompletionSource bodySettled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task closeRunner;
        private Exception? firstBody, firstRetirement;
        private bool sealedBody;
        internal MutationPhysical(PhotoSource source)
        {
            this.source = source; Loan = new(ObserveRetirement); Loan.Retain(this);
            closeRunner = CloseAsync(); // Blocked actual child close before any producer/factory.
        }
        internal void ObserveBody(Exception error)
        {
            lock (gate) firstBody ??= error;
            try { Writer?.RecordBodyFailure(error); } catch (Exception) { }
        }
        internal void ObserveRetirement(Exception error)
        {
            Exception? body; lock (gate) { firstRetirement ??= error; body = firstBody; }
            if (body is not null) try { Writer?.RecordBodyFailure(body); } catch (Exception) { }
            try { Writer?.RecordRetirementFailure(error); } catch (Exception) { }
        }
        internal async Task<T> RunOuterAsync<T>(Task start, Func<Task<T>> body, CancellationToken token)
        {
            T value = default!; Exception? first;
            await start.ConfigureAwait(false);
            lock (gate) first = firstBody;
            if (first is null)
                try
                {
                    var actual = Writer ?? throw PhotoHeld();
                    await actual.ActivateAsync(token).ConfigureAwait(false);
                    value = await actual.RunRetainedAsync(() => BeginBody(body), token).ConfigureAwait(false);
                }
                catch (Exception error) { ObserveBody(error); }
            try { await Loan.RetireAsync(this).ConfigureAwait(false); }
            catch (Exception error) { ObserveRetirement(error); }
            if (Writer is { } writer)
                try { await writer.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { ObserveRetirement(error); }
            lock (gate) first = firstBody ?? firstRetirement;
            lock (gate) if (firstRetirement is null) source.Retire(this);
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return value;
        }
        private Task<T> BeginBody<T>(Func<Task<T>> body)
        {
            TaskCompletionSource start; Task<T> actual;
            lock (gate)
            {
                if (sealedBody || bodyRunner is not null) throw PhotoHeld();
                bodyResources = ProfileMutationDomain.CurrentPhysicalResources ?? throw PhotoHeld();
                var frame = new PhotoFrame(source, this, currentPhoto.Value);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = ProduceAsync(body, frame, start.Task); bodyRunner = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<T> ProduceAsync<T>(Func<Task<T>> body, PhotoFrame frame, Task start)
        {
            T result = default!; Exception? first = null; var previous = currentPhoto.Value;
            try
            {
                await start.ConfigureAwait(false); frame.Live = true; currentPhoto.Value = frame;
                result = await body().ConfigureAwait(false);
            }
            catch (Exception error) { first = error; ObserveBody(error); }
            finally
            {
                frame.Live = false;
                try { currentPhoto.Value = previous; }
                catch (Exception error) { ObserveRetirement(error); first ??= error; }
                bodySettled.TrySetResult();
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result;
        }
        public void RequireNotCurrentProducer()
        {
            for (var frame = currentPhoto.Value; frame is not null; frame = frame.Previous)
                if (frame.Live && ReferenceEquals(frame.Mutation, this)) throw PhotoHeld();
        }
        public ValueTask DisposeAsync()
        {
            RequireNotCurrentProducer();
            lock (gate) { sealedBody = true; if (bodyRunner is null) bodySettled.TrySetResult(); }
            closeStart.TrySetResult(); return new(closed.Task);
        }
        private async Task CloseAsync()
        {
            Exception? first = null;
            try
            {
                await closeStart.Task.ConfigureAwait(false); await bodySettled.Task.ConfigureAwait(false);
                Task? body; ProfilePhysicalResourceLoan? resources;
                lock (gate) { body = bodyRunner; resources = bodyResources; }
                if (body is not null) try { await body.ConfigureAwait(false); } catch (Exception) { /* A already held separately. */ }
                lock (gate) first = firstRetirement;
                // Failed execution/context retirement retains the actual helper
                // loan. No downstream buffer/descriptor close follows that B.
                if (first is null && resources is not null)
                    try { await resources.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { first = error; ObserveRetirement(error); }
                lock (gate) first ??= firstRetirement;
            }
            catch (Exception error) { first ??= error; ObserveRetirement(error); }
            if (first is null) closed.TrySetResult(); else closed.TrySetException(first);
        }
    }

    private sealed class AccountOperationScope(MutationPhysical mutation) : IAsyncDisposable
    {
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IDisposable? actual;
        private bool attempted, retirementAttempted;
        internal void Acquire(ProviderAccountWriterLease lease, ProviderAccountWriter writer, string accountId)
        {
            attempted = true;
            try { actual = lease.RetainOperation(writer, accountId); }
            catch (Exception error)
            {
                // Qualified exact source: RetainOperation has only memory/guard
                // work before EnterExecution; that factory removes and settles
                // its registered execution on failed admission. After its return
                // only plain fields precede the returned Operation. No SDK/native
                // acquisition or cleanup B is inferred from this body exception.
                mutation.ObserveBody(error); closed.TrySetResult(); throw;
            }
        }
        internal void RetireInCurrentContext()
        {
            if (retirementAttempted) return; retirementAttempted = true;
            if (actual is null)
            {
                if (!attempted) closed.TrySetResult();
                return;
            }
            try { actual.Dispose(); closed.TrySetResult(); }
            catch (Exception error) { mutation.ObserveRetirement(error); closed.TrySetException(error); throw; }
        }
        public ValueTask DisposeAsync() => new(closed.Task);
    }

    private sealed partial class CensusPhysical : IPhotoPhysicalChild
    {
        private readonly object gate = new();
        private readonly TaskCompletionSource reserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task closeRunner;
        private ProfileManagedBlobSourceRead.Census? census;
        private Task? producer;
        private Exception? firstRetirement;
        private bool sealedProducer;
        private readonly PhotoSource source;
        private readonly ProfileMutationReadLease read;
        internal CensusPhysical(PhotoSource source, ProfileMutationReadLease read)
        { this.source = source; this.read = read; closeRunner = CloseAsync(); }
        internal void Reserve(string root, ProfileManagedBlobSourceRead.CensusBudget budget)
        {
            try { census = ProfileManagedBlobSourceRead.ReserveCensus(root, budget, ObserveBody, ObserveRetirement); }
            finally { reserved.TrySetResult(); }
        }
        internal void FinishReservation() => reserved.TrySetResult();
        internal void ObserveBody(Exception error) { read.RecordBodyFailure(error); }
        internal void ObserveRetirement(Exception error)
        { lock (gate) firstRetirement ??= error; read.RecordRetirementFailure(error); }
        internal Task<ProfileManagedBlobSourceRead.CensusObservation> RunAsync(
            Func<ProfileManagedBlobSourceRead.CensusEntry, FileStream?, ProfileManagedBlobSourceRead.Census.LeafResources,
                CancellationToken, Task> consumer, CancellationToken token)
        {
            TaskCompletionSource start; Task<ProfileManagedBlobSourceRead.CensusObservation> actual;
            lock (gate)
            {
                if (sealedProducer || producer is not null) throw PhotoHeld();
                var frame = new PhotoFrame(source, null, currentPhoto.Value);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = ProduceAsync(frame, start.Task, consumer, token); producer = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<ProfileManagedBlobSourceRead.CensusObservation> ProduceAsync(PhotoFrame frame, Task start,
            Func<ProfileManagedBlobSourceRead.CensusEntry, FileStream?, ProfileManagedBlobSourceRead.Census.LeafResources,
                CancellationToken, Task> consumer, CancellationToken token)
        {
            var previous = currentPhoto.Value; Exception? first = null;
            ProfileManagedBlobSourceRead.CensusObservation? result = null;
            try
            {
                await start.ConfigureAwait(false); frame.Live = true; currentPhoto.Value = frame;
                result = await (census ?? throw PhotoHeld()).RunAsync(consumer, token).ConfigureAwait(false);
            }
            catch (Exception error) { first = error; ObserveBody(error); }
            finally
            {
                frame.Live = false;
                try { currentPhoto.Value = previous; }
                catch (Exception error) { ObserveRetirement(error); first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result ?? throw PhotoHeld();
        }
        public void RequireNotCurrentProducer()
        {
            for (var frame = currentPhoto.Value; frame is not null; frame = frame.Previous)
                if (frame.Live && ReferenceEquals(frame.Source, source)) throw PhotoHeld();
            census?.RequireNotCurrentProducer();
        }
        public ValueTask DisposeAsync()
        {
            RequireNotCurrentProducer(); lock (gate) sealedProducer = true;
            closeStart.TrySetResult(); return new(closed.Task);
        }
        private async Task CloseAsync()
        {
            Exception? first = null;
            try
            {
                await closeStart.Task.ConfigureAwait(false); await reserved.Task.ConfigureAwait(false);
                Task? actual; lock (gate) actual = producer;
                if (actual is not null) try { await actual.ConfigureAwait(false); } catch (Exception) { }
                if (census is { } child) try { await child.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { first = error; ObserveRetirement(error); }
                lock (gate) first ??= firstRetirement;
            }
            catch (Exception error) { first ??= error; ObserveRetirement(error); }
            if (first is null) closed.TrySetResult(); else closed.TrySetException(first);
        }
    }
}
