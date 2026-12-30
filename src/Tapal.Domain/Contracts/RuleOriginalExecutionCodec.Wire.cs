using System.Text.Json.Serialization;
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

// Keep these declarations and their nested existing Domain record types in the
// same order as the dormant store's original version-1 private records. No
// naming/enum/date/null converter or generated-only default is introduced.
internal sealed record RuleOriginalRosterGroupWire(
    MailMessageSummary ExpectedMessage,
    string MessageLocalIncarnationToken,
    MailFolder ExpectedSourceFolder,
    MailProviderKind ExpectedProviderKind,
    IReadOnlyList<RuleApplyActionProposal> Actions,
    QueueCreationIdentity? CreationIdentity);

internal sealed record RuleOriginalRosterWire(
    int FormatVersion,
    string DocumentGeneration,
    string DocumentFingerprint,
    string AccountId,
    string AccountIncarnationId,
    IReadOnlyList<RuleOriginalRosterGroupWire> EligibleGroups,
    IReadOnlyList<RuleOriginalApplyHeldSource> HeldSources)
{
    // Absent in every old format1 byte stream; closed action4 requires it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RuleOriginalFutureOrigin? FutureOrigin { get; init; }
}

// Explicit generated metadata is available on trimmed/native-AOT targets. The
// codec never requests an unregistered runtime type or reflection fallback.
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(RuleOriginalRosterWire), TypeInfoPropertyName = "RosterV1")]
[JsonSerializable(typeof(RuleOriginalApplyGroupReceipt[]), TypeInfoPropertyName = "ReceiptV1")]
internal sealed partial class RuleOriginalExecutionJsonContext : JsonSerializerContext;
