using Tapal.Application;

namespace Tapal.UnitTests;

public sealed class AdaptiveLayoutPolicyTests
{
    [Theory]
    [InlineData(0, AdaptiveLayoutClass.Compact)]
    [InlineData(320, AdaptiveLayoutClass.Compact)]
    [InlineData(599.99, AdaptiveLayoutClass.Compact)]
    [InlineData(600, AdaptiveLayoutClass.Medium)]
    [InlineData(800, AdaptiveLayoutClass.Medium)]
    [InlineData(1023.99, AdaptiveLayoutClass.Medium)]
    [InlineData(1024, AdaptiveLayoutClass.Expanded)]
    [InlineData(1920, AdaptiveLayoutClass.Expanded)]
    public void Resolve_classifies_legacy_breakpoints_consistently(double availableWidth, AdaptiveLayoutClass expected)
    {
        var context = new AdaptiveLayoutContext(
            AvailableWidth: availableWidth,
            AvailableHeight: 900,
            PrimaryInput: PrimaryInputKind.Pointer,
            IsPortrait: false,
            UsesSafeAreas: false,
            TextScale: 1.0,
            ReducedMotion: false);

        Assert.Equal(expected, AdaptiveLayoutPolicy.Resolve(context));
    }

    [Fact]
    public void Resolve_rejects_null_context_and_non_finite_or_negative_widths()
    {
        Assert.Throws<ArgumentNullException>(() => AdaptiveLayoutPolicy.Resolve(null!));

        foreach (var badWidth in new[] { -0.01, -600, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            var context = new AdaptiveLayoutContext(
                AvailableWidth: badWidth,
                AvailableHeight: 800,
                PrimaryInput: PrimaryInputKind.Touch,
                IsPortrait: true,
                UsesSafeAreas: true,
                TextScale: 1.25,
                ReducedMotion: true);

            Assert.Throws<ArgumentOutOfRangeException>(() => AdaptiveLayoutPolicy.Resolve(context));
        }
    }

    [Fact]
    public void Context_preserves_input_surface_and_accessibility_flags()
    {
        var context = new AdaptiveLayoutContext(
            AvailableWidth: 600,
            AvailableHeight: 1024,
            PrimaryInput: PrimaryInputKind.Keyboard,
            IsPortrait: true,
            UsesSafeAreas: true,
            TextScale: 1.5,
            ReducedMotion: true);

        Assert.Equal(PrimaryInputKind.Keyboard, context.PrimaryInput);
        Assert.True(context.IsPortrait);
        Assert.True(context.UsesSafeAreas);
        Assert.Equal(1.5, context.TextScale);
        Assert.True(context.ReducedMotion);
        Assert.Equal(AdaptiveLayoutClass.Medium, AdaptiveLayoutPolicy.Resolve(context));
    }
}
