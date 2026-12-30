// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using CommunityToolkit.Mvvm.Input;
using Tapal.Ai;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly ITapalGatewayClient? assistantGatewayClient;
    private readonly object assistantGatewayGate = new();
    private CancellationTokenSource? assistantGatewayCts;
    private Task? activeAssistantGatewayTask;
    private bool assistantGatewayClosing;

    private TapalGatewayStatus assistantGatewayStatus = TapalGatewayStatus.Disabled;
    private string assistantGatewayStatusLabel = "Off";
    private string assistantGatewayStatusDetail =
        "No private server gateway endpoint is configured. Mail and local Assistant workflows run independently.";
    private string assistantGatewayLastSuggestion = string.Empty;
    private bool isAssistantGatewayBusy;
    private bool allowPrivateServerGateway;

    public bool AllowPrivateServerGateway
    {
        get => allowPrivateServerGateway;
        set
        {
            if (allowPrivateServerGateway == value) return;
            allowPrivateServerGateway = value;
            OnPropertyChanged(nameof(AllowPrivateServerGateway));
            if (!value)
            {
                ApplyAssistantGatewayState(
                    TapalGatewayStatus.Disabled,
                    "Off",
                    "Private server gateway opt-in is off. Normal mail continues without server gateway assistance.",
                    suggestion: null);
            }
        }
    }

    public TapalGatewayStatus AssistantGatewayStatus
    {
        get => assistantGatewayStatus;
        private set
        {
            if (assistantGatewayStatus == value) return;
            assistantGatewayStatus = value;
            OnPropertyChanged(nameof(AssistantGatewayStatus));
        }
    }

    public string AssistantGatewayStatusLabel
    {
        get => assistantGatewayStatusLabel;
        private set
        {
            if (string.Equals(assistantGatewayStatusLabel, value, StringComparison.Ordinal)) return;
            assistantGatewayStatusLabel = value;
            OnPropertyChanged(nameof(AssistantGatewayStatusLabel));
        }
    }

    public string AssistantGatewayStatusDetail
    {
        get => assistantGatewayStatusDetail;
        private set
        {
            if (string.Equals(assistantGatewayStatusDetail, value, StringComparison.Ordinal)) return;
            assistantGatewayStatusDetail = value;
            OnPropertyChanged(nameof(AssistantGatewayStatusDetail));
        }
    }

    public string AssistantGatewayLastSuggestion
    {
        get => assistantGatewayLastSuggestion;
        private set
        {
            if (string.Equals(assistantGatewayLastSuggestion, value, StringComparison.Ordinal)) return;
            assistantGatewayLastSuggestion = value;
            OnPropertyChanged(nameof(AssistantGatewayLastSuggestion));
            OnPropertyChanged(nameof(HasAssistantGatewaySuggestion));
        }
    }

    public bool HasAssistantGatewaySuggestion => !string.IsNullOrEmpty(assistantGatewayLastSuggestion);

    public bool IsAssistantGatewayBusy
    {
        get => isAssistantGatewayBusy;
        private set
        {
            if (isAssistantGatewayBusy == value) return;
            isAssistantGatewayBusy = value;
            OnPropertyChanged(nameof(IsAssistantGatewayBusy));
        }
    }

    public bool IsAssistantGatewayConfigured => assistantGatewayClient is { IsConfigured: true };

    [RelayCommand]
    private Task RefreshAssistantGatewayStatusAsync()
    {
        if (!TryAdmitAssistantGatewayPolicy(out var denialLabel, out var denialDetail))
        {
            ApplyAssistantGatewayState(TapalGatewayStatus.Disabled, denialLabel, denialDetail, suggestion: null);
            return Task.CompletedTask;
        }

        return RunAssistantGatewayOperationAsync(async token =>
        {
            var probe = await assistantGatewayClient!.ProbeReadinessAsync(token);
            var label = MapGatewayStatusLabel(probe.Status);
            ApplyAssistantGatewayState(probe.Status, label, probe.Detail, suggestion: null);
            if (!disposed)
                AddAudit("AI", "Private gateway readiness checked", label);
        });
    }

    [RelayCommand]
    private Task TransformWithAssistantGatewayAsync()
    {
        if (!TryAdmitAssistantGatewayPolicy(out var denialLabel, out var denialDetail))
        {
            ApplyAssistantGatewayState(TapalGatewayStatus.Disabled, denialLabel, denialDetail, suggestion: string.Empty);
            return Task.CompletedTask;
        }

        var (sourceKind, inputText) = ResolveAssistantGatewayInput();
        if (sourceKind is null || string.IsNullOrWhiteSpace(inputText))
        {
            ApplyAssistantGatewayState(
                TapalGatewayStatus.Error,
                "No text selected",
                "Open a draft or select a message before requesting a gateway proofread suggestion.",
                suggestion: null);
            return Task.CompletedTask;
        }

        return RunAssistantGatewayOperationAsync(async token =>
        {
            var safety = await TapalSystem1SafetyGuard.Instance.EvaluateAsync(
                new Innvt.Framework.AI.Abstractions.AiSafetyCheckRequest(
                    inputText,
                    Innvt.Framework.AI.Abstractions.AiSafetyDirection.OutboundCloudPayload,
                    Innvt.Framework.AI.Abstractions.AiBackendKind.CloudProvider,
                    AllowRedaction: true),
                token);
            if (safety.Action is Innvt.Framework.AI.Abstractions.AiSafetyAction.Block
                or Innvt.Framework.AI.Abstractions.AiSafetyAction.RouteLocalOnly)
            {
                ApplyAssistantGatewayState(
                    TapalGatewayStatus.Error,
                    "Safety blocked",
                    safety.Reason ?? "Private gateway egress blocked by System-1 safety guard.",
                    suggestion: string.Empty);
                return;
            }

            var governedText = safety.Action == Innvt.Framework.AI.Abstractions.AiSafetyAction.RedactAndAllow &&
                               safety.RedactedContent is { } redacted
                ? redacted
                : inputText;

            var result = await assistantGatewayClient!.TransformTextAsync(
                new TapalGatewayTransformRequest(
                    Operation: "proofread",
                    SourceKind: sourceKind,
                    Text: governedText),
                token);

            var label = result.Status == TapalGatewayStatus.RateLimited && result.RetryAfter is { } retryAfter
                ? $"Rate limited ({Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))}s)"
                : MapGatewayStatusLabel(result.Status);

            ApplyAssistantGatewayState(
                result.Status,
                label,
                result.Detail,
                result.Succeeded ? result.SuggestedText : string.Empty);

            if (!disposed)
                AddAudit("AI", "Private gateway proofread suggestion", label);
        });
    }

    private bool TryAdmitAssistantGatewayPolicy(out string label, out string detail)
    {
        if (disposed || Volatile.Read(ref startupShutdownRequested) || assistantGatewayClosing)
        {
            label = "Off";
            detail = "Tapal is closing; private server gateway requests are halted.";
            return false;
        }

        if (!IsAiEnabled)
        {
            label = "Off";
            detail = "Assistant suggestions are off. Normal mail continues without server gateway assistance.";
            return false;
        }

        if (!AllowPrivateServerGateway)
        {
            label = "Off";
            detail = "Private server gateway opt-in is off. Normal mail continues without server gateway assistance.";
            return false;
        }

        if (assistantGatewayClient is null || !assistantGatewayClient.IsConfigured)
        {
            label = "Not configured";
            detail = "No private server gateway endpoint is configured. Mail and local Assistant workflows run independently.";
            return false;
        }

        label = string.Empty;
        detail = string.Empty;
        return true;
    }

    private (string? SourceKind, string? Text) ResolveAssistantGatewayInput()
    {
        if (!string.IsNullOrWhiteSpace(Composer.Body))
            return ("draftSelection", Composer.Body);

        if (SelectedMessage is { } msg)
        {
            var text = !string.IsNullOrWhiteSpace(msg.Summary.BodyPreview)
                ? msg.Summary.BodyPreview
                : msg.Summary.Subject;
            if (!string.IsNullOrWhiteSpace(text))
                return ("messageSelection", text);
        }

        return (null, null);
    }

    private async Task RunAssistantGatewayOperationAsync(Func<CancellationToken, Task> operation)
    {
        CancellationTokenSource cts;
        Task? priorTask;
        CancellationTokenSource? priorCts;
        var startedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (assistantGatewayGate)
        {
            if (assistantGatewayClosing || disposed || Volatile.Read(ref startupShutdownRequested))
                return;

            priorCts = assistantGatewayCts;
            priorTask = activeAssistantGatewayTask;
            cts = new CancellationTokenSource();
            assistantGatewayCts = cts;
        }

        if (priorCts is not null)
        {
            try { await priorCts.CancelAsync().ConfigureAwait(false); } catch { }
            priorCts.Dispose();
        }
        if (priorTask is not null)
        {
            try { await priorTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }

        Task runTask;
        lock (assistantGatewayGate)
        {
            if (assistantGatewayClosing || disposed || Volatile.Read(ref startupShutdownRequested) ||
                !ReferenceEquals(assistantGatewayCts, cts))
            {
                cts.Dispose();
                return;
            }

            runTask = ExecuteAsync();
            activeAssistantGatewayTask = runTask;
        }

        startedTcs.TrySetResult(true);
        IsAssistantGatewayBusy = true;
        try
        {
            await runTask;
        }
        finally
        {
            IsAssistantGatewayBusy = false;
        }

        async Task ExecuteAsync()
        {
            await startedTcs.Task;
            try
            {
                await operation(cts.Token);
            }
            catch (OperationCanceledException)
            {
                ApplyAssistantGatewayState(
                    TapalGatewayStatus.Cancelled,
                    "Cancelled",
                    "Private gateway request was cancelled.",
                    suggestion: null);
            }
            finally
            {
                lock (assistantGatewayGate)
                {
                    if (ReferenceEquals(assistantGatewayCts, cts))
                    {
                        assistantGatewayCts = null;
                        activeAssistantGatewayTask = null;
                    }
                }
                cts.Dispose();
            }
        }
    }

    private async Task CloseAssistantGatewayOwnershipAsync()
    {
        CancellationTokenSource? cts;
        Task? pending;
        lock (assistantGatewayGate)
        {
            assistantGatewayClosing = true;
            cts = assistantGatewayCts;
            pending = activeAssistantGatewayTask;
        }

        if (cts is not null)
        {
            try { await cts.CancelAsync().ConfigureAwait(false); } catch { }
        }

        if (pending is not null)
        {
            try { await pending.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    private void ApplyAssistantGatewayState(
        TapalGatewayStatus status,
        string label,
        string detail,
        string? suggestion)
    {
        AssistantGatewayStatus = status;
        AssistantGatewayStatusLabel = label;
        AssistantGatewayStatusDetail = detail;
        if (suggestion is not null)
            AssistantGatewayLastSuggestion = suggestion;
    }

    private static string MapGatewayStatusLabel(TapalGatewayStatus status) => status switch
    {
        TapalGatewayStatus.Disabled => "Off",
        TapalGatewayStatus.Ready => "Ready",
        TapalGatewayStatus.Offline => "Offline",
        TapalGatewayStatus.Unavailable => "Unavailable",
        TapalGatewayStatus.Unauthorized => "Unauthorized",
        TapalGatewayStatus.RateLimited => "Rate limited",
        TapalGatewayStatus.Cancelled => "Cancelled",
        _ => "Error"
    };
}
