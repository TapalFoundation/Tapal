namespace Tapal.Core.Contracts;

// Historical authenticated content only. No field, omission marker, digest or
// constructor issues a source read, current principal, image pairing or restore.
public enum ProfileTransferPhotoPresence : byte { Absent, Null, Empty, Present }
public enum ProfileTransferPhotoFieldKind : byte { Text, Integer, Timestamp, Excluded }

public sealed record ProfileTransferPhotoArchiveField(string Name,
    ProfileTransferPhotoFieldKind Kind, ProfileTransferPhotoPresence Presence,
    string? Text = null, int Integer = 0, DateTimeOffset Timestamp = default);

public sealed class ProfileTransferPhotoArchiveData
{
    public ProfileTransferPhotoArchiveData(IReadOnlyList<ProfileTransferPhotoArchiveField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        Fields = Array.AsReadOnly(fields.ToArray()); // Fixed snapshot across awaited sinks.
    }
    public IReadOnlyList<ProfileTransferPhotoArchiveField> Fields { get; }
    public int FormatVersion => 1;
    public bool RequiresFreshBindingAndConsent => true; // Data, never permission.
}
