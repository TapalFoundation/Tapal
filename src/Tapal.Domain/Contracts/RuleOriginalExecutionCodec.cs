using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>Original source data, never account or document write authority.</summary>
public sealed record RuleOriginalRosterIdentity(
    string DocumentGeneration, string DocumentFingerprint,
    string AccountId, string AccountIncarnationId);

/// <summary>Private immutable version-1 bytes and their exact digest.</summary>
public sealed class RuleOriginalEncodedRoster
{
    private readonly byte[] bytes;
    internal RuleOriginalRosterWire Wire { get; }

    internal RuleOriginalEncodedRoster(RuleOriginalRosterWire wire, byte[] ownedBytes)
    {
        Wire = wire;
        bytes = ownedBytes;
        Bytes = Array.AsReadOnly(bytes);
        Sha256 = RuleOriginalExecutionCodec.Hash(bytes);
        Identity = new(wire.DocumentGeneration, wire.DocumentFingerprint,
            wire.AccountId, wire.AccountIncarnationId);
        GroupCount = wire.EligibleGroups.Count + wire.HeldSources.Count;
        ActionCount = wire.EligibleGroups.Sum(group => group.Actions.Count);
    }

    public IReadOnlyList<byte> Bytes { get; }
    public string Sha256 { get; }
    public RuleOriginalRosterIdentity Identity { get; }
    public int GroupCount { get; }
    public int ActionCount { get; }
    public int HeldGroupCount => Wire.HeldSources.Count;
    public int FormatVersion => Wire.FormatVersion;
    public RuleOriginalFutureOrigin? FutureOrigin => Wire.FutureOrigin;
    public byte[] CopyBytes() => (byte[])bytes.Clone();
}

/// <summary>Encoded historical receipt data, not a receipt issuer.</summary>
public sealed class RuleOriginalEncodedReceipt
{
    private readonly byte[] bytes;
    internal RuleOriginalEncodedReceipt(byte[] ownedBytes)
    {
        bytes = ownedBytes;
        Bytes = Array.AsReadOnly(bytes);
        Sha256 = RuleOriginalExecutionCodec.Hash(bytes);
    }
    public IReadOnlyList<byte> Bytes { get; }
    public string Sha256 { get; }
    public byte[] CopyBytes() => (byte[])bytes.Clone();
}

/// <summary>One immutable historical source; it cannot recreate a live issuer.</summary>
public sealed class RuleOriginalHistoricalGroup
{
    internal RuleOriginalHistoricalGroup(RuleOriginalRosterGroupWire wire)
    {
        Message = wire.ExpectedMessage;
        MessageLocalIncarnationToken = wire.MessageLocalIncarnationToken;
        SourceFolder = wire.ExpectedSourceFolder;
        ProviderKind = wire.ExpectedProviderKind;
        Actions = wire.Actions;
        CreationIdentity = wire.CreationIdentity;
    }
    public MailMessageSummary Message { get; }
    public string MessageLocalIncarnationToken { get; }
    public MailFolder SourceFolder { get; }
    public MailProviderKind ProviderKind { get; }
    public IReadOnlyList<RuleApplyActionProposal> Actions { get; }
    public QueueCreationIdentity? CreationIdentity { get; }
}

/// <summary>
/// Semantically consistent historical data only. The caller must own the actual
/// observation, trusted profile/backup continuity and original producer close.
/// Parsing does not prove a local commit, provider delivery or current Undo authority.
/// </summary>
public sealed class RuleOriginalHistoricalFacts
{
    internal RuleOriginalHistoricalFacts(RuleOriginalExecutionObservationRequest expected,
        RuleOriginalExecutionObservation observation, RuleOriginalEncodedRoster roster,
        IReadOnlyList<RuleOriginalApplyGroupReceipt> receipts)
    {
        ExecutionId = expected.ExecutionId;
        Disposition = observation.Disposition;
        DatabaseEpoch = observation.DatabaseEpoch!;
        JournalHeadRevision = observation.JournalHeadRevision!.Value;
        RosterIdentity = roster.Identity;
        FutureOrigin = roster.FutureOrigin;
        RosterSha256 = roster.Sha256;
        Groups = Array.AsReadOnly(roster.Wire.EligibleGroups
            .Select(group => new RuleOriginalHistoricalGroup(group)).ToArray());
        HeldSources = roster.Wire.HeldSources;
        Receipts = receipts;
    }
    public string ExecutionId { get; }
    public RuleOriginalExecutionObservationDisposition Disposition { get; }
    public string DatabaseEpoch { get; }
    public long JournalHeadRevision { get; }
    public RuleOriginalRosterIdentity RosterIdentity { get; }
    public RuleOriginalFutureOrigin? FutureOrigin { get; }
    public string RosterSha256 { get; }
    public IReadOnlyList<RuleOriginalHistoricalGroup> Groups { get; }
    public IReadOnlyList<RuleOriginalApplyHeldSource> HeldSources { get; }
    public IReadOnlyList<RuleOriginalApplyGroupReceipt> Receipts { get; }
}

/// <summary>
/// Bounded version-1 data encoding and historical validation shared by the
/// original producer, store and recovery. It never returns a write request,
/// creates an execution ID or acquires account/document/Undo authority.
/// </summary>
public static partial class RuleOriginalExecutionCodec
{
    public const int MaximumGroups = 256;
    public const int MaximumActions = 4096;
    public const int MaximumJsonBytes = 1048576;
    public const int MaximumTextCharacters = 8192;
    public const int MaximumRosterTextCharacters = 100000;
    public const int MaximumRecipientsPerList = 256;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static RuleOriginalEncodedRoster EncodeRoster(
        string documentGeneration, string documentFingerprint,
        string accountIncarnationId, IReadOnlyList<RuleApplyMessagePlan> plans,
        IReadOnlyList<RuleOriginalApplyHeldSource> heldSources) =>
        EncodeRosterCore(documentGeneration, documentFingerprint, accountIncarnationId, plans, heldSources, null);

    private static RuleOriginalEncodedRoster EncodeRosterCore(
        string documentGeneration, string documentFingerprint, string accountIncarnationId,
        IReadOnlyList<RuleApplyMessagePlan> plans, IReadOnlyList<RuleOriginalApplyHeldSource> heldSources,
        RuleOriginalFutureOrigin? futureOrigin)
    {
        if (!AccountIncarnation(documentGeneration) || !LowerHex(documentFingerprint, 64) ||
            !AccountIncarnation(accountIncarnationId)) throw Invalid();
        ArgumentNullException.ThrowIfNull(plans);
        ArgumentNullException.ThrowIfNull(heldSources);
        var planCount = plans.Count;
        var heldCount = heldSources.Count;
        if (planCount is < 1 or > MaximumGroups || heldCount < 0 ||
            heldCount > MaximumGroups - planCount) throw Invalid();
        var text = new TextBudget();
        if (futureOrigin is not null)
        {
            if (planCount != 1 || heldCount != 0) throw Invalid();
            CaptureFutureOrigin(futureOrigin, text);
        }
        var captured = new RuleOriginalRosterGroupWire[planCount];
        var sources = new HashSet<string>(StringComparer.Ordinal);
        var actions = 0;
        string? accountId = null;
        QueueCreationIdentity? creation = null;
        for (var index = 0; index < planCount; index++)
        {
            var source = plans[index] ?? throw Invalid();
            var message = CaptureMessage(source.ExpectedMessage, text);
            var folder = CaptureFolder(source.ExpectedSourceFolder, text);
            var proposals = CaptureActions(source.Actions, text, ref actions);
            var identity = CaptureCreationIdentity(source.CreationIdentity, text);
            if (index == 0) { accountId = message.AccountId; creation = identity; }
            if (!string.Equals(message.AccountId, accountId, StringComparison.Ordinal) ||
                !string.Equals(folder.AccountId, accountId, StringComparison.Ordinal) ||
                !string.Equals(folder.Id, message.FolderId, StringComparison.Ordinal) ||
                !Enum.IsDefined(source.ExpectedProviderKind) ||
                !Equals(identity, creation) || !sources.Add(message.Id) ||
                identity is not null &&
                    (!string.Equals(identity.AccountId, accountId, StringComparison.Ordinal) ||
                     !string.Equals(identity.AccountIncarnationId, accountIncarnationId, StringComparison.Ordinal) ||
                     identity.ProviderKind != source.ExpectedProviderKind)) throw Invalid();
            captured[index] = new(message, message.LocalIncarnationToken!, folder,
                source.ExpectedProviderKind, proposals, identity);
        }
        var held = new RuleOriginalApplyHeldSource[heldCount];
        for (var index = 0; index < heldCount; index++)
        {
            var source = heldSources[index] ?? throw Invalid();
            text.Reference(source.AccountId); text.Reference(source.MessageId); text.Reference(source.Reason);
            if (!string.Equals(source.AccountId, accountId, StringComparison.Ordinal) ||
                !sources.Add(source.MessageId)) throw Invalid();
            held[index] = source with { };
        }
        if (futureOrigin is not null) RequireFuturePlan(futureOrigin, captured[0]);
        var wire = new RuleOriginalRosterWire(futureOrigin is null ? RuleOriginalApplyRequest.RosterFormatVersion : 4,
            documentGeneration, documentFingerprint, accountId!, accountIncarnationId,
            Array.AsReadOnly(captured), Array.AsReadOnly(held)) { FutureOrigin = futureOrigin };
        return new(wire, Serialize(wire, RuleOriginalExecutionJsonContext.Default.RosterV1));
    }

    public static RuleOriginalEncodedReceipt EncodeAcknowledgedReceipt(
        string executionId, RuleOriginalEncodedRoster original,
        IReadOnlyList<RuleOriginalApplyGroupReceipt> groups)
    {
        ArgumentNullException.ThrowIfNull(original);
        var captured = CaptureAndValidateReceipt(executionId, original.Wire, groups);
        return new(Serialize(captured, RuleOriginalExecutionJsonContext.Default.ReceiptV1));
    }

    // Ordinals mean the original supplied version-1 order. The codec never
    // sorts or recaptures them from UI text, locale or the current mailbox.
    public static string OriginalQueueId(string executionId, int groupOrdinal, int actionOrdinal)
    {
        if (!LowerHex(executionId, 32) || groupOrdinal is < 0 or >= MaximumGroups ||
            actionOrdinal is < 0 or >= MaximumActions) throw Invalid();
        return "rules-" + executionId + "-" +
            groupOrdinal.ToString("x3", CultureInfo.InvariantCulture) + "-" +
            actionOrdinal.ToString("x4", CultureInfo.InvariantCulture);
    }

    private static MailMessageSummary CaptureMessage(MailMessageSummary source, TextBudget text)
    {
        ArgumentNullException.ThrowIfNull(source);
        text.Reference(source.Id); text.Reference(source.AccountId); text.Reference(source.FolderId);
        text.Value(source.From, required: true); text.Value(source.Subject, required: true);
        text.Value(source.BodyPreview, required: true); text.Value(source.ThreadId);
        text.Value(source.ProviderMessageId); text.Value(source.LocalIncarnationToken);
        if (!LowerHex(source.LocalIncarnationToken, 32)) throw Invalid();
        return source with
        {
            To = CaptureRecipients(source.To, text), Cc = CaptureRecipients(source.Cc, text),
            // These JsonIgnored MIME/category/Importance/Focus observations are not part of the
            // original version-1 wire and cannot be recovered as stored facts.
            MailingListEvidence = InboxMailingListEvidence.Unknown,
            CategoryEvidence = InboxCategoryEvidence.Unknown,
            RecordedImportance = MailImportance.Unknown,
            FocusReason = null
        };
    }

    private static IReadOnlyList<string> CaptureRecipients(IReadOnlyList<string> source, TextBudget text)
    {
        ArgumentNullException.ThrowIfNull(source);
        var count = source.Count;
        if (count is < 0 or > MaximumRecipientsPerList) throw Invalid();
        var values = new string[count];
        for (var index = 0; index < count; index++)
        {
            var value = source[index]; text.Value(value, required: true); values[index] = value;
        }
        return Array.AsReadOnly(values);
    }

    private static MailFolder CaptureFolder(MailFolder source, TextBudget text)
    {
        ArgumentNullException.ThrowIfNull(source);
        text.Reference(source.Id); text.Reference(source.AccountId);
        text.Value(source.Name, required: true); text.Value(source.ProviderPath);
        if (!Enum.IsDefined(source.Kind)) throw Invalid();
        return source with { };
    }

    private static IReadOnlyList<RuleApplyActionProposal> CaptureActions(
        IReadOnlyList<RuleApplyActionProposal> source, TextBudget text, ref int total)
    {
        ArgumentNullException.ThrowIfNull(source);
        var count = source.Count;
        if (count < 1 || count > MaximumActions - total) throw Invalid();
        total += count;
        var values = new RuleApplyActionProposal[count];
        var ruleIds = new HashSet<string>(StringComparer.Ordinal);
        var previousOrder = 0;
        for (var index = 0; index < count; index++)
        {
            var action = source[index] ?? throw Invalid();
            text.Reference(action.RuleId); text.Reference(action.RuleName);
            text.Value(action.TargetId); text.Value(action.TargetName); text.Value(action.TargetProviderPath);
            if (!Enum.IsDefined(action.Kind) || action.RuleOrder <= previousOrder ||
                action.RuleOrder > MaximumActions || !ruleIds.Add(action.RuleId) ||
                action.TargetFolderKind is { } folderKind && !Enum.IsDefined(folderKind) ||
                (action.Kind is RuleApplyActionKind.MoveToFolder or RuleApplyActionKind.ApplyLabel) &&
                    string.IsNullOrWhiteSpace(action.TargetId) ||
                action.Kind == RuleApplyActionKind.MoveToFolder && action.TargetFolderKind is null)
                throw Invalid();
            previousOrder = action.RuleOrder;
            values[index] = action with { };
        }
        return Array.AsReadOnly(values);
    }

    private static QueueCreationIdentity? CaptureCreationIdentity(QueueCreationIdentity? source, TextBudget text)
    {
        if (source is null) return null;
        text.Reference(source.AccountId); text.Value(source.AccountIncarnationId, required: true);
        text.Value(source.PrimaryAddress, required: true); text.Value(source.PrincipalIssuer);
        text.Value(source.PrincipalSubject); text.Value(source.PrincipalTenantId);
        text.Value(source.ImapWriterGeneration); text.Value(source.ImapAuthorityDigest);
        if (!AccountIncarnation(source.AccountIncarnationId) || !Enum.IsDefined(source.ProviderKind)) throw Invalid();
        return source with { };
    }

    private static RuleOriginalApplyGroupReceipt[] CaptureAndValidateReceipt(
        string executionId, RuleOriginalRosterWire original,
        IReadOnlyList<RuleOriginalApplyGroupReceipt> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        if (!LowerHex(executionId, 32) || original.HeldSources.Count != 0 ||
            groups.Count != original.EligibleGroups.Count) throw Invalid();
        var captured = new RuleOriginalApplyGroupReceipt[original.EligibleGroups.Count];
        for (var groupIndex = 0; groupIndex < captured.Length; groupIndex++)
        {
            var group = groups[groupIndex] ?? throw Invalid();
            var expected = original.EligibleGroups[groupIndex];
            if (!string.Equals(group.AccountId, original.AccountId, StringComparison.Ordinal) ||
                !string.Equals(group.MessageId, expected.ExpectedMessage.Id, StringComparison.Ordinal) ||
                !string.Equals(group.MessageLocalIncarnationToken, expected.MessageLocalIncarnationToken, StringComparison.Ordinal) ||
                !string.Equals(group.AccountIncarnationId, original.AccountIncarnationId, StringComparison.Ordinal) ||
                group.Actions is null || group.Actions.Count != expected.Actions.Count ||
                (original.FutureOrigin is null ? group.FuturePostQueueContentWitness is not null :
                    !MailFutureRoutingLedgerStorageFormat.Hash(group.FuturePostQueueContentWitness))) throw Invalid();
            var receipts = new RuleApplyActionReceipt[expected.Actions.Count];
            var projectedFolder = expected.ExpectedSourceFolder.Id;
            string? precedingPlacement = null;
            var queuedMoves = 0;
            for (var index = 0; index < receipts.Length; index++)
            {
                var receipt = group.Actions[index] ?? throw Invalid();
                var action = expected.Actions[index];
                var operationKind = original.FutureOrigin is not null
                    ? MessageOperationKind.Move : ExpectedOperationKind(expected.ExpectedProviderKind, action);
                if (!string.Equals(receipt.RuleId, action.RuleId, StringComparison.Ordinal) ||
                    receipt.Kind != action.Kind || receipt.OperationKind != operationKind ||
                    operationKind is not null && expected.CreationIdentity is null ||
                    operationKind is null && receipt.OperationId is not null ||
                    operationKind is not null && !string.Equals(receipt.OperationId,
                        OriginalQueueId(executionId, groupIndex, index), StringComparison.Ordinal)) throw Invalid();
                if (action.Kind == RuleApplyActionKind.MoveToFolder)
                {
                    if (string.Equals(action.TargetId, projectedFolder, StringComparison.Ordinal) ||
                        !string.Equals(receipt.PreviousFolderId, projectedFolder, StringComparison.Ordinal) ||
                        !LowerHex(receipt.PreviousPlacementGeneration, 32) ||
                        !LowerHex(receipt.CommittedPlacementGeneration, 32) ||
                        string.Equals(receipt.PreviousPlacementGeneration, receipt.CommittedPlacementGeneration, StringComparison.Ordinal) ||
                        precedingPlacement is not null && !string.Equals(
                            receipt.PreviousPlacementGeneration, precedingPlacement, StringComparison.Ordinal)) throw Invalid();
                    if (operationKind is not null && ++queuedMoves > 1) throw Invalid();
                    projectedFolder = action.TargetId!;
                    precedingPlacement = receipt.CommittedPlacementGeneration;
                }
                else if (receipt.PreviousFolderId is not null || receipt.PreviousPlacementGeneration is not null ||
                    receipt.CommittedPlacementGeneration is not null) throw Invalid();
                if (expected.ExpectedProviderKind == MailProviderKind.MicrosoftGraph &&
                    queuedMoves != 0 && index != receipts.Length - 1) throw Invalid();
                receipts[index] = receipt with { };
            }
            captured[groupIndex] = group with { Actions = Array.AsReadOnly(receipts) };
        }
        return captured;
    }

    private static MessageOperationKind? ExpectedOperationKind(
        MailProviderKind provider, RuleApplyActionProposal action)
    {
        var replay = provider is MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph or MailProviderKind.ImapSmtp;
        return action.Kind switch
        {
            RuleApplyActionKind.MarkRead when replay => MessageOperationKind.MarkRead,
            RuleApplyActionKind.Flag when replay => MessageOperationKind.Flag,
            RuleApplyActionKind.MoveToFolder when replay => action.TargetFolderKind switch
            {
                WellKnownFolder.Trash => MessageOperationKind.Delete,
                WellKnownFolder.Archive => MessageOperationKind.Archive,
                _ => MessageOperationKind.Move
            },
            RuleApplyActionKind.ApplyLabel when
                (provider is MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph) &&
                !string.IsNullOrWhiteSpace(action.TargetProviderPath) => MessageOperationKind.ApplyLabel,
            _ => null
        };
    }

    private sealed class TextBudget
    {
        private int count;
        internal void Reference(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw Invalid();
            Value(value, required: true);
        }
        internal void Value(string? value, bool required = false)
        {
            if (value is null) { if (required) throw Invalid(); return; }
            if (value.Length > MaximumTextCharacters || value.Length > MaximumRosterTextCharacters - count) throw Invalid();
            ValidateUtf16(value);
            count += value.Length;
        }
    }

    private static byte[] Serialize<T>(T value, JsonTypeInfo<T> metadata)
    {
        if (RuleOriginalSourceSqlCodecOwnership.Current is { } ownership)
        {
            return SerializeWithPhysicalOwnership<T>(ownership , value, metadata);
        }

        using var output = new CappedOutput();
        JsonSerializer.Serialize(output, value, metadata);
        return output.CopyBytes();
    }

    private sealed class SelectedCappedOutput(MemoryStream actual) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => actual.Length;
        public override long Position { get => actual.Position; set => throw new NotSupportedException(); }
        public override void Write(byte[] value, int offset, int count) => Write(value.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> value)
        { if (value.Length > MaximumJsonBytes - actual.Length) throw Invalid(); actual.Write(value); }
        public override void Flush() { }
        public override int Read(byte[] value, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class CappedOutput : Stream
    {
        private readonly MemoryStream buffer = new();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => buffer.Length;
        public override long Position { get => buffer.Position; set => throw new NotSupportedException(); }
        public override void Write(byte[] value, int offset, int count) => Write(value.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> value)
        {
            if (value.Length > MaximumJsonBytes - buffer.Length) throw Invalid();
            buffer.Write(value);
        }
        public override void Flush() { }
        public override int Read(byte[] value, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        internal byte[] CopyBytes()
        {
            if (buffer.Length < 1) throw Invalid();
            return buffer.ToArray();
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) buffer.Dispose();
            base.Dispose(disposing);
        }
    }

    internal static string Hash(ReadOnlySpan<byte> bytes)
    {
        if (RuleOriginalSourceSqlCodecOwnership.Current is { } ownership)
        {
            using var digest = ownership.Produce(() => new byte[32]);
            try { SHA256.HashData(bytes, digest.Value); return Convert.ToHexString(digest.Value).ToLowerInvariant(); }
            catch (Exception body) { digest.RecordBodyFailure(body); throw; }
        }
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }
    private static bool LowerHex(string? value, int length)
    {
        if (value is null || value.Length != length) return false;
        foreach (var character in value)
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }
    private static bool AccountIncarnation(string? value) =>
        Guid.TryParseExact(value, "N", out var incarnation) && incarnation != Guid.Empty &&
        string.Equals(incarnation.ToString("N"), value, StringComparison.Ordinal);
    private static void ValidateUtf16(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsLowSurrogate(value[index])) throw Invalid();
            if (char.IsHighSurrogate(value[index]) &&
                (++index >= value.Length || !char.IsLowSurrogate(value[index]))) throw Invalid();
        }
    }
    private static InvalidDataException Invalid() =>
        new("The original Rules data is malformed, inconsistent or exceeds supported bounds. Keep the original identity for review.");
    private static byte[] SerializeWithPhysicalOwnership<T>(RuleOriginalSourceSqlCodecOwnership.Invocation ownership, T value, JsonTypeInfo<T> metadata)
    {
            using var outputOwner = ownership.CreateStream(MaximumJsonBytes);
            try
            {
                var output = new SelectedCappedOutput(outputOwner.Value);
                using (var writerOwner = ownership.Acquire(() => new Utf8JsonWriter(output, new JsonWriterOptions
                {
                    Encoder = metadata.Options.Encoder,
                    Indented = metadata.Options.WriteIndented,
                    IndentCharacter = metadata.Options.IndentCharacter,
                    IndentSize = metadata.Options.IndentSize,
                    MaxDepth = metadata.Options.MaxDepth == 0 ? 64 : metadata.Options.MaxDepth,
                    NewLine = metadata.Options.NewLine,
                    SkipValidation = true
                }), writer => writer.Dispose()))
                {
                    try
                    {
                        JsonSerializer.Serialize(writerOwner.Value, value, metadata);
                        writerOwner.Value.Flush();
                    }
                    catch (Exception body) { writerOwner.RecordBodyFailure(body); throw; }
                }
                if (outputOwner.Value.Length < 1) throw Invalid();
                return ownership.Produce(() => outputOwner.Value.ToArray(), output: true).Value;
            }
            catch (Exception body) { outputOwner.RecordBodyFailure(body); throw; }}

}
