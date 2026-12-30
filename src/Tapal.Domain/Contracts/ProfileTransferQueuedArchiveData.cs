namespace Tapal.Core.Contracts;

// These observations have no replay, sender, credential, current-account or
// export authority. Byte values borrow their actual projection owner's lifetime.
public enum ProfileTransferQueuedKind : byte
{
    Send, SaveDraft, Move, Delete, Restore, Flag, Unflag,
    MarkRead, MarkUnread, Archive, ApplyLabel, RemoveLabel
}
public enum ProfileTransferQueuedFamily : byte
{
    Mail, NeutralDraft, NeutralMove, NeutralDelete, NeutralFlag,
    NeutralRead, NeutralArchive, NeutralLabel, GmailLabels,
    DirectDelete, GraphMove, GraphRead, GraphFlag, TrackedSend
}
public enum ProfileTransferQueuedCarrier : byte
{
    OperationQueue, ReviewDecisions, ScheduledInstances, DraftPublications,
    DraftCancellations, DraftBlobReferences, MessageLocations, ComposerRecovery
}
public enum ProfileTransferQueuedValueKind : byte { Null, Text, Integer, Boolean, Bytes, List, Object }
public enum ProfileTransferDiagnosticPresence : byte { Absent, Null, Empty, Present }
public sealed record ProfileTransferQueuedField(string Name, ProfileTransferQueuedValue Value);

public sealed class ProfileTransferQueuedValue
{
    private ProfileTransferQueuedValue(ProfileTransferQueuedValueKind kind, string? text = null,
        long number = 0, ReadOnlyMemory<byte> bytes = default,
        ProfileTransferQueuedValue[]? items = null, ProfileTransferQueuedField[]? fields = null)
    {
        Kind = kind; Text = text; Number = number; Bytes = bytes;
        Items = Array.AsReadOnly(items ?? []); Fields = Array.AsReadOnly(fields ?? []);
    }
    public ProfileTransferQueuedValueKind Kind { get; }
    public string? Text { get; }
    public long Number { get; }
    public ReadOnlyMemory<byte> Bytes { get; }
    public IReadOnlyList<ProfileTransferQueuedValue> Items { get; }
    public IReadOnlyList<ProfileTransferQueuedField> Fields { get; }
    public static ProfileTransferQueuedValue Null() => new(ProfileTransferQueuedValueKind.Null);
    public static ProfileTransferQueuedValue String(string value) => new(ProfileTransferQueuedValueKind.Text,
        value ?? throw new ArgumentNullException(nameof(value)));
    public static ProfileTransferQueuedValue Integer(long value) => new(ProfileTransferQueuedValueKind.Integer, number: value);
    public static ProfileTransferQueuedValue Boolean(bool value) => new(ProfileTransferQueuedValueKind.Boolean, number: value ? 1 : 0);
    public static ProfileTransferQueuedValue Binary(ReadOnlyMemory<byte> value) => new(ProfileTransferQueuedValueKind.Bytes, bytes: value);
    public static ProfileTransferQueuedValue List(IReadOnlyList<ProfileTransferQueuedValue> value) => new(ProfileTransferQueuedValueKind.List,
        items: value.ToArray());
    public static ProfileTransferQueuedValue Object(IReadOnlyList<ProfileTransferQueuedField> value) => new(ProfileTransferQueuedValueKind.Object,
        fields: value.OrderBy(f => f.Name, StringComparer.Ordinal).ToArray());
}
public sealed record ProfileTransferQueuedPayload(ProfileTransferQueuedKind Kind,
    ProfileTransferQueuedFamily Family, ProfileTransferQueuedValue Content);
// Slot zero is a queue row, one is prepared-send, two prepared-draft, three
// prepared-scheduled. They are independent of the raw editor representation.
public sealed record ProfileTransferQueuedPayloadSlot(byte Slot, ProfileTransferQueuedPayload Payload);
public sealed class ProfileTransferQueuedArchiveEntry
{
    public ProfileTransferQueuedArchiveEntry(ProfileTransferQueuedCarrier carrier, string sourceName,
        string sourceRole, int sourceSchemaVersion, long pageOrdinal, long rowOrdinal, long? sourceRowId,
        ProfileTransferQueuedValue content, IReadOnlyList<ProfileTransferQueuedPayloadSlot> payloads,
        bool usesTrackedSendSyntax = false)
    {
        Carrier = carrier; SourceName = sourceName; SourceRole = sourceRole; SourceSchemaVersion = sourceSchemaVersion;
        PageOrdinal = pageOrdinal; RowOrdinal = rowOrdinal; SourceRowId = sourceRowId;
        Content = content; Payloads = Array.AsReadOnly(payloads.ToArray());
        UsesTrackedSendSyntax = usesTrackedSendSyntax;
    }
    public ProfileTransferQueuedCarrier Carrier { get; }
    public string SourceName { get; }
    public string SourceRole { get; }
    public int SourceSchemaVersion { get; }
    public long PageOrdinal { get; }
    public long RowOrdinal { get; }
    public long? SourceRowId { get; }
    public ProfileTransferQueuedValue Content { get; }
    public IReadOnlyList<ProfileTransferQueuedPayloadSlot> Payloads { get; }
    // Exact declared portable framing, not a SQL version or effect grant.
    public bool UsesTrackedSendSyntax { get; }
    public int FormatVersion => 1;
    // Version one declares these structural categories; no source value or
    // substitute digest is present. Diagnostic presence is stored per operation.
    public IReadOnlyList<string> ExcludedAuthorityCategories => Array.AsReadOnly(new[]
    { "Credentials", "PrincipalBinding", "AccountIncarnation", "WriterAuthority", "ReplayLeaseOwner",
      "PresentationGeneration", "NativeInstanceTokens", "SourceCreationFingerprints" });
    public bool RequiresNewUserIntentAndReconsent => true; // Data, never a permission grant.
}
