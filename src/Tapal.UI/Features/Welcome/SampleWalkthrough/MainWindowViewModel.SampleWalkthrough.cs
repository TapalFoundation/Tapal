using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private SampleCleanupWalkthrough? sampleWalkthrough;
    private bool isSampleWalkthroughVisible;
    private string sampleWalkthroughOpenError = string.Empty;

    public string SampleWalkthroughOpenError
    {
        get => sampleWalkthroughOpenError;
        private set
        {
            if (SetProperty(ref sampleWalkthroughOpenError, value))
                OnPropertyChanged(nameof(HasSampleWalkthroughOpenError));
        }
    }

    public bool HasSampleWalkthroughOpenError =>
        !string.IsNullOrWhiteSpace(SampleWalkthroughOpenError);

    public bool IsSampleWalkthroughVisible
    {
        get => isSampleWalkthroughVisible;
        private set => SetProperty(ref isSampleWalkthroughVisible, value);
    }

    public string SampleWalkthroughStepTitle => sampleWalkthrough?.Stage switch
    {
        SampleCleanupWalkthroughStage.Grouped => "1. Group repeated senders",
        SampleCleanupWalkthroughStage.Protected => "2. Protect and skip",
        SampleCleanupWalkthroughStage.Preview => "3. Preview the exact scope",
        SampleCleanupWalkthroughStage.Applied => "4. Review the simulation receipt",
        SampleCleanupWalkthroughStage.Undone => "Simulation undone",
        _ => "See Tapal work"
    };

    public string SampleWalkthroughStepDetail => sampleWalkthrough?.Stage switch
    {
        SampleCleanupWalkthroughStage.Grouped => sampleWalkthrough?.GroupSummary ?? string.Empty,
        SampleCleanupWalkthroughStage.Protected => sampleWalkthrough?.ProtectionSummary ?? string.Empty,
        SampleCleanupWalkthroughStage.Preview => sampleWalkthrough?.PreviewSummary ?? string.Empty,
        SampleCleanupWalkthroughStage.Applied or SampleCleanupWalkthroughStage.Undone =>
            sampleWalkthrough?.ReceiptSummary ?? string.Empty,
        _ => string.Empty
    };

    public bool CanReviewSampleProtection =>
        sampleWalkthrough?.Stage == SampleCleanupWalkthroughStage.Grouped;

    public bool CanPreviewSampleCleanup =>
        sampleWalkthrough?.Stage == SampleCleanupWalkthroughStage.Protected;

    public bool CanApplySampleCleanup =>
        sampleWalkthrough?.Stage == SampleCleanupWalkthroughStage.Preview;

    public bool CanUndoSampleCleanup =>
        sampleWalkthrough?.Stage == SampleCleanupWalkthroughStage.Applied;

    public bool CanReplaySampleCleanup =>
        sampleWalkthrough?.Stage == SampleCleanupWalkthroughStage.Undone;

    private void StartSampleWalkthrough()
    {
        sampleWalkthrough = new SampleCleanupWalkthrough();
        IsSampleWalkthroughVisible = true;
        NotifySampleWalkthroughChanged();
    }

    [RelayCommand]
    private void ReviewSampleProtection()
    {
        sampleWalkthrough?.ReviewProtection();
        NotifySampleWalkthroughChanged();
    }

    [RelayCommand]
    private void PreviewSampleCleanup()
    {
        sampleWalkthrough?.Preview();
        NotifySampleWalkthroughChanged();
    }

    [RelayCommand]
    private void ApplySampleCleanup()
    {
        if (sampleWalkthrough?.Apply() == true)
            AddAudit("User", "Synthetic cleanup simulated", "Two sample messages; no mail mutation");
        NotifySampleWalkthroughChanged();
    }

    [RelayCommand]
    private void UndoSampleCleanup()
    {
        if (sampleWalkthrough?.Undo() == true)
            AddAudit("User", "Synthetic cleanup simulation undone", "No mail mutation");
        NotifySampleWalkthroughChanged();
    }

    [RelayCommand]
    private void ReplaySampleCleanup()
    {
        sampleWalkthrough?.Replay();
        NotifySampleWalkthroughChanged();
    }

    [RelayCommand]
    private void CloseSampleWalkthrough()
    {
        IsSampleWalkthroughVisible = false;
        StatusText = IsFirstRunOnboardingActive ? "Welcome ready" : "Mailbox ready";
    }

    private void NotifySampleWalkthroughChanged()
    {
        OnPropertyChanged(nameof(SampleWalkthroughStepTitle));
        OnPropertyChanged(nameof(SampleWalkthroughStepDetail));
        OnPropertyChanged(nameof(CanReviewSampleProtection));
        OnPropertyChanged(nameof(CanPreviewSampleCleanup));
        OnPropertyChanged(nameof(CanApplySampleCleanup));
        OnPropertyChanged(nameof(CanUndoSampleCleanup));
        OnPropertyChanged(nameof(CanReplaySampleCleanup));
    }
}
