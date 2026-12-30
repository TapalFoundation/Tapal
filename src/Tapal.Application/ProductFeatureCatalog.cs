namespace Tapal.Application;

public enum TapalProductFeature
{
    Accounts,
    Mail,
    Search,
    Cleaning,
    Contacts,
    Calendar,
    Automation,
    Notifications,
    Settings
}

public static class ProductFeatureCatalog
{
    public static IReadOnlyList<TapalProductFeature> SharedFeatures { get; } =
        Enum.GetValues<TapalProductFeature>();
}
