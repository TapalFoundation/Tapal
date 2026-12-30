using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using static Tapal.Platform.RuleContinuityMarkerFileSession;

namespace Tapal.Platform;

public static partial class RuleContinuityWholeMarkerCodec
{
    private static readonly byte[] MixedArchiveMagic = "TRWM0005"u8.ToArray();
    private static readonly byte[] SourceCohortMagic = "TRAC0002"u8.ToArray();
    private static readonly byte[] SourceSetMagic = "TRAF0001"u8.ToArray();

    /// <summary>Pure canonical closed data capture. Only the configured projector checks actual producer origin.</summary>
    public static RuleContinuitySourceArchiveSet CaptureArchivedSourceSnapshot(
        RuleOriginalSourceSnapshotObservation source, long exportedAtUnixMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(source);
        // Complete framing lengths are checked before making private copies.
        var n = source.Continuity;
        if (source.SqlCanonicalBytes.Length is < 1 or > RuleOriginalSourceSqlSnapshotCodec.MaximumBytes ||
            (n?.MarkerEnvelopeBytes.Length ?? 0) > RuleContinuityWholeMarkerEnvelope.MaximumBytes ||
            (n?.AuthenticatedMarkerCanonicalBytes.Length ?? 0) > MaximumPlaintextBytes ||
            (n?.AnchorCanonicalBytes.Length ?? 0) > RuleContinuityAnchorCodec.MaximumUtf8Bytes ||
            exportedAtUnixMilliseconds is < 0 or > 253402300799999L ||
            n is not null && n.ExpectedBinding != source.ExpectedBinding) throw Invalid();
        byte[]? sql = null, file = null, active = null, anchor = null, cohort = null, set = null;
        RuleContinuityWholeMarker? actualMarker = null, temporaryLegacy = null;
        Exception? bodyFailure = null;
        try
        {
            RuleContinuityArchiveEntry[] earlier = Array.Empty<RuleContinuityArchiveEntry>();
            var framing = 0;
            if (n is not null)
            {
                if (!n.AuthenticatedMarkerCanonicalBytes.IsEmpty)
                {
                    actualMarker = Decode(n.AuthenticatedMarkerCanonicalBytes.Span);
                    if (actualMarker.Sha256 != n.AuthenticatedMarkerSha256) throw Invalid();
                    earlier = actualMarker.ArchiveEntries.ToArray(); framing = actualMarker.FramingVersion;
                    // Retain the WHOLE independently decoded temporary before
                    // any fallible reconstruction/encoding can lose its arrays.
                    temporaryLegacy = Capture(actualMarker.Header, actualMarker.Originals);
                    active = temporaryLegacy.Bytes;
                    var originalFrame = ReconstructSourceFrame(active, earlier, framing);
                    Exception? frameFailure = null;
                    try { if (!originalFrame.AsSpan().SequenceEqual(n.AuthenticatedMarkerCanonicalBytes.Span)) throw Invalid(); }
                    catch (Exception error) { MarkerResourceContext.RecordBodyFailure(error);  frameFailure = error; throw; }
                    finally { FinishOwnedTemporaryBuffer(originalFrame, frameFailure); }
                }
            }
            var total = checked(12L + 4 + SourceCohortWireSize(source, active?.Length ?? 0, earlier.Length));
            foreach (var inheritedEntry in earlier) total = checked(total + 4 + inheritedEntry.Bytes.Length);
            if (total > MaximumPlaintextBytes || earlier.Length >= MaximumArchivedCohorts) throw Invalid();
            sql = MarkerResourceContext.ProduceBuffer(() => source.SqlCanonicalBytes.ToArray());
            var decodedSql = RuleOriginalSourceSqlSnapshotCodec.Decode(sql);
            var originalSql = MarkerResourceContext.ProduceBuffer(() => RuleOriginalSourceSqlSnapshotCodec.Encode(source.Sql));
            Exception? sqlFailure = null;
            try { if (!sql.AsSpan().SequenceEqual(originalSql)) throw Invalid(); }
            catch (Exception error) { MarkerResourceContext.RecordBodyFailure(error);  sqlFailure = error; throw; }
            finally { FinishOwnedTemporaryBuffer(originalSql, sqlFailure); }
            if (n is not null)
            {
                file = n.MarkerEnvelopeBytes.IsEmpty ? null : MarkerResourceContext.ProduceBuffer(() => n.MarkerEnvelopeBytes.ToArray());
                anchor = n.AnchorCanonicalBytes.IsEmpty ? null : MarkerResourceContext.ProduceBuffer(() => n.AnchorCanonicalBytes.ToArray());
            }
            using (var writer = new Writer())
            {
                try
                {
                    writer.Raw(SourceCohortMagic); WriteSourceBinding(writer, source.ExpectedBinding);
                    writer.Long(exportedAtUnixMilliseconds); writer.Blob(sql); writer.Hex(Hash(sql), 64);
                    writer.Int((int)source.FirstFault); writer.Byte(source.PhysicalRetirementAttempted ? (byte)1 : (byte)0);
                    writer.Byte(source.PhysicalRetirementFailed ? (byte)1 : (byte)0); writer.Byte(n is null ? (byte)0 : (byte)1);
                    if (n is not null)
                    {
                        writer.Byte((byte)n.KeyReadState); WriteOptionalInt(writer, n.KeyHeldReason is null ? null : (int)n.KeyHeldReason.Value);
                        writer.OptionalHex(n.MarkerKeyBindingSha256, 64); writer.Byte((byte)n.MarkerFileReadState); writer.Blob(file);
                        writer.Byte((byte)n.MarkerAuthenticationState); writer.Blob(active); writer.OptionalHex(n.AuthenticatedMarkerSha256, 64);
                        writer.Int(framing); writer.Int(earlier.Length); foreach (var entry in earlier) writer.Hex(entry.Sha256, 64);
                        writer.Byte((byte)n.AnchorReadState); WriteOptionalInt(writer, n.AnchorHeldReason is null ? null : (int)n.AnchorHeldReason.Value);
                        writer.Blob(anchor); writer.Int((int)n.FirstFault);
                        writer.Byte(n.PhysicalOwnersRetirementAttempted ? (byte)1 : (byte)0); writer.Byte(n.PhysicalOwnerRetirementFailed ? (byte)1 : (byte)0);
                    }
                    cohort = writer.Finish();
                }
                catch (Exception markerUsingBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerUsingBodyFailure); throw; }
            }
            // Decode verifies every real state/payload relation and source-local
            // earlier ancestry before the complete set can be returned.
            set = EncodeSourceSet(earlier, cohort);
            return DecodeArchivedSourceSnapshotSet(set);
        }
        catch (Exception error) { MarkerResourceContext.RecordBodyFailure(error);  bodyFailure = error; throw; }
        finally
        {
            // Every actual synchronous borrower above has settled. These
            // temporary arrays are distinct from the separately decoded set
            // returned above and from the caller's borrowed source buffers.
            var first = bodyFailure;
            RetireTemporaryLegacyCapture(temporaryLegacy, ref first);
            TryZeroOwnedArray(sql, ref first); TryZeroOwnedArray(file, ref first);
            TryZeroOwnedArray(anchor, ref first); TryZeroOwnedArray(cohort, ref first); TryZeroOwnedArray(set, ref first);
            if (actualMarker is not null)
            try { RetireDecodedArchiveBuffers(actualMarker); } catch (Exception error) { first ??= error; }
            // A body failure is already propagating. Cleanup B cannot replace
            // that original A; only a first cleanup failure escapes here.
            if (bodyFailure is null && first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    public static RuleContinuitySourceArchiveSet DecodeArchivedSourceSnapshotSet(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaximumPlaintextBytes) throw Invalid();
        var reader = new Reader(bytes); if (!reader.Fixed(8).SequenceEqual(SourceSetMagic)) throw Invalid();
        var count = reader.Int(); if (count is < 1 or > MaximumArchivedCohorts) throw Invalid();
        var entries = ReadMixedEntries(ref reader, count, 0);
        try
        {
            if (!reader.Done || entries[^1].SourceSnapshot is not { } final || final.InheritedCohortSha256s.Count != entries.Length - 1) throw Invalid();
            for (var i = 0; i < entries.Length - 1; i++)
            if (final.InheritedCohortSha256s[i] != entries[i].Sha256) throw Invalid();
            var canonical = EncodeSourceSet(entries[..^1], entries[^1].Bytes);
            try { if (!canonical.AsSpan().SequenceEqual(bytes)) throw Invalid(); } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
            finally { Zero(canonical); }
            return new(entries, MarkerResourceContext.Copy(bytes));
        }
        catch (Exception markerBodyFailure)
        { MarkerResourceContext.RecordBodyFailure(markerBodyFailure);
            // Preserve the original parser/constructor failure while attempting
            // every privately created entry's auxiliary retirement.
            for (var i = 0; i < entries.Length; i++)
            try { RetireArchiveEntryBuffers(entries[i]); } catch (Exception) { }
            throw;
        }
    }

    // Explicit new-version operation; legacy TRWM4 decoding/byte limits remain
    // exactly as reviewed. All target active + archive contributions are counted here.
    internal static RuleContinuityWholeMarker CaptureCarryingArchives(RuleContinuityMarkerHeader header,
        IReadOnlyList<RuleContinuityMarkerOriginal> activeOriginals, RuleContinuityWholeMarker before)
    {
        if (before.FramingVersion != 5) return Capture(header, activeOriginals, before.ArchivedCohorts);
        var active = Capture(header, activeOriginals); // full private model retained before fallible work
        Exception? bodyFailure = null;
        try
        {
            var encoded = EncodeMixedFrame(active.Bytes, before.ArchiveEntries);
            Exception? encodedFailure = null;
            try { return DecodeMixedArchiveFrame(encoded); }
            catch (Exception error) { MarkerResourceContext.RecordBodyFailure(error);  encodedFailure = error; throw; }
            finally { FinishOwnedTemporaryBuffer(encoded, encodedFailure); }
        }
        catch (Exception error) { MarkerResourceContext.RecordBodyFailure(error);  bodyFailure = error; throw; }
        finally
        {
            var first = bodyFailure;
            RetireTemporaryLegacyCapture(active, ref first);
            if (bodyFailure is null && first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    /// <summary>Pure inert frame composition, not a restore publication capability.</summary>
    public static RuleContinuityWholeMarker CaptureWithArchivedSourceSnapshots(
        RuleContinuityMarkerHeader header, IReadOnlyList<RuleContinuityMarkerOriginal> activeOriginals,
        RuleContinuityWholeMarker exactPriorData, RuleContinuitySourceArchiveSet additionalSourceData)
    {
        ArgumentNullException.ThrowIfNull(exactPriorData); ArgumentNullException.ThrowIfNull(additionalSourceData);
        // Preserve all current entries in their existing order. Identical inherited
        // entries may be referenced, but an unequal replacement/duplicate is held.
        var entries = new List<RuleContinuityArchiveEntry>(MaximumArchivedCohorts);
        var ids = new Dictionary<string, RuleContinuityArchiveEntry>(StringComparer.Ordinal);
        foreach (var entry in exactPriorData.ArchiveEntries) Add(entry, false);
        foreach (var entry in additionalSourceData.Entries) Add(entry, true);
        var active = Capture(header, activeOriginals); // full private model retained before fallible work
        Exception? bodyFailure = null;
        try
        {
            var encoded = EncodeMixedFrame(active.Bytes, entries);
            Exception? encodedFailure = null;
            try { return DecodeMixedArchiveFrame(encoded); }
            catch (Exception error) { MarkerResourceContext.RecordBodyFailure(error);  encodedFailure = error; throw; }
            finally { FinishOwnedTemporaryBuffer(encoded, encodedFailure); }
        }
        catch (Exception error) { MarkerResourceContext.RecordBodyFailure(error);  bodyFailure = error; throw; }
        finally
        {
            var first = bodyFailure;
            RetireTemporaryLegacyCapture(active, ref first);
            if (bodyFailure is null && first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        void Add(RuleContinuityArchiveEntry entry, bool inheritedMayExist)
        {
            if (ids.TryGetValue(entry.Sha256, out var old))
            {
                if (!inheritedMayExist || !old.Bytes.AsSpan().SequenceEqual(entry.Bytes)) throw Invalid();
                return;
            }
            if (entries.Count == MaximumArchivedCohorts) throw Invalid();
            ids.Add(entry.Sha256, entry); entries.Add(entry);
        }
    }

    private static RuleContinuityWholeMarker DecodeMixedArchiveFrame(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaximumPlaintextBytes) throw Invalid();
        var reader = new Reader(bytes); if (!reader.Fixed(8).SequenceEqual(MixedArchiveMagic)) throw Invalid();
        var activeBytes = reader.Blob(MaximumPlaintextBytes, true)!;
        RuleContinuityWholeMarker? active = null;
        RuleContinuityArchiveEntry[]? entries = null;
        byte[]? canonical = null;
        try
        {
            active = DecodeLegacy(activeBytes); var count = reader.Int();
            if (count is < 1 or > MaximumArchivedCohorts || active.Header.Stage == RuleContinuityAnchorStage.EnrollmentPending) throw Invalid();
            entries = ReadMixedEntries(ref reader, count, active.Originals.Count);
            if (!reader.Done || !entries.Any(x => x.SourceSnapshot is not null)) throw Invalid();
            foreach (var entry in entries)
            if ((entry.Legacy?.SourceBinding ?? entry.SourceSnapshot!.ExpectedBinding) == active.Header.Binding) throw Invalid();
            canonical = MarkerResourceContext.Copy(bytes);
            return new(active.Header, active.Originals.ToArray(), canonical, Hash(canonical), entries, 5);
        }
        catch (Exception markerBodyFailure)
        { MarkerResourceContext.RecordBodyFailure(markerBodyFailure);
            try { Zero(canonical); } catch (Exception) { }
            if (active is not null) try { RetireDecodedArchiveBuffers(active); } catch (Exception) { }
            if (entries is not null) for (var i = 0; i < entries.Length; i++)
            try { RetireArchiveEntryBuffers(entries[i]); } catch (Exception) { }
            throw;
        }
        finally
        {
            // The returned model owns its own canonical frame/active arrays.
            // DecodeLegacy's intermediate canonical copy never transfers.
            if (active is not null) Zero(active.Bytes);
            Zero(activeBytes);
        }
    }

    private static RuleContinuityArchiveEntry[] ReadMixedEntries(ref Reader reader, int count, int activeCount)
    {
        var entries = new RuleContinuityArchiveEntry[count];
        var prior = new Dictionary<string, RuleContinuityArchiveEntry>(StringComparer.Ordinal);
        var legacyPrior = new Dictionary<string, RuleContinuityArchivedHistoryCohort>(StringComparer.Ordinal);
        var originalCount = activeCount;
        try
        {
            for (var i = 0; i < count; i++)
            {
                var blob = reader.Blob(MaximumPlaintextBytes, true)!;
                RuleContinuityWholeMarker? pendingLegacyActive = null;
                RuleContinuityArchivedHistoryCohort? pendingLegacy = null;
                RuleContinuityArchivedSourceSnapshotCohort? pendingSource = null;
                try
                {
                    RuleContinuityArchiveEntry entry;
                    if (blob.AsSpan().StartsWith(CohortMagic))
                    {
                        pendingLegacy = DecodeArchivedCohort(blob, legacyPrior, active => pendingLegacyActive = active);
                        entry = new(pendingLegacy);
                    }
                    else if (blob.AsSpan().StartsWith(SourceCohortMagic))
                    { pendingSource = DecodeSourceCohort(blob, prior); entry = new(pendingSource); }
                    else throw Invalid();
                    entries[i] = entry; // private cleanup slot BEFORE fallible dedupe/count work
                    pendingLegacy = null; pendingLegacyActive = null; pendingSource = null;
                    if (!prior.TryAdd(entry.Sha256, entry)) throw Invalid();
                    if (entry.Legacy is { } legacy) legacyPrior.Add(legacy.Sha256, legacy);
                    originalCount = checked(originalCount + ArchiveEntryUnionCount(entry));
                    if (originalCount > MaximumArchivedOriginals) throw Invalid();
                } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
                finally
                {
                    // A constructor/parser fault cannot strand a newly decoded
                    // active/cohort copy before its indexed retirement slot.
                    if (pendingLegacy is not null) Zero(pendingLegacy.Bytes);
                    if (pendingLegacyActive is not null) RetireDecodedArchiveBuffers(pendingLegacyActive);
                    if (pendingSource is not null) RetireSourceCohortBuffers(pendingSource);
                    Zero(blob);
                }
            }
            return entries;
        }
        catch (Exception markerBodyFailure)
        { MarkerResourceContext.RecordBodyFailure(markerBodyFailure);
            for (var i = 0; i < entries.Length; i++)
            if (entries[i] is { } entry) try { RetireArchiveEntryBuffers(entry); } catch (Exception) { }
            throw;
        }
    }

    private static RuleContinuityArchivedSourceSnapshotCohort DecodeSourceCohort(
        ReadOnlySpan<byte> bytes, IReadOnlyDictionary<string, RuleContinuityArchiveEntry> prior)
    {
        var r = new Reader(bytes); if (!r.Fixed(8).SequenceEqual(SourceCohortMagic)) throw Invalid();
        var binding = ReadSourceBinding(ref r); var time = r.Long(); if (time > 253402300799999L) throw Invalid();
        var sql = r.Blob(RuleOriginalSourceSqlSnapshotCodec.MaximumBytes, true)!;
        byte[]? file = null, anchor = null, activeBytes = null, canonical = null;
        RuleContinuityWholeMarker? active = null;
        try
        {
            var sqlSha = r.Hex(64); var fault = (RuleOriginalSourceSnapshotFault)r.Int();
            var attempted = r.Bool(); var failed = r.Bool();
            if (Hash(sql) != sqlSha || !Enum.IsDefined(fault) || failed && !attempted) throw Invalid();
            var snapshot = RuleOriginalSourceSqlSnapshotCodec.Decode(sql);
            RuleOriginalInertArchivedSourceContinuity? continuity = null;
            var inherited = Array.Empty<string>(); var framing = 0;
            if (r.Bool())
            {
                var keyState = ReadDomainState(ref r); var keyHeld = ReadHeldReason(ref r); var keyBinding = r.OptionalHex(64);
                var fileState = ReadDomainState(ref r); file = r.Blob(RuleContinuityWholeMarkerEnvelope.MaximumBytes, false);
                var authState = ReadDomainState(ref r); activeBytes = r.Blob(MaximumPlaintextBytes, false);
                var fullSha = r.OptionalHex(64); framing = r.Int(); var inheritedCount = r.Int();
                if (inheritedCount is < 0 or > MaximumArchivedCohorts) throw Invalid();
                inherited = new string[inheritedCount]; var local = new HashSet<string>(StringComparer.Ordinal);
                var sourceEntries = new RuleContinuityArchiveEntry[inheritedCount];
                for (var i = 0; i < inherited.Length; i++)
                {
                    var hash = r.Hex(64);
                    if (local.Contains(hash) || !prior.TryGetValue(hash, out var entry)) throw Invalid();
                    foreach (var dependency in entry.Inherited) if (!local.Contains(dependency)) throw Invalid();
                    local.Add(hash); inherited[i] = hash; sourceEntries[i] = entry;
                }
                var anchorState = ReadDomainState(ref r); var anchorHeld = ReadHeldReason(ref r);
                anchor = r.Blob(RuleContinuityAnchorCodec.MaximumUtf8Bytes, false);
                var first = (RuleOriginalSourceInspectionFault)r.Int(); var retired = r.Bool(); var retirementFailed = r.Bool();
                if (!Enum.IsDefined(first) || retirementFailed && !retired ||
                    (fileState == RuleOriginalSourceDomainReadState.Observed) != (file is not null) ||
                    keyState != RuleOriginalSourceDomainReadState.Observed && keyBinding is not null) throw Invalid();
                RuleOriginalInertArchivedSourceMarkerIdentity? markerIdentity = null;
                if (authState == RuleOriginalSourceDomainReadState.Observed)
                {
                    if (fileState != RuleOriginalSourceDomainReadState.Observed || keyState != RuleOriginalSourceDomainReadState.Observed ||
                        activeBytes is null || fullSha is null) throw Invalid();
                    active = DecodeLegacy(activeBytes);
                    // Reconstructed source frames must satisfy their own local
                    // target/source separation and version's complete union.
                    // Do not recursively decode/expand the inherited graph.
                    if (sourceEntries.Length != 0 && active.Header.Stage == RuleContinuityAnchorStage.EnrollmentPending) throw Invalid();
                    var sourceUnion = framing == 5 ? active.Originals.Count : 0;
                    foreach (var entry in sourceEntries)
                    {
                        if ((entry.Legacy?.SourceBinding ?? entry.SourceSnapshot!.ExpectedBinding) == active.Header.Binding) throw Invalid();
                        sourceUnion = checked(sourceUnion + ArchiveEntryUnionCount(entry));
                        if (sourceUnion > MaximumArchivedOriginals) throw Invalid();
                    }
                    var reconstructed = ReconstructSourceFrame(activeBytes, sourceEntries, framing);
                    try { if (Hash(reconstructed) != fullSha) throw Invalid(); } catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure); throw; }
                    finally { Zero(reconstructed); }
                    var h = active.Header;
                    // KeyReadState may be observed before binding derivation failed;
                    // its genuine null remains null, not fabricated from this header.
                    if (keyBinding is not null && keyBinding != h.MarkerKeyBindingSha256) throw Invalid();
                    markerIdentity = new(h.Binding, h.AuthorityGeneration, h.MarkerKeyBindingSha256,
                        h.Sequence, h.JournalHeadFloor, h.Stage, h.PublicationPending, h.CurrentOriginalId, fullSha, framing);
                }
                else if (activeBytes is not null || fullSha is not null || inherited.Length != 0 || framing != 0) throw Invalid();
                RuleContinuityAnchorData? anchorData = null;
                if (anchorState == RuleOriginalSourceDomainReadState.Observed)
                { if (anchor is null || !RuleContinuityAnchorCodec.TryDecode(anchor, out anchorData)) throw Invalid(); }
                else if (anchor is not null) throw Invalid();
                continuity = new(keyState, keyHeld, keyBinding, fileState, file is null ? null : Hash(file), file?.Length ?? 0,
                    authState, markerIdentity, active is null ? Array.Empty<RuleOriginalInertArchivedObservation>() : ReadInertNativeSourceOriginals(active),
                    anchorState, anchorHeld, anchorData, anchor is null ? null : Hash(anchor),
                    first, retired, retirementFailed);
            }
            if (!r.Done) throw Invalid();
            canonical = MarkerResourceContext.Copy(bytes);
            return new(binding, time, sql, snapshot, fault, attempted, failed, continuity,
                file, anchor, active, inherited, framing, canonical);
        }
        catch (Exception markerBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerBodyFailure);  Zero(sql); Zero(file); Zero(anchor); Zero(canonical); if (active is not null) RetireDecodedArchiveBuffers(active); throw; }
        finally { Zero(activeBytes); }
    }

    private static long SourceCohortWireSize(RuleOriginalSourceSnapshotObservation source, int activeBytes, int inherited)
    {
        var size = checked(8L + 128 + 8 + 4 + source.SqlCanonicalBytes.Length + 64 + 4 + 1 + 1 + 1);
        if (source.Continuity is not { } n) return size;
        return checked(size + 1 + (n.KeyHeldReason is null ? 1 : 5) + (n.MarkerKeyBindingSha256 is null ? 1 : 65) +
            1 + 4 + n.MarkerEnvelopeBytes.Length + 1 + 4 + activeBytes + (n.AuthenticatedMarkerSha256 is null ? 1 : 65) +
            4 + 4 + (long)inherited * 64 + 1 + (n.AnchorHeldReason is null ? 1 : 5) + 4 + n.AnchorCanonicalBytes.Length + 4 + 1 + 1);
    }

    private static byte[] ReconstructSourceFrame(byte[] active, IReadOnlyList<RuleContinuityArchiveEntry> earlier, int framing)
    {
        if (framing == 0)
        { if (earlier.Count != 0) throw Invalid(); return MarkerResourceContext.ProduceBuffer(() => (byte[])active.Clone()); }
        if (framing == 4)
        {
            if (earlier.Count == 0 || earlier.Any(x => x.Legacy is null)) throw Invalid();
            return EncodeArchiveFrame(active, earlier.Select(x => x.Legacy!).ToArray());
        }
        if (framing == 5)
        { if (earlier.Count == 0 || !earlier.Any(x => x.SourceSnapshot is not null)) throw Invalid(); return EncodeMixedFrame(active, earlier); }
        throw Invalid();
    }
    private static byte[] EncodeMixedFrame(byte[] active, IReadOnlyList<RuleContinuityArchiveEntry> entries)
    {
        if (entries.Count is < 1 or > MaximumArchivedCohorts) throw Invalid();
        using var writer = new Writer();
        try
        { writer.Raw(MixedArchiveMagic); writer.Blob(active); writer.Int(entries.Count);
            foreach (var entry in entries) writer.Blob(entry.Bytes);
            return writer.Finish();
        }
        catch (Exception markerUsingBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerUsingBodyFailure); throw; }
    }
    private static byte[] EncodeSourceSet(IReadOnlyList<RuleContinuityArchiveEntry> earlier, byte[] cohort)
    {
        if (earlier.Count >= MaximumArchivedCohorts) throw Invalid();
        using var writer = new Writer();
        try
        { writer.Raw(SourceSetMagic); writer.Int(earlier.Count + 1);
            foreach (var entry in earlier) writer.Blob(entry.Bytes); writer.Blob(cohort); return writer.Finish();
        }
        catch (Exception markerUsingBodyFailure) { MarkerResourceContext.RecordBodyFailure(markerUsingBodyFailure); throw; }
    }
    private static int ArchiveEntryUnionCount(RuleContinuityArchiveEntry entry)
    {
        if (entry.Legacy is { } legacy) return ArchivedUnionCount(legacy);
        var c = entry.SourceSnapshot!;
        var sql = c.Sql.Originals.Select(x => (x.Row.ProfileFingerprint, x.Row.DatabaseEpoch, x.Row.ExecutionId, x.Row.RosterFormatVersion));
        var marker = c.SourceActiveMarker?.Originals.Select(x => (x.Request.ProfileFingerprint, x.Request.DatabaseEpoch, x.Request.ExecutionId, x.Request.RosterFormatVersion)) ??
        Array.Empty<(string,string,string,int)>();
        return sql.Concat(marker).Distinct().Count();
    }
    internal static IReadOnlyList<RuleOriginalInertArchivedSourceSnapshot> ReadInertArchivedSourceSnapshots(RuleContinuityWholeMarker marker) =>
    Array.AsReadOnly(marker.SourceSqlCohorts.Select(c => new RuleOriginalInertArchivedSourceSnapshot(c.ExpectedBinding,
        c.ExportedAtUnixMilliseconds, c.Sha256, Hash(c.SqlBytes), c.SqlBytes.Length, c.Sql, c.FirstFault,
        c.PhysicalRetirementAttempted, c.PhysicalRetirementFailed, FreezeSourceContinuityView(c.Continuity), c.InheritedCohortSha256s)).ToArray());
    private static RuleOriginalInertArchivedSourceContinuity? FreezeSourceContinuityView(RuleOriginalInertArchivedSourceContinuity? data)
    {
        if (data is null) return null;
        // Closed Domain history data has ordinary managed lifetime, independent
        // of the physical marker/borrowed projection's retiring wire buffers.
        // It does not retain a key, descriptor, receipt issuer or live owner.
        var originals = data.NativeOriginals.Select(o => o with
        {
                CanonicalRoster = o.CanonicalRoster is null ? null : Array.AsReadOnly(o.CanonicalRoster.ToArray()),
                CanonicalReceipt = o.CanonicalReceipt is null ? null : Array.AsReadOnly(o.CanonicalReceipt.ToArray())
        }).ToArray();
        return data with { NativeOriginals = Array.AsReadOnly(originals) };
    }
    private static IReadOnlyList<RuleOriginalInertArchivedObservation> ReadInertNativeSourceOriginals(RuleContinuityWholeMarker active) =>
    Array.AsReadOnly(active.Originals.Select(o => new RuleOriginalInertArchivedObservation(ArchivedIdentity(o.Request),
        o.Disposition, o.ObservedJournalHead, null, o.Stage, o.RecordedAtUnixMilliseconds, o.HeldReason,
        o.Request.RosterSha256, o.Receipt is null ? null : Hash(o.Receipt), o.Request.CompletePreviewGroupCount,
        o.Request.RosterFormatVersion is 1 or 4 ? o.Facts.Groups.Sum(g => g.Actions.Count) :
        RuleOriginalExecutionCodec.IsPreviewCaptureFormat(o.Request.RosterFormatVersion) ? o.CapturedPreview!.ActionCount : o.OriginalUndo!.MoveGroupCount,
        o.Request.RosterFormatVersion, o.CapturedPreview?.Disposition, null,
        Array.AsReadOnly(o.Roster), o.Receipt is null ? null : Array.AsReadOnly(o.Receipt))).ToArray());

    private static void WriteSourceBinding(Writer w, RuleContinuityProfileBinding b)
    { w.Hex(b.InstallationId,32); w.Hex(b.ProfileFingerprint,64); w.Hex(b.DatabaseEpoch,32); }
    private static RuleContinuityProfileBinding ReadSourceBinding(ref Reader r) => new(r.Hex(32),r.Hex(64),r.Hex(32));
    private static RuleOriginalSourceDomainReadState ReadDomainState(ref Reader r)
    { var value = (RuleOriginalSourceDomainReadState)r.Byte(); return Enum.IsDefined(value) ? value : throw Invalid(); }
    private static RuleContinuityAuthorityHeldReason? ReadHeldReason(ref Reader r)
    { var value = ReadOptionalInt(ref r); if (value is null) return null; var typed = (RuleContinuityAuthorityHeldReason)value.Value; return Enum.IsDefined(typed) ? typed : throw Invalid(); }
    private static void RetireTemporaryLegacyCapture(RuleContinuityWholeMarker? marker, ref Exception? first)
    {
        if (marker is null) return;
        // Capture(header, originals) returns an archive-free DecodeLegacy model.
        // Its canonical root and every original roster/receipt are separately
        // owned copies; none is an input/returned mixed model's borrowed array.
        TryZeroOwnedArray(marker.Bytes, ref first);
        for (var i = 0; i < marker.Originals.Count; i++)
        {
            TryZeroOwnedArray(marker.Originals[i].Roster, ref first);
            TryZeroOwnedArray(marker.Originals[i].Receipt, ref first);
        }
    }
    private static void FinishOwnedTemporaryBuffer(byte[] bytes, Exception? bodyFailure)
    {
        var first = bodyFailure;
        TryZeroOwnedArray(bytes, ref first);
        if (bodyFailure is null && first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private static void TryZeroOwnedArray(byte[]? bytes, ref Exception? first)
    {
        if (bytes is not null)
        try { MarkerResourceContext.ZeroMemory(bytes); } catch (Exception error) { first ??= error; }
    }
    private static void Zero(byte[]? bytes) { if (bytes is not null) MarkerResourceContext.ZeroMemory(bytes); }
    private static void RetireArchiveEntryBuffers(RuleContinuityArchiveEntry entry)
    {
        Zero(entry.Bytes);
        if (entry.SourceSnapshot is { } c) RetireSourceCohortBuffers(c);
        if (entry.Legacy is { } legacy) RetireDecodedArchiveBuffers(legacy.SourceActiveMarker);
    }

    private static void RetireSourceCohortBuffers(RuleContinuityArchivedSourceSnapshotCohort c)
    {
        Zero(c.Bytes); Zero(c.SqlBytes); Zero(c.EncryptedMarkerBytes); Zero(c.AnchorBytes);
        if (c.SourceActiveMarker is { } active) RetireDecodedArchiveBuffers(active);
    }

    internal static void RetireSourceArchiveBuffers(RuleContinuitySourceArchiveSet set)
    {
        Zero(set.Bytes);
        for (var i = 0; i < set.Entries.Count; i++) RetireArchiveEntryBuffers(set.Entries[i]);
    }
    private static void RetireDecodedArchiveBuffers(RuleContinuityWholeMarker marker)
    {
        Zero(marker.Bytes);
        RetireDecodedArchiveAuxiliaryBuffers(marker);
    }
    internal static void RetireDecodedArchiveAuxiliaryBuffers(RuleContinuityWholeMarker marker)
    {
        for (var i = 0; i < marker.Originals.Count; i++)
        { Zero(marker.Originals[i].Roster); Zero(marker.Originals[i].Receipt); }
        for (var i = 0; i < marker.ArchiveEntries.Count; i++) RetireArchiveEntryBuffers(marker.ArchiveEntries[i]);
    }
}
