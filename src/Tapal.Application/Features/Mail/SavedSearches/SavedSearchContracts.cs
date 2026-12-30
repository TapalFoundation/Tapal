using System.Text.Json.Serialization;
using Tapal.Core.Contracts;

namespace Tapal.App.Services;

public sealed record SavedSearchDefinition(
    string Id,
    string Name,
    string SearchText,
    string From,
    string To,
    string After,
    string Before,
    string? FolderId,
    string? FolderName,
    string? LabelId,
    string? LabelName,
    bool UnreadOnly,
    bool FlaggedOnly,
    bool HasAttachments,
    bool HasOpenReminder = false,
    bool IsCleanupCandidate = false,
    bool ImportedOnly = false)
{
    public string Subject { get; init; } = string.Empty;

    // Schema5 is must-understand; old documents omit this and retain false.
    public bool ReadOnly { get; init; }

    // Schema6 is must-understand; older definitions retain false.
    public bool DraftsOnly { get; init; }

    // Null is omitted only for literal legacy records; normalized schema7 writes Any explicitly.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MailSearchImportance? Importance { get; init; }

    // Schema8 is must-understand. Literal legacy records omit this member.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? VipContactsOnly { get; init; }

    /// <summary>Null retains the historical workspace-wide local view.</summary>
    public SavedSearchAccountScope? AccountScope { get; init; }
}

/// <summary>A local historical account observation, never provider permission.</summary>
public sealed record SavedSearchAccountScope(string AccountId, string AccountIncarnationId, string DisplayName)
{
    public bool IsValid() => !string.IsNullOrWhiteSpace(AccountId) && AccountId.Length <= 4096 &&
        !string.IsNullOrWhiteSpace(DisplayName) && DisplayName.Length <= 4096 &&
        AccountIncarnationId is not null && Guid.TryParseExact(AccountIncarnationId, "N", out var incarnation) &&
        incarnation != Guid.Empty && string.Equals(incarnation.ToString("N"), AccountIncarnationId, StringComparison.Ordinal);
}

public sealed record SavedSearchDocument(
    int SchemaVersion,
    DateTimeOffset ExportedAtUtc,
    IReadOnlyList<SavedSearchDefinition> Searches);
