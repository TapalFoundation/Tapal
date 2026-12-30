namespace Tapal.Platform;

/// <summary>
/// Exact native host identity behind a routing wrapper. This is lifetime data,
/// not creator, credential, SQL or Rules authority. The wrapper and startup
/// session share one retained physical release; native hosts still address the
/// original instance they created.
/// </summary>
public interface IPlatformPhysicalOwnership
{
    IPlatformServices PhysicalPlatformOwner { get; }
}
