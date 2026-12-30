// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Innvt.Framework.Avalonia.Controls;
using Tapal.App.Controls;

namespace Tapal.UiInteractionTests;

public sealed class TapalAssistantBirdHostTests
{
    [AvaloniaFact]
    public void Host_defaults_to_docked_idle_renders_bird_svg_and_never_steals_focus()
    {
        var host = new TapalAssistantBirdHost();

        Assert.False(host.Focusable);
        Assert.False(host.IsTabStop);
        Assert.True(host.IsDocked);
        Assert.False(host.IsHidden);
        Assert.True(host.IsVisible);
        Assert.Equal(TapalAssistantBirdState.Idle, host.BirdState);
        Assert.Equal(StatusTagTone.Neutral, host.StatusBadge.Tone);
        Assert.Equal("Ready", host.StatusBadge.Text);
        Assert.Equal(StatusTagDensity.Compact, host.StatusBadge.Density);
        Assert.Null(host.BirdGraphic.RenderTransform);
        Assert.Contains("Ready", AutomationProperties.GetName(host), StringComparison.Ordinal);

        var viewbox = Assert.IsType<Viewbox>(host.BirdGraphic);
        var outerCanvas = Assert.IsType<Canvas>(viewbox.Child);
        var pathsCanvas = Assert.IsType<Canvas>(Assert.Single(outerCanvas.Children));
        Assert.Equal(6, pathsCanvas.Children.Count);
    }

    [AvaloniaTheory]
    [InlineData(TapalAssistantBirdState.Idle, StatusTagTone.Neutral, "Ready")]
    [InlineData(TapalAssistantBirdState.Listening, StatusTagTone.Accent, "Listening")]
    [InlineData(TapalAssistantBirdState.Working, StatusTagTone.Accent, "Working")]
    [InlineData(TapalAssistantBirdState.Moving, StatusTagTone.Accent, "Updating")]
    [InlineData(TapalAssistantBirdState.NeedsDecision, StatusTagTone.Warning, "Needs decision")]
    [InlineData(TapalAssistantBirdState.Done, StatusTagTone.Success, "Done")]
    [InlineData(TapalAssistantBirdState.Rest, StatusTagTone.Neutral, "Resting")]
    public void All_seven_bird_states_map_status_tone_and_accessible_name(
        TapalAssistantBirdState state,
        StatusTagTone expectedTone,
        string expectedLabel)
    {
        var host = new TapalAssistantBirdHost
        {
            BirdState = state
        };

        Assert.Equal(expectedTone, host.StatusBadge.Tone);
        Assert.Equal(expectedLabel, host.StatusBadge.Text);
        Assert.Contains(expectedLabel, AutomationProperties.GetName(host), StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void Solid_surface_reduced_motion_custom_label_and_hidden_modes_update_host_cleanly()
    {
        var host = new TapalAssistantBirdHost
        {
            BirdState = TapalAssistantBirdState.Working,
            StatusLabel = "Preparing local draft",
            IsSolid = true,
            IsReducedMotion = true,
            IsHidden = true
        };

        Assert.True(host.SurfaceChrome.IsSolid);
        Assert.Null(host.BirdGraphic.RenderTransform);
        Assert.Equal("Preparing local draft", host.StatusBadge.Text);
        Assert.False(host.IsVisible);

        host.IsReducedMotion = false;
        host.IsHidden = false;

        Assert.True(host.IsVisible);
        Assert.NotNull(host.BirdGraphic.RenderTransform);
    }
}
