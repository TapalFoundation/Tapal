using Innvt.Framework.Core.Localization;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

// One finite current-value policy. Ordinary appearance aliases these constants;
// source admission never supplies deserializer defaults or historical aliases.
public static class AppearanceRestoreProjection
{
    public const int CurrentSchemaVersion = 3;
    public const string SystemThemeMode = "System", LightThemeMode = "Light", DarkThemeMode = "Dark";
    public const string ComfortableDensity = "Comfortable", CompactDensity = "Compact", HighDensity = "High Density";
    public const int MaximumOutputBytes = 4096;
    public const long SourceProjectionBytes = 131072;
    // Fixed pre-factory receiver credit (KiB):64 control/loan/receipt slots +
    // 96 bounded path/string copies +32 closed values/language working state +
    // 64 generated serializer/options/output +64 original writer/helper/buffer +
    // 64 strict raw/UTF8/JSON/DTO readback +128 borrowed native metadata buffers +
    // 0 extra reserve =512KiB. Control allocation allows 128 genuine Root
    // ancestors (the original registry bound) *384 bytes for one reserved
    // external TCS/task/dictionary entry and retained references, plus16KiB
    // original child/loan/receipt controls; checked capacities64 owners/16
    // external entries are reserved before effect factories. Visible capacities
    // are source bounds; SDK object layouts remain END qualifications.
    // This is held across all original child
    // factories/retirement, not refunded on one callback. Source credit separately
    // retains complete wire + inspected codec model +128KiB projection working.
    // Runtime/generated serializer/regex/native loader internals remain explicit
    // SDK dependencies; this finite source bound is not an allocator/runtime pass.
    public const long ReceiverBytes = 524288;
    public static bool TryProject(ProfileTransferDocumentArchiveEntry entry, out SupportedRestoreAppearanceValues? value)
    {
        value = null;
        if (entry.SourceSlot is not { DefinitionOrdinal: 3, Role: ProfileTransferDocumentRole.Current, SourceOccurrence: 0 } ||
            entry.FixedDocumentName != "appearance-preferences.json" || entry.Presence != ProfileTransferDocumentPresence.Present ||
            entry.SourceSchemaVersion != CurrentSchemaVersion || entry.SourceForm is not
                (ProfileTransferDocumentSourceForm.Plaintext or ProfileTransferDocumentSourceForm.AuthenticatedEnvelope) ||
            entry.SourceEncoding is null || !Enum.IsDefined(entry.SourceEncoding.Value) || entry.SourceFileLength is null ||
            entry.ObservedRepairHeldSlot is not null || entry.StructurallyExcludedCategories.Count != 0 ||
            entry.Content.Kind != ProfileTransferDocumentValueKind.Object || entry.Content.Fields.Count != 6) return false;
        string? theme = null, density = null, language = null; bool? motion = null; bool contrast = false; var seen = 0;
        foreach (var field in entry.Content.Fields)
        {
            var node = field.Value;
            if (node.Items.Count != 0 || node.Fields.Count != 0 || node.Relationship is not null || node.HistoricalKind is not null) return false;
            int bit;
            switch (field.Name)
            {
                case "schemaVersion": bit = 1; if (node.Kind != ProfileTransferDocumentValueKind.Number || node.Text != "3") return false; break;
                case "themeMode": bit = 2; if (node.Kind != ProfileTransferDocumentValueKind.Text || node.Text is not
                    (SystemThemeMode or LightThemeMode or DarkThemeMode)) return false; theme = node.Text; break;
                case "density": bit = 4; if (node.Kind != ProfileTransferDocumentValueKind.Text || node.Text is not
                    (ComfortableDensity or CompactDensity or HighDensity)) return false; density = node.Text; break;
                case "reducedMotionOverride": bit = 8; if (node.Kind is not (ProfileTransferDocumentValueKind.Null or ProfileTransferDocumentValueKind.Boolean)) return false;
                    motion = node.Kind == ProfileTransferDocumentValueKind.Null ? null : node.Boolean; break;
                case "highContrastEnabled": bit = 16; if (node.Kind != ProfileTransferDocumentValueKind.Boolean) return false; contrast = node.Boolean; break;
                case "uiLanguageTag": bit = 32; if (node.Kind == ProfileTransferDocumentValueKind.Null) break;
                    if (node.Kind != ProfileTransferDocumentValueKind.Text || !LanguageTags.IsWellFormed(node.Text)) return false;
                    language = LanguageTags.Normalize(node.Text!); break;
                default: return false;
            }
            if ((seen & bit) != 0) return false; seen |= bit;
        }
        if (seen != 63) return false;
        value = new(CurrentSchemaVersion, theme!, density!, motion, contrast, language); return true;
    }
}
