namespace Tapal.App.ViewModels;

public sealed record OnboardingSetupGuideStepViewModel(
    string Number,
    string Label,
    string State,
    string Detail,
    bool IsCurrent,
    bool IsReady)
{
    public string AccessibilityLabel => $"{Number} {Label}: {State}. {Detail}";
}
