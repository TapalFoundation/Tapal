using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    private PrivateFile? rulesFile, orderedRulesIndex;
    private byte[]? rulesControl, rulesWire;
    private uint[]? rulesItemGroups;
    private bool[]? rulesDecodedItems;
    private long[]? rulesOutcomeSlots;
    private long rulesFacts, rulesWitnesses, rulesIndexCount;
    private long rulesItemsValidated, rulesEpisodesValidated, rulesCoordinatesValidated, rulesModelCharge;
    private bool rulesFactsFrozen, rulesBindingsComplete = true;
    private ProfileTransferQueuedProjection? rulesProjection;
    private ProfileTransferRulesArchiveData? rulesModel;
    private Task? rulesProjectionClose;
    // Conservative fixed allowance for the shared TPRA grammar descriptors,
    // held independently of each transient decode/model loan. Admission occurs
    // before the first TPRA class touch; it is not a measured runtime heap bound.
    private static long RulesInitialOwnedBytes(int items) => checked(131072L + 65536L + 16384L +
        128L * IntPtr.Size + ProfileTransferCaptureArchiveCodec.MaximumSources * sizeof(long) + items * (sizeof(uint) + sizeof(bool)));
    private void AllocateRulesControls(int count)
    {
        rulesControl = new byte[SlotBytes]; rulesItemGroups = new uint[count]; rulesDecodedItems = new bool[count];
        rulesOutcomeSlots = new long[ProfileTransferCaptureArchiveCodec.MaximumSources]; Array.Fill(rulesOutcomeSlots, -1L);
    }
    private void OpenRulesRelations() { rulesFile = new(this); rulesFile.Open(); }
    private async Task CaptureRulesRecordAsync(ProfileTransferCaptureRecord value, int schema)
    {
        if (rulesFactsFrozen) throw Invalid();
        if (value is ProfileTransferCapturePayloadDeclaration declaration && declaration.GroupKind == ProfileTransferCaptureGroupKind.RulesHistory)
        {
            var item = ManifestIndex(declaration.ManifestItemId);
            if (families![declaration.SourceId] != (byte)ProfileTransferCaptureSourceFamily.RulesSql ||
                manifest.Items[item].Kind != ProfileTransferPayloadKind.WholeOriginalHistoryArchive ||
                declaration.PayloadSchema != 1 || declaration.Selector != ProfileTransferCaptureSelector.WholeItem ||
                declaration.FirstLogicalOrdinal != 0 || declaration.LogicalCount != 1 || rulesItemGroups![item] != 0) throw Invalid();
            rulesItemGroups[item] = declaration.GroupOrdinal;
            if (!ProfileTransferCaptureArchiveCodec.HasRulesEpisodeSyntax(schema)) rulesBindingsComplete = false;
            return;
        }
        var retain = value is ProfileTransferCaptureRulesEpisodeCorrespondence;
        if (value is ProfileTransferCaptureTableObservation table && table.PayloadGroup != 0)
            retain = (await ReadGroupAsync(table.PayloadGroup).ConfigureAwait(false)).GroupKind == ProfileTransferCaptureGroupKind.RulesHistory;
        if (value is ProfileTransferCaptureSourceOutcome outcome && families![outcome.SourceId] == (byte)ProfileTransferCaptureSourceFamily.RulesSql)
        {
            if (rulesOutcomeSlots![outcome.SourceId] >= 0 || outcome.StateFamily != ProfileTransferCaptureStateFamily.RulesSql) throw Invalid();
            rulesOutcomeSlots[outcome.SourceId] = rulesFacts; retain = true;
        }
        if (retain)
        { await WriteSyntaxSlotAsync(rulesFile!, rulesFacts, value, schema).ConfigureAwait(false); rulesFacts++; }
    }
    private void FreezeRulesFacts() => rulesFactsFrozen = true;
    private async Task<ProfileTransferCaptureRecord> ReadRulesFactAsync(long slot)
    {
        if (slot < 0 || slot >= rulesFacts) throw Invalid();
        return await ReadSyntaxSlotAsync(rulesFile!, slot, rulesControl!).ConfigureAwait(false);
    }
    private async Task ValidateRulesOutcomeAsync(ProfileTransferRulesArchiveData data, uint groupOrdinal)
    {
        var group = await ReadGroupAsync(groupOrdinal).ConfigureAwait(false);
        var slot = rulesOutcomeSlots![group.SourceId]; if (slot < 0) throw Invalid();
        if (await ReadRulesFactAsync(slot).ConfigureAwait(false) is not ProfileTransferCaptureSourceOutcome outcome ||
            outcome.SourceId != group.SourceId || outcome.HistoryPayloadGroup != groupOrdinal ||
            outcome.OriginalReadState != (byte)data.ReadState || outcome.OriginalFault != (data.SourceFault is { } fault ? (byte)fault : (byte?)null) ||
            outcome.ObservedCatalog != data.MaximumObservedRosterFormat || outcome.ObservedSchemaSha256 != data.SourceCatalogSha256 ||
            outcome.ObservedJournalHead != data.HistoricalJournalHead) throw Invalid();
        if (data.ReadState != RuleOriginalSourceSqlReadState.Complete) rulesBindingsComplete = false;
    }
    private async Task<long> ReadRulesItemAsync(int item, long position, CancellationToken token)
    {
        Exception? first = null; rulesProjectionClose = null;
        try
        {
            var length = manifest.Items[item].PlaintextLength;
            if (length > Array.MaxLength)
            {
                // Whole input Decode cannot represent this managed array. It
                // was already authenticated by E7; do not call it semantic proof.
                rulesBindingsComplete = false; holds |= ProfileTransferRestoreInputHold.OtherPayloadSyntaxNotImplemented;
                while (await IndexAtAsync(position).ConfigureAwait(false) is { } skipped && skipped.Item == item) position++;
            }
            else
            {
                AdmitMemory(length); rulesModelCharge = length;
                rulesWire = new byte[checked((int)length)]; payloadRead!.Reset();
                await ExactPayloadAsync(rulesWire, token).ConfigureAwait(false);
                if (await payloadRead.ReadCopiedAsync(control!.AsMemory(0, 1), token).ConfigureAwait(false) != 0) throw Invalid();
                var footprint = ProfileTransferRulesArchiveCodec.InspectDecodeFootprint(rulesWire, token);
                AdmitMemory(footprint.ModeledBytes); rulesModelCharge = checked(rulesModelCharge + footprint.ModeledBytes);
                rulesProjection = new(Body, Retirement, Retirement);
                rulesModel = ProfileTransferRulesArchiveCodec.Decode(rulesProjection, rulesWire, token);
                rulesDecodedItems![item] = true;
                var group = rulesItemGroups![item]; await ValidateRulesOutcomeAsync(rulesModel, group).ConfigureAwait(false);
                for (var episode = 0; episode < rulesModel.Episodes.Count; episode++)
                {
                    var actual = rulesModel.Episodes[episode];
                    if (actual.SourceOrdinal != episode) throw Invalid();
                    var format = ProfileTransferRulesArchiveCodec.CopyEpisodeRosterFormat(actual);
                    var next = await IndexAtAsync(position).ConfigureAwait(false); long target = -1;
                    if (next is { } found && found.Item == item && found.Record == episode)
                    {
                        if (found.Kind != 3 || found.Group != group ||
                            await ReadTargetAsync(found.Target).ConfigureAwait(false) is not ProfileTransferCaptureRulesEpisodeTarget stored ||
                            stored.PayloadGroup != group || stored.ManifestItemId != manifest.Items[item].ItemId || stored.Schema != 1 ||
                            stored.EpisodeOrdinal != episode || stored.RosterFormat != format ||
                            stored.PlaintextLength != length || stored.PlaintextSha256 != manifest.Items[item].PlaintextSha256) throw Invalid();
                        target = found.Target; position++; rulesEpisodesValidated++;
                    }
                    else rulesBindingsComplete = false;
                    await AppendRulesWitnessAsync(group, episode, format, target).ConfigureAwait(false);
                }
                if (await IndexAtAsync(position).ConfigureAwait(false) is { } extra && extra.Item == item) throw Invalid();
                rulesItemsValidated++;
            }
        }
        catch (Exception error) { first = error; Body(error); }
        finally
        {
            try { await RetireRulesProjectionAsync().ConfigureAwait(false); }
            catch (Exception error) { Retirement(error); first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return position;
    }
    private Task RetireRulesProjectionAsync() => rulesProjectionClose ??= RetireRulesProjectionActualAsync();
    private async Task RetireRulesProjectionActualAsync()
    {
        try
        {
            if (rulesProjection is { } actual) await actual.DisposeAsync().ConfigureAwait(false);
            if (rulesWire is { } bytes) CryptographicOperations.ZeroMemory(bytes);
            rulesProjection = null; rulesModel = null; rulesWire = null;
            transientMemory = checked(transientMemory - rulesModelCharge); rulesModelCharge = 0;
        }
        catch (Exception error) { Retirement(error); throw; }
    }
    // Dedicated scalar witnesses follow the frozen143B fact prefix. Existing
    // variable SQL selected-row tape is not reused or retrospectively relabelled.
    private readonly record struct RulesWitness(uint Group, int Episode, byte Format, long Target);
    private async Task AppendRulesWitnessAsync(uint group, int episode, byte format, long target)
    {
        var actualControl = indexControl ?? throw Invalid();
        Array.Clear(actualControl); BinaryPrimitives.WriteUInt32LittleEndian(actualControl, group);
        BinaryPrimitives.WriteInt32LittleEndian(actualControl.AsSpan(4), episode); actualControl[8] = format;
        BinaryPrimitives.WriteInt64LittleEndian(actualControl.AsSpan(16), target);
        await rulesFile!.WriteAsync(checked(rulesFacts * SlotBytes + rulesWitnesses * IndexBytes), actualControl).ConfigureAwait(false);
        rulesWitnesses++;
    }
    private async Task<RulesWitness> ReadRulesWitnessAsync(long slot)
    {
        if (slot < 0 || slot >= rulesWitnesses) throw Invalid();
        var actualControl = indexControl ?? throw Invalid();
        await rulesFile!.ReadAsync(checked(rulesFacts * SlotBytes + slot * IndexBytes), actualControl).ConfigureAwait(false);
        var result = new RulesWitness(BinaryPrimitives.ReadUInt32LittleEndian(actualControl),
            BinaryPrimitives.ReadInt32LittleEndian(actualControl.AsSpan(4)), actualControl[8], BinaryPrimitives.ReadInt64LittleEndian(actualControl.AsSpan(16)));
        if (result.Group == 0 || result.Episode < 0 || result.Episode >= RuleOriginalExecutionCodec.MaximumSourceSqlRows ||
            result.Format is not (1 or 2 or 3 or 4 or 5) || result.Target < -1 || result.Target >= targets) throw Invalid(); return result;
    }
    private readonly record struct RulesJoin(long Key, long Element, long Slot, int Kind);
    private static void EncodeRulesJoin(RulesJoin value, byte[] buffer)
    {
        Array.Clear(buffer); BinaryPrimitives.WriteInt64LittleEndian(buffer, value.Key);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(8), value.Element);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(16), value.Slot); BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(24), value.Kind);
    }
    private static RulesJoin DecodeRulesJoin(byte[] buffer) => new(BinaryPrimitives.ReadInt64LittleEndian(buffer),
        BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(8)), BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(16)), BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(24)));
    private static int CompareRulesJoin(RulesJoin left, RulesJoin right)
    {
        var order = left.Key.CompareTo(right.Key); if (order != 0) return order;
        order = left.Element.CompareTo(right.Element); if (order != 0) return order;
        order = left.Kind.CompareTo(right.Kind); return order != 0 ? order : left.Slot.CompareTo(right.Slot);
    }
    private async Task AppendRulesJoinAsync(RulesJoin value)
    { EncodeRulesJoin(value, indexControl!); await indexA!.WriteAsync(checked(rulesIndexCount * IndexBytes), indexControl!).ConfigureAwait(false); rulesIndexCount++; }
    private async Task<RulesJoin> ReadRulesJoinAsync(PrivateFile tape, long slot, byte[] control)
    {
        if (slot < 0 || slot >= rulesIndexCount) throw Invalid();
        await tape.ReadAsync(checked(slot * IndexBytes), control).ConfigureAwait(false); return DecodeRulesJoin(control);
    }
    private static int CompareRulesPhysicalCoordinate(ProfileTransferCaptureRulesEpisodeCorrespondence left,
        ProfileTransferCaptureRulesEpisodeCorrespondence right)
    {
        var order = left.MailSourceId.CompareTo(right.MailSourceId); if (order != 0) return order;
        order = left.SourceTableOrdinal.CompareTo(right.SourceTableOrdinal); if (order != 0) return order;
        order = left.PageOrdinal.CompareTo(right.PageOrdinal); if (order != 0) return order;
        order = left.RowOrdinal.CompareTo(right.RowOrdinal); return order != 0 ? order : left.KeyFieldOrdinal.CompareTo(right.KeyFieldOrdinal);
    }
    private async Task<int> CompareRulesPhysicalJoinAsync(RulesJoin left, RulesJoin right)
    {
        // Two bounded scalar DTOs coexist under the fixed control allowance.
        // Nullable RowID is compared as a declared value inside the physical
        // group, never as a different locator that could hide a contradiction.
        var a = await ReadRulesFactAsync(left.Slot).ConfigureAwait(false) as ProfileTransferCaptureRulesEpisodeCorrespondence ?? throw Invalid();
        var b = await ReadRulesFactAsync(right.Slot).ConfigureAwait(false) as ProfileTransferCaptureRulesEpisodeCorrespondence ?? throw Invalid();
        var order = CompareRulesPhysicalCoordinate(a, b); return order != 0 ? order : left.Slot.CompareTo(right.Slot);
    }
    private async Task SortRulesJoinAsync(CancellationToken token, bool originalCoordinates = false)
    {
        var from = indexA!; var into = indexB!;
        for (long width = 1; width < rulesIndexCount; width = width > rulesIndexCount / 2 ? rulesIndexCount : checked(width * 2))
        {
            for (long begin = 0; begin < rulesIndexCount; begin = checked(begin + Math.Min(checked(2 * width), rulesIndexCount - begin)))
            {
                var left = begin; var middle = checked(begin + Math.Min(width, rulesIndexCount - begin));
                var right = middle; var end = checked(middle + Math.Min(width, rulesIndexCount - middle)); var destination = begin;
                while (left < middle || right < end)
                {
                    token.ThrowIfCancellationRequested(); RulesJoin next;
                    if (left < middle && right < end)
                    {
                        var a = await ReadRulesJoinAsync(from, left, indexLeft!).ConfigureAwait(false);
                        var b = await ReadRulesJoinAsync(from, right, indexRight!).ConfigureAwait(false);
                        var order = originalCoordinates ? await CompareRulesPhysicalJoinAsync(a, b).ConfigureAwait(false) : CompareRulesJoin(a, b);
                        if (order <= 0) { next = a; left++; } else { next = b; right++; }
                    }
                    else next = await ReadRulesJoinAsync(from, left < middle ? left++ : right++, indexControl!).ConfigureAwait(false);
                    EncodeRulesJoin(next, indexControl!); await into.WriteAsync(checked(destination++ * IndexBytes), indexControl!).ConfigureAwait(false);
                }
            }
            (from, into) = (into, from);
        }
        orderedRulesIndex = from;
    }
    private static long RulesTableKey(ushort sourceId, int ordinal) => checked(((long)sourceId << 32) | (uint)ordinal);
    private async Task<ProfileTransferCaptureTableObservation?> FindRulesTableAsync(ushort sourceId, int ordinal)
    {
        var key = RulesTableKey(sourceId, ordinal); long left = 0, right = rulesIndexCount;
        while (left < right)
        {
            var middle = left + (right - left) / 2; var value = await ReadRulesJoinAsync(orderedRulesIndex!, middle, indexControl!).ConfigureAwait(false);
            if (value.Key < key) left = middle + 1; else right = middle;
        }
        if (left == rulesIndexCount) return null;
        var found = await ReadRulesJoinAsync(orderedRulesIndex!, left, indexControl!).ConfigureAwait(false);
        if (found.Key != key) return null;
        return await ReadRulesFactAsync(found.Slot).ConfigureAwait(false) as ProfileTransferCaptureTableObservation ?? throw Invalid();
    }
    private async Task ValidateRulesCoordinateSourceAsync(ProfileTransferCaptureRulesEpisodeCorrespondence value)
    {
        var group = await ReadGroupAsync(value.RulesPayloadGroup).ConfigureAwait(false);
        if (families![value.MailSourceId] != (byte)ProfileTransferCaptureSourceFamily.MailSql ||
            families[group.SourceId] != (byte)ProfileTransferCaptureSourceFamily.RulesSql ||
            group.GroupKind != ProfileTransferCaptureGroupKind.RulesHistory) throw Invalid();
        var table = await FindRulesTableAsync(value.MailSourceId, value.SourceTableOrdinal).ConfigureAwait(false);
        if (table is null) { rulesBindingsComplete = false; return; }
        if (table.KnownTableId != value.KnownTableId || table.PayloadGroup != value.RulesPayloadGroup ||
            value.PageOrdinal >= table.DeliveredPages || value.RowOrdinal >= table.DeliveredRows ||
            !table.HasRowId && value.SourceRowId is not null) throw Invalid();
        var outcome = await ReadSqlOutcomeAsync(value.MailSourceId).ConfigureAwait(false);
        if (outcome.ObservedCatalog is not { } catalog || !ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(catalog))
        { rulesBindingsComplete = false; return; }
        var selected = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(value.KnownTableId, catalog);
        var expected = selected.Policy.Name switch { "rule_original_executions" => 1, "rule_original_preview_captures" => 2, "rule_original_undos" => 3, _ => 0 };
        if (expected == 0 || (expected==1 ? value.RosterFormat!=1 && !(catalog is 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog && value.RosterFormat==4) : expected == 2 ? !RuleOriginalExecutionCodec.IsPreviewCaptureFormat(value.RosterFormat) : expected != value.RosterFormat) ||
            selected.SourceTableOrdinal != value.SourceTableOrdinal ||
            selected.Policy.SchemaSha256 != table.SchemaSha256 || value.KeyFieldOrdinal >= selected.Policy.Columns.Count ||
            selected.Policy.Columns[value.KeyFieldOrdinal].Name != (expected == 3 ? "undo_id" : "execution_id")) throw Invalid();
        if (value.Role != ProfileTransferDocumentRole.Current || value.SourceOccurrence != 0 || value.Observation != ProfileTransferCaptureJoin.Unqualified)
            rulesBindingsComplete = false;
        // Copied table bounds/schema do not reconstruct the original SQL key,
        // per-page row boundary/raw bytes or its physical source read proof.
        holds |= ProfileTransferRestoreInputHold.HistoricalRelationsNotImplemented;
    }
    private async Task ValidateRulesPhysicalBindingsAsync(CancellationToken token)
    {
        rulesIndexCount = 0;
        for (long slot = 0; slot < rulesFacts; slot++)
            if (await ReadRulesFactAsync(slot).ConfigureAwait(false) is ProfileTransferCaptureRulesEpisodeCorrespondence)
                await AppendRulesJoinAsync(new(0, 0, slot, 2)).ConfigureAwait(false);
        await SortRulesJoinAsync(token, originalCoordinates: true).ConfigureAwait(false);
        ProfileTransferCaptureRulesEpisodeCorrespondence? prior = null;
        for (long slot = 0; slot < rulesIndexCount; slot++)
        {
            token.ThrowIfCancellationRequested();
            var entry = await ReadRulesJoinAsync(orderedRulesIndex!, slot, indexControl!).ConfigureAwait(false);
            var value = await ReadRulesFactAsync(entry.Slot).ConfigureAwait(false) as ProfileTransferCaptureRulesEpisodeCorrespondence ?? throw Invalid();
            if (prior is not null && CompareRulesPhysicalCoordinate(prior, value) == 0)
            {
                // Same source/table/page/row/field must keep the same nullable
                // RowID, known table, role/occurrence and actual episode binding.
                // Equal repeated facts remain a truthful incomplete subset.
                if (prior != value) throw Invalid(); rulesBindingsComplete = false;
            }
            prior = value;
        }
    }
    private async Task ValidateRulesMembershipAsync(CancellationToken token)
    {
        rulesIndexCount = 0;
        for (long slot = 0; slot < rulesFacts; slot++)
            if (await ReadRulesFactAsync(slot).ConfigureAwait(false) is ProfileTransferCaptureTableObservation table)
                await AppendRulesJoinAsync(new(RulesTableKey(table.SourceId, table.SourceTableOrdinal), 0, slot, 1)).ConfigureAwait(false);
        await SortRulesJoinAsync(token).ConfigureAwait(false);
        for (long slot = 0; slot < rulesFacts; slot++)
            if (await ReadRulesFactAsync(slot).ConfigureAwait(false) is ProfileTransferCaptureRulesEpisodeCorrespondence coordinate)
                await ValidateRulesCoordinateSourceAsync(coordinate).ConfigureAwait(false);
        // Reuse the existing two index tapes only after real target traversal
        // and SQL joins settled. No per-reference whole item/roster rescan.
        await ValidateRulesPhysicalBindingsAsync(token).ConfigureAwait(false);
        for (var item = 0; item < rulesItemGroups!.Length; item++)
            if (rulesItemGroups[item] != 0 && !rulesDecodedItems![item]) rulesBindingsComplete = false;
        rulesIndexCount = 0;
        for (long slot = 0; slot < rulesWitnesses; slot++)
        { var witness = await ReadRulesWitnessAsync(slot).ConfigureAwait(false); await AppendRulesJoinAsync(new(witness.Group, witness.Episode, slot, 1)).ConfigureAwait(false); }
        for (long slot = 0; slot < rulesFacts; slot++)
            if (await ReadRulesFactAsync(slot).ConfigureAwait(false) is ProfileTransferCaptureRulesEpisodeCorrespondence coordinate)
            {
                var group = await ReadGroupAsync(coordinate.RulesPayloadGroup).ConfigureAwait(false);
                if (!rulesDecodedItems![ManifestIndex(group.ManifestItemId)]) { rulesBindingsComplete = false; continue; }
                await AppendRulesJoinAsync(new(coordinate.RulesPayloadGroup, coordinate.EpisodeOrdinal, slot, 2)).ConfigureAwait(false);
            }
        await SortRulesJoinAsync(token).ConfigureAwait(false);
        RulesWitness? actual = null; ProfileTransferCaptureRulesEpisodeCorrespondence? prior = null;
        long key = -1, episode = -1; var matches = 0;
        for (long slot = 0; slot < rulesIndexCount; slot++)
        {
            var entry = await ReadRulesJoinAsync(orderedRulesIndex!, slot, indexControl!).ConfigureAwait(false);
            if (entry.Key != key || entry.Element != episode)
            {
                if (actual is not null && matches != 1) rulesBindingsComplete = false;
                key = entry.Key; episode = entry.Element; actual = null; prior = null; matches = 0;
            }
            if (entry.Kind == 1)
            { if (actual is not null) throw Invalid(); actual = await ReadRulesWitnessAsync(entry.Slot).ConfigureAwait(false); }
            else
            {
                var coordinate = await ReadRulesFactAsync(entry.Slot).ConfigureAwait(false) as ProfileTransferCaptureRulesEpisodeCorrespondence ?? throw Invalid();
                if (actual is not { } witness || witness.Format != coordinate.RosterFormat || witness.Target != coordinate.TargetOrdinal) throw Invalid();
                if (prior is not null)
                { if (prior != coordinate) throw Invalid(); rulesBindingsComplete = false; }
                else { prior = coordinate; rulesCoordinatesValidated++; }
                matches++;
            }
        }
        if (actual is not null && matches != 1) rulesBindingsComplete = false;
        if (!ProfileTransferCaptureArchiveCodec.HasRulesEpisodeSyntax(manifest.Items[observationItem].PayloadSchemaVersion)) rulesBindingsComplete = false;
        // Finite correlation, never journal completeness/current authority.
        holds |= ProfileTransferRestoreInputHold.HistoricalRelationsNotImplemented;
    }
    private void RetireRulesControls()
    {
        if (rulesControl is not null) CryptographicOperations.ZeroMemory(rulesControl);
        if (rulesItemGroups is not null) Array.Clear(rulesItemGroups);
        if (rulesOutcomeSlots is not null) Array.Clear(rulesOutcomeSlots);
        if (rulesDecodedItems is not null) Array.Clear(rulesDecodedItems);
        rulesControl = null; rulesItemGroups = null; rulesOutcomeSlots = null; rulesDecodedItems = null; rulesFile = orderedRulesIndex = null;
    }
}
