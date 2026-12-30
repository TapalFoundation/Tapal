namespace Tapal.Platform;

internal sealed partial class PhotoContextSpool
{
    private Frame? occurrenceLookupCommand;
    internal void RequireCurrentOccurrenceLookup(ProfileExportOutputRegistry exactRegistry)
    {
        if (!ReferenceEquals(registry, exactRegistry)) throw Held();
        registry.RequirePhotoContextSpool(this); schedule.RequirePhotoOccurrenceReadOwner(this);
        lock (gate)
        {
            if (!created || !contextFrozen || closing || !IsCurrentConsumer() ||
                occurrenceLookupCommand is not { Active: true, Command: true } actual ||
                !ReferenceEquals(command, actual)) throw Held();
            for (var frame = current.Value; frame is not null; frame = frame.Parent)
                if (ReferenceEquals(frame, actual)) return;
        }
        throw Held();
    }

    internal sealed partial class ContextRead
    {
        // One genuine retained source pass, then a logarithmic numeric lookup.
        // Borrowed bytes are the unchanged, authenticated private kind6 frame.
        // Its RowID retains every signed Int64 value, including -1 when present.
        internal Task<bool> ReadNextCurrentSqlPhotoOccurrenceBindingAsync(
            ProfileExportAssetLedger.LedgerReader actualSource,
            Func<ProfileExportAssetLedger.LedgerReader.CurrentSqlPhotoOccurrence,
                ReadOnlyMemory<byte>, CancellationToken, Task> actualBorrower,
            CancellationToken token)
        {
            Require(); ArgumentNullException.ThrowIfNull(actualSource);
            ArgumentNullException.ThrowIfNull(actualBorrower); token.ThrowIfCancellationRequested();
            spool.RequireNotCurrentCommand();
            // Before explicit internal callback/frame/bridge/scalar factories.
            spool.schedule.ReservePhotoOccurrenceReadOwner(spool);
            return RunContextCommandAsync(-1, async command =>
            {
                Require();
                lock (spool.gate)
                {
                    if (spool.occurrenceLookupCommand is not null) throw Held();
                    spool.occurrenceLookupCommand = command;
                }
                try
                {
                    var actual = actualSource.RunNextCurrentSqlPhotoOccurrenceAsync(spool, async (query, cancellation) =>
                    {
                        Require(); query.Require(spool.registry);
                        var index = await spool.FindCurrentSqlPhotoBindingAsync(command, query, cancellation).ConfigureAwait(false);
                        await spool.BorrowFactAsync(command, 0, index, async (bytes, borrowedToken) =>
                        {
                            try
                            {
                                Require(); query.Require(spool.registry);
                                var header = ReadHeader(bytes.Span, spool.Nonce);
                                if (header.Kind != FactKind.SqlOccurrenceBinding || header.SourceNamespace != 0 ||
                                    header.SourceRole != 1 || header.SourceSlot != 0 || header.Catalog != query.Catalog ||
                                    header.Table != query.Table || header.SourceRow != query.SourceRow ||
                                    header.Occurrence != query.CopyActualSource(spool.registry).TapeOffset) throw Held();
                                var borrowed = actualBorrower(query, bytes, borrowedToken); command.Child = borrowed;
                                await borrowed.ConfigureAwait(false);
                            }
                            finally { bytes = default; }
                        }, cancellation).ConfigureAwait(false);
                    }, token);
                    command.Child = actual;
                    return await actual.ConfigureAwait(false);
                }
                finally { lock (spool.gate) spool.occurrenceLookupCommand = null; }
            }, token);
        }
    }

    private async Task<Index> FindCurrentSqlPhotoBindingAsync(Frame command,
        ProfileExportAssetLedger.LedgerReader.CurrentSqlPhotoOccurrence query, CancellationToken token)
    {
        RequireCurrentOccurrenceLookup(registry); query.Require(registry);
        long low = 0, high = contextIndexes;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            await ReadFullyAsync(command, 1, checked(middle * IndexBytes), indexA!, token).ConfigureAwait(false);
            var candidate = DecodeIndex(indexA!);
            if (await CompareCurrentSqlPhotoBindingAsync(command, candidate, query, token).ConfigureAwait(false) < 0)
                low = middle + 1;
            else high = middle;
        }
        if (low == contextIndexes) throw Held();
        await ReadFullyAsync(command, 1, checked(low * IndexBytes), indexA!, token).ConfigureAwait(false);
        var found = DecodeIndex(indexA!);
        if (await CompareCurrentSqlPhotoBindingAsync(command, found, query, token).ConfigureAwait(false) != 0 ||
            found.Occurrence != query.CopyActualSource(registry).TapeOffset) throw Held();
        // Current contacts/removal pointers have one actual photo column per
        // row. Reject any duplicate tuple instead of an unbounded tie scan.
        if (low + 1 < contextIndexes)
        {
            await ReadFullyAsync(command, 1, checked((low + 1) * IndexBytes), indexA!, token).ConfigureAwait(false);
            if (await CompareCurrentSqlPhotoBindingAsync(command, DecodeIndex(indexA!), query, token).ConfigureAwait(false) == 0)
                throw Held();
        }
        return found;
    }

    private async Task<int> CompareCurrentSqlPhotoBindingAsync(Frame command, Index candidate,
        ProfileExportAssetLedger.LedgerReader.CurrentSqlPhotoOccurrence query, CancellationToken token)
    {
        var compared = candidate.Namespace.CompareTo(0L); if (compared != 0) return compared;
        compared = candidate.Kind.CompareTo((ushort)FactKind.SqlOccurrenceBinding); if (compared != 0) return compared;
        // Kind6 has no account/contact/native key; preserve the original sort.
        if (candidate.Flags != 0 || candidate.KeyCount != 0 || candidate.Length != HeaderBytes) throw Held();
        var header = await ReadPrefixAsync(command, 0, candidate.Offset, headerA!, token).ConfigureAwait(false);
        if (header.Kind != FactKind.SqlOccurrenceBinding || header.SourceNamespace != candidate.Namespace ||
            header.SourceRole != 1 || header.Ordinal != candidate.Ordinal || header.Length != candidate.Length ||
            header.Occurrence != candidate.Occurrence) throw Held();
        compared = header.SourceSlot.CompareTo(0); if (compared != 0) return compared;
        compared = header.Catalog.CompareTo(query.Catalog); if (compared != 0) return compared;
        compared = header.Table.CompareTo(query.Table); if (compared != 0) return compared;
        return header.SourceRow.CompareTo(query.SourceRow);
    }
}
