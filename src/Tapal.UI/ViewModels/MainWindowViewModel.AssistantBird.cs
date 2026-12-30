// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using CommunityToolkit.Mvvm.Input;
using Tapal.App.Controls;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly object assistantBirdGate = new();
    private TapalAssistantBirdState? assistantBirdOverrideState;
    private string? assistantBirdOverrideLabel;
    private string assistantBirdAnchorLabel = "Workspace";
    private bool isAssistantBirdDocked = true;
    private bool isAssistantBirdHidden;
    private bool assistantBirdDecorativeSuspended;
    private bool assistantBirdDisposed;
    private long assistantBirdNavigationEpoch;

    public TapalAssistantBirdState AssistantBirdState
    {
        get
        {
            if (assistantBirdDisposed || isAssistantBirdHidden || assistantBirdDecorativeSuspended)
            {
                return TapalAssistantBirdState.Rest;
            }

            return assistantBirdOverrideState ??
                (HasAiApprovalItems ? TapalAssistantBirdState.NeedsDecision : TapalAssistantBirdState.Idle);
        }
    }

    public string AssistantBirdStatusLabel
    {
        get
        {
            if (assistantBirdDisposed)
            {
                return "Stopped";
            }

            if (isAssistantBirdHidden || assistantBirdDecorativeSuspended)
            {
                return "Paused";
            }

            if (!string.IsNullOrWhiteSpace(assistantBirdOverrideLabel))
            {
                return assistantBirdOverrideLabel!;
            }

            return AssistantBirdState switch
            {
                TapalAssistantBirdState.Listening => "Listening",
                TapalAssistantBirdState.Working => "Working",
                TapalAssistantBirdState.Moving => "Updating",
                TapalAssistantBirdState.NeedsDecision => "Needs decision",
                TapalAssistantBirdState.Done => "Done",
                TapalAssistantBirdState.Rest => "Resting",
                _ => "Ready"
            };
        }
    }

    public string AssistantBirdAnchorLabel
    {
        get => assistantBirdAnchorLabel;
        private set
        {
            var normalized = SanitizeBirdAnchorLabel(value);
            if (string.Equals(assistantBirdAnchorLabel, normalized, StringComparison.Ordinal))
            {
                return;
            }

            assistantBirdAnchorLabel = normalized;
            OnPropertyChanged(nameof(AssistantBirdAnchorLabel));
        }
    }

    public bool IsAssistantBirdDocked
    {
        get => isAssistantBirdDocked;
        private set
        {
            if (isAssistantBirdDocked == value)
            {
                return;
            }

            isAssistantBirdDocked = value;
            OnPropertyChanged(nameof(IsAssistantBirdDocked));
        }
    }

    public bool IsAssistantBirdHidden
    {
        get => isAssistantBirdHidden;
        private set
        {
            if (isAssistantBirdHidden == value)
            {
                return;
            }

            isAssistantBirdHidden = value;
            OnPropertyChanged(nameof(IsAssistantBirdHidden));
            RaiseAssistantBirdStateChanged();
        }
    }

    public bool IsAssistantBirdSolid => IsCanonicalSolidSurfaceRequired;

    public bool IsAssistantBirdDecorativeWorkActive =>
        !assistantBirdDisposed &&
        !assistantBirdDecorativeSuspended &&
        !isAssistantBirdHidden &&
        AssistantBirdState != TapalAssistantBirdState.Rest &&
        AssistantBirdState != TapalAssistantBirdState.Idle;

    [RelayCommand]
    private void ToggleAssistantBirdVisibility()
    {
        var hideNext = !IsAssistantBirdHidden;
        IsAssistantBirdHidden = hideNext;
        if (hideNext)
        {
            SuspendAssistantBirdDecorativeWork(isShutdown: false);
            return;
        }

        lock (assistantBirdGate)
        {
            if (assistantBirdDisposed)
            {
                return;
            }

            assistantBirdDecorativeSuspended = false;
            assistantBirdOverrideState = null;
            assistantBirdOverrideLabel = null;
            AssistantBirdAnchorLabel = "Workspace";
        }

        RaiseAssistantBirdStateChanged();
    }

    [RelayCommand]
    private void ToggleAssistantBirdDock()
    {
        if (assistantBirdDisposed)
        {
            return;
        }

        IsAssistantBirdDocked = !IsAssistantBirdDocked;
    }

    internal long AdvanceAssistantBirdNavigationEpoch()
    {
        lock (assistantBirdGate)
        {
            assistantBirdNavigationEpoch++;
            AssistantBirdAnchorLabel = "Workspace";
            if (assistantBirdOverrideState == TapalAssistantBirdState.Moving)
            {
                assistantBirdOverrideState = null;
                assistantBirdOverrideLabel = null;
            }

            RaiseAssistantBirdStateChanged();
            return assistantBirdNavigationEpoch;
        }
    }

    internal bool UpdateAssistantBirdState(
        TapalAssistantBirdState state,
        string? label = null,
        string? safeAnchorLabel = null,
        long? expectedNavigationEpoch = null)
    {
        lock (assistantBirdGate)
        {
            if (assistantBirdDisposed)
            {
                return false;
            }

            if (expectedNavigationEpoch.HasValue && expectedNavigationEpoch.Value != assistantBirdNavigationEpoch)
            {
                return false;
            }

            if (isAssistantBirdHidden || assistantBirdDecorativeSuspended)
            {
                assistantBirdOverrideState = TapalAssistantBirdState.Rest;
                assistantBirdOverrideLabel = "Paused";
                AssistantBirdAnchorLabel = "Workspace";
                RaiseAssistantBirdStateChanged();
                return false;
            }

            assistantBirdOverrideState = state;
            assistantBirdOverrideLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
            AssistantBirdAnchorLabel = safeAnchorLabel ?? "Workspace";
            RaiseAssistantBirdStateChanged();
            return true;
        }
    }

    internal void SuspendAssistantBirdDecorativeWork(bool isShutdown)
    {
        lock (assistantBirdGate)
        {
            assistantBirdDecorativeSuspended = true;
            if (isShutdown)
            {
                assistantBirdDisposed = true;
            }

            assistantBirdOverrideState = TapalAssistantBirdState.Rest;
            assistantBirdOverrideLabel = isShutdown ? "Stopped" : "Paused";
            AssistantBirdAnchorLabel = "Workspace";
        }

        RaiseAssistantBirdStateChanged();
    }

    private void RaiseAssistantBirdStateChanged()
    {
        OnPropertyChanged(nameof(AssistantBirdState));
        OnPropertyChanged(nameof(AssistantBirdStatusLabel));
        OnPropertyChanged(nameof(IsAssistantBirdDecorativeWorkActive));
    }

    private static string SanitizeBirdAnchorLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "Workspace";
        }

        var trimmed = raw.Trim();
        if (trimmed.Contains('@', StringComparison.Ordinal) ||
            trimmed.Contains('/', StringComparison.Ordinal) ||
            trimmed.Contains('\\', StringComparison.Ordinal) ||
            trimmed.Length > 48)
        {
            return "Selected item";
        }

        return trimmed;
    }
}
