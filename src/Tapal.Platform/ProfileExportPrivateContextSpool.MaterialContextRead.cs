using System.Runtime.ExceptionServices;

namespace Tapal.Platform;

internal sealed partial class PhotoContextSpool
{
    // One serial copied-context actor, held by the real Spool. This is not a
    // native leaf, provider, prepared document or mutable source grant.
    private MaterialContextReadScope? materialContextRead;

    internal Task RunMaterialContextReadAsync(object exactPhotoOwner,
        Func<ContextRead, CancellationToken, Task> actualBorrower, CancellationToken token)
    {
        RequirePhotoOwner(exactPhotoOwner); ArgumentNullException.ThrowIfNull(actualBorrower);
        RequireNotCurrentCommand();
        MaterialContextReadScope scope;
        lock (gate)
        {
            RequireAdmission(token); RequireCurrentMaterialCapture();
            if (!ReferenceEquals(current.Value, consumer) ||
                consumer!.MaterialContextReadAdmissionClosed || readGeneration > long.MaxValue - 2) throw Held();
            // Before reader/frame/promise/callback factories. No new payload
            // buffer, descriptor or disk slot is created by this scope.
            schedule.ReservePhotoMaterialContextReadOwner(this);
            var generation = checked(readGeneration + 1);
            scope = MaterialContextReadScope.Reserve(this, consumer!, generation, actualBorrower, token);
            readGeneration = generation; materialContextRead = scope;
            consumer!.Child = scope.Actual;
        }
        scope.Start(); return scope.Actual!;
    }

    // The material consumer owns this join even if its producer did not await
    // the returned reader task. A prior body A is retained ahead of join B.
    private async Task RunMaterialProducerAsync(Frame frame,
        Func<CancellationToken, Task> actualProducer, CancellationToken token)
    {
        Exception? first = null;
        try
        {
            var actual = actualProducer(token); frame.Child = actual;
            await actual.ConfigureAwait(false);
        }
        catch (Exception error) { first = error; RecordBody(error); }
        MaterialContextReadScope? held;
        lock (gate)
        {
            frame.MaterialContextReadAdmissionClosed = true;
            held = materialContextRead;
            if (held is not null && !ReferenceEquals(held.Consumer, frame)) throw Held();
        }
        if (held is not null)
        {
            try { await held.Actual!.ConfigureAwait(false); }
            catch (Exception error) { first ??= error; RecordBody(error); }
            lock (gate)
                if (ReferenceEquals(materialContextRead, held) && held.Retired &&
                    held.Actual is { IsCompleted: true }) materialContextRead = null;
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    // Called under gate. A completed actor is severed only after its actual
    // task settled, never merely after its callback returned or flag changed.
    private void RequireMaterialContextReadIdle()
    {
        if (materialContextRead is not { } prior) return;
        if (!prior.Retired || prior.Live || prior.Actual is not { IsCompleted: true }) throw Held();
        materialContextRead = null;
    }
    private void RequireMaterialContextCommandAdmission()
    {
        if (materialContextRead is { } scope && (!scope.Retired || scope.Actual is not { IsCompleted: true }))
        {
            if (!scope.AuthorizingCommand || !scope.Accepting || !scope.Live ||
                !ReferenceEquals(consumer, scope.Consumer) || !IsCurrentMaterialContextRead(scope)) throw Held();
            return;
        }
        RequireMaterialContextReadIdle();
        if (consumer is { Active: true, MaterialCapture: true, MaterialContextReadAdmissionClosed: true }) throw Held();
    }
    private bool IsCurrentMaterialContextRead(MaterialContextReadScope exact)
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame, exact.Actor) && frame.Active && !frame.Command) return true;
        return false;
    }
    private void RequireMaterialContextReadUse(ContextRead read, MaterialContextReadScope scope)
    {
        schedule.RequirePhotoMaterialContextReadOwner(this);
        lock (gate)
        {
            if (!ReferenceEquals(materialContextRead, scope) || !ReferenceEquals(scope.Read, read) ||
                !scope.Live || !ReferenceEquals(consumer, scope.Consumer) || !scope.Consumer.MaterialCapture ||
                scope.Generation != readGeneration || !IsCurrentMaterialContextRead(scope)) throw Held();
            if (!scope.Accepting &&
                (scope.ReadCommand is not { Active: true, Command: true } actual ||
                 !ReferenceEquals(command, actual) || !IsCurrentCommand(actual))) throw Held();
        }
    }
    private bool IsCurrentCommand(Frame exact)
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame, exact) && frame.Active && frame.Command) return true;
        return false;
    }
    private bool IsMaterialReadRetirement(Exception error)
    {
        if (registry.IsRecordedCaptureRetirement(error)) return true;
        lock (gate) return ReferenceEquals(retirementFailure, error);
    }

    internal sealed class MaterialContextReadScope
    {
        internal readonly PhotoContextSpool Spool;
        internal readonly Frame Consumer, Actor;
        internal readonly long Generation;
        internal bool Live = true, Accepting = true, AuthorizingCommand, Retired;
        internal ContextRead? Read;
        internal Frame? ReadCommand;
        internal Task? Actual, Callback;
        private Func<ContextRead, CancellationToken, Task>? borrower;
        private readonly TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private MaterialContextReadScope(PhotoContextSpool spool, Frame consumer, long generation,
            Func<ContextRead, CancellationToken, Task> borrower)
        {
            Spool = spool; Consumer = consumer; Generation = generation; this.borrower = borrower;
            Actor = new Frame(spool, consumer, -1, false) { Active = true };
        }
        internal static MaterialContextReadScope Reserve(PhotoContextSpool spool, Frame consumer, long generation,
            Func<ContextRead, CancellationToken, Task> borrower, CancellationToken token)
        {
            var scope = new MaterialContextReadScope(spool, consumer, generation, borrower);
            scope.Read = ContextRead.ReserveForMaterial(spool, consumer, generation, scope);
            scope.Actual = scope.RunActualAsync(scope.start.Task, token);
            scope.Actor.Actual = scope.Actual;
            return scope;
        }
        internal void Start() => start.TrySetResult();
        internal Task<T> RunCommandAsync<T>(ContextRead exactRead, int tape,
            Func<Frame, Task<T>> body, CancellationToken token)
        {
            Spool.RequireNotCurrentCommand(); Spool.registry.RequirePhotoContextSpool(Spool);
            Admission<T> admitted;
            lock (Spool.gate)
            {
                Spool.RequireMaterialContextReadUse(exactRead, this);
                if (!Accepting || !Live || AuthorizingCommand ||
                    ReadCommand is { Active: true } || ReadCommand?.Actual is { IsCompleted: false }) throw Held();
                AuthorizingCommand = true;
                try
                {
                    admitted = Spool.ReserveCommandLocked(tape, body, token);
                    ReadCommand = admitted.Frame; Actor.Child = admitted.Actual;
                }
                finally { AuthorizingCommand = false; }
            }
            admitted.Start.TrySetResult(); return admitted.Actual;
        }
        private async Task RunActualAsync(Task start, CancellationToken token)
        {
            await start.ConfigureAwait(false);
            Exception? first = null; var uncertain = false;
            try
            {
                current.Value = Actor;
                var actual = borrower!(Read!, token); Callback = actual; Actor.Body = actual;
                await actual.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                first = error; uncertain |= Spool.IsMaterialReadRetirement(error); Spool.RecordBody(error);
            }
            finally
            {
                Task? commandActual;
                lock (Spool.gate) { Accepting = false; commandActual = ReadCommand?.Actual; }
                if (commandActual is not null)
                    try { await commandActual.ConfigureAwait(false); }
                    catch (Exception error)
                    { first ??= error; uncertain |= Spool.IsMaterialReadRetirement(error); Spool.RecordBody(error); }
                try { current.Value = Actor.Parent; }
                catch (Exception error) { first ??= error; uncertain = true; Spool.RecordRetirement(error); }
                try
                {
                    lock (Spool.gate)
                    {
                        Live = false; Actor.Active = false;
                        if (!uncertain)
                        {
                            if (!ReferenceEquals(Spool.materialContextRead, this) ||
                                Spool.readGeneration != Generation || ReadCommand is { Active: true } ||
                                ReadCommand?.Actual is { IsCompleted: false }) throw Held();
                            Read!.RetireMaterialScope(this);
                            Spool.readGeneration = checked(Generation + 1);
                            Read = null; borrower = null; Callback = null; ReadCommand = null;
                            Actor.Body = null; Actor.Child = null; Retired = true;
                        }
                        // On uncertain B the Spool retains this one exact graph.
                        // Its credit and destinations cannot be reused or released.
                    }
                }
                catch (Exception error) { first ??= error; uncertain = true; Spool.RecordRetirement(error); }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    internal sealed partial class ContextRead
    {
        private MaterialContextReadScope? materialScope;
        private bool materialReaderIssued, materialReaderClosed;
        internal static ContextRead ReserveForMaterial(PhotoContextSpool spool, Frame frame, long generation,
            MaterialContextReadScope scope) => new(spool, frame, generation)
            { materialScope = scope, materialReaderIssued = true };
        private void RequireMaterialScope()
        {
            if (materialReaderClosed) throw Held();
            if (materialScope is { } scope) spool.RequireMaterialContextReadUse(this, scope);
            else if (materialReaderIssued) throw Held();
        }
        internal void RetireMaterialScope(MaterialContextReadScope exact)
        {
            if (!ReferenceEquals(materialScope, exact)) throw Held();
            materialReaderClosed = true; materialScope = null;
        }
        // Admission only. The actual trusted comparison borrower must include
        // its complete held destination peak and zero/sever its owned arrays
        // before its returned task settles. No source is issued by this method.
        internal void ReserveOwnedComparisonDestinations(long payloadBytes, int referenceDestinations)
        {
            Require();
            if (payloadBytes < 0 || referenceDestinations < 0 || materialScope is not { } scope) throw Held();
            lock (spool.gate)
            {
                spool.RequireMaterialContextReadUse(this, scope);
                if (spool.command is { Active: true } actual &&
                    (!ReferenceEquals(scope.ReadCommand, actual) || !spool.IsCurrentCommand(actual))) throw Held();
                spool.schedule.ReservePhotoMaterialComparisonDestinations(spool, payloadBytes, referenceDestinations);
            }
        }
        private Task<T> RunContextCommandAsync<T>(int tape, Func<Frame, Task<T>> body, CancellationToken token)
        {
            if (materialScope is { } scope) return scope.RunCommandAsync(this, tape, body, token);
            if (materialReaderIssued || materialReaderClosed) throw Held();
            return spool.RunCommandAsync(tape, body, token);
        }
    }
}
