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

public enum AdaptiveLayoutClass
{
    Compact,
    Medium,
    Expanded
}

public enum PrimaryInputKind
{
    Touch,
    Pointer,
    Keyboard
}

public sealed record AdaptiveLayoutContext(
    double AvailableWidth,
    double AvailableHeight,
    PrimaryInputKind PrimaryInput,
    bool IsPortrait,
    bool UsesSafeAreas,
    double TextScale,
    bool ReducedMotion);

public static class AdaptiveLayoutPolicy
{
    public static AdaptiveLayoutClass Resolve(AdaptiveLayoutContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!double.IsFinite(context.AvailableWidth) || context.AvailableWidth < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(context), "Available width must be finite and non-negative.");
        }

        if (context.AvailableWidth < 600)
        {
            return AdaptiveLayoutClass.Compact;
        }

        return context.AvailableWidth < 1_024
            ? AdaptiveLayoutClass.Medium
            : AdaptiveLayoutClass.Expanded;
    }
}
