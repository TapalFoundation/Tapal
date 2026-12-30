// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Core.Mail;

/// <summary>Inert local archive observations; no account incarnation or provider access.</summary>
public static class MailRestoreProjection
{
    // Each retained validation model and receiver includes immutable UTF16
    // copies, IDs, six/seven binding tuples, strict raw readback and inert map.
    public static long RequiredReceiverBytes(ProfileTransferSqlArchiveRow row)
    {
        if (row.TableName == "messages")
        {
            var json = RecipientJsonCharacters(row);
            // Receiver borrows immutable body/scalar backing from the retained
            // source root until its callback settles; it does not copy bodies.
            // 128/J: three strict inspection UTF8/DOM/string peaks plus generated
            // deserialize, worst6x escaping/backing/output, original FTS join.
            // 256/R: generated and captured arrays, ToArray, wrapper/control slots.
            // Fixed: model512, arrays/wrappers384, empty children/hash512,
            // 96 genuine retained command/parameter/readback control slots512,
            // fresh identity/map1024. The no-child original writer chain is
            // bounded below96; resources remain charged through full settlement.
            return checked(51584L + 128L * json + 256L * Math.Min(4096L, json));
        }
        long characters = 0;
        foreach (var field in row.Fields)
            characters = checked(characters + (field.Value.Text?.Length ?? 0));
        return checked(64L * 1024 + 32L * characters);
    }
    public static long RequiredValidationBytes(ProfileTransferSqlArchiveRow row)
    {
        if (row.TableName != "messages") return RequiredReceiverBytes(row);
        long text = 0;
        foreach (var field in row.Fields) text = checked(text + (field.Value.Text?.Length ?? 0));
        // Retain existing immutable UTF16 backing after original row retirement:
        // 2/text + 23 string headers32; snapshot512; three JSON controls512;
        // scalar accounting1024. 32/J bounds UTF8(3), DOM(16), GetString(2),
        // pool growth/backing and strict validation's simultaneous transient peak.
        return checked(3808L + 2L * text + 32L * RecipientJsonCharacters(row));
    }
    // Pure local outcome capacity only. Immutable source backing is counted
    // before any receiver/key/native factory; larger cohorts remain held.
    public static (int Intent,int Image) OutcomeCapacities(long characters,int roots,int uses,int records)
    {
        if(characters<0 || roots is <1 or >MailAssetRestoreOutcomeCodec.MaximumTargetRows ||
            uses is <1 or >MailAssetRestoreOutcomeCodec.MaximumUses || records is <1 or >MailAssetRestoreOutcomeCodec.MaximumRecords)
            throw new InvalidOperationException("The local MailV1 capacity is unavailable.");
        var intent=checked(8192L+records*2048L+uses*4096L+roots*1024L+16L*characters);
        var image=checked(8192L+roots*4096L+uses*4096L+16L*characters);
        if(intent>MailAssetRestoreOutcomeCodec.MaximumIntentBytes || image>MailAssetRestoreOutcomeCodec.MaximumMainImageBytes)
            throw new InvalidOperationException("The local MailV1 capacity is unavailable.");
        return(checked((int)intent),checked((int)image));
    }
    private static long RecipientJsonCharacters(ProfileTransferSqlArchiveRow row) =>
        checked((long)(row.Fields[5].Value.Text?.Length ?? 0) +
            (row.Fields[6].Value.Text?.Length ?? 0) + (row.Fields[18].Value.Text?.Length ?? 0));

    // These references remain owned by the same retained input root and its
    // cumulative validation credit. No copied JSON/list or independent issuer.
    public sealed record StructuredMessage(string Id, string AccountId, string FolderId,
        string? ThreadId, string From, string ToJson, string CcJson, string Subject,
        string Preview, string SourceDate, DateTimeOffset Date, bool IsRead, bool IsFlagged,
        string? Plain, string? Html, string? ProviderMessageId, string BccJson, bool HasKnownDate)
    {
        // Inert original values. Only the retained Session can resolve the
        // exact SQL alias to its authenticated record and privately issue a key.
        public bool HasAttachments { get; init; }
        public string? RawMimeAlias { get; init; }
        public long RecipientCharacters { get; init; }
    }
    public static bool TryCaptureMessage(ProfileTransferSqlArchiveRow row, CancellationToken token,
        out StructuredMessage? message) => TryCaptureMessageCore(row, token, false, out message);
    public static bool TryCaptureAssetMessage(ProfileTransferSqlArchiveRow row, CancellationToken token,
        out StructuredMessage? message) => TryCaptureMessageCore(row, token, true, out message);
    private static bool TryCaptureMessageCore(ProfileTransferSqlArchiveRow row, CancellationToken token,
        bool includeAssets, out StructuredMessage? message)
    {
        message = null; token.ThrowIfCancellationRequested();
        if (row.TableName != "messages" || !Tapal.Core.Domain.ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(row.SourceCatalog) ||
            row.SourceRowId is null || row.Fields.Count != (row.SourceCatalog is ProfileTransferSqlCarrierPolicy.MimeImportanceSourceCatalog or ProfileTransferSqlCarrierPolicy.MailSubscriptionSourceCatalog or ProfileTransferSqlCarrierPolicy.MailSubscriptionUserMarkSourceCatalog ? 25 : 23)) return false;
        var policy = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(
            ProfileTransferSqlCarrierPolicy.CaptureKnownTableId("messages"), row.SourceCatalog).Policy;
        if (row.SourceSchemaSha256 != policy.SchemaSha256 || row.Fields.Count != policy.Columns.Count) return false;
        for (var index = 0; index < policy.Columns.Count; index++)
            if (row.Fields[index].Name != policy.Columns[index].Name ||
                row.Fields[index].Value.Disposition != policy.Columns[index].Disposition) return false;
        try
        {
            var id = Text(0,false,true)!; var account = Text(1,false,true)!; var folder = Text(2,false,true)!;
            if (LegacySampleMailboxIdentity.IsReservedAccountId(account) || !Bit(10) || !Bit(11) ||
                !(includeAssets ? Bit(12) : Zero(12)) ||
                !(includeAssets ? Absent(13) || AssetAlias(13) : Absent(13)) ||
                !Zero(16) || !Bit(19) || !Zero(20) || !Absent(22)) return false;
            var omitted = row.Fields[21].Value;
            if (omitted.Kind != ProfileTransferSqlValueKind.DetailsOmitted ||
                omitted.Disposition != ProfileTransferSqlDisposition.DiagnosticDetailsOmitted ||
                omitted.Text is not null || omitted.NumberBits != 0 || omitted.RelationKind is not null) return false;
            // Derived MIME evidence is omitted by the exact Source115 policy.
            // Validate that closed tail, then retain only the original message;
            // a portable archive never reissues a live Importance observation.
            if (row.SourceCatalog is ProfileTransferSqlCarrierPolicy.MimeImportanceSourceCatalog or ProfileTransferSqlCarrierPolicy.MailSubscriptionSourceCatalog or ProfileTransferSqlCarrierPolicy.MailSubscriptionUserMarkSourceCatalog &&
                (!OmittedImportance(row.Fields[23].Value, policy.Columns[23].DeclaredType) ||
                 !OmittedImportance(row.Fields[24].Value, policy.Columns[24].DeclaredType))) return false;
            var plain = Text(14,true); var html = Text(15,true);
            if (plain is null && html is null) return false; // no fabricated complete empty body
            var dateText = Text(9,false)!;
            if (!DateTimeOffset.TryParse(dateText,CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind,out var date)) return false;
            var to = ClosedRecipients(5); var cc = ClosedRecipients(6); var bcc = ClosedRecipients(18);
            long recipients = 0, recipientCharacters = 0;
            Inspect(to); Inspect(cc); Inspect(bcc);
            // Original generic capture includes the fresh ID in its16MiB total.
            if (recipientCharacters > 16L * 1024 * 1024 - 32) return false;
            message = new(id,account,folder,Text(3,true),Text(4,false)!,to,cc,Text(7,false)!,
                Text(8,false)!,dateText,date,row.Fields[10].Value.NumberBits==1,row.Fields[11].Value.NumberBits==1,
                plain,html,Text(17,true),bcc,row.Fields[19].Value.NumberBits==1)
                { HasAttachments = row.Fields[12].Value.NumberBits == 1,
                    RawMimeAlias = Absent(13) ? null : row.Fields[13].Value.Text,
                    RecipientCharacters = recipientCharacters };
            return true;
            void Inspect(string json)
            {
                token.ThrowIfCancellationRequested();
                using var document = JsonDocument.Parse(json,new JsonDocumentOptions { MaxDepth=2 });
                if (document.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException();
                foreach (var entry in document.RootElement.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    if (++recipients > 4096 || entry.ValueKind != JsonValueKind.String) throw new InvalidDataException();
                    var value = entry.GetString() ?? throw new InvalidDataException();
                    if (value.Length > 4096 || !Unicode(value)) throw new InvalidDataException();
                    recipientCharacters = checked(recipientCharacters + value.Length);
                }
            }
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException or OverflowException)
        { token.ThrowIfCancellationRequested(); message=null; return false; }
        static bool OmittedImportance(ProfileTransferSqlValue? value, string declaredType) =>
            value is { Kind: ProfileTransferSqlValueKind.DetailsOmitted,
                Disposition: ProfileTransferSqlDisposition.AuthorityDetailsOmitted,
                Text: null, NumberBits: 0, RelationKind: null } &&
            Enum.IsDefined(value.Presence) &&
            (value.Presence != ProfileTransferSqlPresence.Empty || declaredType == "text");
        bool Bit(int index) => Number(index,0,1);
        bool AssetAlias(int index)
        {
            var value = row.Fields[index].Value;
            return value.Kind == ProfileTransferSqlValueKind.AssetReference &&
                value.Disposition == ProfileTransferSqlDisposition.AssembledAssetReference &&
                value.Presence == ProfileTransferSqlPresence.Present && value.NumberBits == 0 &&
                value.RelationKind is null && value.Text is { Length: >= 68 and <= 83 } text && Unicode(text);
        }
        bool Zero(int index) => Number(index,0,0);
        bool Number(int index,long minimum,long maximum)
        {
            var value=row.Fields[index].Value;
            return value.Kind==ProfileTransferSqlValueKind.Integer && value.Presence==ProfileTransferSqlPresence.Present &&
                value.NumberBits>=minimum && value.NumberBits<=maximum && value.Text is null && value.RelationKind is null;
        }
        bool Absent(int index)
        {
            var value=row.Fields[index].Value;
            return value.Kind==ProfileTransferSqlValueKind.Null && value.Presence==ProfileTransferSqlPresence.Null &&
                value.Text is null && value.NumberBits==0 && value.RelationKind is null;
        }
        string ClosedRecipients(int index) => Text(index,false,
            expectedKind:ProfileTransferSqlValueKind.ClosedStringListJson)!;
        string? Text(int index,bool nullable,bool identity=false,
            ProfileTransferSqlValueKind expectedKind=ProfileTransferSqlValueKind.Text)
        {
            token.ThrowIfCancellationRequested(); var value=row.Fields[index].Value;
            if (nullable && Absent(index)) return null;
            if (value.Kind!=expectedKind || value.Text is not { } text || value.NumberBits!=0 ||
                value.RelationKind is not null || value.Presence!=(text.Length==0 ? ProfileTransferSqlPresence.Empty : ProfileTransferSqlPresence.Present) ||
                !Unicode(text) || identity && (text.Length>65536 || string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl)))
                throw new InvalidDataException();
            return text; // body/HTML/preview LF and TAB are preserved
        }
    }
    private static bool Unicode(string value)
    {
        for (var index=0;index<value.Length;index++)
            if (char.IsSurrogate(value[index]) && (!char.IsHighSurrogate(value[index]) || ++index>=value.Length || !char.IsLowSurrogate(value[index]))) return false;
        return true;
    }
    // Complete original child metadata, borrowed from the same retained row.
    // No archived storage key is returned as a filesystem destination.
    public sealed record AssetChild(string MessageId, string? AttachmentId, long OriginalPartId,
        string? FileName, string ContentType, long Length, string? ContentHash, string Alias,
        bool MimeMetadataKnown, string? ContentId, string? Disposition);
    public static bool TryCaptureAssetChild(ProfileTransferSqlArchiveRow row, CancellationToken token,
        out AssetChild? child)
    {
        child = null; token.ThrowIfCancellationRequested();
        if (row.TableName is not ("attachments" or "mime_parts") || !Tapal.Core.Domain.ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(row.SourceCatalog) ||
            row.SourceRowId is null || row.Fields.Count != (row.TableName == "attachments" ? 10 : 6)) return false;
        var policy = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(
            ProfileTransferSqlCarrierPolicy.CaptureKnownTableId(row.TableName), row.SourceCatalog).Policy;
        if (row.SourceSchemaSha256 != policy.SchemaSha256) return false;
        for (var index = 0; index < policy.Columns.Count; index++)
            if (row.Fields[index].Name != policy.Columns[index].Name ||
                row.Fields[index].Value.Disposition != policy.Columns[index].Disposition) return false;
        try
        {
            var attachment = row.TableName == "attachments";
            var message = Text(1, false, identity: true)!;
            var id = attachment ? Text(0, false, identity: true) : null;
            var partId = attachment ? 0 : Number(0, long.MinValue, long.MaxValue);
            var name = Text(attachment ? 2 : 3, !attachment);
            var type = Text(attachment ? 3 : 2, false)!;
            var length = Number(4, 0, long.MaxValue);
            var hash = attachment ? Text(5, false) : null;
            if (hash is not null && (hash.Length != 64 || hash.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))) return false;
            var value = row.Fields[attachment ? 6 : 5].Value;
            if (value.Kind != ProfileTransferSqlValueKind.AssetReference ||
                value.Disposition != ProfileTransferSqlDisposition.AssembledAssetReference ||
                value.Presence != ProfileTransferSqlPresence.Present || value.NumberBits != 0 ||
                value.RelationKind is not null || value.Text is not { Length: >= 68 and <= 83 } alias || !Unicode(alias)) return false;
            var known = attachment && Number(7, 0, 1) == 1;
            var contentId = attachment ? Text(8, true) : null;
            var disposition = attachment ? Text(9, true) : null;
            // Unknown metadata cannot be promoted to confirmed absent headers.
            if (!known && (contentId is not null || disposition is not null)) return false;
            child = new(message, id, partId, name, type, length, hash, alias, known, contentId, disposition);
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or OverflowException)
        { token.ThrowIfCancellationRequested(); return false; }
        long Number(int index, long minimum, long maximum)
        {
            var value = row.Fields[index].Value;
            if (value.Kind != ProfileTransferSqlValueKind.Integer || value.Presence != ProfileTransferSqlPresence.Present ||
                value.NumberBits < minimum || value.NumberBits > maximum || value.Text is not null || value.RelationKind is not null)
                throw new InvalidDataException();
            return value.NumberBits;
        }
        string? Text(int index, bool nullable, bool identity = false)
        {
            var value = row.Fields[index].Value;
            if (nullable && value.Kind == ProfileTransferSqlValueKind.Null && value.Presence == ProfileTransferSqlPresence.Null &&
                value.Text is null && value.NumberBits == 0 && value.RelationKind is null) return null;
            if (value.Kind != ProfileTransferSqlValueKind.Text || value.Text is not { } text ||
                value.NumberBits != 0 || value.RelationKind is not null || !Unicode(text) || text.Length > 4096 ||
                value.Presence != (text.Length == 0 ? ProfileTransferSqlPresence.Empty : ProfileTransferSqlPresence.Present) ||
                identity && (string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl))) throw new InvalidDataException();
            return text;
        }
    }
    public static long RequiredAssetReceiverBytes(AssetChild child)
    {
        var text = checked((long)(child.FileName?.Length ?? 0) + child.ContentType.Length +
            (child.ContentId?.Length ?? 0) + (child.Disposition?.Length ?? 0));
        // Per child: source/target models and MIME headers2048; four retained
        // list/array/backing/reference controls1024; fresh32-character logical
        // ID and generated key2048; 32 original SQL command/parameter/readback
        // controls at512 each. 128/text covers original capture copies, UTF8/JSON
        // escaping/backing, incoming attachment JSON and original FTS name join.
        // Actual native/key/cipher/source-record destinations are charged by
        // their existing writer and retained source owners separately.
        return checked(21504L + 128L * text);
    }
    public static bool TryCapture(ProfileTransferSqlArchiveRow row, CancellationToken token,
        out MailAccount? account, out MailFolder? folder)
    {
        account = null; folder = null; token.ThrowIfCancellationRequested();
        if (row.TableName is not ("accounts" or "folders") || !Tapal.Core.Domain.ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(row.SourceCatalog) ||
            row.SourceRowId is null) return false;
        var policy = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(
            ProfileTransferSqlCarrierPolicy.CaptureKnownTableId(row.TableName), row.SourceCatalog).Policy;
        if (row.SourceSchemaSha256 != policy.SchemaSha256 || row.Fields.Count != policy.Columns.Count) return false;
        for (var index = 0; index < policy.Columns.Count; index++)
            if (row.Fields[index].Name != policy.Columns[index].Name ||
                row.Fields[index].Value.Disposition != policy.Columns[index].Disposition) return false;
        try
        {
            var id = Text(0, false)!;
            if (row.TableName == "accounts")
            {
                if (LegacySampleMailboxIdentity.IsReservedAccountId(id)) return false;
                var provider = Text(3, false)!;
                var kind = provider switch
                { "AppleMailImport" => MailProviderKind.AppleMailImport,
                    "ThunderbirdImport" => MailProviderKind.ThunderbirdImport,
                    "Maildir" => MailProviderKind.Maildir, _ => (MailProviderKind)(-1) };
                if ((int)kind < 0 || !Integer(4, 0, 1) || !OmittedAbsent(5)) return false;
                if (row.SourceCatalog is ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog or ProfileTransferSqlCarrierPolicy.GraphClaimInstancesSourceCatalog or ProfileTransferSqlCarrierPolicy.MimeImportanceSourceCatalog or ProfileTransferSqlCarrierPolicy.MailSubscriptionSourceCatalog or ProfileTransferSqlCarrierPolicy.MailSubscriptionUserMarkSourceCatalog &&
                    (!Integer(6, 0, 1) || !Integer(7, 0, 1) || !Integer(8, 0, 1) || !Integer(9, 0, 1) ||
                     !Integer(10, 0, long.MaxValue) || !Integer(11, 0, 1))) return false;
                // View policy and revision are inert source history; restored
                // local archive rows retain the target's historical defaults.
                account = new MailAccount(Copy(id), Copy(Text(1, false)!), Copy(Text(2, false, allowBlank: true)!), kind, false);
            }
            else
            {
                var kindText = Text(3, false)!;
                if (!Enum.TryParse<WellKnownFolder>(kindText, out var kind) || !Enum.IsDefined(kind) ||
                    kind.ToString() != kindText || !Integer(5, 0, long.MaxValue) || !Integer(6, 0, long.MaxValue)) return false;
                // Provider path/counts are observed syntax only. They are not
                // copied, resolved, accessed or treated as a provider identity.
                _ = Text(4, true);
                folder = new MailFolder(Copy(id), Copy(Text(1, false)!), Copy(Text(2, false)!), kind, null, 0, 0);
            }
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or OverflowException)
        { token.ThrowIfCancellationRequested(); account = null; folder = null; return false; }

        static string Copy(string text) => new(text.AsSpan());
        bool Integer(int index, long minimum, long maximum)
        {
            var value = row.Fields[index].Value;
            return value.Kind == ProfileTransferSqlValueKind.Integer && value.Presence == ProfileTransferSqlPresence.Present &&
                value.NumberBits >= minimum && value.NumberBits <= maximum && value.Text is null && value.RelationKind is null;
        }
        bool OmittedAbsent(int index)
        {
            var value = row.Fields[index].Value;
            return value.Kind == ProfileTransferSqlValueKind.DetailsOmitted &&
                value.Disposition == ProfileTransferSqlDisposition.AuthorityDetailsOmitted &&
                value.Presence == ProfileTransferSqlPresence.Null && value.Text is null &&
                value.NumberBits == 0 && value.RelationKind is null;
        }
        string? Text(int index, bool nullable, bool allowBlank = false)
        {
            token.ThrowIfCancellationRequested(); var value = row.Fields[index].Value;
            if (nullable && value.Kind == ProfileTransferSqlValueKind.Null && value.Presence == ProfileTransferSqlPresence.Null &&
                value.Text is null && value.NumberBits == 0 && value.RelationKind is null) return null;
            if (value.Kind != ProfileTransferSqlValueKind.Text || value.NumberBits != 0 || value.RelationKind is not null ||
                value.Text is not { } text ||
                value.Presence != (text.Length == 0 ? ProfileTransferSqlPresence.Empty : ProfileTransferSqlPresence.Present) ||
                text.Length > 65536 || (!allowBlank && string.IsNullOrWhiteSpace(text)) || text.Any(char.IsControl))
                throw new InvalidDataException("Unsupported local archive metadata.");
            return text;
        }
    }
}
