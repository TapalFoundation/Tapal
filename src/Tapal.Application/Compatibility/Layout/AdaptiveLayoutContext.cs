namespace Tapal.Application;

public sealed record AdaptiveLayoutContext(
    double AvailableWidth,
    double AvailableHeight,
    PrimaryInputKind PrimaryInput,
    bool IsPortrait,
    bool UsesSafeAreas,
    double TextScale,
    bool ReducedMotion);
