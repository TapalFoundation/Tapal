using Innvt.Framework.Core.Layout;
using SharedAdaptiveLayoutPolicy = Innvt.Framework.Core.Layout.AdaptiveLayoutPolicy;

namespace Tapal.Application;

/// <summary>Preserves the existing application layout contract through the shared classifier.</summary>
public static class AdaptiveLayoutPolicy
{
    private static readonly AdaptiveLayoutBreakpoints LegacyBreakpoints = new(
        multiColumnContentMinimumWidth: 600,
        expandedContentMinimumWidth: 1_024);

    public static AdaptiveLayoutClass Resolve(AdaptiveLayoutContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!double.IsFinite(context.AvailableWidth) || context.AvailableWidth < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(context), "Available width must be finite and non-negative.");
        }

        return SharedAdaptiveLayoutPolicy.GetContentLayout(context.AvailableWidth, LegacyBreakpoints) switch
        {
            ContentLayout.Compact => AdaptiveLayoutClass.Compact,
            ContentLayout.Medium => AdaptiveLayoutClass.Medium,
            ContentLayout.Expanded => AdaptiveLayoutClass.Expanded,
            _ => throw new InvalidOperationException("The shared classifier returned an unsupported content layout.")
        };
    }
}
