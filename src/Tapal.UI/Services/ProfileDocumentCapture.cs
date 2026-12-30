using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record ProfileDocumentOwnerBinding(object ActualOwner, IProfileMutationParticipant Participant);

public interface IProfileDocumentCaptureLifetime
{
    Task CloseProfileDocumentCaptureAsync();
}

/// <summary>Pure bounded private-document capture under privately issued physical exclusion.</summary>
/// <remarks>This component issues no complete-profile or restorable-profile result.</remarks>
public sealed partial class ProfileDocumentCapture : IProfileDocumentCaptureLifetime
{
    private const int MaximumDocuments = 128;
    private const int MaximumDirectoryEntries = 16_384;
    private const int MaximumScalarBytes = 256 * 1024 * 1024;
    private const long MaximumWholeBytes = 1024L * 1024 * 1024;
    private const int MaximumJsonTokens = 10_000_000;
    private readonly IPlatformServices platform;
    private readonly ProfileMutationDomain domain;
    private readonly Dictionary<Type, ProfileDocumentOwnerBinding> bindings;
    private readonly Definition[] definitions;
    private readonly object gate = new();
    private Operation? active;
    private Task? close;
    private static readonly AsyncLocal<Operation?> current = new();
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly UnicodeEncoding Utf16Little = new(false, false, true);
    private static readonly UnicodeEncoding Utf16Big = new(true, false, true);
    private static readonly JsonSerializerOptions MetadataOptions = new(JsonSerializerDefaults.Web);
    private static readonly AppJsonSerializerContext Metadata = new(MetadataOptions);

    private sealed record Encryption(string KeyName, string Context, bool UsesPayloadSchema = false);
    private sealed record Definition(string Name, bool DataDirectory, Type OwnerType, Type PayloadType,
        int FirstSchema, int LastSchema, string[] RequiredFields, Encryption? Encryption = null,
        bool ArrayPayload = false, bool ExcludedAuthorization = false);
    private sealed record Slot(Definition Definition, string Path, string RelativeName,
        ProfileDocumentRole Role, bool Required, bool DirectoryObserved = false);

    private ProfileDocumentCapture(IPlatformServices platform, ProfileMutationDomain domain,
        Dictionary<Type, ProfileDocumentOwnerBinding> bindings, Definition[] definitions)
    { this.platform = platform; this.domain = domain; this.bindings = bindings; this.definitions = definitions; }

    public static ProfileDocumentOwnerBinding CreateActualLabelDraftOwner(IPlatformServices platform,
        ProfileMutationDomain domain, ProfileDocumentMutationBindings bindings)
        => LabelCategoryDraftStore.ConfigureActualOwner(platform, domain, bindings);

    public static ProfileDocumentCapture CreateConfigured(IPlatformServices platform,
        ProfileMutationDomain domain, IReadOnlyList<ProfileDocumentOwnerBinding> actualOwners)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(actualOwners);
        if (actualOwners.Count > 64) throw new InvalidOperationException("The document owner budget is full.");
        if (HelperAccessPreferenceService.Contract.TransferPolicy != PreferenceTransferPolicy.NotAvailable ||
            HelperAccessPreferenceService.Contract.DataKind != PreferenceDataKind.HelperAuthorization)
            throw new InvalidOperationException("The helper authorization exclusion contract changed.");
        var fixedDefinitions = FixedDefinitions();
        var requiredTypes = fixedDefinitions.Select(definition => definition.OwnerType).Distinct().ToArray();
        var byType = new Dictionary<Type, ProfileDocumentOwnerBinding>();
        foreach (var binding in actualOwners)
        {
            ArgumentNullException.ThrowIfNull(binding);
            ArgumentNullException.ThrowIfNull(binding.ActualOwner);
            domain.RequireOwnParticipant(binding.Participant, binding.ActualOwner);
            ProfileDocumentMutationOwnership.RequireExactBinding(domain, binding.ActualOwner, binding.Participant);
            var type = binding.ActualOwner.GetType();
            if (!requiredTypes.Contains(type) || !byType.TryAdd(type, binding))
                throw new InvalidOperationException("The document registry contains an unexpected or duplicate actual owner.");
        }
        if (byType.Count != requiredTypes.Length || requiredTypes.Any(type => !byType.ContainsKey(type)))
            throw new InvalidOperationException("The actual complete document owner registry is unavailable.");
        foreach (var definition in fixedDefinitions)
            ProfileDocumentMutationOwnership.BindPath(byType[definition.OwnerType].ActualOwner,
                Path.Combine(definition.DataDirectory ? platform.Paths.DataDirectory : platform.Paths.ConfigDirectory,
                    definition.Name));
        return new ProfileDocumentCapture(platform, domain, byType, fixedDefinitions);
    }

    /// <summary>Invokes the actual consumer while every source read loan remains owned.</summary>
    /// <remarks>Payload memories are borrowed through the awaited consumer task. Copy or stage them before returning.</remarks>
    public Task CaptureAsync(IProfileMutationPause actualPause,
        Func<ProfileDocumentSnapshot, CancellationToken, Task> actualConsumer, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualPause);
        ArgumentNullException.ThrowIfNull(actualConsumer);
        return CaptureCoreAsync(actualPause,
            (snapshot, _, _, _, callbackToken) => actualConsumer(snapshot, callbackToken), token);
    }

    // This internal consumer receives actual source registration/observers only
    // inside the already-admitted read. A snapshot remains data-only.
    internal delegate Task QueuedTransferConsumer(ProfileDocumentSnapshot snapshot,
        Action<IAsyncDisposable> retainActualTemporary,
        Action<Exception> recordActualBody, Action<Exception> recordActualTemporaryRetirement,
        CancellationToken token);

    internal Task CaptureForQueuedTransferAsync(IProfileMutationPause actualPause,
        QueuedTransferConsumer actualConsumer, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualPause);
        ArgumentNullException.ThrowIfNull(actualConsumer);
        return CaptureCoreAsync(actualPause, actualConsumer, token);
    }

    internal Task CaptureForAssetTransferAsync(IProfileMutationPause actualPause,
        Tapal.Platform.ProfileExportOutputRegistry actualOutputRegistry,
        Tapal.Platform.ProfileExportAssetLedger actualAssetLedger, ProfilePhysicalResourceLoan actualOutputResources,
        Func<ProfileTransferDocumentArchiveEntry, ProfileTransferDocumentProjection, CancellationToken, Task> documentConsumer,
        Func<ProfileTransferQueuedArchiveEntry, ProfileTransferQueuedProjection, CancellationToken, Task> composerConsumer,
        CancellationToken token, PhotoContextSpool? actualPhotoSpool = null,
        Func<ProfileDocumentSnapshot, CancellationToken, Task>? actualSnapshotObserver = null)
    {
        ArgumentNullException.ThrowIfNull(actualPause); ArgumentNullException.ThrowIfNull(actualOutputRegistry);
        ArgumentNullException.ThrowIfNull(actualAssetLedger); ArgumentNullException.ThrowIfNull(actualOutputResources);
        ArgumentNullException.ThrowIfNull(documentConsumer); ArgumentNullException.ThrowIfNull(composerConsumer);
        Operation operation;
        lock (gate)
        {
            if (close is not null || active is not null) throw new InvalidOperationException("The document capture slot is unavailable.");
            operation = new Operation(this); active = operation;
            try
            {
                operation.AssetIngress = AssetIngressContext.Reserve(this, actualAssetLedger, actualOutputRegistry);
                if (actualSnapshotObserver is not null) operation.CaptureObservationRegistry = actualOutputRegistry;
                if (actualPhotoSpool is not null)
                {
                    actualOutputRegistry.RequirePhotoContextSpool(actualPhotoSpool);
                    operation.PhotoAccountContext = new PhotoAccountIngress(this, operation, actualOutputRegistry, actualPhotoSpool);
                }
            }
            catch (Exception error)
            {
                operation.FirstFailure = error; operation.Completion.TrySetException(error);
                // A receiver admitted before a later memory failure stays under
                // this exact operation; its cached close is not inferred here.
                if (operation.AssetIngress is null) active = null;
                throw;
            }
        }
        _ = RunAsync(operation, actualPause, async (snapshot, retain, recordBody, recordB, ct) =>
        {
            // This is the actual all-slot snapshot, including absent and grant-only
            // facts. The observer settles before transfer/parser/source retirement.
            if (actualSnapshotObserver is not null)
                try { await actualSnapshotObserver(snapshot, ct).ConfigureAwait(false); }
                catch (Exception error)
                { if (actualOutputRegistry.IsRecordedCaptureRetirement(error)) recordB(error); else recordBody(error); throw; }
            await ProfileDocumentTransferProjection.ConsumeAssetBorrowedAsync(snapshot, actualOutputResources, retain,
                recordBody, recordB, operation.AssetIngress!, documentConsumer, composerConsumer, ct).ConfigureAwait(false);
        }, token);
        return operation.Completion.Task;
    }

    internal sealed class AssetIngressContext : IAsyncDisposable
    {
        private readonly ProfileDocumentCapture owner;
        private readonly Operation operation;
        private readonly Tapal.Platform.ProfileExportAssetLedger ledger;
        private readonly object gate = new();
        private readonly FactIngress?[] facts = new FactIngress?[MaximumDocuments];
        private int count;
        private Tapal.Platform.ProfileExportAssetLedger.SourceReceiver? receiver;
        private Task? create, close, actualClose, actualReceiverClose;
        private bool closing;
        private Exception? retirement;
        private static readonly AsyncLocal<IngressFrame?> frame = new();
        private sealed class IngressFrame(AssetIngressContext owner, FactIngress? fact, IngressFrame? parent)
        {
            internal readonly AssetIngressContext Owner = owner;
            internal readonly FactIngress? Fact = fact;
            internal readonly IngressFrame? Parent = parent;
            internal bool Live;
        }
        private AssetIngressContext(ProfileDocumentCapture owner, Operation operation, Tapal.Platform.ProfileExportAssetLedger ledger)
        { this.owner = owner; this.operation = operation; this.ledger = ledger; }
        internal static AssetIngressContext Reserve(ProfileDocumentCapture owner, Tapal.Platform.ProfileExportAssetLedger ledger,
            Tapal.Platform.ProfileExportOutputRegistry actualRegistry)
        {
            var actualOperation = owner.active ?? throw new InvalidOperationException("The document asset operation is unavailable.");
            var actual = new AssetIngressContext(owner, actualOperation, ledger);
            actualOperation.AssetIngress = actual; // Before fallible receiver memory admission.
            actual.ReserveReceiver(actualRegistry); return actual;
        }
        private void ReserveReceiver(Tapal.Platform.ProfileExportOutputRegistry actualRegistry) =>
            receiver = ledger.ReserveSourceReceiver(actualRegistry, new(2, Tapal.Platform.ProfileExportAssetLedger.RootKind.LocalModelDependency,
                Tapal.Platform.ProfileExportAssetLedger.CarrierKind.Document));
        private void RequireLive()
        {
            lock (owner.gate)
                if (!ReferenceEquals(owner.active, operation) || !ReferenceEquals(current.Value, operation) ||
                    !ReferenceEquals(operation.AssetIngress, this) || !operation.ConsumerLive) throw new InvalidOperationException("The actual document asset consumer is unavailable.");
        }
        internal FactIngress ReserveFact(int factOrdinal, ProfileTransferDocumentProjection actualProjection)
        {
            RequireLive();
            lock (gate)
            {
                if (closing || receiver is null || count >= facts.Length || factOrdinal is < 0 or >= MaximumDocuments) throw new InvalidOperationException("The document asset ingress slot is unavailable.");
                for (var i = 0; i < count; i++) if (facts[i]!.Ordinal == factOrdinal) throw new InvalidOperationException("The document asset fact was already admitted.");
                var actual = new FactIngress(this, factOrdinal, actualProjection); facts[count++] = actual; return actual;
            }
        }
        private void RecordBody(Exception error) => owner.RecordProjectionBody(operation, error);
        private void RecordRetirement(Exception error)
        { lock (gate) retirement ??= error; owner.RecordProjectionTemporaryFailure(operation, error); }
        private void RequireNotCurrent(FactIngress? fact)
        {
            for (var actual = frame.Value; actual is not null; actual = actual.Parent)
                if (actual.Live && ReferenceEquals(actual.Owner, this) && (fact is null || ReferenceEquals(actual.Fact, fact)))
                    throw new InvalidOperationException("An asset ingress producer cannot join its encompassing lifetime.");
        }
        internal sealed class FactIngress : IAsyncDisposable
        {
            private readonly AssetIngressContext owner;
            private readonly ProfileTransferDocumentProjection projection;
            internal readonly int Ordinal;
            private byte[]? chunk;
            private char[]? properties;
            private ProfileTransferDocumentArchiveCodec.CapturedAssetReferenceCursor? cursor;
            private Tapal.Platform.ProfileExportAssetLedger.OccurrenceProducer? occurrence;
            private Task? producer, close, actualOccurrenceClose, actualProjectionClose, child;
            private Exception? retirement;
            private bool closing;
            private readonly object gate = new();
            internal FactIngress(AssetIngressContext owner, int ordinal, ProfileTransferDocumentProjection projection)
            { this.owner = owner; Ordinal = ordinal; this.projection = projection; }
            internal Task CopyAsync(ProfileTransferDocumentSourceSlot slot, string relativeName,
                ReadOnlyMemory<byte> actualBorrowedUtf8, CancellationToken token)
            {
                owner.RequireLive(); owner.RequireNotCurrent(this);
                lock (gate)
                {
                    if (producer is not null || closing) throw new InvalidOperationException("The document asset producer was already admitted.");
                    var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var actualFrame = new IngressFrame(owner, this, frame.Value);
                    var actual = RunAsync(actualFrame, start.Task, slot, relativeName, actualBorrowedUtf8, token);
                    producer = actual; actualFrame.Live = true; start.TrySetResult(); return actual;
                }
            }
            private async Task RunAsync(IngressFrame actualFrame, Task start, ProfileTransferDocumentSourceSlot slot,
                string relativeName, ReadOnlyMemory<byte> borrowed, CancellationToken token)
            {
                Exception? first = null;
                try
                {
                    await start.ConfigureAwait(false); frame.Value = actualFrame; owner.RequireLive();
                    chunk = new byte[65536]; properties = new char[512]; // Fixed slots already retained in this fact.
                    owner.create ??= owner.ledger.CreateAsync(token); await owner.create.ConfigureAwait(false);
                    cursor = ProfileTransferDocumentArchiveCodec.PrepareCapturedAssetReferenceCursor(slot, relativeName, borrowed, properties, token);
                    while (cursor.Next() is { } reference)
                    {
                        token.ThrowIfCancellationRequested(); actualOccurrenceClose = null;
                        var presence = reference.IsNull ? Tapal.Platform.ProfileExportAssetLedger.Presence.Null :
                            reference.Utf8Length == 0 ? Tapal.Platform.ProfileExportAssetLedger.Presence.Empty : Tapal.Platform.ProfileExportAssetLedger.Presence.Value;
                        var layout = new Tapal.Platform.ProfileExportAssetLedger.OccurrenceLayout(new(2,
                            Tapal.Platform.ProfileExportAssetLedger.RootKind.LocalModelDependency, Tapal.Platform.ProfileExportAssetLedger.CarrierKind.Document),
                            reference.FieldOrdinal == 3 ? Tapal.Platform.ProfileExportAssetLedger.AssetType.ModelContent : Tapal.Platform.ProfileExportAssetLedger.AssetType.RegistrationFolderDependency,
                            presence, presence == Tapal.Platform.ProfileExportAssetLedger.Presence.Value ? reference.Opaque ?
                                Tapal.Platform.ProfileExportAssetLedger.KeyEncoding.Blob : Tapal.Platform.ProfileExportAssetLedger.KeyEncoding.Utf8 :
                                reference.IsContainer ? Tapal.Platform.ProfileExportAssetLedger.KeyEncoding.None : Tapal.Platform.ProfileExportAssetLedger.KeyEncoding.Utf8,
                            Ordinal, checked(reference.FieldOrdinal + (reference.Opaque ? 8 : 0)), reference.ElementOrdinal, 0, reference.Utf8Length, 0);
                        occurrence = owner.receiver!.ReserveOccurrence(layout);
                        child = occurrence.CreateAsync(token); await child.ConfigureAwait(false);
                        long copied = 0;
                        while (cursor.ReadChunk(chunk) is var amount && amount != 0)
                        { child = occurrence.WriteKeyChunkAsync(chunk.AsMemory(0, amount), token); await child.ConfigureAwait(false); copied = checked(copied + amount); }
                        if (copied != reference.Utf8Length) throw new InvalidDataException("The captured historical reference length is incoherent.");
                        child = occurrence.SealAsync(token); await child.ConfigureAwait(false);
                        try { actualOccurrenceClose = CloseOccurrenceAsync(occurrence); await actualOccurrenceClose.ConfigureAwait(false); occurrence = null; }
                        catch (Exception error) { retirement ??= error; owner.RecordRetirement(error); throw; }
                    }
                }
                catch (Exception error) { first = error; if (!ReferenceEquals(error, retirement)) { owner.RecordBody(error); projection.RecordBodyFailure(error); } }
                finally
                {
                    try { frame.Value = actualFrame.Parent; }
                    catch (Exception error) { first ??= error; retirement ??= error; owner.RecordRetirement(error); }
                    actualFrame.Live = false;
                }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            }
            public ValueTask DisposeAsync()
            {
                owner.RequireNotCurrent(this);
                lock (gate)
                {
                    if (close is not null) return new(close);
                    var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var actualFrame = new IngressFrame(owner, this, frame.Value);
                    var actual = CloseAsync(actualFrame, start.Task); close = actual; closing = true;
                    actualFrame.Live = true; start.TrySetResult(); return new(actual);
                }
            }
            private async Task CloseAsync(IngressFrame actualFrame, Task start)
            {
                Exception? first = null;
                try
                {
                    await start.ConfigureAwait(false); frame.Value = actualFrame;
                    if (producer is { } actual) try { await actual.ConfigureAwait(false); } catch (Exception error) { if (!ReferenceEquals(error, retirement)) owner.RecordBody(error); }
                    if (occurrence is { } actualOccurrence)
                    { actualOccurrenceClose ??= CloseOccurrenceAsync(actualOccurrence); await actualOccurrenceClose.ConfigureAwait(false); occurrence = null; }
                    if (retirement is { } failed) throw failed;
                    // Genuine copied commands retire before parser/transcode
                    // scratch. Full output consumer/Registry remains external.
                    actualProjectionClose ??= CloseProjectionAsync(projection); await actualProjectionClose.ConfigureAwait(false);
                    if (chunk is { } bytes) CryptographicOperations.ZeroMemory(bytes);
                    if (properties is { } characters) Array.Clear(characters);
                }
                catch (Exception error) { first = error; retirement ??= error; owner.RecordRetirement(error); }
                finally
                {
                    try { frame.Value = actualFrame.Parent; }
                    catch (Exception error) { first ??= error; retirement ??= error; owner.RecordRetirement(error); }
                    actualFrame.Live = false;
                }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                cursor?.ReleaseBorrowed(); cursor = null; chunk = null; properties = null;
            }
            private static async Task CloseOccurrenceAsync(Tapal.Platform.ProfileExportAssetLedger.OccurrenceProducer actual) => await actual.DisposeAsync().ConfigureAwait(false);
            private static async Task CloseProjectionAsync(ProfileTransferDocumentProjection actual) => await actual.CaptureTemporaryRetirement.DisposeAsync().ConfigureAwait(false);
        }
        private static async Task CloseReceiverAsync(Tapal.Platform.ProfileExportAssetLedger.SourceReceiver actual) => await actual.DisposeAsync().ConfigureAwait(false);
        public ValueTask DisposeAsync()
        {
            RequireNotCurrent(null);
            lock (gate)
            {
                if (close is not null) return new(close);
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var actualFrame = new IngressFrame(this, null, frame.Value);
                actualClose = CloseAsync(actualFrame, start.Task); close = actualClose; closing = true;
                actualFrame.Live = true; start.TrySetResult(); return new(close);
            }
        }
        private async Task CloseAsync(IngressFrame actualFrame, Task start)
        {
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false); frame.Value = actualFrame;
                for (var i = 0; i < count; i++)
                    try { await facts[i]!.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                if (receiver is { } actual) try { actualReceiverClose ??= CloseReceiverAsync(actual); await actualReceiverClose.ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                if (retirement is { } failed) first ??= failed;
            }
            catch (Exception error) { first ??= error; RecordRetirement(error); }
            finally
            {
                try { frame.Value = actualFrame.Parent; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                actualFrame.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    private Task CaptureCoreAsync(IProfileMutationPause actualPause,
        QueuedTransferConsumer actualConsumer, CancellationToken token)
    {
        Operation admitted;
        lock (gate)
        {
            if (close is not null || active is not null)
                throw new InvalidOperationException("The document capture slot is unavailable.");
            admitted = new Operation(this); active = admitted;
        }
        _ = RunAsync(admitted, actualPause, actualConsumer, token);
        return admitted.Completion.Task;
    }

    private async Task RunAsync(Operation operation, IProfileMutationPause pause,
        QueuedTransferConsumer consumer, CancellationToken token, bool composerCoverageOnly = false)
    {
        var previous = current.Value; current.Value = operation;
        Exception? first = null;
        try
        {
            // Genuine exact-owner loans are registered before any directory,
            // file, key, parser, helper or consumer producer is invoked.
            IEnumerable<ProfileDocumentOwnerBinding> selectedBindings = composerCoverageOnly
                ? new[] { bindings[typeof(ComposerRecoveryService)] }
                : bindings.Values;
            foreach (var binding in selectedBindings)
            {
                var read = domain.RetainCaptureRead(pause, binding.Participant, binding.ActualOwner);
                var physical = new PhysicalRead(platform.SecretStore, operation.Budget, read);
                operation.Reads.Add((binding, read, physical));
                read.RetainPhysicalOwner(physical);
            }
            if (operation.AssetIngress is { } actualIngress)
                foreach (var read in operation.Reads) read.Physical.RetainProjectionPrerequisite(actualIngress);
            if (operation.PhotoAccountContext is { } actualPhotoContext)
                foreach (var read in operation.Reads) read.Physical.RetainProjectionPrerequisite(actualPhotoContext);
            var preflightCustody = operation.Reads[0];
            var slots = await preflightCustody.Read.RunRetainedAsync(preflightCustody.Binding.Participant,
                preflightCustody.Binding.ActualOwner, () => Task.FromResult(PreflightSlots(preflightCustody.Physical,
                    composerCoverageOnly ? definitions.Where(definition => definition.OwnerType == typeof(ComposerRecoveryService)).ToArray() : null)),
                token).ConfigureAwait(false);
            long sourceBytes = 0;
            foreach (var slot in slots)
            {
                token.ThrowIfCancellationRequested();
                var owned = operation.Reads.Single(item => item.Binding.ActualOwner.GetType() == slot.Definition.OwnerType);
                var fact = await owned.Read.RunRetainedAsync(owned.Binding.Participant, owned.Binding.ActualOwner,
                    () => ReadSlotAsync(slot, owned.Physical, token, operation), token).ConfigureAwait(false);
                sourceBytes = checked(sourceBytes + (fact.SourceFileLength ?? 0));
                if (sourceBytes > MaximumWholeBytes)
                    throw new InvalidDataException("The whole private-document source exceeds its byte budget.");
                operation.Facts.Add(fact);
            }
            var logicalBytes = operation.Facts.Sum(fact => (long)fact.LogicalPayload.Length);
            if (logicalBytes > MaximumWholeBytes)
                throw new InvalidDataException("The whole private-document payload exceeds its byte budget.");
            var snapshot = new ProfileDocumentSnapshot(1, Array.AsReadOnly(operation.Facts.ToArray()), logicalBytes);
            // Preflight is complete for every required slot before the consumer
            // sees any payload. The actual returned consumer task is awaited
            // while all exact loans and source buffers remain retained.
            var custody = operation.Reads[0];
            await custody.Read.RunRetainedAsync(custody.Binding.Participant, custody.Binding.ActualOwner,
                async () =>
                {
                    lock (gate) operation.ConsumerLive = true;
                    try
                    {
                        await consumer(snapshot,
                            temporary => RetainProjectionTemporary(operation, temporary),
                            error => RecordProjectionBody(operation, error),
                            error => RecordProjectionTemporaryFailure(operation, error), token).ConfigureAwait(false);
                        return true;
                    }
                    finally { lock (gate) operation.ConsumerLive = false; }
                }, token)
                .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            first = error; operation.FirstFailure ??= error;
            if (operation.CaptureObservationRegistry?.IsRecordedCaptureRetirement(error) == true)
                RecordProjectionTemporaryFailure(operation, error);
            else foreach (var item in operation.Reads) item.Read.RecordBodyFailure(error);
        }
        finally
        {
            var retired = true;
            if (operation.AssetIngress is { } actualIngress)
                try { await actualIngress.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; retired = false; RecordProjectionTemporaryFailure(operation, error); }
            if (operation.PhotoAccountContext is { } actualPhotoContext)
                try { await actualPhotoContext.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; retired = false; RecordProjectionTemporaryFailure(operation, error); }
            if (operation.ProjectionTemporaryAdmitted)
                try { await operation.ProjectionTemporary.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error)
                {
                    first ??= error; retired = false;
                    RecordProjectionTemporaryFailure(operation, error);
                }
            // Each PhysicalRead also owns this same cached temporary barrier as
            // a prerequisite. Unknown B therefore withholds every source helper
            // and buffer even though the outer read registry closes all entries.
            for (var index = operation.Reads.Count - 1; index >= 0; index--)
                try { await operation.Reads[index].Read.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; operation.FirstFailure ??= error; retired = false; }
            lock (gate)
            {
                if (retired && ReferenceEquals(active, operation)) active = null;
                // Uncertain close retains this actual operation, all read loans,
                // buffers and the enclosing domain's physical exclusive lease.
            }
            if (first is null) operation.Completion.TrySetResult();
            else operation.Completion.TrySetException(operation.FirstFailure ?? first);
            current.Value = previous;
        }
    }

    private void RetainProjectionTemporary(Operation operation, IAsyncDisposable actualTemporary)
    {
        ArgumentNullException.ThrowIfNull(actualTemporary);
        lock (gate)
        {
            if (!ReferenceEquals(active, operation) || !ReferenceEquals(current.Value, operation) ||
                !ReferenceEquals(operation.Owner, this) || !operation.ConsumerLive)
                throw new InvalidOperationException("The actual document projection consumer is unavailable.");
            if (operation.ProjectionTemporaryAdmitted && !operation.ProjectionTemporaryRegistered)
                throw new InvalidOperationException("The document projection prerequisite admission is incomplete.");
            // Each current/prepared fact has its own real cached temporary
            // barrier. The preheld group admits it before parser production.
            operation.ProjectionTemporary.Retain(actualTemporary);
            if (operation.ProjectionTemporaryRegistered) return;
            operation.ProjectionTemporaryAdmitted = true;
            foreach (var read in operation.Reads)
                read.Physical.RetainProjectionPrerequisite(operation.ProjectionTemporary);
            operation.ProjectionTemporaryRegistered = true;
        }
    }

    private void RecordProjectionBody(Operation operation, Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        lock (gate) operation.FirstFailure ??= error;
        foreach (var read in operation.Reads) read.Read.RecordBodyFailure(error);
    }

    private void RecordProjectionTemporaryFailure(Operation operation, Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        lock (gate) operation.FirstFailure ??= error;
        foreach (var read in operation.Reads) read.Read.RecordRetirementFailure(error);
    }

    public void RequireNotCurrentCaptureProducer()
    {
        lock (gate)
            if (current.Value is { } producer && ReferenceEquals(producer.Owner, this) && ReferenceEquals(active, producer))
                throw new InvalidOperationException("A document producer cannot close its encompassing capture.");
    }

    public Task CloseProfileDocumentCaptureAsync()
    {
        RequireNotCurrentCaptureProducer();
        Operation? captured; TaskCompletionSource admitted;
        lock (gate)
        {
            if (close is not null) return close;
            captured = active; admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); close = admitted.Task;
        }
        _ = JoinCloseAsync(captured, admitted); return admitted.Task;
    }

    private static async Task JoinCloseAsync(Operation? captured, TaskCompletionSource completion)
    {
        try
        {
            if (captured is not null) await captured.Completion.Task.ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
    }

    private sealed class Operation
    {
        internal ProfileDocumentCapture Owner { get; }
        internal Operation(ProfileDocumentCapture owner)
        {
            Owner = owner;
            ProjectionTemporary = new(error => owner.RecordProjectionTemporaryFailure(this, error));
        }
        internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<(ProfileDocumentOwnerBinding Binding, ProfileMutationReadLease Read, PhysicalRead Physical)> Reads = new(64);
        internal readonly List<ProfileDocumentFact> Facts = new(MaximumDocuments);
        internal Exception? FirstFailure;
        internal bool ConsumerLive;
        internal AssetIngressContext? AssetIngress;
        internal Tapal.Platform.ProfileExportOutputRegistry? CaptureObservationRegistry;
        internal PhotoAccountIngress? PhotoAccountContext;
        internal readonly ProjectionTemporaryGroup ProjectionTemporary;
        internal bool ProjectionTemporaryAdmitted;
        internal bool ProjectionTemporaryRegistered;
        internal readonly BufferBudget Budget = new();
    }

    // At most one distinct temporary barrier per admitted document fact. Two
    // genuine 64-owner loans cover MaximumDocuments (128) without growing the
    // enclosing source adapter's prerequisite resource registry.
    private sealed class ProjectionTemporaryGroup(Action<Exception> recordRetirement) : IAsyncDisposable
    {
        private readonly object gate = new();
        private readonly HashSet<IAsyncDisposable> actual = new(MaximumDocuments, ReferenceEqualityComparer.Instance);
        private readonly ProfilePhysicalResourceLoan first = new(recordRetirement);
        private readonly ProfilePhysicalResourceLoan second = new(recordRetirement);
        private Task? close;

        internal void Retain(IAsyncDisposable actualTemporary)
        {
            ArgumentNullException.ThrowIfNull(actualTemporary);
            lock (gate)
            {
                if (close is not null) throw new InvalidOperationException("The document projection temporary admission is closed.");
                if (actual.Contains(actualTemporary)) return;
                if (actual.Count >= MaximumDocuments) throw new InvalidOperationException("The document projection temporary budget is full.");
                var physical = actual.Count < 64 ? first : second;
                physical.Retain(actualTemporary);
                actual.Add(actualTemporary);
            }
        }

        public ValueTask DisposeAsync()
        {
            TaskCompletionSource admitted;
            lock (gate)
            {
                if (close is not null) return new(close);
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                close = admitted.Task;
            }
            _ = CloseAsync(admitted);
            return new(admitted.Task);
        }

        private async Task CloseAsync(TaskCompletionSource completion)
        {
            Exception? failure = null;
            try { await first.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { failure = error; }
            try { await second.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { failure ??= error; }
            // Each real child retains its exact failed objects and cached B.
            // This shared group never joins source or output consumer tasks.
            if (failure is null) completion.TrySetResult();
            else completion.TrySetException(failure);
        }
    }

    private Slot[] PreflightSlots(PhysicalRead physical, Definition[]? selectedDefinitions = null)
    {
        var sourceDefinitions = selectedDefinitions ?? definitions;
        var slots = sourceDefinitions.Select(definition => new Slot(definition,
            Path.GetFullPath(Path.Combine(definition.DataDirectory ? platform.Paths.DataDirectory : platform.Paths.ConfigDirectory,
                definition.Name)), (definition.DataDirectory ? "data/" : "config/") + definition.Name,
            ProfileDocumentRole.Current, false)).ToList();
        foreach (var definition in sourceDefinitions)
        {
            string? fixedSidecar = definition.Name switch
            {
                "local-tasks.json" => ".backup",
                "cleaning-preferences.json" => ".v1.encrypted-backup",
                "undo-send-window-preferences.json" => ".reset-pending",
                _ => null
            };
            if (fixedSidecar is not null)
                slots.Add(new Slot(definition,
                    Path.GetFullPath(Path.Combine(definition.DataDirectory ? platform.Paths.DataDirectory : platform.Paths.ConfigDirectory,
                        definition.Name + fixedSidecar)),
                    (definition.DataDirectory ? "data/" : "config/") + definition.Name + fixedSidecar,
                    fixedSidecar == ".reset-pending" ? ProfileDocumentRole.ResetJournal : ProfileDocumentRole.LegacyBackup, false));
        }
        var observedDirectories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var directoryGroup in sourceDefinitions.GroupBy(definition => definition.DataDirectory))
        {
            var directory = Path.GetFullPath(directoryGroup.Key ? platform.Paths.DataDirectory : platform.Paths.ConfigDirectory);
            var count = 0;
            try
            {
                var attributes = File.GetAttributes(directory);
                if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0 ||
                    new DirectoryInfo(directory).LinkTarget is not null)
                    throw new InvalidDataException("The private-document directory is not an established regular directory.");
            }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            observedDirectories.Add(directory);
            var entries = physical.OwnHelper(() => Directory.EnumerateFileSystemEntries(directory).GetEnumerator());
            try
            {
                while (entries.MoveNext())
                {
                    var path = entries.Current;
                    if (++count > MaximumDirectoryEntries)
                        throw new InvalidDataException("The private-document directory exceeds its entry budget.");
                    var name = Path.GetFileName(path);
                    foreach (var definition in directoryGroup)
                    {
                        if (string.Equals(name, definition.Name, StringComparison.OrdinalIgnoreCase) && name != definition.Name)
                            throw new InvalidDataException("An aliased private-document filename prevents whole capture.");
                        if (name == definition.Name)
                        {
                            var currentSlot = slots.FindIndex(slot => string.Equals(slot.Path, Path.GetFullPath(path), StringComparison.Ordinal));
                            if (currentSlot < 0) throw new InvalidDataException("The observed current document has no fixed slot.");
                            slots[currentSlot] = slots[currentSlot] with { Required = true };
                            break;
                        }
                        if (name == definition.Name + ".lock" || name == definition.Name + ".writer.lock" || name == definition.Name + ".lifecycle.lock")
                            break; // exact protocol files are not logical documents
                        if (TryKnownSidecar(definition, name, out var role))
                        {
                            var existing = slots.FindIndex(slot => string.Equals(slot.Path, Path.GetFullPath(path), StringComparison.Ordinal));
                            if (existing >= 0) slots[existing] = slots[existing] with { Required = true };
                            else slots.Add(new Slot(definition, Path.GetFullPath(path),
                                (definition.DataDirectory ? "data/" : "config/") + name, role, true));
                            if (slots.Count > MaximumDocuments)
                                throw new InvalidDataException("The private-document sidecar budget is full.");
                            break;
                        }
                        if (name.StartsWith(definition.Name + ".", StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("." + definition.Name + ".", StringComparison.OrdinalIgnoreCase) ||
                            (definition.Name == "mail-accounts.json" && name.StartsWith(".mail-accounts.", StringComparison.OrdinalIgnoreCase)))
                            throw new InvalidDataException("An unregistered managed document artifact prevents whole capture.");
                    }
                }
            }
            catch (DirectoryNotFoundException)
            {
                // Disappearance after enumeration began is not genuine absence.
                throw new InvalidDataException("The document directory changed during source capture.");
            }
        }
        long wholeSourceBytes = 0;
        for (var index = 0; index < slots.Count; index++)
        {
            var slot = slots[index] with { DirectoryObserved = observedDirectories.Contains(Path.GetDirectoryName(slots[index].Path)!) };
            slots[index] = slot;
            try
            {
                var attributes = File.GetAttributes(slot.Path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    new FileInfo(slot.Path).LinkTarget is not null)
                    throw new InvalidDataException("The private-document source contains an unsupported physical entry.");
                var length = new FileInfo(slot.Path).Length;
                if (length <= 0 || length > MaximumScalarBytes)
                    throw new InvalidDataException("The private-document source exceeds its scalar budget.");
                wholeSourceBytes = checked(wholeSourceBytes + length);
                if (wholeSourceBytes > MaximumWholeBytes)
                    throw new InvalidDataException("The whole private-document source exceeds its byte budget.");
                slots[index] = slot with { Required = true };
            }
            catch (FileNotFoundException) when (!slot.Required) { }
            catch (DirectoryNotFoundException) when (!slot.Required && !slot.DirectoryObserved) { }
        }
        var ordered = slots.OrderBy(slot => slot.RelativeName, StringComparer.Ordinal).ToArray();
        if (ordered.Select(slot => slot.RelativeName).Distinct(StringComparer.Ordinal).Count() != ordered.Length)
            throw new InvalidDataException("The document registry contains duplicate physical slots.");
        return ordered;
    }

    private static bool TryKnownSidecar(Definition definition, string name, out ProfileDocumentRole role)
    {
        role = ProfileDocumentRole.PreparedTemporary;
        if (definition.Name == "local-tasks.json" && name == definition.Name + ".backup")
        { role = ProfileDocumentRole.LegacyBackup; return true; }
        if (definition.Name == "cleaning-preferences.json" && name == definition.Name + ".v1.encrypted-backup")
        { role = ProfileDocumentRole.LegacyBackup; return true; }
        if (definition.Name == "undo-send-window-preferences.json")
        {
            if (name == definition.Name + ".reset-pending") { role = ProfileDocumentRole.ResetJournal; return true; }
            if (CanonicalSuffix(name, definition.Name + ".reset-held-", "")) { role = ProfileDocumentRole.ResetHeld; return true; }
            if (CanonicalSuffix(name, definition.Name + ".reset-new-", "")) { role = ProfileDocumentRole.ResetNew; return true; }
        }
        return CanonicalSuffix(name, definition.Name + ".", ".tmp") ||
            CanonicalSuffix(name, "." + definition.Name + ".", ".tmp") ||
            (definition.Name == "mail-accounts.json" && CanonicalSuffix(name, ".mail-accounts.", ".tmp"));
    }

    private static bool CanonicalSuffix(string value, string prefix, string suffix)
    {
        if (!value.StartsWith(prefix, StringComparison.Ordinal) || !value.EndsWith(suffix, StringComparison.Ordinal) ||
            value.Length != prefix.Length + 32 + suffix.Length) return false;
        var part = value.Substring(prefix.Length, 32);
        return Guid.TryParseExact(part, "N", out var id) && id.ToString("N") == part;
    }

    private async Task<ProfileDocumentFact> ReadSlotAsync(Slot slot, PhysicalRead physical, CancellationToken token,
        Operation operation)
    {
        var photoFact = operation.PhotoAccountContext?.ReserveCurrentFact(slot, physical, operation.Facts.Count);
        var file = await physical.ReadExistingFileAsync(slot.Path, slot.Required, slot.DirectoryObserved, token).ConfigureAwait(false);
        var transfer = slot.Definition.ExcludedAuthorization ? ProfileDocumentTransfer.ExcludedAuthorization :
            slot.Definition.Name == "mail-accounts.json" ? ProfileDocumentTransfer.CredentialProjection :
            ProfileDocumentTransfer.CompleteLogicalPayload;
        if (file is null)
        {
            photoFact?.ObserveAbsent();
            return new(slot.RelativeName, slot.Role, ProfileDocumentPresence.Absent, null, null, null, transfer,
                ReadOnlyMemory<byte>.Empty, null, null, slot.Definition.ExcludedAuthorization ? ["helperAuthorization"] : [],
                slot.Definition.ExcludedAuthorization ? ProfileDocumentExclusionAction.ReconsentRequired : ProfileDocumentExclusionAction.None);
        }
        if (slot.Role == ProfileDocumentRole.ResetJournal)
        {
            var text = DecodeText(file, out _);
            var directory = Path.GetDirectoryName(slot.Path)!;
            var referenced = Path.GetFullPath(text);
            if (!Path.IsPathFullyQualified(text) || !string.Equals(Path.GetDirectoryName(referenced), directory, StringComparison.Ordinal) ||
                !CanonicalSuffix(Path.GetFileName(referenced), slot.Definition.Name + ".reset-held-", ""))
                throw new InvalidDataException("The retained setting repair journal has an unsupported reference.");
            physical.RequireRegularExisting(referenced); // never repair or substitute a current default
            var logical = physical.OwnText(Path.GetFileName(referenced));
            return new(slot.RelativeName, slot.Role, ProfileDocumentPresence.Present, null,
                ProfileDocumentSourceForm.RepairJournal, ProfileDocumentPayloadEncoding.Utf8, transfer, logical,
                physical.OwnSha256Hex(logical), file.LongLength, []);
        }
        var payload = await DecodePayloadAsync(slot.Definition, file, physical, token).ConfigureAwait(false);
        var utf8 = GetUtf8Json(payload.Bytes, physical, out var encoding);
        ValidateJsonShape(utf8.Span);
        // Decode already owns an immutable payload document for plaintext
        // and payload-schema envelopes. Reuse that SAME original helper;
        // a second parser instance supplies no additional validation.
        var parsed = payload.ParsedPayload ?? physical.OwnHelper(() => JsonDocument.Parse(utf8));
        var root = parsed.RootElement;
        var schema = ValidatePayloadRoot(slot.Definition, root);
        // Version8's exact ninth progress member and nested event shape are
        // source-document syntax, not portable notification authority.
        if (slot.Definition.Name == "mail-reminders.json" && (schema is 8 or 9))
            MailReplyWatchDocumentInput.Validate(utf8);
        var preservedMain = slot.Definition.Name == "composer-recovery.json" &&
            schema == ComposerPreservedInputContract.MainDocumentSchemaVersion;
        var recipientDefaultsMain = slot.Definition.Name == "composer-recovery.json" &&
            schema == ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion;
        if (preservedMain || recipientDefaultsMain || slot.Definition.Name == ComposerPreservedInputContract.FileName)
        {
            // The original product codec owns the wire6/content1..5 distinction
            // and complete canonical A+B validation under this actual read loan.
            // This produces inert source data, never a target write permission.
            physical.ReservePreservedValidation(utf8.Length);
            using var buffers = ProfileDocumentBufferScope.ReserveOptional(264) ??
                throw new InvalidOperationException("The actual composer capture buffer loan is unavailable.");
            if (preservedMain || recipientDefaultsMain)
                ComposerRecoveryCodec.ValidatePreservedDocumentForCapture(utf8.Span, token, buffers);
            else
            {
                ValidateClosedShape(root, slot.Definition.PayloadType);
                _ = ComposerRecoveryCodec.ValidatePreservedArchiveForCapture(utf8, token, buffers);
            }
        }
        else ValidateClosedShape(root, root.ValueKind == JsonValueKind.Array && slot.Definition.Name == "mail-accounts.json"
            ? typeof(StoredImapSmtpAccount[]) : slot.Definition.PayloadType,
            includeLinkedCleaning:slot.Definition.Name=="cleaning-operation-batch-intents.json" &&
                schema==MailCleaningCohortStorageFormat.LinkedIntentSchema ||
                slot.Definition.Name=="cleaning-operation-batches.json" && schema==MailCleaningCohortStorageFormat.LinkedHistorySchema);
        if (slot.Definition.ExcludedAuthorization)
        {
            // Its contract is NotAvailable / HelperAuthorization. Even a digest
            // or plaintext length could reveal the small grant value. Transfer
            // only explicit presence/schema and reconsent exclusion metadata.
            return new(slot.RelativeName, slot.Role, ProfileDocumentPresence.Present, schema, payload.Form,
                null, transfer, ReadOnlyMemory<byte>.Empty, null, null, ["helperAuthorization"],
                ProfileDocumentExclusionAction.ReconsentRequired);
        }
        byte[] logicalBytes; string[] excluded;
        if (slot.Definition.Name == "mail-accounts.json")
        {
            if (photoFact is not null)
                await photoFact.CopySameReadAsync(root, payload.Form, schema, file.LongLength, token).ConfigureAwait(false);
            logicalBytes = ProjectAccountsWithoutCredentials(root, physical, out excluded);
            encoding = ProfileDocumentPayloadEncoding.Utf8;
        }
        else { logicalBytes = payload.Bytes; excluded = []; }
        return new(slot.RelativeName, slot.Role, ProfileDocumentPresence.Present, schema, payload.Form,
            encoding, transfer, logicalBytes, physical.OwnSha256Hex(logicalBytes),
            file.LongLength, Array.AsReadOnly(excluded), excluded.Length == 0
                ? ProfileDocumentExclusionAction.None : ProfileDocumentExclusionAction.ReconsentRequired);
    }

    private static int? ValidatePayloadRoot(Definition definition, JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array && definition.ArrayPayload) return null;
        if (root.ValueKind != JsonValueKind.Object || !TryMember(root, "schemaVersion", out var schema) ||
            !schema.TryGetInt32(out var version) || version < definition.FirstSchema || version > definition.LastSchema)
            throw new InvalidDataException("The existing private document has an unsupported schema.");
        if (definition.Name == "appearance-preferences.json" && version < 3 &&
            TryMember(root, "uiLanguageTag", out _))
            throw new InvalidDataException("The language member requires appearance schema 3.");
        if (definition.Name == "composer-recovery.json" &&
            version != ComposerPreservedInputContract.MainDocumentSchemaVersion &&
            (TryMember(root, "payloadSchemaVersion", out _) || TryMember(root, "preservedInput", out _)))
            throw new InvalidDataException("The preserved-input members require composer document schema 6.");
        if (definition.Name == "composer-recovery.json" &&
            version is not (ComposerPreservedInputContract.MainDocumentSchemaVersion or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) &&
            TryMember(root, "recipientDefaults", out _))
            throw new InvalidDataException("Recipient defaults provenance requires composer content schema7.");
        if (definition.Name == "composer-recovery.json" &&
            (version < 4 && TryMember(root, "trackRepliesForPreparedSend", out _) ||
             (version is 4 or 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) && (!TryMember(root, "trackRepliesForPreparedSend", out var track) ||
                 track.ValueKind is not (JsonValueKind.True or JsonValueKind.False))))
            throw new InvalidDataException("The composer recovery document does not match its original schema.");
        if (definition.Name == "mail-reminders.json")
        {
            var hasWatches = TryMember(root, "replyWatches", out var watches);
            if (version < 4 && hasWatches || version >= 4 &&
                (!hasWatches || watches.ValueKind != JsonValueKind.Array ||
                 !TryMember(root, "reminders", out var reminders) || reminders.ValueKind != JsonValueKind.Array) ||
                (version < 5 && (TryMember(root, "replyWatchProgress", out _) || TryMember(root, "replyWatchLastVisitedId", out _))) ||
                (version < 6 && (TryMember(root, "pendingSentWatches", out _) ||
                    TryMember(root, "pendingSentLastVisitedOperationId", out _))) ||
                (version >= 5 && (!TryMember(root, "replyWatchProgress", out var progress) || progress.ValueKind != JsonValueKind.Array || progress.GetArrayLength() > 512 ||
                    !TryMember(root, "replyWatchLastVisitedId", out var lastVisited) || lastVisited.ValueKind != JsonValueKind.String)) ||
                (version >= 6 && (!TryMember(root, "pendingSentWatches", out var pending) || pending.ValueKind != JsonValueKind.Array || pending.GetArrayLength() > 512 ||
                    !TryMember(root, "pendingSentLastVisitedOperationId", out var cursor) ||
                    cursor.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))))
                throw new InvalidDataException("The mail reminder document does not match its original schema.");
            if (version < 9 && TryMember(root,"trackedSendIntents",out _) ||
                version == 9 && (!TryMember(root,"trackedSendIntents",out var tracked) ||
                    tracked.ValueKind != JsonValueKind.Array ||
                    !TryMember(root,"pendingSentWatches",out var legacyPending) ||
                    legacyPending.ValueKind != JsonValueKind.Array ||
                    tracked.GetArrayLength() + legacyPending.GetArrayLength() > 512))
                throw new InvalidDataException("The tracked-send history does not match its original schema.");
        }
        foreach (var name in definition.RequiredFields)
            if (!TryMember(root, name, out _))
                throw new InvalidDataException("The existing private document is missing a required schema member.");
        return version;
    }

    private static void ValidateJsonShape(ReadOnlySpan<byte> bytes)
    {
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 64 });
        var tokens = 0;
        while (reader.Read())
        {
            if (++tokens > MaximumJsonTokens ||
                ((reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName) && reader.ValueSpan.Length > MaximumScalarBytes))
                throw new InvalidDataException("The private-document JSON exceeds its finite shape budget.");
        }
        if (reader.BytesConsumed != bytes.Length) throw new InvalidDataException("The private document has trailing data.");
    }

    private static void ValidateClosedShape(JsonElement value, Type type,
        bool replyWatchShape = false, bool allowReplyWatchNull = false,bool includeLinkedCleaning = false)
    {
        replyWatchShape |= type == typeof(MailReplyWatch) || type == typeof(MailReplyWatchSource) ||
            type == typeof(MailReplyObservation) || type == typeof(MailReplyWatchPendingSent) ||
            type == typeof(Tapal.Core.Domain.QueueCreationIdentity) ||
            type == typeof(MailReplyWatchProgress) || type == typeof(MailReplyWatchPositiveAlertIntent);
        if (value.ValueKind == JsonValueKind.Null)
        {
            if (replyWatchShape && !allowReplyWatchNull ||
                type.IsValueType && Nullable.GetUnderlyingType(type) is null)
                throw new InvalidDataException("The private document contains null for a required scalar type.");
            return; // explicit modeled null is preserved, never defaulted
        }
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(byte[]))
        { if (value.ValueKind != JsonValueKind.String) throw new InvalidDataException("The document binary field is malformed."); return; }
        if (value.ValueKind == JsonValueKind.Array)
        {
            if ((OriginalCleaningBatchJson.TryTypeInfo(type, MetadataOptions,includeLinkedCleaning) ?? Metadata.GetTypeInfo(type))?.Kind != JsonTypeInfoKind.Enumerable)
                throw new InvalidDataException("The private document array does not match its modeled schema.");
            var element = type.IsArray ? type.GetElementType() : type.IsGenericType ? type.GetGenericArguments().LastOrDefault() : null;
            if (element is null) throw new InvalidDataException("The private document contains an unsupported array.");
            foreach (var item in value.EnumerateArray()) ValidateClosedShape(item, element, replyWatchShape,includeLinkedCleaning:includeLinkedCleaning);
            return;
        }
        if (value.ValueKind != JsonValueKind.Object)
        {
            ValidateScalar(value, type);
            return; // preserve exact supported raw scalar/enum representation
        }
        var metadata = (OriginalCleaningBatchJson.TryTypeInfo(type, MetadataOptions,includeLinkedCleaning) ?? Metadata.GetTypeInfo(type)) ?? throw new InvalidDataException("The document has no closed generated schema.");
        if (metadata.Kind is not (JsonTypeInfoKind.Object or JsonTypeInfoKind.Dictionary))
            throw new InvalidDataException("The private document object does not match its modeled schema.");
        var names = new HashSet<string>(metadata.Kind == JsonTypeInfoKind.Dictionary
            ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var property in value.EnumerateObject())
        {
            if (!names.Add(property.Name)) throw new InvalidDataException("The private document contains duplicate members.");
            if (metadata.Kind == JsonTypeInfoKind.Dictionary)
            {
                var arguments = type.GetGenericArguments();
                if (arguments.Length != 2 || arguments[0] != typeof(string))
                    throw new InvalidDataException("The document has an unsupported dictionary schema.");
                ValidateClosedShape(property.Value, arguments[1], replyWatchShape,includeLinkedCleaning:includeLinkedCleaning);
                continue;
            }
            var modeled = metadata.Properties.SingleOrDefault(member => !member.IsExtensionData &&
                string.Equals(member.Name, property.Name, StringComparison.OrdinalIgnoreCase));
            if (modeled is null) throw new InvalidDataException("An unknown managed document member prevents whole capture.");
            if (type == typeof(MailIdentity) && modeled.Name.Equals(nameof(MailIdentity.RecipientDefaultsContractVersion),StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind != JsonValueKind.Null &&
                (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out var contractVersion) ||
                    contractVersion != MailIdentity.CurrentRecipientDefaultsContractVersion))
                throw new InvalidDataException("The identity recipient-defaults contract is unsupported; its original document was preserved.");
            var nullableWatchField = replyWatchShape &&
                (Nullable.GetUnderlyingType(modeled.PropertyType) is not null ||
                 type == typeof(MailReplyWatch) && modeled.Name.Equals("reply", StringComparison.OrdinalIgnoreCase) ||
                 type == typeof(MailReplyWatchPendingSent) &&
                     modeled.Name.Equals("gmailResponseMessageId", StringComparison.OrdinalIgnoreCase) ||
                 type == typeof(MailReplyWatchProgress) &&
                     (modeled.Name is "pendingReply" or "positiveAlertIntent") ||
                 type == typeof(Tapal.Core.Domain.QueueCreationIdentity) &&
                     modeled.Name is "principalIssuer" or "principalSubject" or "principalTenantId" or
                         "imapWriterGeneration" or "imapAuthorityDigest");
            ValidateClosedShape(property.Value, modeled.PropertyType, replyWatchShape, nullableWatchField,includeLinkedCleaning);
        }
        foreach (var required in metadata.Properties.Where(property => property.IsRequired ||
            type == typeof(Tapal.Core.Contracts.MailSpecialFolderViewPolicy)))
            if (!names.Contains(required.Name))
                throw new InvalidDataException("The private document is missing a required modeled member.");
    }

    private static void ValidateScalar(JsonElement value, Type type)
    {
        if (type == typeof(string) || type == typeof(char) || type == typeof(Guid) ||
            type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(DateOnly) ||
            type == typeof(TimeOnly) || type == typeof(TimeSpan) || type == typeof(Uri))
        {
            if (value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("The document text scalar is malformed.");
            return;
        }
        if (type == typeof(bool))
        {
            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("The document Boolean scalar is malformed.");
            return;
        }
        if (type.IsEnum)
        {
            // Historical named/numeric values are data, not permission to act.
            if (value.ValueKind == JsonValueKind.String ||
                (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _))) return;
            throw new InvalidDataException("The document enum scalar is malformed.");
        }
        if (value.ValueKind != JsonValueKind.Number)
            throw new InvalidDataException("The private document has an unsupported scalar shape.");
        var supported = type == typeof(int) ? value.TryGetInt32(out _) :
            type == typeof(long) ? value.TryGetInt64(out _) :
            type == typeof(uint) ? value.TryGetUInt32(out _) :
            type == typeof(ulong) ? value.TryGetUInt64(out _) :
            type == typeof(short) ? value.TryGetInt16(out _) :
            type == typeof(ushort) ? value.TryGetUInt16(out _) :
            type == typeof(byte) ? value.TryGetByte(out _) :
            type == typeof(sbyte) ? value.TryGetSByte(out _) :
            type == typeof(decimal) ? value.TryGetDecimal(out _) :
            type == typeof(double) ? value.TryGetDouble(out var floating) && double.IsFinite(floating) :
            type == typeof(float) && value.TryGetSingle(out var single) && float.IsFinite(single);
        if (!supported) throw new InvalidDataException("The document numeric scalar is outside its modeled range.");
    }

    private static bool TryMember(JsonElement value, string name, out JsonElement member)
    {
        foreach (var property in value.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { member = property.Value; return true; }
        member = default; return false;
    }
    private static JsonElement Member(JsonElement value, string name)
        => TryMember(value, name, out var member) ? member : throw new InvalidDataException("A supported document member is missing.");

    private static string DecodeText(byte[] bytes, out ProfileDocumentPayloadEncoding encoding)
    {
        if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe }))
        { encoding = ProfileDocumentPayloadEncoding.Utf16LittleEndian; return Utf16Little.GetString(bytes, 2, bytes.Length - 2); }
        if (bytes.AsSpan().StartsWith(new byte[] { 0xfe, 0xff }))
        { encoding = ProfileDocumentPayloadEncoding.Utf16BigEndian; return Utf16Big.GetString(bytes, 2, bytes.Length - 2); }
        encoding = ProfileDocumentPayloadEncoding.Utf8;
        var offset = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
        return Utf8.GetString(bytes, offset, bytes.Length - offset);
    }

    private static ReadOnlyMemory<byte> GetUtf8Json(byte[] source, PhysicalRead physical,
        out ProfileDocumentPayloadEncoding encoding)
    {
        if (source.AsSpan().StartsWith(new byte[] { 0xff, 0xfe }) ||
            source.AsSpan().StartsWith(new byte[] { 0xfe, 0xff }))
            return physical.OwnText(DecodeText(source, out encoding));
        encoding = ProfileDocumentPayloadEncoding.Utf8;
        var offset = source.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
        _ = Utf8.GetCharCount(source, offset, source.Length - offset); // strict, no replacement or normalization
        return source.AsMemory(offset);
    }

    private static async Task<(byte[] Bytes, ProfileDocumentSourceForm Form, JsonDocument? ParsedPayload)> DecodePayloadAsync(
        Definition definition, byte[] source, PhysicalRead physical, CancellationToken token)
    {
        var bytes = GetUtf8Json(source, physical, out _);
        ValidateJsonShape(bytes.Span);
        var parsed = physical.OwnHelper(() => JsonDocument.Parse(bytes));
        var root = parsed.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !TryMember(root, "algorithm", out _))
        {
            if (definition.Encryption?.UsesPayloadSchema == true)
                throw new InvalidDataException("The existing custom encrypted document has no supported envelope.");
            return (source, ProfileDocumentSourceForm.Plaintext, parsed);
        }
        var encryption = definition.Encryption ?? throw new InvalidDataException("The plain private document has an unsupported envelope.");
        var versionName = encryption.UsesPayloadSchema ? "schemaVersion" : "envelopeVersion";
        var expected = new HashSet<string>([versionName, "algorithm", "nonce", "ciphertext", "tag"], StringComparer.OrdinalIgnoreCase);
        if (root.EnumerateObject().Count() != 5 || root.EnumerateObject().Any(property => !expected.Remove(property.Name)) || expected.Count != 0 ||
            !Member(root, versionName).TryGetInt32(out var version) ||
            (encryption.UsesPayloadSchema ? version < definition.FirstSchema || version > definition.LastSchema : version != 1) ||
            Member(root, "algorithm").GetString() != "AES-256-GCM")
            throw new InvalidDataException("The private-document envelope is unsupported or ambiguous.");
        var nonce = physical.OwnBase64(Member(root, "nonce").GetString()!);
        var ciphertext = physical.OwnBase64(Member(root, "ciphertext").GetString()!);
        var tag = physical.OwnBase64(Member(root, "tag").GetString()!);
        if (nonce.Length != 12 || tag.Length != 16 || ciphertext.Length == 0 || ciphertext.Length > MaximumScalarBytes)
            throw new InvalidDataException("The private-document envelope has invalid authenticated sizes.");
        var key = await physical.ReadExistingKeyAsync(encryption.KeyName, token).ConfigureAwait(false);
        var plaintext = physical.OwnBuffer(ciphertext.Length);
        var aes = physical.OwnHelper(() => new AesGcm(key, 16));
        aes.Decrypt(nonce, ciphertext, tag, plaintext, Utf8.GetBytes(encryption.Context));
        JsonDocument? parsedPayload = null;
        if (encryption.UsesPayloadSchema)
        {
            parsedPayload = physical.OwnHelper(() => JsonDocument.Parse(plaintext));
            if (!TryMember(parsedPayload.RootElement, "schemaVersion", out var payloadSchema) || !payloadSchema.TryGetInt32(out var actual) || actual != version)
                throw new InvalidDataException("The authenticated document envelope and payload schemas disagree.");
        }
        return (plaintext, ProfileDocumentSourceForm.AuthenticatedEnvelope, parsedPayload);
    }

    private static byte[] ProjectAccountsWithoutCredentials(JsonElement root, PhysicalRead physical, out string[] excluded)
    {
        excluded = ["secretName", "microsoftPrincipal", "googlePrincipal", "principalSnapshot", "credentialWitness.secretName"];
        // The compact closed-field projection cannot exceed the raw payload:
        // retain a finite actual buffer before its writer can produce bytes.
        var maximum = Utf8.GetByteCount(root.GetRawText());
        var output = physical.OwnHelper(() => new ProjectionStream(physical.OwnBuffer(maximum)));
        var writer = physical.OwnHelper(() => new Utf8JsonWriter(output,
            new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Write(root, writer); writer.Flush();
        if (output.Length > MaximumScalarBytes) throw new InvalidDataException("The projected account configuration exceeds its budget.");
        return physical.OwnProduced(output.CopyWrittenBytes, checked((int)output.Length));
        static void Write(JsonElement value, Utf8JsonWriter writer)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    if (property.Name.Equals("secretName", StringComparison.OrdinalIgnoreCase) ||
                        property.Name.Equals("microsoftPrincipal", StringComparison.OrdinalIgnoreCase) ||
                        property.Name.Equals("googlePrincipal", StringComparison.OrdinalIgnoreCase) ||
                        property.Name.Equals("principalSnapshot", StringComparison.OrdinalIgnoreCase)) continue;
                    writer.WritePropertyName(property.Name); Write(property.Value, writer);
                }
                writer.WriteEndObject();
            }
            else if (value.ValueKind == JsonValueKind.Array)
            { writer.WriteStartArray(); foreach (var item in value.EnumerateArray()) Write(item, writer); writer.WriteEndArray(); }
            else writer.WriteRawValue(value.GetRawText(), skipInputValidation: false);
        }
    }

    private sealed class ProjectionStream(byte[] retainedBuffer) : Stream
    {
        private int written;
        private bool disposed;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !disposed;
        public override long Length => written;
        public override long Position { get => written; set => throw new NotSupportedException(); }
        public override void Flush() { ObjectDisposedException.ThrowIf(disposed, this); }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (buffer.Length > retainedBuffer.Length - written)
                throw new InvalidDataException("The projected account configuration exceeds its finite reservation.");
            buffer.CopyTo(retainedBuffer.AsSpan(written)); written += buffer.Length;
        }
        internal byte[] CopyWrittenBytes() => retainedBuffer.AsSpan(0, written).ToArray();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { disposed = true; base.Dispose(disposing); }
    }

    private sealed class BufferBudget
    {
        private long reserved;
        internal void Reserve(int maximum)
        {
            if (maximum < 0 || maximum > MaximumScalarBytes || reserved > MaximumWholeBytes - maximum)
                throw new InvalidDataException("The retained private-document buffer budget is full.");
            reserved += maximum;
        }
        internal void ReserveValidation(long maximum)
        {
            if (maximum < 0 || maximum > MaximumWholeBytes - reserved)
                throw new InvalidDataException("The whole private-document validation budget is full.");
            // Use the unchanged scalar ledger in bounded chunks. Credit stays
            // retained for this entire capture, including any uncertain cleanup.
            while (maximum > 0)
            {
                var chunk = (int)Math.Min(maximum, MaximumScalarBytes);
                Reserve(chunk); maximum -= chunk;
            }
        }
        internal void ReleaseUnused(int bytes) => reserved -= bytes;
    }

    private sealed class PhysicalRead(ISecretStore secretStore, BufferBudget budget,
        ProfileMutationReadLease actualRead) : IAsyncDisposable
    {
        // The exact read retains this adapter before any provider work. Its
        // issued key operations must join before dependent source/helper debt.
        private readonly ProfilePhysicalResourceLoan keyReadPhysical = new(actualRead.RecordRetirementFailure);
        private readonly List<IAsyncDisposable> helpers = new(4 * MaximumDocuments);
        private readonly object retirementGate = new();
        private int fileCount;
        private readonly List<byte[]> buffers = new(1_024);
        private Task? close;
        private Exception? first;
        // Source-helper prerequisite only. This loan grants no output, read or
        // restore authority; CloseAsync already joins it before source cleanup.
        internal void RetainProjectionPrerequisite(IAsyncDisposable actualTemporary)
            => keyReadPhysical.Retain(actualTemporary);
        internal void ReservePreservedValidation(int normalizedUtf8Bytes)
            => budget.ReserveValidation(ComposerRecoveryCodec.PreservedValidationTemporaryByteUpperBound(normalizedUtf8Bytes));
        internal byte[] OwnProduced(Func<byte[]> actualProducer, int maximum)
        {
            if (buffers.Count >= 1_024) throw new InvalidDataException("The document buffer slot budget is full.");
            budget.Reserve(maximum); // finite byte/slot credit before allocation
            var actual = actualProducer();
            buffers.Add(actual);
            if (actual.Length > maximum) throw new InvalidDataException("The document buffer exceeded its reservation.");
            budget.ReleaseUnused(maximum - actual.Length);
            return actual;
        }
        internal byte[] OwnBuffer(int length) => OwnProduced(() => new byte[length], length);
        internal byte[] OwnText(string actual) => OwnProduced(() => Utf8.GetBytes(actual), Utf8.GetByteCount(actual));
        internal byte[] OwnBase64(string actual)
        {
            if (actual.Length > MaximumScalarBytes) throw new InvalidDataException("The authenticated scalar exceeds its budget.");
            var maximum = checked(((actual.Length + 3) / 4) * 3);
            // Preserve the original admission/error order and maximum credit.
            // The actual destination is held before the framework can partially
            // decode private input and then report a malformed final quartet.
            if (buffers.Count >= 1_024) throw new InvalidDataException("The document buffer slot budget is full.");
            budget.Reserve(maximum);
            var bytes = new byte[Base64ResultLength(actual)];
            buffers.Add(bytes); // fixed admitted capacity: plain custody before decode
            if (bytes.Length > maximum) throw new InvalidDataException("The document buffer exceeded its reservation.");
            if (!Convert.TryFromBase64String(actual, bytes, out _)) ThrowBase64FormatFailure();
            budget.ReleaseUnused(maximum - bytes.Length); // only original successful production releases credit
            return bytes;
        }
        private static int Base64ResultLength(string actual)
        {
            // Same immutable-string length rules as the installed framework:
            // count whitespace/padding first; actual decoding validates them.
            var usefulLength = actual.Length;
            var padding = 0;
            foreach (var character in actual)
            {
                if (character <= ' ') usefulLength--;
                else if (character == '=') { usefulLength--; padding++; }
            }
            if (padding > 2) ThrowBase64FormatFailure();
            return (usefulLength / 4) * 3 + (padding == 1 ? 2 : padding == 2 ? 1 : 0);
        }
        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        private static void ThrowBase64FormatFailure()
        {
            // Padding-only invalid input takes the framework's same localized
            // FormatException path before it allocates or decodes any output.
            // Never run the array-return factory again on private failed input.
            _ = Convert.FromBase64String("===");
            throw new InvalidOperationException("The framework Base64 format-error contract is unavailable.");
        }
        internal string OwnSha256Hex(byte[] payload)
        {
            // Use the genuine read-observed prerequisite loan, which this
            // adapter joins before dependent source/helper/payload/key buffers.
            using var hash = ProfilePhysicalResourceScope<IncrementalHash>.Create(
                () => IncrementalHash.CreateHash(HashAlgorithmName.SHA256), keyReadPhysical);
            try
            {
                using var output = ProfilePhysicalResourceScope<CaptureHashBuffer>.Create(
                    static () => new CaptureHashBuffer(), keyReadPhysical);
                try
                {
                    output.Value.Allocate();
                    hash.Value.AppendData(payload);
                    _ = hash.Value.GetHashAndReset(output.Value.Bytes);
                    return Convert.ToHexStringLower(output.Value.Bytes);
                }
                catch (Exception body) { output.RecordBodyFailure(body); throw; }
            }
            catch (Exception body) { hash.RecordBodyFailure(body); throw; }
        }
        private sealed class CaptureHashBuffer : IDisposable
        {
            private byte[]? bytes;
            internal byte[] Bytes => bytes ?? throw new InvalidOperationException("The capture digest buffer is not established.");
            internal void Allocate()
            {
                if (bytes is not null) throw new InvalidOperationException("The capture digest buffer is already established.");
                bytes = new byte[32];
            }
            public void Dispose()
            {
                if (bytes is not { } actual) return;
                CryptographicOperations.ZeroMemory(actual);
                bytes = null; // the cached scope retains the actual array on failed zero
            }
        }
        internal T OwnHelper<T>(Func<T> actualProducer) where T : class, IDisposable
        {
            if (helpers.Count >= 4 * MaximumDocuments)
                throw new InvalidDataException("The document helper budget is full.");
            // A concrete factory slot is retained before any native, parser or
            // helper producer starts. Its actual result is assigned before use.
            var slot = new PhysicalHelperSlot<T>();
            helpers.Add(slot);
            slot.Actual = actualProducer();
            return slot.Actual;
        }
        private sealed class PhysicalHelperSlot<T> : IAsyncDisposable where T : class, IDisposable
        {
            internal T? Actual;
            public async ValueTask DisposeAsync()
            {
                if (Actual is IAsyncDisposable asynchronous) await asynchronous.DisposeAsync().ConfigureAwait(false);
                else Actual?.Dispose();
            }
        }
        internal void RequireRegularExisting(string path)
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                new FileInfo(path).LinkTarget is not null)
                throw new InvalidDataException("Only an established regular private document is supported.");
        }
        internal async Task<byte[]?> ReadExistingFileAsync(string path, bool required, bool directoryObserved, CancellationToken token)
        {
            try { RequireRegularExisting(path); }
            catch (FileNotFoundException) when (!required) { return null; }
            catch (DirectoryNotFoundException) when (!required && !directoryObserved) { return null; }
            if (fileCount >= MaximumDocuments) throw new InvalidDataException("The document descriptor budget is full.");
            fileCount++;
            var file = OwnHelper(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
            var length = file.Length;
            if (length <= 0 || length > MaximumScalarBytes) throw new InvalidDataException("The private document exceeds its scalar budget.");
            var bytes = OwnBuffer(checked((int)length));
            await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            var end = OwnBuffer(1);
            if (await file.ReadAsync(end, token).ConfigureAwait(false) != 0 || file.Length != length)
                throw new InvalidDataException("The private document changed during its complete read.");
            return bytes;
        }
        internal async Task<byte[]> ReadExistingKeyAsync(string name, CancellationToken token)
        {
            var encoded = await ProfileSecretRead.ReadAsync(secretStore, name, keyReadPhysical, token).ConfigureAwait(false);
            if (encoded is null || encoded.Length != 44)
                throw new InvalidDataException("The existing private document key is unavailable or malformed.");
            var key = OwnBase64(encoded);
            if (key.Length != 32) throw new InvalidDataException("The existing private document key is invalid.");
            return key;
        }
        public ValueTask DisposeAsync()
        {
            TaskCompletionSource admitted;
            lock (retirementGate)
            {
                if (close is not null) return new(close);
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                close = admitted.Task;
            }
            _ = CloseAsync(admitted);
            return new(admitted.Task);
        }
        private async Task CloseAsync(TaskCompletionSource completion)
        {
            try
            {
                // A failed issued provider close keeps this same read adapter
                // and every dependent source/helper/buffer strongly retained.
                try { await keyReadPhysical.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                foreach (var helper in helpers.AsEnumerable().Reverse())
                    try { await helper.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                foreach (var buffer in buffers) CryptographicOperations.ZeroMemory(buffer);
                helpers.Clear(); buffers.Clear();
                completion.TrySetResult();
            }
            catch (Exception error) { completion.TrySetException(first ?? error); }
        }
    }

    private static Definition[] FixedDefinitions() =>
    [
        new("account-removal-archive-reservations.json", false, typeof(AccountConfigurationStore), typeof(LocalArchiveRemovalReservationDocument), 1, 1, ["reservations"], new("tapal.account-removal-archive-reservations.key.v1", "Tapal.AccountRemovalArchiveReservations.v1"), false, false),
        new("mail-accounts.json", false, typeof(AccountConfigurationStore), typeof(AccountConfigurationDocument), 2, 2, ["documentRevision", "accounts", "terminalRemovalReceipts"], new("tapal.account-configuration.key.v1", "Tapal.AccountConfiguration.v1"), true, false),
        new("account-health-notifications.json", false, typeof(AccountHealthNotificationStateStore), typeof(AccountHealthNotificationStateDocument), 1, 1, ["states"], null, false, false),
        new("appearance-preferences.json", false, typeof(AppearancePreferenceService), typeof(AppearancePreferences), 1, 3, ["themeMode", "density"], null, false, false),
        new("calendar-reminder-notifications.json", false, typeof(CalendarReminderNotificationService), typeof(CalendarReminderNotificationDocument), 1, 2, ["deliveries"], new("tapal.calendar-reminder-notifications.key.v1", "tapal.calendar-reminder-notifications.v1"), false, false),
        new("cleaning-assistant-runs.json", false, typeof(CleaningAssistantRunStore), typeof(CleaningAssistantRunDocument), 1, 1, ["runs"], new("tapal.cleaning-assistant-runs.key.v1", "Tapal.CleaningAssistantRuns.v1"), false, false),
        new("cleaning-operation-batch-intents.json", false, typeof(CleaningOperationBatchStore), typeof(CleaningOperationBatchActiveIntentDocument), 1, MailCleaningCohortStorageFormat.LinkedIntentSchema, ["intents"], new("tapal.cleaning-operation-batch-intents.key.v1", "Tapal.CleaningOperationBatchIntents.v1"), false, false),
        new("cleaning-operation-batches.json", false, typeof(CleaningOperationBatchStore), typeof(CleaningOperationBatchDocument), 1, MailCleaningCohortStorageFormat.LinkedHistorySchema, ["batches"], new("tapal.cleaning-operation-batches.key.v1", "Tapal.CleaningOperationBatches.v1"), false, false),
        new("cleaning-preferences.json", false, typeof(CleaningPreferenceService), typeof(CleaningPreferenceDocument), 1, 2, ["preferences"], new("tapal.cleaning-preferences.key.v1", "Tapal.CleaningPreferences.v1"), false, false),
        new("cleaning-unsubscribe-history.json", false, typeof(CleaningUnsubscribeHistoryStore), typeof(CleaningUnsubscribeHistoryDocument), 1, 1, ["items"], new("tapal.cleaning-unsubscribe-history.key.v1", "Tapal.CleaningUnsubscribeHistory.v1"), false, false),
        new("cleanup-outcome-notifications.json", false, typeof(CleanupOutcomeNotificationStateStore), typeof(CleanupOutcomeNotificationStateDocument), 1, 1, ["isInitialized", "states"], null, false, false),
        new("composer-recovery.json", false, typeof(ComposerRecoveryService), typeof(ComposerRecoverySnapshot), 1, ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion, ["updatedAtUtc", "from", "to", "cc", "bcc", "subject", "body", "attachments"], new("tapal.composer-recovery.key.v1", "Tapal.ComposerRecovery.v1", true), false, false),
        new("composer-templates.json", false, typeof(ComposerTemplateService), typeof(ComposerTemplateDocument), 1, 1, ["templates"], new("tapal.composer-templates.key.v1", "Tapal.ComposerTemplates.v1"), false, false),
        new(JournalUnfinishedWorkContract.FileName, false, typeof(JournalUnfinishedWorkService), typeof(ConditionalPrivateJsonDocument), JournalUnfinishedWorkDocumentCodec.SchemaVersion, JournalUnfinishedWorkDocumentCodec.SchemaVersion, ["state", "recordIdentity", "revision", "payloadBase64"], new(JournalUnfinishedWorkContract.EncryptionKeyName, JournalUnfinishedWorkContract.EncryptionContext), false, false),
        new("contact-merge-resolutions.json", false, typeof(ContactMergeResolutionStore), typeof(ContactMergeResolutionDocument), 1, 3, ["resolutions"], new("tapal.contact-merge-resolutions.key.v1", "Tapal.ContactMergeResolutions.v1"), false, false),
        new("daily-brief-notifications.json", false, typeof(DailyBriefNotificationStateStore), typeof(DailyBriefNotificationStateDocument), 1, 1, ["isInitialized", "states"], null, false, false),
        new("daily-brief-preferences.json", false, typeof(DailyBriefPreferenceService), typeof(DailyBriefPreferenceDocument), 1, 1, ["senderCorrections"], new("tapal.daily-brief-preferences.key.v1", "Tapal.DailyBriefPreferences.v1"), false, false),
        new("helper-access-preferences.json", false, typeof(HelperAccessPreferenceService), typeof(HelperAccessPreferences), 1, 1, ["allowHelpers"], null, false, true),
        new("import-run-outcomes.json", false, typeof(ImportRunOutcomeStore), typeof(ImportRunOutcomeDocument), 1, 1, ["runs"], null, false, false),
        new("inbox-mode-preferences.json", false, typeof(InboxModePreferenceService), typeof(InboxModePreferenceDocument), 1, 1, ["allAccounts", "accountModes"], null, false, false),
        new("tapal-label-category-drafts.json", false, typeof(LabelCategoryDraftStore), typeof(LabelCategoryDraftDocument), 1, 1, ["drafts"], new("tapal.label-category-drafts.key.v1", "Tapal.LabelCategoryDrafts.v1"), false, false),
        new("local-identities.json", false, typeof(LocalIdentityStore), typeof(LocalIdentityProfile[]), 0, 0, [], new("tapal.local-identities.key.v1", "Tapal.LocalIdentities.v1"), true, false),
        new("local-models.json", false, typeof(LocalModelRuntimeService), typeof(LocalModelRegistryDocument), 1, 2, [], new("tapal.local-model-registry.key.v1", "tapal.local-model-registry.v1"), false, false),
        new("local-tasks.json", true, typeof(LocalTaskStore), typeof(LocalTaskDocument), 1, 6, ["tasks"], new("tapal.local-tasks.key.v1", "Tapal.LocalTasks.v1", true), false, false),
        new("mail-reminder-preferences.json", false, typeof(MailReminderPreferenceService), typeof(MailReminderPreferences), 1, 1, ["snoozeDelayDays", "followUpDelayDays", "followUpNote"], new("tapal.mail-reminder-preferences.key.v1", "tapal.mail-reminder-preferences.v1"), false, false),
        new("mail-reminders.json", false, typeof(MailReminderService), typeof(MailReminderDocument), 1, 9, ["reminders"], new("tapal.mail-reminders.key.v1", "Tapal.MailReminders.v1"), false, false),
        new("tapal-mail-rules.json", false, typeof(MailRuleService), typeof(MailRuleDocument), 1, 7, ["exportedAtUtc", "rules"], new("tapal.mail-rules.key.v1", "Tapal.MailRules.v1"), false, false),
        new("mail-viewing-preferences.json", false, typeof(MailViewingPreferenceService), typeof(MailViewingPreferences), 1, 7, ["groupConversations"], null, false, false),
        new("notification-preferences.json", false, typeof(NotificationPreferenceService), typeof(NotificationPreferences), 1, 5, ["badgeMode", "privacyMode", "focusMode", "quietHoursEnabled", "quietHoursStart", "quietHoursEnd"], null, false, false),
        new("notification-receipts.json", false, typeof(NotificationReceiptStore), typeof(NotificationReceiptDocument), 1, 1, ["receipts"], null, false, false),
        new("onboarding-state.json", false, typeof(OnboardingStateStore), typeof(PersistedOnboardingState), 1, 2, ["state", "completedStepIds", "skippedStepIds", "updatedAt"], null, false, false),
        new("priority-person-notifications.json", false, typeof(PriorityPersonNotificationStateStore), typeof(PriorityPersonNotificationStateDocument), 1, 1, ["isInitialized", "baselineCutoffUtc", "states"], null, false, false),
        new("right-rail-module-preferences.json", false, typeof(RightRailModulePreferenceService), typeof(RightRailModulePreferenceDocument), 1, 1, ["moduleOrder", "hiddenModuleIds", "startupMode"], null, false, false),
        new("tapal-saved-searches.json", false, typeof(SavedSearchStore), typeof(SavedSearchDocument), 1, SavedSearchStore.CurrentSchemaVersion, ["exportedAtUtc", "searches"], new("tapal.saved-searches.key.v1", "Tapal.SavedSearches.v1"), false, false),
        new("security-attention-notifications.json", false, typeof(SecurityAttentionNotificationStateStore), typeof(SecurityAttentionNotificationStateDocument), 1, 1, ["isInitialized", "baselineCutoffUtc", "states"], null, false, false),
        new("send-draft-attention-notifications.json", false, typeof(SendDraftAttentionNotificationStateStore), typeof(SendDraftAttentionNotificationStateDocument), 1, 1, ["states"], null, false, false),
        new("sender-preferences.json", false, typeof(SenderPreferenceService), typeof(SenderPreferenceDocument), 1, 3, ["preferences", "vacationReply"], new("tapal.sender-preferences.key.v1", "Tapal.SenderPreferences.v1"), false, false),
        new("shell-layout-preferences.json", false, typeof(ShellLayoutPreferenceService), typeof(ShellLayoutPreferences), 1, 1, ["isAccountRailVisible", "isConversationListVisible", "isContentWorkspaceVisible", "isContextRailVisible", "isStatusBarVisible", "accountRailWidth", "conversationListWidth", "contextRailWidth"], null, false, false),
        new("undo-send-window-preferences.json", false, typeof(UndoSendWindowPreferenceService), typeof(UndoSendWindowPreferences), 1, 1, ["seconds"], new("tapal.undo-send-window-preferences.key.v1", "tapal.undo-send-window-preferences.v1"), false, false),
        new(TaskUnfinishedWorkContract.FileName, false, typeof(TaskUnfinishedWorkService), typeof(ConditionalPrivateJsonDocument), TaskUnfinishedWorkDocumentCodec.SchemaVersion, TaskUnfinishedWorkDocumentCodec.SchemaVersion, ["state", "recordIdentity", "revision", "payloadBase64"], new(TaskUnfinishedWorkContract.EncryptionKeyName, TaskUnfinishedWorkContract.EncryptionContext), false, false),
        new(CalendarUnfinishedWorkContract.FileName, false, typeof(CalendarUnfinishedWorkService), typeof(ConditionalPrivateJsonDocument), CalendarUnfinishedWorkDocumentCodec.SchemaVersion, CalendarUnfinishedWorkDocumentCodec.SchemaVersion, ["state", "recordIdentity", "revision", "payloadBase64"], new(CalendarUnfinishedWorkContract.EncryptionKeyName, CalendarUnfinishedWorkContract.EncryptionContext), false, false),
        new(SettingsIdentityUnfinishedWorkContract.FileName, false, typeof(SettingsIdentityUnfinishedWorkService), typeof(ConditionalPrivateJsonDocument), SettingsIdentityUnfinishedWorkDocumentCodec.SchemaVersion, SettingsIdentityUnfinishedWorkDocumentCodec.SchemaVersion, ["state", "recordIdentity", "revision", "payloadBase64"], new(SettingsIdentityUnfinishedWorkContract.EncryptionKeyName, SettingsIdentityUnfinishedWorkContract.EncryptionContext), false, false),
        new(SettingsSenderUnfinishedWorkContract.FileName, false, typeof(SettingsSenderUnfinishedWorkService), typeof(ConditionalPrivateJsonDocument), SettingsSenderUnfinishedWorkDocumentCodec.SchemaVersion, SettingsSenderUnfinishedWorkDocumentCodec.SchemaVersion, ["state", "recordIdentity", "revision", "payloadBase64"], new(SettingsSenderUnfinishedWorkContract.EncryptionKeyName, SettingsSenderUnfinishedWorkContract.EncryptionContext), false, false),
        new(UndoSendWindowUnfinishedWorkContract.FileName, false, typeof(UndoSendWindowUnfinishedWorkService), typeof(ConditionalPrivateJsonDocument), UndoSendWindowUnfinishedWorkDocumentCodec.SchemaVersion, UndoSendWindowUnfinishedWorkDocumentCodec.SchemaVersion, ["state", "recordIdentity", "revision", "payloadBase64"], new(UndoSendWindowUnfinishedWorkContract.EncryptionKeyName, UndoSendWindowUnfinishedWorkContract.EncryptionContext), false, false),
        new(SettingsNotificationUnfinishedWorkContract.FileName, false, typeof(SettingsNotificationUnfinishedWorkService), typeof(ConditionalPrivateJsonDocument), SettingsNotificationUnfinishedWorkDocumentCodec.SchemaVersion, SettingsNotificationUnfinishedWorkDocumentCodec.SchemaVersion, ["state", "recordIdentity", "revision", "payloadBase64"], new(SettingsNotificationUnfinishedWorkContract.EncryptionKeyName, SettingsNotificationUnfinishedWorkContract.EncryptionContext), false, false),
        new(MailReminderDefaultsUnfinishedWorkContract.FileName, false, typeof(MailReminderDefaultsUnfinishedWorkService), typeof(ConditionalPrivateJsonDocument), MailReminderDefaultsUnfinishedWorkDocumentCodec.SchemaVersion, MailReminderDefaultsUnfinishedWorkDocumentCodec.SchemaVersion, ["state", "recordIdentity", "revision", "payloadBase64"], new(MailReminderDefaultsUnfinishedWorkContract.EncryptionKeyName, MailReminderDefaultsUnfinishedWorkContract.EncryptionContext), false, false),
        new(MailRulesEditorUnfinishedWorkContract.FileName, false, typeof(MailRulesEditorUnfinishedWorkService), typeof(ConditionalPrivateJsonDocument), MailRulesEditorUnfinishedWorkDocumentCodec.SchemaVersion, MailRulesEditorUnfinishedWorkDocumentCodec.SchemaVersion, ["state", "recordIdentity", "revision", "payloadBase64"], new(MailRulesEditorUnfinishedWorkContract.EncryptionKeyName, MailRulesEditorUnfinishedWorkContract.EncryptionContext), false, false),
        new(ComposerTemplateMetadataUnfinishedWorkContract.FileName, false, typeof(ComposerTemplateMetadataUnfinishedWorkService), typeof(ConditionalPrivateJsonDocument), ComposerTemplateMetadataUnfinishedWorkDocumentCodec.SchemaVersion, ComposerTemplateMetadataUnfinishedWorkDocumentCodec.SchemaVersion, ["state", "recordIdentity", "revision", "payloadBase64"], new(ComposerTemplateMetadataUnfinishedWorkContract.EncryptionKeyName, ComposerTemplateMetadataUnfinishedWorkContract.EncryptionContext), false, false),
        new(AccountSetupUnfinishedWorkContract.FileName, false, typeof(AccountSetupUnfinishedWorkService), typeof(ConditionalPrivateJsonDocument), AccountSetupUnfinishedWorkDocumentCodec.SchemaVersion, AccountSetupUnfinishedWorkDocumentCodec.SchemaVersion, ["state", "recordIdentity", "revision", "payloadBase64"], new(AccountSetupUnfinishedWorkContract.EncryptionKeyName, AccountSetupUnfinishedWorkContract.EncryptionContext), false, false),
        new(ReplyDeadlineUnfinishedWorkContract.FileName, false, typeof(ReplyDeadlineUnfinishedWorkService), typeof(ConditionalPrivateJsonDocument), ReplyDeadlineUnfinishedWorkDocumentCodec.SchemaVersion, ReplyDeadlineUnfinishedWorkDocumentCodec.SchemaVersion, ["state", "recordIdentity", "revision", "payloadBase64"], new(ReplyDeadlineUnfinishedWorkContract.EncryptionKeyName, ReplyDeadlineUnfinishedWorkContract.EncryptionContext), false, false),
        new(ComposerPreservedInputContract.FileName, false, typeof(ComposerRecoveryService), typeof(ConditionalPrivateJsonDocument),
            ComposerPreservedInputContract.ArchiveDocumentSchemaVersion, ComposerPreservedInputContract.ArchiveDocumentSchemaVersion,
            ["state", "recordIdentity", "revision", "payloadBase64"],
            new(ComposerPreservedInputContract.EncryptionKeyName, ComposerPreservedInputContract.EncryptionContext), false, false),
    ];
}
