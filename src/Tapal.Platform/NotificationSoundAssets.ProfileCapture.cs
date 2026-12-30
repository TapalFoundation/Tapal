using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

/// <summary>The actual physical platform exposes its sole memory-only sound source.</summary>
public interface IProfileSoundAssetSourcePlatform
{
    NotificationSoundAssets.ProfileSoundSource ProfileSoundSource { get; }
}

public static partial class NotificationSoundAssets
{
    public sealed record ProfileSoundEntry(string SourceLeafName, long CanonicalLength);
    public sealed record ProfileSoundFact(string SourceLeafName, long CanonicalLength, string CanonicalSha256);
    public sealed record ProfileSoundCensus(bool SourceDirectoryAbsent, int IgnoredNameCount,
        IReadOnlyList<ProfileSoundFact> RetainedSounds);

    /// <summary>Memory only. It neither looks up Foundation paths nor opens a directory.</summary>
    public static ProfileSoundSource CreateProfileSoundSource() => new();

    /// <summary>
    /// Exact iOS source custody, shared with the ordinary import semaphore. A
    /// configured Data adapter must bind the ApplicationAssets participant and
    /// retain each reservation before entry. This is not import-writer coverage,
    /// a cross-process lock, a complete profile, or staged publication authority.
    /// </summary>
    public sealed partial class ProfileSoundSource : IAsyncDisposable
    {
        private readonly object gate = new();
        private ProfileSoundCapture? retained;
        private Task? close, closeRunner;

        internal ProfileSoundSource() { }

        private ProfileSoundArchiveGroup? archiveReservation;

        /// <summary>Memory-only selected reservation. The configured Data owner
        /// verifies its genuine paused read before passing its privately held binding.</summary>
        public ProfileSoundArchiveGroup ReserveArchiveCapture(ProfileSoundImportBinding exactBinding,
            object exactConfiguredOwner, object exactRead, object exactOperation,
            ProfileExportOutputRegistry registry, ProfileExportAssetLedger ledger,
            Action<Exception> rawBodyObserver, Action<Exception> physicalRetirementObserver)
        {
            ArgumentNullException.ThrowIfNull(exactBinding); ArgumentNullException.ThrowIfNull(exactRead);
            ArgumentNullException.ThrowIfNull(exactOperation); ArgumentNullException.ThrowIfNull(registry);
            ArgumentNullException.ThrowIfNull(ledger); ArgumentNullException.ThrowIfNull(rawBodyObserver);
            ArgumentNullException.ThrowIfNull(physicalRetirementObserver);
            ledger.RequireOutputRegistry(registry);
            lock (gate)
            {
                // The exact latched binding was constructed with this Source.
                // Object identities do not independently prove Data/Domain ownership.
                if (close is not null || retained is not null || archiveReservation is not null ||
                    !ReferenceEquals(importBinding, exactBinding) ||
                    !ReferenceEquals(exactBinding.Owner, exactConfiguredOwner)) throw Held();
                var actual = new ProfileSoundArchiveGroup(this, exactBinding, exactConfiguredOwner,
                    exactRead, exactOperation, registry, ledger, rawBodyObserver, physicalRetirementObserver);
                archiveReservation = actual; retained = actual.PhysicalCapture;
                // Both Source and the pre-retained Data operation own an unreturned
                // registration failure. No native/Stage factory has started here.
                actual.Register(); return actual;
            }
        }
        internal void ReleaseArchive(ProfileSoundArchiveGroup actual)
        {
            actual.RequireClosed();
            lock (gate) if (ReferenceEquals(archiveReservation, actual)) archiveReservation = null;
        }
        public ProfileSoundArchiveGroup? FindArchiveReservation(ProfileSoundImportBinding exactBinding,
            object exactOwner, object exactRead, object exactOperation)
        {
            lock (gate)
            {
                if (!ReferenceEquals(importBinding, exactBinding) || !ReferenceEquals(exactBinding.Owner, exactOwner)) throw Held();
                var actual = archiveReservation;
                return actual is not null && actual.HasIdentity(exactBinding, exactOwner, exactRead, exactOperation) ? actual : null;
            }
        }
        internal void RequireArchiveReservation(ProfileSoundArchiveGroup actual)
        { lock (gate) if (!ReferenceEquals(archiveReservation, actual)) throw Held(); }
        public ProfileSoundCapture ReserveCapture(IReadOnlyList<string> requiredImportedNames,
            Func<ProfileSoundEntry, ProfileExportOutputRegistry.StageProducer> actualStageFactory,
            Action<Exception> rawBodyObserver, Action<Exception> physicalRetirementObserver)
        {
            ArgumentNullException.ThrowIfNull(requiredImportedNames);
            ArgumentNullException.ThrowIfNull(actualStageFactory);
            ArgumentNullException.ThrowIfNull(rawBodyObserver);
            ArgumentNullException.ThrowIfNull(physicalRetirementObserver);
            if (requiredImportedNames.Count > 8) throw Held();
            var required = new string[requiredImportedNames.Count];
            for (var i = 0; i < required.Length; i++)
            {
                var name = requiredImportedNames[i];
                if (!IsImportedLeaf(name)) throw Held();
                required[i] = name;
            }
            lock (gate)
            {
                if (close is not null || retained is not null || archiveReservation is not null) throw Held();
                var actual = new ProfileSoundCapture(this, required, actualStageFactory,
                    rawBodyObserver, physicalRetirementObserver);
                retained = actual; // Before any gate wait, SDK, native or byte factory.
                return actual;
            }
        }

        internal Task<ProfileSoundCensus> Activate(ProfileSoundCapture actual, CancellationToken token)
        {
            (TaskCompletionSource Start, Task<ProfileSoundCensus> Actual) admitted;
            lock (gate)
            {
                if (close is not null || !ReferenceEquals(retained, actual)) throw Held();
                admitted = actual.Admit(token); // Only memory while parent admission is locked.
            }
            admitted.Start.TrySetResult(); return admitted.Actual;
        }
        internal void RetireConfirmed(ProfileSoundCapture actual)
        { lock (gate) if (ReferenceEquals(retained, actual)) retained = null; }

        public ValueTask DisposeAsync()
        {
            ProfileSoundArchiveGroup? archive; lock (gate) archive = archiveReservation;
            archive?.RequireNotCurrentUse();
            RequireNotCurrentProducer(); RequireNotCurrentImportProducer();
            TaskCompletionSource completion; ProfileSoundCapture? actual; ProfileSoundImport[] admittedImports; Task?[] importRetirements;
            lock (gate)
            {
                if (close is not null) return new(close);
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                admittedImports = imports.ToArray();
                importRetirements = new Task?[admittedImports.Length];
                actual = retained; close = completion.Task;
            }
            try { closeRunner = CloseAsync(actual, admittedImports, importRetirements, completion); }
            catch (Exception error) { completion.TrySetException(error); }
            return new(completion.Task);
        }
        private static async Task CloseAsync(ProfileSoundCapture? actual, ProfileSoundImport[] admittedImports, Task?[] importRetirements, TaskCompletionSource completion)
        {
            Exception? first = null;
            try
            {
                // Start every child close before waiting for a census that can be queued on the same ImportGate.
                for (var i = 0; i < admittedImports.Length; i++)
                    try { importRetirements[i] = admittedImports[i].DisposeAsync().AsTask(); } catch (Exception error) { first ??= error; }
                if (actual is not null) try { await actual.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                // Join every actual reservation, including a settled child whose cached B remains held.
                foreach (var retirement in importRetirements)
                    if (retirement is not null) try { await retirement.ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            }
            catch (Exception error) { first ??= error; }
            if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
        }
        private void RequireNotCurrentProducer()
        {
            for (var frame = ProfileSoundCapture.current.Value; frame is not null; frame = frame.Parent)
                if (frame.Active && ReferenceEquals(frame.Owner.Source, this)) throw Held();
        }
    }

    /// <summary>One Source-issued physical group. It never closes its Data read,
    /// encompassing Source, Ledger, Registry or independent output stages.</summary>
    public sealed class ProfileSoundArchiveGroup : IAsyncDisposable
    {
        private readonly object gate = new();
        private readonly ProfileSoundSource source;
        private readonly ProfileSoundImportBinding binding;
        private readonly object dataOwner, read, operation;
        internal readonly ProfileExportOutputRegistry Registry;
        internal readonly ProfileExportAssetLedger Ledger;
        internal readonly ProfileSoundCapture PhysicalCapture;
        private readonly ProfileSoundCapture.SoundOutput[] outputs = new ProfileSoundCapture.SoundOutput[8];
        private readonly Action<Exception> observeBody, observeRetirement;
        private readonly TaskCompletionSource physicalStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task physicalRunner, closeRunner;
        private Task? close, use, outputCommand;
        private UseFrame? useFrame, commandFrame;
        private bool closing, registered;
        private Exception? firstBody, firstRetirement;
        private static readonly AsyncLocal<UseFrame?> currentUse = new();
        private sealed class UseFrame(ProfileSoundArchiveGroup owner, UseFrame? parent)
        {
            internal readonly ProfileSoundArchiveGroup Owner = owner;
            internal readonly UseFrame? Parent = parent;
            internal bool Live;
            internal Task? Actual, Callback;
        }
        internal ProfileSoundArchiveGroup(ProfileSoundSource source, ProfileSoundImportBinding binding,
            object owner, object read, object operation, ProfileExportOutputRegistry registry,
            ProfileExportAssetLedger ledger, Action<Exception> body, Action<Exception> retirement)
        {
            this.source = source; this.binding = binding; dataOwner = owner; this.read = read;
            this.operation = operation; Registry = registry; Ledger = ledger;
            observeBody = body; observeRetirement = retirement;
            PhysicalCapture = new(source, Array.Empty<string>(), _ => throw Held(), RecordBody, RecordRetirement);
            for (var i = 0; i < outputs.Length; i++) outputs[i] = new(this, i);
            PhysicalCapture.AttachArchive(this);
            physicalRunner = ClosePhysicalCoreAsync(); closeRunner = CloseCoreAsync();
        }
        internal void Register()
        {
            Ledger.RegisterSoundArchiveGroup(this);
            lock (gate) registered = true;
        }
        internal void RequireRegistration(ProfileExportAssetLedger ledger, ProfileExportOutputRegistry registry)
        {
            if (!ReferenceEquals(Ledger, ledger) || !ReferenceEquals(Registry, registry)) throw Held();
            source.RequireArchiveReservation(this);
        }
        internal bool HasIdentity(ProfileSoundImportBinding actualBinding, object owner, object actualRead, object actualOperation)
            => ReferenceEquals(binding, actualBinding) && ReferenceEquals(dataOwner, owner) &&
                ReferenceEquals(read, actualRead) && ReferenceEquals(operation, actualOperation);
        private void RequireIdentity(ProfileSoundImportBinding actualBinding, object owner,
            object actualRead, object actualOperation)
        {
            if (!ReferenceEquals(binding, actualBinding) || !ReferenceEquals(dataOwner, owner) ||
                !ReferenceEquals(read, actualRead) || !ReferenceEquals(operation, actualOperation)) throw Held();
        }
        public Task<ProfileSoundCensus> RunAsync(ProfileSoundImportBinding actualBinding, object owner,
            object actualRead, object actualOperation, CancellationToken token)
        {
            RequireIdentity(actualBinding, owner, actualRead, actualOperation);
            lock (gate) if (!registered || closing) throw Held();
            Ledger.RequireSoundNativeAdmission(this);
            return PhysicalCapture.RunAsync(token);
        }
        internal void PrepareOutput(ProfileSoundCapture actual, int index)
        {
            if (!ReferenceEquals(PhysicalCapture, actual) || (uint)index >= (uint)outputs.Length) throw Held();
            outputs[index].ReserveStage();
        }
        public Task ClosePhysicalAsync()
        {
            RequireNotCurrentUse(); PhysicalCapture.RequireNotCurrentArchiveProducer();
            physicalStart.TrySetResult(); return physicalRunner;
        }
        private async Task ClosePhysicalCoreAsync()
        {
            await physicalStart.Task.ConfigureAwait(false);
            try
            {
                await PhysicalCapture.DisposeAsync().ConfigureAwait(false);
                await PhysicalCapture.JoinArchiveCloseRunnerAsync().ConfigureAwait(false);
            }
            catch (Exception error) { RecordRetirement(error); throw; }
        }
        internal void RequireSourceClosed()
        {
            lock (gate) if (physicalRunner is not { IsCompletedSuccessfully: true } || firstRetirement is not null) throw Held();
            PhysicalCapture.RequireArchiveClosed();
        }
        public int OutputCount
        {
            get { RequireCurrentUse(); RequireSourceClosed(); return PhysicalCapture.ActualObservedCensus!.RetainedSounds.Count; }
        }
        public ProfileSoundCapture.SoundOutput GetOutput(int index)
        {
            RequireCurrentUse(); if ((uint)index >= (uint)OutputCount) throw Held(); return outputs[index];
        }
        public Task<T> RunRetainedOutputUseAsync<T>(ProfileSoundImportBinding actualBinding, object owner,
            object actualRead, object actualOperation, Func<ProfileSoundArchiveGroup, CancellationToken, Task<T>> actualConsumer,
            CancellationToken token)
        {
            RequireIdentity(actualBinding, owner, actualRead, actualOperation);
            ArgumentNullException.ThrowIfNull(actualConsumer); token.ThrowIfCancellationRequested();
            RequireNotCurrentUse(); RequireSourceClosed(); TaskCompletionSource start; Task<T> actual;
            lock (gate)
            {
                if (!registered || closing || use is not null || firstRetirement is not null) throw Held();
                var frame = new UseFrame(this, currentUse.Value);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = UseAsync(frame, start.Task, actualConsumer, token);
                frame.Actual = actual; frame.Live = true; useFrame = frame; use = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<T> UseAsync<T>(UseFrame frame, Task start,
            Func<ProfileSoundArchiveGroup, CancellationToken, Task<T>> consumer, CancellationToken token)
        {
            Exception? first = null; T value = default!;
            try
            {
                await start.ConfigureAwait(false); currentUse.Value = frame;
                token.ThrowIfCancellationRequested();
                var actual = consumer(this, token); frame.Callback = actual;
                ArgumentNullException.ThrowIfNull(actual); value = await actual.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                try { currentUse.Value = frame.Parent; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                lock (gate) frame.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return value;
        }
        internal void RequireCurrentUse()
        {
            lock (gate) if (!registered || firstRetirement is not null) throw Held();
            for (var frame = currentUse.Value; frame is not null; frame = frame.Parent)
                if (frame.Live && ReferenceEquals(frame.Owner, this) &&
                    (ReferenceEquals(frame, useFrame) || ReferenceEquals(frame, commandFrame))) return;
            throw Held();
        }
        internal Task RunRetainedOutputCommandAsync(Func<Task> actualCommand, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(actualCommand); RequireCurrentUse(); token.ThrowIfCancellationRequested();
            TaskCompletionSource start; Task actual;
            lock (gate)
            {
                if (closing || firstRetirement is not null || outputCommand is { IsCompleted: false }) throw Held();
                var frame = new UseFrame(this, currentUse.Value);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = CommandAsync(frame, start.Task, actualCommand);
                frame.Actual = actual; frame.Live = true; commandFrame = frame; outputCommand = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task CommandAsync(UseFrame frame, Task start, Func<Task> command)
        {
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false); currentUse.Value = frame;
                var actual = command(); frame.Callback = actual; ArgumentNullException.ThrowIfNull(actual);
                await actual.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                try { currentUse.Value = frame.Parent; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                lock (gate) frame.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        public void RequireNotCurrentOutputUse() => RequireNotCurrentUse();
        internal void RequireNotCurrentUse()
        {
            for (var frame = currentUse.Value; frame is not null; frame = frame.Parent)
                if (frame.Live && ReferenceEquals(frame.Owner, this)) throw Held();
        }
        internal void RequireOutput(ProfileSoundCapture.SoundOutput actual)
        {
            if ((uint)actual.Index >= (uint)outputs.Length || !ReferenceEquals(outputs[actual.Index], actual)) throw Held();
        }
        private void RecordBody(Exception error)
        { lock (gate) firstBody ??= error; try { observeBody(error); } catch { } }
        private void RecordRetirement(Exception error)
        {
            Exception? body; lock (gate) { firstRetirement ??= error; body = firstBody; }
            if (body is not null) try { observeBody(body); } catch { }
            try { observeRetirement(error); } catch { }
        }
        public ValueTask DisposeAsync()
        {
            RequireNotCurrentUse(); PhysicalCapture.RequireNotCurrentArchiveProducer();
            lock (gate) { if (close is not null) return new(close); closing = true; close = closeRunner; }
            closeStart.TrySetResult(); return new(closeRunner);
        }
        private async Task CloseCoreAsync()
        {
            await closeStart.Task.ConfigureAwait(false); Exception? first = null;
            try { await ClosePhysicalAsync().ConfigureAwait(false); }
            catch (Exception error) { first = error; }
            Task? actual, command; lock (gate) { actual = use; command = outputCommand; }
            if (actual is not null) try { await actual.ConfigureAwait(false); } catch { /* body A was retained by its actual frame */ }
            if (command is not null) try { await command.ConfigureAwait(false); } catch { /* actual Ledger retains physical B */ }
            lock (gate) first ??= firstRetirement;
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        internal void RequireClosed()
        { lock (gate) if (closeRunner is not { IsCompletedSuccessfully: true } || close is null || firstRetirement is not null) throw Held(); }
        public void ReleaseClosedBinding(ProfileSoundImportBinding actualBinding, object owner,
            object actualRead, object actualOperation)
        {
            RequireIdentity(actualBinding, owner, actualRead, actualOperation); RequireClosed(); source.ReleaseArchive(this);
        }
    }
    /// <summary>
    /// One actual retained sound census and its copied payload producers. The
    /// output registry is an independently retained parent; this child only
    /// awaits its privately issued StageProducer methods and never closes it.
    /// Dispose joins real producers, payload SDK close and native context before
    /// buffer clearing and gate release. A cached physical failure holds them.
    /// </summary>
    public sealed class ProfileSoundCapture : IAsyncDisposable
    {
        internal readonly ProfileSoundSource Source;
        private readonly object gate = new();
        private readonly string[] required;
        private readonly Func<ProfileSoundEntry, ProfileExportOutputRegistry.StageProducer> stages;
        private readonly Action<Exception> observeBody, observeRetirement;
        private readonly Entry[] entries = new Entry[8];
        private readonly Buffer library = new(4096), name = new(256), header = new(HeaderBytes),
            chunk = new(65536), eof = new(1), digest = new(32);
        internal static readonly AsyncLocal<Frame?> current = new();
        private Task<ProfileSoundCensus>? producer;
        private Task? close, closeRunner, gateWait, stageTask;
        private Task<ProfileExportPrivateStage.StageFact>? stageSeal;
        private ReadInvocation? actualRead;
        private IncrementalHash? hash;
        private bool gateHeld, nativeFactoryAttempted, nativeFactoryReturned, hashFactoryAttempted, hashFactoryReturned;
        private IntPtr context;
        private int nativeState, nativeRetirement, nextState, firstNativeBody;
        private long nextLength;
        private string? actualLibrary;
        private int count, ignored;
        private Exception? firstBody, firstRetirement;
        private ProfileSoundCensus? knownCapture;
        public ProfileSoundCensus? ActualObservedCensus { get { lock (gate) return knownCapture; } }

        internal ProfileSoundCapture(ProfileSoundSource source, string[] required,
            Func<ProfileSoundEntry, ProfileExportOutputRegistry.StageProducer> stages,
            Action<Exception> body, Action<Exception> retirement)
        {
            Source = source; this.required = required; this.stages = stages;
            observeBody = body; observeRetirement = retirement;
            for (var i = 0; i < entries.Length; i++) entries[i] = new();
        }

        private ProfileSoundArchiveGroup? archiveGroup;
        internal void AttachArchive(ProfileSoundArchiveGroup actual)
        {
            lock (gate)
            {
                if (archiveGroup is not null || producer is not null || close is not null ||
                    !ReferenceEquals(actual.PhysicalCapture, this)) throw Held();
                archiveGroup = actual;
            }
        }
        internal void RequireNotCurrentArchiveProducer() => RequireNotCurrentProducer();
        internal async Task JoinArchiveCloseRunnerAsync()
        {
            Task actual; lock (gate) actual = closeRunner ?? throw Held();
            await actual.ConfigureAwait(false);
        }
        internal void RequireArchiveClosed()
        {
            lock (gate)
                if (producer is not { IsCompletedSuccessfully: true } || close is not { IsCompletedSuccessfully: true } ||
                    closeRunner is not { IsCompletedSuccessfully: true } || firstRetirement is not null || knownCapture is null)
                    throw Held();
        }
        /// <summary>Only the actual Source group can issue this binding. Returned
        /// names/facts/stage status cannot construct or register one.</summary>
        public sealed class SoundOutput
        {
            internal readonly ProfileSoundArchiveGroup Group;
            internal readonly int Index;
            private readonly ProfileSoundCapture capture;
            private ProfileExportOutputRegistry.StageProducer? stage;
            internal SoundOutput(ProfileSoundArchiveGroup group, int index)
            { Group = group; Index = index; capture = group.PhysicalCapture; }
            internal void ReserveStage()
            {
                capture.RequireCurrent(); var actual = capture.entries[Index];
                if (stage is not null || actual.NativeIndex != Index || actual.Name is not { } name ||
                    !IsImportedLeaf(name) || actual.Length is < HeaderBytes or > MaximumWaveBytes) throw Held();
                // Item identity is data. The Registry checks uniqueness; source
                // membership still comes exclusively from this actual group.
                var id = name.Substring(15, 32) + Group.Registry.Count.ToString("x32", System.Globalization.CultureInfo.InvariantCulture);
                stage = Group.Registry.ReserveCaptureItem(new(id,
                    Tapal.Core.Contracts.ProfileTransferPayloadKind.PortableConfigurationArchive, 1, actual.Length));
                actual.Stage = stage; // Before named-read/FileStream/native read effects.
            }
            internal ProfileExportAssetLedger.SoundItemReference RequireClosedKnown(ProfileExportOutputRegistry registry)
            {
                Group.RequireOutput(this); Group.RequireSourceClosed();
                var actual = capture.entries[Index]; var producer = stage ?? throw Held();
                var entry = producer.entry;
                if (!ReferenceEquals(Group.Registry, registry) || !ReferenceEquals(actual.Stage, producer) || actual.File is null ||
                    actual.NativeIndex != Index || actual.Known is not { } known || actual.KnownStage is not { } sourceFact ||
                    entry.Fact is not { } outputFact || !ReferenceEquals(sourceFact, outputFact) ||
                    !ReferenceEquals(entry.Owner, registry) || !ReferenceEquals(registry.GetProducer(entry.Index), producer) ||
                    entry.Pack is not null || entry.Declaration.Kind != Tapal.Core.Contracts.ProfileTransferPayloadKind.PortableConfigurationArchive ||
                    entry.Declaration.PayloadSchemaVersion != 1 || entry.LastProducer is not { Active: false, Actual.IsCompletedSuccessfully: true } ||
                    known.SourceLeafName != actual.Name || known.CanonicalLength != actual.Length ||
                    sourceFact.PlaintextLength != known.CanonicalLength || sourceFact.PlaintextSha256 != known.CanonicalSha256)
                    throw Held();
                return new(entry.Declaration.ItemId, entry.Declaration.Kind, 1, known.CanonicalLength,
                    known.CanonicalSha256, entry.Index);
            }
            internal ProfileExportOutputRegistry.StageProducer RequireCaptureObservationStage(ProfileExportOutputRegistry registry)
            {
                _ = RequireClosedKnown(registry);
                return stage ?? throw Held();
            }
            public string SourceLeafName
            { get { Group.RequireCurrentUse(); return capture.entries[Index].Name ?? throw Held(); } }
            internal string ActualSourceLeafName
            { get { Group.RequireSourceClosed(); return capture.entries[Index].Name ?? throw Held(); } }
        }
        public Task<ProfileSoundCensus> RunAsync(CancellationToken cancellationToken)
        {
            RequireNotCurrentProducer(); cancellationToken.ThrowIfCancellationRequested();
            return Source.Activate(this, cancellationToken);
        }
        internal (TaskCompletionSource Start, Task<ProfileSoundCensus> Actual) Admit(CancellationToken token)
        {
            lock (gate)
            {
                if (producer is not null || close is not null) throw Held();
                var frame = new Frame(this, current.Value);
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var actual = ProduceAsync(frame, start.Task, token);
                frame.Actual = actual; frame.Active = true; producer = actual;
                return (start, actual);
            }
        }

        private async Task<ProfileSoundCensus> ProduceAsync(Frame frame, Task start, CancellationToken token)
        {
            Exception? first = null; ProfileSoundCensus? result = null;
            try
            {
                await start.ConfigureAwait(false); current.Value = frame;
                token.ThrowIfCancellationRequested();
                if (!OperatingSystem.IsIOS() || IntPtr.Size != 8)
                    throw new PlatformNotSupportedException("This physical platform has no supported imported-sound source.");
                gateWait = ImportGate.WaitAsync(token); await gateWait.ConfigureAwait(false); gateHeld = true;
                token.ThrowIfCancellationRequested();
                library.AllocateAndPin(); name.AllocateAndPin();
                nativeFactoryAttempted = true;
                var created = NativeCreate(ref context); nativeFactoryReturned = context != IntPtr.Zero; Check(created);
                if (!nativeFactoryReturned) throw Held();
                Check(NativeStart(context, ref nativeState, ref nativeRetirement));
                if (nativeState == 2)
                {
                    Check(NativeVerify(context, ref nativeRetirement));
                    result = new(true, 0, Array.AsReadOnly(Array.Empty<ProfileSoundFact>()));
                    lock (gate) knownCapture = result;
                    if (required.Length != 0) throw new FileNotFoundException("A required imported sound is not retained.");
                }
                else
                {
                    if (nativeState != 1) throw Held();
                    Check(NativeLibrary(context, library.Pointer, library.Length));
                    var terminator = Array.IndexOf(library.Bytes!, (byte)0);
                    if (terminator < 2) throw Held();
                    actualLibrary = new UTF8Encoding(false, true).GetString(library.Bytes!, 0, terminator);
                    long total = 0;
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        Check(NativeNext(context, name.Pointer, name.Length, ref nextState, ref nextLength,
                            ref nativeRetirement));
                        if (nextState == 0) break;
                        if (nextState == 2) { ignored = checked(ignored + 1); continue; }
                        if (nextState != 1 || count >= 8 || name.Bytes![51] != 0 ||
                            nextLength < HeaderBytes || nextLength > MaximumWaveBytes) throw Held();
                        var entry = entries[count];
                        entry.Name = Encoding.ASCII.GetString(name.Bytes!, 0, 51);
                        if (!IsImportedLeaf(entry.Name)) throw Held();
                        for (var prior = 0; prior < count; prior++)
                            if (entries[prior].Name == entry.Name) throw Held();
                        entry.NativeIndex = count; entry.Length = nextLength; total = checked(total + entry.Length);
                        if (total > 16 * 1024 * 1024) throw Held();
                        count++;
                    }
                    Check(NativeVerify(context, ref nativeRetirement));
                    foreach (var requested in required)
                    {
                        var found = false;
                        for (var i = 0; i < count; i++) if (entries[i].Name == requested) found = true;
                        if (!found) throw new FileNotFoundException("A required imported sound is not retained.");
                    }
                    if (count != 0)
                    {
                        header.Allocate(); chunk.Allocate(); eof.Allocate(); digest.Allocate();
                        hashFactoryAttempted = true; hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        hashFactoryReturned = true;
                    }
                    for (var i = 0; i < count; i++)
                    {
                        var entry = entries[i];
                        // These are actual retained owners, not admissions from census DTOs.
                        archiveGroup?.PrepareOutput(this, i); // Selected Stage shell before leaf/read factories.
                        entry.Payload = ProfileManagedBlobSourceRead.Reserve(actualLibrary,
                            ["Sounds", entry.Name!], RecordBody, RecordRetirement);
                        entry.Producer = entry.Payload.RunExistingReadAsync<ProfileSoundFact>(
                            (file, cancellation) => CopyCanonicalAsync(entry, file, cancellation), token);
                        var fact = await entry.Producer.ConfigureAwait(false);
                        if (fact is null) throw new FileNotFoundException("An observed imported sound disappeared.");
                        entry.Known = fact;
                    }
                    Check(NativeVerify(context, ref nativeRetirement));
                    var facts = new ProfileSoundFact[count];
                    for (var i = 0; i < facts.Length; i++) facts[i] = entries[i].Known ?? throw Held();
                    result = new(false, ignored, Array.AsReadOnly(facts));
                    lock (gate) knownCapture = result;
                }
            }
            catch (Exception error) { first = error; if (!ReferenceEquals(error, firstRetirement)) RecordBody(error); }
            finally
            {
                try { current.Value = frame.Parent; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                lock (gate) frame.Active = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result ?? throw Held();
        }

        private async Task<ProfileSoundFact> CopyCanonicalAsync(Entry entry, FileStream file, CancellationToken token)
        {
            RequireCurrent(); entry.File = file;
            entry.Borrow = new(file.SafeFileHandle); // Actual slot precedes DangerousAddRef.
            entry.Borrow.Acquire();
            Check(NativeMatch(context, entry.Borrow.Descriptor, entry.NativeIndex, entry.Length,
                ref nativeRetirement));
            if (file.Length != entry.Length) throw Held();
            var stage = archiveGroup is null ? stages(new(entry.Name!, entry.Length)) : entry.Stage ?? throw Held();
            entry.Stage = stage ?? throw Held(); // Strong actual stage before its first producer.
            stageTask = stage.CreateAsync(token); await stageTask.ConfigureAwait(false);
            await ReadExactlyAsync(file, header.Bytes!, token).ConfigureAwait(false);
            ValidateCanonicalHeader(header.Bytes!, entry.Length);
            hash!.AppendData(header.Bytes!);
            stageTask = stage.WriteAsync(header.Bytes!, token); await stageTask.ConfigureAwait(false);
            var remaining = entry.Length - HeaderBytes;
            while (remaining > 0)
            {
                var wanted = checked((int)Math.Min(remaining, chunk.Length));
                await ReadExactlyAsync(file, chunk.Bytes!.AsMemory(0, wanted), token).ConfigureAwait(false);
                hash.AppendData(chunk.Bytes!, 0, wanted);
                stageTask = stage.WriteAsync(chunk.Bytes!.AsMemory(0, wanted), token);
                await stageTask.ConfigureAwait(false); remaining -= wanted;
            }
            actualRead = new(this, file, eof.Bytes!, token); var trailing = actualRead.Start();
            if (await trailing.ConfigureAwait(false) != 0 || !hash.TryGetHashAndReset(digest.Bytes!, out var length) || length != 32)
                throw Held();
            var hexadecimal = Convert.ToHexStringLower(digest.Bytes!);
            if (!string.Equals(Prefix + hexadecimal[..32] + ".wav", entry.Name, StringComparison.Ordinal))
                throw new InvalidDataException("The imported sound name does not match its complete canonical bytes.");
            Check(NativeMatch(context, entry.Borrow.Descriptor, entry.NativeIndex, entry.Length,
                ref nativeRetirement));
            var fact = new ProfileSoundFact(entry.Name!, entry.Length, hexadecimal);
            entry.Known = fact; // Real observed content survives later stage/physical cleanup failure.
            stageSeal = stage.SealAsync(token); entry.KnownStage = await stageSeal.ConfigureAwait(false);
            if (entry.KnownStage.PlaintextLength != entry.Length || entry.KnownStage.PlaintextSha256 != hexadecimal)
                throw Held();
            return fact;
        }

        private async Task ReadExactlyAsync(FileStream file, Memory<byte> destination, CancellationToken token)
        {
            for (var read = 0; read < destination.Length;)
            {
                actualRead = new(this, file, destination[read..], token); var actual = actualRead.Start();
                var bytes = await actual.ConfigureAwait(false);
                if (bytes <= 0 || bytes > destination.Length - read) throw new EndOfStreamException();
                read += bytes;
            }
        }
        private sealed class ReadInvocation
        {
            private readonly ProfileSoundCapture owner;
            private readonly FileStream file;
            private readonly Memory<byte> destination;
            private readonly CancellationToken token;
            private readonly TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task<int> producer;
            private ValueTask<int> actual;
            internal ReadInvocation(ProfileSoundCapture owner, FileStream file, Memory<byte> destination, CancellationToken token)
            { this.owner = owner; this.file = file; this.destination = destination; this.token = token; producer = ProduceAsync(); }
            internal Task<int> ActualProducer => producer;
            internal Task<int> Start() { start.TrySetResult(); return producer; }
            private async Task<int> ProduceAsync()
            {
                await start.Task.ConfigureAwait(false);
                try { owner.RequireCurrent(); actual = file.ReadAsync(destination, token); return await actual.ConfigureAwait(false); }
                catch (Exception error) { owner.RecordBody(error); throw; }
            }
        }

        public ValueTask DisposeAsync()
        {
            RequireNotCurrentProducer(); TaskCompletionSource completion; Task? actual; Frame frame;
            lock (gate)
            {
                if (close is not null) return new(close);
                frame = new(this, current.Value) { Active = true };
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously); actual = producer; close = completion.Task;
            }
            try { closeRunner = CloseAsync(actual, frame, completion); }
            catch (Exception error) { RecordRetirement(error); completion.TrySetException(error); }
            return new(completion.Task);
        }
        private async Task CloseAsync(Task? actual, Frame frame, TaskCompletionSource completion)
        {
            Exception? first = null;
            try
            {
                current.Value = frame;
                if (actual is not null) try { await actual.ConfigureAwait(false); } catch { /* Stored body A is not close B. */ }
                if (actualRead is { } read) try { await read.ActualProducer.ConfigureAwait(false); } catch { }
                // Dependent SDK descriptors retire before native context, hash, buffers or import gate.
                foreach (var entry in entries)
                {
                    if (entry.Payload is null) continue;
                    try { await entry.Payload.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                    if (first is null && entry.Borrow is { } borrow)
                    {
                        try { borrow.Dispose(); entry.Borrow = null; }
                        catch (Exception error) { first ??= error; RecordRetirement(error); }
                    }
                }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                if (nativeFactoryAttempted && !nativeFactoryReturned)
                    throw new IOException("The sound-context factory supplied no physically qualified receiver.");
                if (context != IntPtr.Zero)
                {
                    var native = NativeClose(context);
                    if (native != 0) throw NativeError(native);
                    var retired = NativeDestroy(context);
                    if (retired != 0) throw NativeError(retired);
                    context = IntPtr.Zero;
                }
                lock (gate) if (firstRetirement is { } debt) ExceptionDispatchInfo.Capture(debt).Throw();
                if (hashFactoryAttempted && !hashFactoryReturned)
                    throw new IOException("The sound hash factory supplied no physically qualified receiver.");
                if (hash is { } hasher) { hasher.Dispose(); hash = null; }
                foreach (var buffer in new[] { library, name, header, chunk, eof, digest }) buffer.Dispose();
                if (gateHeld) { ImportGate.Release(); gateHeld = false; }
            }
            catch (Exception error) { RecordRetirement(error); lock (gate) first = firstRetirement ?? error; }
            finally
            {
                try { current.Value = frame.Parent; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                lock (gate) frame.Active = false;
            }
            if (first is null)
            {
                try { Source.RetireConfirmed(this); completion.TrySetResult(); }
                catch (Exception error) { RecordRetirement(error); completion.TrySetException(error); }
            }
            else completion.TrySetException(first);
        }
        private void Check(int error)
        {
            if (error != 0)
            {
                if (firstNativeBody == 0) firstNativeBody = error; // Raw native status before fallible diagnostics.
                var body = NativeError(error); RecordBody(body);
                if (nativeRetirement != 0) RecordRetirement(NativeError(nativeRetirement));
                ExceptionDispatchInfo.Capture(body).Throw();
            }
            if (nativeRetirement != 0)
            { var debt = NativeError(nativeRetirement); RecordRetirement(debt); ExceptionDispatchInfo.Capture(debt).Throw(); }
        }
        private void RecordBody(Exception error)
        {
            lock (gate) { if (ReferenceEquals(error, firstRetirement)) return; firstBody ??= error; }
            try { observeBody(error); } catch { }
        }
        private void RecordRetirement(Exception error)
        { lock (gate) firstRetirement ??= error; try { observeRetirement(error); } catch { } }
        private void RequireCurrent()
        {
            for (var frame = current.Value; frame is not null; frame = frame.Parent)
                if (frame.Active && ReferenceEquals(frame.Owner, this)) return;
            throw Held();
        }
        private void RequireNotCurrentProducer()
        { for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (frame.Active && ReferenceEquals(frame.Owner, this)) throw Held(); }
        internal sealed class Frame(ProfileSoundCapture owner, Frame? parent)
        { internal readonly ProfileSoundCapture Owner = owner; internal readonly Frame? Parent = parent;
          internal bool Active; internal Task? Actual; }
        private sealed class Entry
        {
            internal string? Name;
            internal long Length;
            internal int NativeIndex;
            internal ProfileManagedBlobSourceRead? Payload;
            internal Task<ProfileSoundFact?>? Producer;
            internal FileStream? File;
            internal BorrowedDescriptor? Borrow;
            internal ProfileExportOutputRegistry.StageProducer? Stage;
            internal ProfileSoundFact? Known;
            internal ProfileExportPrivateStage.StageFact? KnownStage;
        }
        private sealed class BorrowedDescriptor(SafeFileHandle actual) : IDisposable
        {
            private readonly SafeFileHandle handle = actual;
            private bool acquired, attempted;
            private Exception? failed;
            internal void Acquire() { handle.DangerousAddRef(ref acquired); }
            internal int Descriptor => acquired ? checked((int)handle.DangerousGetHandle()) : throw Held();
            public void Dispose()
            {
                if (attempted) { if (failed is not null) ExceptionDispatchInfo.Capture(failed).Throw(); return; }
                attempted = true;
                try { if (acquired) { handle.DangerousRelease(); acquired = false; } }
                catch (Exception error) { failed = error; throw; }
            }
        }
        private sealed class Buffer(int length) : IDisposable
        {
            internal readonly int Length = length;
            internal byte[]? Bytes;
            private GCHandle pin;
            private bool pinAttempted, pinReturned, retired;
            private Exception? failed;
            internal void Allocate() { Bytes ??= new byte[Length]; }
            internal void AllocateAndPin()
            {
                Allocate(); pinAttempted = true; pin = GCHandle.Alloc(Bytes!, GCHandleType.Pinned); pinReturned = true;
            }
            internal IntPtr Pointer => pinReturned ? pin.AddrOfPinnedObject() : throw Held();
            public void Dispose()
            {
                if (retired) { if (failed is not null) ExceptionDispatchInfo.Capture(failed).Throw(); return; }
                retired = true;
                try
                {
                    if (pinAttempted && !pinReturned) throw new IOException("The sound buffer pin has no qualified receiver.");
                    if (pinReturned) { var actual = pin; actual.Free(); pinReturned = false; }
                    if (Bytes is { } buffer) { CryptographicOperations.ZeroMemory(buffer); Bytes = null; }
                }
                catch (Exception error) { failed = error; throw; }
            }
        }
    }

    // Pure transferred-data validation reuses this exact source-independent
    // canonical PCM syntax. It does not enter any native sound/source owner.
    internal static void ValidateTransferredCanonicalWaveHeader(ReadOnlySpan<byte> h, long length) =>
        ValidateCanonicalHeader(h, length);

    private static void ValidateCanonicalHeader(ReadOnlySpan<byte> h, long length)
    {
        if (h.Length != HeaderBytes || length < HeaderBytes || length > MaximumWaveBytes ||
            !h[..4].SequenceEqual("RIFF"u8) || BinaryPrimitives.ReadUInt32LittleEndian(h[4..8]) != length - 8 ||
            !h[8..16].SequenceEqual("WAVEfmt "u8) || BinaryPrimitives.ReadUInt32LittleEndian(h[16..20]) != 16 ||
            BinaryPrimitives.ReadUInt16LittleEndian(h[20..22]) != 1 || !h[36..40].SequenceEqual("data"u8))
            throw new InvalidDataException("The retained imported sound is not canonical PCM WAVE.");
        var channels = BinaryPrimitives.ReadUInt16LittleEndian(h[22..24]);
        var rate = BinaryPrimitives.ReadUInt32LittleEndian(h[24..28]);
        var byteRate = BinaryPrimitives.ReadUInt32LittleEndian(h[28..32]);
        var alignment = BinaryPrimitives.ReadUInt16LittleEndian(h[32..34]);
        var bits = BinaryPrimitives.ReadUInt16LittleEndian(h[34..36]);
        var bytes = BinaryPrimitives.ReadUInt32LittleEndian(h[40..44]);
        if (channels is < 1 or > 2 || bits != 16 || rate is not (8000 or 11025 or 16000 or 22050 or 32000 or 44100 or 48000) ||
            alignment != channels * 2 || byteRate != rate * alignment || bytes == 0 || bytes != length - HeaderBytes ||
            bytes % alignment != 0 || bytes >= (long)rate * alignment * 30)
            throw new InvalidDataException("The retained imported sound exceeds the supported PCM contract.");
    }
    private static IOException Held() => new("The actual sound source or its retained dependency is unavailable.");
    private static IOException NativeError(int error) => new("The imported-sound native source operation could not be confirmed.", new Win32Exception(error));

    [DllImport("__Internal", EntryPoint = "tapal_sound_capture_create_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int NativeCreate(ref IntPtr context);
    [DllImport("__Internal", EntryPoint = "tapal_sound_capture_start_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int NativeStart(IntPtr context, ref int state, ref int retirement);
    [DllImport("__Internal", EntryPoint = "tapal_sound_capture_library_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int NativeLibrary(IntPtr context, IntPtr destination, int capacity);
    [DllImport("__Internal", EntryPoint = "tapal_sound_capture_next_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int NativeNext(IntPtr context, IntPtr name, int capacity, ref int state, ref long length, ref int retirement);
    [DllImport("__Internal", EntryPoint = "tapal_sound_capture_verify_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int NativeVerify(IntPtr context, ref int retirement);
    [DllImport("__Internal", EntryPoint = "tapal_sound_capture_match_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int NativeMatch(IntPtr context, int descriptor, int index, long length, ref int retirement);
    [DllImport("__Internal", EntryPoint = "tapal_sound_capture_close_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int NativeClose(IntPtr context);
    [DllImport("__Internal", EntryPoint = "tapal_sound_capture_destroy_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int NativeDestroy(IntPtr context);
}
