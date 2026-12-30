namespace Tapal.Platform;

internal sealed partial class PhotoContextSpool
{
    internal sealed partial class ContextRead
    {
        // One actual command: settle/zero a keyed parent borrow, then read its
        // keyless principals by the existing numeric directory order. Missing
        // children are reported, never reconstructed from caller assertions.
        internal Task ReadNextMatchingDocumentParentsWithPrincipalsAsync(LookupKey parentKey,
            Func<DocumentParentObservation, ReadOnlyMemory<byte>, CancellationToken, Task> actualParentBorrower,
            Func<DocumentParentObservation, FactKind, ReadOnlyMemory<byte>, CancellationToken, Task> actualPrincipalBorrower,
            Func<DocumentParentObservation, CancellationToken, Task> actualParentComplete,
            CancellationToken token)
        {
            Require(); spool.RequireNotCurrentCommand();
            ArgumentNullException.ThrowIfNull(actualParentBorrower);
            ArgumentNullException.ThrowIfNull(actualPrincipalBorrower);
            ArgumentNullException.ThrowIfNull(actualParentComplete);
            ValidateLookup(parentKey);
            if (parentKey.Kind is not (7 or 8)) throw Held();
            // A distinct persistent query actor, additional to reader, numeric,
            // comparison and copied-fact credit, before closure/frame factories.
            spool.schedule.ReservePhotoDocumentPrincipalReadOwner(spool);
            return RunContextCommandAsync(-1, async command =>
            {
                Require();
                var query = DocumentPrincipalQuery.Reserve(this, command);
                try
                {
                    long low = 0, high = spool.contextIndexes;
                    while (low < high)
                    {
                        var middle = low + (high - low) / 2;
                        await spool.ReadFullyAsync(command, 1, checked(middle * IndexBytes), spool.indexA!, token).ConfigureAwait(false);
                        var candidate = DecodeIndex(spool.indexA!);
                        if (await spool.CompareLookupAsync(command, 0, candidate, parentKey, token).ConfigureAwait(false) < 0)
                            low = middle + 1;
                        else high = middle;
                    }
                    for (var ordinal = low; ordinal < spool.contextIndexes; ordinal++)
                    {
                        await spool.ReadFullyAsync(command, 1, checked(ordinal * IndexBytes), spool.indexA!, token).ConfigureAwait(false);
                        var candidate = DecodeIndex(spool.indexA!);
                        if (await spool.CompareLookupAsync(command, 0, candidate, parentKey, token).ConfigureAwait(false) != 0) break;
                        try
                        {
                            await spool.BorrowFactAsync(command, 0, candidate, async (bytes, cancellation) =>
                            {
                                query.RequireCurrent();
                                var header = ReadHeader(bytes.Span, spool.Nonce);
                                if ((ushort)header.Kind != parentKey.Kind || header.SourceNamespace != parentKey.SourceNamespace ||
                                    header.Ordinal != candidate.Ordinal || header.Length != candidate.Length ||
                                    header.Occurrence != candidate.Occurrence || header.Flags != 0 ||
                                    MakeIndex(header, bytes.Span, candidate.Offset, (ushort)header.Kind, false) != candidate) throw Held();
                                var observed = query.IssueParent(header.Kind, header.Ordinal, header.SourceNamespace,
                                    header.SourceRole, header.DocumentOrdinal, header.DocumentRole, header.DocumentRow);
                                var actual = actualParentBorrower(observed, bytes, cancellation); command.Child = actual;
                                await actual.ConfigureAwait(false);
                            }, token).ConfigureAwait(false);
                            // BorrowFact has joined the parent callback and zeroed
                            // the one mutable destination before any child borrow.
                            var parent = query.RequireParentBorrowSettled();
                            for (var kind = (ushort)9; kind <= 10; kind++)
                            {
                                var principalKind = (FactKind)kind;
                                var child = await spool.FindDocumentPrincipalAsync(command, parent, principalKind, token).ConfigureAwait(false);
                                if (child is not { } actualIndex) continue;
                                await spool.BorrowFactAsync(command, 0, actualIndex, async (bytes, cancellation) =>
                                {
                                    parent.RequireCurrent();
                                    var header = ReadHeader(bytes.Span, spool.Nonce);
                                    spool.RequireDocumentPrincipalHeader(header, actualIndex, parent, principalKind);
                                    if (MakeIndex(header, bytes.Span, actualIndex.Offset, (ushort)principalKind, false) != actualIndex) throw Held();
                                    var actual = actualPrincipalBorrower(parent, principalKind, bytes, cancellation); command.Child = actual;
                                    await actual.ConfigureAwait(false);
                                }, token).ConfigureAwait(false);
                                query.NotePrincipalBorrowSettled(parent, principalKind);
                            }
                            query.NotePrincipalLookupsSettled(parent);
                            var completed = actualParentComplete(parent, token); command.Child = completed;
                            await completed.ConfigureAwait(false);
                        }
                        finally { query.CloseParent(); }
                    }
                    return true;
                }
                finally { query.Close(); }
            }, token);
        }

        internal sealed class DocumentParentObservation
        {
            private DocumentPrincipalQuery? query;
            private readonly FactKind kind;
            private readonly long factOrdinal, sourceNamespace, documentRow;
            private readonly uint sourceRole, documentRole;
            private readonly int documentOrdinal;
            private int googleCount, microsoftCount;
            private bool parentBorrowSettled, principalLookupsSettled;
            private DocumentParentObservation(DocumentPrincipalQuery query, FactKind kind, long factOrdinal,
                long sourceNamespace, uint sourceRole, int documentOrdinal, uint documentRole, long documentRow)
            {
                this.query = query; this.kind = kind; this.factOrdinal = factOrdinal; this.sourceNamespace = sourceNamespace;
                this.sourceRole = sourceRole; this.documentOrdinal = documentOrdinal; this.documentRole = documentRole;
                this.documentRow = documentRow;
            }
            internal static DocumentParentObservation Reserve(DocumentPrincipalQuery query, FactKind kind, long factOrdinal,
                long sourceNamespace, uint sourceRole, int documentOrdinal, uint documentRole, long documentRow) =>
                new(query, kind, factOrdinal, sourceNamespace, sourceRole, documentOrdinal, documentRole, documentRow);
            internal void RequireCurrent() => (query ?? throw Held()).RequireParent(this);
            internal FactKind ParentKind { get { RequireCurrent(); return kind; } }
            internal long ActualFactOrdinal { get { RequireCurrent(); return factOrdinal; } }
            internal long SourceNamespace { get { RequireCurrent(); return sourceNamespace; } }
            internal uint SourceRole { get { RequireCurrent(); return sourceRole; } }
            internal int DocumentOrdinal { get { RequireCurrent(); return documentOrdinal; } }
            internal uint DocumentRole { get { RequireCurrent(); return documentRole; } }
            internal long DocumentRow { get { RequireCurrent(); return documentRow; } }
            internal int ActualGooglePrincipalCount { get { RequireCountsSettled(); return googleCount; } }
            internal int ActualMicrosoftPrincipalCount { get { RequireCountsSettled(); return microsoftCount; } }
            private void RequireCountsSettled()
            { RequireParentBorrowSettled(); if (!principalLookupsSettled) throw Held(); }
            private void RequireActualQuery(DocumentPrincipalQuery exact)
            { if (!ReferenceEquals(query, exact)) throw Held(); RequireCurrent(); }
            internal void NotePrincipalLookupsSettled(DocumentPrincipalQuery exact)
            { RequireActualQuery(exact); RequireParentBorrowSettled(); principalLookupsSettled = true; }
            internal void NoteParentBorrowSettled(DocumentPrincipalQuery exact)
            { RequireActualQuery(exact); parentBorrowSettled = true; }
            internal void RequireParentBorrowSettled() { RequireCurrent(); if (!parentBorrowSettled) throw Held(); }
            internal void NotePrincipalBorrowSettled(DocumentPrincipalQuery exact, FactKind actualKind)
            {
                RequireActualQuery(exact); RequireParentBorrowSettled();
                if (actualKind == FactKind.DocumentGooglePrincipal && googleCount == 0) googleCount = 1;
                else if (actualKind == FactKind.DocumentMicrosoftPrincipal && microsoftCount == 0) microsoftCount = 1;
                else throw Held();
            }
            internal void Close(DocumentPrincipalQuery exact)
            {
                if (!ReferenceEquals(query, exact)) throw Held();
                query = null; parentBorrowSettled = false; principalLookupsSettled = false;
            }
        }

        internal sealed class DocumentPrincipalQuery
        {
            private ContextRead? read;
            private readonly Frame command;
            private DocumentParentObservation? parent;
            private DocumentPrincipalQuery(ContextRead read, Frame command) { this.read = read; this.command = command; }
            internal static DocumentPrincipalQuery Reserve(ContextRead read, Frame command)
            {
                read.Require(); read.spool.schedule.RequirePhotoDocumentPrincipalReadOwner(read.spool);
                if (!ReferenceEquals(read.spool.command, command) || !read.spool.IsCurrentCommand(command)) throw Held();
                return new(read, command);
            }
            internal void RequireCurrent()
            {
                var actual = read ?? throw Held(); actual.Require();
                if (!ReferenceEquals(actual.spool.command, command) || !actual.spool.IsCurrentCommand(command)) throw Held();
                actual.spool.registry.RequirePhotoContextSpool(actual.spool);
                actual.spool.schedule.RequirePhotoDocumentPrincipalReadOwner(actual.spool);
            }
            internal DocumentParentObservation IssueParent(FactKind actualKind, long factOrdinal,
                long sourceNamespace, uint sourceRole, int documentOrdinal, uint documentRole, long documentRow)
            {
                RequireCurrent();
                if (parent is not null || actualKind is not (FactKind.DocumentAccount or FactKind.DocumentTerminalReceipt)) throw Held();
                parent = DocumentParentObservation.Reserve(this, actualKind, factOrdinal, sourceNamespace,
                    sourceRole, documentOrdinal, documentRole, documentRow);
                return parent;
            }
            internal void RequireParent(DocumentParentObservation exact)
            { RequireCurrent(); if (!ReferenceEquals(parent, exact)) throw Held(); }
            internal DocumentParentObservation RequireParentBorrowSettled()
            {
                RequireCurrent(); var actual = parent ?? throw Held(); actual.NoteParentBorrowSettled(this); return actual;
            }
            internal void NotePrincipalBorrowSettled(DocumentParentObservation exact, FactKind actualKind)
            { RequireParent(exact); exact.NotePrincipalBorrowSettled(this, actualKind); }
            internal void NotePrincipalLookupsSettled(DocumentParentObservation exact)
            { RequireParent(exact); exact.NotePrincipalLookupsSettled(this); }
            internal void CloseParent() { parent?.Close(this); parent = null; }
            internal void Close() { CloseParent(); read = null; }
        }
    }

    private async Task<Index?> FindDocumentPrincipalAsync(Frame command,
        ContextRead.DocumentParentObservation actualParent, FactKind actualKind, CancellationToken token)
    {
        actualParent.RequireParentBorrowSettled();
        if (actualKind is not (FactKind.DocumentGooglePrincipal or FactKind.DocumentMicrosoftPrincipal)) throw Held();
        long low = 0, high = contextIndexes;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            await ReadFullyAsync(command, 1, checked(middle * IndexBytes), indexA!, token).ConfigureAwait(false);
            if (await CompareDocumentPrincipalAsync(command, DecodeIndex(indexA!), actualParent, actualKind, token).ConfigureAwait(false) < 0)
                low = middle + 1;
            else high = middle;
        }
        if (low == contextIndexes) return null;
        await ReadFullyAsync(command, 1, checked(low * IndexBytes), indexA!, token).ConfigureAwait(false);
        var found = DecodeIndex(indexA!);
        if (await CompareDocumentPrincipalAsync(command, found, actualParent, actualKind, token).ConfigureAwait(false) != 0) return null;
        // The genuine account capture writes at most one of each principal
        // kind per parent. Reject a duplicate before invoking its child borrower.
        if (low + 1 < contextIndexes)
        {
            await ReadFullyAsync(command, 1, checked((low + 1) * IndexBytes), indexA!, token).ConfigureAwait(false);
            if (await CompareDocumentPrincipalAsync(command, DecodeIndex(indexA!), actualParent, actualKind, token).ConfigureAwait(false) == 0)
                throw Held();
        }
        return found;
    }
    private async Task<int> CompareDocumentPrincipalAsync(Frame command, Index candidate,
        ContextRead.DocumentParentObservation actualParent, FactKind actualKind, CancellationToken token)
    {
        actualParent.RequireParentBorrowSettled();
        var compared = candidate.Namespace.CompareTo(actualParent.SourceNamespace); if (compared != 0) return compared;
        compared = candidate.Kind.CompareTo((ushort)actualKind); if (compared != 0) return compared;
        if (candidate.Flags != 0 || candidate.KeyCount != 0 || candidate.Occurrence != -1 ||
            candidate.NativeOffset != -1 || candidate.NativeLength != 0 || candidate.AccountOffset != -1 ||
            candidate.AccountLength != 0 || candidate.ContactOffset != -1 || candidate.ContactLength != 0) throw Held();
        var header = await ReadPrefixAsync(command, 0, candidate.Offset, headerA!, token).ConfigureAwait(false);
        if (header.Kind != actualKind || header.SourceNamespace != candidate.Namespace ||
            header.Ordinal != candidate.Ordinal || header.Length != candidate.Length || header.Occurrence != candidate.Occurrence) throw Held();
        compared = header.DocumentOrdinal.CompareTo(actualParent.DocumentOrdinal); if (compared != 0) return compared;
        compared = header.DocumentRole.CompareTo(actualParent.DocumentRole); if (compared != 0) return compared;
        compared = header.DocumentRow.CompareTo(actualParent.DocumentRow); if (compared != 0) return compared;
        return (header.Flags & PrincipalParentTerminal).CompareTo(
            actualParent.ParentKind == FactKind.DocumentTerminalReceipt ? PrincipalParentTerminal : 0u);
    }
    private void RequireDocumentPrincipalHeader(Header header, Index actualIndex,
        ContextRead.DocumentParentObservation actualParent, FactKind actualKind)
    {
        actualParent.RequireParentBorrowSettled();
        if (header.Kind != actualKind || header.SourceNamespace != actualParent.SourceNamespace ||
            header.SourceRole != actualParent.SourceRole || header.Ordinal != actualIndex.Ordinal ||
            header.Length != actualIndex.Length || header.Occurrence != actualIndex.Occurrence ||
            header.DocumentOrdinal != actualParent.DocumentOrdinal || header.DocumentRole != actualParent.DocumentRole ||
            header.DocumentRow != actualParent.DocumentRow ||
            (header.Flags & PrincipalParentTerminal) !=
                (actualParent.ParentKind == FactKind.DocumentTerminalReceipt ? PrincipalParentTerminal : 0u)) throw Held();
        // BorrowFact already validated every field. In particular Microsoft
        // PairwiseSubject retains its genuine absent/null/empty/present state.
    }
}
