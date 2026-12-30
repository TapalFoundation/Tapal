namespace Tapal.App.ViewModels;

public sealed record ProviderSetupChoiceViewModel(
    string ProviderId,
    string Title,
    string Detail,
    string Badge,
    bool IsManualSetup = false)
{
    public string AccessibilityLabel => $"{Title}: {Detail}";
}
