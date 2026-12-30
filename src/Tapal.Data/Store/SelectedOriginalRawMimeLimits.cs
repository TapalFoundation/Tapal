namespace Tapal.Data.Store;

/// <summary>Separate recovery ceiling; does not widen the 64 MiB display/export route.</summary>
public static class SelectedOriginalRawMimeLimits
{
    public const int MaximumArtifactBytes = 256 * 1024 * 1024;
}
