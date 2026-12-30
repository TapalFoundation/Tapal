namespace Tapal.Core.Domain;

/// <summary>
/// Describes projection of retained provider MIME bytes, not fetch freshness,
/// persistence acknowledgement, MIME conformance or content safety.
/// Unknown is reserved for content without an explicit projection observation.
/// </summary>
public enum ProviderContentProjectionStatus
{
    Unknown = 0,
    Complete = 1,
    RawRetained = 2
}

/// <summary>Stable bounded reason codes; provider content and exception text are not diagnostics.</summary>
public enum ProviderContentDiagnosticCode
{
    InvalidMessage = 1,
    MissingBody = 2,
    UnsupportedEntity = 3,
    DepthLimit = 4,
    UnsupportedCharset = 5,
    InvalidText = 6,
    AttachmentUnavailable = 7,
    MalformedStructure = 8,
    InvalidTransferEncoding = 9,
    ProjectionLimit = 10,
    ProjectionUnavailable = 11
}
