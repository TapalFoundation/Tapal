using Tapal.Mime;

namespace Tapal.App.ViewModels;

public sealed record MboxImportPolicyChoice(MboxImportPolicy Policy, string Label, string Help);

public sealed partial class MainWindowViewModel
{
    private MboxImportPolicy? selectedMboxImportPolicy;
    // Original valid equal/refused assignments retain their no-store behavior.
    // Every genuinely changed accepted policy revokes an older action before
    // its original notification callbacks, including A -> B -> A.
    private long mboxPolicyInputRevision;

    public IReadOnlyList<MboxImportPolicyChoice> MboxImportPolicyChoices { get; } =
        Array.AsReadOnly(new[]
        {
            new MboxImportPolicyChoice(MboxImportPolicy.StrictMboxRdV1, "Strict mboxrd",
                "Uses strict mboxrd framing and removes one quoting level. Unsupported framing holds the remaining source for review."),
            new MboxImportPolicyChoice(MboxImportPolicy.StrictMboxOV1, "Strict mboxo",
                "Uses strict mboxo framing. Literal and escaped >From lines cannot always be distinguished; this interpretation retains an ambiguity warning. Unsupported framing holds the remaining source for review."),
            new MboxImportPolicyChoice(MboxImportPolicy.ThunderbirdConservativeV1, "Thunderbird conservative",
                "Uses the conservative Thunderbird interpretation. This choice does not prove the source's historical format. Ambiguous boundaries hold the remaining source for review.")
        });

    public bool CanChangeMboxImportPolicy => !IsMailImportRunning && !IsMailImportRollbackRunning;

    public MboxImportPolicy? SelectedMboxImportPolicy
    {
        get => selectedMboxImportPolicy;
        set
        {
            if (value is not null && !MboxImportPolicyChoices.Any(choice => choice.Policy == value))
                throw new ArgumentOutOfRangeException(nameof(value));
            if (!CanChangeMboxImportPolicy)
            {
                NotifyMboxImportPolicySelectionChanged();
                return;
            }
            if (selectedMboxImportPolicy == value) return;
            mboxPolicyInputRevision = checked(mboxPolicyInputRevision + 1);
            selectedMboxImportPolicy = value;
            NotifyMboxImportPolicySelectionChanged();
        }
    }

    public MboxImportPolicyChoice? SelectedMboxImportPolicyChoice
    {
        get => MboxImportPolicyChoices.FirstOrDefault(choice => choice.Policy == selectedMboxImportPolicy);
        set => SelectedMboxImportPolicy = value?.Policy;
    }

    public string MboxImportPolicySummary => SelectedMboxImportPolicyChoice?.Help ??
        "Choose the interpretation used by this direct MBOX import. Tapal will not guess a format; uncertain framing holds the remaining source for review.";

    private void NotifyMboxImportPolicySelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedMboxImportPolicy));
        OnPropertyChanged(nameof(SelectedMboxImportPolicyChoice));
        OnPropertyChanged(nameof(MboxImportPolicySummary));
    }

    private void NotifyMboxImportPolicyAvailabilityChanged() =>
        OnPropertyChanged(nameof(CanChangeMboxImportPolicy));

    private bool TryRunMboxPolicyNativeAction(string actionId, NativeOnboardingReviewInput? scoped = null)
    {
        MboxImportPolicy? policy = actionId.ToLowerInvariant() switch
        {
            "settings-diagnostics-import-mbox-rd" => MboxImportPolicy.StrictMboxRdV1,
            "settings-diagnostics-import-mbox-o" => MboxImportPolicy.StrictMboxOV1,
            "settings-diagnostics-import-mbox-thunderbird" => MboxImportPolicy.ThunderbirdConservativeV1,
            _ => null
        };
        if (policy is null) return false;
        if (!CanChangeMboxImportPolicy)
        {
            ReportMboxPolicyBusy();
            return true;
        }
        var capturedPolicy = policy.Value;
        var label = $"Import MBOX using {MboxImportPolicyChoices.First(choice => choice.Policy == capturedPolicy).Label}";
        async Task OriginalBody()
        {
            if (scoped is not null && !IsCurrentNativeOnboardingReviewInput(scoped)) return;
            // Native actions can wait behind other diagnostics work. Selection
            // changes only when this action actually starts, while still idle.
            if (!CanChangeMboxImportPolicy)
            {
                ReportMboxPolicyBusy();
                return;
            }
            var expectedPolicyInput = selectedMboxImportPolicy == capturedPolicy
                ? mboxPolicyInputRevision : checked(mboxPolicyInputRevision + 1);
            SelectedMboxImportPolicy = capturedPolicy;
            // This exact setter has real notifications. Check original visit,
            // source and every other input again; permit only its own policy.
            if (scoped is not null && (!IsCurrentNativeOnboardingReviewInputExceptPolicy(scoped) ||
                selectedMboxImportPolicy != capturedPolicy || mboxPolicyInputRevision != expectedPolicyInput)) return;
            await ImportMboxMessagesAsync();
        }
        if (scoped is null) QueueNativeDiagnosticsAction(OriginalBody, label);
        else QueueOnboardingLocalReviewNativeAction(scoped, _ => OriginalBody(), label);
        return true;
    }

    private void ReportMboxPolicyBusy()
    {
        MailImportStatus = "Wait for the current local import or rollback to finish before starting an MBOX import with another interpretation.";
        StatusText = "Local import work is already running";
    }
}
