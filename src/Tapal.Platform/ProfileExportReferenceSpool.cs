using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>
/// Three actual registry-issued private scratch tapes. This owns physical data
/// and its consumers; it cannot issue source reads, aliases, Prepared or effects.
/// The registry reserves every descriptor and byte ceiling before any factory.
/// </summary>
public sealed class ProfileExportReferenceSpool : IAsyncDisposable
{
    public enum IndexTape { First = 1, Second = 2 }

    private readonly ProfileExportOutputRegistry registry;
    private readonly ProfileExportAssetLedger? assetLedger;
    private readonly bool scopedHistoricalGeneration;
    private readonly ProfileExportPrivateStage[] tapes;
    private readonly TapeRetirement[] retirements;
    private readonly object gate = new();
    private static readonly AsyncLocal<Frame?> current = new();
    private Frame? command, consumer, failedCommand, failedConsumer;
    private Task? create, close;
    private Exception? firstBodyFailure, firstRetirementFailure;
    private bool created, closing;

    internal ProfileExportReferenceSpool(ProfileExportOutputRegistry registry,
        ProfileExportOutputRegistry.ReferenceSpoolBudget budget, bool scopedHistoricalGeneration = false)
    {
        this.registry = registry; this.scopedHistoricalGeneration = scopedHistoricalGeneration;
        tapes = new ProfileExportPrivateStage[3];
        retirements = new TapeRetirement[3];
        for (var index = 0; index < 3; index++)
        {
            retirements[index] = new TapeRetirement(index);
            tapes[index] = ProfileExportPrivateStage.ReserveReferenceTape(this, index,
                index == 0 ? budget.MaximumRowTapeBytes : budget.MaximumIndexTapeBytes,
                RecordBodyFailure, RecordRetirementFailure);
        }
        registry.RegisterReferenceTapes(this, null,
            [budget.MaximumRowTapeBytes, budget.MaximumIndexTapeBytes, budget.MaximumIndexTapeBytes], tapes);
    }

    internal ProfileExportReferenceSpool(ProfileExportOutputRegistry registry, ProfileExportAssetLedger ledger,
        ProfileExportAssetLedger.AssetLedgerBudget budget)
    {
        this.registry = registry; assetLedger = ledger;
        tapes = new ProfileExportPrivateStage[4]; retirements = new TapeRetirement[4];
        for (var index = 0; index < 4; index++)
        {
            retirements[index] = new TapeRetirement(index);
            tapes[index] = ProfileExportPrivateStage.ReserveAssetReferenceTape(this, index,
                index == 0 ? budget.SourceTapeCeiling : index == 1 ? budget.ReceiptTapeCeiling : budget.IndexTapeCeiling,
                RecordBodyFailure, RecordRetirementFailure);
        }
        registry.RegisterReferenceTapes(this, ledger,
            [budget.SourceTapeCeiling, budget.ReceiptTapeCeiling, budget.IndexTapeCeiling, budget.IndexTapeCeiling], tapes);
    }
    private void RequireRegistry()
    {
        if (registry.HasScopedReferenceRegistration(this)) return;
        if (scopedHistoricalGeneration) { registry.RequireHistoricalReferenceSpool(this); return; }
        if (assetLedger is null) { registry.RequireReferenceSpool(this); return; }
        registry.RequireAssetLedgerSpool(assetLedger, this);
    }
    private void RequireAssetTape(ProfileExportAssetLedger ledger, int tape)
    {
        if (!ReferenceEquals(assetLedger, ledger) || tape is < 0 or > 3) throw Unavailable();
        RequireRegistry();
    }
    internal Task AppendAssetTapeAsync(ProfileExportAssetLedger ledger, int tape,
        ReadOnlyMemory<byte> borrowed, CancellationToken token)
    { RequireAssetTape(ledger, tape); return AppendAsync(tape, borrowed, token); }
    internal Task BeginAssetReadAsync(ProfileExportAssetLedger ledger, int tape, CancellationToken token)
    { RequireAssetTape(ledger, tape); return BeginReadAsync(tape, token); }
    internal Task<int> ReadAssetTapeAsync(ProfileExportAssetLedger ledger, int tape, long offset,
        Memory<byte> destination, CancellationToken token)
    { RequireAssetTape(ledger, tape); return ReadAsync(tape, offset, destination, token); }
    internal Task ResetAssetIndexAsync(ProfileExportAssetLedger ledger, int tape, CancellationToken token)
    {
        RequireAssetTape(ledger, tape); if (tape < 2) throw Unavailable();
        return RunCommandAsync(tape, async frame =>
        {
            var actual = tapes[tape].ResetReferenceIndexAsync(this, token); frame.ActualChild = actual;
            await actual.ConfigureAwait(false);
            registry.NoteReferenceScratchReset(this, tape, tapes[tape]); return true;
        }, token);
    }
    internal Task ResetAssetSelectedPhaseScratchAsync(ProfileExportAssetLedger exactLedger, CancellationToken token)
    {
        RequireAssetTape(exactLedger, 1);
        exactLedger.RequireSelectedPhaseReset(this);
        return RunCommandAsync(1, async frame =>
        {
            frame.SelectedPhaseReset = true;
            var actual = tapes[1].ResetAssetSelectedPhaseScratchAsync(this, token);
            frame.ActualChild = actual; await actual.ConfigureAwait(false);
            registry.NoteReferenceScratchReset(this, 1, tapes[1]); return true;
        }, token);
    }
    internal void RequireCurrentAssetPhaseReset(int tape, ProfileExportPrivateStage actualStage)
    {
        if (assetLedger is null || tape != 1 || !ReferenceEquals(tapes[1], actualStage)) throw Unavailable();
        assetLedger.RequireSelectedPhaseReset(this);
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, this) && frame.Active && frame.Command && frame.Tape == 1 && frame.SelectedPhaseReset)
                return;
        throw Unavailable();
    }

    internal void RequireAssetCopiedSettlement(ProfileExportAssetLedger exactLedger)
    {
        RequireAssetTape(exactLedger, 0); RequireNotCurrentUse();
        lock (gate)
            if (firstRetirementFailure is not null || command is { Active: true } || consumer is { Active: true } ||
                command?.Actual is { IsCompleted: false } || consumer?.Actual is { IsCompleted: false }) throw Unavailable();
    }

    internal long AssetTapeLength(ProfileExportAssetLedger ledger, int tape)
    {
        if (!ReferenceEquals(assetLedger, ledger) || tape is < 0 or > 3) throw Unavailable();
        return tapes[tape].ReferenceLength(this); // Exact bound slot, memory observation only.
    }

    private sealed class Frame(ProfileExportReferenceSpool owner, Frame? parent, int tape, bool command)
    {
        internal readonly ProfileExportReferenceSpool Owner = owner;
        internal readonly Frame? Parent = parent;
        internal readonly int Tape = tape;
        internal readonly bool Command = command;
        internal bool Active, SelectedPhaseReset;
        internal Task? Actual, ActualBody, ActualChild;
    }
    private sealed class TapeRetirement(int index)
    {
        internal readonly int Index = index;
        internal Task? ActualBridge;
        internal ValueTask ActualRetirement;
    }
    private sealed record Admission<T>(Frame Frame, TaskCompletionSource Start, Task<T> Actual);

    public Task CreateAsync(CancellationToken token)
    {
        RequireNotCurrentCommand(); RequireRegistry();
        try
        {
            Admission<bool> admitted;
            lock (gate)
            {
                if (create is not null) return create;
                admitted = ReserveCommandLocked(-1, frame => CreateActualAsync(frame, token), token);
                create = admitted.Actual;
            }
            admitted.Start.TrySetResult(); return admitted.Actual;
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }
    private async Task<bool> CreateActualAsync(Frame frame, CancellationToken token)
    {
        for (var index = 0; index < tapes.Length; index++)
        {
            registry.RequireReferenceTapeFactory(this, index, tapes[index]);
            var actual = tapes[index].CreateAsync(token);
            frame.ActualChild = actual;
            await actual.ConfigureAwait(false);
        }
        lock (gate) created = true;
        return true;
    }

    public Task AppendRowChunkAsync(ReadOnlyMemory<byte> borrowed, CancellationToken token) =>
        AppendAsync(0, borrowed, token);
    public Task AppendIndexChunkAsync(IndexTape index, ReadOnlyMemory<byte> borrowed, CancellationToken token) =>
        AppendAsync(IndexNumber(index), borrowed, token);
    private Task AppendAsync(int tape, ReadOnlyMemory<byte> borrowed, CancellationToken token) =>
        RunCommandAsync(tape, async frame =>
        {
            registry.ReserveReferenceTapeGrowth(this, tape, checked(tapes[tape].ReferenceLength(this) + borrowed.Length));
            var actual = tapes[tape].WriteAsync(borrowed, token);
            frame.ActualChild = actual;
            await actual.ConfigureAwait(false); return true;
        }, token);

    public Task BeginRowReadPassAsync(CancellationToken token) => BeginReadAsync(0, token);
    public Task BeginIndexReadPassAsync(IndexTape index, CancellationToken token) => BeginReadAsync(IndexNumber(index), token);
    private Task BeginReadAsync(int tape, CancellationToken token) =>
        RunCommandAsync(tape, async frame =>
        {
            var actual = tapes[tape].BeginReferenceReadAsync(this, token);
            frame.ActualChild = actual;
            await actual.ConfigureAwait(false); return true;
        }, token);

    /// <summary>The actual stage reads into its own retained chunk, then copies
    /// to this awaited caller-owned destination. No caller memory reaches SDK I/O.</summary>
    public Task<int> ReadRowChunkAsync(long offset, Memory<byte> retainedDestination, CancellationToken token) =>
        ReadAsync(0, offset, retainedDestination, token);
    public Task<int> ReadIndexChunkAsync(IndexTape index, long offset, Memory<byte> retainedDestination, CancellationToken token) =>
        ReadAsync(IndexNumber(index), offset, retainedDestination, token);
    private Task<int> ReadAsync(int tape, long offset, Memory<byte> retainedDestination, CancellationToken token) =>
        RunCommandAsync(tape, async frame =>
        {
            var actual = tapes[tape].ReadReferenceChunkAsync(this, offset, retainedDestination, token);
            frame.ActualChild = actual;
            return await actual.ConfigureAwait(false);
        }, token);

    /// <summary>Only one of the two privately bound index slots can be reset.
    /// Serial actual command admission joins its preceding read before the reset.</summary>
    public Task ResetIndexPassAsync(IndexTape index, CancellationToken token) =>
        RunCommandAsync(IndexNumber(index), async frame =>
        {
            if (frame.Tape == 0) throw Unavailable();
            var actual = tapes[frame.Tape].ResetReferenceIndexAsync(this, token);
            frame.ActualChild = actual;
            await actual.ConfigureAwait(false);
            registry.NoteReferenceScratchReset(this, frame.Tape, tapes[frame.Tape]); return true;
        }, token);

    private int IndexNumber(IndexTape index)
    {
        var number = (int)index;
        if (number is >= 1 and <= 2) return number;
        var error = Unavailable(); RecordBodyFailure(error); throw error;
    }

    public long RowTapeLength => tapes[0].ReferenceLength(this);
    public long GetIndexTapeLength(IndexTape index)
    {
        var number = (int)index;
        if (number is < 1 or > 2) throw Unavailable();
        return tapes[number].ReferenceLength(this);
    }

    /// <summary>Retains an actual data borrower before invoking it. This callback
    /// consumes physical data only; it is never a source or publication issuer.</summary>
    public Task<T> RunRetainedUseAsync<T>(Func<Task<T>> actualConsumer, CancellationToken token)
    {
        RequireNotCurrentUse(); RequireRegistry();
        ArgumentNullException.ThrowIfNull(actualConsumer);
        try
        {
            Admission<T> admitted;
            lock (gate)
            {
                RequireAdmission(token);
                if (!created || consumer is { Active: true } || consumer?.Actual is { IsCompleted: false } ||
                    command is { Active: true } || command?.Actual is { IsCompleted: false }) throw Unavailable();
                admitted = ReserveLocked(-1, false, _ =>
                { token.ThrowIfCancellationRequested(); return actualConsumer(); });
                consumer = admitted.Frame;
            }
            admitted.Start.TrySetResult(); return admitted.Actual;
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }

    private Task<T> RunCommandAsync<T>(int tape, Func<Frame, Task<T>> producer, CancellationToken token)
    {
        RequireNotCurrentCommand(); RequireRegistry();
        try
        {
            Admission<T> admitted;
            lock (gate)
            {
                if (!created || tape < 0 || (assetLedger is null ? tape > 2 : tape >= tapes.Length) ||
                    (consumer is { Active: true } || consumer?.Actual is { IsCompleted: false }) && !IsCurrentConsumer())
                    throw Unavailable();
                admitted = ReserveCommandLocked(tape, producer, token);
            }
            admitted.Start.TrySetResult(); return admitted.Actual;
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }
    private Admission<T> ReserveCommandLocked<T>(int tape, Func<Frame, Task<T>> producer, CancellationToken token)
    {
        RequireAdmission(token);
        if (command is { Active: true } || command?.Actual is { IsCompleted: false }) throw Unavailable();
        var admitted = ReserveLocked(tape, true, producer);
        command = admitted.Frame;
        return admitted;
    }
    private Admission<T> ReserveLocked<T>(int tape, bool isCommand, Func<Frame, Task<T>> producer)
    {
        var frame = new Frame(this, current.Value, tape, isCommand);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunActualAsync(frame, start.Task, producer);
        var admitted = new Admission<T>(frame, start, actual);
        frame.Actual = actual; frame.Active = true;
        return admitted; // Blocked actual bridge and all memory precede publication.
    }
    private async Task<T> RunActualAsync<T>(Frame frame, Task start, Func<Frame, Task<T>> producer)
    {
        await start.ConfigureAwait(false); Exception? first = null; T? known = default;
        try
        {
            current.Value = frame;
            var actual = producer(frame); frame.ActualBody = actual;
            known = await actual.ConfigureAwait(false);
        }
        catch (Exception error) { first = error; RecordBodyFailure(error); }
        finally
        {
            try { current.Value = frame.Parent; }
            catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            lock (gate)
            {
                frame.Active = false;
                if (first is not null)
                {
                    if (frame.Command) failedCommand ??= frame;
                    else failedConsumer ??= frame;
                }
            }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return known!;
    }
    private void RequireAdmission(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (closing || firstBodyFailure is not null || firstRetirementFailure is not null) throw Unavailable();
    }
    internal void RequireCurrentStageCommand(int tape, ProfileExportPrivateStage actual)
    {
        if ((uint)tape >= (uint)tapes.Length || !ReferenceEquals(tapes[tape], actual)) throw Unavailable();
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, this) && frame.Active && frame.Command &&
                (frame.Tape == -1 || frame.Tape == tape)) return;
        throw Unavailable();
    }
    private bool IsCurrentConsumer()
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame, consumer) && frame.Active && !frame.Command) return true;
        return false;
    }
    private void RequireNotCurrentCommand()
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, this) && frame.Active && frame.Command) throw Unavailable();
    }
    internal void RequireNotCurrentUse()
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, this) && frame.Active) throw Unavailable();
    }
    private void RecordBodyFailure(Exception error)
    {
        if (registry.IsRecordedCaptureRetirement(error)) { RecordRetirementFailure(error); return; }
        lock (gate)
        { if (ReferenceEquals(error, firstRetirementFailure)) return; firstBodyFailure ??= error; }
        registry.RecordBodyFailure(error);
    }
    private void RecordRetirementFailure(Exception error)
    {
        lock (gate) firstRetirementFailure ??= error;
        registry.RecordRetirementFailure(error);
    }

    /// <summary>Cached physical-only retirement. Historical body A is not B.</summary>
    public ValueTask DisposeAsync()
    {
        RequireNotCurrentUse(); RequireRegistry();
        TaskCompletionSource start; Task actual;
        lock (gate)
        {
            if (close is not null) return new(close);
            var actualCommand = command?.Actual; var actualConsumer = consumer?.Actual;
            var frame = new Frame(this, current.Value, -1, true);
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = CloseActualAsync(frame, start.Task, actualCommand, actualConsumer);
            frame.Actual = actual; frame.Active = true; closing = true; close = actual;
        }
        start.TrySetResult(); return new(actual);
    }
    private async Task CloseActualAsync(Frame frame, Task start, Task? actualCommand, Task? actualConsumer)
    {
        await start.ConfigureAwait(false); Exception? first = null;
        try
        {
            current.Value = frame;
            if (actualConsumer is not null)
                try { await actualConsumer.ConfigureAwait(false); } catch { /* Body A retained before join. */ }
            if (actualCommand is not null)
                try { await actualCommand.ConfigureAwait(false); } catch { /* Body A retained before join. */ }
            lock (gate) first = firstRetirementFailure;
            if (first is null)
                for (var index = tapes.Length - 1; index >= 0; index--)
                    try { await RetireTapeAsync(retirements[index]).ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
        }
        catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
        finally
        {
            try { current.Value = frame.Parent; }
            catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            lock (gate) frame.Active = false;
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private Task RetireTapeAsync(TapeRetirement retirement)
    {
        TaskCompletionSource start; Task actual;
        lock (gate)
        {
            if (retirement.ActualBridge is { } existing) return existing;
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = RetireTapeActualAsync(retirement, start.Task);
            retirement.ActualBridge = actual;
        }
        start.TrySetResult(); return actual;
    }
    private async Task RetireTapeActualAsync(TapeRetirement retirement, Task start)
    {
        await start.ConfigureAwait(false);
        try
        {
            retirement.ActualRetirement = tapes[retirement.Index].DisposeAsync();
            await retirement.ActualRetirement.ConfigureAwait(false);
            registry.NoteReferenceTapePhysicalClose(this, retirement.Index, tapes[retirement.Index]);
        }
        catch (Exception error) { RecordRetirementFailure(error); throw; }
    }
    internal bool IsConfirmedClosedHistoricalGeneration(ProfileExportOutputRegistry exact)
    {
        lock (gate) return scopedHistoricalGeneration && ReferenceEquals(registry, exact) &&
            close is { IsCompletedSuccessfully: true } && firstRetirementFailure is null &&
            retirements.All(static retirement => retirement.ActualBridge is { IsCompletedSuccessfully: true });
    }
    internal void RequireConfirmedPhysicalRetirement()
    {
        RequireNotCurrentUse();
        lock (gate)
        {
            if (close is not { IsCompletedSuccessfully: true } || firstRetirementFailure is not null ||
                retirements.Any(retirement => retirement.ActualBridge is not { IsCompletedSuccessfully: true }))
                throw Unavailable();
        }
    }
    private static InvalidOperationException Unavailable() => new("The actual private reference-spool owner or serial operation is unavailable.");
}
