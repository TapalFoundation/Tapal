using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed partial class ContactProviderPhotoService
{
    internal enum PhotoCapturedValueOutcome { Missing, Matching, Conflicting, Unsupported }
    internal readonly record struct PhotoCapturedDocumentParent(int DocumentOrdinal, long ArrayOrdinal);
    internal readonly record struct PhotoCapturedPrincipalInspection(
        long GooglePrincipals, long MicrosoftPrincipals, long StructurallyValidMicrosoftPrincipals,
        long MicrosoftPairwiseAbsent, long MicrosoftPairwiseNull, long MicrosoftPairwiseEmpty,
        long MicrosoftPairwisePresent, long MicrosoftWithValidPairwiseSubject);
    // Inert observations only. A matching value is not source, Prepared,
    // output, provider verification or completed original-URI relation authority.
    internal readonly record struct PhotoCurrentSidecarContextComparison(
        PhotoCapturedValueOutcome SqlAccount, PhotoCapturedValueOutcome DocumentAccount,
        PhotoCapturedValueOutcome Contact, PhotoCapturedValueOutcome ProviderWitness,
        long CapturedSqlAccounts, long CapturedDocumentAccounts, long CapturedContacts,
        long CapturedRemovalPointers, long MatchingRemovalPointers,
        long CapturedRemovalPreimages, long CapturedRemovalIntents, long CapturedSealedRemovalIntents,
        long CapturedTerminalReceipts, long MatchingTerminalReceipts,
        PhotoCapturedDocumentParent? CurrentDocumentParent,
        ProfileTransferPhotoPresence OriginalSourceUriPresence,
        bool MetadataHasIncarnation, bool MetadataHasWriterGeneration,
        bool DocumentPrincipalComparisonComplete, bool FullAccountReadinessComplete,
        bool OriginalSourceUriRelationComplete,
        PhotoCapturedValueOutcome DocumentPrincipal, PhotoCapturedValueOutcome TerminalPrincipal,
        long MatchingTerminalPrincipalReceipts, PhotoCapturedPrincipalInspection PrincipalInspection);

    internal Task<PhotoCurrentSidecarContextComparison> CompareProfilePhotoCurrentContextAsync(
        ProfileMutationReadLease actualRead, ProfileExportOutputRegistry actualRegistry,
        PhotoContextSpool actualSpool, IPhotoAuthenticatedSidecarBorrow actualSidecar,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualRead); ArgumentNullException.ThrowIfNull(actualRegistry);
        ArgumentNullException.ThrowIfNull(actualSpool); ArgumentNullException.ThrowIfNull(actualSidecar);
        PhotoSource actualSource;
        lock (profilePhotoGate) actualSource = profilePhotoSource ?? throw PhotoHeld();
        actualRead.RequireCurrentOwnership(actualSource.ActualParticipant, actualSource.ActualOwner);
        actualRegistry.RequirePhotoContextSpool(actualSpool);
        DeferredSidecarMaterial.RequireIssuedBorrow(actualSidecar, actualRead,
            actualSource.ActualOwner, actualRegistry, actualSpool);
        return CompareLiveCurrentContextAsync(actualRead, actualSource.ActualOwner, actualRegistry,
            actualSpool, actualSidecar, token);
    }
    private static async Task<PhotoCurrentSidecarContextComparison> CompareLiveCurrentContextAsync(
        ProfileMutationReadLease read, object photoOwner, ProfileExportOutputRegistry registry,
        PhotoContextSpool spool, IPhotoAuthenticatedSidecarBorrow sidecar, CancellationToken token)
    {
        PhotoCurrentSidecarContextComparison? result = null;
        await spool.RunMaterialContextReadAsync(photoOwner, async (actualContext, cancellation) =>
        {
            sidecar.RequireActualSource(read, photoOwner, registry, spool);
            var metadata = sidecar.ActualMetadata;
            var accountBytes = LiveSidecarComparison.Utf8.GetByteCount(metadata.AccountId);
            var contactBytes = LiveSidecarComparison.Utf8.GetByteCount(metadata.ContactId);
            var nativeBytes = sidecar.ImageNativeComponentByteLength;
            // Additional finite owned allowance for the one scalar parent
            // accumulator and three awaited principal-command delegates/tasks.
            var ownedBytes = checked(20480L + accountBytes + contactBytes + nativeBytes);
            actualContext.ReserveOwnedComparisonDestinations(ownedBytes, 275);
            sidecar.ReserveComparisonWorkingDestinations(ownedBytes, 275);
            // All comparator actors, copied keys and native destinations are
            // admitted separately from still-live source and borrowed-frame pools.
            var actual = new LiveSidecarComparison(read, photoOwner, registry, spool, sidecar,
                actualContext, metadata, accountBytes, contactBytes, nativeBytes);
            sidecar.RetainActualComparison(actual);
            Exception? first = null;
            try
            {
                await actual.RunAsync(cancellation).ConfigureAwait(false);
                result = actual.CopyResult();
            }
            catch (Exception error) { first = error; }
            try { await actual.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }, token).ConfigureAwait(false);
        return result ?? throw PhotoHeld();
    }

    private sealed partial class LiveSidecarComparison : IAsyncDisposable
    {
        internal static readonly UTF8Encoding Utf8 = new(false, true);
        private readonly object gate = new();
        private readonly ProfileMutationReadLease read;
        private readonly object photoOwner;
        private readonly ProfileExportOutputRegistry registry;
        private readonly PhotoContextSpool spool;
        private IPhotoAuthenticatedSidecarBorrow? sidecar;
        private readonly IAsyncDisposable retirementReceiver;
        private PhotoContextSpool.ContextRead? context;
        private ContactProviderPhotoCacheMetadata? metadata;
        private readonly int accountLength, contactLength, nativeLength;
        private byte[]? account, contact, native;
        private Task? producer, command;
        private Exception? retirement;
        private bool closing;
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task closeRunner;
        private long sqlAccounts, documentAccounts, contacts, pointers, matchingPointers;
        private long preimages, intents, sealedIntents, terminals, matchingTerminals;
        private bool sqlConflict, documentConflict, contactConflict, witnessConflict;
        private PhotoCapturedDocumentParent? documentParent;
        private PhotoContextSpool.ContextRead.DocumentParentObservation? actualParent;
        private ParentComparison parent;
        private PhotoCapturedValueOutcome documentPrincipal = PhotoCapturedValueOutcome.Missing;
        private PhotoCapturedValueOutcome terminalPrincipal = PhotoCapturedValueOutcome.Missing;
        private long matchingTerminalPrincipals, googlePrincipals, microsoftPrincipals, validMicrosoftPrincipals;
        private long pairwiseAbsent, pairwiseNull, pairwiseEmpty, pairwisePresent, validPairwiseSubjects;
        private struct ParentComparison
        {
            internal bool Terminal, BaseMatches, IdentityMatches, GoogleObserved, MicrosoftObserved, GoogleSourceContract, MicrosoftSourceContract;
            internal bool GoogleMatches, MicrosoftStructureValid, MicrosoftHasValidPairwiseSubject;
            internal long GooglePresence, MicrosoftPresence, SnapshotPresence;
            internal byte PairwisePresence;
        }
        internal LiveSidecarComparison(ProfileMutationReadLease read, object photoOwner,
            ProfileExportOutputRegistry registry, PhotoContextSpool spool,
            IPhotoAuthenticatedSidecarBorrow sidecar, PhotoContextSpool.ContextRead context,
            ContactProviderPhotoCacheMetadata metadata, int accountLength, int contactLength, int nativeLength,
            IAsyncDisposable? actualRetirementReceiver = null)
        {
            this.read = read; this.photoOwner = photoOwner; this.registry = registry; this.spool = spool;
            this.sidecar = sidecar; this.context = context; this.metadata = metadata;
            retirementReceiver = actualRetirementReceiver ?? this;
            this.accountLength = accountLength; this.contactLength = contactLength; this.nativeLength = nativeLength;
            closeRunner = CloseAsync();
        }
        private void RequireSource() => (sidecar ?? throw PhotoHeld()).RequireActualSource(read, photoOwner, registry, spool);
        internal Task RunAsync(CancellationToken token)
        {
            RequireSource();
            TaskCompletionSource start; Task actual;
            lock (gate)
            {
                if (closing || producer is not null) throw PhotoHeld();
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = RunActualAsync(start.Task, token); producer = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task RunActualAsync(Task start, CancellationToken token)
        {
            await start.ConfigureAwait(false); RequireSource();
            account = new byte[accountLength]; contact = new byte[contactLength]; native = new byte[nativeLength];
            if (Utf8.GetBytes(metadata!.AccountId.AsSpan(), account) != accountLength ||
                Utf8.GetBytes(metadata.ContactId.AsSpan(), contact) != contactLength) throw PhotoHeld();
            sidecar!.CopyImageNativeComponents(native);
            await ReadAsync(1, false, token).ConfigureAwait(false);
            await ReadAsync(2, true, token).ConfigureAwait(false);
            await ReadAsync(4, false, token).ConfigureAwait(false);
            await ReadAsync(5, false, token).ConfigureAwait(false);
            await ReadDocumentAsync(7, token).ConfigureAwait(false);
            await ReadDocumentAsync(8, token).ConfigureAwait(false);
        }
        private async Task ReadAsync(ushort keyKind, bool contactKey, CancellationToken token)
        {
            RequireSource();
            var key = new PhotoContextSpool.LookupKey(keyKind, 0, 3, account!, contactKey ? (byte)3 : (byte)0,
                contactKey ? contact! : ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty);
            command = context!.ReadNextMatchingContextAsync(key, (bytes, _) =>
            {
                RequireSource(); Observe(bytes, keyKind); return Task.CompletedTask;
            }, token);
            await command.ConfigureAwait(false); command = null;
        }
        private async Task ReadDocumentAsync(ushort keyKind, CancellationToken token)
        {
            RequireSource();
            var key = new PhotoContextSpool.LookupKey(keyKind, 0, 3, account!, 0,
                ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty);
            command = context!.ReadNextMatchingDocumentParentsWithPrincipalsAsync(key,
                ObserveDocumentParentAsync, ObserveDocumentPrincipalAsync, CompleteDocumentParentAsync, token);
            try { await command.ConfigureAwait(false); }
            finally
            {
                // The genuine command joins every borrower before returning,
                // including errors. Do not retain its expired observation.
                actualParent = null; parent = default;
            }
            command = null;
        }
        private Task ObserveDocumentParentAsync(PhotoContextSpool.ContextRead.DocumentParentObservation observed,
            ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            RequireSource(); token.ThrowIfCancellationRequested();
            if (actualParent is not null) throw PhotoHeld();
            RequireDocumentFrame(observed, bytes, (ushort)observed.ParentKind, false);
            actualParent = observed; parent = default;
            parent.Terminal = observed.ParentKind == PhotoContextSpool.FactKind.DocumentTerminalReceipt;
            if (!parent.Terminal)
            {
                documentAccounts = checked(documentAccounts + 1);
                // A valid older cache can retain its creation writer after
                // current settings rotate. Writer mismatch is diagnostic,
                // separate from provider principal identity equality.
                parent.IdentityMatches = TextEquals(Field(bytes, 0), metadata!.AccountId) &&
                    TextEquals(Field(bytes, 1), metadata.ProviderProfileId) &&
                    TextEquals(Field(bytes, 2), metadata.AccountIncarnationId);
                parent.BaseMatches = parent.IdentityMatches &&
                    TextEquals(Field(bytes, 3), metadata.WriterGeneration) && Field(bytes, 4).Numeric == 0 &&
                    Field(bytes, 5).Numeric is 0 or 1;
                parent.GoogleSourceContract = TextEquals(Field(bytes, 1), "gmail") && Field(bytes, 2).Presence == 3;
                parent.MicrosoftSourceContract = TextEquals(Field(bytes, 1), "microsoft-graph") && Field(bytes, 2).Presence == 3;
                parent.GooglePresence = Field(bytes, 6).Numeric;
                parent.MicrosoftPresence = Field(bytes, 7).Numeric;
                documentConflict |= !parent.BaseMatches ||
                    metadata.ProviderProfileId == "gmail" && parent.GooglePresence != 3;
                documentParent = new(observed.DocumentOrdinal, observed.DocumentRow);
                ObserveCanonicalDocument(bytes, observed, parent.IdentityMatches);
            }
            else
            {
                terminals = checked(terminals + 1);
                parent.IdentityMatches = TextEquals(Field(bytes, 0), metadata!.AccountId) &&
                    TextEquals(Field(bytes, 4), metadata.AccountIncarnationId) &&
                    TextEquals(Field(bytes, 5), metadata.ProviderProfileId);
                parent.BaseMatches = parent.IdentityMatches && TextEquals(Field(bytes, 6), metadata.WriterGeneration);
                parent.GoogleSourceContract = TextEquals(Field(bytes, 5), "gmail") && Field(bytes, 4).Presence == 3;
                parent.MicrosoftSourceContract = TextEquals(Field(bytes, 5), "microsoft-graph") && Field(bytes, 4).Presence == 3;
                parent.SnapshotPresence = Field(bytes, 9).Numeric;
                if (parent.BaseMatches) matchingTerminals = checked(matchingTerminals + 1);
            }
            return Task.CompletedTask;
        }
        private Task ObserveDocumentPrincipalAsync(PhotoContextSpool.ContextRead.DocumentParentObservation observed,
            PhotoContextSpool.FactKind kind, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            RequireSource(); token.ThrowIfCancellationRequested(); RequireActualParent(observed);
            RequireDocumentFrame(observed, bytes, (ushort)kind, parent.Terminal);
            if (kind == PhotoContextSpool.FactKind.DocumentGooglePrincipal)
            {
                if (parent.GoogleObserved) throw PhotoHeld();
                parent.GoogleObserved = true;
                var witness = metadata!.ProviderPrincipalWitness;
                parent.GoogleMatches = parent.GoogleSourceContract && witness is not null && metadata.ProviderProfileId == "gmail" &&
                    witness.ProviderId == "gmail" && witness.AccountId == metadata.AccountId &&
                    witness.AccountIncarnationId == metadata.AccountIncarnationId && witness.ResourceId == metadata.ExternalUid &&
                    TextEquals(Field(bytes, 0), "https://accounts.google.com") &&
                    TextEquals(Field(bytes, 0), witness.Issuer) && PrintableAscii(Field(bytes, 1), 255) &&
                    TextEquals(Field(bytes, 1), witness.Subject);
            }
            else if (kind == PhotoContextSpool.FactKind.DocumentMicrosoftPrincipal)
            {
                if (parent.MicrosoftObserved) throw PhotoHeld();
                parent.MicrosoftObserved = true;
                parent.MicrosoftStructureValid = parent.MicrosoftSourceContract && MicrosoftPrincipalStructureIsValid(bytes);
                var pairwise = Field(bytes, 3);
                parent.PairwisePresence = pairwise.Presence;
                // Absent/null remains a valid older local principal. Preserve
                // empty/invalid text separately from the existing printable
                // subject predicate; this observation grants no action permission.
                parent.MicrosoftHasValidPairwiseSubject = PrintableAscii(pairwise, 512);
            }
            else throw PhotoHeld();
            return Task.CompletedTask;
        }
        private Task CompleteDocumentParentAsync(PhotoContextSpool.ContextRead.DocumentParentObservation observed,
            CancellationToken token)
        {
            RequireSource(); token.ThrowIfCancellationRequested(); RequireActualParent(observed);
            var google = observed.ActualGooglePrincipalCount;
            var microsoft = observed.ActualMicrosoftPrincipalCount;
            if (google != (parent.GoogleObserved ? 1 : 0) || microsoft != (parent.MicrosoftObserved ? 1 : 0)) throw PhotoHeld();
            googlePrincipals = checked(googlePrincipals + google); microsoftPrincipals = checked(microsoftPrincipals + microsoft);
            if (microsoft == 1)
            {
                if (parent.MicrosoftStructureValid) validMicrosoftPrincipals = checked(validMicrosoftPrincipals + 1);
                if (parent.MicrosoftHasValidPairwiseSubject) validPairwiseSubjects = checked(validPairwiseSubjects + 1);
                switch (parent.PairwisePresence)
                {
                    case 0: pairwiseAbsent = checked(pairwiseAbsent + 1); break;
                    case 1: pairwiseNull = checked(pairwiseNull + 1); break;
                    case 2: pairwiseEmpty = checked(pairwiseEmpty + 1); break;
                    case 3: pairwisePresent = checked(pairwisePresent + 1); break;
                    default: throw PhotoHeld();
                }
            }
            var consistent = parent.Terminal
                ? parent.SnapshotPresence == 3 || (parent.SnapshotPresence is 0 or 1 && google == 0 && microsoft == 0)
                : PresenceCountMatches(parent.GooglePresence, google) && PresenceCountMatches(parent.MicrosoftPresence, microsoft);
            PhotoCapturedValueOutcome outcome;
            if (metadata!.ProviderProfileId != "gmail") outcome = PhotoCapturedValueOutcome.Unsupported;
            else if (!consistent || microsoft != 0 || !parent.IdentityMatches) outcome = PhotoCapturedValueOutcome.Conflicting;
            else if (google == 0 || metadata.ProviderPrincipalWitness is null) outcome = PhotoCapturedValueOutcome.Missing;
            else outcome = parent.GoogleMatches ? PhotoCapturedValueOutcome.Matching : PhotoCapturedValueOutcome.Conflicting;
            if (parent.Terminal)
            {
                terminalPrincipal = MergePrincipalOutcome(terminals, terminalPrincipal, outcome);
                if (outcome == PhotoCapturedValueOutcome.Matching) matchingTerminalPrincipals = checked(matchingTerminalPrincipals + 1);
            }
            else documentPrincipal = MergePrincipalOutcome(documentAccounts, documentPrincipal, outcome);
            actualParent = null; parent = default;
            return Task.CompletedTask;
        }
        private static PhotoCapturedValueOutcome MergePrincipalOutcome(long parents,
            PhotoCapturedValueOutcome previous, PhotoCapturedValueOutcome actual) =>
            parents == 1 ? actual : actual == PhotoCapturedValueOutcome.Unsupported && previous == actual
                ? actual : PhotoCapturedValueOutcome.Conflicting;
        private static bool PresenceCountMatches(long presence, int count) =>
            presence == 3 ? count == 1 : (presence is 0 or 1 && count == 0);
        private void RequireActualParent(PhotoContextSpool.ContextRead.DocumentParentObservation observed)
        {
            if (!ReferenceEquals(actualParent, observed)) throw PhotoHeld();
            observed.RequireCurrent();
        }
        private static void RequireDocumentFrame(PhotoContextSpool.ContextRead.DocumentParentObservation observed,
            ReadOnlyMemory<byte> bytes, ushort expectedKind, bool terminalChild)
        {
            observed.RequireCurrent(); var h = bytes.Span;
            if (observed.SourceNamespace != 0 || observed.SourceRole != 3 || observed.DocumentRole != 1 ||
                BinaryPrimitives.ReadUInt16LittleEndian(h[10..]) != expectedKind ||
                BinaryPrimitives.ReadInt64LittleEndian(h[48..]) != observed.SourceNamespace ||
                BinaryPrimitives.ReadUInt32LittleEndian(h[56..]) != observed.SourceRole ||
                BinaryPrimitives.ReadInt32LittleEndian(h[96..]) != observed.DocumentOrdinal ||
                BinaryPrimitives.ReadUInt32LittleEndian(h[100..]) != observed.DocumentRole ||
                BinaryPrimitives.ReadInt64LittleEndian(h[104..]) != observed.DocumentRow ||
                (BinaryPrimitives.ReadUInt32LittleEndian(h[12..]) & 32) != (terminalChild ? 32u : 0u)) throw PhotoHeld();
        }
        private static bool MicrosoftPrincipalStructureIsValid(ReadOnlyMemory<byte> bytes)
        {
            var tenant = Field(bytes, 0); var user = Field(bytes, 1); var issuer = Field(bytes, 2);
            if (!CanonicalGuidD(tenant) || !CanonicalGuidD(user) || issuer.Kind != 3 || issuer.Presence != 3 || issuer.Encoding != 1)
                return false;
            // These actual document fields use UTF8. Compare the genuine tenant
            // bytes directly without creating normalized strings or DTO copies.
            var actual = issuer.Bytes.Span; var prefix = "https://login.microsoftonline.com/"u8; var suffix = "/v2.0"u8;
            return actual.Length == prefix.Length + 36 + suffix.Length && actual.StartsWith(prefix) && actual.EndsWith(suffix) &&
                actual.Slice(prefix.Length, 36).SequenceEqual(tenant.Bytes.Span);
        }
        private static bool CanonicalGuidD(BorrowedField actual)
        {
            if (actual.Kind != 3 || actual.Presence != 3 || actual.Encoding != 1 || actual.Bytes.Length != 36) return false;
            Span<char> text = stackalloc char[36]; var bytes = actual.Bytes.Span;
            for (var index = 0; index < text.Length; index++)
            { if (bytes[index] > 127) return false; text[index] = (char)bytes[index]; }
            if (!Guid.TryParseExact(text, "D", out var parsed) || parsed == Guid.Empty) return false;
            Span<char> canonical = stackalloc char[36];
            return parsed.TryFormat(canonical, out var written, "D") && written == 36 && text.SequenceEqual(canonical);
        }
        private static bool PrintableAscii(BorrowedField actual, int maximum) =>
            actual.Kind == 3 && actual.Presence == 3 && actual.Encoding == 1 &&
            actual.Bytes.Length is > 0 && actual.Bytes.Length <= maximum && IsPrintableAscii(actual.Bytes.Span);
        private static bool IsPrintableAscii(ReadOnlySpan<byte> bytes)
        {
            foreach (var value in bytes) if (value is < 33 or > 126) return false;
            return true;
        }
        internal PhotoCurrentSidecarContextComparison CopyResult()
        {
            RequireSource();
            if (producer is not { IsCompletedSuccessfully: true } || command is not null || actualParent is not null) throw PhotoHeld();
            var supported = metadata!.ProviderProfileId == "gmail";
            var witness = metadata.ProviderPrincipalWitness;
            return new(Outcome(sqlAccounts, sqlConflict, supported), Outcome(documentAccounts, documentConflict, supported),
                Outcome(contacts, contactConflict, true),
                !supported ? PhotoCapturedValueOutcome.Unsupported :
                    witness is null ? PhotoCapturedValueOutcome.Missing : Outcome(contacts, witnessConflict, true),
                sqlAccounts, documentAccounts, contacts, pointers, matchingPointers, preimages, intents, sealedIntents,
                terminals, matchingTerminals, documentAccounts == 1 && !documentConflict ? documentParent : null,
                sidecar!.FieldPresence(12), !string.IsNullOrEmpty(metadata.AccountIncarnationId),
                !string.IsNullOrEmpty(metadata.WriterGeneration),
                supported && metadata.ProviderPrincipalWitness is not null && documentAccounts + terminals == 1,
                false, false,
                supported ? documentPrincipal : PhotoCapturedValueOutcome.Unsupported,
                supported ? terminalPrincipal : PhotoCapturedValueOutcome.Unsupported,
                matchingTerminalPrincipals, new(googlePrincipals, microsoftPrincipals, validMicrosoftPrincipals,
                    pairwiseAbsent, pairwiseNull, pairwiseEmpty, pairwisePresent, validPairwiseSubjects));
        }
        private static PhotoCapturedValueOutcome Outcome(long count, bool conflict, bool supported) =>
            !supported ? PhotoCapturedValueOutcome.Unsupported : count == 0 ? PhotoCapturedValueOutcome.Missing :
            count != 1 || conflict ? PhotoCapturedValueOutcome.Conflicting : PhotoCapturedValueOutcome.Matching;
        private void Observe(ReadOnlyMemory<byte> bytes, ushort requestedKind)
        {
            var h = bytes.Span;
            var kind = BinaryPrimitives.ReadUInt16LittleEndian(h[10..]);
            var role = BinaryPrimitives.ReadUInt32LittleEndian(h[56..]);
            if (BinaryPrimitives.ReadInt64LittleEndian(h[48..]) != 0 ||
                (requestedKind == 2 ? kind is not (2 or 3) : kind != requestedKind) ||
                (kind < 7 ? role != 1 : role != 3 || BinaryPrimitives.ReadUInt32LittleEndian(h[100..]) != 1))
                throw PhotoHeld();
            // The genuine ContextRead validated the complete source frame and
            // sorted index. This is pure comparison under its live callback.
            switch (kind)
            {
                case 1:
                    ObserveCanonicalSql(bytes, false);
                    sqlAccounts = checked(sqlAccounts + 1);
                    sqlConflict |= !TextEquals(Field(bytes, 0), metadata!.AccountId) ||
                        !TextEquals(Field(bytes, 1), "Gmail") ||
                        !TextEquals(Field(bytes, 2), metadata.AccountIncarnationId) || Field(bytes, 3).Numeric != 1;
                    break;
                case 2:
                    ObserveCanonicalSql(bytes, true);
                    contacts = checked(contacts + 1);
                    contactConflict |= !TextEquals(Field(bytes, 0), metadata!.ContactId) ||
                        !TextEquals(Field(bytes, 1), metadata.AccountId) ||
                        !TextEquals(Field(bytes, 2), metadata.ExternalUid) || !NativeEquals(Field(bytes, 10));
                    witnessConflict |= !WitnessEquals(bytes);
                    break;
                case 3:
                    pointers = checked(pointers + 1);
                    if (TextEquals(Field(bytes, 0), metadata!.AccountId) &&
                        TextEquals(Field(bytes, 1), metadata.ContactId) && NativeEquals(Field(bytes, 3)))
                        matchingPointers = checked(matchingPointers + 1);
                    // raw_photo_uri is a cache pointer, never the original remote URI.
                    break;
                case 4: preimages = checked(preimages + 1); break;
                case 5:
                    intents = checked(intents + 1);
                    if (Field(bytes, 5).Numeric == 1) sealedIntents = checked(sealedIntents + 1);
                    break;
                default: throw PhotoHeld();
            }
        }
        private bool WitnessEquals(ReadOnlyMemory<byte> bytes)
        {
            var actual = metadata!.ProviderPrincipalWitness;
            if (actual is null) return false;
            return actual.ProviderId == "gmail" && actual.AccountId == metadata.AccountId &&
                actual.AccountIncarnationId == metadata.AccountIncarnationId && actual.ResourceId == metadata.ExternalUid &&
                TextEquals(Field(bytes, 4), actual.ProviderId) && TextEquals(Field(bytes, 5), actual.AccountId) &&
                TextEquals(Field(bytes, 6), actual.AccountIncarnationId) && TextEquals(Field(bytes, 7), actual.Issuer) &&
                TextEquals(Field(bytes, 8), actual.Subject) && TextEquals(Field(bytes, 9), actual.ResourceId);
        }
        private bool NativeEquals(BorrowedField field) => field.Kind == 7 && field.Presence == 3 &&
            field.Bytes.Span.SequenceEqual(native!.AsSpan());
        private readonly record struct BorrowedField(byte Kind, byte Presence, byte Encoding, long Numeric,
            ReadOnlyMemory<byte> Bytes);
        private static BorrowedField Field(ReadOnlyMemory<byte> bytes, int ordinal)
        {
            var prefix = bytes.Span;
            var count = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(prefix[136..]));
            if ((uint)ordinal >= count) throw PhotoHeld();
            var offset = checked(160 + 24 * count);
            for (var index = 0; index <= ordinal; index++)
            {
                var descriptor = prefix.Slice(160 + index * 24, 24);
                var length = checked((int)BinaryPrimitives.ReadInt64LittleEndian(descriptor[16..]));
                if (index == ordinal) return new(descriptor[2], descriptor[3], descriptor[4],
                    BinaryPrimitives.ReadInt64LittleEndian(descriptor[8..]), bytes.Slice(offset, length));
                offset = checked(offset + length);
            }
            throw PhotoHeld();
        }
        private static bool TextEquals(BorrowedField actual, string? expected)
        {
            if (expected is null) return actual.Presence is 0 or 1;
            if (expected.Length == 0) return actual.Kind == 3 && actual.Presence == 2 && actual.Bytes.IsEmpty;
            if (actual.Kind != 3 || actual.Presence != 3) return false;
            var bytes = actual.Bytes.Span; var text = expected.AsSpan();
            while (!bytes.IsEmpty && !text.IsEmpty)
            {
                Rune left; int consumed;
                if (actual.Encoding == 1)
                {
                    if (Rune.DecodeFromUtf8(bytes, out left, out consumed) != OperationStatus.Done) throw PhotoHeld();
                }
                else
                {
                    if (actual.Encoding is not (2 or 3) || bytes.Length < 2) throw PhotoHeld();
                    var first = (char)(actual.Encoding == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) :
                        BinaryPrimitives.ReadUInt16BigEndian(bytes));
                    consumed = 2;
                    if (char.IsHighSurrogate(first))
                    {
                        if (bytes.Length < 4) throw PhotoHeld();
                        var second = (char)(actual.Encoding == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]) :
                            BinaryPrimitives.ReadUInt16BigEndian(bytes[2..]));
                        if (!Rune.TryCreate(first, second, out left)) throw PhotoHeld(); consumed = 4;
                    }
                    else if (!Rune.TryCreate(first, out left)) throw PhotoHeld();
                }
                if (Rune.DecodeFromUtf16(text, out var right, out var chars) != OperationStatus.Done) throw PhotoHeld();
                if (left.Value != right.Value) return false;
                bytes = bytes[consumed..]; text = text[chars..];
            }
            return bytes.IsEmpty && text.IsEmpty;
        }
        public ValueTask DisposeAsync()
        {
            lock (gate) closing = true;
            closeStart.TrySetResult(); return new(closed.Task);
        }
        private async Task CloseAsync()
        {
            Exception? first = null;
            try
            {
                await closeStart.Task.ConfigureAwait(false);
                Task? actual;
                lock (gate) actual = producer;
                if (actual is not null) try { await actual.ConfigureAwait(false); } catch { }
                actual = null;
                if (command is not null) try { await command.ConfigureAwait(false); } catch { }
                // These arrays are command comparison input, never physical read
                // destinations. Every command and borrowed callback has settled.
                Zero(ref account); Zero(ref contact); Zero(ref native);
                actualParent = null; parent = default;
                metadata = null; context = null; command = null; producer = null;
                lock (gate) first = retirement;
                sidecar = null;
            }
            catch (Exception error)
            {
                first ??= error;
                retirement ??= error;
                sidecar?.RecordActualComparisonRetirement(retirementReceiver, error);
            }
            if (first is null) closed.TrySetResult(); else closed.TrySetException(first);
        }
        private static void Zero(ref byte[]? destination)
        {
            if (destination is { } actual) CryptographicOperations.ZeroMemory(actual);
            destination = null;
        }
    }
}
