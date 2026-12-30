using System.Runtime.ExceptionServices;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Core.Persistence;
using Tapal.Data.Store;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Tapal.Data.Store.Documents;
using Tapal.Platform;
using Tapal.Core.Contracts;

namespace Tapal.App.Services;

public sealed class EncryptedPrivateJsonFileStore
{
    private const int CurrentEnvelopeVersion = EncryptedPrivateJsonStorage.CurrentEnvelopeVersion;
    private const string EncryptionAlgorithm = EncryptedPrivateJsonStorage.EncryptionAlgorithm;

    internal EncryptedPrivateJsonStorage Storage { get; }
    private readonly PathMutationAdmission admission;
    private readonly string path;
    private readonly object? actualProfileOwner;

    public EncryptedPrivateJsonFileStore(
        IPlatformServices platformServices,
        string path,
        string keyName,
        string encryptionContext,
        object? actualProfileOwner = null)
    {
        this.path = path; this.actualProfileOwner = actualProfileOwner;
        admission = new PathMutationAdmission(path, actualProfileOwner);
        Storage = new EncryptedPrivateJsonStorage(
            platformServices,
            path,
            keyName,
            encryptionContext,
            admission,
            static options => AppJsonSerializer.TypeInfo<EncryptedPrivateJsonDocument>(options));
    }

    // Photo-only configuration, memory only. It does not construct a migrating
    // store, encode an AAD destination, open a path or create/read a key.
    internal static PhotoAuthenticatedContext ReservePhotoAuthenticatedContext(
        IPlatformServices actualPlatform, string actualImageRelativeName)
    {
        ArgumentNullException.ThrowIfNull(actualPlatform);
        ArgumentException.ThrowIfNullOrEmpty(actualImageRelativeName);
        return new(actualPlatform.SecretStore, "tapal.contact-photo-cache-metadata.key.v1",
            "tapal.contact-photo-cache-metadata.v1:" + actualImageRelativeName.Replace('\\', '/'));
    }

    internal sealed class PhotoAuthenticatedContext(ISecretStore actualStore, string actualKeyName, string actualContext)
    {
        internal ISecretStore Store { get; } = actualStore;
        internal string KeyName { get; } = actualKeyName;
        internal string Context { get; } = actualContext;
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);
        private static readonly string[] MetadataNames = ["AccountId", "ProviderProfileId", "ContactId", "ExternalUid",
            "ContentType", "ByteLength", "CachedAtUtc", "ExpiresAtUtc", "ContentSha256", "AccountIncarnationId",
            "WriterGeneration", "ProviderPrincipalWitness", "SourcePhotoUri"];
        private static readonly string[] EnvelopeNames = ["EnvelopeVersion", "Algorithm", "Nonce", "Ciphertext", "Tag"];
        private static readonly string[] WitnessNames = ["ProviderId", "AccountId", "AccountIncarnationId", "Issuer", "Subject", "ResourceId"];

        internal EncryptedPrivateJsonDocument ReadEnvelope(ReadOnlySpan<byte> actualOwnedWire)
        {
            ValidateClosed(actualOwnedWire, EnvelopeNames, null, false);
            var envelope = JsonSerializer.Deserialize(actualOwnedWire,
                AppJsonSerializer.TypeInfo<EncryptedPrivateJsonDocument>(ContactProviderPhotoService.PhotoCaptureJsonOptions));
            if (envelope is null || envelope.EnvelopeVersion != CurrentEnvelopeVersion || envelope.Algorithm != EncryptionAlgorithm ||
                envelope.Nonce is null || envelope.Ciphertext is null || envelope.Tag is null)
                throw new InvalidDataException("The photo sidecar is not a supported authenticated envelope. It was left unchanged.");
            return envelope;
        }
        internal ContactProviderPhotoCacheMetadata ReadMetadata(ReadOnlySpan<byte> actualOwnedPlaintext, byte[] actualHeldPresence)
        {
            if (actualHeldPresence.Length != MetadataNames.Length) throw Closed();
            ValidateClosed(actualOwnedPlaintext, MetadataNames, actualHeldPresence, true);
            var metadata = JsonSerializer.Deserialize(actualOwnedPlaintext,
                AppJsonSerializer.TypeInfo<ContactProviderPhotoCacheMetadata>(ContactProviderPhotoService.PhotoCaptureJsonOptions));
            if (metadata is null || !ContactProviderPhotoService.IsValidPhotoCaptureMetadata(metadata)) throw Closed();
            return metadata;
        }
        private static void ValidateClosed(ReadOnlySpan<byte> wire, string[] names, byte[]? presence, bool metadata)
        {
            _ = StrictUtf8.GetCharCount(wire); // Reject noncanonical/lossy UTF8 before GetString.
            var reader = new Utf8JsonReader(wire, new JsonReaderOptions { MaxDepth = 3 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw Closed();
            var mask = 0; var ended = false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) { ended = true; break; }
                if (reader.TokenType != JsonTokenType.PropertyName) throw Closed();
                CheckString(reader.ValueSpan); var name = reader.GetString(); var index = Index(names, name);
                if (index < 0 || (mask & (1 << index)) != 0) throw Closed(); mask |= 1 << index;
                if (!reader.Read()) throw Closed();
                var state = Tapal.Core.Contracts.ProfileTransferPhotoPresence.Present;
                if (reader.TokenType == JsonTokenType.Null) state = Tapal.Core.Contracts.ProfileTransferPhotoPresence.Null;
                else if (metadata && index == 11 && reader.TokenType == JsonTokenType.StartObject)
                    state = ValidateWitness(ref reader) ? Tapal.Core.Contracts.ProfileTransferPhotoPresence.Present : Tapal.Core.Contracts.ProfileTransferPhotoPresence.Empty;
                else if (reader.TokenType == JsonTokenType.String)
                { CheckString(reader.ValueSpan); if (reader.GetString()!.Length == 0) state = Tapal.Core.Contracts.ProfileTransferPhotoPresence.Empty; }
                else if (reader.TokenType != JsonTokenType.Number || (metadata ? index != 5 : index != 0)) throw Closed();
                if (presence is not null) presence[index] = (byte)state;
            }
            if (!ended || reader.Read()) throw Closed();
            // Envelope fields are required. Metadata follows the ordinary model's
            // default/property validation while preserving exact raw presence.
            if (!metadata && mask != (1 << names.Length) - 1) throw Closed();
        }
        private static bool ValidateWitness(ref Utf8JsonReader reader)
        {
            var mask = 0;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) return mask != 0;
                if (reader.TokenType != JsonTokenType.PropertyName) throw Closed();
                CheckString(reader.ValueSpan); var index = Index(WitnessNames, reader.GetString());
                if (index < 0 || (mask & (1 << index)) != 0 || !reader.Read()) throw Closed(); mask |= 1 << index;
                if (reader.TokenType == JsonTokenType.String) CheckString(reader.ValueSpan);
                else if (reader.TokenType != JsonTokenType.Null) throw Closed();
            }
            throw Closed();
        }
        private static int Index(string[] names, string? name)
        { for (var i = 0; i < names.Length; i++) if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase)) return i; return -1; }
        private static void CheckString(ReadOnlySpan<byte> raw)
        {
            for (var i = 0; i < raw.Length; i++)
            {
                if (raw[i] != (byte)'\\') continue;
                if (++i >= raw.Length) throw Closed();
                if (raw[i] != (byte)'u') continue; var code = Hex(raw, i + 1); i += 4;
                if (code is >= 0xdc00 and <= 0xdfff) throw Closed();
                if (code is >= 0xd800 and <= 0xdbff)
                {
                    if (i + 6 >= raw.Length || raw[i + 1] != (byte)'\\' || raw[i + 2] != (byte)'u') throw Closed();
                    var low = Hex(raw, i + 3); if (low is < 0xdc00 or > 0xdfff) throw Closed(); i += 6;
                }
            }
        }
        private static int Hex(ReadOnlySpan<byte> raw, int offset)
        {
            if (offset < 0 || raw.Length - offset < 4) throw Closed(); var value = 0;
            for (var i = 0; i < 4; i++)
            {
                var c = raw[offset + i]; var digit = c is >= (byte)'0' and <= (byte)'9' ? c - '0' :
                    c is >= (byte)'a' and <= (byte)'f' ? c - 'a' + 10 : c is >= (byte)'A' and <= (byte)'F' ? c - 'A' + 10 : -1;
                if (digit < 0) throw Closed(); value = (value << 4) | digit;
            }
            return value;
        }
        private static InvalidDataException Closed() => new("The authenticated photo metadata has an unknown, duplicate, malformed or incomplete field.");
    }

    public Task<T?> LoadAsync<T>(
        JsonTypeInfo<T> jsonTypeInfo,
        Func<T, bool> validator,
        CancellationToken cancellationToken)
        where T : class => Storage.LoadAsync(jsonTypeInfo, validator, cancellationToken);

    internal Task<T?> LoadAsync<T>(
        JsonTypeInfo<T> jsonTypeInfo,
        Func<T, bool> validator,
        Func<T, CancellationToken, Task>? legacyMigration,
        CancellationToken cancellationToken)
        where T : class => Storage.LoadAsync(jsonTypeInfo, validator, legacyMigration, cancellationToken);

    internal Task<T?> LoadAsync<T>(
        JsonTypeInfo<T> jsonTypeInfo,
        Func<T, bool> validator,
        Func<T, CancellationToken, Task>? legacyMigration,
        CancellationToken cancellationToken,
        int? maximumFileBytes,
        Action<ReadOnlyMemory<byte>>? rawJsonValidator = null,
        Func<ReadOnlyMemory<byte>, JsonTypeInfo<T>>? fixedTypeInfoSelector = null)
        where T : class => Storage.LoadAsync(
            jsonTypeInfo, validator, legacyMigration, cancellationToken, maximumFileBytes, rawJsonValidator, fixedTypeInfoSelector);

    internal Task<T?> LoadAuthenticatedAsync<T>(
        JsonTypeInfo<T> jsonTypeInfo,
        Func<T, bool> validator,
        CancellationToken cancellationToken,
        int maximumFileBytes,
        Action<ReadOnlyMemory<byte>> validateEnvelopeJson,
        Action<ReadOnlyMemory<byte>> validatePayloadJson,
        bool classifyUnavailableKeyRead = false)
        where T : class => Storage.LoadAuthenticatedAsync(
            jsonTypeInfo, validator, cancellationToken, maximumFileBytes,
            validateEnvelopeJson, validatePayloadJson, classifyUnavailableKeyRead);

    public Task SaveAsync<T>(
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken)
        where T : class => Storage.SaveAsync(value, jsonTypeInfo, cancellationToken);

    internal Task SaveAsync<T>(
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken,
        int? maximumFileBytes)
        where T : class => Storage.SaveAsync(value, jsonTypeInfo, cancellationToken, maximumFileBytes);

    // Pure capacity data; does not read/create a key or acquire path admission.
    internal Task<EncryptedPrivateJsonStorage.CapacityObservation> ObserveCapacityAsync<T>(
        T value, JsonTypeInfo<T> jsonTypeInfo, int maximumFileBytes, CancellationToken token) =>
        Storage.ObserveCapacityAsync(value, jsonTypeInfo, maximumFileBytes, token);

    public Task ClearAsync(CancellationToken cancellationToken) => Storage.ClearAsync(cancellationToken);

    internal Task<byte[]> EncryptToUtf8JsonAsync<T>(
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken, ProfileDocumentBufferScope? returnedBufferOwner = null)
        => Storage.EncryptToUtf8JsonAsync(value, jsonTypeInfo, cancellationToken, returnedBufferOwner);

    internal async Task<TResult> RunConditionalDocumentAsync<TResult>(
        Func<EncryptedPrivateJsonStorage.ConditionalSession, CancellationToken, Task<TResult>> originalBody,
        CancellationToken admissionCancellation, ProfileDocumentMutationOwnership.MutationSettlement settlement)
    {
        TResult result = default!;
        await admission.RunObservedAsync(async () =>
        {
            result = await Storage.RunConditionalDocumentCoreAsync(originalBody, admissionCancellation).ConfigureAwait(false);
        }, admissionCancellation, settlement).ConfigureAwait(false);
        return result;
    }

    private sealed class PathMutationAdmission(string path, object? actualProfileOwner)
        : IPrivateDocumentMutationAdmission
    {
        public Task<T> RunAsync<T>(Func<Task<T>> actualProducer, CancellationToken cancellationToken) =>
            ProfileDocumentMutationOwnership.RunPathAsync(path, actualProfileOwner, actualProducer, cancellationToken);

        public Task RunAsync(Func<Task> actualProducer, CancellationToken cancellationToken) =>
            ProfileDocumentMutationOwnership.RunPathAsync(path, actualProfileOwner, actualProducer, cancellationToken);

        internal Task RunObservedAsync(Func<Task> actualProducer, CancellationToken cancellationToken,
            ProfileDocumentMutationOwnership.MutationSettlement settlement) =>
            ProfileDocumentMutationOwnership.RunPathObservedAsync(path, actualProfileOwner ??
                throw new InvalidOperationException("The conditional document has no configured caller."),
                actualProducer, cancellationToken, settlement);
    }
    // The original app encrypted physical adapter is shared by product codecs.
    // Framework continues to own operation ancestry and history transitions.
    internal ConditionalDocument<TPayload> CreateConditionalDocument<TPayload>(object actualOwner,
        ConditionalPrivateJsonDocumentCodec<TPayload> codec, int maximumEncryptedBytes) where TPayload : class
    {
        ArgumentNullException.ThrowIfNull(actualOwner); ArgumentNullException.ThrowIfNull(codec);
        if (!ReferenceEquals(actualOwner, actualProfileOwner) || maximumEncryptedBytes <= 0)
            throw new InvalidOperationException("The conditional document must retain its original configured file owner.");
        return new(this, path, actualOwner, codec, maximumEncryptedBytes);
    }

    internal sealed class ConditionalDocument<TPayload>(EncryptedPrivateJsonFileStore file, string path,
        object actualOwner, ConditionalPrivateJsonDocumentCodec<TPayload> codec, int maximumEncryptedBytes)
        where TPayload : class
    {
        private readonly EncryptedPrivateJsonFileStore file = file;
        private readonly string path = path;
        private readonly object actualOwner = actualOwner;
        private readonly ConditionalPrivateJsonDocumentCodec<TPayload> codec = codec;
        private readonly int maximumEncryptedBytes = maximumEncryptedBytes;
        private readonly object bindingGate = new();
        private readonly IConditionalDocumentStore<TPayload> unavailable = new OwnedConditionalDocumentStore<TPayload>();
        private Binding? binding;
        private IConditionalDocumentStore<TPayload>? configured;
        internal IConditionalDocumentStore<TPayload> Store
        { get { lock (bindingGate) return configured ?? unavailable; } }
        internal bool IsConfiguredForCurrentProfile
        { get { lock (bindingGate) return binding is { } actual && actual.IsCurrent(); } }
        internal void Configure(ProfileMutationDomain actualDomain, IProfileMutationParticipant actualParticipant)
        {
            ProfileDocumentMutationOwnership.RequireExactBinding(actualDomain, actualOwner, actualParticipant);
            lock (bindingGate)
            {
                if (binding is { } prior)
                {
                    if (!ReferenceEquals(prior.Domain, actualDomain) || !ReferenceEquals(prior.Participant, actualParticipant))
                        throw new InvalidOperationException("Recovery already belongs to another original profile.");
                    return;
                }
                var actual = new Binding(this, actualDomain, actualParticipant);
                var store = new OwnedConditionalDocumentStore<TPayload>(actual);
                binding = actual; configured = store;
            }
        }
        private sealed class Binding(ConditionalDocument<TPayload> service,
            ProfileMutationDomain domain, IProfileMutationParticipant participant)
            : IOriginalConditionalDocumentBinding<TPayload>
        {
            internal ConditionalDocument<TPayload> Service => service;
            internal ProfileMutationDomain Domain => domain;
            internal IProfileMutationParticipant Participant => participant;
            public object OriginalGeneration => participant; // genuine original issuer, not a new token
            internal bool IsCurrent()
            {
                try
                {
                    ProfileDocumentMutationOwnership.RequireExactBinding(domain, service.actualOwner, participant);
                    return true;
                }
                catch (InvalidOperationException) { return false; }
            }
            public DocumentRefusal? RefuseBeforeProducer(object generation,
                IObservedDocumentState<TPayload>? expected)
            {
                if (!ReferenceEquals(generation, participant)) return DocumentRefusal.BindingUnavailable;
                if (!IsCurrent()) return DocumentRefusal.OwnerClosed;
                if (expected is not null && (expected is not Observation issued ||
                    !ReferenceEquals(issued.Binding, this))) return DocumentRefusal.BindingUnavailable;
                return null;
            }
            public TPayload CaptureImmutablePayload(TPayload borrowed) =>
                service.codec.CaptureImmutablePayload(borrowed);
            public IOriginalDocumentProducer<DocumentReadOutcome<TPayload>> ReserveOriginalRead(object generation)
            {
                if (!ReferenceEquals(generation, participant)) throw new InvalidOperationException("The original recovery generation changed.");
                return new Producer<DocumentReadOutcome<TPayload>>(this, async (session, recorder, token) =>
                {
                    recorder.Enter(DocumentPhase.Read, service.file.Storage);
                    var current = await Read(session, token).ConfigureAwait(false);
                    recorder.Returned(DocumentPhase.Read, service.file.Storage);
                    var outcome = new DocumentReadOutcome<TPayload>(DocumentReadDisposition.Observed, current, null);
                    recorder.RetainKnownOutcome(outcome);
                    return outcome;
                });
            }
            public IOriginalDocumentProducer<DocumentChangeOutcome<TPayload>> ReserveOriginalChange(
                object generation, DocumentChangeRequest<TPayload> request)
            {
                if (!ReferenceEquals(generation, participant) || request.Expected is not Observation expected ||
                    !ReferenceEquals(expected.Binding, this)) throw new InvalidOperationException("The original recovery observation is unavailable.");
                return new Producer<DocumentChangeOutcome<TPayload>>(this, async (session, recorder, token) =>
                {
                    recorder.Enter(DocumentPhase.Read, service.file.Storage);
                    var current = await Read(session, token).ConfigureAwait(false);
                    recorder.Returned(DocumentPhase.Read, service.file.Storage);
                    recorder.Enter(DocumentPhase.Compare, this);
                    var exact = expected.EncryptedWire is null ? current.EncryptedWire is null :
                        current.EncryptedWire is not null && expected.EncryptedWire.AsSpan().SequenceEqual(current.EncryptedWire);
                    var transition = ConditionalDocumentTransitions.Evaluate(request, current.Record, exact);
                    recorder.Returned(DocumentPhase.Compare, this);
                    if (transition.Disposition != DocumentTransitionDisposition.PublicationCandidate)
                    {
                        var disposition = transition.Disposition switch
                        {
                            DocumentTransitionDisposition.Changed => DocumentChangeDisposition.Changed,
                            DocumentTransitionDisposition.AlreadyRetired => DocumentChangeDisposition.AlreadyRetiredVerified,
                            _ => DocumentChangeDisposition.Refused
                        };
                        var held = new DocumentChangeOutcome<TPayload>(disposition,
                            exact ? expected : null, transition.Disposition == DocumentTransitionDisposition.AlreadyRetired ? current : null,
                            transition.Refusal);
                        recorder.RetainKnownOutcome(held); return held;
                    }
                    var candidate = transition.PublicationCandidate!;
                    var document = service.codec.FromRecord(candidate);
                    recorder.Enter(DocumentPhase.Publication, service.file.Storage);
                    var publishedWire = await session.PublishWithExistingKeyAsync(document,
                        service.codec.Metadata,
                        service.maximumEncryptedBytes,
                        () => recorder.Returned(DocumentPhase.Publication, service.file.Storage, knownEffect: true), token).ConfigureAwait(false);
                    recorder.Enter(DocumentPhase.Readback, service.file.Storage);
                    var verified = await Read(session, token).ConfigureAwait(false);
                    if (verified.EncryptedWire is null || !publishedWire.AsSpan().SequenceEqual(verified.EncryptedWire))
                        throw new InvalidDataException("Recovery publication could not be verified. Retain the original operation and input.");
                    recorder.Returned(DocumentPhase.Readback, service.file.Storage);
                    var outcome = new DocumentChangeOutcome<TPayload>(
                        request.Kind == DocumentChangeKind.Replace ? DocumentChangeDisposition.ReplacedVerified : DocumentChangeDisposition.RetiredVerified,
                        expected, verified, null);
                    recorder.RetainKnownOutcome(outcome); return outcome;
                });
            }
            private async Task<Observation> Read(EncryptedPrivateJsonStorage.ConditionalSession session, CancellationToken token)
            {
                var reuse = service.codec.ReuseCanonicalRead;
                (ConditionalPrivateJsonDocument Document, DocumentRecord<TPayload> Record)? canonical = null;
                Func<ConditionalPrivateJsonDocument, bool> validateBoundDocument = service.codec.IsValid;
                Action<ReadOnlyMemory<byte>> validatePayload = service.codec.ValidatePayload;
                Func<ReadOnlyMemory<byte>, ConditionalPrivateJsonDocument?>? readCanonicalPayload = null;
                if (reuse)
                {
                    // The SAME authenticated plaintext supplies one strict,
                    // whole-wire canonical DTO and its immutable typed record.
                    // Original decryption still applies its bound validator;
                    // no second DTO/Base64 string or unconditional true is needed.
                    validateBoundDocument = value => canonical is { } exact && value == exact.Document;
                    readCanonicalPayload = plaintext =>
                    {
                        var exact = service.codec.ReadValidatedDocument(plaintext);
                        canonical = exact;
                        return exact.Document;
                    };
                }
                try
                {
                    var read = await session.ReadAuthenticatedAsync(service.codec.Metadata,
                        validateBoundDocument,
                        service.codec.ValidateEnvelope,
                        validatePayload,
                        service.maximumEncryptedBytes, token, readCanonicalPayload).ConfigureAwait(false);
                    DocumentRecord<TPayload> record;
                    if (read.Value is null)
                    {
                        if (canonical is not null)
                            throw new InvalidDataException("The original conditional absence has a decoded payload.");
                        record = new(VersionedDocumentState.Absent, null, null, null);
                    }
                    else if (reuse)
                    {
                        if (canonical is not { } exact || read.Value != exact.Document)
                            throw new InvalidDataException("The original conditional read did not match its canonical payload.");
                        record = exact.Record;
                    }
                    else record = service.codec.ToRecord(read.Value);
                    // Same original issuer and private exact encrypted bytes;
                    // no observation exists before the full read has returned.
                    return new(this, record, read.PrivateEncryptedWire);
                }
                finally
                {
                    // The result keeps only its typed immutable record. Do not
                    // let a retained delegate keep the large outer Base64 DTO.
                    canonical = null;
                }
            }

            // A complete original frame exists before its queue/lease factories.
            // The single body includes original queue ordering and resource closure;
            // Core's subsequent CloseOnce merely joins its genuine cached settlement.
            private sealed class Producer<TResult>(Binding original,
                Func<EncryptedPrivateJsonStorage.ConditionalSession, IDocumentOperationRecorder<TResult>, CancellationToken, Task<TResult>> actualBody)
                : IOriginalDocumentProducer<TResult> where TResult : class
            {
                private readonly object startCloseGate = new();
                private readonly ProfileDocumentMutationOwnership.MutationSettlement settlement = new();
                private IDocumentOperationRecorder<TResult>? operationRecorder;
                private Task<TResult>? body;
                private ProfileOwnedDatabaseLease? lease;
                private Exception? bodyFailure, closeFailure;
                private Task<DocumentCloseDisposition>? close;
                public Task<TResult> StartAsync(IDocumentOperationRecorder<TResult> recorder, CancellationToken admissionCancellation)
                {
                    lock (startCloseGate) return StartOriginalOnce(recorder, admissionCancellation);
                }
                private Task<TResult> StartOriginalOnce(IDocumentOperationRecorder<TResult> recorder, CancellationToken admissionCancellation)
                {
                    if (body is not null) return body;
                    operationRecorder = recorder;
                    recorder.RetainOriginalReceiver(this);
                    recorder.RetainOriginalReceiver(settlement);
                    body = original.Service.file.RunConditionalDocumentAsync(async (session, token) =>
                    {
                        try
                        {
                            if (!original.IsCurrent()) throw new InvalidOperationException("The original recovery profile is closed.");
                            // Same configured participant and original physical loan;
                            // the actual lease spans authenticated read, comparison,
                            // atomic publication and exact authenticated readback.
                            var acquisition = ProfileDocumentMutationOwnership.AcquireDocumentLifecycleAsync(
                                original.Service.path, original.Service.actualOwner, token, requireExistingParent: true);
                            recorder.RetainOriginalReceiver(acquisition);
                            lease = await acquisition.ConfigureAwait(false);
                            recorder.RetainOriginalReceiver(lease);
                            return await lease.RunRetainedAsync(() => actualBody(session, recorder, CancellationToken.None), CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception error)
                        {
                            bodyFailure = error; lease?.RecordBodyFailure(error);
                            recorder.RecordFailure(DocumentFailureKind.Producer, null, this, error);
                            throw;
                        }
                        finally
                        {
                            if (lease is not null)
                            {
                                try { await lease.DisposeAsync().ConfigureAwait(false); }
                                catch (Exception error)
                                {
                                    closeFailure = error;
                                    recorder.RecordFailure(DocumentFailureKind.Cleanup, DocumentPhase.LifecycleRetirement, lease, error);
                                    if (bodyFailure is null) ExceptionDispatchInfo.Capture(error).Throw();
                                }
                            }
                        }
                    }, admissionCancellation, settlement);
                    recorder.RetainOriginalReceiver(body); return body;
                }
                public Task<DocumentCloseDisposition> CloseOnceAsync()
                {
                    lock (startCloseGate) return close ??= JoinOriginalAsync();
                }
                private async Task<DocumentCloseDisposition> JoinOriginalAsync()
                {
                    if (body is null) return DocumentCloseDisposition.Unknown;
                    try { await body.ConfigureAwait(false); }
                    catch (Exception) { /* Core already retained the original body's first A. */ }
                    var actualWriter = settlement.ActualWriter;
                    if (actualWriter is not null)
                    {
                        operationRecorder!.RetainOriginalReceiver(actualWriter);
                        if (settlement.DrainFailure is { } drain)
                            operationRecorder.RecordFailure(DocumentFailureKind.Cleanup, DocumentPhase.LifecycleRetirement, actualWriter, drain);
                        if (settlement.DisposeFailure is { } dispose)
                            operationRecorder.RecordFailure(DocumentFailureKind.Cleanup, DocumentPhase.LifecycleRetirement, actualWriter, dispose);
                    }
                    if (closeFailure is not null) ExceptionDispatchInfo.Capture(closeFailure).Throw();
                    // Actual separate original returns, not equality with caught A.
                    // These managed facts grant no kernel-close/durability authority.
                    return settlement.ManagedRetirementReturned
                        ? DocumentCloseDisposition.OriginalManagedSequenceReturned : DocumentCloseDisposition.Unknown;
                }
            }
        }
        private sealed class Observation(Binding binding, DocumentRecord<TPayload> record, byte[]? encryptedWire)
            : IObservedDocumentState<TPayload>
        {
            internal Binding Binding => binding;
            internal byte[]? EncryptedWire => encryptedWire; // private issuer evidence; never exposed by the interface
            public object OriginalIssuer => binding;
            public object OriginalGeneration => binding.OriginalGeneration;
            public DocumentRecord<TPayload> Record => record;
        }
    }

}
