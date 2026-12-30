// SPDX-License-Identifier: Apache-2.0
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Innvt.Framework.Avalonia.Presentation;
using Innvt.Framework.Modules.Chat;
using Tapal.App.ViewModels;

namespace Tapal.App.Views;

/// <summary>
/// Owns only the finite UI port for the real Assistant result. Workflow commands,
/// approvals, editable mail drafts, profile services and shutdown remain in Main.
/// </summary>
public sealed partial class AssistantWorkflowChatView : UserControl
{
    public static readonly DirectProperty<AssistantWorkflowChatView, bool> IsCleanupHeldProperty =
        AvaloniaProperty.RegisterDirect<AssistantWorkflowChatView, bool>(nameof(IsCleanupHeld), static view => view.IsCleanupHeld);
    private readonly ChatView chat;
    private readonly Button retry;
    private readonly IDataTemplate messageTemplate;
    private AssistantWorkflowChatPresentation? presentation;
    private AssistantWorkflowChatPresentation? retiringPresentation;
    private object revision = new();
    private bool ready;
    private bool attached;
    private bool updating;
    private bool closing;
    private bool clearing;
    private bool requested;
    private bool cleanupHeld;

    public AssistantWorkflowChatView()
    {
        AvaloniaXamlLoader.Load(this);
        chat = this.FindControl<ChatView>("WorkflowChat") ?? throw new InvalidOperationException("The workflow chat view is missing.");
        retry = this.FindControl<Button>("RetryViewButton") ?? throw new InvalidOperationException("The presentation retry button is missing.");
        messageTemplate = Resources["WorkflowMessageTemplate"] as IDataTemplate ??
            throw new InvalidOperationException("The explicit workflow message template is missing.");
        chat.PropertyChanged += OnChatChanged;
        retry.Click += OnRetry;
        ready = true;
    }

    public bool IsCleanupHeld => cleanupHeld;

    /// <summary>Explicit, UI-thread, quiescent presentation retry; never starts a domain workflow.</summary>
    public void RefreshWorkflowPresentation() => RequestBinding(retryCleanup: true);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (ready && change.Property == DataContextProperty) RequestBinding();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        var cleanup = new PresentationCleanup();
        cleanup.Attempt(() => base.OnAttachedToVisualTree(e));
        if (cleanup.FailureCount != 0)
        {
            var wasClosing = closing; closing = true;
            try { cleanup.Attempt(() => ClosePresentation(cleanup)); HoldCleanup(cleanup); }
            finally { closing = wasClosing; }
            cleanup.ThrowIfFailed();
            return;
        }
        attached = true;
        RequestBinding();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        attached = false; revision = new(); requested = true;
        var cleanup = new PresentationCleanup();
        var wasClosing = closing; closing = true;
        try
        {
            cleanup.Attempt(() => ClosePresentation(cleanup));
            cleanup.Attempt(() => base.OnDetachedFromVisualTree(e));
            if (cleanup.FailureCount != 0) HoldCleanup(cleanup);
        }
        finally { closing = wasClosing; }
        cleanup.ThrowIfFailed();
    }

    private void RequestBinding(bool retryCleanup = false)
    {
        Dispatcher.UIThread.VerifyAccess();
        revision = new(); requested = true;
        if (!ready || closing || updating) return;
        updating = true;
        try
        {
            if (retryCleanup && cleanupHeld)
            {
                var cleanup = new PresentationCleanup();
                var wasClosing = closing; closing = true;
                try
                {
                    if (retiringPresentation is { } retiring) cleanup.Attempt(() => retiring.RetryCleanup(cleanup));
                    cleanup.Attempt(() => chat.Presentation = null);
                    cleanup.Attempt(chat.RefreshPresentation);
                    if (cleanup.FailureCount != 0 || retiringPresentation?.IsCleanupHeld == true || chat.IsCleanupHeld)
                    {
                        HoldCleanup(cleanup);
                        cleanup.ThrowIfFailed();
                        return;
                    }
                    retiringPresentation = null;
                    cleanupHeld = false;
                    cleanup.Attempt(() => retry.IsVisible = false);
                    cleanup.Attempt(() => RaisePropertyChanged(IsCleanupHeldProperty, true, false));
                    if (cleanup.FailureCount != 0) HoldCleanup(cleanup);
                }
                finally { closing = wasClosing; }
                cleanup.ThrowIfFailed();
            }
            if (cleanupHeld) return;
            for (var pass = 0; pass < 2 && requested; pass++)
            {
                requested = false;
                var expected = revision;
                var owner = attached ? DataContext as MainWindowViewModel : null;
                if (presentation is { } existing && ReferenceEquals(existing.Owner, owner)) continue;
                var cleanup = new PresentationCleanup();
                cleanup.Attempt(() => ClosePresentation(cleanup));
                if (cleanup.FailureCount != 0 || chat.IsCleanupHeld)
                {
                    HoldCleanup(cleanup); cleanup.ThrowIfFailed(); return;
                }
                if (!Current(expected, owner)) { requested = true; continue; }
                if (owner is null) continue;
                var next = new AssistantWorkflowChatPresentation(owner, messageTemplate,
                    () => attached && !closing && !cleanupHeld && ReferenceEquals(owner, DataContext));
                presentation = next; // Capture before the source add or publication can callback.
                next.Start();
                if (!Current(expected, owner)) { requested = true; continue; }
                chat.Presentation = next;
                if (!Current(expected, owner)) requested = true;
            }
            if (requested)
            {
                var cleanup = new PresentationCleanup();
                cleanup.Attempt(() => ClosePresentation(cleanup));
                if (cleanup.FailureCount != 0 || chat.IsCleanupHeld) HoldCleanup(cleanup);
                cleanup.ThrowIfFailed();
            }
        }
        catch (Exception error)
        {
            var cleanup = new PresentationCleanup(error);
            var wasClosing = closing; closing = true;
            try { cleanup.Attempt(() => ClosePresentation(cleanup)); HoldCleanup(cleanup); }
            finally { closing = wasClosing; }
            cleanup.ThrowIfFailed();
            throw;
        }
        finally { updating = false; }
    }

    private bool Current(object expected, MainWindowViewModel? owner) => !closing && !cleanupHeld && attached &&
        ReferenceEquals(expected, revision) && ReferenceEquals(owner, DataContext);

    private void ClosePresentation(PresentationCleanup cleanup)
    {
        if (clearing) return;
        clearing = true;
        var initialFailures = cleanup.FailureCount;
        var wasClosing = closing; closing = true;
        try
        {
            if (presentation is { } old)
            {
                if (retiringPresentation is not null) throw new InvalidOperationException("A prior workflow presentation is still held.");
                presentation = null; retiringPresentation = old;
            }
            if (retiringPresentation is { } retiring) cleanup.Attempt(() => retiring.Close(cleanup));
            cleanup.Attempt(() => chat.Presentation = null);
            if (cleanup.FailureCount == initialFailures && retiringPresentation?.IsCleanupHeld != true)
                retiringPresentation = null;
        }
        finally { closing = wasClosing; clearing = false; }
    }

    private void HoldCleanup(PresentationCleanup cleanup)
    {
        var previouslyHeld = cleanupHeld;
        cleanupHeld = true;
        cleanup.Attempt(() => retry.IsVisible = true);
        if (!previouslyHeld) cleanup.Attempt(() => RaisePropertyChanged(IsCleanupHeldProperty, false, true));
    }

    private void OnChatChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property != ChatView.IsCleanupHeldProperty || !chat.IsCleanupHeld || cleanupHeld) return;
        var cleanup = new PresentationCleanup();
        var wasClosing = closing; closing = true;
        try { HoldCleanup(cleanup); cleanup.Attempt(() => ClosePresentation(cleanup)); }
        finally { closing = wasClosing; }
        cleanup.ThrowIfFailed();
    }

    private void OnRetry(object? sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if (!attached || !IsEffectivelyVisible || !IsEffectivelyEnabled ||
            !retry.IsEffectivelyVisible || !retry.IsEffectivelyEnabled) return;
        var root = this.GetPresentationSource()?.RootVisual;
        if (root is null || !ReferenceEquals(root, retry.GetPresentationSource()?.RootVisual)) return;
        RefreshWorkflowPresentation();
    }
}
