using System.Security.Cryptography;
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

public sealed partial class ProfileExportAssetLedger
{
    private DocumentSoundAliases? documentSoundAliases;
    // At most one failed serial witness survives; the preheld issuer capacity
    // remains Registry-owned through actual close, including uncertain callback B.
    private LedgerReader.DocumentSoundLeafBorrow? failedDocumentSoundLeafBorrow;

    // The real registered Ledger holds this finite issuer before any configured
    // source factory. Namespace/alias data is never a source or output token.
    internal void ReserveDocumentSoundAliases()
    {
        RequireNotCurrentUse(); RequireOutputRegistry(registry);
        lock (gate)
        {
            if (documentSoundAliases is not null || closing || created || referencesSealed ||
                firstBody is not null || firstRetirement is not null || soundGroup is not null || receipts != 0) throw Held();
            registry.ReserveDocumentSoundAliasOwnership(this);
            // Credit precedes both fixed arrays, nonce/string overlap and issuer.
            documentSoundAliases = new DocumentSoundAliases(this);
        }
    }

    private sealed class DocumentSoundAliases
    {
        private readonly ProfileExportAssetLedger actual;
        private readonly NotificationSoundAssets.ProfileSoundCapture.SoundOutput?[] outputs = new NotificationSoundAssets.ProfileSoundCapture.SoundOutput?[8];
        private readonly long[] aliases = new long[8];
        private string? prefix;
        private int count;
        internal DocumentSoundAliases(ProfileExportAssetLedger actual)
        {
            this.actual = actual;
            Span<byte> nonce = stackalloc byte[32];
            try
            {
                RandomNumberGenerator.Fill(nonce);
                prefix = "d_" + Convert.ToHexStringLower(nonce) + "_";
            }
            finally { CryptographicOperations.ZeroMemory(nonce); }
        }
        internal void NoteSettled(NotificationSoundAssets.ProfileSoundCapture.SoundOutput output)
        {
            // Called under the exact Ledger gate, only after the real source
            // locator/closed output/key check and physical receipt append succeed.
            var group = actual.soundGroup ?? throw Held();
            group.RequireOutput(output); if (!ReferenceEquals(output.Group, group) || prefix is null) throw Held();
            for (var index = 0; index < count; index++)
                if (ReferenceEquals(outputs[index], output)) return;
            if (count >= outputs.Length) throw Held();
            var positive = checked((long)count + 1); // Issued sequence, not item/native ordinal.
            outputs[count] = output; aliases[count] = positive; count++;
        }
        internal long RequireAlias(NotificationSoundAssets.ProfileSoundCapture.SoundOutput output)
        {
            if (prefix is null) throw Held();
            for (var index = 0; index < count; index++)
                if (ReferenceEquals(outputs[index], output) && aliases[index] > 0) return aliases[index];
            throw Held();
        }
        internal CapturedDocumentSoundNamespace CopyNamespace()
        {
            if (prefix is null) throw Held();
            return new(prefix, count);
        }
        internal void Clear()
        {
            Array.Clear(outputs); Array.Clear(aliases); prefix = null; count = 0;
            // Arrays remain conservatively charged for Registry lifetime even
            // after the exact successful Ledger close severs this issuer.
        }
    }

    internal readonly record struct CapturedDocumentSoundNamespace(string Prefix, long AliasGroups);
    internal sealed record PortableDocumentSoundMatchedRelation(OccurrenceLocator Source, OccurrenceLayout Occurrence,
        SoundItemReference Item, long MetadataLocator, long AliasOrdinal);

    private NotificationSoundAssets.ProfileSoundCapture.SoundOutput RequireDocumentSoundReceiptOutput(int actualItemOrdinal)
    {
        NotificationSoundAssets.ProfileSoundCapture.SoundOutput? found = null;
        foreach (var output in soundOutputs)
        {
            if (output is null) continue;
            var known = output.RequireClosedKnown(registry);
            if (known.ItemOrdinal != actualItemOrdinal) continue;
            if (found is not null && !ReferenceEquals(found, output)) throw Held();
            found = output;
        }
        return found ?? throw Held();
    }

    public sealed partial class LedgerReader
    {
        internal Task<CapturedDocumentSoundNamespace> ReadActualDocumentSoundNamespaceAsync(CancellationToken token)
        {
            RequireCurrent(); return owner.RunCommandAsync(null, null, _ =>
            {
                RequireFinalDocumentSoundRead();
                return Task.FromResult((owner.documentSoundAliases ?? throw Held()).CopyNamespace());
            }, token);
        }
        private void RequireFinalDocumentSoundRead()
        {
            RequireCurrent();
            if (owner.globalCapturePhase is null || !owner.selectedFinal || !owner.matchesSealed ||
                owner.documentSoundAliases is null || checked(owner.physicalPackReceipts + owner.physicalSoundReceipts) != owner.receipts)
                throw Held();
        }
        internal Task<PortableDocumentSoundMatchedRelation?> ReadNextDocumentSoundMatchedRelationAsync(CancellationToken token) =>
            ReadNextDocumentSoundMatchedRelationCoreAsync(null, token);

        // Exact same real final receipt walk; only this callback may observe the
        // original closed leaf while its source-issued command/view is live.
        internal Task<PortableDocumentSoundMatchedRelation?> ReadNextDocumentSoundMatchedRelationWithLeafAsync(
            Func<DocumentSoundLeafBorrow, CancellationToken, Task> actualBorrower, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(actualBorrower);
            return ReadNextDocumentSoundMatchedRelationCoreAsync(actualBorrower, token);
        }

        private DocumentSoundLeafBorrow? currentDocumentSoundLeafBorrow;
        internal sealed class DocumentSoundLeafBorrow
        {
            private LedgerReader? reader;
            private Frame? command;
            private PortableDocumentSoundMatchedRelation? relation;
            private NotificationSoundAssets.ProfileSoundCapture.SoundOutput? output;
            private bool live = true;
            private DocumentSoundLeafBorrow(LedgerReader reader, Frame command,
                PortableDocumentSoundMatchedRelation relation, NotificationSoundAssets.ProfileSoundCapture.SoundOutput output)
            { this.reader = reader; this.command = command; this.relation = relation; this.output = output; }
            internal static DocumentSoundLeafBorrow Reserve(LedgerReader reader, Frame command,
                PortableDocumentSoundMatchedRelation relation, NotificationSoundAssets.ProfileSoundCapture.SoundOutput output) =>
                new(reader, command, relation, output);
            internal void RequireActualSource(ProfileExportOutputRegistry exactRegistry)
            {
                var actual = reader ?? throw Held(); var issued = command ?? throw Held();
                actual.RequireFinalDocumentSoundRead(); actual.owner.RequireOutputRegistry(exactRegistry);
                if (!live || !ReferenceEquals(actual.currentDocumentSoundLeafBorrow, this) ||
                    !ReferenceEquals(actual.owner.command, issued) || !issued.Active || issued.Consumer ||
                    !ReferenceEquals(issued.Owner, actual.owner) || relation is null || output is null) throw Held();
                for (var frame = current.Value; frame is not null; frame = frame.Parent)
                    if (ReferenceEquals(frame, issued)) return;
                throw Held();
            }
            internal NotificationSoundAssets.ProfileSoundCapture.SoundOutput RequireActualOutput(ProfileExportOutputRegistry exactRegistry)
            { RequireActualSource(exactRegistry); output!.RequireClosedKnown(exactRegistry); return output; }
            internal long CopyActualAliasOrdinal(ProfileExportOutputRegistry exactRegistry)
            { RequireActualSource(exactRegistry); return relation!.AliasOrdinal; }
            internal string CopyExactImportedSoundLeaf(ProfileExportOutputRegistry exactRegistry)
            {
                var actualOutput = RequireActualOutput(exactRegistry);
                return actualOutput.ActualSourceLeafName;
            }
            // Only the actual privately retained command is supplied here;
            // callbacks receive neither this identity nor a close capability.
            internal void Close(Frame exactCommand, bool severKnownReferences)
            {
                if (!ReferenceEquals(command, exactCommand)) throw Held();
                live = false;
                if (severKnownReferences) { reader = null; command = null; relation = null; output = null; }
            }
        }

        private async Task<PortableDocumentSoundMatchedRelation?> ReadNextDocumentSoundMatchedRelationCoreAsync(
            Func<DocumentSoundLeafBorrow, CancellationToken, Task>? actualBorrower, CancellationToken token)
        {
            RequireFinalDocumentSoundRead();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var sorted = await ReadNextSortedAsync(token).ConfigureAwait(false);
                if (sorted is null) return null;
                if (sorted.Value.Receipt is not { } receipt) continue;
                var packed = unchecked((ulong)receipt.PackRecordLocator); var tag = packed >> 56;
                if (tag != SoundItemTag)
                {
                    // The distinct global reader accepts genuine photo and all
                    // managed material tags without changing the ordinary reader.
                    if (tag == 0 || tag > byte.MaxValue || !Enum.IsDefined((ProfileTransferAssetType)(byte)tag)) throw Held();
                    continue;
                }
                return await owner.RunCommandAsync<PortableDocumentSoundMatchedRelation>(null, null, async command =>
                {
                    RequireFinalDocumentSoundRead();
                    var layout = await owner.ReadHeaderAsync(receipt.Source.Offset, owner.headerA.Bytes, token).ConfigureAwait(false);
                    if (layout.Source.Carrier != CarrierKind.Document || layout.Source.Root != RootKind.ImportedNotificationSounds ||
                        layout.Type != AssetType.ImportedWave || layout.Presence != Presence.Value || layout.ExistingAliasOrdinal != 0 ||
                        layout.TupleLength != 64 || layout.Encoding is not (KeyEncoding.Utf8 or KeyEncoding.Utf16LittleEndian or KeyEncoding.Utf16BigEndian) ||
                        receipt.MetadataLocator != checked(receipt.Source.Offset + 48 + layout.KeyLength) ||
                        (packed & 0x00ffffffffffffffUL) > int.MaxValue) throw Held();
                    var output = owner.RequireDocumentSoundReceiptOutput((int)(packed & 0x00ffffffffffffffUL));
                    var known = output.RequireClosedKnown(owner.registry);
                    if (known.Kind != ProfileTransferPayloadKind.PortableConfigurationArchive || known.PayloadSchemaVersion != 1 ||
                        known.PlaintextLength != receipt.ObservedPlaintextLength) throw Held();
                    var alias = (owner.documentSoundAliases ?? throw Held()).RequireAlias(output);
                    var relation = new PortableDocumentSoundMatchedRelation(receipt.Source, layout, known, receipt.MetadataLocator, alias);
                    if (actualBorrower is not null)
                    {
                        if (currentDocumentSoundLeafBorrow is not null || owner.failedDocumentSoundLeafBorrow is not null) throw Held();
                        // The existing genuine ReserveDocumentSoundAliasOwnership
                        // preholds8192B/128 refs: this serial view has four references,
                        // no nonempty array and no native/file or leaf-copy factory.
                        var borrow = DocumentSoundLeafBorrow.Reserve(this, command, relation, output);
                        currentDocumentSoundLeafBorrow = borrow;
                        Exception? first = null; var settledKnown = false;
                        try
                        {
                            var actual = actualBorrower(borrow, token) ?? throw Held(); command.Child = actual;
                            await actual.ConfigureAwait(false); settledKnown = true;
                        }
                        catch (Exception error) { first = error; owner.RecordBodyFailure(error); }
                        finally
                        {
                            try { borrow.Close(command, settledKnown); }
                            catch (Exception error) { first ??= error; settledKnown = false; owner.RecordFrameRetirement(command, error); }
                            if (settledKnown) currentDocumentSoundLeafBorrow = null;
                            else owner.failedDocumentSoundLeafBorrow ??= borrow;
                        }
                        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                    }
                    return relation;
                }, token).ConfigureAwait(false);
            }
        }
    }
}
