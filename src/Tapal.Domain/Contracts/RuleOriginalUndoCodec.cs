using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>
/// Finite canonical format-3 data. The referenced full original roster/ACK must
/// remain in whole SQL/native/marker history and be compared under actual owners.
/// Parsing returns no live admission or write capability.
/// </summary>
public static partial class RuleOriginalUndoCodec
{
    public const int MaximumBytes = 1048576;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static InvalidDataException Invalid() => new("The complete original move Undo data is invalid.");
    private static bool Hex(string? value, int length) => value is not null && value.Length == length &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static RuleOriginalEncodedUndo Encode(RuleOriginalUndoRequest source)
    {
        if (RuleOriginalSourceSqlCodecOwnership.Current is { } ownership)
        {
            return EncodeWithPhysicalOwnership(ownership , source);
        }

        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(source.SourceOriginal);
        ArgumentNullException.ThrowIfNull(source.SourceRosterIdentity); ArgumentNullException.ThrowIfNull(source.Moves);
        var original = source.SourceOriginal; var identity = source.SourceRosterIdentity;
        if (source.ReviewedPreviousHeldUndoId is { } previous && (!Hex(previous,32) || previous==source.UndoId || previous==original.ExecutionId)) throw Invalid();
        if (!Hex(source.UndoId, 32) || source.UndoId == original.ExecutionId ||
            !Hex(original.ExecutionId, 32) || !Hex(original.ProfileFingerprint, 64) ||
            !Hex(original.RequestFingerprint, 64) || !Hex(original.ExpectedRosterSha256, 64) ||
            !Hex(original.ExpectedDatabaseEpoch, 32) || original.MinimumJournalHeadRevision < 0 ||
            !Hex(source.SourceReceiptSha256, 64) || !Hex(identity.DocumentGeneration, 32) ||
            !Hex(identity.DocumentFingerprint, 64) || !Hex(identity.AccountIncarnationId, 32) ||
            identity.AccountIncarnationId.All(c => c == '0') || source.Moves.Count is < 1 or > 256) throw Invalid();
        var moves = new RuleOriginalUndoMovePlan[source.Moves.Count];
        var totalText = 0;
        string Text(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 8192 || value.IndexOf('\0') >= 0 ||
                value.Length > 100000 - totalText) throw Invalid();
            totalText += value.Length; _ = Utf8.GetByteCount(value); return value;
        }
        string? Optional(string? value) => value is null ? null : Text(value);
        MailFolder Folder(MailFolder value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!Enum.IsDefined(value.Kind) || value.AccountId != identity.AccountId) throw Invalid();
            return new(Text(value.Id), Text(value.AccountId), Text(value.Name), value.Kind,
                Optional(value.ProviderPath), 0, 0);
        }
        Text(identity.AccountId);
        var lastOrdinal = -1; var messages = new HashSet<string>(StringComparer.Ordinal);
        QueueCreationIdentity? commonIdentity = null;
        for (var i = 0; i < source.Moves.Count; i++)
        {
            var move = source.Moves[i] ?? throw Invalid();
            if (move.OriginalGroupOrdinal <= lastOrdinal || move.OriginalGroupOrdinal is < 0 or >= 256 ||
                move.AccountId != identity.AccountId || !messages.Add(move.MessageId) ||
                !Hex(move.MessageLocalIncarnationToken, 32) || !Hex(move.ExpectedCommittedPlacementGeneration, 32) ||
                !Enum.IsDefined(move.ProviderKind)) throw Invalid();
            lastOrdinal = move.OriginalGroupOrdinal;
            var current = Folder(move.CurrentFolder); var restore = Folder(move.RestoreFolder);
            RemoteMessageLocation? remote = move.ConfirmedProviderLocation is { } r ?
                new(Text(r.FolderProviderPath), Text(r.ProviderMessageId), r.UidValidity) : null;
            QueueCreationIdentity? creation = null;
            if (move.CreationIdentity is { } c)
            {
                if (c.AccountId != identity.AccountId || c.AccountIncarnationId != identity.AccountIncarnationId ||
                    c.ProviderKind != move.ProviderKind) throw Invalid();
                creation = new(Text(c.AccountId), c.AccountIncarnationId, c.ProviderKind, Text(c.PrimaryAddress),
                    Optional(c.PrincipalIssuer), Optional(c.PrincipalSubject), Optional(c.PrincipalTenantId),
                    Optional(c.ImapWriterGeneration), Optional(c.ImapAuthorityDigest));
            }
            var provider = move.ProviderKind is MailProviderKind.ImapSmtp or MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph;
            if(remote?.UidValidity==0 || move.ProviderKind!=MailProviderKind.ImapSmtp && remote?.UidValidity is not null)throw Invalid();
            if (provider != (remote is not null) || provider != (creation is not null) ||
                remote is not null && remote.FolderProviderPath != (current.ProviderPath ?? current.Name) ||
                i != 0 && creation != commonIdentity) throw Invalid();
            commonIdentity = creation;
            moves[i] = new(move.OriginalGroupOrdinal, Text(move.AccountId), Text(move.MessageId),
                move.MessageLocalIncarnationToken, move.ExpectedCommittedPlacementGeneration,
                current, restore, move.ProviderKind, remote, creation);
        }
        var frozen = source with { Moves = Array.AsReadOnly(moves), SourceOriginal = original with { }, SourceRosterIdentity = identity with { } };
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Utf8, leaveOpen: true))
        {
            writer.Write("Tapal.RuleOriginalUndo.v3"); writer.Write(source.UndoId);
            writer.Write(original.ExecutionId); writer.Write(original.ProfileFingerprint); writer.Write(original.RequestFingerprint);
            writer.Write(original.ExpectedRosterSha256); writer.Write(original.ExpectedDatabaseEpoch); writer.Write(original.MinimumJournalHeadRevision);
            writer.Write(identity.DocumentGeneration); writer.Write(identity.DocumentFingerprint); writer.Write(identity.AccountId); writer.Write(identity.AccountIncarnationId);
            writer.Write(source.SourceReceiptSha256); WriteOptional(writer,source.ReviewedPreviousHeldUndoId); writer.Write(moves.Length);
            foreach (var move in moves)
            {
                writer.Write(move.OriginalGroupOrdinal); writer.Write(move.AccountId); writer.Write(move.MessageId);
                writer.Write(move.MessageLocalIncarnationToken); writer.Write(move.ExpectedCommittedPlacementGeneration);
                WriteFolder(writer, move.CurrentFolder); WriteFolder(writer, move.RestoreFolder); writer.Write((int)move.ProviderKind);
                writer.Write(move.ConfirmedProviderLocation is not null);
                if (move.ConfirmedProviderLocation is { } remote)
                { writer.Write(remote.FolderProviderPath); writer.Write(remote.ProviderMessageId); writer.Write(remote.UidValidity.HasValue); if (remote.UidValidity is { } epoch) writer.Write(epoch); }
                writer.Write(move.CreationIdentity is not null);
                if (move.CreationIdentity is { } c)
                {
                    writer.Write(c.AccountId); writer.Write(c.AccountIncarnationId); writer.Write((int)c.ProviderKind); writer.Write(c.PrimaryAddress);
                    WriteOptional(writer,c.PrincipalIssuer); WriteOptional(writer,c.PrincipalSubject); WriteOptional(writer,c.PrincipalTenantId);
                    WriteOptional(writer,c.ImapWriterGeneration); WriteOptional(writer,c.ImapAuthorityDigest);
                }
            }
        }
        if (stream.Length is < 1 or > MaximumBytes) throw Invalid();
        var bytes = stream.ToArray(); return new(frozen, bytes, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    public static void RequireWholeOriginal(RuleOriginalEncodedUndo undo, RuleOriginalHistoricalFacts actualOriginal)
    {
        ArgumentNullException.ThrowIfNull(undo); ArgumentNullException.ThrowIfNull(actualOriginal);
        var request = undo.Request; var expected = request.SourceOriginal;
        if (actualOriginal.Disposition != RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal ||
            actualOriginal.ExecutionId != expected.ExecutionId || actualOriginal.DatabaseEpoch != expected.ExpectedDatabaseEpoch ||
            actualOriginal.JournalHeadRevision < expected.MinimumJournalHeadRevision ||
            actualOriginal.RosterIdentity != request.SourceRosterIdentity || actualOriginal.RosterSha256 != expected.ExpectedRosterSha256 ||
            actualOriginal.HeldSources.Count != 0 || actualOriginal.Groups.Count != actualOriginal.Receipts.Count) throw Invalid();
        var plans = Array.AsReadOnly(actualOriginal.Groups.Select(g => new RuleApplyMessagePlan(g.Message, g.SourceFolder,
            g.ProviderKind, g.Actions, g.CreationIdentity)).ToArray());
        var roster = RuleOriginalExecutionCodec.EncodeRoster(actualOriginal.RosterIdentity.DocumentGeneration,
            actualOriginal.RosterIdentity.DocumentFingerprint, actualOriginal.RosterIdentity.AccountIncarnationId, plans, []);
        var receipt = RuleOriginalExecutionCodec.EncodeAcknowledgedReceipt(expected.ExecutionId, roster, actualOriginal.Receipts);
        if (roster.Sha256 != expected.ExpectedRosterSha256 || receipt.Sha256 != request.SourceReceiptSha256) throw Invalid();
        var next = 0;
        for (var g = 0; g < actualOriginal.Groups.Count; g++)
        {
            var source = actualOriginal.Groups[g]; var acknowledged = actualOriginal.Receipts[g];
            var moveOrdinals = Enumerable.Range(0, source.Actions.Count).Where(i => source.Actions[i].Kind == RuleApplyActionKind.MoveToFolder).ToArray();
            if (moveOrdinals.Length == 0) continue;
            if (next >= request.Moves.Count) throw Invalid();
            var move = request.Moves[next++]; var first = acknowledged.Actions[moveOrdinals[0]];
            var last = acknowledged.Actions[moveOrdinals[^1]]; var lastProposal = source.Actions[moveOrdinals[^1]];
            if (move.OriginalGroupOrdinal != g || move.AccountId != source.Message.AccountId || move.MessageId != source.Message.Id ||
                move.MessageLocalIncarnationToken != source.MessageLocalIncarnationToken || move.ProviderKind != source.ProviderKind ||
                move.ExpectedCommittedPlacementGeneration != last.CommittedPlacementGeneration ||
                move.CurrentFolder.Id != lastProposal.TargetId || move.RestoreFolder.Id != first.PreviousFolderId) throw Invalid();
        }
        if (next != request.Moves.Count) throw Invalid(); // No eligible prefix or extra group.
    }

    public static string RestoreQueueId(string undoId, int originalGroupOrdinal)
    {
        if (!Hex(undoId,32) || originalGroupOrdinal is < 0 or >= 256) throw Invalid();
        return "rules-undo-"+undoId+"-"+originalGroupOrdinal.ToString("x3",CultureInfo.InvariantCulture);
    }

    public static bool TryDecode(IReadOnlyList<byte> input, string expectedHash, out RuleOriginalEncodedUndo? undo)
    {
        if (RuleOriginalSourceSqlCodecOwnership.Current is { } ownership)
        {
            return TryDecodeWithPhysicalOwnership(ownership , input, expectedHash, out undo);
        }

        undo = null;
        try
        {
            if (input is null || input.Count is < 1 or > MaximumBytes || !Hex(expectedHash,64)) return false;
            var bytes=input.ToArray(); if (Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()!=expectedHash) return false;
            using var stream=new MemoryStream(bytes,false); using var reader=new BinaryReader(stream,Utf8,leaveOpen:true);
            if (ReadText(reader)!="Tapal.RuleOriginalUndo.v3") return false;
            var id=ReadText(reader); var original=new RuleOriginalExecutionObservationRequest(ReadText(reader),ReadText(reader),ReadText(reader),ReadText(reader),ReadText(reader),reader.ReadInt64());
            var identity=new RuleOriginalRosterIdentity(ReadText(reader),ReadText(reader),ReadText(reader),ReadText(reader));
            var receiptHash=ReadText(reader); var previousHeld=ReadOptional(reader); var count=reader.ReadInt32(); if(count is <1 or >256)return false;
            var moves=new RuleOriginalUndoMovePlan[count];
            for(var i=0;i<count;i++)
            {
                var ordinal=reader.ReadInt32();var account=ReadText(reader);var message=ReadText(reader);var token=ReadText(reader);var placement=ReadText(reader);
                var current=ReadFolder(reader);var restore=ReadFolder(reader);var provider=(MailProviderKind)reader.ReadInt32();
                RemoteMessageLocation? remote=ReadBoolean(reader)?new(ReadText(reader),ReadText(reader),ReadBoolean(reader)?reader.ReadUInt32():null):null;
                QueueCreationIdentity? creation=ReadBoolean(reader)?new(ReadText(reader),ReadText(reader),(MailProviderKind)reader.ReadInt32(),ReadText(reader),ReadOptional(reader),ReadOptional(reader),ReadOptional(reader),ReadOptional(reader),ReadOptional(reader)):null;
                moves[i]=new(ordinal,account,message,token,placement,current,restore,provider,remote,creation);
            }
            if(stream.Position!=stream.Length)return false;
            var canonical=Encode(new(id,original,identity,receiptHash,Array.AsReadOnly(moves),previousHeld));
            if(!bytes.AsSpan().SequenceEqual(canonical.CopyBytes()))return false;
            undo=canonical;return true;
        }
        catch(Exception error) when(error is IOException or ArgumentException or OverflowException){return false;}
    }
    private static void WriteFolder(BinaryWriter w,MailFolder f)
    {w.Write(f.Id);w.Write(f.AccountId);w.Write(f.Name);w.Write((int)f.Kind);WriteOptional(w,f.ProviderPath);}
    private static MailFolder ReadFolder(BinaryReader r)=>new(ReadText(r),ReadText(r),ReadText(r),(WellKnownFolder)r.ReadInt32(),ReadOptional(r),0,0);
    private static void WriteOptional(BinaryWriter w,string? text){w.Write(text is not null);if(text is not null)w.Write(text);}
    private static string? ReadOptional(BinaryReader r)=>ReadBoolean(r)?ReadText(r):null;
    private static bool ReadBoolean(BinaryReader r)=>r.ReadByte() switch{0=>false,1=>true,_=>throw Invalid()};
    private static string ReadText(BinaryReader r)
    {
        if (RuleOriginalSourceSqlCodecOwnership.Current is { } ownership)
        {
            return ReadTextWithPhysicalOwnership(ownership , r);
        }

        // Bound a 7-bit encoded byte length before string materialization.
        var length=0;var shift=0;
        while(true){var b=r.ReadByte();if(shift>=28)throw Invalid();length|=(b&127)<<shift;if((b&128)==0)break;shift+=7;}
        if(length is <1 or >32768 || length>r.BaseStream.Length-r.BaseStream.Position)throw Invalid();
        var bytes=r.ReadBytes(length);if(bytes.Length!=length)throw Invalid();var text=Utf8.GetString(bytes);
        if(text.Length>8192)throw Invalid();return text;
    }
    private static RuleOriginalEncodedUndo EncodeWithPhysicalOwnership(RuleOriginalSourceSqlCodecOwnership.Invocation ownership, RuleOriginalUndoRequest source)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(source.SourceOriginal);
        ArgumentNullException.ThrowIfNull(source.SourceRosterIdentity); ArgumentNullException.ThrowIfNull(source.Moves);
        var original = source.SourceOriginal; var identity = source.SourceRosterIdentity;
        if (source.ReviewedPreviousHeldUndoId is { } previous && (!Hex(previous,32) || previous==source.UndoId || previous==original.ExecutionId)) throw Invalid();
        if (!Hex(source.UndoId, 32) || source.UndoId == original.ExecutionId ||
            !Hex(original.ExecutionId, 32) || !Hex(original.ProfileFingerprint, 64) ||
            !Hex(original.RequestFingerprint, 64) || !Hex(original.ExpectedRosterSha256, 64) ||
            !Hex(original.ExpectedDatabaseEpoch, 32) || original.MinimumJournalHeadRevision < 0 ||
            !Hex(source.SourceReceiptSha256, 64) || !Hex(identity.DocumentGeneration, 32) ||
            !Hex(identity.DocumentFingerprint, 64) || !Hex(identity.AccountIncarnationId, 32) ||
            identity.AccountIncarnationId.All(c => c == '0') || source.Moves.Count is < 1 or > 256) throw Invalid();
        var moves = new RuleOriginalUndoMovePlan[source.Moves.Count];
        var totalText = 0;
        string Text(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 8192 || value.IndexOf('\0') >= 0 ||
                value.Length > 100000 - totalText) throw Invalid();
            totalText += value.Length; _ = Utf8.GetByteCount(value); return value;
        }
        string? Optional(string? value) => value is null ? null : Text(value);
        MailFolder Folder(MailFolder value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!Enum.IsDefined(value.Kind) || value.AccountId != identity.AccountId) throw Invalid();
            return new(Text(value.Id), Text(value.AccountId), Text(value.Name), value.Kind,
                Optional(value.ProviderPath), 0, 0);
        }
        Text(identity.AccountId);
        var lastOrdinal = -1; var messages = new HashSet<string>(StringComparer.Ordinal);
        QueueCreationIdentity? commonIdentity = null;
        for (var i = 0; i < source.Moves.Count; i++)
        {
            var move = source.Moves[i] ?? throw Invalid();
            if (move.OriginalGroupOrdinal <= lastOrdinal || move.OriginalGroupOrdinal is < 0 or >= 256 ||
                move.AccountId != identity.AccountId || !messages.Add(move.MessageId) ||
                !Hex(move.MessageLocalIncarnationToken, 32) || !Hex(move.ExpectedCommittedPlacementGeneration, 32) ||
                !Enum.IsDefined(move.ProviderKind)) throw Invalid();
            lastOrdinal = move.OriginalGroupOrdinal;
            var current = Folder(move.CurrentFolder); var restore = Folder(move.RestoreFolder);
            RemoteMessageLocation? remote = move.ConfirmedProviderLocation is { } r ?
                new(Text(r.FolderProviderPath), Text(r.ProviderMessageId), r.UidValidity) : null;
            QueueCreationIdentity? creation = null;
            if (move.CreationIdentity is { } c)
            {
                if (c.AccountId != identity.AccountId || c.AccountIncarnationId != identity.AccountIncarnationId ||
                    c.ProviderKind != move.ProviderKind) throw Invalid();
                creation = new(Text(c.AccountId), c.AccountIncarnationId, c.ProviderKind, Text(c.PrimaryAddress),
                    Optional(c.PrincipalIssuer), Optional(c.PrincipalSubject), Optional(c.PrincipalTenantId),
                    Optional(c.ImapWriterGeneration), Optional(c.ImapAuthorityDigest));
            }
            var provider = move.ProviderKind is MailProviderKind.ImapSmtp or MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph;
            if(remote?.UidValidity==0 || move.ProviderKind!=MailProviderKind.ImapSmtp && remote?.UidValidity is not null)throw Invalid();
            if (provider != (remote is not null) || provider != (creation is not null) ||
                remote is not null && remote.FolderProviderPath != (current.ProviderPath ?? current.Name) ||
                i != 0 && creation != commonIdentity) throw Invalid();
            commonIdentity = creation;
            moves[i] = new(move.OriginalGroupOrdinal, Text(move.AccountId), Text(move.MessageId),
                move.MessageLocalIncarnationToken, move.ExpectedCommittedPlacementGeneration,
                current, restore, move.ProviderKind, remote, creation);
        }
        var frozen = source with { Moves = Array.AsReadOnly(moves), SourceOriginal = original with { }, SourceRosterIdentity = identity with { } };
        using var streamOwner = ownership.CreateStream(MaximumBytes);
        var stream = streamOwner.Value;
            try
            {

        using (var writerOwner = ownership.Acquire(() => new RuleOriginalSourceSqlCodecOwnership.OwnedBinaryWriter(stream, Utf8, ownership), value => value.Dispose()))
        {
            var writer=writerOwner.Value;
            try
            {

            writer.Write("Tapal.RuleOriginalUndo.v3"); writer.Write(source.UndoId);
            writer.Write(original.ExecutionId); writer.Write(original.ProfileFingerprint); writer.Write(original.RequestFingerprint);
            writer.Write(original.ExpectedRosterSha256); writer.Write(original.ExpectedDatabaseEpoch); writer.Write(original.MinimumJournalHeadRevision);
            writer.Write(identity.DocumentGeneration); writer.Write(identity.DocumentFingerprint); writer.Write(identity.AccountId); writer.Write(identity.AccountIncarnationId);
            writer.Write(source.SourceReceiptSha256); WriteOptional(writer,source.ReviewedPreviousHeldUndoId); writer.Write(moves.Length);
            foreach (var move in moves)
            {
                writer.Write(move.OriginalGroupOrdinal); writer.Write(move.AccountId); writer.Write(move.MessageId);
                writer.Write(move.MessageLocalIncarnationToken); writer.Write(move.ExpectedCommittedPlacementGeneration);
                WriteFolder(writer, move.CurrentFolder); WriteFolder(writer, move.RestoreFolder); writer.Write((int)move.ProviderKind);
                writer.Write(move.ConfirmedProviderLocation is not null);
                if (move.ConfirmedProviderLocation is { } remote)
                { writer.Write(remote.FolderProviderPath); writer.Write(remote.ProviderMessageId); writer.Write(remote.UidValidity.HasValue); if (remote.UidValidity is { } epoch) writer.Write(epoch); }
                writer.Write(move.CreationIdentity is not null);
                if (move.CreationIdentity is { } c)
                {
                    writer.Write(c.AccountId); writer.Write(c.AccountIncarnationId); writer.Write((int)c.ProviderKind); writer.Write(c.PrimaryAddress);
                    WriteOptional(writer,c.PrincipalIssuer); WriteOptional(writer,c.PrincipalSubject); WriteOptional(writer,c.PrincipalTenantId);
                    WriteOptional(writer,c.ImapWriterGeneration); WriteOptional(writer,c.ImapAuthorityDigest);
                }
            }

            }
            catch (Exception body)
            {
                writerOwner.RecordBodyFailure(body);
                streamOwner.RecordBodyFailure(body);
                throw;
            }
}
        if (stream.Length is < 1 or > MaximumBytes) throw Invalid();
        var bytes = ownership.Produce(() => stream.ToArray(), output: true).Value; return new(frozen, bytes, RuleOriginalExecutionCodec.Hash(bytes));

            }
            catch (Exception body)
            {
                streamOwner.RecordBodyFailure(body);
                throw;
            }}

    private static bool TryDecodeWithPhysicalOwnership(RuleOriginalSourceSqlCodecOwnership.Invocation ownership, IReadOnlyList<byte> input, string expectedHash, out RuleOriginalEncodedUndo? undo)
    {
        undo = null;
        try
        {
            if (input is null || input.Count is < 1 or > MaximumBytes || !Hex(expectedHash,64)) return false;
            var bytes=ownership.Produce(() => input.ToArray()).Value; if (RuleOriginalExecutionCodec.Hash(bytes)!=expectedHash) return false;
            using var streamOwner=ownership.Acquire(() => new MemoryStream(bytes,false), value => value.Dispose()); var stream=streamOwner.Value; using var readerOwner=ownership.Acquire(() => new BinaryReader(stream,Utf8,leaveOpen:true), value => value.Dispose()); var reader=readerOwner.Value;
            try
            {
            if (ReadText(reader)!="Tapal.RuleOriginalUndo.v3") return false;
            var id=ReadText(reader); var original=new RuleOriginalExecutionObservationRequest(ReadText(reader),ReadText(reader),ReadText(reader),ReadText(reader),ReadText(reader),reader.ReadInt64());
            var identity=new RuleOriginalRosterIdentity(ReadText(reader),ReadText(reader),ReadText(reader),ReadText(reader));
            var receiptHash=ReadText(reader); var previousHeld=ReadOptional(reader); var count=reader.ReadInt32(); if(count is <1 or >256)return false;
            var moves=new RuleOriginalUndoMovePlan[count];
            for(var i=0;i<count;i++)
            {
                var ordinal=reader.ReadInt32();var account=ReadText(reader);var message=ReadText(reader);var token=ReadText(reader);var placement=ReadText(reader);
                var current=ReadFolder(reader);var restore=ReadFolder(reader);var provider=(MailProviderKind)reader.ReadInt32();
                RemoteMessageLocation? remote=ReadBoolean(reader)?new(ReadText(reader),ReadText(reader),ReadBoolean(reader)?reader.ReadUInt32():null):null;
                QueueCreationIdentity? creation=ReadBoolean(reader)?new(ReadText(reader),ReadText(reader),(MailProviderKind)reader.ReadInt32(),ReadText(reader),ReadOptional(reader),ReadOptional(reader),ReadOptional(reader),ReadOptional(reader),ReadOptional(reader)):null;
                moves[i]=new(ordinal,account,message,token,placement,current,restore,provider,remote,creation);
            }
            if(stream.Position!=stream.Length)return false;
            var canonical=Encode(new(id,original,identity,receiptHash,Array.AsReadOnly(moves),previousHeld));
            if(!bytes.AsSpan().SequenceEqual(ownership.Produce(() => canonical.CopyBytes()).Value))return false;
            undo=canonical;return true;

            }
            catch (Exception body)
            {
                readerOwner.RecordBodyFailure(body);
                streamOwner.RecordBodyFailure(body);
                throw;
            }
        }
        catch(Exception error) when(error is IOException or ArgumentException or OverflowException){return false;}
    }

    private static string ReadTextWithPhysicalOwnership(RuleOriginalSourceSqlCodecOwnership.Invocation ownership, BinaryReader r)
    {
        // Bound a 7-bit encoded byte length before string materialization.
        var length=0;var shift=0;
        while(true){var b=r.ReadByte();if(shift>=28)throw Invalid();length|=(b&127)<<shift;if((b&128)==0)break;shift+=7;}
        if(length is <1 or >32768 || length>r.BaseStream.Length-r.BaseStream.Position)throw Invalid();
        using var bytesOwner=ownership.Produce(() => r.ReadBytes(length)); var bytes=bytesOwner.Value;try { if(bytes.Length!=length)throw Invalid();var text=Utf8.GetString(bytes);
        if(text.Length>8192)throw Invalid();return text; }
        catch (Exception body) { bytesOwner.RecordBodyFailure(body); throw; }
    }

}
