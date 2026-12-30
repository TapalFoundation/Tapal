using System.Text;
using System.Text.Json;
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

public static partial class RuleOriginalExecutionCodec
{
    private static readonly string[] RosterFields = ["FormatVersion", "DocumentGeneration", "DocumentFingerprint",
        "AccountId", "AccountIncarnationId", "EligibleGroups", "HeldSources"];
    private static readonly string[] GroupFields = ["ExpectedMessage", "MessageLocalIncarnationToken",
        "ExpectedSourceFolder", "ExpectedProviderKind", "Actions", "CreationIdentity"];
    private static readonly string[] MessageFields = ["Id", "AccountId", "FolderId", "From", "To", "Cc",
        "Subject", "BodyPreview", "Date", "IsRead", "IsFlagged", "HasAttachments", "ThreadId",
        "ProviderMessageId", "HasKnownDate"];
    private static readonly string[] FolderFields = ["Id", "AccountId", "Name", "Kind", "ProviderPath", "TotalCount", "UnreadCount"];
    private static readonly string[] ActionFields = ["RuleId", "RuleName", "RuleOrder", "Kind", "TargetId", "TargetName", "TargetProviderPath", "TargetFolderKind"];
    private static readonly string[] CreationFields = ["AccountId", "AccountIncarnationId", "ProviderKind", "PrimaryAddress",
        "PrincipalIssuer", "PrincipalSubject", "PrincipalTenantId", "ImapWriterGeneration", "ImapAuthorityDigest"];
    private static readonly string[] HeldFields = ["AccountId", "MessageId", "Reason"];
    private static readonly string[] ReceiptGroupFields = ["AccountId", "MessageId", "Actions", "MessageLocalIncarnationToken", "AccountIncarnationId"];
    private static readonly string[] FutureRosterFields = [.. RosterFields, "FutureOrigin"];
    private static readonly string[] FutureReceiptGroupFields = [.. ReceiptGroupFields, "FuturePostQueueContentWitness"];
    private static readonly string[] ReceiptActionFields = ["RuleId", "Kind", "OperationId", "OperationKind", "PreviousFolderId",
        "PreviousPlacementGeneration", "CommittedPlacementGeneration"];

    /// <summary>
    /// Validates representation and original data consistency only. In particular,
    /// public caller-supplied expectations and observations are not trusted receipt
    /// issuers, outside-database continuity witnesses or permission to repeat Apply.
    /// Missing, unsupported, foreign or malformed data returns false unchanged.
    /// </summary>
    public static bool TryDecodeHistorical(
        RuleOriginalExecutionObservationRequest expected,
        RuleOriginalRosterIdentity expectedRoster,
        RuleOriginalExecutionObservation observation,
        out RuleOriginalHistoricalFacts? facts)
    {
        facts = null;
        if (expected is null || expectedRoster is null || observation is null) return false;
        try
        {
            if (!LowerHex(expected.ExecutionId, 32) || !LowerHex(expected.ProfileFingerprint, 64) ||
                !LowerHex(expected.RequestFingerprint, 64) || !LowerHex(expected.ExpectedRosterSha256, 64) ||
                !LowerHex(expected.ExpectedDatabaseEpoch, 32) || expected.MinimumJournalHeadRevision < 0 ||
                !string.Equals(observation.DatabaseEpoch, expected.ExpectedDatabaseEpoch, StringComparison.Ordinal) ||
                observation.JournalHeadRevision is not { } head || head < expected.MinimumJournalHeadRevision ||
                !string.Equals(observation.RosterSha256, expected.ExpectedRosterSha256, StringComparison.Ordinal) ||
                observation.Disposition is not (RuleOriginalExecutionObservationDisposition.OriginalPending or
                    RuleOriginalExecutionObservationDisposition.OriginalHeld or
                    RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal)) return false;

            var rosterBytes = CopyBoundedBytes(observation.RosterBytes);
            if (!string.Equals(Hash(rosterBytes), expected.ExpectedRosterSha256, StringComparison.Ordinal)) return false;
            using var rosterDocument = ParseBoundedDocument(rosterBytes);
            var roster = ReadRoster(rosterDocument.RootElement);
            if (roster.FormatVersion!=(observation.RosterFormatVersion??1) ||
                roster.Identity != expectedRoster || observation.GroupCount != roster.GroupCount ||
                observation.ActionCount != roster.ActionCount ||
                !rosterBytes.AsSpan().SequenceEqual(roster.CopyBytes())) return false;

            IReadOnlyList<RuleOriginalApplyGroupReceipt> receipts = Array.Empty<RuleOriginalApplyGroupReceipt>();
            if (observation.Disposition == RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal)
            {
                if (!LowerHex(observation.ReceiptSha256, 64)) return false;
                var receiptBytes = CopyBoundedBytes(observation.ReceiptBytes);
                if (!string.Equals(Hash(receiptBytes), observation.ReceiptSha256, StringComparison.Ordinal)) return false;
                using var receiptDocument = ParseBoundedDocument(receiptBytes);
                var parsed = ReadReceipts(receiptDocument.RootElement,roster.FormatVersion==4);
                var captured = CaptureAndValidateReceipt(expected.ExecutionId, roster.Wire, parsed);
                var canonical = Serialize(captured, RuleOriginalExecutionJsonContext.Default.ReceiptV1);
                if (!receiptBytes.AsSpan().SequenceEqual(canonical)) return false;
                receipts = Array.AsReadOnly(captured);
            }
            else if (observation.ReceiptBytes is not null || observation.ReceiptSha256 is not null) return false;
            facts = new(expected, observation, roster, receipts);
            return true;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or
            ArgumentException or OverflowException)
        {
            // Do not leak original private payload or exception text in recovery.
            return false;
        }
    }

    private static byte[] CopyBoundedBytes(IReadOnlyList<byte>? source)
    {
        if (RuleOriginalSourceSqlCodecOwnership.Current is { } ownership)
        {
            return CopyBoundedBytesWithPhysicalOwnership(ownership , source);
        }

        if (source is null) throw Invalid();
        var count = source.Count;
        if (count is < 1 or > MaximumJsonBytes) throw Invalid();
        var bytes = new byte[count];
        for (var index = 0; index < count; index++) bytes[index] = source[index];
        return bytes;
    }

    private static JsonDocument ParseBoundedDocument(byte[] bytes)
    {
        // Bound every token before DOM string materialization; the whole DOM is
        // also limited by the already copied <=1MiB input and finite depth.
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 12 });
        var tokens = 0;
        while (reader.Read())
        {
            if (++tokens > 300000) throw Invalid();
            if (reader.TokenType is not (JsonTokenType.PropertyName or JsonTokenType.String)) continue;
            var maximum = reader.TokenType == JsonTokenType.PropertyName ? 256 : MaximumTextCharacters * 6;
            if (reader.ValueSpan.Length > maximum) throw Invalid();
            _ = StrictUtf8.GetCharCount(reader.ValueSpan);
            ValidateEscapedUnicode(reader.ValueSpan);
        }
        return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 12 });
    }

    private static RuleOriginalEncodedRoster ReadRoster(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var hasFuture = value.TryGetProperty("FutureOrigin", out _);
        var fields = Fields(value, hasFuture ? FutureRosterFields : RosterFields);
        var format = Integer(fields[0]);
        if (format != (hasFuture ? 4 : RuleOriginalApplyRequest.RosterFormatVersion)) throw Invalid();
        var generation = Text(fields[1]);
        var fingerprint = Text(fields[2]);
        var account = Text(fields[3]);
        var incarnation = Text(fields[4]);
        var count = ArrayLength(fields[5], 1, MaximumGroups);
        var heldCount = ArrayLength(fields[6], 0, MaximumGroups - count);
        var plans = new RuleApplyMessagePlan[count];
        var actionCount = 0;
        var index = 0;
        foreach (var groupValue in fields[5].EnumerateArray())
        {
            var group = Fields(groupValue, GroupFields);
            var message = ReadMessage(group[0]) with { LocalIncarnationToken = Text(group[1]) };
            var folder = ReadFolder(group[2]);
            var provider = ProviderKind(group[3]);
            var actions = ReadActions(group[4], ref actionCount);
            var creation = ReadCreation(group[5]);
            plans[index++] = new(message, folder, provider, actions, creation);
        }
        var held = new RuleOriginalApplyHeldSource[heldCount];
        index = 0;
        foreach (var heldValue in fields[6].EnumerateArray())
        {
            var source = Fields(heldValue, HeldFields);
            held[index++] = new(Text(source[0]), Text(source[1]), Text(source[2]));
        }
        var encoded = hasFuture
            ? EncodeFutureRoster(generation, fingerprint, incarnation, plans, ReadFutureOrigin(fields[7]))
            : EncodeRoster(generation, fingerprint, incarnation, plans, held);
        if (hasFuture && heldCount != 0) throw Invalid();
        if (!string.Equals(account, encoded.Identity.AccountId, StringComparison.Ordinal)) throw Invalid();
        return encoded;
    }

    private static MailMessageSummary ReadMessage(JsonElement value)
    {
        var fields = Fields(value, MessageFields);
        var date = fields[8];
        if (date.ValueKind != JsonValueKind.String || !date.TryGetDateTimeOffset(out var instant)) throw Invalid();
        return new(Text(fields[0]), Text(fields[1]), Text(fields[2]), Text(fields[3]),
            ReadRecipients(fields[4]), ReadRecipients(fields[5]), Text(fields[6]), Text(fields[7]),
            instant, Boolean(fields[9]), Boolean(fields[10]), Boolean(fields[11]),
            OptionalText(fields[12]), OptionalText(fields[13])) { HasKnownDate = Boolean(fields[14]) };
    }

    private static IReadOnlyList<string> ReadRecipients(JsonElement value)
    {
        var count = ArrayLength(value, 0, MaximumRecipientsPerList);
        var recipients = new string[count];
        var index = 0;
        foreach (var recipient in value.EnumerateArray()) recipients[index++] = Text(recipient);
        return Array.AsReadOnly(recipients);
    }

    private static MailFolder ReadFolder(JsonElement value)
    {
        var fields = Fields(value, FolderFields);
        return new(Text(fields[0]), Text(fields[1]), Text(fields[2]), FolderKind(fields[3]),
            OptionalText(fields[4]), Long(fields[5]), Long(fields[6]));
    }

    private static IReadOnlyList<RuleApplyActionProposal> ReadActions(JsonElement value, ref int total)
    {
        var count = ArrayLength(value, 1, MaximumActions - total);
        total += count;
        var actions = new RuleApplyActionProposal[count];
        var index = 0;
        foreach (var actionValue in value.EnumerateArray())
        {
            var fields = Fields(actionValue, ActionFields);
            actions[index++] = new(Text(fields[0]), Text(fields[1]), Integer(fields[2]), ActionKind(fields[3]),
                OptionalText(fields[4]), OptionalText(fields[5]), OptionalText(fields[6]),
                fields[7].ValueKind == JsonValueKind.Null ? null : FolderKind(fields[7]));
        }
        return Array.AsReadOnly(actions);
    }

    private static QueueCreationIdentity? ReadCreation(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        var fields = Fields(value, CreationFields);
        return new(Text(fields[0]), Text(fields[1]), ProviderKind(fields[2]), Text(fields[3]),
            OptionalText(fields[4]), OptionalText(fields[5]), OptionalText(fields[6]),
            OptionalText(fields[7]), OptionalText(fields[8]));
    }

    private static RuleOriginalApplyGroupReceipt[] ReadReceipts(JsonElement value, bool future = false)
    {
        var count = ArrayLength(value, 1, MaximumGroups);
        var groups = new RuleOriginalApplyGroupReceipt[count];
        var total = 0;
        var index = 0;
        foreach (var groupValue in value.EnumerateArray())
        {
            var fields = Fields(groupValue, future ? FutureReceiptGroupFields : ReceiptGroupFields);
            var actionCount = ArrayLength(fields[2], 1, MaximumActions - total);
            total += actionCount;
            var actions = new RuleApplyActionReceipt[actionCount];
            var actionIndex = 0;
            foreach (var actionValue in fields[2].EnumerateArray())
            {
                var action = Fields(actionValue, ReceiptActionFields);
                actions[actionIndex++] = new(Text(action[0]), ActionKind(action[1]), OptionalText(action[2]),
                    action[3].ValueKind == JsonValueKind.Null ? null : OperationKind(action[3]), OptionalText(action[4]))
                {
                    PreviousPlacementGeneration = OptionalText(action[5]),
                    CommittedPlacementGeneration = OptionalText(action[6])
                };
            }
            groups[index++] = new(Text(fields[0]), Text(fields[1]), Array.AsReadOnly(actions))
            {
                MessageLocalIncarnationToken = OptionalText(fields[3]), AccountIncarnationId = OptionalText(fields[4]),
                FuturePostQueueContentWitness = future ? Text(fields[5]) : null
            };
        }
        return groups;
    }

    private static JsonElement[] Fields(JsonElement value, string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var fields = new JsonElement[names.Length];
        var seen = 0UL;
        foreach (var property in value.EnumerateObject())
        {
            var index = Array.IndexOf(names, property.Name);
            if (index < 0 || (seen & (1UL << index)) != 0) throw Invalid();
            seen |= 1UL << index;
            fields[index] = property.Value;
        }
        if (seen != (1UL << names.Length) - 1) throw Invalid();
        return fields;
    }
    private static int ArrayLength(JsonElement value, int minimum, int maximum)
    {
        if (value.ValueKind != JsonValueKind.Array) throw Invalid();
        var count = value.GetArrayLength();
        if (count < minimum || count > maximum) throw Invalid();
        return count;
    }
    private static string Text(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) throw Invalid();
        var text = value.GetString() ?? throw Invalid();
        if (text.Length > MaximumTextCharacters) throw Invalid();
        ValidateUtf16(text);
        return text;
    }
    private static string? OptionalText(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : Text(value);
    private static int Integer(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number)) throw Invalid();
        return number;
    }
    private static long Long(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number)) throw Invalid();
        return number;
    }
    private static bool Boolean(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true, JsonValueKind.False => false, _ => throw Invalid()
    };
    private static MailProviderKind ProviderKind(JsonElement value)
    {
        var kind = (MailProviderKind)Integer(value);
        return Enum.IsDefined(kind) ? kind : throw Invalid();
    }
    private static WellKnownFolder FolderKind(JsonElement value)
    {
        var kind = (WellKnownFolder)Integer(value);
        return Enum.IsDefined(kind) ? kind : throw Invalid();
    }
    private static RuleApplyActionKind ActionKind(JsonElement value)
    {
        var kind = (RuleApplyActionKind)Integer(value);
        return Enum.IsDefined(kind) ? kind : throw Invalid();
    }
    private static MessageOperationKind OperationKind(JsonElement value)
    {
        var kind = (MessageOperationKind)Integer(value);
        return Enum.IsDefined(kind) ? kind : throw Invalid();
    }

    // Validate raw escaped pairs before JsonDocument/GetString can replace an
    // isolated escaped surrogate. Literal escaped backslashes are skipped.
    private static void ValidateEscapedUnicode(ReadOnlySpan<byte> value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != (byte)'\\') continue;
            if (++index >= value.Length) throw Invalid();
            if (value[index] != (byte)'u') continue;
            if (index + 4 >= value.Length) throw Invalid();
            var scalar = Hex4(value.Slice(index + 1, 4));
            index += 4;
            if (scalar is >= 0xDC00 and <= 0xDFFF) throw Invalid();
            if (scalar is not (>= 0xD800 and <= 0xDBFF)) continue;
            if (index + 6 >= value.Length || value[index + 1] != (byte)'\\' ||
                value[index + 2] != (byte)'u' ||
                Hex4(value.Slice(index + 3, 4)) is not (>= 0xDC00 and <= 0xDFFF)) throw Invalid();
            index += 6;
        }
    }
    private static int Hex4(ReadOnlySpan<byte> digits)
    {
        var result = 0;
        foreach (var digit in digits)
        {
            var value = digit switch
            {
                >= (byte)'0' and <= (byte)'9' => digit - (byte)'0',
                >= (byte)'a' and <= (byte)'f' => digit - (byte)'a' + 10,
                >= (byte)'A' and <= (byte)'F' => digit - (byte)'A' + 10,
                _ => -1
            };
            if (value < 0) throw Invalid();
            result = result * 16 + value;
        }
        return result;
    }
    private static byte[] CopyBoundedBytesWithPhysicalOwnership(RuleOriginalSourceSqlCodecOwnership.Invocation ownership, IReadOnlyList<byte>? source)
    {
        if (source is null) throw Invalid();
        var count = source.Count;
        if (count is < 1 or > MaximumJsonBytes) throw Invalid();
        var slot = ownership.Produce(() => new byte[count]); var bytes = slot.Value;
        try
        {
        for (var index = 0; index < count; index++) bytes[index] = source[index];
        return bytes;
        }
        catch (Exception body) { slot.RecordBodyFailure(body); throw; }
    }

}
