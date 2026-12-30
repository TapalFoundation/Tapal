// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Mail;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    // Preflight's original PeerMembership contributor covers these scalar and
    // reference fields before the Session factory; no allocating initializers.
    private const long MailInitialScalarOwnedBytes = 512;
    internal const int MaximumMailRestoreRoots = 4096;
    private byte[]? mailEligibility;
    private long[]? mailRows, mailReceiverBytes;
    private MailRestoreRoot?[]? mailRoots;
    private int mailRootCount;
    private long mailControlMemory, mailValidationMemory;
    internal const int MaximumMailAssetWriterSlots = 129;
    private MailAssetRecord?[]? mailAssetRecords;
    private MailAssetUse?[]? mailAssetUses;
    private int mailAssetRecordCount, mailAssetUseCount;
    private bool mailAssetUnsupported, mailAssetCapacityExceeded, mailAssetCohortChecked, mailAssetCohortComplete;
    private ProfileTransferCaptureSourceDeclaration? mailManagedSource;
    private ProfileTransferCaptureRootObservation? mailManagedRoot;
    private ProfileTransferCaptureSourceOutcome? mailManagedOutcome;
    private int mailManagedSources, mailManagedRoots, mailManagedOutcomes;
    private long mailAssetReceiverBytes;
    internal sealed record MailAssetRecord(int Item, ProfileTransferCapturePayloadDeclaration Group,
        ProfileTransferCapturePackTarget Target);
    internal sealed record MailAssetUse(MailRestoreRoot Row, MailAssetRecord Record,
        int Field, ushort NamespaceOrdinal, long AliasOrdinal);
    internal sealed record MailRestoreRoot(int Item, ushort Source, uint Group, ushort Table,
        ushort Known, long Page, long Row, long SourceRowId, int Catalog, string Schema,
        MailAccount? Account, MailFolder? Folder, MailRestoreProjection.StructuredMessage? Message)
    {
        internal MailRestoreProjection.AssetChild? Child { get; init; }
        internal string Id => Account?.Id ?? Folder?.Id ?? Message?.Id ?? Child?.AttachmentId ?? throw Invalid();
    }
    private void AllocateMailEligibility(int count)
    {
        if (mailEligibility is not null || mailControlMemory != 0) throw Invalid();
        // Array headers, nullable reference slots, per-item byte/long vectors
        // and bounded immutable-control overhead precede their factories.
        var charge = checked(4096L + count * 32L + MaximumMailRestoreRoots * 32L +
            (retainValidation ? 2048L + MaximumMailAssetWriterSlots * 32L + MaximumMailRestoreRoots * 32L : 0));
        AdmitMemory(charge); mailControlMemory = charge;
        mailEligibility = new byte[count]; mailRows = new long[count];
        mailReceiverBytes = new long[count]; mailRoots = new MailRestoreRoot?[MaximumMailRestoreRoots];
        if (retainValidation)
        {
            mailAssetRecords = new MailAssetRecord?[MaximumMailAssetWriterSlots];
            mailAssetUses = new MailAssetUse?[MaximumMailRestoreRoots];
        }
    }
    private void BeginMailEligibility(int item, ProfileTransferSqlTableArchiveHeader header)
    {
        if (!retainValidation || header.TableName is not ("accounts" or "folders" or "messages" or "attachments" or "mime_parts")) return;
        if (mailEligibility![item] != 0) throw Invalid();
        mailEligibility[item] = 1;
    }
    private void CaptureMailEligibility(int item, ProfileTransferCaptureTableObservation table,
        ProfileTransferSqlArchiveRow row, CancellationToken token)
    {
        if (!retainValidation || row.TableName is not ("accounts" or "folders" or "messages" or "attachments" or "mime_parts")) return;
        if (mailEligibility![item] is not (1 or 2) || row.SourceRowOrdinal != mailRows![item]) throw Invalid();
        mailRows[item]++;
        if (IsConfiguredHistoricalSqlSource(table.SourceId))
        { mailEligibility[item] = 2; return; } // Complete original TPST still validates; no Current receiver factory.
        // An unsupported or oversized WHOLE carrier stays quarantined. This
        // finite target slice does not tighten the original portable row limits.
        if (mailEligibility[item] == 2) return;
        if (table.ObservedRows > MaximumMailRestoreRoots || mailRootCount == MaximumMailRestoreRoots)
        { mailEligibility[item] = 2; return; }
        var validation = MailRestoreProjection.RequiredValidationBytes(row);
        var receiver = MailRestoreProjection.RequiredReceiverBytes(row);
        // Refuse this complete carrier BEFORE nested JSON/model factories when
        // its retained destination cannot fit the actual original input credit.
        if (validation > budget.MaximumOwnedMemoryBytes - initialMemory - transientMemory)
        { mailEligibility[item] = 2; return; }
        AdmitMemory(validation); mailValidationMemory = checked(mailValidationMemory + validation);
        mailReceiverBytes![item] = checked(mailReceiverBytes[item] + receiver);
        MailAccount? account=null; MailFolder? folder=null;
        MailRestoreProjection.StructuredMessage? message=null;
        MailRestoreProjection.AssetChild? child=null;
        if (row.TableName == "messages" ? !MailRestoreProjection.TryCaptureAssetMessage(row,token,out message) :
            row.TableName is "attachments" or "mime_parts" ? !MailRestoreProjection.TryCaptureAssetChild(row,token,out child) :
                !MailRestoreProjection.TryCapture(row,token,out account,out folder))
        { mailEligibility[item] = 2; return; }
        if (child is not null) mailAssetReceiverBytes = checked(mailAssetReceiverBytes + MailRestoreProjection.RequiredAssetReceiverBytes(child));
        if (message?.RawMimeAlias is not null) mailAssetReceiverBytes = checked(mailAssetReceiverBytes + 24576L);
        // Same authentic table/group/source and completed original row decode;
        // this immutable data can be borrowed only by the issuing current plan.
        mailRoots![mailRootCount++] = new(item, table.SourceId, table.PayloadGroup, table.SourceTableOrdinal,
            table.KnownTableId, row.SourcePageOrdinal, row.SourceRowOrdinal, row.SourceRowId!.Value,
            row.SourceCatalog, row.SourceSchemaSha256, account, folder, message) { Child = child };
    }
    private void CompleteMailEligibility(int item, ProfileTransferSqlTableArchiveHeader header, long emittedRows)
    {
        if (!retainValidation || header.TableName is not ("accounts" or "folders" or "messages" or "attachments" or "mime_parts")) return;
        if (mailEligibility![item] is not (1 or 2) || mailRows![item] != emittedRows) throw Invalid();
        mailEligibility[item] += 2;
    }
    private bool LocalMailEligible(int item, long rows) => mailEligibility![item] == 3 && mailRows![item] == rows;
    private void ResolveMailParents(bool[] accountItems, bool[] folderItems, bool[] messageItems, ushort originalSource,
        ProfileTransferCaptureTableObservation?[] tables, int catalog)
    {
        bool Included(MailRestoreRoot root) => root.Account is not null ? accountItems[root.Item] :
            root.Folder is not null ? folderItems[root.Item] : messageItems[root.Item];
        // Same authentic complete source/table roster; actual child rows are
        // observed and decoded, not inferred from message flags or NULL keys.
        if (!ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(catalog) || catalog <100 &&
            (mainSqlSourceBinding is not { } actual || actual.Declaration.SourceId != originalSource || actual.Outcome.ObservedCatalog != catalog))
        { Array.Clear(accountItems); Array.Clear(folderItems); Array.Clear(messageItems); return; }
        var children=0; var childrenEmpty=true;
        foreach (var table in tables)
            if (table is not null && table.SourceId==originalSource)
            {
                var name=ProfileTransferSqlCarrierPolicy.SelectCapturedTable(table.KnownTableId,
                    catalog).Policy.Name;
                if (name is "attachments" or "mime_parts")
                {
                    if (table.DeliveredRows!=0 || table.ObservedRows!=0) childrenEmpty=false;
                    children++;
                }
            }
        if (children!=2 || !childrenEmpty && !CompleteMailAssetCohort(originalSource, catalog)) Array.Clear(messageItems);
        for (var left=0;left<mailRootCount;left++)
        {
            var root=mailRoots![left]!;
            if (!Included(root)) continue;
            if (root.Source!=originalSource) throw Invalid();
            for (var right=0;right<left;right++)
            {
                var previous=mailRoots[right]!;
                if (previous.Known==root.Known && previous.Id==root.Id && Included(previous)) throw Invalid();
            }
        }
        // Resolve in actual dependency phases regardless of manifest order.
        for (var index=0;index<mailRootCount;index++)
        {
            var root=mailRoots![index]!;
            if (root.Folder is not { } folder || !folderItems[root.Item]) continue;
            var matches=0;
            for (var parent=0;parent<mailRootCount;parent++)
                if (mailRoots[parent] is { Account: { } account } captured && accountItems[captured.Item] &&
                    captured.Source==root.Source && account.Id==folder.AccountId) matches++;
            if (matches!=1) folderItems[root.Item]=false;
        }
        for (var index=0;index<mailRootCount;index++)
        {
            var root=mailRoots![index]!;
            if (root.Message is not { } message || !messageItems[root.Item]) continue;
            var matches=0;
            for (var parent=0;parent<mailRootCount;parent++)
                if (mailRoots[parent] is { Folder: { } folder } captured && folderItems[captured.Item] &&
                    captured.Source==root.Source && folder.Id==message.FolderId && folder.AccountId==message.AccountId) matches++;
            if (matches!=1) messageItems[root.Item]=false;
        }
    }
    private MailRestoreRoot RequireCurrentMailRoot(OwnedConsumptionItem actual,
        PeerImportPlan plan, ProfileTransferSqlArchiveRow row)
    {
        var entry = RequireCurrentImportRow(actual, plan, row); var table = entry.Table ?? throw Invalid();
        if ((!entry.MailAccounts && !entry.MailFolders && !entry.MailMessages && !entry.MailChildren) || entry.Quarantine) throw Invalid();
        for (var index = 0; index < mailRootCount; index++)
            if (mailRoots![index] is { } root && root.Item == currentItem && root.Source == table.SourceId &&
                root.Group == table.PayloadGroup && root.Table == table.SourceTableOrdinal && root.Known == table.KnownTableId &&
                root.Page == row.SourcePageOrdinal && root.Row == row.SourceRowOrdinal && root.SourceRowId == row.SourceRowId &&
                root.Catalog == row.SourceCatalog && root.Schema == row.SourceSchemaSha256) return root;
        throw Invalid();
    }
    private void RetireMailEligibility()
    {
        if (mailEligibility is not null) Array.Clear(mailEligibility);
        if (mailRows is not null) Array.Clear(mailRows);
        if (mailReceiverBytes is not null) Array.Clear(mailReceiverBytes);
        if (mailRoots is not null) Array.Clear(mailRoots);
        if (mailAssetRecords is not null) Array.Clear(mailAssetRecords);
        if (mailAssetUses is not null) Array.Clear(mailAssetUses);
        mailAssetRecords = null; mailAssetUses = null;
        mailManagedSource = null; mailManagedRoot = null; mailManagedOutcome = null;
        peerImportPlan?.ClearMailRoots();
        mailEligibility = null; mailRows = mailReceiverBytes = null; mailRoots = null; mailRootCount = 0;
        transientMemory = checked(transientMemory - mailValidationMemory - mailControlMemory);
        mailValidationMemory = mailControlMemory = 0;
    }
    private void CaptureMailManagedSource(ProfileTransferCaptureSourceDeclaration value)
    {
        if (!retainValidation || value.Family != ProfileTransferCaptureSourceFamily.ManagedBlob) return;
        mailManagedSources++; mailManagedSource ??= value;
    }
    private void CaptureMailManagedRoot(ProfileTransferCaptureRootObservation value)
    {
        if (!retainValidation || value.Root != ProfileTransferCaptureRoot.ManagedBlob) return;
        mailManagedRoots++; mailManagedRoot ??= value;
    }
    private void CaptureMailManagedOutcome(ProfileTransferCaptureSourceOutcome value)
    {
        if (!retainValidation || families![value.SourceId] != (byte)ProfileTransferCaptureSourceFamily.ManagedBlob) return;
        mailManagedOutcomes++; mailManagedOutcome ??= value;
    }
    private async Task CaptureMailPackRecordAsync(int item, ProfileTransferCapturePackTarget target)
    {
        if (!retainValidation || target.Root != ProfileTransferAssetRootKind.ManagedMailboxBlob) return;
        if (mailAssetRecordCount == MaximumMailAssetWriterSlots)
        { mailAssetCapacityExceeded = true; return; }
        var group = await ReadGroupAsync(target.PayloadGroup).ConfigureAwait(false);
        if (target.Type is not (ProfileTransferAssetType.Attachment or ProfileTransferAssetType.RawMime) ||
            target.Disposition != ProfileTransferAssetReferenceDisposition.Current || target.Schema != 1 ||
            group.SourceRole != ProfileTransferDocumentRole.Current || group.GroupKind != ProfileTransferCaptureGroupKind.AssetPack ||
            group.ManifestKind != ProfileTransferPayloadKind.PortableAssetPack || group.PayloadSchema != 1 ||
            group.Selector != ProfileTransferCaptureSelector.WholeItem || group.FirstLogicalOrdinal != 0 || group.LogicalCount != 1 ||
            group.ManifestItemId != manifest.Items[item].ItemId ||
            families![group.SourceId] != (byte)ProfileTransferCaptureSourceFamily.ManagedBlob) mailAssetUnsupported = true;
        // The original complete pack reader has already verified this exact
        // header, terminal, target ordinal and authenticated manifest member.
        // Retained target/group copies and their UTF16 backing precede factory.
        var charge = checked(1536L + 2L * (target.ManifestItemId.Length + target.OperationNamespace.Length +
            target.PlaintextSha256.Length + group.ManifestItemId.Length));
        AdmitMemory(charge); mailValidationMemory = checked(mailValidationMemory + charge);
        mailAssetRecords![mailAssetRecordCount++] = new(item, group, target);
    }
    // Called only after the original locator/column/encoding/positive-alias
    // and actual target checks, while the genuine coordinate index is current.
    private void CaptureMailAssetUse(SqlWitness witness, ProfileTransferCaptureAssetOccurrence occurrence,
        ProfileTransferCapturePackTarget? target)
    {
        if (!retainValidation || occurrence.Presence != ProfileTransferCaptureAssetPresence.Value) return;
        if (target is null) { mailAssetUnsupported = true; return; }
        if (target.Root != ProfileTransferAssetRootKind.ManagedMailboxBlob) return;
        MailRestoreRoot? root = null; MailAssetRecord? record = null;
        for (var index = 0; index < mailRootCount; index++)
            if (mailRoots![index] is { } candidate && candidate.Item == witness.Item && candidate.Source == witness.Source &&
                candidate.Group == witness.Group && candidate.Known == witness.Known && candidate.Page == witness.Page &&
                candidate.Row == witness.Row && candidate.SourceRowId == witness.RowId && candidate.Catalog == witness.Catalog)
            { if (root is not null) throw Invalid(); root = candidate; }
        for (var index = 0; index < mailAssetRecordCount; index++)
            if (mailAssetRecords![index] is { } candidate && candidate.Target == target)
            { if (record is not null) throw Invalid(); record = candidate; }
        var expectedField = root?.Message is not null ? 13 : root?.Child is { AttachmentId: not null } ? 6 : 5;
        if (root is null || record is null || witness.Field != expectedField ||
            root.Message is null && root.Child is null ||
            root.Message is not null && target.Type != ProfileTransferAssetType.RawMime ||
            root.Child is { } child && (target.Type != ProfileTransferAssetType.Attachment || child.Length != target.PlaintextLength ||
                child.ContentHash is { } hash && hash != target.PlaintextSha256))
        { mailAssetUnsupported = true; return; }
        if (mailAssetUseCount == MaximumMailRestoreRoots) { mailAssetUnsupported = true; return; }
        for (var index = 0; index < mailAssetUseCount; index++)
            if (ReferenceEquals(mailAssetUses![index]!.Row, root) && mailAssetUses[index]!.Field == witness.Field) throw Invalid();
        AdmitMemory(256); mailValidationMemory = checked(mailValidationMemory + 256);
        mailAssetUses![mailAssetUseCount++] = new(root, record, witness.Field, occurrence.NamespaceOrdinal, occurrence.AliasOrdinal);
    }
    private bool CompleteMailAssetCohort(ushort source, int catalog)
    {
        if (mailAssetCohortChecked) return mailAssetCohortComplete;
        mailAssetCohortChecked = true;
        var hasAssetRows = false;
        for (var index = 0; index < mailRootCount; index++)
            if (mailRoots![index] is { } root && (root.Child is not null || root.Message is { RawMimeAlias: not null } ||
                root.Message is { HasAttachments: true })) hasAssetRows = true;
        if (mailAssetRecordCount == 0) return mailAssetCohortComplete = !hasAssetRows && !mailAssetCapacityExceeded;
        if (mailAssetCapacityExceeded || mailAssetUnsupported || !sqlBindingsComplete || !sqlCurrentRelationsComplete ||
            mailManagedSources != 1 || mailManagedRoots != 1 || mailManagedOutcomes != 1 ||
            mailManagedSource is not { } declaration || mailManagedRoot is not { } census || mailManagedOutcome is not { } outcome ||
            declaration.Capability != ProfileTransferCaptureCapability.Supported || declaration.Policy != ProfileTransferCapturePolicy.InertPayload ||
            declaration.Storage is not (ProfileTransferCaptureStorage.Unobserved or ProfileTransferCaptureStorage.Present) ||
            declaration.SourceId != declaration.ConfiguredRosterOrdinal || census.SourceId != declaration.SourceId ||
            census.Capability != ProfileTransferCaptureCapability.Supported || census.Storage != ProfileTransferCaptureStorage.Present ||
            census.Disposition != ProfileTransferCaptureDisposition.Included || census.Unqualified is not (null or 0) ||
            census.HistoryMissing is not (null or 0) || census.Orphans is not (null or 0) ||
            census.Unreferenced != 0 || census.Files != mailAssetRecordCount || census.Matched != mailAssetRecordCount ||
            outcome.SourceId != declaration.SourceId || outcome.StateFamily != ProfileTransferCaptureStateFamily.NoOriginalReadEnum ||
            outcome.OriginalReadState != 0 || outcome.Commit != ProfileTransferCaptureCommit.Unobserved ||
            outcome.OriginalFault is not null || outcome.FirstFailurePresence != ProfileTransferDocumentExcludedPresence.Absent ||
            outcome.RetirementFailureCount != 0) return false;
        // The genuine current exporter declares storage Unobserved and leaves
        // inapplicable root channels NULL. They remain unobserved: complete
        // physical Files/Matched counts, every current record and every real
        // SQL use below provide this finite cohort's coverage instead.
        for (var index = 0; index < mailAssetRecordCount; index++)
        {
            var record = mailAssetRecords![index]!; string? messageId = null; var uses = 0;
            if (record.Group.SourceId != declaration.SourceId) return false;
            for (var use = 0; use < mailAssetUseCount; use++)
                if (mailAssetUses![use] is { } binding && ReferenceEquals(binding.Record, record))
                {
                    var id = binding.Row.Message?.Id ?? binding.Row.Child!.MessageId;
                    if (binding.Row.Source != source || binding.Row.Catalog != catalog ||
                        !LocalMailEligible(binding.Row.Item, mailRows![binding.Row.Item]) || messageId is not null && messageId != id) return false;
                    messageId = id; uses++;
                }
            if (uses == 0) return false; // no accepted record prefix or orphan
        }
        for (var index = 0; index < mailRootCount; index++)
        {
            var root = mailRoots![index]!;
            if (root.Child is { } child)
            {
                var parents = 0; var bindings = 0;
                for (var parent = 0; parent < mailRootCount; parent++)
                    if (mailRoots[parent] is { Message: { } message } candidate && candidate.Source == source &&
                        candidate.Catalog == catalog && message.Id == child.MessageId && LocalMailEligible(candidate.Item, mailRows![candidate.Item])) parents++;
                for (var use = 0; use < mailAssetUseCount; use++) if (ReferenceEquals(mailAssetUses![use]!.Row, root)) bindings++;
                if (parents != 1 || bindings != 1 || root.Source != source || root.Catalog != catalog) return false;
                for (var previous = 0; previous < index; previous++)
                    if (mailRoots[previous] is { Child: { } before } other && other.Known == root.Known &&
                        (child.AttachmentId is not null ? child.AttachmentId == before.AttachmentId : child.OriginalPartId == before.OriginalPartId)) return false;
            }
            if (root.Message is { } captured)
            {
                var attachments = 0; var raw = 0;
                // Original Core CaptureGenericMessage totals the fresh message
                // ID, generated child IDs/keys/hash and child metadata together
                // with recipient text. Prove that whole bound before factories.
                var receiverCharacters = checked(32L + captured.RecipientCharacters);
                for (var childIndex = 0; childIndex < mailRootCount; childIndex++)
                    if (mailRoots[childIndex] is { Child: { } childRow } candidate &&
                        candidate.Source == root.Source && childRow.MessageId == captured.Id)
                    {
                        if (childRow.AttachmentId is not null) attachments++;
                        receiverCharacters = checked(receiverCharacters + 256 + childRow.ContentType.Length +
                            (childRow.FileName?.Length ?? 0) + (childRow.ContentId?.Length ?? 0) + (childRow.Disposition?.Length ?? 0));
                    }
                for (var use = 0; use < mailAssetUseCount; use++) if (ReferenceEquals(mailAssetUses![use]!.Row, root)) raw++;
                if (receiverCharacters > 16L * 1024 * 1024 || captured.HasAttachments != (attachments != 0) ||
                    raw != (captured.RawMimeAlias is null ? 0 : 1)) return false;
            }
        }
        return mailAssetCohortComplete = true;
    }
    private bool MailAssetParentsSelected(bool[] messages)
    {
        if (!mailAssetCohortComplete) return false;
        for (var use = 0; use < mailAssetUseCount; use++)
        {
            var row = mailAssetUses![use]!.Row;
            var id = row.Message?.Id ?? row.Child!.MessageId; var parents = 0;
            for (var index = 0; index < mailRootCount; index++)
                if (mailRoots![index] is { Message: { } message } root && root.Source == row.Source &&
                    messages[root.Item] && message.Id == id) parents++;
            if (parents != 1) return false;
        }
        return true;
    }
}
