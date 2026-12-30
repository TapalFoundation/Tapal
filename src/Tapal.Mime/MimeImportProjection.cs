namespace Tapal.Mime;

public enum MimeImportDiagnosticCode
{
    InvalidMessage,
    MissingBody,
    UnsupportedEntity,
    DepthLimit,
    UnsupportedCharset,
    InvalidText,
    AttachmentUnavailable,
    MalformedStructure,
    InvalidTransferEncoding,
    ProjectionLimit
}

public sealed record MimeImportDiagnostic(MimeImportDiagnosticCode Code, string Message);

/// <summary>
/// Bounded observation of the top-level MIME body packaging, not proof that
/// ciphertext or a valid signature exists. Unknown never means unencrypted.
/// Only the parser can issue a positive declaration from accepted raw MIME.
/// </summary>
public enum MimeBodySecurityObservation
{
    Unknown = 0,
    DeclaredMultipartEncrypted = 1,
    DeclaredSmimeEnvelopedData = 2,
    DeclaredSmimeAuthenticatedEnvelopedData = 3,
    DeclaredSignedContainer = 4,
    OtherUnsupported = 5
}

/// <summary>Decoded display values; the document's raw bytes remain authoritative.</summary>
public sealed record MimeImportProjection(
    string? MessageId,
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string Subject,
    DateTimeOffset? Date,
    string? PlainTextBody,
    string? HtmlBody)
{
    /// <summary>Null means unavailable or unverified, never confirmed non-list.</summary>
    public VerifiedMimeListId? ListIdentity { get; internal init; }

    public VerifiedMimeImportance? Importance { get; internal init; }

    /// <summary>Opt-in local reply-header facts; never part of ordinary helper/JSON projection.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public MimeReplyHeaderObservation ReplyHeaders { get; internal init; } = MimeReplyHeaderObservation.Unknown;

    /// <summary>One exact parsed local send header, or null when absent or ambiguous.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ClientOperationId { get; internal init; }

    /// <summary>Opt-in literal original header facts; null remains Unknown.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public MimeUnsubscribeHeaderObservation? UnsubscribeHeaders { get; internal init; }

    /// <summary>Explicit complete raw protection inputs; absent remains Unknown.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Tapal.Core.Contracts.OriginalCleaningProtectionHeaderObservation? CleaningProtectionHeaders { get; internal init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public int CleaningProtectionChargedCharacters { get; internal init; }

    /// <summary>Additional ingestion-only evidence; never ordinary body credit.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Tapal.Core.Contracts.OriginalCleaningProtectionHeaderObservation? IngestionCleaningProtectionHeaders { get; internal init; }
}

/// <summary>
/// Metadata for one decoded attachment. Ordinals are zero-based and preserve
/// distinct occurrences, including empty files and repeated content or filenames.
/// FileName is display metadata, not a filesystem path.
/// </summary>
public sealed record MimeImportAttachment(
    int Ordinal,
    string FileName,
    string MediaType,
    string? Disposition,
    string? ContentId,
    long Length,
    string Sha256);
