using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store.Blob;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private readonly SemaphoreSlim selectedStagingAdmission = new(1, 1);
    private readonly object selectedStagingGate = new();
    private SelectedStagingWriter? selectedStagingWriter;
    internal long RestoreStagingReceiverCharge(ProfileTransferRestoreInputSession.PeerImportPlan plan)
    {
        var q = 0;
        for (var item = 0; item < plan.ManifestCount; item++) if (plan.Entry(item).Quarantine) q++;
        var total = checked(q + plan.MailAssets.Count);
        if (total > ProfileTransferRestoreInputSession.MaximumMailAssetWriterSlots) throw InvalidPeerRestore();
        // Existing key/AES/native controls cover every actual writer. Separate
        // record references and fresh attachment identities are retained until
        // the encompassing Main/native close, including failed admissions.
        return checked(blobStore.RestoreStagingReceiverCharge(total, plan.ManifestCount) +
            256L + (plan.HasMailAssets ? 1024L + plan.MailAssets.Count * 32L + plan.MailAssetUses.Count * 192L : 0));
    }
    internal string RestoreStagingKeyConfiguration => blobStore.RestoreStagingKeyConfiguration;

    private async Task<AttachmentMetadata?> SaveSelectedStagingAsync(string messageId, string? fileName,
        string? contentType, Stream content, CancellationToken token)
    {
        // No arbitrary/native Stream strategy is retroactively adopted. Default
        // saves retain their old body; the configured route refuses before input,
        // policy2 admission, key, directory, file or publication effects.
        if (content.GetType() != typeof(MemoryStream))
            throw new NotSupportedException("The selected staged writer requires its actual memory input; other input strategies are not integrated.");
        ProfileManagedBlobStagingWrite.RequireSupportedBackend();
        lock (selectedStagingGate)
            if (selectedStagingWriter is { RetirementFailure: not null }) throw new IOException("The prior actual staged writer physical retirement is held.");
        await selectedStagingAdmission.WaitAsync(token).ConfigureAwait(false);
        SelectedStagingWriter? owner = null; Exception? first = null; AttachmentMetadata? result = null; bool retired = false;
        try
        {
            owner = new(this, messageId, fileName, contentType, (MemoryStream)content);
            lock (selectedStagingGate)
            {
                if (selectedStagingWriter is not null) throw new IOException("The actual selected writer is already retained.");
                selectedStagingWriter = owner; // Concrete memory shell before any lower factory.
            }
            owner.PrepareMemoryChildren();
            result = await owner.RunAsync(token).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; owner?.RecordBody(error); }
        if (owner is not null)
        {
            try { await owner.DisposeAsync().ConfigureAwait(false); retired = true; }
            catch (Exception error) { first ??= error; owner.RecordRetirement(error); }
            // The lower lifecycle is never joined by its physical child. Native
            // B retains the actual lease and writer, regardless of known result.
            if (retired)
                try { await owner.RetireLowerLeaseAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; owner.RecordRetirement(error); retired = false; }
        }
        else retired = true; // No actual shell/output was produced.
        if (retired)
        {
            lock (selectedStagingGate) if (ReferenceEquals(selectedStagingWriter, owner)) selectedStagingWriter = null;
            selectedStagingAdmission.Release();
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result;
    }

    // Concrete private issuer, not an externally supplied producer, status DTO
    // or public metadata claim. The Store retains failed ownership indefinitely.
    internal sealed class SelectedStagingWriter : IAsyncDisposable
    {
        private readonly SqliteLocalMailStore store;
        private readonly string messageId, operationId = Guid.NewGuid().ToString("N"), publicationToken = Guid.NewGuid().ToString("N");
        private readonly string? fileName, contentType;
        private readonly MemoryStream? input;
        private readonly OwnedRuleSupportedRestoreTargetLease.RestoreStagingSet? restoreSet;
        private readonly int restoreSlot;
        private ProfileTransferRestoreInputSession.OwnedConsumptionItem? restoreInput;
        private ProfileTransferRestoreInputSession.OwnedConsumptionRecord? restoreRecord;
        private Task<AuthenticatedBlobWriteResult>? restoreCapture;
        private Task? restorePublish;
        private SupportedRestoreMailAssetOutcomeResource.LivePublicationCell? restoreLivePublication;
        private Task? restoreInputJoin;
        private long restoreKeyRemaining = PlatformHistoricalKeyInputBudget.RestoreReceiverAllowance;
        private readonly object gate = new();
        private static readonly AsyncLocal<Frame?> current = new();
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task closeRunner;
        private Task<AttachmentMetadata?>? producer;
        private Task? bodyProducer, lowerClose;
        private Task<ProfileOwnedDatabaseLease>? leaseProducer;
        private ProfileOwnedDatabaseLease? lease;
        private SqliteConnection? connection;
        private SqliteTransaction? transaction;
        private AttachmentBlobStore.StagingPublication? blob;
        private ProfilePhysicalResourceLoan? outer;
        private string? accountId, folderId, preparedAt, requestSha, witnessSha, stageKey, finalKey, attemptToken;
        private AttachmentMetadata? attachment;
        private Exception? bodyFailure, retirementFailure;
        internal Exception? RetirementFailure => retirementFailure;

        internal SelectedStagingWriter(SqliteLocalMailStore store, string messageId, string? fileName,
            string? contentType, MemoryStream input)
        {
            this.store = store; this.messageId = messageId; this.fileName = fileName; this.contentType = contentType; this.input = input;
            closeRunner = CloseActualAsync();
        }
        internal SelectedStagingWriter(SqliteLocalMailStore store,
            OwnedRuleSupportedRestoreTargetLease.RestoreStagingSet exactSet, int slot,
            ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed)
        {
            this.store = store; restoreSet = exactSet; restoreSlot = slot; restoreInput = borrowed;
            messageId = string.Empty; publicationToken = exactSet.PublicationToken(slot);
            closeRunner = CloseActualAsync();
        }
        internal SelectedStagingWriter(SqliteLocalMailStore store,
            OwnedRuleSupportedRestoreTargetLease.RestoreStagingSet exactSet, int slot,
            ProfileTransferRestoreInputSession.OwnedConsumptionRecord borrowed)
        {
            this.store = store; restoreSet = exactSet; restoreSlot = slot; restoreRecord = borrowed;
            messageId = string.Empty; publicationToken = exactSet.PublicationToken(slot);
            closeRunner = CloseActualAsync();
        }
        internal bool IsRestore => restoreSet is not null;
        internal string RestoreFinalKey => finalKey ?? throw Held();
        internal string RestoreStageKey => stageKey ?? throw Held();
        internal string RestorePublicationToken => publicationToken;
        internal string RestoreKeyConfiguration => blob?.KeyConfiguration ?? throw Held();
        internal AuthenticatedBlobWriteResult RestoreContent => blob?.KnownContent ?? throw Held();
        internal bool RestorePublished => blob?.KnownPublished == true;
        internal ProfileManagedBlobStagingWrite RestoreNativePublisher=>blob?.Native??throw Held();
        internal void BindRestoreLivePublication(SupportedRestoreMailAssetOutcomeResource.LivePublicationCell exactCell)
        {
            RequireIssued();restoreSet?.RequireActiveWriter(this,store,restoreSlot);
            if(restoreSet is null || blob is null || restoreCapture is not null || restorePublish is not null ||
                restoreLivePublication is not null)throw Held();
            exactCell.BindActualPublisher(this,blob.Native);restoreLivePublication=exactCell;
        }
        internal string RestoreNativeObservation()
        {
            RequireIssued(); restoreSet?.RequireActiveWriter(this, store, restoreSlot);
            if (blob is null || !blob.KnownPublished) throw Held();
            Span<byte> observation = stackalloc byte[48]; Span<byte> digest = stackalloc byte[32];
            blob.Native.CopyKnownPublicationObservation(observation);
            SHA256.HashData(observation, digest); return Convert.ToHexStringLower(digest);
        }
        internal void PrepareRestoreChildren()
        {
            RequireIssued(); if (restoreSet is null || (restoreInput is null) == (restoreRecord is null)) throw Held();
            stageKey = restoreSet.PlannedStageKey(restoreSlot);
            finalKey = restoreSet.PlannedFinalKey(restoreSlot);
            blob = store.blobStore.ReserveRestoreStagingPublication(this, stageKey[9..], finalKey);
        }
        internal void ReserveRestoreKeyOwnership(long bytes, int references)
        {
            if (restoreSet is null || bytes < 0 || references < 0) throw Held();
            restoreSet.RequireWriterOwned(this, store, restoreSlot);
            var amount = checked(bytes + (long)references * IntPtr.Size);
            lock (gate)
            { if (amount > restoreKeyRemaining || closeStart.Task.IsCompleted) throw Held();
                restoreKeyRemaining = checked(restoreKeyRemaining - amount); }
        }
        internal Task<int> ReadRestoreCopiedInputAsync(Memory<byte> destination, CancellationToken token)
        {
            RequireActive();
            // The original item admits/retains/joins its copied receiver. There
            // is no Stream conversion, payload reset or independent source loan.
            if (restoreRecord is { } record) return record.ReadCopiedAsync(destination, token);
            return (restoreInput ?? throw Held()).ReadCopiedAsync(destination, token);
        }
        internal Task<AuthenticatedBlobWriteResult> CaptureRestoreAsync(CancellationToken token)
        {
            RequireNotCurrent(); RequireIssued();
            if (restoreSet is null || blob is null || (restoreInput is null) == (restoreRecord is null) || restoreCapture is not null) throw Held();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var frame = new Frame(this, current.Value);
            var actual = CaptureRestoreActualAsync(frame, start.Task, token);
            restoreCapture = actual; frame.Actual = actual; start.TrySetResult(); return actual;
        }
        private async Task<AuthenticatedBlobWriteResult> CaptureRestoreActualAsync(Frame frame, Task start, CancellationToken token)
        {
            Exception? first = null; AuthenticatedBlobWriteResult? result = null;
            try
            {
                await start.ConfigureAwait(false); frame.Live = true; current.Value = frame;
                RequireActive(); result = await blob!.CaptureAsync(token).ConfigureAwait(false);
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                // Join the original item's actual copied read AND borrowed
                // destination retirement before this callback can advance.
                // A failed memory join retains its exact source alias/debt.
                try { await SettleRestoreCopiedInputAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                try { current.Value = frame.Parent; } catch (Exception error) { first ??= error; RecordRetirement(error); }
                frame.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result ?? throw Held();
        }
        internal async Task SettleRestoreCopiedInputAsync()
        {
            Task joined;
            lock (gate)
            {
                if (restoreSet is null || restoreInput is null && restoreRecord is null) return;
                joined = restoreInputJoin ??= restoreRecord is { } record ? record.JoinCopiedReadsAsync() : restoreInput!.JoinCopiedReadsAsync();
            }
            await joined.ConfigureAwait(false);
            lock (gate) { restoreInput = null; restoreRecord = null; } // Only genuine successful record/item join.
        }
        internal Task PublishRestoreAsync(CancellationToken token)
        {
            RequireNotCurrent(); RequireIssued();
            if (restoreSet is null || restoreInput is not null || restoreRecord is not null || restoreCapture?.IsCompletedSuccessfully != true || restorePublish is not null)
                throw Held();
            restoreSet.RequirePublicationScope(restoreSlot);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var frame = new Frame(this, current.Value);
            restorePublish = PublishRestoreActualAsync(frame, start.Task, token); frame.Actual = restorePublish;
            start.TrySetResult(); return restorePublish;
        }
        private async Task PublishRestoreActualAsync(Frame frame, Task start, CancellationToken token)
        {
            Exception? first = null;
            try { await start.ConfigureAwait(false); frame.Live = true; current.Value = frame;
                RequireActive(); await blob!.PublishAsync(token).ConfigureAwait(false);
                restoreLivePublication?.RetainKnownNative();
                restoreLivePublication?.CompleteNativeDigest(); }
            catch (Exception error)
            {
                first = error;Exception? observationFailure=null;
                // Retain the prebound native fact before later guards, callbacks
                // or retirement. This grants no durable Mail acknowledgement.
                if(restoreLivePublication is not null)
                    try { restoreLivePublication.RetainKnownNative();restoreLivePublication.CompleteNativeDigest(); }
                    catch(Exception failedObservation){observationFailure=failedObservation;}
                RecordBody(error);if(observationFailure is not null)RecordBody(observationFailure);
            }
            finally
            { try { current.Value = frame.Parent; } catch (Exception error) { first ??= error; RecordRetirement(error); }
                frame.Live = false; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        internal void PrepareMemoryChildren()
        {
            RequireIssued();
            stageKey = ".staging/generic-publication-" + publicationToken + ".capture";
            finalKey = fileName is null ? "raw/generic-raw-" + publicationToken + ".eml" :
                "attachments/generic-attachment-" + publicationToken + "/content.blob";
            blob = store.blobStore.ReserveStagingPublication(this, input!, stageKey[9..], finalKey);
        }
        internal void RequireExactBlobStore(AttachmentBlobStore exact)
        { RequireIssued(); if (!ReferenceEquals(store.blobStore, exact)) throw Held(); }
        private void RequireIssued()
        {
            if (restoreSet is { } target)
            { target.RequireWriterOwned(this, store, restoreSlot); return; }
            lock (store.selectedStagingGate)
                if (!ReferenceEquals(store.selectedStagingWriter, this) || store.ProfileMutationParticipant is null) throw Held();
        }
        internal void RequireActive()
        {
            RequireIssued();
            if (restoreSet is { } target) target.RequireActiveWriter(this, store, restoreSlot);
            else
            { if (outer is null) throw Held();
                ProfileMutationDomain.RequireCurrentPhysicalResources(store.ProfileMutationParticipant!, store, outer); }
            for (var frame = current.Value; frame is not null; frame = frame.Parent)
                if (frame.Live && ReferenceEquals(frame.Owner, this)) return;
            throw Held();
        }
        internal void RequireNotCurrentBody() => RequireNotCurrent();
        private void RequireNotCurrent()
        { for (var frame = current.Value; frame is not null; frame = frame.Parent) if (frame.Live && ReferenceEquals(frame.Owner, this)) throw Held(); }
        internal Task<AttachmentMetadata?> RunAsync(CancellationToken token)
        {
            RequireNotCurrent(); RequireIssued();
            if (producer is not null || closeStart.Task.IsCompleted || blob is null) throw Held();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var frame = new Frame(this, current.Value);
            producer = RunActualAsync(frame, start.Task, token); frame.Actual = producer;
            start.TrySetResult(); return producer;
        }
        private async Task<AttachmentMetadata?> RunActualAsync(Frame frame, Task start, CancellationToken token)
        {
            Exception? first = null; IProfileMutationExecution? execution = null;
            try
            {
                await start.ConfigureAwait(false); frame.Live = true; current.Value = frame;
                MailStoreLayout.ResolvedLayout? before = null;
                leaseProducer = ProfileOwnedDatabaseLease.AcquireCoreAsync(store.options.DatabasePath,
                    store.ProfileMutationParticipant, store, token, store.options.RequiredExistingProfile is not null,
                    existingDiagnostics: null, beforeLowerAcquisition: () =>
                    { store.RequireSelectedProfileFiles(); before = store.layout.Inspect(); },
                    beforePhysicalAcquisition: AttachActualPhysicalAsync);
                lease = await leaseProducer.ConfigureAwait(false);
                execution = lease.EnterExecution();
                token.ThrowIfCancellationRequested(); store.layout.Admit(before!); store.RequireSelectedProfileFiles();
                bodyProducer = lease.RunRetainedAsync(() => RunBodyAsync(token), token);
                await bodyProducer.ConfigureAwait(false);
            }
            catch (Exception error) { first = bodyFailure ?? error; if (bodyFailure is null) RecordBody(error); }
            finally
            {
                if (execution is not null)
                    try { execution.Dispose(); } catch (Exception error) { first ??= error; RecordRetirement(error); }
                try { current.Value = frame.Parent; } catch (Exception error) { first ??= error; RecordRetirement(error); }
                frame.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return attachment;
        }
        private Task AttachActualPhysicalAsync()
        {
            RequireIssued(); outer = ProfileMutationDomain.CurrentPhysicalResources ?? throw Held();
            ProfileMutationDomain.RequireCurrentPhysicalResources(store.ProfileMutationParticipant!, store, outer);
            // The physical child joins only its own real producers. It does not
            // join this enclosing lease factory/body, which would reverse-wait.
            outer.Retain(blob!); return Task.CompletedTask;
        }
        private async Task<bool> RunBodyAsync(CancellationToken token)
        {
            try
            {
            RequireActive();
            await store.InitializeCoreAsync(token).ConfigureAwait(false);
            connection = await store.OpenConnectionAsync(token).ConfigureAwait(false);
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
            await RequireBlobSaveTargetAsync(connection, transaction, messageId, token).ConfigureAwait(false);
            var summary = await ReadSummaryAsync(connection, messageId, token, transaction).ConfigureAwait(false) ?? throw Held();
            accountId = summary.AccountId; folderId = summary.FolderId;
            if (fileName is null)
                await SqliteLocalMailStore.CaptureGenericBlobRetirementAsync(connection, transaction, GenericBlobReplacement.Raw,
                    messageId, null, false, "[]", null, token, inspectOnly: true).ConfigureAwait(false);
            var hasher = await blob!.BindingHash.CreateAsync(() => IncrementalHash.CreateHash(HashAlgorithmName.SHA256)).ConfigureAwait(false);
            RandomNumberGenerator.Fill(blob.Plaintext.AsSpan(0, 32));
            hasher.AppendData(blob.Plaintext.AsSpan(0, 32)); hasher.GetHashAndReset(blob.BindingDigest);
            witnessSha = Convert.ToHexStringLower(blob.BindingDigest);
            var safeName = fileName is null ? null : store.blobStore.CaptureSelectedWriterFileName(fileName);
            foreach (var text in new[] { operationId, accountId, messageId, safeName, contentType, finalKey,
                blob.Encrypted ? "2" : "0", blob.KeyConfiguration }) HashText(hasher, text);
            if (hasher.GetHashAndReset(blob.BindingDigest) != 32) throw Held();
            requestSha = Convert.ToHexStringLower(blob.BindingDigest);
            attemptToken = Guid.NewGuid().ToString("N"); preparedAt = FormatInstant(DateTimeOffset.UtcNow);
            await GenericPreparationExecuteAsync(connection, transaction, """
                INSERT INTO generic_blob_publications(operation_id,account_id,message_id,kind,request_version,
                    request_sha256,target_witness_sha256,publication_token,spool_storage_key,final_storage_key,
                    maximum_plaintext_bytes,file_name,content_type,prepared_at_utc,state,terminal_at_utc,hold_reason,
                    capture_policy_version,writer_binding_version,writer_mode,writer_key_configuration)
                VALUES($operation,$account,$message,$kind,2,$request,$witness,$publication,$stage,$final,
                    NULL,$name,$type,$time,'Capturing',NULL,NULL,2,2,$mode,$key);
                """, token, ("$operation", operationId), ("$account", accountId), ("$message", messageId),
                ("$kind", fileName is null ? "RawMime" : "Attachment"), ("$request", requestSha),
                ("$witness", witnessSha), ("$publication", publicationToken), ("$stage", stageKey), ("$final", finalKey),
                ("$name", safeName), ("$type", contentType), ("$time", preparedAt),
                ("$mode", blob.Encrypted ? 2 : 0), ("$key", blob.KeyConfiguration)).ConfigureAwait(false);
            await GenericPreparationExecuteAsync(connection, transaction, """
                INSERT INTO generic_blob_target_admissions(operation_id,account_id,message_id,folder_id,
                    target_witness_sha256,admitted_at_utc,is_current) VALUES($operation,$account,$message,$folder,$witness,$time,1);
                INSERT INTO generic_blob_capture_attempts(operation_id,account_id,message_id,request_sha256,
                    publication_token,target_witness_sha256,capture_policy_version,attempt_token,claimed_at_utc)
                VALUES($operation,$account,$message,$request,$publication,$witness,2,$attempt,$time);
                """, token, ("$operation", operationId), ("$account", accountId), ("$message", messageId),
                ("$folder", folderId), ("$witness", witnessSha), ("$time", preparedAt), ("$request", requestSha),
                ("$publication", publicationToken), ("$attempt", attemptToken)).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            await RetireTransactionAsync().ConfigureAwait(false);
            // Fresh durable intent/attempt precedes every actual input/native/key
            // production effect. This transaction reserves the target during input.
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
            await RequireOriginalAdmissionAsync(token).ConfigureAwait(false);
            var content = await blob.CaptureAsync(token).ConfigureAwait(false);
            if (fileName is not null)
                attachment = new AttachmentMetadata(
                    Id: store.blobStore.CaptureSelectedWriterMessageId(messageId) + "-" + content.Sha256Hash[..24],
                    FileName: safeName!, ContentType: contentType!, SizeBytes: content.PlaintextLength,
                    ContentHash: content.Sha256Hash, StorageKey: finalKey!);
            await GenericPreparationExecuteAsync(connection, transaction, """
                INSERT INTO generic_blob_publication_plans(operation_id,plaintext_length,plaintext_sha256,attachment_id,sealed_at_utc)
                VALUES($operation,$length,$hash,$attachment,$time);
                UPDATE generic_blob_publications SET state='Sealed' WHERE operation_id=$operation AND account_id=$account
                    AND request_version=2 AND capture_policy_version=2 AND state='Capturing';
                """, token, ("$operation", operationId), ("$account", accountId), ("$length", content.PlaintextLength),
                ("$hash", content.Sha256Hash), ("$attachment", attachment?.Id), ("$time", FormatInstant(DateTimeOffset.UtcNow))).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            await RetireTransactionAsync().ConfigureAwait(false);
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
            await RequireOriginalAdmissionAsync(token).ConfigureAwait(false);
            await blob.PublishAsync(token).ConfigureAwait(false);
            if (!blob.KnownPublished) throw Held();
            blob.Native.CopyKnownPublicationObservation(blob.Plaintext.AsSpan(0, 48));
            hasher.AppendData(blob.Plaintext.AsSpan(0, 48)); hasher.GetHashAndReset(blob.BindingDigest);
            var nativeObservation = Convert.ToHexStringLower(blob.BindingDigest);
            HashText(hasher, finalKey); hasher.GetHashAndReset(blob.BindingDigest);
            var storageObservation = Convert.ToHexStringLower(blob.BindingDigest);
            await GenericPreparationExecuteAsync(connection, transaction, """
                INSERT INTO generic_blob_publication_witnesses(operation_id,witness_version,storage_binding_sha256,native_object_sha256,observed_at_utc)
                VALUES($operation,2,$storage,$native,$time);
                """, token, ("$operation", operationId), ("$storage", storageObservation), ("$native", nativeObservation),
                ("$time", FormatInstant(DateTimeOffset.UtcNow))).ConfigureAwait(false);
            if (attachment is null)
            {
                await SqliteLocalMailStore.CaptureGenericBlobRetirementAsync(connection, transaction, GenericBlobReplacement.Raw,
                    messageId, finalKey, false, "[]", null, token).ConfigureAwait(false);
                await ExecuteNonQueryAsync(connection, "UPDATE messages SET raw_mime_storage_key=$storageKey WHERE id=$messageId;",
                    token, transaction, ("$messageId", messageId), ("$storageKey", finalKey)).ConfigureAwait(false);
                await RequireBlobSaveTargetChangedAsync(connection, transaction, token).ConfigureAwait(false);
            }
            else
            {
                await SqliteLocalMailStore.CaptureGenericBlobRetirementAsync(connection, transaction, GenericBlobReplacement.Attachment,
                    messageId, attachment.StorageKey, false, "[]", attachment.Id, token).ConfigureAwait(false);
                await InsertAttachmentAsync(connection, transaction, messageId, attachment, token).ConfigureAwait(false);
                await ExecuteNonQueryAsync(connection, "UPDATE messages SET has_attachments=1 WHERE id=$messageId;",
                    token, transaction, ("$messageId", messageId)).ConfigureAwait(false);
                await RequireBlobSaveTargetChangedAsync(connection, transaction, token).ConfigureAwait(false);
                var currentSummary = await ReadSummaryAsync(connection, messageId, token, transaction).ConfigureAwait(false) ?? throw Held();
                var names = await ReadAttachmentNamesAsync(connection, messageId, token, transaction).ConfigureAwait(false);
                await store.RefreshFtsAsync(connection, transaction, currentSummary, names, token).ConfigureAwait(false);
            }
            await GenericPreparationExecuteAsync(connection, transaction, """
                UPDATE generic_blob_publications SET state='Committed',terminal_at_utc=$time
                WHERE operation_id=$operation AND account_id=$account AND state='Sealed';
                """, token, ("$operation", operationId), ("$account", accountId), ("$time", FormatInstant(DateTimeOffset.UtcNow))).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return true;
            }
            catch (Exception error) { RecordBody(error); throw; } // Raw SQL/body A before execution or physical cleanup.
        }
        private void HashText(IncrementalHash hash, string? text)
        {
            BinaryPrimitives.WriteInt64LittleEndian(blob!.Aad, text is null ? -1 : text.Length);
            hash.AppendData(blob.Aad.AsSpan(0, 8)); if (text is null) return;
            var encoder = Encoding.UTF8.GetEncoder(); var offset = 0;
            do
            {
                encoder.Convert(text.AsSpan(offset), blob.Plaintext, true, out var chars, out var bytes, out var complete);
                hash.AppendData(blob.Plaintext.AsSpan(0, bytes)); offset = checked(offset + chars);
                if (complete) break;
                if (chars == 0 && bytes == 0) throw Held();
            } while (true);
        }
        private async Task RequireOriginalAdmissionAsync(CancellationToken token)
        {
            RequireActive(); await RequireBlobSaveTargetAsync(connection!, transaction!, messageId, token).ConfigureAwait(false);
            var current = await GenericObservationScalarAsync(connection!, """
                SELECT COUNT(*) FROM generic_blob_publications h JOIN generic_blob_target_admissions a
                    ON a.operation_id=h.operation_id AND a.account_id=h.account_id AND a.message_id=h.message_id
                WHERE h.operation_id=$operation AND h.account_id=$account AND h.message_id=$message
                    AND h.request_version=2 AND h.capture_policy_version=2 AND h.request_sha256=$request
                    AND h.target_witness_sha256=$witness AND a.target_witness_sha256=$witness
                    AND a.admitted_at_utc=$time AND h.prepared_at_utc=$time AND a.folder_id=$folder AND a.is_current=1
                    AND h.state IN ('Capturing','Sealed');
                """, token, transaction!, ("$operation", operationId), ("$account", accountId), ("$message", messageId),
                ("$request", requestSha), ("$witness", witnessSha), ("$time", preparedAt), ("$folder", folderId)).ConfigureAwait(false);
            if (current != 1) throw new InvalidDataException("The original selected target admission changed; no source was recaptured or file republished.");
        }
        private async Task RetireTransactionAsync()
        {
            if (transaction is null) return; var actual = transaction;
            await RetireProfileSqlResourceAsync(actual).ConfigureAwait(false); transaction = null;
        }
        internal void RecordBody(Exception error)
        {
            if (restoreRecord is { } record && ReferenceEquals(error,retirementFailure))
            { record.RecordRetirement(error); return; }
            bodyFailure ??= error; restoreRecord?.Fail(error); restoreSet?.RecordBody(error); lease?.RecordBodyFailure(error);
            try { ProfileMutationDomain.RecordCurrentBodyFailure(error); } catch { }
        }
        internal void RecordRetirement(Exception error)
        { retirementFailure ??= error; restoreRecord?.RecordRetirement(error); restoreSet?.RecordRetirement(error); lease?.RecordRetirementFailure(error); outer?.RecordRetirementFailure(error); }
        public ValueTask DisposeAsync()
        { RequireNotCurrent(); closeStart.TrySetResult(); return new(closeRunner); }
        private async Task CloseActualAsync()
        {
            await closeStart.Task.ConfigureAwait(false);
            if (producer is not null) try { await producer.ConfigureAwait(false); } catch { }
            if (restoreCapture is not null) try { await restoreCapture.ConfigureAwait(false); } catch { }
            if (restorePublish is not null) try { await restorePublish.ConfigureAwait(false); } catch { }
            Exception? first = null;
            try { await RetireTransactionAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; RecordRetirement(error); }
            if (connection is not null)
                try { await RetireProfileSqlResourceAsync(connection).ConfigureAwait(false); connection = null; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
            if (blob is not null)
                try { await blob.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            if (retirementFailure is not null) ExceptionDispatchInfo.Capture(retirementFailure).Throw();
        }
        internal Task RetireLowerLeaseAsync()
        {
            RequireNotCurrent(); if (!closeRunner.IsCompletedSuccessfully || retirementFailure is not null) throw Held();
            lock (gate) return lowerClose ??= RetireLowerActualAsync();
        }
        private async Task RetireLowerActualAsync()
        { if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false); }
        private sealed class Frame(SelectedStagingWriter owner, Frame? parent)
        { internal readonly SelectedStagingWriter Owner = owner; internal readonly Frame? Parent = parent; internal Task? Actual; internal bool Live; }
        private static IOException Held() => new("The actual selected publication issuer, producer or retirement is held.");
    }
}
