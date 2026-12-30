namespace Tapal.Core.Domain;

/// <summary>Result of a local-only favorite change against one observed contact identity.</summary>
public enum ContactFavoriteUpdateDisposition
{
    Applied,
    Stale,
    Held
}
