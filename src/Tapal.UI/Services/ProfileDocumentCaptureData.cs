namespace Tapal.App.Services;

// Closed logical observations only. No constructor, hash, schema value or
// parsed document grants a writer, provider grant, restore or replay authority.
public enum ProfileDocumentPresence { Absent, Present }
public enum ProfileDocumentSourceForm { Plaintext, AuthenticatedEnvelope, RepairJournal }
public enum ProfileDocumentPayloadEncoding { Utf8, Utf16LittleEndian, Utf16BigEndian }
public enum ProfileDocumentTransfer { CompleteLogicalPayload, CredentialProjection, ExcludedAuthorization }
public enum ProfileDocumentExclusionAction { None, ReconsentRequired }
public enum ProfileDocumentRole { Current, LegacyBackup, PreparedTemporary, ResetHeld, ResetNew, ResetJournal }

public sealed record ProfileDocumentFact(
    string RelativeName,
    ProfileDocumentRole Role,
    ProfileDocumentPresence Presence,
    int? SourceSchemaVersion,
    ProfileDocumentSourceForm? SourceForm,
    ProfileDocumentPayloadEncoding? PayloadEncoding,
    ProfileDocumentTransfer Transfer,
    ReadOnlyMemory<byte> LogicalPayload,
    string? LogicalPayloadSha256,
    long? SourceFileLength,
    IReadOnlyList<string> ExcludedFields,
    ProfileDocumentExclusionAction ExclusionAction = ProfileDocumentExclusionAction.None);

public sealed record ProfileDocumentSnapshot(
    int FormatVersion,
    IReadOnlyList<ProfileDocumentFact> Documents,
    long LogicalPayloadBytes);
