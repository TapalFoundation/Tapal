// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using Innvt.Framework.Modules.Chat;
using Tapal.App.ViewModels;

namespace Tapal.App.Views;

/// <summary>Product template composition only; shared ChatView owns presentation subscriptions and cleanup.</summary>
public sealed partial class PeerChatWorkspaceView : UserControl
{
    private readonly ChatPresentationTemplates templates;
    private bool ready, attached;
    public PeerChatWorkspaceView()
    {
        AvaloniaXamlLoader.Load(this);
        templates = new(Message: (IDataTemplate)Resources["PeerMessage"]!, Status: (IDataTemplate)Resources["PeerStatus"]!,
            Conversation: (IDataTemplate)Resources["PeerConversation"]!, Composer: (IDataTemplate)Resources["PeerComposer"]!);
        ready = true;
    }
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (ready && attached && change.Property == DataContextProperty) PublishTemplates();
    }
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    { base.OnAttachedToVisualTree(e); attached = true; PublishTemplates(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    { attached = false; base.OnDetachedFromVisualTree(e); }
    private void PublishTemplates()
    {
        if (DataContext is MainWindowViewModel owner && owner.IsPeerChatWorkspaceVisible) owner.SetPeerChatWorkspaceTemplates(templates);
    }
}
