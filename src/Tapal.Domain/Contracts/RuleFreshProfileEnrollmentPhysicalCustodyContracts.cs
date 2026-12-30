namespace Tapal.Core.Contracts;

/// <summary>
/// Physical custody for the actual admitted enrollment producer. Implementing
/// this interface grants no creation, native, marker, restore or effect authority.
/// The real creation lease verifies its privately registered current producer
/// before retaining an owner, and joins that owner's actual retirement before
/// its connection and lifecycle can retire.
/// </summary>
public interface IRuleFreshProfileEnrollmentPhysicalCustody
{
    void RetainEnrollmentPhysicalOwner(IAsyncDisposable actualPhysicalOwner);

    /// <summary>
    /// Capture the exact current producer's rejection guard for known failed
    /// physical retirement. This does not join its encompassing loan or supply
    /// confirmation, authority or a caller-selected success flag.
    /// </summary>
    Action CaptureEnrollmentPhysicalRetirementGuard();
}
