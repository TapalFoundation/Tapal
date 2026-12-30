using System.Text.Json.Serialization;

namespace Tapal.Core.Contracts;

// Separate generated metadata preserves every version-1 DTO/property order.
internal sealed record RuleOriginalPreviewCaptureWire(
    int FormatVersion, string DocumentGeneration, string DocumentFingerprint,
    RuleOriginalPreviewCaptureDisposition Disposition, string WholeReason,
    IReadOnlyList<RuleOriginalPreviewDocumentRule> SavedRules,
    IReadOnlyList<RuleOriginalPreviewSource> Sources,
    IReadOnlyList<RuleOriginalPreviewHeldRule> HeldRules);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(RuleOriginalPreviewCaptureWire), TypeInfoPropertyName = "PreviewCaptureV2")]
internal sealed partial class RuleOriginalPreviewCaptureJsonContext : JsonSerializerContext;
