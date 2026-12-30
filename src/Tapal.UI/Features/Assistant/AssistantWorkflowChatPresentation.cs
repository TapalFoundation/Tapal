// SPDX-License-Identifier: Apache-2.0
using System.ComponentModel;
using System.Windows.Input;
using Avalonia.Controls.Templates;
using Avalonia.Threading;
using Innvt.Framework.Avalonia.Presentation;
using Innvt.Framework.Modules.Chat;

namespace Tapal.App.ViewModels;

/// <summary>
/// A read-only projection of the existing local workflow result. It is not a
/// peer conversation, an inference session, a mail composer, or a transport.
/// The real workflow commands and approval queue remain owned by Main.
/// </summary>
internal sealed class AssistantWorkflowChatPresentation : IChatPresentation
{
    private readonly MainWindowViewModel owner;
    private readonly Func<bool> ownsView;
    private readonly PresentationSubscriptions subscriptions = new();
    private bool active;
    private bool closed;
    private long generation;
    private object? scope;
    private AiWorkflowResultViewModel? result;
    private IReadOnlyList<IChatMessagePresentation> messages = [];

    public AssistantWorkflowChatPresentation(MainWindowViewModel owner, IDataTemplate messageTemplate, Func<bool> ownsView)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(messageTemplate);
        ArgumentNullException.ThrowIfNull(ownsView);
        this.owner = owner;
        this.ownsView = ownsView;
        Templates = new(Message: messageTemplate);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public MainWindowViewModel Owner => owner;
    public bool IsCleanupHeld => subscriptions.IsCleanupHeld;
    public ChatText Text { get; } = new(
        "Assistant workflow result", "Conversations", "Assistant workflow result",
        "Assistant draft", string.Empty, "Send", "Cancel", string.Empty,
        "No local workflow has been run in this session.", "Workflow presentation is unavailable. Refresh the view to retry.");
    public IReadOnlyList<IChatConversationPresentation> Conversations => [];
    public IReadOnlyList<IChatMessagePresentation> Messages => IsAdmitted ? messages : [];
    public IChatConversationPresentation? SelectedConversation => null;
    public string DraftText
    {
        get => string.Empty;
        set
        {
            Dispatcher.UIThread.VerifyAccess();
            if (!string.IsNullOrEmpty(value)) throw new InvalidOperationException("Workflow results have no chat draft.");
        }
    }
    public int MaximumDraftCharacters => 1;
    public bool IsAdmitted => active && !closed && !subscriptions.IsCleanupHeld && ownsView() &&
        owner.MayPresentAssistantWorkflow && generation == owner.AssistantWorkflowPrivacyGeneration &&
        ReferenceEquals(result, owner.AiWorkflowResult);
    public object? PresentationScope => IsAdmitted ? scope : null;
    public bool IsAvailable => false;
    public bool IsBusy => false;
    public bool CanSend => false;
    public bool CanCancel => false;
    public bool CanSelectConversation => false;
    public string StatusText => string.Empty;
    public string ErrorText => string.Empty;
    public string AdmissionText => !owner.IsAiEnabled ? "Local Assistant suggestions are off." :
        "Workflow results are shown only in the active, enabled Assistant workspace.";
    public string DisclosureText => string.Empty;
    public ICommand? SendCommand => null;
    public ICommand? CancelCommand => null;
    public ICommand? SelectConversationCommand => null;
    public ChatTextRenderingMode TextRenderingMode => ChatTextRenderingMode.HostTemplates;
    public ChatPresentationTemplates Templates { get; }

    internal void Start()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (closed || active) throw new InvalidOperationException("Workflow presentation has already been started or closed.");
        subscriptions.Begin();
        try
        {
            if (!subscriptions.TryAdd(() => owner.PropertyChanged += OnOwnerChanged,
                                     () => owner.PropertyChanged -= OnOwnerChanged))
                throw new InvalidOperationException("Workflow source acquisition was superseded.");
            active = true;
            PublishSnapshot();
        }
        catch (Exception error)
        {
            var cleanup = new PresentationCleanup(error);
            Close(cleanup);
            cleanup.ThrowIfFailed();
            throw;
        }
    }

    internal void Close(PresentationCleanup cleanup)
    {
        Dispatcher.UIThread.VerifyAccess();
        var wasOpen = !closed;
        active = false; closed = true;
        scope = null; result = null; messages = [];
        if (wasOpen) cleanup.Attempt(() => PropertyChanged?.Invoke(this, new(string.Empty)));
        subscriptions.Clear(cleanup);
    }

    internal void RetryCleanup(PresentationCleanup cleanup)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!closed) throw new InvalidOperationException("Close the workflow presentation before retrying its lease.");
        subscriptions.RetryCleanup(cleanup);
    }

    private void OnOwnerChanged(object? sender, PropertyChangedEventArgs args)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!active || closed || !ReferenceEquals(sender, owner)) return;
        PublishSnapshot();
    }

    private void PublishSnapshot()
    {
        var nextGeneration = owner.AssistantWorkflowPrivacyGeneration;
        var nextResult = owner.AiWorkflowResult;
        if (scope is null || generation != nextGeneration) scope = new object();
        generation = nextGeneration;
        if (!ReferenceEquals(result, nextResult))
        {
            result = nextResult;
            messages = [new AssistantWorkflowChatMessage(nextResult)];
        }
        // Commit all cached data before callbacks. A nested source notification
        // may supersede it; this publisher performs no writes after the event.
        PropertyChanged?.Invoke(this, new(string.Empty));
    }
}

/// <summary>Exact existing result for the explicit Tapal template; no raw-object fallback.</summary>
public sealed class AssistantWorkflowChatMessage(AiWorkflowResultViewModel result) : IChatMessagePresentation
{
    public AiWorkflowResultViewModel Result { get; } = result;
    public string Id => "latest-workflow-result";
    public string SpeakerLabel => "Assistant";
    public string Text => string.Empty;
    public string DetailText => string.Empty;
    public ChatMessageRole Role => ChatMessageRole.Notice;
}
