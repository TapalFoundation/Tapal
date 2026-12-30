using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

// Constructed and retained only by the actual transferred envelope owner. This
// actor owns the actual encrypted-read gate, copied IO, temporary plaintext,
// admitted scalar/value tapes and decoder controls. No caller supplies an IO capability.
internal sealed partial class ProfileTransferRestoreInputSession
{
    private const int SlotBytes = ProfileTransferCaptureArchiveCodec.MaximumControlBytes;
    private const int IndexBytes = 32;
    private const long FixedOwnedBytes = 1024 * 1024;
    // The selected Windows private-file factory has one serial reusable peak:
    // accepted descriptor copies and path controls, separate from decoder IO.
    private const long WindowsPrivateFileHelperBytes = 3L * 1024 * 1024;
    private static readonly AsyncLocal<ProfileTransferRestoreInputSession?> current = new();
    // Retain actual enclosing input frames. The trusted source-data callback
    // may run another input; its ancestor must still reject self-close/join.
    private ProfileTransferRestoreInputSession? parentInputFrame;
    private readonly ProfileTransferRestoreEnvelopeOwner owner;
    private readonly ProfileTransferValidatedEnvelope source;
    private readonly ProfileTransferRestoreInputBudget budget;
    private readonly ProfileTransferManifest manifest;
    private readonly long initialMemory;
    private Task<ProfileTransferRestoreInputSummary>? producer;
    private Task<ProfileTransferValidatedPayload>? actualExtraction;
    private Task? resourcesClose;
    private readonly TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool readGateHeld, retired, fileFactoryAttempted, fileFactoryReturned;
    private long diskUsed, transientMemory;
    private int currentItem = -1, observationItem = -1;
    private int[]? sortedItems, firstChunk;
    private long[]? encryptedPositions;
    private byte[]? itemKinds, families, control, tapeControl, groupControl, targetControl, indexControl,
        indexLeft, indexRight, ioBuffer, packControl, packChunk;
    private PrivateFile? groupsFile, targetsFile, indexA, indexB;
    private ProfileTransferValidatedPayload? payload;
    private ProfileTransferValidatedPayload.RestoreCopiedRead? payloadRead;
    private FileStream? partialStage;
    private ProfileTransferEnvelopeCodec.Buffers? extractionBuffers;
    private AesGcm? extractionAes;
    private IncrementalHash? extractionHash, recordHash;
    private bool aesAttempted, aesReturned, hashAttempted, hashReturned, recordHashAttempted, recordHashReturned;
    private Task? extractionControlsClose;
    private ProfileTransferCaptureArchiveCodec.Reader? observationReader;
    private RuleContinuitySourceArchiveSet? legacy;
    private byte[]? legacyBytes;
    private long groups, targets, targetIndexCount, packRecords, soundTargets;
    private ProfileTransferCaptureSummary? observationSummary;
    private ProfileTransferRestoreInputHold holds = ProfileTransferRestoreInputHold.WholeConfiguredCoverageNotEstablished;
    internal Exception? FirstBodyFailure { get; private set; }
    internal Exception? FirstRetirementFailure { get; private set; }
    internal bool PhysicalRetirementConfirmed => retired && FirstRetirementFailure is null;
    internal bool ActualProducerSucceeded => producer is { IsCompletedSuccessfully: true };

    internal static long Preflight(ProfileTransferRestoreEnvelopeOwner owner,
        ProfileTransferValidatedEnvelope source, ProfileTransferRestoreInputBudget budget, bool retainedValidation = false)
    {
        var actual = source.BorrowActualRestoreManifest(owner);
        // Existing held input: two64-character UTF16 strings, fixed item
        // scalars, two member references, manifest backing capacity<2n+4,
        // original producer backing n and claimed bool n. Include these along
        // with the new two-int/two-long/byte indexes (including SQL table
        // slots); source custody is not free.
        var perItem = checked(2L * 64 * sizeof(char) + 2L * sizeof(int) + sizeof(long) +
            5L * IntPtr.Size + sizeof(bool) + 2L * sizeof(int) + sizeof(long) + sizeof(byte) + sizeof(long));
        var selectedWindows = OperatingSystem.IsWindows();
        var charge = checked(FixedOwnedBytes + HistoryInitialOwnedBytes(actual,budget) + RulesInitialOwnedBytes(actual.Items.Count) + SqlRelationOwnedBytes + PeerMembershipOwnedBytes + TaskInitialOwnedBytes() + PhotoFixedOwnedBytes + DocumentInitialOwnedBytes + ComposerInitialOwnedBytes +
            actual.Items.Count * checked(perItem + 2L * sizeof(long) + 2L * sizeof(byte) + 4L * sizeof(long)) +
            (selectedWindows ? WindowsPrivateFileHelperBytes : 0) + RetainedConsumptionCharge(actual.Items.Count, retainedValidation));
        // Fifteen coexisting files: encrypted input, thirteen scalar/value
        // tapes (including distinct Rules correspondence), and one plaintext
        // payload. Windows additionally holds the selected helper identity token.
        var knownDescriptorPeak = selectedWindows ? 16 : 15;
        if (budget.MaximumOwnedMemoryBytes < charge || budget.MaximumPrivateStagingBytes <
            source.BorrowActualRestoreEncryptedLength(owner) || budget.MaximumOpenDescriptors < knownDescriptorPeak)
            throw new InvalidOperationException("The explicit typed-input capacity policy cannot admit the owned controls/indexes/staging overlap.");
        return charge;
    }
    internal ProfileTransferRestoreInputSession(ProfileTransferRestoreEnvelopeOwner owner,
        ProfileTransferValidatedEnvelope source, ProfileTransferRestoreInputBudget budget, long charge, bool retainedValidation = false)
    {
        this.owner = owner; this.source = source; this.budget = budget; initialMemory = charge;
        retainValidation = retainedValidation;
        if (retainedValidation) consumptionGate = new(); // Its controls/bitmap credit was admitted before this factory.
        manifest = source.BorrowActualRestoreManifest(owner); diskUsed = source.BorrowActualRestoreEncryptedLength(owner);
    }
    internal static void RequireNotCurrent(ProfileTransferRestoreEnvelopeOwner owner)
    {
        for (var actual = current.Value; actual is not null; actual = actual.parentInputFrame)
            if (ReferenceEquals(actual.owner, owner))
                throw new InvalidOperationException("An actual typed-input producer or its source-data borrower cannot join its own retirement.");
    }
    internal Task<ProfileTransferRestoreInputSummary> Start(CancellationToken token)
    {
        producer = RunAsync(token); // runner waits the preheld barrier
        start.TrySetResult(); return producer;
    }
    internal async Task JoinProducerAsync()
    { if (producer is { } actual) try { await actual.ConfigureAwait(false); } catch (Exception) { } }
    internal async Task RetireAsync()
    {
        RequireNotCurrent(owner);
        await JoinProducerAsync().ConfigureAwait(false);
        if (retainValidation)
        {
            await JoinOwnedConsumptionBeforeRetirementAsync().ConfigureAwait(false);
            // Failed borrower/frame retirement keeps the actual retained tapes,
            // read gate and original source/key. Never turn a cached B into success.
            if (FirstRetirementFailure is { } b) ExceptionDispatchInfo.Capture(b).Throw();
        }
        await CloseResourcesAsync().ConfigureAwait(false);
    }
    private void Body(Exception error) { if (!ReferenceEquals(error, FirstRetirementFailure)) FirstBodyFailure ??= error; }
    private void Retirement(Exception error) => FirstRetirementFailure ??= error;
    private static InvalidDataException Invalid() => new("The retained transfer input has incompatible or incomplete portable relations.");
    private void AdmitMemory(long extra)
    {
        if (extra < 0 || checked(initialMemory + transientMemory + extra) > budget.MaximumOwnedMemoryBytes)
            throw new InvalidOperationException("The explicit owned input-memory allowance is exhausted.");
        transientMemory = checked(transientMemory + extra);
    }
    private void AdmitDisk(long bytes)
    {
        if (bytes < 0 || checked(diskUsed + bytes) > budget.MaximumPrivateStagingBytes)
            throw new InvalidOperationException("The explicit simultaneous private input-staging allowance is exhausted.");
        diskUsed = checked(diskUsed + bytes);
    }
    internal void NoteOriginalReadGateHeld() => readGateHeld = true;
    private async Task<ProfileTransferRestoreInputSummary> RunAsync(CancellationToken token)
    {
        await start.Task.ConfigureAwait(false); var prior = current.Value;
        ProfileTransferRestoreInputSummary? result = null;
        try
        {
            parentInputFrame = prior; current.Value = this; photoValidationToken = token;
            await source.BeginActualTypedReadAsync(owner, this).ConfigureAwait(false);
            AllocateControls(); source.ConfigureActualTypedOffsets(owner, this, encryptedPositions!, firstChunk!);
            groupsFile = new(this); targetsFile = new(this); indexA = new(this); indexB = new(this);
            groupsFile.Open(); targetsFile.Open(); indexA.Open(); indexB.Open();
            sqlFactsFile = new(this); sqlFactsFile.Open();
            sqlRelationsFile = new(this); sqlValuesFile = new(this);
            sqlRelationsFile.Open(); sqlValuesFile.Open();
            photoContentsFile = new(this); photoRecordsFile = new(this);
            photoContentsFile.Open(); photoRecordsFile.Open();
            documentOccurrencesFile = new(this); documentIndexesFile = new(this);
            documentOccurrencesFile.Open(); documentIndexesFile.Open();
            OpenTaskCreationRelations(); OpenRulesRelations();
            var observation = -1;
            for (var i = 0; i < manifest.Items.Count; i++)
                if (manifest.Items[i].Kind == ProfileTransferPayloadKind.SourceSnapshotObservations)
                { if (observation >= 0) throw Invalid(); observation = i; }
            if (observation < 0) throw Invalid();
            observationItem = observation;
            await ExtractAsync(observation).ConfigureAwait(false);
            var format = await ReadObservationsAsync(token).ConfigureAwait(false);
            await CloseCurrentPayloadAsync().ConfigureAwait(false);
            if (format != ProfileTransferRestoreObservationFormat.LegacyTraf1)
            {
                await ValidateSqlObservationRosterAsync(token).ConfigureAwait(false);
                await ValidateTaskObservationRosterAsync().ConfigureAwait(false);
                await SortTargetsAsync(token).ConfigureAwait(false);
                await ValidateReferencedItemsAsync(observation, token).ConfigureAwait(false);
                await ValidateSqlRelationMembershipAsync(token).ConfigureAwait(false);
                await ValidateRulesMembershipAsync(token).ConfigureAwait(false);
                await ValidateTaskCreationRelationsAsync(token).ConfigureAwait(false);
                await ValidateDocumentsAsync(token).ConfigureAwait(false);
                await FinishCurrentPhotoGraphsAsync(token).ConfigureAwait(false);
            }
            result = new(format, manifest.Items[observation].PayloadSchemaVersion,
                observationSummary?.TotalRecords ?? 0, manifest.Items.Count, packRecords, soundTargets,
                true, format != ProfileTransferRestoreObservationFormat.LegacyTraf1,
                format != ProfileTransferRestoreObservationFormat.LegacyTraf1, holds)
            {
                ActualRulesItemsValidated = rulesItemsValidated,
                ActualRulesEpisodeTargetsValidated = rulesEpisodesValidated,
                ActualRulesCoordinatesValidated = rulesCoordinatesValidated,
                RulesEpisodeCoordinateBindingsComplete = (format is ProfileTransferRestoreObservationFormat.Tpca4 or ProfileTransferRestoreObservationFormat.Tpca5 or ProfileTransferRestoreObservationFormat.Tpca6 or ProfileTransferRestoreObservationFormat.Tpca7 or ProfileTransferRestoreObservationFormat.Tpca8) && rulesBindingsComplete,
                ActualTaskContainersValidated = taskContainersValidated,
                ActualTaskRowsValidated = taskRowsValidated,
                TaskContainerBindingsComplete = format != ProfileTransferRestoreObservationFormat.LegacyTraf1 && taskBindingsComplete,
                ActualTaskCreationRelationsValidated = taskCreationRelationsValidated,
                TaskCreationFieldCorrespondenceComplete = format != ProfileTransferRestoreObservationFormat.LegacyTraf1 &&
                    taskBindingsComplete && taskCreationBindingsComplete,
                ActualTpstTablesValidated = sqlTablesValidated,
                ActualTpstRowsValidated = sqlRowsValidated,
                TpstTableBindingsComplete = format != ProfileTransferRestoreObservationFormat.LegacyTraf1 && sqlBindingsComplete,
                ActualSqlPortableRelationsValidated = sqlValidatedRelations,
                ActualSqlParentEdgesValidated = sqlValidatedEdges,
                SqlPortableWitnessMembershipComplete = format != ProfileTransferRestoreObservationFormat.LegacyTraf1 && sqlBindingsComplete && sqlPortableRelationsComplete,
                ActualPeerMembershipWitnessesValidated = peerWitnessesValidated,
                PeerMembershipEvidenceComplete = (format is ProfileTransferRestoreObservationFormat.Tpca5 or ProfileTransferRestoreObservationFormat.Tpca6 or ProfileTransferRestoreObservationFormat.Tpca7 or ProfileTransferRestoreObservationFormat.Tpca8) &&
                    sqlBindingsComplete && peerMembershipComplete,
                ActualPhotoSyntaxRecordsValidated = photoSyntaxRecords,
                ActualPhotoMaterialBindingsValidated = photoMaterialBindings,
                PhotoSelfMaterialBindingsComplete = format != ProfileTransferRestoreObservationFormat.LegacyTraf1 && photoBindingsComplete,
                ActualComposerArchivesValidated = composerArchivesValidated,
                ActualComposerDocumentFactsValidated = composerFactsValidated,
                ComposerPortableBindingsComplete = format != ProfileTransferRestoreObservationFormat.LegacyTraf1 && composerBindingsComplete,
                ActualDocumentArchivesValidated = documentsValidated,
                ActualDocumentSoundRelationsValidated = documentSoundRelationsValidated,
                ActualDocumentLocalModelReferencesValidated = documentLocalModelReferencesValidated,
                DocumentLocalModelReferenceBindingsComplete = format != ProfileTransferRestoreObservationFormat.LegacyTraf1 &&
                    documentLocalModelBindingsComplete,
                DocumentArchiveBindingsComplete = format != ProfileTransferRestoreObservationFormat.LegacyTraf1 && documentBindingsComplete,
                DocumentSoundLeafBindingsComplete = (format is ProfileTransferRestoreObservationFormat.Tpca3 or ProfileTransferRestoreObservationFormat.Tpca4 or ProfileTransferRestoreObservationFormat.Tpca5 or ProfileTransferRestoreObservationFormat.Tpca6 or ProfileTransferRestoreObservationFormat.Tpca7 or ProfileTransferRestoreObservationFormat.Tpca8) && documentBindingsComplete && documentSoundBindingsComplete,
            };
            if (retainValidation)
            {
                // Legacy-only validation does not authenticate every declared
                // carrier. Only the genuine original claim roster can prove
                // those source operations actually ran; the inert result cannot.
                source.RequireAllActualTypedClaims(owner, this);
                retainedSummary = result;
            }
        }
        catch (Exception error) { Body(error); }
        finally
        {
            try
            {
                if (retainValidation && result is not null && FirstBodyFailure is null)
                    await SettleRetainedValidationBorrowersAsync().ConfigureAwait(false);
                else await CloseResourcesAsync().ConfigureAwait(false);
            }
            catch (Exception error) { Retirement(error); }
            try { current.Value = prior; parentInputFrame = null; prior = null; } catch (Exception error) { Retirement(error); }
        }
        if (FirstBodyFailure is { } a) ExceptionDispatchInfo.Capture(a).Throw();
        if (FirstRetirementFailure is { } b) ExceptionDispatchInfo.Capture(b).Throw();
        return result ?? throw Invalid();
    }
    private void AllocateControls()
    {
        var count = manifest.Items.Count;
        AllocateRetainedConsumptionControls(count);
        sortedItems = new int[count]; firstChunk = new int[count]; encryptedPositions = new long[count];
        itemKinds = new byte[count]; families = new byte[ProfileTransferCaptureArchiveCodec.MaximumSources];
        AllocateSqlControls(count); AllocateSqlRelationControls(); AllocatePeerMembershipControls();
        AllocateTaskControls(); AllocatePhotoControls(count); AllocateDocumentControls(); AllocateRulesControls(count); AllocateHistoryControls();
        control = new byte[SlotBytes]; tapeControl = new byte[SlotBytes]; groupControl = new byte[SlotBytes]; targetControl = new byte[SlotBytes];
        indexControl = new byte[IndexBytes]; indexLeft = new byte[IndexBytes]; indexRight = new byte[IndexBytes];
        ioBuffer = new byte[ProfileTransferEnvelopeLimits.PlaintextChunkBytes];
        packControl = new byte[ProfileTransferAssetPackCodec.ControlBytes]; packChunk = new byte[ProfileTransferAssetPackCodec.ChunkBytes];
        for (var i = 0; i < count; i++) sortedItems[i] = i;
        // Sort only admitted integer slots; strings remain the actual manifest's
        // existing immutable members, with no per-reference manifest rescan.
        Array.Sort(sortedItems, (a, b) => StringComparer.Ordinal.Compare(manifest.Items[a].ItemId, manifest.Items[b].ItemId));
    }
    private int ManifestIndex(string id)
    {
        var slots = sortedItems ?? throw Invalid(); var lo = 0; var hi = slots.Length - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) / 2); var cmp = StringComparer.Ordinal.Compare(manifest.Items[slots[mid]].ItemId, id);
            if (cmp == 0) return slots[mid]; if (cmp < 0) lo = mid + 1; else hi = mid - 1;
        }
        throw Invalid();
    }
    internal void RequireExtraction(ProfileTransferManifest actual, int index)
    {
        owner.RequireExactTypedInput(this);
        if (!ReferenceEquals(actual, manifest) || index != currentItem || extractionBuffers is not null ||
            extractionAes is not null || extractionHash is not null || payload is not null || partialStage is not null) throw Invalid();
    }
    internal void RequireIndexStorage(long[] positions, int[] chunks)
    { if (!ReferenceEquals(positions, encryptedPositions) || !ReferenceEquals(chunks, firstChunk) || positions.Length != manifest.Items.Count || chunks.Length != manifest.Items.Count) throw Invalid(); }
    internal (long Position, int FirstChunk) ExtractionPosition(int index)
    { if (index != currentItem) throw Invalid(); return (encryptedPositions![index], firstChunk![index]); }
    private async Task ExtractAsync(int index)
    {
        if (payload is not null || partialStage is not null || payloadRead is not null) throw Invalid();
        AdmitDisk(manifest.Items[index].PlaintextLength); currentItem = index;
        fileFactoryAttempted = fileFactoryReturned = aesAttempted = aesReturned = hashAttempted = hashReturned = false;
        extractionControlsClose = null;
        var launch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        actualExtraction = ExtractAfterAdmissionAsync(launch.Task, index);
        launch.TrySetResult();
        var known = await actualExtraction.ConfigureAwait(false);
        if (!ReferenceEquals(payload, known) || !ReferenceEquals(known.Item, manifest.Items[index])) throw Invalid();
        payloadRead = known.IssueActualRestoreCopiedRead(this, ioBuffer!);
    }
    private async Task<ProfileTransferValidatedPayload> ExtractAfterAdmissionAsync(Task start, int index)
    {
        await start.ConfigureAwait(false);
        return retainValidation && retainedValidationBorrowersSettled
            ? await source.ExtractActualConsumptionItemAsync(owner, this, index).ConfigureAwait(false)
            : await source.ExtractActualTypedItemAsync(owner, this, index).ConfigureAwait(false);
    }
    internal ProfileTransferEnvelopeCodec.Buffers CreateExtractionBuffers()
    { extractionBuffers = new(); return extractionBuffers; }
    internal FileStream CreateExtractionStage()
    {
        fileFactoryAttempted = true;
        partialStage = ProfileTransferEnvelopeWire.CreatePrivateStage(); fileFactoryReturned = true; return partialStage;
    }
    internal AesGcm CreateExtractionAes(byte[] actualKey)
    { aesAttempted = true; extractionAes = new(actualKey, ProfileTransferEnvelopeWire.TagBytes); aesReturned = true; return extractionAes; }
    internal IncrementalHash CreateExtractionHash()
    { hashAttempted = true; extractionHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); hashReturned = true; return extractionHash; }
    internal void AdoptExtractionPayload(ProfileTransferValidatedPayload actual)
    {
        if (payload is not null || partialStage is null) throw Invalid();
        payload = actual; actual.BindActualRestoreStage(this, partialStage); partialStage = null;
    }
    internal Task RetireExtractionControlsAsync() => extractionControlsClose ??= RetireExtractionControlsActualAsync();
    private Task RetireExtractionControlsActualAsync()
    {
        try
        {
            if (fileFactoryAttempted && !fileFactoryReturned || aesAttempted && !aesReturned || hashAttempted && !hashReturned)
                throw new IOException("A typed-input stage/crypto factory did not return its actual owner; retirement is unconfirmed.");
            extractionHash?.Dispose(); extractionHash = null;
            extractionAes?.Dispose(); extractionAes = null;
            extractionBuffers?.Dispose(); extractionBuffers = null;
            return Task.CompletedTask;
        }
        catch (Exception error) { Retirement(error); return Task.FromException(error); }
    }
    private IncrementalHash ActualRecordHash()
    {
        if (recordHash is { } known) return known;
        recordHashAttempted = true;
        recordHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); recordHashReturned = true;
        return recordHash;
    }
    internal void RequirePayload(ProfileTransferValidatedPayload exact)
    { owner.RequireExactTypedInput(this); if (!ReferenceEquals(payload, exact)) throw Invalid(); }
    private async Task JoinActualCopiedReadAsync(ProfileTransferValidatedPayload.RestoreCopiedRead read)
    {
        try { await read.JoinBorrowedMemoryAsync().ConfigureAwait(false); }
        catch (Exception error) { Retirement(error); throw; }
    }
    private async Task CloseObservationReaderAsync(ProfileTransferCaptureArchiveCodec.Reader reader)
    {
        try { await reader.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { Retirement(error); throw; }
    }
    private async Task CloseCurrentPayloadAsync()
    {
        // Both ordinary and retained validation tails use this actual copied
        // payload close. Uncertain Rules decoder/borrow B must retain its exact
        // model/input/plaintext before either path can retire that payload.
        await RetireRulesProjectionAsync().ConfigureAwait(false);
        await RetireComposerProjectionAsync().ConfigureAwait(false);
        if (payload is not { } actual) return;
        if (payloadRead is { } read) await JoinActualCopiedReadAsync(read).ConfigureAwait(false);
        Exception? error = null;
        try { await actual.DisposeAsync().ConfigureAwait(false); } catch (Exception failure) { error = failure; }
        if (!actual.ActualRestoreStageRetirementConfirmed)
        { Retirement(error ?? new IOException("The typed plaintext descriptor retirement is unconfirmed.")); throw FirstRetirementFailure!; }
        payloadRead = null; payload = null; diskUsed = checked(diskUsed - manifest.Items[currentItem].PlaintextLength); currentItem = -1;
        if (error is not null) Body(error);
    }
    private Task CloseResourcesAsync() => resourcesClose ??= CloseResourcesActualAsync();
    private async Task CloseResourcesActualAsync()
    {
        Exception? first = null;
        if (actualExtraction is { } extraction)
            try { await extraction.ConfigureAwait(false); } catch (Exception error) { Body(error); }
        try { if (observationReader is { } reader) await reader.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; Retirement(error); }
        try { await RetireExtractionControlsAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; Retirement(error); }
        try { await RetireSqlProjectionAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; Retirement(error); }
        try { await RetireTaskProjectionAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; Retirement(error); }
        try { await RetirePhotoProjectionAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; Retirement(error); }
        try { await RetireDocumentProjectionAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; Retirement(error); }
        try { await CloseCurrentPayloadAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; Retirement(error); }
        if (partialStage is { } incomplete)
        {
            try { await incomplete.DisposeAsync().ConfigureAwait(false); partialStage = null; }
            catch (Exception error) { first ??= error; Retirement(error); }
        }
        foreach (var file in new[] { groupsFile, targetsFile, indexA, indexB, sqlFactsFile, sqlRelationsFile, sqlValuesFile,
            photoContentsFile, photoRecordsFile, documentOccurrencesFile, documentIndexesFile, taskCreationFile, rulesFile })
            if (file is not null) try { await file.CloseAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; Retirement(error); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        if (legacy is { } set) { RuleContinuityWholeMarkerCodec.RetireSourceArchiveBuffers(set); legacy = null; }
        if (recordHashAttempted && !recordHashReturned)
        { var unknown = new IOException("The actual pack hash factory did not return its owner; retirement is unconfirmed."); Retirement(unknown); throw unknown; }
        try { recordHash?.Dispose(); recordHash = null; }
        catch (Exception error) { Retirement(error); throw; }
        foreach (var bytes in new[] { control, tapeControl, groupControl, targetControl, indexControl, indexLeft,
            indexRight, ioBuffer, packControl, packChunk, families, itemKinds, legacyBytes })
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        if (sortedItems is not null) Array.Clear(sortedItems);
        if (firstChunk is not null) Array.Clear(firstChunk);
        if (encryptedPositions is not null) Array.Clear(encryptedPositions);
        control = tapeControl = groupControl = targetControl = indexControl = indexLeft = indexRight = ioBuffer = packControl = packChunk = families = itemKinds = legacyBytes = null;
        sortedItems = firstChunk = null; encryptedPositions = null; observationReader = null;
        RetireSqlControls(); RetireSqlRelationControls(); RetirePeerMembershipControls();
        RetireTaskControls(); RetirePhotoControls(); RetireDocumentControls(); RetireRulesControls();
        RetireRetainedConsumptionControls(); RetireHistoryControls();
        groupsFile = targetsFile = indexA = indexB = null;
        if (readGateHeld) { source.ReleaseActualTypedRead(owner, this); readGateHeld = false; }
        retired = true;
    }

    private sealed class PrivateFile(ProfileTransferRestoreInputSession owner)
    {
        private FileStream? stream; private bool attempted, returned; private Task? io, close; private long charged;
        internal void Open()
        { attempted = true; stream = ProfileTransferEnvelopeWire.CreatePrivateStage(); returned = true; }
        internal async Task WriteAsync(long position, ReadOnlyMemory<byte> bytes)
        {
            var end = checked(position + bytes.Length);
            if (end > charged) { owner.AdmitDisk(end - charged); charged = end; }
            var actual = stream ?? throw Invalid(); actual.Position = position;
            io = actual.WriteAsync(bytes, CancellationToken.None).AsTask(); await io.ConfigureAwait(false);
        }
        internal async Task ReadAsync(long position, Memory<byte> bytes)
        {
            var actual = stream ?? throw Invalid(); if (position < 0 || checked(position + bytes.Length) > charged) throw Invalid();
            actual.Position = position; var offset = 0;
            while (offset < bytes.Length)
            { var read = actual.ReadAsync(bytes[offset..], CancellationToken.None).AsTask(); io = read;
              var n = await read.ConfigureAwait(false); if (n <= 0) throw Invalid(); offset += n; }
        }
        internal Task CloseAsync() => close ??= CloseActualAsync();
        private async Task CloseActualAsync()
        {
            if (io is { } actual) try { await actual.ConfigureAwait(false); } catch (Exception) { /* settled body A */ }
            if (attempted && !returned) throw new IOException("The private scalar-tape factory did not return a descriptor; retirement is unconfirmed.");
            if (stream is { } held) { await held.DisposeAsync().ConfigureAwait(false); stream = null; }
            owner.diskUsed = checked(owner.diskUsed - charged); charged = 0;
        }
    }
}
