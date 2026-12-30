using System.Buffers.Binary;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    private PrivateFile? orderedIndex;
    private async Task ExactPayloadAsync(Memory<byte> bytes, CancellationToken token)
    {
        var offset = 0; var read = payloadRead ?? throw Invalid();
        while (offset < bytes.Length)
        { var n = await read.ReadCopiedAsync(bytes[offset..], token).ConfigureAwait(false); if (n <= 0) throw Invalid(); offset += n; }
    }
    private async Task<ProfileTransferRestoreObservationFormat> ReadObservationsAsync(CancellationToken token)
    {
        var actualRead = payloadRead ?? throw Invalid(); actualRead.Reset();
        await ExactPayloadAsync(control!.AsMemory(0, 8), token).ConfigureAwait(false);
        var schema = manifest.Items[currentItem].PayloadSchemaVersion;
        var legacyMagic = control.AsSpan(0, 8).SequenceEqual("TRAF0001"u8);
        if (schema == 1 && legacyMagic)
        {
            // Existing exact foreign-rules archival framing stays distinct.
            // This reserve is for retained wire clones/string/reference model
            // and reconstruction scratch, never a CLR/SDK heap certificate.
            var length = manifest.Items[currentItem].PlaintextLength;
            if (length is < 1 or > RuleContinuityWholeMarkerCodec.MaximumPlaintextBytes) throw Invalid();
            var modeled = checked(65L * length + 256L * sizeof(long) * RuleContinuityWholeMarkerCodec.MaximumArchivedCohorts);
            AdmitMemory(modeled);
            legacyBytes = new byte[checked((int)length)]; actualRead.Reset();
            await ExactPayloadAsync(legacyBytes, token).ConfigureAwait(false);
            if (await actualRead.ReadCopiedAsync(control.AsMemory(0, 1), token).ConfigureAwait(false) != 0) throw Invalid();
            legacy = RuleContinuityWholeMarkerCodec.DecodeArchivedSourceSnapshotSet(legacyBytes);
            if (legacy.CanonicalByteCount != length || legacy.Sha256 != manifest.Items[currentItem].PlaintextSha256) throw Invalid();
            holds |= ProfileTransferRestoreInputHold.LegacyRulesArchiveOnly;
            if (manifest.Items.Count != 1) holds |= ProfileTransferRestoreInputHold.OtherPayloadSyntaxNotImplemented;
            return ProfileTransferRestoreObservationFormat.LegacyTraf1;
        }
        if (!ProfileTransferCaptureArchiveCodec.SupportsArchiveSchema(schema) ||
            !control.AsSpan(0, 8).SequenceEqual(ProfileTransferCaptureArchiveCodec.HeaderMagicForSchema(schema)))
            throw Invalid();
        actualRead.Reset();
        observationReader = ProfileTransferCaptureArchiveCodec.CreateReader(control, actualRead);
        var header = await observationReader.ReadHeaderAsync(token).ConfigureAwait(false);
        if (header.SchemaVersion != schema) throw Invalid();
        while (await observationReader.ReadNextAsync(token).ConfigureAwait(false) is { } record)
            await ObserveRecordAsync(record, schema, token).ConfigureAwait(false);
        observationSummary = observationReader.KnownSummary ?? throw Invalid();
        FreezeTaskCreationFacts(); FreezeRulesFacts();
        if (observationSummary.CompleteEncodedLength != manifest.Items[currentItem].PlaintextLength) throw Invalid();
        await CloseObservationReaderAsync(observationReader).ConfigureAwait(false); observationReader = null;
        // The codec has already admitted the exact header/schema. Preserve
        // the historic LegacyTraf1 gap and every existing enum numeric value.
        var format = (ProfileTransferRestoreObservationFormat)(schema <= 2 ? schema : checked(schema + 1));
        if (!Enum.IsDefined(format)) throw Invalid();
        return format;
    }
    private async Task WriteSyntaxSlotAsync(PrivateFile file, long ordinal,
        ProfileTransferCaptureRecord record, int schema)
    {
        Array.Clear(tapeControl!);
        _ = ProfileTransferCaptureArchiveCodec.EncodeRecord(record, tapeControl!, schema);
        await file.WriteAsync(checked(ordinal * SlotBytes), tapeControl!).ConfigureAwait(false);
    }
    private async Task<ProfileTransferCaptureRecord> ReadSyntaxSlotAsync(PrivateFile file, long ordinal, byte[] buffer)
    {
        await file.ReadAsync(checked(ordinal * SlotBytes), buffer).ConfigureAwait(false);
        var bytes = checked(9 + (int)BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(1, 8)));
        if (bytes is < 9 or > SlotBytes) throw Invalid();
        for (var i = bytes; i < buffer.Length; i++) if (buffer[i] != 0) throw Invalid();
        return ProfileTransferCaptureArchiveCodec.DecodeRecord(buffer.AsSpan(0, bytes), manifest.Items[observationItem].PayloadSchemaVersion);
    }
    private async Task<ProfileTransferCapturePayloadDeclaration> ReadGroupAsync(uint ordinal)
    {
        if (ordinal == 0 || ordinal > groups) throw Invalid();
        var result = await ReadSyntaxSlotAsync(groupsFile!, ordinal - 1L, groupControl!).ConfigureAwait(false);
        return result is ProfileTransferCapturePayloadDeclaration group && group.GroupOrdinal == ordinal ? group : throw Invalid();
    }
    private async Task<ProfileTransferCaptureTarget> ReadTargetAsync(long ordinal)
    {
        if (ordinal < 0 || ordinal >= targets) throw Invalid();
        var result = await ReadSyntaxSlotAsync(targetsFile!, ordinal, targetControl!).ConfigureAwait(false);
        return result is ProfileTransferCaptureTarget target && target.TargetOrdinal == ordinal ? target : throw Invalid();
    }
    private async Task ObserveRecordAsync(ProfileTransferCaptureRecord record, int schema, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await CaptureSqlRelationAsync(record, schema).ConfigureAwait(false);
        await CaptureDocumentRecordAsync(record, schema).ConfigureAwait(false);
        await CaptureTaskHistoricalOccurrenceAsync(record, schema).ConfigureAwait(false);
        await CaptureRulesRecordAsync(record, schema).ConfigureAwait(false);
        switch (record)
        {
            case ProfileTransferCaptureSourceDeclaration value:
                families![value.SourceId] = (byte)value.Family;
                CaptureMainSqlDeclaration(value);
                CaptureMailManagedSource(value);
                CaptureTaskSource(value);
                if (value.Capability != ProfileTransferCaptureCapability.Supported)
                    holds |= ProfileTransferRestoreInputHold.SourceReportsIncompleteCoverage;
                break;
            case ProfileTransferCaptureSourceOutcome value:
                CaptureMailManagedOutcome(value);
                await CaptureSqlOutcomeAsync(value, schema).ConfigureAwait(false);
                await CaptureTaskOutcomeAsync(value, schema).ConfigureAwait(false);
                if (value.FirstFailurePresence == ProfileTransferDocumentExcludedPresence.Present || value.RetirementFailureCount != 0 ||
                    value.StateFamily == ProfileTransferCaptureStateFamily.LogicalSql && value.OriginalReadState != (byte)ProfileLogicalSqlReadState.Complete ||
                    value.StateFamily == ProfileTransferCaptureStateFamily.RulesSql && value.OriginalReadState != (byte)RuleOriginalSourceSqlReadState.Complete)
                    holds |= ProfileTransferRestoreInputHold.SourceReportsIncompleteCoverage;
                break;
            case ProfileTransferCapturePayloadDeclaration value:
            {
                var index = ManifestIndex(value.ManifestItemId); var item = manifest.Items[index];
                if (item.Kind != value.ManifestKind || item.PayloadSchemaVersion != value.PayloadSchema ||
                    item.Kind == ProfileTransferPayloadKind.SourceSnapshotObservations || value.GroupOrdinal != groups + 1) throw Invalid();
                if (value.Selector == ProfileTransferCaptureSelector.WholeItem && (value.FirstLogicalOrdinal != 0 || value.LogicalCount != 1)) throw Invalid();
                var kind = value.GroupKind switch { ProfileTransferCaptureGroupKind.AssetPack => (byte)1, ProfileTransferCaptureGroupKind.SoundItem => (byte)2, _ => (byte)3 };
                if (itemKinds![index] != 0 && itemKinds[index] != kind) throw Invalid();
                itemKinds[index] = kind;
                await WriteSyntaxSlotAsync(groupsFile!, groups++, value, schema).ConfigureAwait(false);
                await CaptureTaskPayloadAsync(value).ConfigureAwait(false);
                holds |= value.GroupKind switch
                {
                    ProfileTransferCaptureGroupKind.LogicalPayload => ProfileTransferRestoreInputHold.SqlCarrierRelationsNotImplemented,
                    ProfileTransferCaptureGroupKind.TaskContainer => ProfileTransferRestoreInputHold.TaskCarrierRelationsNotImplemented,
                    ProfileTransferCaptureGroupKind.DocumentPayload => ProfileTransferRestoreInputHold.DocumentCarrierRelationsNotImplemented,
                    ProfileTransferCaptureGroupKind.RulesHistory => ProfileTransferRestoreInputHold.HistoricalRelationsNotImplemented,
                    _ => ProfileTransferRestoreInputHold.None
                };
                break;
            }
            case ProfileTransferCaptureTableObservation value:
            {
                await CaptureSqlTableAsync(value, schema).ConfigureAwait(false);
                if (value.PayloadGroup == 0) break;
                var group = await ReadGroupAsync(value.PayloadGroup).ConfigureAwait(false);
                if (group.SourceId == value.SourceId && group.GroupKind == ProfileTransferCaptureGroupKind.LogicalPayload)
                    holds |= ProfileTransferRestoreInputHold.SqlCarrierRelationsNotImplemented;
                else if (families![value.SourceId] == (byte)ProfileTransferCaptureSourceFamily.MailSql &&
                    families[group.SourceId] == (byte)ProfileTransferCaptureSourceFamily.RulesSql &&
                    group.GroupKind == ProfileTransferCaptureGroupKind.RulesHistory)
                    holds |= ProfileTransferRestoreInputHold.HistoricalRelationsNotImplemented;
                else throw Invalid();
                break;
            }
            case ProfileTransferCaptureDocumentFact value when value.PayloadGroup != 0:
            {
                var group = await ReadGroupAsync(value.PayloadGroup).ConfigureAwait(false);
                var item = manifest.Items[ManifestIndex(group.ManifestItemId)];
                if (group.SourceId != value.SourceId || group.GroupKind != ProfileTransferCaptureGroupKind.DocumentPayload ||
                    group.SourceRole != value.Role || item.PlaintextLength != value.PortableLogicalLength ||
                    item.PlaintextSha256 != value.PortableLogicalSha256) throw Invalid();
                holds |= ProfileTransferRestoreInputHold.DocumentCarrierRelationsNotImplemented; break;
            }
            case ProfileTransferCaptureRootObservation value:
                CaptureMailManagedRoot(value);
                if (value.Capability != ProfileTransferCaptureCapability.Supported || value.Storage is ProfileTransferCaptureStorage.Unobserved or ProfileTransferCaptureStorage.Unavailable ||
                    value.Unqualified is > 0 || value.HistoryMissing is > 0)
                    holds |= ProfileTransferRestoreInputHold.SourceReportsIncompleteCoverage;
                break;
            case ProfileTransferCaptureTarget value:
            {
                if (value.TargetOrdinal != targets) throw Invalid();
                await WriteSyntaxSlotAsync(targetsFile!, targets++, value, schema).ConfigureAwait(false);
                if (value is ProfileTransferCapturePackTarget pack)
                {
                    var group = await ReadGroupAsync(pack.PayloadGroup).ConfigureAwait(false);
                    if (group.GroupKind != ProfileTransferCaptureGroupKind.AssetPack || group.ManifestItemId != pack.ManifestItemId) throw Invalid();
                    await AppendIndexAsync(ManifestIndex(pack.ManifestItemId), pack.RecordOrdinal, pack.TargetOrdinal, 1, pack.PayloadGroup).ConfigureAwait(false);
                    if (pack.Root == ProfileTransferAssetRootKind.ContactPhotoCache &&
                        pack.Type == ProfileTransferAssetType.AuthenticatedPhotoSidecar && pack.Schema == 2 &&
                        group.SourceRole == ProfileTransferDocumentRole.Current)
                        photoCurrentGraphDeclared = true;
                }
                else if (value is ProfileTransferCaptureRulesEpisodeTarget rules)
                {
                    var group = await ReadGroupAsync(rules.PayloadGroup).ConfigureAwait(false);
                    var item = manifest.Items[ManifestIndex(rules.ManifestItemId)];
                    if (group.GroupKind != ProfileTransferCaptureGroupKind.RulesHistory || group.ManifestItemId != rules.ManifestItemId ||
                        item.Kind != ProfileTransferPayloadKind.WholeOriginalHistoryArchive || item.PayloadSchemaVersion != rules.Schema ||
                        item.PlaintextLength != rules.PlaintextLength || item.PlaintextSha256 != rules.PlaintextSha256) throw Invalid();
                    await AppendIndexAsync(ManifestIndex(rules.ManifestItemId), rules.EpisodeOrdinal, rules.TargetOrdinal, 3, rules.PayloadGroup).ConfigureAwait(false);
                }
                else if (value is ProfileTransferCaptureSoundTarget sound)
                {
                    var group = await ReadGroupAsync(sound.PayloadGroup).ConfigureAwait(false);
                    var item = manifest.Items[ManifestIndex(sound.ManifestItemId)];
                    if (group.GroupKind != ProfileTransferCaptureGroupKind.SoundItem || group.ManifestItemId != sound.ManifestItemId ||
                        item.Kind != sound.ManifestKind || item.PayloadSchemaVersion != sound.Schema ||
                        item.PlaintextLength != sound.CanonicalWaveLength || item.PlaintextSha256 != sound.CanonicalWaveSha256) throw Invalid();
                    await AppendIndexAsync(ManifestIndex(sound.ManifestItemId), -1, sound.TargetOrdinal, 2, sound.PayloadGroup).ConfigureAwait(false);
                }
                break;
            }
            case ProfileTransferCaptureAliasDefinition value:
            {
                var target = await ReadTargetAsync(value.TargetOrdinal).ConfigureAwait(false);
                if (value.AliasSpace == ProfileTransferCaptureAliasSpace.DocumentAsset && target is not ProfileTransferCaptureSoundTarget) throw Invalid();
                if (value.AliasSpace is ProfileTransferCaptureAliasSpace.SqlHistory or ProfileTransferCaptureAliasSpace.DocumentHistory)
                    holds |= ProfileTransferRestoreInputHold.HistoricalRelationsNotImplemented;
                break;
            }
            case ProfileTransferCaptureAssetOccurrence value:
                await CheckLocatorAsync(value.Locator).ConfigureAwait(false); break;
            case ProfileTransferCaptureParentEdge value:
                await CheckLocatorAsync(value.Child).ConfigureAwait(false); await CheckLocatorAsync(value.Parent).ConfigureAwait(false); break;
            case ProfileTransferCaptureParentObservation value:
                await CheckLocatorAsync(value.Locator).ConfigureAwait(false); break;
            case ProfileTransferCaptureHistoricalOccurrence value:
                await CheckLocatorAsync(value.Locator).ConfigureAwait(false);
                holds |= ProfileTransferRestoreInputHold.HistoricalRelationsNotImplemented; break;
            case ProfileTransferCaptureProjectionObservation value:
                await CheckLocatorAsync(value.Locator).ConfigureAwait(false); break;
        }
    }
    private async Task CheckLocatorAsync(ProfileTransferCaptureLocator value)
    {
        var group = await ReadGroupAsync(value.PayloadGroup).ConfigureAwait(false);
        if (group.SourceId != value.SourceId)
        {
            // Real MailSql rows also refer to transformed RulesHistory payloads.
            // Preserve the original coordinate and hold its unimplemented join.
            if (value.Carrier != ProfileTransferCaptureCarrier.Sql || group.GroupKind != ProfileTransferCaptureGroupKind.RulesHistory ||
                families![value.SourceId] != (byte)ProfileTransferCaptureSourceFamily.MailSql ||
                families[group.SourceId] != (byte)ProfileTransferCaptureSourceFamily.RulesSql) throw Invalid();
            holds |= ProfileTransferRestoreInputHold.HistoricalRelationsNotImplemented; return;
        }
        holds |= value.Carrier switch
        {
            ProfileTransferCaptureCarrier.Sql => ProfileTransferRestoreInputHold.SqlCarrierRelationsNotImplemented,
            ProfileTransferCaptureCarrier.Document => ProfileTransferRestoreInputHold.DocumentCarrierRelationsNotImplemented,
            ProfileTransferCaptureCarrier.Task => ProfileTransferRestoreInputHold.TaskCarrierRelationsNotImplemented,
            _ => ProfileTransferRestoreInputHold.OtherPayloadSyntaxNotImplemented
        };
    }
    private readonly record struct TargetIndex(int Item, long Record, long Target, int Kind, uint Group);
    private void PutIndex(TargetIndex value, byte[] bytes)
    {
        Array.Clear(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value.Item);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(4), value.Record);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(12), value.Target);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(20), value.Kind);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), value.Group);
    }
    private TargetIndex GetIndex(byte[] bytes)
    {
        var result = new TargetIndex(BinaryPrimitives.ReadInt32LittleEndian(bytes), BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(4)),
            BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(12)), BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(20)), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24)));
        if (result.Item < 0 || result.Item >= manifest.Items.Count || result.Target < 0 || result.Target >= targets ||
            result.Kind is not (1 or 2 or 3) || result.Group == 0 || result.Group > groups || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(28)) != 0) throw Invalid();
        return result;
    }
    private async Task AppendIndexAsync(int item, long record, long target, int kind, uint group)
    { PutIndex(new(item, record, target, kind, group), indexControl!); await indexA!.WriteAsync(checked(targetIndexCount++ * IndexBytes), indexControl!).ConfigureAwait(false); }
    private static int CompareIndex(TargetIndex a, TargetIndex b)
    { var cmp = a.Item.CompareTo(b.Item); return cmp == 0 ? a.Record.CompareTo(b.Record) : cmp; }
    private async Task SortTargetsAsync(CancellationToken token)
    {
        var input = indexA!; var output = indexB!;
        for (long width = 1; width < targetIndexCount; width = checked(width * 2))
        {
            for (long begin = 0; begin < targetIndexCount; begin = checked(begin + 2 * width))
            {
                var left = begin; var leftEnd = Math.Min(begin + width, targetIndexCount);
                var right = leftEnd; var rightEnd = Math.Min(begin + 2 * width, targetIndexCount); var destination = begin;
                while (left < leftEnd || right < rightEnd)
                {
                    token.ThrowIfCancellationRequested(); var chooseLeft = right == rightEnd;
                    if (left < leftEnd && right < rightEnd)
                    {
                        await input.ReadAsync(checked(left * IndexBytes), indexLeft!).ConfigureAwait(false);
                        await input.ReadAsync(checked(right * IndexBytes), indexRight!).ConfigureAwait(false);
                        var cmp = CompareIndex(GetIndex(indexLeft!), GetIndex(indexRight!)); if (cmp == 0) throw Invalid(); chooseLeft = cmp < 0;
                    }
                    else if (left == leftEnd) chooseLeft = false;
                    var ordinal = chooseLeft ? left++ : right++;
                    await input.ReadAsync(checked(ordinal * IndexBytes), indexControl!).ConfigureAwait(false);
                    await output.WriteAsync(checked(destination++ * IndexBytes), indexControl!).ConfigureAwait(false);
                }
            }
            (input, output) = (output, input);
        }
        orderedIndex = input;
    }
    private async Task<TargetIndex?> IndexAtAsync(long position)
    {
        if (position == targetIndexCount) return null;
        await orderedIndex!.ReadAsync(checked(position * IndexBytes), indexControl!).ConfigureAwait(false); return GetIndex(indexControl!);
    }
    private async Task ValidateReferencedItemsAsync(int observations, CancellationToken token)
    {
        var indexPosition = 0L;
        for (var i = 0; i < manifest.Items.Count; i++)
        {
            if (i == observations) continue; token.ThrowIfCancellationRequested();
            if (await FindDeclaredComposerFactAsync(i).ConfigureAwait(false) >= 0)
            {
                // Defer only the genuine DocumentPayload WholeItem definition11
                // Composer candidate before its first source claim/extraction.
                var pendingComposer = await IndexAtAsync(indexPosition).ConfigureAwait(false);
                if (pendingComposer is { } unexpectedComposer && unexpectedComposer.Item <= i) throw Invalid();
                continue;
            }
            if (manifest.Items[i].Kind is (ProfileTransferPayloadKind.PrivateDocumentArchive or
                    ProfileTransferPayloadKind.PortableConfigurationArchive) &&
                itemKinds![i] != 2 && TaskSourceForItem(i) is null)
            {
                // The genuine TPDD writer declares kind5. Defer it alongside
                // existing kind9 before this first extraction; never reset claims.
                // Claim/extract these actual items once, after target traversal
                // and SQL joins release the shared scalar scratch. No resetting
                // ordinary source claims or second authenticated extraction.
                var pending = await IndexAtAsync(indexPosition).ConfigureAwait(false);
                if (pending is { } unexpected && unexpected.Item <= i) throw Invalid();
                continue;
            }
            await ExtractAsync(i).ConfigureAwait(false);
            if (manifest.Items[i].Kind == ProfileTransferPayloadKind.PortableAssetPack)
            { indexPosition = await ReadPackAsync(i, indexPosition, token).ConfigureAwait(false); }
            else if (itemKinds![i] == 2)
            {
                var entry = await IndexAtAsync(indexPosition).ConfigureAwait(false);
                if (entry is not { } target || target.Item != i || target.Record != -1 || target.Kind != 2) throw Invalid();
                _ = await ReadTargetAsync(target.Target).ConfigureAwait(false);
                await ReadSoundAsync(token).ConfigureAwait(false); indexPosition++; soundTargets++;
            }
            else if (manifest.Items[i].Kind == ProfileTransferPayloadKind.WholeOriginalHistoryArchive && rulesItemGroups![i] != 0)
                indexPosition = await ReadRulesItemAsync(i, indexPosition, token).ConfigureAwait(false);
            else if ((manifest.Items[i].Kind == ProfileTransferPayloadKind.LogicalMailboxData ||
                manifest.UsesTrackedSendSyntax && manifest.Items[i].Kind == ProfileTransferPayloadKind.NonRunnableProviderQueueArchive) &&
                sqlTableSlots![i] >= 0)
                await ReadSqlTableAsync(i, token).ConfigureAwait(false);
            else if (manifest.Items[i].Kind == ProfileTransferPayloadKind.PortableConfigurationArchive && TaskSourceForItem(i) is { } taskSource)
                await ReadTaskContainerAsync(i, taskSource, token).ConfigureAwait(false);
            else
            {
                // Whole item has already been reauthenticated by the actual E7
                // extractor. Its semantic decoder/coordinate join is explicitly
                // withheld, rather than accepting a guessed generic format.
                if (manifest.Items[i].Kind == ProfileTransferPayloadKind.LogicalMailboxData)
                {
                    sqlBindingsComplete = false;
                    holds |= ProfileTransferRestoreInputHold.SqlCarrierRelationsNotImplemented;
                }
                holds |= ProfileTransferRestoreInputHold.OtherPayloadSyntaxNotImplemented;
            }
            await CloseCurrentPayloadAsync().ConfigureAwait(false);
            MarkHistoryPayloadClosed(i);
            var next = await IndexAtAsync(indexPosition).ConfigureAwait(false);
            if (next is { } remaining && remaining.Item <= i) throw Invalid();
        }
        if (indexPosition != targetIndexCount) throw Invalid();
        await FinalizeBodyCoverageAsync(token).ConfigureAwait(false);
        RequireTaskItemCoverage();
    }
    private async Task<long> ReadPackAsync(int item, long position, CancellationToken token)
    {
        var input = payloadRead ?? throw Invalid(); input.Reset();
        var reader = ProfileTransferAssetPackCodec.CreateReader(packControl!, packChunk!);
        var header = await reader.ReadHeaderAsync(input.ReadForPackAsync, token).ConfigureAwait(false);
        if (header.Root == ProfileTransferAssetRootKind.MailOutcomeHistory && !ProfileTransferCaptureArchiveCodec.HasMailOutcomeHistorySyntax(observationSummary?.Header.SchemaVersion)) throw Invalid();
        async Task Content(ProfileTransferAssetRecordHeader record, ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested(); CaptureBodyContentLimits(item,header,record,bytes.Length);ActualRecordHash().AppendData(bytes.Span);
            await CapturePhotoContentAsync(item, header, record, bytes, ct).ConfigureAwait(false);
            CaptureHistoryContent(item, header, record, bytes, ct);
        }
        Task<string> Digest(ProfileTransferAssetRecordHeader record, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var digest = ActualRecordHash().GetHashAndReset();
            try { return Task.FromResult(Convert.ToHexStringLower(digest)); }
            finally { CryptographicOperations.ZeroMemory(digest); }
        }
        while (await reader.ReadNextRecordAsync(input.ReadForPackAsync, Content, Digest, token).ConfigureAwait(false) is { } record)
        {
            var entry = await IndexAtAsync(position).ConfigureAwait(false);
            if (entry is not { } index || index.Item != item || index.Record != record.Header.RecordOrdinal || index.Kind != 1) throw Invalid();
            var actual = await ReadTargetAsync(index.Target).ConfigureAwait(false);
            if (actual is not ProfileTransferCapturePackTarget target || target.PayloadGroup != index.Group || target.ManifestItemId != manifest.Items[item].ItemId ||
                target.OperationNamespace != header.ArchiveOperationNamespace || target.Root != header.Root || target.RecordOrdinal != record.Header.RecordOrdinal ||
                target.Type != record.Header.Type || target.Disposition != record.Header.ReferenceDisposition || target.Schema != record.Header.PortableContentSchemaVersion ||
                target.PlaintextLength != record.Terminal.ActualPlaintextLength || target.PlaintextSha256 != record.Terminal.PlaintextSha256) throw Invalid();
            await CompletePhotoRecordAsync(item, header, record, target, token).ConfigureAwait(false);
            await CompleteHistoryRecordAsync(item, header, record, target, token).ConfigureAwait(false);
            CompleteBodyPackRecord(item,header,record);
            await CaptureMailPackRecordAsync(item, target).ConfigureAwait(false);
            // Complete Current photo graphs settle after the actual SQL and TPDD
            // borrowers; the final owned record scan retains every unsupported hold.
            if (header.Root == ProfileTransferAssetRootKind.HistoricalRecovery)
                holds |= ProfileTransferRestoreInputHold.HistoricalRelationsNotImplemented;
            position++; packRecords++;
        }
        var actualSummary = reader.KnownSummary ?? throw Invalid();
        if (actualSummary.Terminal.CompleteEncodedPackLength != manifest.Items[item].PlaintextLength) throw Invalid();
        CompletePhotoPack(item, actualSummary);
        if(SelectedBodyCoverage&&header.Root==ProfileTransferAssetRootKind.ManagedMailboxBlob)
        {if(coverageBodyItem>=0&&coverageBodyItem!=item)throw Invalid();coverageBodyItem=item;}
        if(SelectedBodyCoverage&&header.Root==ProfileTransferAssetRootKind.MailOutcomeHistory&&
            (coverageTerminal is null||actualSummary.Terminal.RecordCount!=checked(historyCount+1)))throw Invalid();
        await JoinActualCopiedReadAsync(input).ConfigureAwait(false);
        return position;
    }
    private async Task ReadSoundAsync(CancellationToken token)
    {
        var input = payloadRead ?? throw Invalid(); input.Reset();
        await ExactPayloadAsync(packControl!.AsMemory(0, 44), token).ConfigureAwait(false);
        NotificationSoundAssets.ValidateTransferredCanonicalWaveHeader(packControl.AsSpan(0, 44), manifest.Items[currentItem].PlaintextLength);
        long bytes = 44;
        while (await input.ReadCopiedAsync(packChunk!, token).ConfigureAwait(false) is var n && n != 0) bytes = checked(bytes + n);
        if (bytes != manifest.Items[currentItem].PlaintextLength) throw Invalid();
        await JoinActualCopiedReadAsync(input).ConfigureAwait(false);
    }
}
