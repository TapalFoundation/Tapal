using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Runtime.ExceptionServices;
using Tapal.Platform;
using Tapal.Core.Domain;
using Tapal.Core.Contracts;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed record ComposerRecoveryAttachment(
    string FileName,
    string ContentType,
    byte[] Content);

public sealed record ComposerRecoverySnapshot(
    int SchemaVersion,
    DateTimeOffset UpdatedAtUtc,
    string From,
    string To,
    string Cc,
    string Bcc,
    string Subject,
    string Body,
    IReadOnlyList<ComposerRecoveryAttachment> Attachments,
    string? RecoveryId = null,
    long Revision = 0,
    QueuedMailOperation? PreparedSend = null,
    bool IsRetired = false)
{
    public PreparedComposerDraft? PreparedDraft { get; init; }
    public PreparedScheduledSend? PreparedScheduledSend { get; init; }
    public bool TrackRepliesForPreparedSend { get; init; }
    public ComposerRecoveryPreservedState? PreservedInput { get; init; }
    public ComposerRecipientDefaultsState? RecipientDefaults { get; init; }
}

public enum ScheduledSendPhase { Prepared = 0, QueueMayHaveCommitted = 1 }

public sealed record PreparedScheduledSend(
    QueuedMailOperation Operation, ScheduledSendPhase Phase, string AccountIncarnationId);

public sealed record EncryptedComposerRecoveryDocument(
    int SchemaVersion,
    string Algorithm,
    string Nonce,
    string Ciphertext,
    string Tag);

public sealed partial class ComposerRecoveryService
{
    public const int CurrentSchemaVersion = ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion;

    private const int EncryptionKeySize = 32;
    private const int NonceSize = 12;
    private const int AuthenticationTagSize = 16;
    private const string EncryptionAlgorithm = "AES-256-GCM";
    private const string EncryptionKeyName = "tapal.composer-recovery.key.v1";

    private static readonly byte[] EncryptionContext = "Tapal.ComposerRecovery.v1"u8.ToArray();
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathLocks =
        new(StringComparer.Ordinal);

    private readonly string path;
    private readonly ISecretStore secretStore;
    private readonly SemaphoreSlim pathLock;

    private readonly object attachmentBindingGate = new();
    private ComposerRecoveryAttachmentLifetime? attachmentLifetime;
    private ProfileMutationDomain? attachmentDomain;

    public ComposerRecoveryAttachmentLifetime ConfigureAttachmentLifetime(
        ProfileMutationDomain actualDomain, IProfileMutationParticipant actualParticipant)
    {
        lock (attachmentBindingGate)
        {
            ProfileDocumentMutationOwnership.RequireExactBinding(actualDomain, this, actualParticipant);
            preservedInputDocument.Configure(actualDomain, actualParticipant);
            if (attachmentLifetime is not null)
            {
                if (!ReferenceEquals(attachmentDomain, actualDomain)) throw ComposerRecoveryAttachmentLifetime.Held();
                return attachmentLifetime;
            }
            attachmentDomain = actualDomain;
            attachmentLifetime = new ComposerRecoveryAttachmentLifetime(this);
            return attachmentLifetime; // retained by this exact service before Root handoff
        }
    }

    internal ComposerRecoveryAttachmentConsumer? BindActualAttachmentConsumer(Tapal.App.ViewModels.MainWindowViewModel actualConsumer)
        => attachmentLifetime?.BindActualConsumer(this, actualConsumer);

    internal ComposerRecoveryCodec.Captured CaptureForActualComposerConsumer(
        ComposerRecoverySnapshot source, CancellationToken token, ComposerRecoveryAttachmentConsumer? actualConsumer)
    {
        if (attachmentLifetime is null) return ComposerRecoveryCodec.Capture(source, token);
        if (actualConsumer is null) throw ComposerRecoveryAttachmentLifetime.Held();
        actualConsumer.RequireActualLifetime(attachmentLifetime);
        return ComposerRecoveryCodec.CaptureOwned(source, token, attachmentLifetime.ReserveOutput());
    }

    private ComposerRecoveryCodec.Captured CaptureForActualServiceOperation(ComposerRecoverySnapshot source, CancellationToken token)
        => attachmentLifetime is null ? ComposerRecoveryCodec.Capture(source, token) :
            ComposerRecoveryCodec.CaptureOwned(source, token, attachmentLifetime.ReserveOutput());

    private (ComposerRecoverySnapshot? Snapshot, ComposerRecoveryCodec.Envelope? Encrypted) ReadOwnedAttachmentDocument(
        ReadOnlySpan<byte> bytes, CancellationToken token, ProfileDocumentBufferScope actualBuffers)
        => attachmentLifetime is null ? ComposerRecoveryCodec.ReadDocument(bytes, token, actualBuffers) :
            ComposerRecoveryCodec.ReadDocumentOwned(bytes, token, actualBuffers, attachmentLifetime.ReserveOutput());

    private Task<T> RunActualAttachmentProducerAsync<T>(Func<Task<T>> actualProducer)
        => attachmentLifetime is null ? actualProducer() : attachmentLifetime.RunProducerAsync(actualProducer);

    private Task RunActualAttachmentProducerAsync(Func<Task> actualProducer)
    {
        if (attachmentLifetime is null) return actualProducer();
        async Task<bool> Produce() { await actualProducer(); return true; }
        return attachmentLifetime.RunProducerAsync(Produce);
    }

    public ComposerRecoveryService(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "composer-recovery.json");
        secretStore = platformServices.SecretStore;
        pathLock = PathLocks.GetOrAdd(Path.GetFullPath(path), static _ => new SemaphoreSlim(1, 1));
        preservedInputDocument = new EncryptedPrivateJsonFileStore(platformServices,
            Path.Combine(platformServices.Paths.ConfigDirectory, ComposerPreservedInputContract.FileName),
            ComposerPreservedInputContract.EncryptionKeyName, ComposerPreservedInputContract.EncryptionContext, this)
            .CreateConditionalDocument(this, ComposerPreservedInputDocumentCodec.Codec,
                ComposerPreservedInputArchiveWire.MaximumEncryptedFileBytes);
    }

    public Task<ComposerRecoverySnapshot?> LoadAsync(CancellationToken cancellationToken)
        => RunActualAttachmentProducerAsync(() => ProfileDocumentMutationOwnership.RunAsync(this, () => LoadAsyncProfileDocumentCore1(cancellationToken), cancellationToken));

    private async Task<ComposerRecoverySnapshot?> LoadAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        var state = await ReadStateAsync(cancellationToken);
        if (state is { IsRetired: false } && HasRecoverableContent(state)) return state;
        if (state is not null) ComposerRecoveryCodec.ClearAttachments(state);
        return null;
    }

    /// <summary>Reads the authenticated CAS state, including retired draft tombstones.</summary>
    public Task<ComposerRecoverySnapshot?> ReadStateAsync(CancellationToken cancellationToken)
        => RunActualAttachmentProducerAsync(() => ProfileDocumentMutationOwnership.RunAsync(this, () => ReadStateAsyncProfileDocumentCore2(cancellationToken), cancellationToken));

    private async Task<ComposerRecoverySnapshot?> ReadStateAsyncProfileDocumentCore2(
        CancellationToken cancellationToken, bool observationOnly = false)
    {
        await pathLock.WaitAsync(cancellationToken);
        ProfileOwnedDatabaseLease? processLease = null;
        ComposerRecoverySnapshot? state = null;
        Exception? primary = null;
        try
        {
            processLease = await ProfileDocumentMutationOwnership.AcquireDocumentLifecycleAsync(
                path, this, cancellationToken, requireExistingParent: observationOnly);
            // Explicit Check must not migrate plaintext, assign a legacy identity
            // or compact a retired document. Existing callers keep their original
            // migration path; only the same owned read core selects this branch.
            state = observationOnly
                ? await LoadCoreAsync(cancellationToken, requireAuthenticated: true)
                : await ReadStateCoreAsync(cancellationToken);
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            try { await DisposeRecoveryLeaseAsync(processLease, primary); }
            catch { if (state is not null) ComposerRecoveryCodec.ClearAttachments(state); throw; }
            finally { pathLock.Release(); }
        }
        return state;
    }

    private async Task<ComposerRecoverySnapshot?> ReadStateCoreAsync(CancellationToken cancellationToken)
    {
        var state = await LoadCoreAsync(cancellationToken);
        try
        {
            if (state is not null && state.RecoveryId is null)
            {
                // Legacy recovery acquires identity under the same process lease.
                state = ComposerRecoveryAttachmentOutput.BindAlias(state, state with { SchemaVersion = ComposerRecoveryCodec.CanonicalPayloadSchemaVersion(state), RecoveryId = Guid.NewGuid().ToString("N"), Revision = 1 });
                await SaveCoreAsync(state, cancellationToken);
            }
            if (state is { IsRetired: true } &&
                state.PreservedInput is not ComposerManagedInputReference { Transition: not null } &&
                !IsEmptyRetiredPayload(state))
            {
                // Retired records are no longer recoverable, even if a legacy
                // or external writer left editor fields or a prepared request.
                // Preserve their CAS identity/revision while compacting the
                // terminal payload so uncertain callers still recognize it.
                var retired = state;
                state = state with
                {
                    From = string.Empty, To = string.Empty, Cc = string.Empty, Bcc = string.Empty,
                    Subject = string.Empty, Body = string.Empty, Attachments = [],
                    PreparedSend = null, PreparedDraft = null, PreparedScheduledSend = null,
                    TrackRepliesForPreparedSend = false, RecipientDefaults = null
                };
                try { await SaveCoreAsync(state, cancellationToken); }
                finally { ComposerRecoveryCodec.ClearAttachments(retired); }
            }
            return state;
        }
        catch { if (state is not null) ComposerRecoveryCodec.ClearAttachments(state); throw; }
    }

    /// <summary>Atomically replaces exactly the observed identity/revision or throws on conflict.</summary>
    public Task<ComposerRecoverySnapshot> CompareExchangeAsync(
        ComposerRecoverySnapshot? expected, ComposerRecoverySnapshot replacement, CancellationToken cancellationToken)
        => RunActualAttachmentProducerAsync(() => ProfileDocumentMutationOwnership.RunAsync(this, () => CompareExchangeAsyncProfileDocumentCore3(expected, replacement, cancellationToken), cancellationToken));

    private Task<ComposerRecoverySnapshot> CompareExchangeAsyncProfileDocumentCore3(
        ComposerRecoverySnapshot? expected, ComposerRecoverySnapshot replacement, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        ComposerRecoveryCodec.Identity(replacement.RecoveryId);
        // Capture all borrowed attachment buffers before the first asynchronous
        // boundary. The returned snapshot, when any, receives separate ownership.
        var captured = CaptureForActualServiceOperation(replacement, cancellationToken);
        try
        {
            ValidatePreparedMarkers(captured.Snapshot);
            if (captured.Snapshot.IsRetired && !IsEmptyRetiredPayload(captured.Snapshot))
                throw new InvalidDataException("A retired recovery snapshot cannot retain mail content.");
            return CompareExchangeCoreAsync(expected?.RecoveryId, expected?.Revision, captured, cancellationToken);
        }
        catch (Exception error) { captured.RecordBodyFailure(error); captured.Dispose(); throw; }
    }

    /// <summary>Atomically replace one exact unprepared draft with a fresh recovery ID.</summary>
    public Task<ComposerRecoverySnapshot> ReplaceUnpreparedDraftAsync(
        ComposerRecoverySnapshot expected, ComposerRecoverySnapshot replacement,
        CancellationToken cancellationToken)
        => RunActualAttachmentProducerAsync(() => ProfileDocumentMutationOwnership.RunAsync(this, () => ReplaceUnpreparedDraftAsyncProfileDocumentCore4(expected, replacement, cancellationToken), cancellationToken));

    private Task<ComposerRecoverySnapshot> ReplaceUnpreparedDraftAsyncProfileDocumentCore4(
        ComposerRecoverySnapshot expected, ComposerRecoverySnapshot replacement,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(replacement);
        ComposerRecoveryCodec.Identity(expected.RecoveryId);
        ComposerRecoveryCodec.Identity(replacement.RecoveryId);
        if (expected.IsRetired || expected.PreparedSend is not null ||
            expected.PreparedDraft is not null || expected.PreparedScheduledSend is not null ||
            replacement.IsRetired || replacement.PreparedSend is not null ||
            replacement.PreparedDraft is not null || replacement.PreparedScheduledSend is not null ||
            string.Equals(expected.RecoveryId, replacement.RecoveryId, StringComparison.Ordinal))
            throw new InvalidOperationException("Only an exact unprepared draft can be replaced with a new recovery identity.");
        var captured = CaptureForActualServiceOperation(replacement, cancellationToken);
        try
        {
            ValidatePreparedMarkers(captured.Snapshot);
            return CompareExchangeCoreAsync(expected.RecoveryId, expected.Revision,
                captured, cancellationToken, allowUnpreparedReplacement: true);
        }
        catch (Exception error) { captured.RecordBodyFailure(error); captured.Dispose(); throw; }
    }

    private async Task<ComposerRecoverySnapshot> CompareExchangeCoreAsync(string? expectedId, long? expectedRevision,
        ComposerRecoveryCodec.Captured captured, CancellationToken cancellationToken,
        bool allowUnpreparedReplacement = false, PreservedCommit? preservation = null)
    {
        using (captured)
        {
            try
            {
                await pathLock.WaitAsync(cancellationToken);
                ProfileOwnedDatabaseLease? processLease = null;
                ComposerRecoverySnapshot? current = null, result = null;
                Exception? primary = null;
                var cleanupSucceeded = false;
                try
                {
                    processLease = await ProfileDocumentMutationOwnership.AcquireDocumentLifecycleAsync(
                        path, this, cancellationToken, requireExistingParent: preservation?.ManagedAction is not null);
                    if (preservation?.ManagedAction is not null)
                    {
                        // Null from authenticated Load can also mean plaintext.
                        // Only the strict original observation under this same
                        // owned exclusion may establish actual absence.
                        current = ObserveMainAbsentUnderOwnedExclusion() ? null :
                            await LoadCoreAsync(cancellationToken, requireAuthenticated: true) ?? throw Held();
                    }
                    else current = await ReadStateCoreAsync(cancellationToken);
                    var replacement = captured.Snapshot;
                    if (current is null ? expectedRevision is not null : expectedRevision is null ||
                        current.RecoveryId != expectedId || current.Revision != expectedRevision)
                        throw new InvalidOperationException("Draft recovery changed in another operation. Reload it before continuing.");
                    var preserved = ResolvePreservedCommit(current, replacement, preservation);
                    var sameDraft = current is not null && current.RecoveryId == replacement.RecoveryId;
                    var exactUnpreparedReplacement = allowUnpreparedReplacement &&
                        current is { IsRetired: false, PreparedSend: null, PreparedDraft: null, PreparedScheduledSend: null } &&
                        !sameDraft && !replacement.IsRetired && replacement.PreparedSend is null &&
                        replacement.PreparedDraft is null && replacement.PreparedScheduledSend is null;
                    if (allowUnpreparedReplacement && !exactUnpreparedReplacement)
                        throw new InvalidOperationException("The exact current unprepared draft is unavailable for replacement.");
                    if (current is not null && !sameDraft && !current.IsRetired && !exactUnpreparedReplacement)
                        throw new InvalidOperationException("Retire the previous recovery draft before starting another draft.");
                    if (sameDraft && current!.IsRetired && !replacement.IsRetired)
                        throw new InvalidOperationException("A retired recovery draft cannot be revived. Start a new draft identity.");
                    if (sameDraft && (current!.PreparedSend is not null || current.PreparedDraft is not null || current.PreparedScheduledSend is not null))
                    {
                        // Retirement is an exact-revision CAS. Once the caller has
                        // reconciled the prepared request, its serialized mail need
                        // not remain in the encrypted tombstone just to prevent an
                        // autosave from replacing the live immutable marker.
                        var payloadFreeRetirement = !current.IsRetired && replacement.IsRetired &&
                            replacement.PreparedSend is null && replacement.PreparedDraft is null && replacement.PreparedScheduledSend is null;
                        // The opt-in belongs to the exact prepared Send. An
                        // autosave must not change it after that operation is
                        // frozen, and a payload-free tombstone must clear it.
                        if (payloadFreeRetirement ? replacement.TrackRepliesForPreparedSend :
                            replacement.TrackRepliesForPreparedSend != current.TrackRepliesForPreparedSend)
                            throw new InvalidOperationException("A prepared request cannot change reply tracking.");
                        if (!payloadFreeRetirement &&
                            (!ComposerRecoveryCodec.SameOperation(replacement.PreparedSend, current.PreparedSend) ||
                             !SamePreparedDraft(replacement.PreparedDraft, current.PreparedDraft) ||
                             !SamePreparedScheduledSend(replacement.PreparedScheduledSend, current.PreparedScheduledSend) ||
                             current.PreparedScheduledSend is not null && !ComposerRecoveryCodec.SameEditorPayload(replacement, current)))
                            throw new InvalidOperationException("A prepared request cannot be replaced by autosave or a different operation.");
                        if (preservation?.ManagedAction is null && !replacement.IsRetired &&
                            (current.PreparedScheduledSend is not { Phase: ScheduledSendPhase.Prepared } ||
                             replacement.PreparedScheduledSend is not { Phase: ScheduledSendPhase.QueueMayHaveCommitted }))
                            result = current;
                    }
                    if (result is null)
                    {
                        if (!sameDraft && replacement.IsRetired)
                            throw new InvalidOperationException("Only the current recovery draft can be retired.");
                        var committed = replacement with
                        {
                            // Never relabel a legacy immutable Gmail tracking payload as
                            // schema5 marked syntax. Payload-free retirement may advance.
                            SchemaVersion = preservation?.ManagedAction is not null ? replacement.SchemaVersion :
                                preservation is { Kind: PreservedCommitKind.Stage } ? current!.SchemaVersion :
                                current is { SchemaVersion: 4, TrackRepliesForPreparedSend: true } &&
                                (replacement.PreparedSend is not null || replacement.PreparedScheduledSend is not null)
                                ? 4 : ComposerRecoveryCodec.CanonicalPayloadSchemaVersion(replacement),
                            Revision = checked((current?.Revision ?? 0) + 1),
                            PreservedInput = preserved
                        };
                        committed = ComposerRecoveryAttachmentOutput.BindAlias(replacement, committed);
                        if (!IsSupportedSnapshot(committed)) throw new InvalidDataException("The recovery replacement is invalid.");
                        if (preservation is { Kind: PreservedCommitKind.SelectCurrent, Acknowledgement: { } acknowledgement })
                            await acknowledgement.RequireCurrentArchiveAsync(cancellationToken);
                        if (preservation is { Kind: PreservedCommitKind.ManagedFinish, ManagedAction: { } originalManagedFinish })
                            await originalManagedFinish.RequireFreshTargetArchiveAsync(current!, cancellationToken);
                        await SaveCoreAsync(committed, cancellationToken);
                        if (preservation is { Kind: PreservedCommitKind.ManagedStage, ManagedAction: { } managedStage })
                            managedStage.RetainKnownGuard(committed);
                        if (preservation is { Kind: PreservedCommitKind.ManagedFinish, ManagedAction: { } managedFinish })
                            managedFinish.RetainKnownFinal(committed);
                        if (preservation is { Kind: PreservedCommitKind.Stage, Operation: { } originalStage })
                            originalStage.RetainKnownGuard(committed);
                        if (preservation is { Kind: PreservedCommitKind.SelectCurrent, Acknowledgement: { } originalSelection })
                            originalSelection.RetainKnownSelected(committed);
                        result = committed;
                        captured.RetainActualServiceResult(committed); // known return before native retirement B
                    }
                }
                catch (Exception error) { primary = error; throw; }
                finally
                {
                    try
                    {
                        await DisposeRecoveryLeaseAsync(processLease, primary);
                        cleanupSucceeded = primary is null;
                    }
                    finally
                    {
                        if (current is not null && (!cleanupSucceeded || !ReferenceEquals(result, current)))
                            ComposerRecoveryCodec.ClearAttachments(current);
                        pathLock.Release();
                    }
                }
                if (!ReferenceEquals(result, current)) captured.TransferToActualServiceResult(result!);
                return result!;
            }
            catch (Exception error) { captured.RecordBodyFailure(error); throw; }
        }
    }

    private static async Task DisposeRecoveryLeaseAsync(ProfileOwnedDatabaseLease? lease, Exception? primary)
    {
        if (lease is null) return;
        if (primary is not null) lease.RecordBodyFailure(primary);
        try { await lease.DisposeAsync(); }
        catch (Exception error) { if (primary is null) ExceptionDispatchInfo.Capture(error).Throw(); }
    }

    private static bool SamePreparedDraft(PreparedComposerDraft? a, PreparedComposerDraft? b) =>
        a is null ? b is null : b is not null && a.DraftFolderId == b.DraftFolderId &&
            ComposerRecoveryCodec.SameOperation(a.Operation, b.Operation);

    private static bool SamePreparedScheduledSend(PreparedScheduledSend? replacement, PreparedScheduledSend? current)
    {
        if (current is null) return replacement is null;
        if (replacement is null || replacement.AccountIncarnationId != current.AccountIncarnationId ||
            !ComposerRecoveryCodec.SameOperation(replacement.Operation, current.Operation)) return false;
        return replacement.Phase == current.Phase ||
            current.Phase == ScheduledSendPhase.Prepared && replacement.Phase == ScheduledSendPhase.QueueMayHaveCommitted;
    }


    internal static bool IsEmptyRetiredPayload(ComposerRecoverySnapshot state) =>
        string.IsNullOrEmpty(state.From) && string.IsNullOrEmpty(state.To) &&
        string.IsNullOrEmpty(state.Cc) && string.IsNullOrEmpty(state.Bcc) &&
        string.IsNullOrEmpty(state.Subject) && string.IsNullOrEmpty(state.Body) &&
        state.Attachments.Count == 0 && state.PreparedSend is null && state.PreparedDraft is null &&
        state.PreparedScheduledSend is null && !state.TrackRepliesForPreparedSend && state.RecipientDefaults is null;

    public Task<ComposerRecoverySnapshot> RetireAsync(
        ComposerRecoverySnapshot expected, CancellationToken cancellationToken)
        => RunActualAttachmentProducerAsync(() => ProfileDocumentMutationOwnership.RunAsync(this, () => RetireAsyncProfileDocumentCore5(expected, cancellationToken), cancellationToken));

    private Task<ComposerRecoverySnapshot> RetireAsyncProfileDocumentCore5(
        ComposerRecoverySnapshot expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return CompareExchangeAsync(expected, expected with
        {
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            From = string.Empty, To = string.Empty, Cc = string.Empty, Bcc = string.Empty,
            Subject = string.Empty, Body = string.Empty, Attachments = [],
            PreparedSend = null, PreparedDraft = null, PreparedScheduledSend = null, IsRetired = true,
            TrackRepliesForPreparedSend = false, RecipientDefaults = null
        }, cancellationToken);
    }

    // Both reply-tracking routes borrow the original authenticated composer
    // document while its existing path and physical lifecycle remain owned.
    // The callback is the actual Doc24 task, including its readback/retirement.
    internal Task<bool> WithOriginalReplyTrackingPreparationAsync(
        ComposerRecoverySnapshot expectedPrepared, Func<Task<bool>> actualPreparation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedPrepared);
        ArgumentNullException.ThrowIfNull(actualPreparation);
        return WithReplyTrackingOriginAsync(current =>
            SameOriginalReplyTrackingMarker(current, expectedPrepared),
            actualPreparation, cancellationToken);
    }

    internal Task<bool> WithInactiveReplyTrackingOriginAsync(string operationId,
        Func<Task<bool>> actualRemoval, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualRemoval);
        if (operationId is null || operationId.Length != 37 ||
            !operationId.StartsWith("send-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(operationId[5..], "N", out var id) || id == Guid.Empty ||
            id.ToString("N") != operationId[5..]) return Task.FromResult(false);
        var recoveryId = operationId[5..];
        return WithReplyTrackingOriginAsync(current =>
            current is { SchemaVersion: 4 or 5 or CurrentSchemaVersion, RecoveryId: not null, Revision: > 0 } &&
            (current.RecoveryId != recoveryId ||
             current.IsRetired && IsEmptyRetiredPayload(current)),
            actualRemoval, cancellationToken);
    }

    private Task<bool> WithReplyTrackingOriginAsync(
        Func<ComposerRecoverySnapshot?, bool> admitsOriginal, Func<Task<bool>> actualBody,
        CancellationToken cancellationToken) =>
        RunActualAttachmentProducerAsync(() => ProfileDocumentMutationOwnership.RunAsync(this,
            () => WithReplyTrackingOriginCoreAsync(admitsOriginal, actualBody, cancellationToken),
            cancellationToken));

    private async Task<bool> WithReplyTrackingOriginCoreAsync(
        Func<ComposerRecoverySnapshot?, bool> admitsOriginal, Func<Task<bool>> actualBody,
        CancellationToken cancellationToken)
    {
        await pathLock.WaitAsync(cancellationToken);
        ProfileOwnedDatabaseLease? processLease = null;
        ComposerRecoverySnapshot? current = null;
        Exception? first = null;
        var result = false;
        try
        {
            processLease = await ProfileDocumentMutationOwnership.AcquireDocumentLifecycleAsync(
                path, this, cancellationToken);
            // Refuse missing/plaintext/legacy shape as origin proof. Ordinary
            // recovery readers keep their existing migration behavior.
            current = await LoadCoreAsync(cancellationToken, requireAuthenticated: true);
            if (admitsOriginal(current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var full = actualBody() ?? throw new InvalidOperationException(
                    "The original reply-tracking callback returned no actual task.");
                result = await full;
            }
        }
        catch (Exception error) { first = error; }
        finally
        {
            if (current is not null)
                try { ComposerRecoveryCodec.ClearAttachments(current); }
                catch (Exception error) { first ??= error; }
            try { await DisposeRecoveryLeaseAsync(processLease, first); }
            catch (Exception error) { first ??= error; }
            try { pathLock.Release(); }
            catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result;
    }

    private static bool SameOriginalReplyTrackingMarker(
        ComposerRecoverySnapshot? current, ComposerRecoverySnapshot expected)
    {
        if (current is not { SchemaVersion: 4 or 5 or CurrentSchemaVersion, IsRetired: false,
                TrackRepliesForPreparedSend: true, Revision: > 0 } ||
            expected.SchemaVersion != current.SchemaVersion || expected.IsRetired ||
            !expected.TrackRepliesForPreparedSend || expected.PreparedDraft is not null ||
            current.PreparedDraft is not null || current.RecoveryId != expected.RecoveryId ||
            current.Revision != expected.Revision || current.RecoveryId is null)
            return false;
        var expectedSend = expected.PreparedSend ?? expected.PreparedScheduledSend?.Operation;
        if (expectedSend is not { Kind: MessageOperationKind.Send } ||
            expectedSend.Id != $"send-{current.RecoveryId}" ||
            expectedSend.CreationIdentity is not { } creation ||
            (expected.SchemaVersion == 4 ? creation.ProviderKind != MailProviderKind.Gmail :
                creation.ProviderKind is not (MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph)))
            return false;
        ComposerRecoveryCodec.ValidateTrackingRepresentation(expected, CancellationToken.None);
        if (expected.PreparedSend is not null)
            return expected.PreparedScheduledSend is null && current.PreparedScheduledSend is null &&
                current.PreparedSend is not null &&
                ComposerRecoveryCodec.SameOperation(current.PreparedSend, expected.PreparedSend);
        return expected.PreparedScheduledSend is { Phase: ScheduledSendPhase.Prepared } scheduled &&
            current.PreparedSend is null &&
            current.PreparedScheduledSend is { Phase: ScheduledSendPhase.Prepared } actual &&
            actual.AccountIncarnationId == scheduled.AccountIncarnationId &&
            ComposerRecoveryCodec.SameOperation(actual.Operation, scheduled.Operation);
    }

    private static void ValidatePreparedMarkers(ComposerRecoverySnapshot state)
    {
        ComposerRecoveryCodec.ValidateTrackingRepresentation(state, CancellationToken.None);
        if (state.TrackRepliesForPreparedSend && state.SchemaVersion == 4)
        {
            var send = state.PreparedSend ?? state.PreparedScheduledSend?.Operation;
            if (send?.CreationIdentity is not { } creation ||
                send.Kind != MessageOperationKind.Send || send.Id != $"send-{state.RecoveryId}" ||
                creation.ProviderKind != MailProviderKind.Gmail || creation.AccountId != send.AccountId ||
                !Guid.TryParseExact(creation.AccountIncarnationId, "N", out var parsed) || parsed == Guid.Empty ||
                parsed.ToString("N") != creation.AccountIncarnationId)
                throw new InvalidDataException("Reply tracking needs the original Gmail send identity.");
        }
        if (state.RecoveryId is not null) ComposerRecoveryCodec.Identity(state.RecoveryId);
        if (state.PreparedDraft is { } draft)
        {
            if (state.SchemaVersion is not (2 or 3 or 4 or 5 or CurrentSchemaVersion) || state.PreparedSend is not null ||
                state.PreparedScheduledSend is not null || state.Attachments is null || state.Attachments.Count != 0)
                throw new InvalidDataException("Prepared draft recovery requires its own versioned immutable marker.");
            ComposerRecoveryCodec.Identity(state.RecoveryId);
            ComposerRecoveryCodec.Identity(draft.DraftFolderId);
            var saved = draft.Operation ?? throw new InvalidDataException("The prepared draft request is missing.");
            ComposerRecoveryCodec.Identity(saved.MessageId);
            if (saved.Kind != MessageOperationKind.SaveDraft || string.IsNullOrWhiteSpace(saved.SerializedPayload) ||
                saved.AttemptCount != 0 || saved.LastAttemptAt is not null || saved.LastError is not null ||
                saved.ReplayLeaseExpiresAt is not null || saved.RequiresReview || saved.HasConflict || saved.IsPaused ||
                saved.IsAwaitingUndoWindow || saved.UndoPresentationGeneration is not null || saved.QueueStatus != "pending")
                throw new InvalidDataException("The prepared recovery draft does not match a fresh local save intent.");
        }
        if (state.PreparedScheduledSend is { } scheduled)
        {
            if (state.SchemaVersion is not (3 or 4 or 5 or CurrentSchemaVersion) || state.PreparedSend is not null || state.PreparedDraft is not null ||
                !Enum.IsDefined(scheduled.Phase) || state.IsRetired ||
                !Guid.TryParseExact(scheduled.AccountIncarnationId, "N", out var incarnation) ||
                incarnation == Guid.Empty || incarnation.ToString("N") != scheduled.AccountIncarnationId)
                throw new InvalidDataException("Scheduled send recovery requires a distinct versioned marker.");
            var original = scheduled.Operation ?? throw new InvalidDataException("The scheduled send is missing.");
            if (original.Id != $"send-{state.RecoveryId}" || original.Kind != MessageOperationKind.Send ||
                string.IsNullOrWhiteSpace(original.AccountId) || original.MessageId is not null ||
                string.IsNullOrWhiteSpace(original.SerializedPayload) || original.CreatedAt == default ||
                original.AvailableAt is not { } scheduledAt || scheduledAt <= original.CreatedAt ||
                original.AttemptCount != 0 || original.LastAttemptAt is not null || original.LastError is not null ||
                original.ReplayLeaseExpiresAt is not null || original.RequiresReview || original.HasConflict ||
                original.IsPaused || original.IsAwaitingUndoWindow || original.UndoPresentationGeneration is not null ||
                original.QueueStatus != "pending")
                throw new InvalidDataException("The scheduled send does not match its immutable recovery identity.");
        }
        if (state.PreparedSend is not { } operation) return;
        if (state.PreparedScheduledSend is not null || state.PreparedDraft is not null ||
            operation.Kind != MessageOperationKind.Send ||
            operation.Id != $"send-{state.RecoveryId}" || string.IsNullOrWhiteSpace(operation.AccountId) ||
            string.IsNullOrWhiteSpace(operation.SerializedPayload) || operation.AttemptCount != 0 ||
            operation.LastAttemptAt is not null || operation.AvailableAt is not null ||
            operation.ReplayLeaseExpiresAt is not null || operation.RequiresReview || operation.HasConflict || operation.IsPaused)
            throw new InvalidDataException("The prepared recovery send does not match its immutable draft identity.");
    }

    private async Task<ComposerRecoverySnapshot?> LoadCoreAsync(CancellationToken cancellationToken,
        bool requireAuthenticated = false)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                return await LoadCoreAsyncWithOwnedBuffers(cancellationToken, buffers, requireAuthenticated);
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        byte[] fileContent;
        try { fileContent = await ComposerRecoveryCodec.ReadFileAsync(path, cancellationToken); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        ComposerRecoverySnapshot? snapshot = null;
        var transferred = false;
        try
        {
            var document = ComposerRecoveryCodec.ReadDocument(fileContent, cancellationToken);
            if (document.Encrypted is { } encrypted)
            {
                using (encrypted) snapshot = await DecryptAsync(encrypted, cancellationToken);
            }
            else
            {
                snapshot = document.Snapshot;
                if (requireAuthenticated) return null;
                if (snapshot?.PreservedInput is not null)
                    throw new InvalidDataException("An unauthenticated preserved-input capability cannot be migrated.");
                if (!IsSupportedSnapshot(snapshot)) throw new InvalidDataException("The recovery snapshot has an unsupported schema.");
                // Plaintext legacy recovery has no authenticated provider origin.
                // Never launder a caller-supplied queue creation claim by
                // encrypting it during migration into the current snapshot.
                if (snapshot!.PreparedSend?.CreationIdentity is not null ||
                    snapshot.PreparedDraft?.Operation.CreationIdentity is not null ||
                    snapshot.PreparedScheduledSend?.Operation.CreationIdentity is not null)
                    throw new InvalidDataException(
                        "A plaintext recovery file contains an unverified queued account identity and was preserved for review.");
                ValidatePreparedMarkers(snapshot);
                snapshot = ComposerRecoveryAttachmentOutput.BindAlias(snapshot, snapshot with { SchemaVersion = ComposerRecoveryCodec.CanonicalPayloadSchemaVersion(snapshot) });
                await SaveCoreAsync(snapshot, cancellationToken);
            }
            transferred = true;
            return snapshot;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileContent);
            if (!transferred && snapshot is not null) ComposerRecoveryCodec.ClearAttachments(snapshot);
        }
    }

    // An unversioned legacy save may only create an absent file. Never infer a
    // caller's revision from mutable service state: that could adopt a newer draft.
    public Task SaveAsync(ComposerRecoverySnapshot snapshot, CancellationToken cancellationToken)
        => RunActualAttachmentProducerAsync(() => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore6(snapshot, cancellationToken), cancellationToken));

    private async Task SaveAsyncProfileDocumentCore6(ComposerRecoverySnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var saved = snapshot.RecoveryId is null
            ? await CompareExchangeAsync(null, ComposerRecoveryAttachmentOutput.BindAlias(snapshot, snapshot with { RecoveryId = Guid.NewGuid().ToString("N") }), cancellationToken)
            : await CompareExchangeAsync(snapshot, snapshot, cancellationToken);
        ComposerRecoveryCodec.ClearAttachments(saved);
    }

    private async Task SaveCoreAsync(ComposerRecoverySnapshot snapshot, CancellationToken cancellationToken)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                await SaveCoreAsyncWithOwnedBuffers(snapshot, cancellationToken, buffers);
                return;
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        byte[]? plaintext = null, key = null, nonce = null, ciphertext = null, tag = null, envelope = null;
        string? temporaryPath = null;
        try
        {
            plaintext = ComposerRecoveryCodec.WriteSnapshot(snapshot, cancellationToken);
            key = await ReadEncryptionKeyAsync(createIfMissing: true, cancellationToken);
            nonce = RandomNumberGenerator.GetBytes(NonceSize);
            ciphertext = new byte[plaintext.Length]; tag = new byte[AuthenticationTagSize];
            using (var aesOwner = ProfileDocumentPhysicalScope<AesGcm>.Acquire(() => new AesGcm(key, AuthenticationTagSize)))
            {
                try { aesOwner.Actual.Encrypt(nonce, plaintext, ciphertext, tag, EncryptionContext); }
                catch (Exception body) { aesOwner.RecordBodyFailure(body); throw; }
            }
            envelope = ComposerRecoveryCodec.WriteEnvelope(ComposerRecoveryCodec.DocumentSchemaVersion(snapshot), EncryptionAlgorithm, nonce, ciphertext, tag, cancellationToken);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
            await ProfileDocumentPhysicalFile.WriteAllBytesAsync(temporaryPath, envelope, cancellationToken);
            RestrictFilePermissions(temporaryPath);
            File.Move(temporaryPath, path, overwrite: true);
            RestrictFilePermissions(path);
        }
        finally
        {
            foreach (var bytes in new[] { plaintext, key, nonce, ciphertext, tag, envelope })
                if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            if (temporaryPath is not null)
                try { File.Delete(temporaryPath); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    public Task ClearAsync(CancellationToken cancellationToken)
        => RunActualAttachmentProducerAsync(() => ProfileDocumentMutationOwnership.RunAsync(this, () => ClearAsyncProfileDocumentCore7(cancellationToken), cancellationToken));

    private async Task ClearAsyncProfileDocumentCore7(CancellationToken cancellationToken)
    {
        var state = await ReadStateAsync(cancellationToken);
        if (state is not null)
        {
            ComposerRecoveryCodec.ClearAttachments(state);
            throw new InvalidOperationException("Retiring draft recovery requires its expected identity and revision.");
        }
    }

    private async Task<ComposerRecoverySnapshot> DecryptAsync(
        ComposerRecoveryCodec.Envelope encrypted, CancellationToken cancellationToken)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                return await DecryptAsyncWithOwnedBuffers(encrypted, cancellationToken, buffers);
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        if (!ComposerRecoveryCodec.IsSupportedDocumentSchemaVersion(encrypted.Version) || encrypted.Algorithm != EncryptionAlgorithm)
            throw new InvalidDataException("The encrypted recovery format is unsupported.");
        byte[]? key = null, plaintext = null;
        ComposerRecoverySnapshot? snapshot = null;
        var transferred = false;
        try
        {
            key = await ReadEncryptionKeyAsync(createIfMissing: false, cancellationToken);
            plaintext = new byte[encrypted.Ciphertext.Length];
            using (var aesOwner = ProfileDocumentPhysicalScope<AesGcm>.Acquire(() => new AesGcm(key, AuthenticationTagSize)))
            {
                try { aesOwner.Actual.Decrypt(encrypted.Nonce, encrypted.Ciphertext, encrypted.Tag, plaintext, EncryptionContext); }
                catch (Exception body) { aesOwner.RecordBodyFailure(body); throw; }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var document = ComposerRecoveryCodec.ReadDocument(plaintext, cancellationToken);
            if (document.Encrypted is { } nested) { nested.Dispose(); throw new InvalidDataException("Nested recovery envelopes are unsupported."); }
            snapshot = document.Snapshot;
            if (!IsSupportedSnapshot(snapshot) || ComposerRecoveryCodec.DocumentSchemaVersion(snapshot) != encrypted.Version)
                throw new InvalidDataException("The encrypted recovery snapshot has an unsupported schema.");
            ValidatePreparedMarkers(snapshot);
            transferred = true;
            return snapshot;
        }
        catch (CryptographicException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidDataException("The recovery snapshot could not be authenticated and was preserved.", exception);
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
            if (!transferred && snapshot is not null) ComposerRecoveryCodec.ClearAttachments(snapshot);
        }
    }

    private async Task<byte[]> ReadEncryptionKeyAsync(
        bool createIfMissing,
        CancellationToken cancellationToken, ProfileDocumentBufferScope? returnedBufferOwner = null)
    {
        if (returnedBufferOwner is not null)
        {
            using var temporary = ProfileDocumentBufferScope.ReserveOptional() ??
                throw new InvalidOperationException("The actual selected key producer has no private physical custody.");
            try { return await ReadEncryptionKeyAsyncWithOwnedBuffers(createIfMissing, cancellationToken, temporary, returnedBufferOwner); }
            catch (Exception body) { temporary.RecordBodyFailure(body); returnedBufferOwner.RecordBodyFailure(body); throw; }
        }

        var encoded = await secretStore.ReadAsync(EncryptionKeyName, cancellationToken);
        if (string.IsNullOrWhiteSpace(encoded) && createIfMissing)
        {
            var generated = RandomNumberGenerator.GetBytes(EncryptionKeySize);
            try
            {
                encoded = await secretStore.GetOrCreateAsync(
                    EncryptionKeyName, Convert.ToBase64String(generated), cancellationToken);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(generated);
            }
        }

        if (string.IsNullOrWhiteSpace(encoded))
        {
            throw new InvalidDataException(
                "The composer recovery encryption key is unavailable. The recovery file was left unchanged.");
        }

        try
        {
            return DecodeExact(encoded, EncryptionKeySize, "encryption key");
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException(
                "The composer recovery encryption key is invalid. The recovery file was left unchanged.",
                exception);
        }
    }

    private static byte[] DecodeExact(string encoded, int expectedLength, string label, ProfileDocumentBufferScope? returnedBufferOwner = null)
    {
        if (returnedBufferOwner is not null)
        {
            try
            {
                if (encoded.Length != ((expectedLength + 2) / 3) * 4)
                    throw new InvalidDataException($"The composer recovery {label} has an invalid length.");
                var decoded = returnedBufferOwner.Produce(() => Convert.FromBase64String(encoded));
                if (decoded.Length == expectedLength) return decoded;
                var invalid = new InvalidDataException($"The composer recovery {label} has an invalid length.");
                returnedBufferOwner.RecordBodyFailure(invalid); returnedBufferOwner.Clear(decoded); throw invalid;
            }
            catch (Exception body) { returnedBufferOwner.RecordBodyFailure(body); throw; }
        }

        if (encoded.Length != ((expectedLength + 2) / 3) * 4)
            throw new InvalidDataException($"The composer recovery {label} has an invalid length.");
        var value = Convert.FromBase64String(encoded);
        if (value.Length == expectedLength)
        {
            return value;
        }

        CryptographicOperations.ZeroMemory(value);
        throw new InvalidDataException($"The composer recovery {label} has an invalid length.");
    }

    private static bool IsSupportedSnapshot([NotNullWhen(true)] ComposerRecoverySnapshot? snapshot) =>
        snapshot is not null &&
        ComposerRecoveryCodec.IsSupportedSchemaVersion(snapshot.SchemaVersion) &&
        (snapshot.SchemaVersion == CurrentSchemaVersion
            ? snapshot.RecipientDefaults is not null || snapshot.IsRetired && IsEmptyRetiredPayload(snapshot)
            : snapshot.RecipientDefaults is null) &&
        (snapshot.SchemaVersion != 1 || snapshot.PreparedDraft is null) &&
        (snapshot.SchemaVersion >= 3 || snapshot.PreparedScheduledSend is null) &&
        snapshot.Attachments is not null &&
        (snapshot.RecoveryId is null
            ? snapshot.Revision == 0 && !snapshot.IsRetired && snapshot.PreparedSend is null && snapshot.PreparedDraft is null &&
                snapshot.PreparedScheduledSend is null && HasRecoverableContent(snapshot)
            : !string.IsNullOrWhiteSpace(snapshot.RecoveryId) && snapshot.Revision > 0);

    private static bool HasRecoverableContent(ComposerRecoverySnapshot snapshot) =>
        snapshot.PreparedDraft is not null || snapshot.PreparedScheduledSend is not null ||
        !string.IsNullOrWhiteSpace(snapshot.To) ||
        !string.IsNullOrWhiteSpace(snapshot.Cc) ||
        !string.IsNullOrWhiteSpace(snapshot.Bcc) ||
        !string.IsNullOrWhiteSpace(snapshot.Subject) ||
        !string.IsNullOrWhiteSpace(snapshot.Body) ||
        snapshot.Attachments is { Count: > 0 };

    private static void RestrictFilePermissions(string filePath)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
    private async Task<ComposerRecoverySnapshot?> LoadCoreAsyncWithOwnedBuffers(
        CancellationToken cancellationToken, ProfileDocumentBufferScope buffers,
        bool requireAuthenticated = false)
    {
        byte[] fileContent;
        try { fileContent = await ComposerRecoveryCodec.ReadFileAsync(path, cancellationToken, buffers); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        ComposerRecoverySnapshot? snapshot = null;
        var transferred = false;
        try
        {
            var document = ReadOwnedAttachmentDocument(fileContent, cancellationToken, buffers);
            if (document.Encrypted is { } encrypted)
            {
                using (encrypted)
                {
                    try { snapshot = await DecryptAsync(encrypted, cancellationToken); }
                    catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
                }
            }
            else
            {
                snapshot = document.Snapshot;
                if (requireAuthenticated) return null;
                if (snapshot?.PreservedInput is not null)
                    throw new InvalidDataException("An unauthenticated preserved-input capability cannot be migrated.");
                if (!IsSupportedSnapshot(snapshot)) throw new InvalidDataException("The recovery snapshot has an unsupported schema.");
                // Plaintext legacy recovery has no authenticated provider origin.
                // Never launder a caller-supplied queue creation claim by
                // encrypting it during migration into the current snapshot.
                if (snapshot!.PreparedSend?.CreationIdentity is not null ||
                    snapshot.PreparedDraft?.Operation.CreationIdentity is not null ||
                    snapshot.PreparedScheduledSend?.Operation.CreationIdentity is not null)
                    throw new InvalidDataException(
                        "A plaintext recovery file contains an unverified queued account identity and was preserved for review.");
                ValidatePreparedMarkers(snapshot);
                snapshot = ComposerRecoveryAttachmentOutput.BindAlias(snapshot, snapshot with { SchemaVersion = ComposerRecoveryCodec.CanonicalPayloadSchemaVersion(snapshot) });
                await SaveCoreAsync(snapshot, cancellationToken);
            }
            transferred = true;
            return snapshot;
        }
        catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        finally
        {
            buffers.Clear(fileContent);
            if (!transferred && snapshot is not null) ComposerRecoveryCodec.ClearAttachments(snapshot);
        }
    }

    private async Task SaveCoreAsyncWithOwnedBuffers(
        ComposerRecoverySnapshot snapshot, CancellationToken cancellationToken, ProfileDocumentBufferScope buffers)
    {
        byte[]? plaintext = null, key = null, nonce = null, ciphertext = null, tag = null, envelope = null;
        string? temporaryPath = null;
        try
        {
            plaintext = ComposerRecoveryCodec.WriteSnapshot(snapshot, cancellationToken, buffers);
            key = await ReadEncryptionKeyAsync(createIfMissing: true, cancellationToken, buffers);
            nonce = buffers.Produce(() => RandomNumberGenerator.GetBytes(NonceSize));
            var plaintextLength = plaintext.Length;
            ciphertext = buffers.Produce(() => new byte[plaintextLength]); tag = buffers.Produce(() => new byte[AuthenticationTagSize]);
            using (var aesOwner = ProfileDocumentPhysicalScope<AesGcm>.Acquire(() => new AesGcm(key, AuthenticationTagSize)))
            {
                try { aesOwner.Actual.Encrypt(nonce, plaintext, ciphertext, tag, EncryptionContext); }
                catch (Exception body) { aesOwner.RecordBodyFailure(body); throw; }
            }
            envelope = ComposerRecoveryCodec.WriteEnvelope(ComposerRecoveryCodec.DocumentSchemaVersion(snapshot), EncryptionAlgorithm, nonce, ciphertext, tag, cancellationToken, buffers);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
            await ProfileDocumentPhysicalFile.WriteAllBytesAsync(temporaryPath, envelope, cancellationToken);
            RestrictFilePermissions(temporaryPath);
            File.Move(temporaryPath, path, overwrite: true);
            RestrictFilePermissions(path);
        }
        catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        finally
        {
            if (plaintext is not null) buffers.Clear(plaintext);
            if (key is not null) buffers.Clear(key);
            if (nonce is not null) buffers.Clear(nonce);
            if (ciphertext is not null) buffers.Clear(ciphertext);
            if (tag is not null) buffers.Clear(tag);
            if (envelope is not null) buffers.Clear(envelope);
            if (temporaryPath is not null)
                try { File.Delete(temporaryPath); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task<ComposerRecoverySnapshot> DecryptAsyncWithOwnedBuffers(
        ComposerRecoveryCodec.Envelope encrypted, CancellationToken cancellationToken, ProfileDocumentBufferScope buffers)
    {
        if (!ComposerRecoveryCodec.IsSupportedDocumentSchemaVersion(encrypted.Version) || encrypted.Algorithm != EncryptionAlgorithm)
            throw new InvalidDataException("The encrypted recovery format is unsupported.");
        byte[]? key = null, plaintext = null;
        ComposerRecoverySnapshot? snapshot = null;
        var transferred = false;
        try
        {
            key = await ReadEncryptionKeyAsync(createIfMissing: false, cancellationToken, buffers);
            var plaintextLength = encrypted.Ciphertext.Length;
            plaintext = buffers.Produce(() => new byte[plaintextLength]);
            using (var aesOwner = ProfileDocumentPhysicalScope<AesGcm>.Acquire(() => new AesGcm(key, AuthenticationTagSize)))
            {
                try { aesOwner.Actual.Decrypt(encrypted.Nonce, encrypted.Ciphertext, encrypted.Tag, plaintext, EncryptionContext); }
                catch (Exception body) { aesOwner.RecordBodyFailure(body); buffers.RecordBodyFailure(body); throw; }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var document = ReadOwnedAttachmentDocument(plaintext, cancellationToken, buffers);
            if (document.Encrypted is { } nested)
            {
                var invalid = new InvalidDataException("Nested recovery envelopes are unsupported.");
                buffers.RecordBodyFailure(invalid); nested.Dispose(); throw invalid;
            }
            snapshot = document.Snapshot;
            if (!IsSupportedSnapshot(snapshot) || ComposerRecoveryCodec.DocumentSchemaVersion(snapshot) != encrypted.Version)
                throw new InvalidDataException("The encrypted recovery snapshot has an unsupported schema.");
            ValidatePreparedMarkers(snapshot);
            transferred = true;
            return snapshot;
        }
        catch (CryptographicException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var classified = new InvalidDataException("The recovery snapshot could not be authenticated and was preserved.", exception);
            buffers.RecordBodyFailure(classified); throw classified;
        }
        catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        finally
        {
            if (key is not null) buffers.Clear(key);
            if (plaintext is not null) buffers.Clear(plaintext);
            if (!transferred && snapshot is not null) ComposerRecoveryCodec.ClearAttachments(snapshot);
        }
    }

    private async Task<byte[]> ReadEncryptionKeyAsyncWithOwnedBuffers(
        bool createIfMissing, CancellationToken cancellationToken, ProfileDocumentBufferScope temporary,
        ProfileDocumentBufferScope returnedBufferOwner)
    {
        var encoded = await secretStore.ReadAsync(EncryptionKeyName, cancellationToken);
        if (string.IsNullOrWhiteSpace(encoded) && createIfMissing)
        {
            var generated = temporary.Produce(() => RandomNumberGenerator.GetBytes(EncryptionKeySize));
            try
            {
                encoded = await secretStore.GetOrCreateAsync(
                    EncryptionKeyName, Convert.ToBase64String(generated), cancellationToken);
            }
            catch (Exception body) { temporary.RecordBodyFailure(body); throw; }
            finally
            {
                temporary.Clear(generated);
            }
        }

        if (string.IsNullOrWhiteSpace(encoded))
        {
            throw new InvalidDataException(
                "The composer recovery encryption key is unavailable. The recovery file was left unchanged.");
        }

        try
        {
            return DecodeExact(encoded, EncryptionKeySize, "encryption key", returnedBufferOwner);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException(
                "The composer recovery encryption key is invalid. The recovery file was left unchanged.",
                exception);
        }
    }

}
