namespace Tapal.Core.Domain;

/// <summary>
/// Public content availability observation, without a private publication token.
/// Unknown with history is invalidated provider content, not legacy fallback.
/// Complete describes a retained MIME projection, not remote freshness or safety.
/// RawRetained has an original but no usable projected body/attachment list.
/// </summary>
public sealed record ProviderContentObservation(
    ProviderContentProjectionStatus Status,
    IReadOnlyList<ProviderContentDiagnosticCode> Diagnostics,
    bool HasProviderHistory)
{
    public static ProviderContentObservation LegacyUnobserved { get; } = new(
        ProviderContentProjectionStatus.Unknown, Array.Empty<ProviderContentDiagnosticCode>(), false);

    public bool IsLegacyUnobserved => Status == ProviderContentProjectionStatus.Unknown && !HasProviderHistory;

    /// <summary>False does not certify completeness of historical/local data.</summary>
    public bool RequiresProjectionHold => Status != ProviderContentProjectionStatus.Complete && !IsLegacyUnobserved;
}
