using Tapal.Ai;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Ordering belongs to the original status requests; it admits no provider work.
    private long assistantStatusRequestRevision;

    private Func<bool> CaptureAssistantStatusPublication()
    {
        if (statusPresentationActor is { IsCurrentActor: false })
            throw new StatusPresentationAffinityException();
        long request;
        while (true)
        {
            var prior = Volatile.Read(ref assistantStatusRequestRevision);
            request = checked(prior + 1);
            if (Interlocked.CompareExchange(ref assistantStatusRequestRevision, request, prior) == prior) break;
        }
        var actor = statusPresentationActor;
        var privacy = Volatile.Read(ref aiPrivacyGeneration);
        var account = selectedAccount;
        var accountIntent = selectedAccountSelectionIntentRevision;
        var navigationAtStart = selectedNavigationItem;
        var companionAtStart = selectedCompanionItem;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        return () => !Volatile.Read(ref disposed) && !Volatile.Read(ref startupShutdownRequested) && initialized &&
            ReferenceEquals(actor, statusPresentationActor) && statusPresentationActor is not { IsCurrentActor: false } &&
            request == Volatile.Read(ref assistantStatusRequestRevision) && privacy == Volatile.Read(ref aiPrivacyGeneration) &&
            ReferenceEquals(account, selectedAccount) && accountIntent == selectedAccountSelectionIntentRevision &&
            ReferenceEquals(navigationAtStart, selectedNavigationItem) &&
            navigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
            ReferenceEquals(companionAtStart, selectedCompanionItem) &&
            companionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
    }

    private static bool ConfirmAssistantStatusTransition(LoadingStateTransitionReceipt receipt)
    {
        if (receipt.NotificationFailure is { } failure)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return receipt.IsConfirmed;
    }

    private bool HoldAssistantOverviewForStatusRequest(Func<bool> current)
    {
        if (!current()) return false;
        // A newer metadata request cannot certify an unfinished mailbox overview.
        return !AiLoading.IsLoading || ConfirmAssistantStatusTransition(AiLoading.TrySetErrorOwned(
            "Refresh Assistant to complete the mailbox overview.", current));
    }

    private long aiDigestTextPublicationRevision;
    public string AiDigestText
    {
        get => aiDigestText;
        set => _ = TrySetAiDigestTextOwned(value, static () => true);
    }
    private bool TrySetAiDigestTextOwned(string value, Func<bool> current) =>
        TrySetMailRefreshField(ref aiDigestText, value, nameof(AiDigestText),
            ref aiDigestTextPublicationRevision, () => Volatile.Read(ref aiDigestTextPublicationRevision),
            current, NotifyAiCompanionChanged);

    private long aiConnectorTextPublicationRevision;
    public string AiConnectorText
    {
        get => aiConnectorText;
        set => _ = TrySetAiConnectorTextOwned(value, static () => true);
    }
    private bool TrySetAiConnectorTextOwned(string value, Func<bool> current) =>
        TrySetMailRefreshField(ref aiConnectorText, value, nameof(AiConnectorText),
            ref aiConnectorTextPublicationRevision, () => Volatile.Read(ref aiConnectorTextPublicationRevision),
            current, NotifyAiCompanionChanged);

    private long aiEmbeddingStatusPublicationRevision;
    public string AiEmbeddingStatus
    {
        get => aiEmbeddingStatus;
        set => _ = TrySetAiEmbeddingStatusOwned(value, static () => true);
    }
    private bool TrySetAiEmbeddingStatusOwned(string value, Func<bool> current) =>
        TrySetMailRefreshField(ref aiEmbeddingStatus, value, nameof(AiEmbeddingStatus),
            ref aiEmbeddingStatusPublicationRevision, () => Volatile.Read(ref aiEmbeddingStatusPublicationRevision),
            current, NotifyAiCompanionChanged);

    private long aiThreadSummaryPublicationRevision;
    public string AiThreadSummary
    {
        get => aiThreadSummary;
        set => _ = TrySetAiThreadSummaryOwned(value, static () => true);
    }
    private bool TrySetAiThreadSummaryOwned(string value, Func<bool> current) =>
        TrySetMailRefreshField(ref aiThreadSummary, value, nameof(AiThreadSummary),
            ref aiThreadSummaryPublicationRevision, () => Volatile.Read(ref aiThreadSummaryPublicationRevision),
            current, NotifyAiCompanionChanged);

    private long localModelRuntimeStatusPublicationRevision;
    public string LocalModelRuntimeStatus
    {
        get => localModelRuntimeStatus;
        set => _ = TrySetLocalModelRuntimeStatusOwned(value, static () => true);
    }
    private bool TrySetLocalModelRuntimeStatusOwned(string value, Func<bool> current) =>
        TrySetMailRefreshField(ref localModelRuntimeStatus, value, nameof(LocalModelRuntimeStatus),
            ref localModelRuntimeStatusPublicationRevision, () => Volatile.Read(ref localModelRuntimeStatusPublicationRevision),
            current, NotifyAiCompanionChanged);

    private long localModelFallbackStatusPublicationRevision;
    public string LocalModelFallbackStatus
    {
        get => localModelFallbackStatus;
        set => _ = TrySetLocalModelFallbackStatusOwned(value, static () => true);
    }
    private bool TrySetLocalModelFallbackStatusOwned(string value, Func<bool> current) =>
        TrySetMailRefreshField(ref localModelFallbackStatus, value, nameof(LocalModelFallbackStatus),
            ref localModelFallbackStatusPublicationRevision, () => Volatile.Read(ref localModelFallbackStatusPublicationRevision),
            current, NotifyAiCompanionChanged);

    private long localModelDownloadGuidancePublicationRevision;
    public string LocalModelDownloadGuidance
    {
        get => localModelDownloadGuidance;
        set => _ = TrySetLocalModelDownloadGuidanceOwned(value, static () => true);
    }
    private bool TrySetLocalModelDownloadGuidanceOwned(string value, Func<bool> current) =>
        TrySetMailRefreshField(ref localModelDownloadGuidance, value, nameof(LocalModelDownloadGuidance),
            ref localModelDownloadGuidancePublicationRevision, () => Volatile.Read(ref localModelDownloadGuidancePublicationRevision),
            current, NotifyAiCompanionChanged);

    private long assistantClearedWorkflowRevision;
    private long assistantClearedSearchStatusRevision;
    private long assistantClearedApprovalRevision;

    private async Task<bool> LoadAiOverviewAsync(CancellationToken cancellationToken, Func<bool> current)
    {
        if (!AllowsAppEffect(TapalAppEffect.Assistant)) return false;
        if (!current()) return false;
        if (!IsAiEnabled)
        {
            _ = ClearAiDerivedState(current);
            return false;
        }
        bool Owns() => current() && IsAiEnabled && !cancellationToken.IsCancellationRequested;
        await privacyPersistenceTask;
        if (!Owns()) return false;
        var overview = await aiService.GetOverviewAsync(BuildAiOptions(), cancellationToken);
        if (!Owns()) return false;
        if (!overview.Options.IsEnabled)
        {
            _ = ClearAiDerivedState(current);
            return false;
        }
        if (!await LoadLocalModelsAsync(cancellationToken, Owns) || !Owns()) return false;
        if (!TrySetAiDigestTextOwned(overview.Digest.Summary, Owns) ||
            !TrySetAiConnectorTextOwned(overview.Connector.SendsMailContentOffDevice
                ? $"{overview.Connector.Name} (cloud content transfer)"
                : $"{overview.Connector.Name} (local only)", Owns) ||
            !TrySetAiEmbeddingStatusOwned(overview.EmbeddingIndex.Status, Owns) ||
            !TrySetAiThreadSummaryOwned(overview.FeaturedThread is null
                ? "No thread summary available yet"
                : $"{overview.FeaturedThread.Subject}: {overview.FeaturedThread.Summary}", Owns)) return false;

        if (!MutateMailRefreshCollection(AiPriorityInbox, AiPriorityInbox.Clear, Owns)) return false;
        foreach (var item in overview.PriorityInbox)
        {
            if (!MutateMailRefreshCollection(AiPriorityInbox,
                    () => AiPriorityInbox.Add(new AiPriorityItemViewModel(item)), Owns)) return false;
        }
        if (!MutateMailRefreshCollection(AiFollowUps, AiFollowUps.Clear, Owns)) return false;
        foreach (var item in overview.FollowUps)
        {
            if (!MutateMailRefreshCollection(AiFollowUps,
                    () => AiFollowUps.Add(new AiSuggestionViewModel(item.Subject, $"{item.Contact}: {item.Reason}")), Owns)) return false;
        }
        if (!MutateMailRefreshCollection(AiUnsubscribeSuggestions, AiUnsubscribeSuggestions.Clear, Owns)) return false;
        foreach (var item in overview.UnsubscribeSuggestions)
        {
            if (!MutateMailRefreshCollection(AiUnsubscribeSuggestions,
                    () => AiUnsubscribeSuggestions.Add(new AiSuggestionViewModel(item.Subject, $"{item.Sender}: {item.Reason}")), Owns)) return false;
        }
        if (!MutateMailRefreshCollection(AiMeetingPrep, AiMeetingPrep.Clear, Owns)) return false;
        foreach (var item in overview.MeetingExtractions)
        {
            if (!MutateMailRefreshCollection(AiMeetingPrep,
                    () => AiMeetingPrep.Add(new AiSuggestionViewModel(item.Subject, item.Reason)), Owns)) return false;
        }
        return Owns();
    }

    private async Task<bool> LoadLocalModelsAsync(CancellationToken cancellationToken, Func<bool> current)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!current()) return false;
        string runtimeStatus, fallbackStatus, downloadGuidance;
        try
        {
            // Await the original encompassing read; cancellation is not retirement.
            var summary = await localModelRuntimeService.DiscoverAsync(cancellationToken);
            runtimeStatus = summary.RuntimeStatus;
            fallbackStatus = summary.FallbackStatus;
            downloadGuidance = summary.DownloadGuidance;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            runtimeStatus = "Assistant capability status could not be refreshed. OS/device and private Server readiness remain unknown; their App adapters are not integrated.";
            fallbackStatus = "Mail and deterministic local tools remain available. These tools do not run a neural model; saved privacy and approval settings still apply.";
            downloadGuidance = "Tapal does not import, download, verify or run model files. Existing private model references remain unresolved historical metadata; future model routes require reviewed adapters and consent.";
        }
        bool Owns() => current() && !cancellationToken.IsCancellationRequested;
        // Notification failures remain the original task's failures, not a new read error.
        return TrySetLocalModelRuntimeStatusOwned(runtimeStatus, Owns) &&
            TrySetLocalModelFallbackStatusOwned(fallbackStatus, Owns) &&
            TrySetLocalModelDownloadGuidanceOwned(downloadGuidance, Owns) &&
            MutateMailRefreshCollection(LocalModels, LocalModels.Clear, Owns) && Owns();
    }

    private async Task RunAiWorkflowAsync(AiWorkflowRequest request)
    {
        if (!AllowsAppEffect(TapalAppEffect.Assistant)) return;
        var generation = Volatile.Read(ref aiPrivacyGeneration);
        if (!IsAiEnabled)
        {
            AiWorkflowResult = new AiWorkflowResultViewModel(
                new AiWorkflowResult(
                    request.Kind,
                    AiActionDisposition.SuggestOnly,
                    "Assistant disabled",
                    "Enable local Assistant suggestions before running workflows.",
                    [],
                    [])
                {
                    ConfidencePercent = 0,
                    Explanation = "No Assistant workflow ran because local Assistant suggestions are disabled.",
                    SuggestedAction = "Enable local Assistant suggestions before using workflows"
                });
            return;
        }

        var draftSource = request.Kind == AiWorkflowKind.DraftReply
            ? CaptureAiDraftWorkflowSource(request, generation) : null;
        if (request.Kind == AiWorkflowKind.DraftReply && draftSource is null)
        {
            var publication = CaptureAssistantStatusPublication();
            ReportAiDraftHold(
                "Assistant draft held. Select and verify the original message and sending identity first; your current draft was kept.",
                publication);
            return;
        }
        var admittedRequest = draftSource is null ? request : request with
        {
            ExpectedMessageLocalIncarnationToken =
                draftSource.Original.ReaderAdmission.RowLocalIncarnationToken
        };
        try { await privacyPersistenceTask; }
        catch when (!CanPresentAiResult(generation)) { return; }
        if (!CanPresentAiResult(generation) ||
            (draftSource is not null && !OwnsAiDraftWorkflowSource(draftSource))) return;
        AiWorkflowResult result;
        try
        {
            result = await aiService.RunWorkflowAsync(admittedRequest, BuildAiOptions(), CancellationToken.None);
        }
        catch when (!CanPresentAiResult(generation)) { return; }
        if (!CanPresentAiResult(generation) ||
            (draftSource is not null && !OwnsAiDraftWorkflowSource(draftSource))) return;
        AiWorkflowResult = new AiWorkflowResultViewModel(result);
        if (!result.IsEnabled || !CanPresentAiResult(generation) ||
            (draftSource is not null && !OwnsAiDraftWorkflowSource(draftSource))) return;
        EnqueueAiApprovalItems(request, result, draftSource);
        AddAudit("AI", DescribeActivityAiWorkflow(request.Kind), result.Disposition == AiActionDisposition.RequiresApproval ? "Suggestions require approval" : "Suggestions only");
    }

    private AiAnalysisOptions BuildAiOptions() =>
        new(IsAiEnabled, IsLocalEmbeddingsEnabled, AllowCloudAi, PageSize);

    private void EnqueueAiApprovalItems(
        AiWorkflowRequest request,
        AiWorkflowResult result,
        AiDraftWorkflowSource? draftSource)
    {
        if (request.Kind == AiWorkflowKind.DraftReply)
        {
            if (draftSource is not null) EnqueueAiDraftApproval(result, draftSource);
            return;
        }

        if (request.Kind != AiWorkflowKind.CleanNewsletters || result.Suggestions.Count == 0)
        {
            return;
        }

        for (var index = 0; index < result.Suggestions.Count; index++)
        {
            IReadOnlyList<string> sourceIds = index < result.SourceMessageIds.Count
                ? [result.SourceMessageIds[index]]
                : [];
            EnqueueAiApprovalItem(new AiApprovalItemViewModel(
                $"ai-cleanup-{Guid.NewGuid():N}",
                "Cleanup",
                "Newsletter cleanup",
                result.Suggestions[index],
                "Review before archive, delete, or unsubscribe",
                sourceIds));
        }
    }

    private void EnqueueAiApprovalItem(AiApprovalItemViewModel item)
    {
        AiApprovalQueue.Insert(0, item);
        SelectedAiApprovalItem = item;
    }

}
