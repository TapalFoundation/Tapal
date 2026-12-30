namespace Tapal.Core.Domain;

/// <summary>
/// A caller's complete, previously observed contact rows and one proposed
/// survivor. The store rechecks every persisted field before it writes.
/// </summary>
public sealed record ContactMergeAdmissionRequest(
    IReadOnlyList<Contact> ExpectedContacts,
    Contact MergedSurvivor);

public enum ContactMergeAdmissionDisposition
{
    Applied,
    Stale,
    Held
}
