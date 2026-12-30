// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalAutoAdvancePreferenceService? autoAdvancePreferenceService;
    private AutoAdvancePreference autoAdvancePreference = TapalAutoAdvancePreferenceService.CreateDefaults();

    internal TapalAutoAdvancePreferenceService AutoAdvanceService =>
        autoAdvancePreferenceService ??= new TapalAutoAdvancePreferenceService();

    public AutoAdvancePreference AutoAdvancePreference
    {
        get => autoAdvancePreference;
        private set
        {
            if (Equals(autoAdvancePreference, value))
            {
                return;
            }

            autoAdvancePreference = value;
            OnPropertyChanged(nameof(AutoAdvancePreference));
            OnPropertyChanged(nameof(AutoAdvanceStatusSummary));
        }
    }

    public string AutoAdvanceStatusSummary =>
        $"Post-action navigation: {FormatAutoAdvanceBehavior(autoAdvancePreference.DefaultBehavior)} (stored locally on this device).";

    [RelayCommand]
    private void ChooseAutoAdvanceStayOnList() => UpdateAutoAdvancePreference(AutoAdvanceBehavior.StayOnList);

    [RelayCommand]
    private void ChooseAutoAdvanceNextNewer() => UpdateAutoAdvancePreference(AutoAdvanceBehavior.NextNewer);

    [RelayCommand]
    private void ChooseAutoAdvanceNextOlder() => UpdateAutoAdvancePreference(AutoAdvanceBehavior.NextOlder);

    [RelayCommand]
    private void ResetAutoAdvanceChoice() => ResetAutoAdvancePreference();

    public void UpdateAutoAdvancePreference(AutoAdvanceBehavior defaultBehavior, IReadOnlyDictionary<string, AutoAdvanceBehavior>? accountOverrides = null)
    {
        AutoAdvancePreference = new AutoAdvancePreference(
            TapalAutoAdvancePreferenceService.CurrentSchemaVersion,
            Enum.IsDefined(defaultBehavior) ? defaultBehavior : AutoAdvanceBehavior.StayOnList,
            accountOverrides is null
                ? new Dictionary<string, AutoAdvanceBehavior>(StringComparer.Ordinal)
                : new Dictionary<string, AutoAdvanceBehavior>(accountOverrides, StringComparer.Ordinal));
    }

    public void ResetAutoAdvancePreference() =>
        AutoAdvancePreference = TapalAutoAdvancePreferenceService.CreateDefaults();

    public AutoAdvanceDecision TryEvaluatePostActionAutoAdvance(AutoAdvanceEvaluationContext context) =>
        AutoAdvanceService.EvaluatePostActionAdvance(AutoAdvancePreference, context);

    private static string FormatAutoAdvanceBehavior(AutoAdvanceBehavior behavior) => behavior switch
    {
        AutoAdvanceBehavior.StayOnList => "Stay on list",
        AutoAdvanceBehavior.NextNewer => "Advance to next newer message",
        AutoAdvanceBehavior.NextOlder => "Advance to next older message",
        _ => "Stay on list"
    };
}
