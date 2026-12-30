using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static Innvt.Framework.Platform.Desktop.Storage.Windows.WindowsStorageNative;

namespace Tapal.Platform;

public sealed partial class ProfileManagedBlobSourceRead
{
    /// <summary>Application-owned census credits, never source or effect authority.</summary>
    /// <remarks>Source names are charged cumulatively. Working credit covers known
    /// application byte/reference destinations and retained decoded UTF16 name
    /// payloads while actually held; it is not a CLR heap/GC limit. Object headers,
    /// task/encoding/HashSet bucket capacity and pure admission normalization are
    /// separately target-qualified. Caller source/global planning supplies limits.</remarks>
    public sealed record CensusBudget(int MaximumDepth, int MaximumOpenFileDescriptors,
        long MaximumEntries, long MaximumSourceNameBytes, long MaximumWorkingBytes)
    {
        // Opt-in count/input admission only; null preserves all original callers.
        public long? MaximumFiles {get;init;}
        public long? MaximumPhysicalBytes {get;init;}
    }
    public sealed record CensusEntry(IReadOnlyList<string> RelativeComponents, bool Directory, long PhysicalLength);
    public sealed record CensusObservation(bool RootPresent, long ObservedEntries, long ObservedFiles,
        long ObservedDirectories, long ObservedPhysicalBytes);
    public enum CensusTraversal { Recursive = 0, TopLevelOnly = 1 }

    // Explicit source inventory mode; the original four-argument entry below
    // and its recursive callers keep their exact default contract.
    public static Census ReserveCensus(string existingManagedRoot, CensusBudget budget,
        CensusTraversal traversal, Action<Exception> rawBodyObserver, Action<Exception> physicalRetirementObserver)
    {
        if (traversal == CensusTraversal.Recursive)
            return ReserveCensus(existingManagedRoot, budget, rawBodyObserver, physicalRetirementObserver);
        if (traversal != CensusTraversal.TopLevelOnly || budget is null || budget.MaximumDepth != 1)
            throw Invalid();
        var actual = ReserveCensus(existingManagedRoot, budget, rawBodyObserver, physicalRetirementObserver);
        actual.SelectTopLevelOnly(); // Pure selection before any cursor/native factory.
        return actual;
    }

    /// <summary>Memory-only, existing-only source reservation. Retain before RunAsync.</summary>
    public static Census ReserveCensus(string existingManagedRoot, CensusBudget budget,
        Action<Exception> rawBodyObserver, Action<Exception> physicalRetirementObserver)
    {
        ArgumentNullException.ThrowIfNull(budget); ArgumentNullException.ThrowIfNull(rawBodyObserver);
        ArgumentNullException.ThrowIfNull(physicalRetirementObserver);
        if (budget.MaximumDepth is < 1 or > 4096 || budget.MaximumOpenFileDescriptors < 2 ||
            budget.MaximumEntries < 0 || budget.MaximumSourceNameBytes < 0 || budget.MaximumWorkingBytes < 0 ||
            budget.MaximumFiles is <0 || budget.MaximumPhysicalBytes is <0)
            throw Invalid();
        // Original memory-only root admission supplies the same aliases, name,
        // platform and volume policy. This object never starts a named read.
        // Preflight known returned admission arrays before the unchanged named
        // Reserve allocates them. A valid Unix scalar uses at most3 UTF8 bytes
        // per UTF16 unit; Windows adds the exact four-character extended prefix.
        // This bound does not claim CLR/normalization transient heap coverage.
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS() && !OperatingSystem.IsIOS() &&
            !OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid()) throw Unsupported();
        if (IntPtr.Size != 8 || (OperatingSystem.IsWindows() && !OperatingSystem.IsWindowsVersionAtLeast(10))) throw Unsupported();
        if (existingManagedRoot is null || existingManagedRoot.Length is < 1 or > 32760) throw Invalid();
        const string admissionName = ".census-admission";
        var maximumRootName = OperatingSystem.IsWindows()
            ? checked(2L * (existingManagedRoot.Length + 4) + 2)
            : checked(3L * existingManagedRoot.Length + 1);
        var maximumAdmission = checked(maximumRootName + (OperatingSystem.IsWindows() ? 65536 : 0) + 2L * 32 +
            (OperatingSystem.IsWindows() ? 2L * admissionName.Length + 2 : admissionName.Length + 1) + 2L * IntPtr.Size);
        var fixedReferences = checked(2L * (budget.MaximumDepth + 1) * IntPtr.Size);
        var leafReferences = checked(2L * 64 * IntPtr.Size);
        if (checked(maximumAdmission + IntPtr.Size + fixedReferences + leafReferences) > budget.MaximumWorkingBytes) throw Invalid();
        var admitted = Reserve(existingManagedRoot, new[] { admissionName }, rawBodyObserver, physicalRetirementObserver);
        return new(admitted, budget, rawBodyObserver, physicalRetirementObserver);
    }

    /// <summary>One actual retained root and depth-first cursor producer.</summary>
    public sealed class Census : IAsyncDisposable
    {
        private readonly object gate = new();
        private readonly CensusBudget budget;
        private readonly Action<Exception> bodyObserver, retirementObserver;
        private CensusNode?[] stack = [];
        private string?[] names = [];
        private ProfileManagedBlobSourceRead? retainedAdmission;
        private long admissionCredits, fixedReferenceCredits;
        private static readonly AsyncLocal<CensusFrame?> active = new();
        private readonly Node rootAdmission;
        private readonly CensusNode rootOwner;
        private Task? producer, close, closeRunner;
        private Exception? firstBody, firstRetirement;
        private int depth, descriptors;
        private long workingBytes, entries, files, directories, physicalBytes, sourceNames;
        private CensusNode? leaf;
        private bool rootPresent;
        private bool topLevelOnly;
        internal void SelectTopLevelOnly()
        {
            lock (gate)
            {
                if (producer is not null || close is not null || topLevelOnly) throw Invalid();
                topLevelOnly = true;
            }
        }

        internal Census(ProfileManagedBlobSourceRead admitted, CensusBudget budget, Action<Exception> body, Action<Exception> retirement)
        {
            retainedAdmission = admitted; rootAdmission = admitted.nodes[0];
            this.budget = budget; bodyObserver = body; retirementObserver = retirement;
            admissionCredits = checked((long)admitted.nodes.Length * IntPtr.Size);
            foreach (var node in admitted.nodes)
                admissionCredits = checked(admissionCredits + node.NameBytes.LongLength + node.VolumeName.LongLength + node.FinalPath.LongLength);
            ChargeBytes(admissionCredits); // Actual retained result of the separately preflighted pure admission.
            fixedReferenceCredits = checked(2L * (budget.MaximumDepth + 1) * IntPtr.Size);
            ChargeBytes(fixedReferenceCredits); // Before both actual reference-array factories.
            stack = new CensusNode?[checked(budget.MaximumDepth + 1)]; names = new string?[budget.MaximumDepth + 1];
            rootOwner = new CensusNode(this, rootAdmission, null);
        }

        public Task<CensusObservation> RunAsync(
            Func<CensusEntry, FileStream?, LeafResources, CancellationToken, Task> actualConsumer,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(actualConsumer);
            return StartRunAsync(actualConsumer, 1, null, null, null, cancellationToken);
        }

        // One retained producer, never another root admission. The caller owns
        // phase settlement; these callbacks do not themselves grant material access.
        // All original budgets cover cumulative work across the selected passes.
        public Task<CensusObservation> RunRetainedPassesAsync(int passCount,
            Func<int, CensusEntry, FileStream?, LeafResources, CancellationToken, Task> actualConsumer,
            Func<int, CancellationToken, Task> completePass,
            Func<int, Func<CancellationToken, Task>, CancellationToken, Task> runPass, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(actualConsumer); ArgumentNullException.ThrowIfNull(completePass);
            ArgumentNullException.ThrowIfNull(runPass);
            if (passCount is not (2 or 3) || topLevelOnly) throw Invalid();
            return StartRunAsync(null, passCount, actualConsumer, completePass, runPass, cancellationToken);
        }

        private Task<CensusObservation> StartRunAsync(
            Func<CensusEntry, FileStream?, LeafResources, CancellationToken, Task>? actualConsumer, int passCount,
            Func<int, CensusEntry, FileStream?, LeafResources, CancellationToken, Task>? phasedConsumer,
            Func<int, CancellationToken, Task>? completePass,
            Func<int, Func<CancellationToken, Task>, CancellationToken, Task>? runPass, CancellationToken cancellationToken)
        {
            RequireNotCurrentProducer();
            cancellationToken.ThrowIfCancellationRequested(); TaskCompletionSource start; Task<CensusObservation> actual;
            lock (gate)
            {
                if (producer is not null || close is not null) throw Invalid();
                if (passCount != 1)
                {
                    // Selected per-pass closure/start/task control is held before
                    // those factories; actual CLR heap remains target-qualified.
                    var phaseReferences = checked(4096L * passCount + 11L * passCount * IntPtr.Size);
                    ChargeBytes(phaseReferences); fixedReferenceCredits = checked(fixedReferenceCredits + phaseReferences);
                }
                var frame = new CensusFrame(this, active.Value);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = ProduceAsync(frame, start.Task, actualConsumer, passCount, phasedConsumer, completePass, runPass, cancellationToken);
                frame.Active = true; frame.Actual = actual; producer = actual;
            }
            start.TrySetResult(); return actual;
        }

        private async Task<CensusObservation> ProduceAsync(CensusFrame frame, Task start,
            Func<CensusEntry, FileStream?, LeafResources, CancellationToken, Task>? consumer, int passCount,
            Func<int, CensusEntry, FileStream?, LeafResources, CancellationToken, Task>? phasedConsumer,
            Func<int, CancellationToken, Task>? completePass,
            Func<int, Func<CancellationToken, Task>, CancellationToken, Task>? runPass, CancellationToken token)
        {
            Exception? first = null; CensusObservation? result = null; var missingRootRetired = false;
            try
            {
                await start.ConfigureAwait(false); active.Value = frame;
                var root = rootOwner; stack[0] = root;
                async Task TraversePassAsync(int traversalPass, CancellationToken passToken)
                {
                    if (!rootPresent)
                    {
                        RequireRetiredMissingRoot(passToken);
                        if (traversalPass == 0) result = new(false, entries, files, directories, physicalBytes);
                        return; // Actual native absence plus original close; no cursor EOF is claimed.
                    }
                    if (traversalPass != 0) root.RestartCursor(passToken);
                    var selectedConsumer = consumer ?? ((CensusEntry entry, FileStream? stream, LeafResources resources, CancellationToken cancelled) =>
                        phasedConsumer!(traversalPass, entry, stream, resources, cancelled));
                    while (true)
                    {
                        passToken.ThrowIfCancellationRequested(); var directory = stack[depth]!;
                        var next = directory.Next(passToken);
                        if (next is null)
                        {
                            directory.Verify(passToken, verifyDirectoryContents: true);
                            if (depth == 0 && passCount != 1) break; // Same root/cursor survives phase settlement.
                            await directory.DisposeAsync().ConfigureAwait(false); stack[depth] = null;
                            if (depth == 0) break;
                            names[depth] = null; --depth; continue;
                        }
                        var (name, isDirectory) = next.Value;
                        if(!isDirectory&&budget.MaximumFiles is { } fileLimit&&files>=fileLimit)throw Invalid();
                        if (depth + 1 > budget.MaximumDepth) throw Invalid();
                        names[depth + 1] = name;
                        var child = new CensusNode(this, null, directory); leaf = child;
                        child.SetName(name, isDirectory); // Held child before any native/name-pin factory.
                        var components = child.ReserveComponents(checked(depth + 1));
                        long nameBytes = 0;
                        for (var i = 0; i < components.Length; i++)
                        {
                            components[i] = names[i + 1]!;
                            nameBytes = checked(nameBytes + new UTF8Encoding(false, true).GetByteCount(components[i]) + 1);
                        }
                        if (entries >= budget.MaximumEntries || nameBytes > budget.MaximumSourceNameBytes - sourceNames) throw Invalid();
                        child.OpenChild(passToken); // Native current-name state, never a supplied fact reopen.
                        // Length is genuine opened descriptor metadata. Its original
                        // FD/stat debit precedes this check; no stream/read/copy starts yet.
                        if(!isDirectory&&budget.MaximumPhysicalBytes is { } inputLimit&&child.Length>inputLimit-physicalBytes)throw Invalid();
                        sourceNames = checked(sourceNames + nameBytes); entries = checked(entries + 1);
                        if (isDirectory) directories = checked(directories + 1);
                        else { files = checked(files + 1); physicalBytes = checked(physicalBytes + child.Length); }
                        child.Entry = new(Array.AsReadOnly(components), isDirectory, child.Length);
                        await child.ConsumeAsync(selectedConsumer, passToken).ConfigureAwait(false);
                        child.Verify(passToken, verifyDirectoryContents: false);
                        if (isDirectory && !topLevelOnly)
                        {
                            child.StartCursor(passToken); stack[++depth] = child; leaf = null;
                        }
                        else
                        {
                            // Top-level directories are real opened/verified children,
                            // retired without a descendant cursor or subtree-absence fact.
                            await child.DisposeAsync().ConfigureAwait(false); leaf = null; names[depth + 1] = null;
                        }
                    }
                    // Observation is distinct first-pass source inventory. The
                    // counters keep accumulating all later traversal/read work;
                    // no pass resets or multiplies a caller's admitted allowance.
                    if (traversalPass == 0) result = new(rootPresent, entries, files, directories, physicalBytes);
                }
                void RequireRetiredMissingRoot(CancellationToken actualToken)
                {
                    token.ThrowIfCancellationRequested(); actualToken.ThrowIfCancellationRequested();
                    lock (gate)
                        if (!missingRootRetired || rootPresent || !root.CloseAdmitted || stack[0] is not null ||
                            leaf is not null || descriptors != 0 || entries != 0 || files != 0 || directories != 0 || physicalBytes != 0 ||
                            close is not null || firstBody is not null || firstRetirement is not null ||
                            !frame.Active || !ReferenceEquals(frame.Actual, producer)) throw Invalid();
                    for (var actualFrame = active.Value; actualFrame is not null; actualFrame = actualFrame.Parent)
                        if (ReferenceEquals(actualFrame, frame) && actualFrame.Active && ReferenceEquals(actualFrame.Owner, this)) return;
                    throw Invalid();
                }
                async Task RunOwnedPassAsync(int selectedPass)
                {
                    if (!rootPresent) RequireRetiredMissingRoot(token); // Before the original wrapper's factories.
                    var accepting = true; var sourcePassComplete = false;
                    Task? actualTraversal = null; Exception? firstPassFailure = null;
                    async Task RunActualTraversalAsync(Task begin, CancellationToken actualToken)
                    {
                        try
                        {
                            await begin.ConfigureAwait(false);
                            await TraversePassAsync(selectedPass, actualToken).ConfigureAwait(false);
                            lock (gate) sourcePassComplete = true; // Real EOF/descendant retirement or this owner's confirmed missing-root close.
                        }
                        catch (Exception error)
                        {
                            lock (gate) firstPassFailure ??= error;
                            throw;
                        }
                    }
                    Task StartExactTraversal(CancellationToken actualToken)
                    {
                        TaskCompletionSource begin; Task actual;
                        lock (gate)
                        {
                            if (!accepting) throw Invalid(); // Stale retained callback cannot start IO.
                            if (actualTraversal is not null)
                            {
                                var refusal = Invalid(); firstPassFailure ??= refusal;
                                throw refusal; // Even a swallowed duplicate refuses phase completion.
                            }
                            begin = new(TaskCreationOptions.RunContinuationsAsynchronously);
                            actual = RunActualTraversalAsync(begin.Task, actualToken);
                            actualTraversal = actual; // Owned real Task before restart/child factories.
                        }
                        begin.TrySetResult(); return actual;
                    }
                    try { await runPass!(selectedPass, StartExactTraversal, token).ConfigureAwait(false); }
                    catch (Exception error) { lock (gate) firstPassFailure ??= error; }
                    finally
                    {
                        Task? exact;
                        lock (gate)
                        {
                            accepting = false;
                            exact = actualTraversal;
                            if (firstPassFailure is null &&
                                (exact is null || !sourcePassComplete || !exact.IsCompletedSuccessfully))
                                firstPassFailure = Invalid();
                        }
                        // A wrapper may return/fault after starting real IO.
                        // Join it before original producer/root retirement;
                        // incomplete/omitted work never grants completePass.
                        if (exact is not null)
                            try { await exact.ConfigureAwait(false); }
                            catch (Exception error) { lock (gate) firstPassFailure ??= error; }
                    }
                    if (firstPassFailure is { } held) ExceptionDispatchInfo.Capture(held).Throw();
                }
                if (root.OpenRoot(token))
                {
                    rootPresent = true; root.StartCursor(token);
                    for (var pass = 0; pass < passCount; ++pass)
                    {
                        if (runPass is null) await TraversePassAsync(pass, token).ConfigureAwait(false);
                        else await RunOwnedPassAsync(pass).ConfigureAwait(false);
                        if (completePass is not null) await completePass(pass, token).ConfigureAwait(false);
                        if (passCount != 1) root.Verify(token, verifyDirectoryContents: true);
                    }
                    if (passCount != 1) { await root.DisposeAsync().ConfigureAwait(false); stack[0] = null; }
                }
                else
                {
                    await root.DisposeAsync().ConfigureAwait(false); stack[0] = null;
                    missingRootRetired = true; // Set only after genuine OpenRoot(false) and its cached physical close.
                    if (completePass is not null)
                        for (var pass = 0; pass < passCount; ++pass)
                        {
                            await RunOwnedPassAsync(pass).ConfigureAwait(false);
                            await completePass(pass, token).ConfigureAwait(false);
                        }
                }
                result ??= new(rootPresent, entries, files, directories, physicalBytes);
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                try { active.Value = frame.Parent; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                frame.Active = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result!;
        }

        public void RequireNotCurrentProducer()
        {
            for (var frame = active.Value; frame is not null; frame = frame.Parent)
                if (frame.Active && ReferenceEquals(frame.Owner, this)) throw Invalid();
        }
        private void RequireConsumer(LeafResources exact)
        {
            for (var frame = active.Value; frame is not null; frame = frame.Parent)
                if (frame.Active && ReferenceEquals(frame.Owner, this) && ReferenceEquals(frame.Consumer, exact)) return;
            throw Invalid();
        }
        /// <summary>Only the actual current tuple can issue a same-stream child.
        /// The child owns reads/strategy retirement, never its enclosing callback/node.</summary>
        public BorrowedLeafRead ReserveBorrowedLeaf(CensusEntry exactEntry, FileStream exactFile, LeafResources exactResources)
        {
            RequireConsumer(exactResources);
            lock (gate)
            {
                var actual = leaf ?? throw Invalid();
                if (closingLeaf(actual) || exactEntry.Directory || !ReferenceEquals(actual.Entry, exactEntry) ||
                    !ReferenceEquals(actual.Dependencies, exactResources) || !ReferenceEquals(actual.ActualStream, exactFile)) throw Invalid();
                actual.BorrowedRead.Admit(); return actual.BorrowedRead;
            }
        }
        private static bool closingLeaf(CensusNode node) => node.CloseAdmitted;

        private void RequireNotConsumer(LeafResources exact)
        {
            for (var frame = active.Value; frame is not null; frame = frame.Parent)
                if (frame.Active && ReferenceEquals(frame.Owner, this) && ReferenceEquals(frame.Consumer, exact)) throw Invalid();
        }
        private void RecordBody(Exception error)
        { lock (gate) firstBody ??= error; try { bodyObserver(error); } catch { } }
        private void RecordRetirement(Exception error)
        { lock (gate) firstRetirement ??= error; try { retirementObserver(error); } catch { } }
        private void ChargeBytes(long count)
        {
            if (count < 0 || count > budget.MaximumWorkingBytes - workingBytes) throw Invalid();
            workingBytes = checked(workingBytes + count);
        }
        private void ReturnBytes(long count) => workingBytes = checked(workingBytes - count);
        private void ChargeDescriptor()
        { if (descriptors >= budget.MaximumOpenFileDescriptors) throw Invalid(); descriptors++; }
        private void ReturnDescriptor() => descriptors--;

        public ValueTask DisposeAsync()
        {
            RequireNotCurrentProducer(); TaskCompletionSource completion; CensusFrame frame; Task? actual;
            lock (gate)
            {
                if (close is not null) return new(close);
                frame = new(this, active.Value) { Active = true };
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously); actual = producer; close = completion.Task;
            }
            try { closeRunner = CloseAsync(actual, frame, completion); }
            catch (Exception error) { RecordRetirement(error); frame.Active = false; completion.TrySetException(error); }
            return new(completion.Task);
        }
        private async Task CloseAsync(Task? actual, CensusFrame frame, TaskCompletionSource completion)
        {
            Exception? first = null;
            try
            {
                active.Value = frame;
                if (actual is not null) try { await actual.ConfigureAwait(false); } catch { /* Actual body A is independent. */ }
                if (leaf is { } child) { await child.DisposeAsync().ConfigureAwait(false); leaf = null; }
                for (var i = stack.Length - 1; i >= 0; i--)
                    if (stack[i] is { } directory) { await directory.DisposeAsync().ConfigureAwait(false); stack[i] = null; }
                // A failed exact child never reaches parent/root or dependent memory release.
                await rootOwner.DisposeAsync().ConfigureAwait(false);
                if (retainedAdmission is { } admitted)
                {
                    // Root was retired exactly once by rootOwner; only the unused
                    // pure dummy admission needs its own memory retirement here.
                    for (var i = 1; i < admitted.nodes.Length; i++) admitted.nodes[i].CloseMemory();
                    retainedAdmission = null; ReturnBytes(admissionCredits); admissionCredits = 0;
                }
                Array.Clear(names); names = []; stack = [];
                ReturnBytes(fixedReferenceCredits); fixedReferenceCredits = 0;
                lock (gate) first = firstRetirement;
            }
            catch (Exception error) { RecordRetirement(error); lock (gate) first = firstRetirement ?? error; }
            finally
            {
                try { active.Value = frame.Parent; }
                catch (Exception error) { RecordRetirement(error); first ??= error; }
                frame.Active = false;
            }
            if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
        }

        private sealed class CensusFrame(Census owner, CensusFrame? parent)
        {
            internal readonly Census Owner = owner; internal readonly CensusFrame? Parent = parent;
            internal LeafResources? Consumer; internal bool Active; internal Task? Actual;
        }

        /// <summary>Privately issued per-entry dependency custody, held before the entry opens.</summary>
        /// <remarks>Retain concrete helper/provider/output-child owners before their factories.
        /// This loan never joins the enclosing callback, capture read or output registry.</remarks>
        public sealed class LeafResources : IAsyncDisposable
        {
            private readonly Census owner;
            private readonly object gate = new();
            private IAsyncDisposable?[] resources = [];
            private Task?[] retirements = [];
            private long referenceCredits;
            private readonly TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task runner;
            private int count; private bool closing; private Exception? first;
            internal LeafResources(Census owner)
            {
                this.owner = owner; referenceCredits = checked(2L * 64 * IntPtr.Size);
                owner.ChargeBytes(referenceCredits); // Before either actual array allocation.
                resources = new IAsyncDisposable?[64]; retirements = new Task?[64];
                runner = CloseAsync();
            }
            public void Retain(IAsyncDisposable exactOwner)
            {
                ArgumentNullException.ThrowIfNull(exactOwner); owner.RequireConsumer(this);
                lock (gate)
                {
                    if (closing || count == resources.Length) throw Invalid();
                    for (var i = 0; i < count; i++) if (ReferenceEquals(resources[i], exactOwner)) return;
                    resources[count++] = exactOwner;
                }
            }
            public ValueTask DisposeAsync()
            {
                owner.RequireNotConsumer(this);
                lock (gate) closing = true;
                start.TrySetResult(); return new(completion.Task);
            }
            private async Task CloseAsync()
            {
                CensusFrame? frame = null;
                try
                {
                    await start.Task.ConfigureAwait(false);
                    frame = new(owner, active.Value) { Consumer = this, Active = true };
                    active.Value = frame;
                    for (var i = count - 1; i >= 0; i--)
                    {
                        try
                        {
                            // This bridge and the real owner remain held if Dispose/await admission fails.
                            retirements[i] = RetireAsync(resources[i]!);
                            await retirements[i]!.ConfigureAwait(false); resources[i] = null;
                        }
                        catch (Exception error) { first ??= error; owner.RecordRetirement(error); }
                    }
                }
                catch (Exception error) { first ??= error; owner.RecordRetirement(error); }
                finally
                {
                    if (frame is not null)
                    {
                        try { active.Value = frame.Parent; }
                        catch (Exception error) { first ??= error; owner.RecordRetirement(error); }
                        frame.Active = false;
                    }
                }
                try
                {
                    if (first is null)
                    {
                        // Failed owner/tasks remain held; successful real joins
                        // permit retiring these exact reference destinations.
                        Array.Clear(retirements); resources = []; retirements = [];
                        owner.ReturnBytes(referenceCredits); referenceCredits = 0;
                    }
                }
                catch (Exception error) { first ??= error; owner.RecordRetirement(error); }
                if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
            }
            private static async Task RetireAsync(IAsyncDisposable actual) => await actual.DisposeAsync().ConfigureAwait(false);
        }

        private sealed class CensusNode : IAsyncDisposable
        {
            internal readonly Census owner;
            private readonly CensusNode? parent;
            private Node? node;
            private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource closeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task closeProducer;
            internal readonly LeafResources Dependencies;
            internal CensusEntry? Entry;
            private FileStream? stream;
            private SafeFileHandle? borrowed;
            private Task? consumer;
            private readonly TaskCompletionSource streamCloseStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource streamCloseCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task streamCloseRunner;
            internal readonly BorrowedLeafRead BorrowedRead;
            internal bool CloseAdmitted;
            internal FileStream? ActualStream => stream;
            private ValueTask actualStreamClose;
            private IntPtr cursor, queryBuffer, ioPointer, handlePointer, attributesPointer;
            private byte[]? nameBuffer;
            private GCHandle namePin;
            private int queryOffset, queryLength;
            private long credits;
            private string[] components = [];
            private string? pendingName;
            private long pendingNameCredits, observedNameCredits;
            private int restarts;
            private bool restartWindows;
            private bool descriptorCharged, cursorDescriptorCharged;
            private readonly IOException unsettledNativeCall = new("The actual census native invocation did not return a confirmed synchronous result.");
            private readonly HashSet<string> observedNames = new(StringComparer.Ordinal);
            private Exception? nativeUncertainty;
            private UnixObservation initialUnix;
            private WindowsObservation initialWindows;

            internal CensusNode(Census owner, Node? root, CensusNode? parent)
            {
                this.owner = owner; this.parent = parent; node = root;
                Dependencies = new(owner); BorrowedRead = new(owner, this);
                streamCloseRunner = CloseStreamActualAsync(); closeProducer = CloseAsync();
            }
            internal long Length => node!.Directory ? 0 : OperatingSystem.IsWindows() ? node.Snapshot.Length : checked((long)node.UnixSnapshot.Length);
            internal void Charge(long count) { owner.ChargeBytes(count); credits = checked(credits + count); }
            internal void SetName(string name, bool directory)
            {
                ValidateComponent(name);
                var count = OperatingSystem.IsWindows() ? checked(new UnicodeEncoding(false, false, true).GetByteCount(name) + 2) : checked(new UTF8Encoding(false, true).GetByteCount(name) + 1);
                Charge(checked(count + 32)); node = new Node(name, directory);
            }
            internal string[] ReserveComponents(int count)
            {
                Charge(checked((long)count * IntPtr.Size));
                components = new string[count]; // Exact destination retained before it is filled.
                return components;
            }
            private string DecodeName(Encoding encoding, int length)
            {
                var characters = encoding.GetCharCount(nameBuffer!, 0, length);
                pendingNameCredits = checked((long)characters * sizeof(char) + IntPtr.Size);
                Charge(pendingNameCredits); // Payload plus actual logical retained-name reference slot.
                pendingName = encoding.GetString(nameBuffer!, 0, length);
                return pendingName;
            }
            private void RetireIgnoredName()
            {
                pendingName = null; owner.ReturnBytes(pendingNameCredits);
                credits = checked(credits - pendingNameCredits); pendingNameCredits = 0;
            }
            private void RetainObservedName(string name)
            {
                if (!observedNames.Add(name)) throw Invalid();
                observedNameCredits = checked(observedNameCredits + pendingNameCredits);
                pendingName = null; pendingNameCredits = 0; // HashSet now strongly holds that exact produced string.
            }
            internal bool OpenRoot(CancellationToken token)
            {
                token.ThrowIfCancellationRequested(); var n = node!;
                // Root/dummy payload is already charged by the retained admission.
                n.PinName(); owner.ChargeDescriptor(); descriptorCharged = true;
                if (OperatingSystem.IsWindows())
                {
                    nativeUncertainty = unsettledNativeCall;
                    n.Windows = CreateFileW(n.NamePointer, 0x00100000u | 0x80u | 1u, 3, IntPtr.Zero, 3,
                        0x02000000u | 0x00200000u | 0x00100000u, IntPtr.Zero);
                    var error = Marshal.GetLastWin32Error(); nativeUncertainty = null;
                    if (n.Windows == new IntPtr(-1))
                    { if (error is 2 or 3) return false; throw NativeError(error); }
                    if (n.Windows == IntPtr.Zero) throw Invalid();
                    n.Snapshot = ObserveWindows(n, token); RequireLocalWindowsVolume(n); initialWindows = n.Snapshot;
                }
                else
                {
                    nativeUncertainty = unsettledNativeCall;
                    var error = OperatingSystem.IsIOS() ? OpenUnixIos(-1, n.NamePointer, 1, 1, ref n.Unix, ref n.UnixSnapshot) :
                        OpenUnix(-1, n.NamePointer, 1, 1, ref n.Unix, ref n.UnixSnapshot);
                    nativeUncertainty = null;
                    if (error == 2 && n.Unix < 0) return false;
                    if (error != 0 || n.Unix < 0) throw NativeError(error); initialUnix = n.UnixSnapshot;
                }
                return true;
            }
            internal void OpenChild(CancellationToken token)
            {
                token.ThrowIfCancellationRequested(); var n = node!; var p = parent!.node!;
                n.PinName(); owner.ChargeDescriptor(); descriptorCharged = true;
                if (OperatingSystem.IsWindows())
                {
                    if (!GetDirectoryCaseInformation(p.Windows, 23, out var flags, sizeof(uint)) || (flags & ~1u) != 0)
                        throw NativeError(Marshal.GetLastWin32Error());
                    Charge(Marshal.SizeOf<UnicodeString>()); n.UnicodePointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
                    var text = new UnicodeString { Length = checked((ushort)(n.NameBytes.Length - 2)), MaximumLength = checked((ushort)n.NameBytes.Length), Buffer = n.NamePointer };
                    Marshal.StructureToPtr(text, n.UnicodePointer, false);
                    Charge(Marshal.SizeOf<ObjectAttributes>()); attributesPointer = Marshal.AllocHGlobal(Marshal.SizeOf<ObjectAttributes>());
                    var attributes = new ObjectAttributes { Length = (uint)Marshal.SizeOf<ObjectAttributes>(), RootDirectory = p.Windows,
                        ObjectName = n.UnicodePointer, Attributes = 0x1000u | (flags == 0 ? 0x40u : 0u) };
                    Marshal.StructureToPtr(attributes, attributesPointer, false);
                    Charge(16 + 8); ioPointer = Marshal.AllocHGlobal(16); handlePointer = Marshal.AllocHGlobal(8);
                    ZeroNative(ioPointer, 16); ZeroNative(handlePointer, 8);
                    nativeUncertainty = unsettledNativeCall;
                    var status = NtOpenCensusFile(handlePointer, 0x00100000u | 0x80u | 1u, attributesPointer, ioPointer,
                        n.Directory ? 3u : 1u, 0x20u | 0x00400000u | 0x00200000u | (n.Directory ? 1u : 0x40u));
                    n.Windows = Marshal.ReadIntPtr(handlePointer);
                    if (status == 0x103) { nativeUncertainty = NativeStatus(status); owner.RecordBody(nativeUncertainty); owner.RecordRetirement(nativeUncertainty); throw nativeUncertainty; }
                    nativeUncertainty = null;
                    if (status != 0 || n.Windows == IntPtr.Zero || n.Windows == new IntPtr(-1)) throw NativeStatus(status);
                    if (Marshal.ReadInt32(ioPointer) != 0) throw Invalid();
                    n.Snapshot = ObserveWindows(n, token); initialWindows = n.Snapshot;
                    if (n.Snapshot.Volume != owner.stack[0]!.node!.Snapshot.Volume) throw Unsupported();
                }
                else
                {
                    nativeUncertainty = unsettledNativeCall;
                    var error = OperatingSystem.IsIOS() ? OpenCurrentIos(parent.cursor, ref n.Unix, ref n.UnixSnapshot) : OpenCurrentUnix(parent.cursor, ref n.Unix, ref n.UnixSnapshot);
                    nativeUncertainty = null;
                    if (error != 0 || n.Unix < 0) throw NativeError(error); initialUnix = n.UnixSnapshot;
                    var root = owner.stack[0]!.node!.UnixSnapshot;
                    if (initialUnix.Device != root.Device || initialUnix.Volume0 != root.Volume0 || initialUnix.Volume1 != root.Volume1) throw Unsupported();
                }
            }
            internal void StartCursor(CancellationToken token)
            {
                token.ThrowIfCancellationRequested(); var n = node!;
                if (!n.Directory) throw Invalid();
                if (OperatingSystem.IsWindows())
                {
                    Charge(65536 + 65536); queryBuffer = Marshal.AllocHGlobal(65536); ZeroNative(queryBuffer, 65536);
                    nameBuffer = new byte[65536];
                    if (ioPointer == IntPtr.Zero) { Charge(16); ioPointer = Marshal.AllocHGlobal(16); ZeroNative(ioPointer, 16); }
                }
                else
                {
                    Charge(512 + 256); nameBuffer = new byte[256]; namePin = GCHandle.Alloc(nameBuffer, GCHandleType.Pinned);
                    nativeUncertainty = unsettledNativeCall;
                    var error = OperatingSystem.IsIOS() ? ReserveCursorIos(ref cursor) : ReserveCursorUnix(ref cursor); nativeUncertainty = null;
                    if (error != 0 || cursor == IntPtr.Zero) throw NativeError(error);
                    owner.ChargeDescriptor(); cursorDescriptorCharged = true;
                    nativeUncertainty = unsettledNativeCall;
                    error = OperatingSystem.IsIOS() ? StartCursorIos(cursor, n.Unix) : StartCursorUnix(cursor, n.Unix); nativeUncertainty = null;
                    if (error != 0) throw NativeError(error);
                }
            }
            internal void RestartCursor(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (parent is not null || CloseAdmitted || nativeUncertainty is not null || restarts >= 2 ||
                    owner.depth != 0 || owner.leaf is not null || pendingName is not null ||
                    queryOffset != queryLength || node is not { Directory: true }) throw Invalid();
                Verify(token, verifyDirectoryContents: true);
                if (OperatingSystem.IsWindows()) restartWindows = true;
                else
                {
                    nativeUncertainty = unsettledNativeCall;
                    var error = OperatingSystem.IsIOS() ? RestartCursorIos(cursor, node.Unix) : RestartCursorUnix(cursor, node.Unix);
                    nativeUncertainty = null;
                    if (error != 0) throw NativeError(error);
                }
                ++restarts;
                observedNames.Clear(); owner.ReturnBytes(observedNameCredits);
                credits = checked(credits - observedNameCredits); observedNameCredits = 0;
                queryOffset = queryLength = 0;
            }
            internal (string Name, bool Directory)? Next(CancellationToken token)
            {
                token.ThrowIfCancellationRequested(); var n = node!;
                if (!OperatingSystem.IsWindows())
                {
                    nativeUncertainty = unsettledNativeCall;
                    var error = OperatingSystem.IsIOS() ? NextCursorIos(cursor, namePin.AddrOfPinnedObject(), 256, out var length, out var state) :
                        NextCursorUnix(cursor, namePin.AddrOfPinnedObject(), 256, out length, out state);
                    nativeUncertainty = null;
                    if (error != 0) throw NativeError(error);
                    if (state == 3) return null;
                    if (state is not (1 or 2) || length is < 1 or > 255) throw Invalid();
                    var name = DecodeName(new UTF8Encoding(false, true), length); ValidateComponent(name);
                    RetainObservedName(name);
                    return (name, state == 2);
                }
                while (true)
                {
                    if (queryOffset == queryLength)
                    {
                        queryOffset = queryLength = 0; ZeroNative(ioPointer, 16);
                        nativeUncertainty = unsettledNativeCall;
                        var status = QueryCensusDirectory(n.Windows, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                            ioPointer, queryBuffer, 65536, 2, 0, IntPtr.Zero, restartWindows ? (byte)1 : (byte)0);
                        restartWindows = false; // Unknown native return keeps uncertainty and refuses another invocation.
                        if (status == unchecked((int)0x80000006)) { nativeUncertainty = null; return null; }
                        if (status == 0x103) { nativeUncertainty = NativeStatus(status); owner.RecordBody(nativeUncertainty); owner.RecordRetirement(nativeUncertainty); throw nativeUncertainty; }
                        nativeUncertainty = null;
                        if (status != 0) throw NativeStatus(status);
                        if (Marshal.ReadInt32(ioPointer) != 0) throw Invalid();
                        var used = Marshal.ReadInt64(ioPointer, 8);
                        if (used is < 68 or > 65536) throw Invalid(); // Zero success is not EOF.
                        queryLength = checked((int)used);
                    }
                    var record = queryOffset;
                    if (record > queryLength - 68) throw Invalid();
                    var next = Marshal.ReadInt32(queryBuffer, record); var attributes = unchecked((uint)Marshal.ReadInt32(queryBuffer, record + 56));
                    var length = Marshal.ReadInt32(queryBuffer, record + 60);
                    if (length < 2 || (length & 1) != 0 || length > queryLength - record - 68 || length > nameBuffer!.Length - 2 ||
                        (next != 0 && (next < checked(68 + length) || (next & 7) != 0 || next > queryLength - record - 70))) throw Invalid();
                    Marshal.Copy(IntPtr.Add(queryBuffer, record + 68), nameBuffer!, 0, length);
                    var name = DecodeName(new UnicodeEncoding(false, false, true), length);
                    queryOffset = next == 0 ? queryLength : checked(record + next);
                    if (name is "." or "..") { RetireIgnoredName(); continue; }
                    ValidateComponent(name);
                    if ((attributes & (0x400u | 0x40u | 0x1000u | 0x40000u | 0x400000u)) != 0) throw Unsupported();
                    RetainObservedName(name);
                    return (name, (attributes & 0x10u) != 0);
                }
            }
            internal async Task ConsumeAsync(Func<CensusEntry, FileStream?, LeafResources, CancellationToken, Task> callback, CancellationToken token)
            {
                var n = node!;
                if (!n.Directory)
                {
                    borrowed = new SafeFileHandle(OperatingSystem.IsWindows() ? n.Windows : new IntPtr(n.Unix), false);
                    // An unreturned SDK strategy cannot be attested by a null
                    // stream. Its actual lower descriptor remains held.
                    nativeUncertainty = unsettledNativeCall;
                    stream = new FileStream(borrowed, FileAccess.Read, 1, false);
                    nativeUncertainty = null;
                    if (stream.Length != Length) throw Invalid();
                }
                var frame = new CensusFrame(owner, active.Value) { Consumer = Dependencies, Active = true };
                Exception? first = null;
                try
                {
                    active.Value = frame; consumer = callback(Entry!, stream, Dependencies, token);
                    ArgumentNullException.ThrowIfNull(consumer); frame.Actual = consumer;
                    await consumer.ConfigureAwait(false);
                }
                catch (Exception error) { first = error; owner.RecordBody(error); }
                finally
                {
                    try { active.Value = frame.Parent; }
                    catch (Exception error) { first ??= error; owner.RecordRetirement(error); }
                    frame.Active = false;
                }
                try { await Dependencies.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { owner.RecordRetirement(error); first ??= error; }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            }
            internal void Verify(CancellationToken token, bool verifyDirectoryContents)
            {
                var n = node!;
                if (OperatingSystem.IsWindows())
                {
                    var now = ObserveWindows(n, token);
                    if (now != initialWindows) throw Invalid();
                }
                else
                {
                    var error = OperatingSystem.IsIOS() ? VerifyUnixIos(parent?.node!.Unix ?? -1, n.NamePointer, n.Unix, parent is null ? 1 : 0, in initialUnix) :
                        VerifyUnix(parent?.node!.Unix ?? -1, n.NamePointer, n.Unix, parent is null ? 1 : 0, in initialUnix);
                    if (error != 0) throw NativeError(error);
                    if (verifyDirectoryContents)
                    {
                        error = OperatingSystem.IsIOS() ? VerifyCursorIos(cursor, n.Unix) : VerifyCursorUnix(cursor, n.Unix);
                        if (error != 0) throw NativeError(error);
                    }
                }
            }
            public ValueTask DisposeAsync()
            { owner.RequireNotConsumer(Dependencies); CloseAdmitted = true; closeStart.TrySetResult(); return new(closeCompletion.Task); }
            private async Task CloseAsync()
            {
                Exception? first = null; CensusFrame? frame = null;
                try
                {
                    await closeStart.Task.ConfigureAwait(false);
                    frame = new(owner, active.Value) { Active = true }; active.Value = frame;
                    if (consumer is not null) try { await consumer.ConfigureAwait(false); } catch { }
                    await Dependencies.DisposeAsync().ConfigureAwait(false);
                    if (nativeUncertainty is { } pending) ExceptionDispatchInfo.Capture(pending).Throw();
                    if (stream is not null)
                    {
                        await RetireStreamAsync().ConfigureAwait(false); stream = null;
                    }
                    borrowed?.Dispose(); borrowed = null;
                    if (cursor != IntPtr.Zero)
                    {
                        var error = OperatingSystem.IsIOS() ? CloseCursorIos(cursor) : CloseCursorUnix(cursor);
                        if (error != 0) throw NativeError(error);
                        error = OperatingSystem.IsIOS() ? DestroyCursorIos(cursor) : DestroyCursorUnix(cursor);
                        if (error != 0) throw NativeError(error); cursor = IntPtr.Zero;
                    }
                    var n = node;
                    if (n is not null)
                    {
                        if (OperatingSystem.IsWindows())
                        {
                            if (n.Windows != IntPtr.Zero && n.Windows != new IntPtr(-1))
                            { if (!CloseHandle(n.Windows)) throw NativeError(Marshal.GetLastWin32Error()); n.Windows = IntPtr.Zero; }
                        }
                        else if (n.Unix >= 0)
                        {
                            var error = OperatingSystem.IsIOS() ? CloseUnixIos(n.Unix) : CloseUnix(n.Unix);
                            if (error != 0) throw NativeError(error); n.Unix = -1;
                        }
                        n.CloseMemory();
                    }
                    if (namePin.IsAllocated) namePin.Free();
                    if (nameBuffer is not null) { CryptographicOperations.ZeroMemory(nameBuffer); nameBuffer = null; }
                    FreeNative(ref queryBuffer, 65536); FreeNative(ref ioPointer, 16);
                    FreeNative(ref handlePointer, 8); FreeNative(ref attributesPointer, Marshal.SizeOf<ObjectAttributes>());
                    if (descriptorCharged) { owner.ReturnDescriptor(); descriptorCharged = false; }
                    if (cursorDescriptorCharged) { owner.ReturnDescriptor(); cursorDescriptorCharged = false; }
                    observedNames.Clear(); pendingName = null; pendingNameCredits = 0;
                    Entry = null; Array.Clear(components); components = [];
                    owner.ReturnBytes(credits); credits = 0;
                }
                catch (Exception error) { first = error; owner.RecordRetirement(error); }
                finally
                {
                    if (frame is not null)
                    {
                        try { active.Value = frame.Parent; }
                        catch (Exception error) { first ??= error; owner.RecordRetirement(error); }
                        frame.Active = false;
                    }
                }
                if (first is null) closeCompletion.TrySetResult(); else closeCompletion.TrySetException(first);
            }
            internal Task RetireStreamAsync()
            { streamCloseStart.TrySetResult(); return streamCloseRunner; }
            private async Task CloseStreamActualAsync()
            {
                try
                {
                    await streamCloseStart.Task.ConfigureAwait(false);
                    if (stream is { } actual) { actualStreamClose = actual.DisposeAsync(); await actualStreamClose.ConfigureAwait(false); }
                    else if (nativeUncertainty is { } uncertainty) ExceptionDispatchInfo.Capture(uncertainty).Throw();
                    streamCloseCompletion.TrySetResult();
                }
                catch (Exception error)
                {
                    owner.RecordRetirement(error); streamCloseCompletion.TrySetException(error);
                    ExceptionDispatchInfo.Capture(error).Throw();
                }
            }
        }
        /// <summary>A concrete current-node read/strategy child. Working bytes
        /// stay charged to this node through its actual native cached retirement.</summary>
        public sealed class BorrowedLeafRead : IAsyncDisposable
        {
            private readonly CensusNode node;
            private readonly object gate = new();
            private static readonly AsyncLocal<ReadFrame?> currentRead = new();
            private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task runner;
            private ReadInvocation? last;
            private bool admitted, closing;
            private Exception? firstBody, retirement;
            internal BorrowedLeafRead(Census owner, object actualNode)
            {
                node = actualNode as CensusNode ?? throw Invalid();
                if (!ReferenceEquals(node.owner, owner)) throw Invalid();
                runner = CloseAsync();
            }
            internal void Admit()
            { lock (gate) { if (admitted || closing) throw Invalid(); admitted = true; } }
            public void ReserveWorkingBytes(long knownBytes)
            {
                RequireCurrent();
                lock (gate) { if (closing || knownBytes < 0) throw Invalid(); node.Charge(knownBytes); }
                // No standalone release token: only CensusNode.CloseAsync returns
                // its exact credits after child, strategy, borrow and native close.
            }
            public long PhysicalLength { get { RequireCurrent(); return node.Length; } }
            public void ResetToBeginning()
            { RequireCurrent(); lock (gate) { if (last?.Actual is { IsCompleted: false }) throw Invalid(); node.ActualStream!.Position = 0; } }
            public Task<int> ReadAsync(Memory<byte> actualHeldDestination, CancellationToken token)
            {
                RequireCurrent(); ReadInvocation actual;
                lock (gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (actualHeldDestination.Length > 65536 || last?.Actual is { IsCompleted: false }) throw Invalid();
                    actual = new(this, node.ActualStream!, actualHeldDestination, token); last = actual;
                }
                actual.Start.TrySetResult(); return actual.Actual;
            }
            public void RequireCurrent()
            {
                node.owner.RequireConsumer(node.Dependencies);
                lock (gate) if (!admitted || closing || firstBody is not null || retirement is not null || node.CloseAdmitted || node.ActualStream is null) throw Invalid();
                if (!ReferenceEquals(node.owner.leaf, node)) throw Invalid();
            }
            private sealed class ReadFrame(BorrowedLeafRead owner, ReadFrame? parent)
            { internal readonly BorrowedLeafRead Owner = owner; internal readonly ReadFrame? Parent = parent; internal bool Live; }
            private sealed class ReadInvocation
            {
                internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                internal readonly Task<int> Actual;
                private readonly BorrowedLeafRead owner;
                private readonly FileStream file;
                private readonly Memory<byte> destination;
                private readonly CancellationToken token;
                private ValueTask<int> actualRead;
                private readonly ReadFrame frame;
                internal ReadInvocation(BorrowedLeafRead owner, FileStream file, Memory<byte> destination, CancellationToken token)
                {
                    this.owner = owner; this.file = file; this.destination = destination; this.token = token;
                    frame = new(owner, currentRead.Value); Actual = ProduceAsync();
                }
                private async Task<int> ProduceAsync()
                {
                    Exception? first = null; var result = 0;
                    try
                    {
                        await Start.Task.ConfigureAwait(false); frame.Live = true; currentRead.Value = frame; owner.RequireCurrent();
                        actualRead = file.ReadAsync(destination, token); result = await actualRead.ConfigureAwait(false);
                    }
                    catch (Exception error)
                    { first = error; lock (owner.gate) owner.firstBody ??= error; owner.node.owner.RecordBody(error); }
                    finally
                    {
                        try { currentRead.Value = frame.Parent; }
                        catch (Exception error) { first ??= error; lock (owner.gate) owner.retirement ??= error; owner.node.owner.RecordRetirement(error); }
                        frame.Live = false;
                    }
                    if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result;
                }
            }
            public ValueTask DisposeAsync()
            {
                for (var frame = currentRead.Value; frame is not null; frame = frame.Parent)
                    if (frame.Live && ReferenceEquals(frame.Owner, this)) throw Invalid();
                lock (gate) closing = true; closeStart.TrySetResult(); return new(completion.Task);
            }
            private async Task CloseAsync()
            {
                Exception? first = null;
                try
                {
                    await closeStart.Task.ConfigureAwait(false);
                    ReadInvocation? actual; lock (gate) actual = last;
                    if (actual is not null) try { await actual.Actual.ConfigureAwait(false); } catch { }
                    await node.RetireStreamAsync().ConfigureAwait(false);
                    lock (gate) first = retirement;
                }
                catch (Exception error) { first ??= error; node.owner.RecordRetirement(error); }
                if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
            }
        }
        private static void ZeroNative(IntPtr pointer, int size) { for (var i = 0; i < size; i++) Marshal.WriteByte(pointer, i, 0); }
        private static void FreeNative(ref IntPtr pointer, int size)
        { if (pointer == IntPtr.Zero) return; ZeroNative(pointer, size); Marshal.FreeHGlobal(pointer); pointer = IntPtr.Zero; }
    }

    [DllImport("tapal_source", EntryPoint = "tapal_blob_census_reserve_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int ReserveCursorUnix(ref IntPtr actual);
    [DllImport("__Internal", EntryPoint = "tapal_blob_census_reserve_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int ReserveCursorIos(ref IntPtr actual);
    [DllImport("tapal_source", EntryPoint = "tapal_blob_census_start_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int StartCursorUnix(IntPtr actual, int descriptor);
    [DllImport("__Internal", EntryPoint = "tapal_blob_census_start_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int StartCursorIos(IntPtr actual, int descriptor);
    [DllImport("tapal_source", EntryPoint = "tapal_blob_census_restart_v2", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int RestartCursorUnix(IntPtr actual, int descriptor);
    [DllImport("__Internal", EntryPoint = "tapal_blob_census_restart_v2", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int RestartCursorIos(IntPtr actual, int descriptor);
    [DllImport("tapal_source", EntryPoint = "tapal_blob_census_next_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int NextCursorUnix(IntPtr actual, IntPtr name, int capacity, out int length, out int state);
    [DllImport("__Internal", EntryPoint = "tapal_blob_census_next_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int NextCursorIos(IntPtr actual, IntPtr name, int capacity, out int length, out int state);
    [DllImport("tapal_source", EntryPoint = "tapal_blob_census_open_current_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int OpenCurrentUnix(IntPtr actual, ref int descriptor, ref UnixObservation observation);
    [DllImport("__Internal", EntryPoint = "tapal_blob_census_open_current_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int OpenCurrentIos(IntPtr actual, ref int descriptor, ref UnixObservation observation);
    [DllImport("tapal_source", EntryPoint = "tapal_blob_census_verify_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int VerifyCursorUnix(IntPtr actual, int descriptor);
    [DllImport("__Internal", EntryPoint = "tapal_blob_census_verify_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int VerifyCursorIos(IntPtr actual, int descriptor);
    [DllImport("tapal_source", EntryPoint = "tapal_blob_census_close_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int CloseCursorUnix(IntPtr actual);
    [DllImport("__Internal", EntryPoint = "tapal_blob_census_close_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int CloseCursorIos(IntPtr actual);
    [DllImport("tapal_source", EntryPoint = "tapal_blob_census_destroy_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int DestroyCursorUnix(IntPtr actual);
    [DllImport("__Internal", EntryPoint = "tapal_blob_census_destroy_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int DestroyCursorIos(IntPtr actual);
}
