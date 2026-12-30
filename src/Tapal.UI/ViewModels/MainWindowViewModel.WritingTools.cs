// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.AI.Abstractions;
using Tapal.Ai;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly ITapalCommunicationsAiService? communicationsAiService;
    private readonly object writingToolsGate = new();
    private CancellationTokenSource? writingToolsCts;
    private Task? activeWritingToolsTask;
    private bool writingToolsClosing;

    private string writingToolsOperation = "proofread";
    private string writingToolsTargetLanguage = "es";
    private string writingToolsTone = "professional";
    private string writingToolsLength = "concise";
    private string writingToolsLanguageTrack = "auto";
    private bool writingToolsUsePrivateGateway;
    private string writingToolsOriginalText = string.Empty;
    private string writingToolsProposedText = string.Empty;
    private string writingToolsSourceKind = string.Empty;
    private string writingToolsSourceScope = "No draft or selected message captured yet.";
    private string writingToolsDisclosureSummary =
        "Writing tools stay opt-in and local-first. AI never sends, deletes, or alters recipients or attachments automatically.";
    private string writingToolsStatus =
        "Choose Proofread, Translate, Rewrite Tone, or Rewrite Length to review a suggested edit.";
    private bool isWritingToolsBusy;
    private bool isWritingToolsPreviewOpen;
    private string? writingToolsCapturedRecoveryId;
    private long writingToolsCapturedEpoch;
    private long writingToolsOperationRevision;

    public IReadOnlyList<string> WritingToolsOperations { get; } =
        ["proofread", "translate", "rewrite-tone", "rewrite-length"];

    public IReadOnlyList<string> WritingToolsToneOptions { get; } =
        ["professional", "friendly", "concise", "formal"];

    public IReadOnlyList<string> WritingToolsLengthOptions { get; } =
        ["concise", "shorter", "longer", "preserve"];

    public IReadOnlyList<string> WritingToolsLanguageTrackOptions { get; } =
        ["auto", "global", "indic"];

    public string WritingToolsOperation
    {
        get => writingToolsOperation;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value)
                ? "proofread"
                : value.Trim().ToLowerInvariant();
            if (string.Equals(writingToolsOperation, normalized, StringComparison.Ordinal)) return;
            writingToolsOperation = normalized;
            OnPropertyChanged(nameof(WritingToolsOperation));
            OnPropertyChanged(nameof(IsWritingToolsTranslateSelected));
            OnPropertyChanged(nameof(IsWritingToolsToneSelected));
            OnPropertyChanged(nameof(IsWritingToolsLengthSelected));
        }
    }

    public bool IsWritingToolsTranslateSelected =>
        string.Equals(WritingToolsOperation, "translate", StringComparison.Ordinal);

    public bool IsWritingToolsToneSelected =>
        string.Equals(WritingToolsOperation, "rewrite-tone", StringComparison.Ordinal);

    public bool IsWritingToolsLengthSelected =>
        string.Equals(WritingToolsOperation, "rewrite-length", StringComparison.Ordinal);

    public string WritingToolsTargetLanguage
    {
        get => writingToolsTargetLanguage;
        set
        {
            var normalized = value?.Trim() ?? string.Empty;
            if (string.Equals(writingToolsTargetLanguage, normalized, StringComparison.Ordinal)) return;
            writingToolsTargetLanguage = normalized;
            OnPropertyChanged(nameof(WritingToolsTargetLanguage));
        }
    }

    public string WritingToolsTone
    {
        get => writingToolsTone;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "professional" : value.Trim();
            if (string.Equals(writingToolsTone, normalized, StringComparison.Ordinal)) return;
            writingToolsTone = normalized;
            OnPropertyChanged(nameof(WritingToolsTone));
        }
    }

    public string WritingToolsLength
    {
        get => writingToolsLength;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "concise" : value.Trim();
            if (string.Equals(writingToolsLength, normalized, StringComparison.Ordinal)) return;
            writingToolsLength = normalized;
            OnPropertyChanged(nameof(WritingToolsLength));
        }
    }

    public string WritingToolsLanguageTrack
    {
        get => writingToolsLanguageTrack;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value)
                ? "auto"
                : value.Trim().ToLowerInvariant() switch
                {
                    "global" => "global",
                    "indic" => "indic",
                    _ => "auto"
                };
            if (string.Equals(writingToolsLanguageTrack, normalized, StringComparison.Ordinal)) return;
            writingToolsLanguageTrack = normalized;
            OnPropertyChanged(nameof(WritingToolsLanguageTrack));
        }
    }

    public bool WritingToolsUsePrivateGateway
    {
        get => writingToolsUsePrivateGateway;
        set
        {
            if (writingToolsUsePrivateGateway == value) return;
            writingToolsUsePrivateGateway = value;
            OnPropertyChanged(nameof(WritingToolsUsePrivateGateway));
            WritingToolsDisclosureSummary = BuildWritingToolsRouteDisclosure(
                usePrivateGateway: value,
                usedRedactedInput: false,
                backendLabel: value ? "Private Tapal Gateway (opt-in)" : "Local Ava Core (on-device)");
        }
    }

    public string WritingToolsOriginalText
    {
        get => writingToolsOriginalText;
        private set
        {
            if (string.Equals(writingToolsOriginalText, value, StringComparison.Ordinal)) return;
            writingToolsOriginalText = value;
            OnPropertyChanged(nameof(WritingToolsOriginalText));
        }
    }

    public string WritingToolsProposedText
    {
        get => writingToolsProposedText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(writingToolsProposedText, next, StringComparison.Ordinal)) return;
            writingToolsProposedText = next;
            OnPropertyChanged(nameof(WritingToolsProposedText));
            OnPropertyChanged(nameof(CanApplyWritingToolsPreview));
            ApplyWritingToolsPreviewToDraftCommand.NotifyCanExecuteChanged();
        }
    }

    public string WritingToolsSourceKind
    {
        get => writingToolsSourceKind;
        private set
        {
            if (string.Equals(writingToolsSourceKind, value, StringComparison.Ordinal)) return;
            writingToolsSourceKind = value;
            OnPropertyChanged(nameof(WritingToolsSourceKind));
            OnPropertyChanged(nameof(CanApplyWritingToolsPreview));
            ApplyWritingToolsPreviewToDraftCommand.NotifyCanExecuteChanged();
        }
    }

    public string WritingToolsSourceScope
    {
        get => writingToolsSourceScope;
        private set
        {
            if (string.Equals(writingToolsSourceScope, value, StringComparison.Ordinal)) return;
            writingToolsSourceScope = value;
            OnPropertyChanged(nameof(WritingToolsSourceScope));
        }
    }

    public string WritingToolsDisclosureSummary
    {
        get => writingToolsDisclosureSummary;
        private set
        {
            if (string.Equals(writingToolsDisclosureSummary, value, StringComparison.Ordinal)) return;
            writingToolsDisclosureSummary = value;
            OnPropertyChanged(nameof(WritingToolsDisclosureSummary));
        }
    }

    public string WritingToolsStatus
    {
        get => writingToolsStatus;
        private set
        {
            if (string.Equals(writingToolsStatus, value, StringComparison.Ordinal)) return;
            writingToolsStatus = value;
            OnPropertyChanged(nameof(WritingToolsStatus));
        }
    }

    public bool IsWritingToolsBusy
    {
        get => isWritingToolsBusy;
        private set
        {
            if (isWritingToolsBusy == value) return;
            isWritingToolsBusy = value;
            OnPropertyChanged(nameof(IsWritingToolsBusy));
        }
    }

    public bool IsWritingToolsPreviewOpen
    {
        get => isWritingToolsPreviewOpen;
        private set
        {
            if (isWritingToolsPreviewOpen == value) return;
            isWritingToolsPreviewOpen = value;
            OnPropertyChanged(nameof(IsWritingToolsPreviewOpen));
            OnPropertyChanged(nameof(CanApplyWritingToolsPreview));
            ApplyWritingToolsPreviewToDraftCommand.NotifyCanExecuteChanged();
            DiscardWritingToolsPreviewCommand.NotifyCanExecuteChanged();
        }
    }

    public bool CanApplyWritingToolsPreview =>
        !disposed &&
        IsWritingToolsPreviewOpen &&
        string.Equals(WritingToolsSourceKind, "draft", StringComparison.Ordinal) &&
        IsComposerOpen &&
        IsComposerEditable &&
        !string.IsNullOrWhiteSpace(WritingToolsProposedText) &&
        writingToolsCapturedEpoch == composerRecoveryEpoch &&
        string.Equals(writingToolsCapturedRecoveryId, composerRecoveryId, StringComparison.Ordinal);

    [RelayCommand]
    private async Task RunWritingToolsTransformAsync()
    {
        if (disposed || Volatile.Read(ref startupShutdownRequested) || writingToolsClosing)
        {
            WritingToolsStatus = "Tapal is closing; writing tools halted.";
            return;
        }

        if (!IsAiEnabled)
        {
            WritingToolsStatus = "Assistant AI is off. Enable Assistant suggestions to run writing transforms; normal mail and drafting continue unaffected.";
            WritingToolsDisclosureSummary = "No text left the draft or device because AI suggestions are off.";
            return;
        }

        var (sourceKind, sourceText, sourceScope) = ResolveWritingToolsSource();
        if (sourceKind is null || string.IsNullOrWhiteSpace(sourceText))
        {
            WritingToolsStatus = "Open a draft with text or select a message before running Writing Tools.";
            return;
        }

        var operation = WritingToolsOperation;
        var targetLanguage = WritingToolsTargetLanguage;
        if (string.Equals(operation, "translate", StringComparison.Ordinal) &&
            string.IsNullOrWhiteSpace(targetLanguage))
        {
            WritingToolsStatus = "Specify a target language (for example 'es' or 'fr') before translating.";
            return;
        }

        var usePrivateGateway = WritingToolsUsePrivateGateway;
        if (usePrivateGateway && (!AllowPrivateServerGateway || assistantGatewayClient is not { IsConfigured: true }))
        {
            WritingToolsStatus = AllowPrivateServerGateway
                ? "Private server gateway endpoint is not configured. Switch to local mode to keep processing on this device."
                : "Allow configured private server gateway before requesting a remote writing transform.";
            WritingToolsDisclosureSummary = "Blocked before egress. Local requests never fall back automatically to cloud.";
            return;
        }

        if (!usePrivateGateway && communicationsAiService is null)
        {
            WritingToolsStatus = "On-device writing transform runtime is unavailable on this host. Local-only requests do not auto-switch to cloud.";
            WritingToolsDisclosureSummary = "Processor: Local Ava Core unavailable. No network request occurred.";
            return;
        }

        var capturedEpoch = composerRecoveryEpoch;
        var capturedRecoveryId = composerRecoveryId;
        var runRevision = Interlocked.Increment(ref writingToolsOperationRevision);

        await RunWritingToolsOperationAsync(async token =>
        {
            if (usePrivateGateway)
            {
                await ExecuteGatewayWritingTransformAsync(
                    operation,
                    sourceKind,
                    sourceText,
                    sourceScope,
                    targetLanguage,
                    capturedEpoch,
                    capturedRecoveryId,
                    runRevision,
                    token);
            }
            else
            {
                await ExecuteLocalWritingTransformAsync(
                    operation,
                    sourceKind,
                    sourceText,
                    sourceScope,
                    targetLanguage,
                    capturedEpoch,
                    capturedRecoveryId,
                    runRevision,
                    token);
            }
        });
    }

    [RelayCommand]
    private async Task CancelWritingToolsTransformAsync()
    {
        CancellationTokenSource? cts;
        Task? pending;
        lock (writingToolsGate)
        {
            cts = writingToolsCts;
            pending = activeWritingToolsTask;
        }

        if (cts is null)
        {
            WritingToolsStatus = "No writing tool request is running.";
            return;
        }

        Interlocked.Increment(ref writingToolsOperationRevision);
        try { await cts.CancelAsync(); } catch { }
        if (pending is not null)
        {
            try { await pending; } catch (OperationCanceledException) { }
        }
        WritingToolsStatus = "Writing tool request cancelled. Your draft and selection are unchanged.";
    }

    [RelayCommand(CanExecute = nameof(CanApplyWritingToolsPreview))]
    private void ApplyWritingToolsPreviewToDraft()
    {
        var epoch = composerRecoveryEpoch;
        var recoveryId = composerRecoveryId;
        bool OwnsDraft() =>
            !disposed &&
            IsComposerOpen &&
            IsComposerEditable &&
            epoch == composerRecoveryEpoch &&
            string.Equals(recoveryId, composerRecoveryId, StringComparison.Ordinal) &&
            writingToolsCapturedEpoch == epoch &&
            string.Equals(writingToolsCapturedRecoveryId, recoveryId, StringComparison.Ordinal);

        if (!CanApplyWritingToolsPreview || !OwnsDraft())
        {
            WritingToolsStatus = "The active draft changed after generating this preview. Review or re-run Writing Tools on the current draft.";
            IsWritingToolsPreviewOpen = false;
            return;
        }

        var proposed = WritingToolsProposedText;
        if (!Composer.TrySetBodyOwned(proposed, OwnsDraft))
        {
            WritingToolsStatus = "Could not apply the suggested body because the composer changed.";
            return;
        }

        IsWritingToolsPreviewOpen = false;
        WritingToolsStatus = "Applied suggested text to draft body. Recipients, subject, attachments, and send state were not modified.";
        AddAudit("AI", "Writing tool suggestion applied", $"Applied {WritingToolsOperation} preview to draft body");
    }

    [RelayCommand(CanExecute = nameof(IsWritingToolsPreviewOpen))]
    private void DiscardWritingToolsPreview()
    {
        Interlocked.Increment(ref writingToolsOperationRevision);
        IsWritingToolsPreviewOpen = false;
        WritingToolsProposedText = string.Empty;
        WritingToolsStatus = "Discarded writing suggestion. Your draft and message remain unchanged.";
    }

    private async Task ExecuteLocalWritingTransformAsync(
        string operation,
        string sourceKind,
        string sourceText,
        string sourceScope,
        string targetLanguage,
        long capturedEpoch,
        string capturedRecoveryId,
        long runRevision,
        CancellationToken token)
    {
        var kind = operation switch
        {
            "translate" => AiTextTransformKind.Translate,
            "rewrite-tone" or "rewrite-length" => AiTextTransformKind.Rewrite,
            _ => AiTextTransformKind.Proofread
        };
        var toneOrStyle = operation switch
        {
            "rewrite-tone" => WritingToolsTone,
            "rewrite-length" => WritingToolsLength,
            _ => null
        };

        var targetLanguageForTrack = kind == AiTextTransformKind.Translate ? targetLanguage : null;
        TapalAiLanguageTrack.TryParseTrackOption(WritingToolsLanguageTrack, out var explicitLanguageTrack);
        var routing = TapalAiLanguageTrack.ApplyToRouting(
            TapalUnifiedAiClient.OfflineOnlyRoutingPolicy,
            explicitLanguageTrack,
            targetLanguageForTrack,
            sourceText);

        var request = new AiTextTransformRequest(
            Kind: kind,
            InputText: sourceText,
            Routing: routing,
            TargetLanguageTag: targetLanguageForTrack,
            ToneOrStyle: toneOrStyle);

        var result = await communicationsAiService!.TransformTextStatelessAsync(request, token);
        if (disposed || runRevision != Interlocked.Read(ref writingToolsOperationRevision)) return;

        if (result.WasCancelled || token.IsCancellationRequested)
        {
            WritingToolsStatus = "Writing tool request cancelled. Your text was not modified.";
            return;
        }

        if (!result.Succeeded)
        {
            WritingToolsStatus = string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? "On-device writing transform could not complete."
                : result.ErrorMessage;
            WritingToolsDisclosureSummary = result.Disclosure?.Summary ??
                "Local Ava Core did not produce a transform; no remote fallback ran.";
            return;
        }

        PublishWritingToolsPreview(
            operation,
            sourceKind,
            sourceText,
            result.TransformedText,
            sourceScope,
            capturedEpoch,
            capturedRecoveryId,
            BuildWritingToolsRouteDisclosure(
                usePrivateGateway: false,
                usedRedactedInput: result.Disclosure?.UsedRedactedInput ?? false,
                backendLabel: result.ModelProvenance?.ModelId ?? result.ExecutedBackend.ToString()),
            sourceKind == "draft"
                ? $"Ready to review ({operation}). Apply replaces draft body only or Discard to keep original."
                : $"Read-only suggestion ({operation}) ready for selected message.");
        AddAudit("AI", "Local writing tool preview generated", operation);
    }

    private async Task ExecuteGatewayWritingTransformAsync(
        string operation,
        string sourceKind,
        string sourceText,
        string sourceScope,
        string targetLanguage,
        long capturedEpoch,
        string capturedRecoveryId,
        long runRevision,
        CancellationToken token)
    {
        var safety = await TapalSystem1SafetyGuard.Instance.EvaluateAsync(
            new AiSafetyCheckRequest(
                sourceText,
                AiSafetyDirection.OutboundCloudPayload,
                AiBackendKind.CloudProvider,
                AllowRedaction: true),
            token);
        if (disposed || runRevision != Interlocked.Read(ref writingToolsOperationRevision)) return;

        if (safety.Action is AiSafetyAction.Block or AiSafetyAction.RouteLocalOnly)
        {
            WritingToolsStatus = safety.Reason ?? "Private gateway egress blocked by System-1 safety guard.";
            WritingToolsDisclosureSummary = "Blocked before remote transmission. Normal mail continues locally.";
            return;
        }

        var usedRedaction = safety.Action == AiSafetyAction.RedactAndAllow && safety.RedactedContent is not null;
        var governedText = usedRedaction ? safety.RedactedContent! : sourceText;
        var (gatewayOp, gatewayTone, gatewayLength) = operation switch
        {
            "translate" => ("translate", "preserve", "preserve"),
            "rewrite-tone" => ("rewrite", WritingToolsTone, "preserve"),
            "rewrite-length" => ("rewrite", "preserve", WritingToolsLength),
            _ => ("proofread", "preserve", "preserve")
        };

        var result = await assistantGatewayClient!.TransformTextAsync(
            new TapalGatewayTransformRequest(
                Operation: gatewayOp,
                SourceKind: sourceKind,
                Text: governedText,
                TargetLanguage: string.Equals(gatewayOp, "translate", StringComparison.Ordinal) ? targetLanguage : null,
                Tone: gatewayTone,
                Length: gatewayLength),
            token);
        if (disposed || runRevision != Interlocked.Read(ref writingToolsOperationRevision)) return;

        if (!result.Succeeded)
        {
            WritingToolsStatus = string.IsNullOrWhiteSpace(result.Detail)
                ? $"Private gateway request failed ({MapGatewayStatusLabel(result.Status)})."
                : result.Detail;
            WritingToolsDisclosureSummary = BuildWritingToolsRouteDisclosure(
                usePrivateGateway: true,
                usedRedactedInput: usedRedaction,
                backendLabel: $"Private Tapal Gateway ({MapGatewayStatusLabel(result.Status)})");
            return;
        }

        PublishWritingToolsPreview(
            operation,
            sourceKind,
            sourceText,
            result.SuggestedText,
            sourceScope,
            capturedEpoch,
            capturedRecoveryId,
            BuildWritingToolsRouteDisclosure(
                usePrivateGateway: true,
                usedRedactedInput: usedRedaction,
                backendLabel: "Private Tapal Gateway (server-credentialed remote processor)"),
            sourceKind == "draft"
                ? $"Private gateway preview ready ({operation}). Review and choose Apply to Draft or Discard."
                : $"Private gateway read-only suggestion ready ({operation}).");
        AddAudit("AI", "Private gateway writing tool preview generated", operation);
    }

    private void PublishWritingToolsPreview(
        string operation,
        string sourceKind,
        string originalText,
        string proposedText,
        string sourceScope,
        long capturedEpoch,
        string capturedRecoveryId,
        string disclosureSummary,
        string statusText)
    {
        WritingToolsOriginalText = originalText;
        WritingToolsProposedText = proposedText;
        WritingToolsSourceKind = sourceKind;
        WritingToolsSourceScope = sourceScope;
        writingToolsCapturedEpoch = capturedEpoch;
        writingToolsCapturedRecoveryId = capturedRecoveryId;
        WritingToolsDisclosureSummary = disclosureSummary;
        WritingToolsStatus = statusText;
        IsWritingToolsPreviewOpen = true;
    }

    private (string? SourceKind, string? Text, string Scope) ResolveWritingToolsSource()
    {
        if (IsComposerOpen && !string.IsNullOrWhiteSpace(Composer.Body))
        {
            var chars = Composer.Body.Length.ToString(CultureInfo.InvariantCulture);
            return ("draft", Composer.Body,
                $"Composer draft body only ({chars} chars; recipients, subject, and attachments excluded).");
        }

        if (HasSelectedMessage && !string.IsNullOrWhiteSpace(SelectedMessageDetail.PlainTextBody))
        {
            var chars = SelectedMessageDetail.PlainTextBody.Length.ToString(CultureInfo.InvariantCulture);
            return ("message", SelectedMessageDetail.PlainTextBody,
                $"Selected message plain-text body only ({chars} chars; attachments excluded).");
        }

        return (null, null, "No draft or selected message body is currently loaded.");
    }

    private static string BuildWritingToolsRouteDisclosure(
        bool usePrivateGateway,
        bool usedRedactedInput,
        string backendLabel) =>
        usePrivateGateway
            ? $"Processor: {backendLabel}. {(usedRedactedInput ? "System-1 redacted sensitive spans before egress. " : string.Empty)}Uses private gateway server credentials/quotas; stateless review-first suggestion; revoke anytime via Allow Private Server Gateway."
            : $"Processor: {backendLabel}. Processed strictly on device with zero cloud egress, zero model-weight download in App, and stateless single-shot execution.";

    private async Task RunWritingToolsOperationAsync(Func<CancellationToken, Task> operation)
    {
        var startedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource? priorCts;
        Task? priorTask;
        CancellationTokenSource cts;
        lock (writingToolsGate)
        {
            if (writingToolsClosing || disposed || Volatile.Read(ref startupShutdownRequested)) return;
            priorCts = writingToolsCts;
            priorTask = activeWritingToolsTask;
            cts = new CancellationTokenSource();
            writingToolsCts = cts;
        }

        if (priorCts is not null)
        {
            try { await priorCts.CancelAsync(); } catch { }
            priorCts.Dispose();
        }
        if (priorTask is not null)
        {
            try { await priorTask; } catch (OperationCanceledException) { }
        }

        Task runTask;
        lock (writingToolsGate)
        {
            if (writingToolsClosing || disposed || Volatile.Read(ref startupShutdownRequested) ||
                !ReferenceEquals(writingToolsCts, cts))
            {
                cts.Dispose();
                return;
            }
            runTask = ExecuteAsync();
            activeWritingToolsTask = runTask;
        }

        startedTcs.TrySetResult(true);
        IsWritingToolsBusy = true;
        try { await runTask; }
        finally { IsWritingToolsBusy = false; }

        async Task ExecuteAsync()
        {
            await startedTcs.Task;
            try
            {
                await operation(cts.Token);
            }
            catch (OperationCanceledException)
            {
                if (!disposed)
                    WritingToolsStatus = "Writing tool request cancelled. Your text is unchanged.";
            }
            finally
            {
                lock (writingToolsGate)
                {
                    if (ReferenceEquals(writingToolsCts, cts))
                    {
                        writingToolsCts = null;
                        activeWritingToolsTask = null;
                    }
                }
                cts.Dispose();
            }
        }
    }

    private async Task CloseWritingToolsOwnershipAsync()
    {
        CancellationTokenSource? cts;
        Task? pending;
        lock (writingToolsGate)
        {
            writingToolsClosing = true;
            cts = writingToolsCts;
            pending = activeWritingToolsTask;
        }

        if (cts is not null)
        {
            try { await cts.CancelAsync().ConfigureAwait(false); } catch { }
        }
        if (pending is not null)
        {
            try { await pending.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }
}
