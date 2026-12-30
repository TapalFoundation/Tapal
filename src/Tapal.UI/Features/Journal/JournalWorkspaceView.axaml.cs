// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Tapal.App.Views;

/// <summary>Original Journal composition; shared AdaptiveShell owns viewport, panes, templates and lifetime.</summary>
public sealed partial class JournalWorkspaceView : UserControl
{
    public JournalWorkspaceView() => AvaloniaXamlLoader.Load(this);
}
