// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Innvt.Framework.Avalonia.Controls;

namespace Tapal.App.Controls;

public enum TapalAssistantBirdState
{
    Idle,
    Listening,
    Working,
    Moving,
    NeedsDecision,
    Done,
    Rest
}

/// <summary>
/// Runtime host for the TAPAL-ANIMATED-BIRD-1 assistant companion graphic inside GlassSurface + StatusTag.
/// Non-focus-stealing and honors reduced-motion, solid-surface, dark, and high-contrast settings.
/// </summary>
public sealed class TapalAssistantBirdHost : UserControl
{
    private static readonly Uri BirdSvgUri = new("avares://Tapal.App/Assets/tapal-bird-logo.svg");

    public static readonly StyledProperty<TapalAssistantBirdState> BirdStateProperty =
        AvaloniaProperty.Register<TapalAssistantBirdHost, TapalAssistantBirdState>(
            nameof(BirdState), TapalAssistantBirdState.Idle);

    public static readonly StyledProperty<string?> StatusLabelProperty =
        AvaloniaProperty.Register<TapalAssistantBirdHost, string?>(nameof(StatusLabel));

    public static readonly StyledProperty<bool> IsSolidProperty =
        AvaloniaProperty.Register<TapalAssistantBirdHost, bool>(nameof(IsSolid));

    public static readonly StyledProperty<bool> IsReducedMotionProperty =
        AvaloniaProperty.Register<TapalAssistantBirdHost, bool>(nameof(IsReducedMotion));

    public static readonly StyledProperty<bool> IsDockedProperty =
        AvaloniaProperty.Register<TapalAssistantBirdHost, bool>(nameof(IsDocked), true);

    public static readonly StyledProperty<bool> IsHiddenProperty =
        AvaloniaProperty.Register<TapalAssistantBirdHost, bool>(nameof(IsHidden), false);

    private readonly GlassSurface _surface = new();
    private readonly Viewbox _birdContainer;
    private readonly StatusTag _statusTag = new() { Density = StatusTagDensity.Compact };

    public TapalAssistantBirdHost()
    {
        Focusable = false;
        IsTabStop = false;
        AutomationProperties.SetLiveSetting(this, AutomationLiveSetting.Polite);

        _surface.Classes.Add("TapalAssistantBirdHostChrome");
        _birdContainer = BuildBirdGraphic();

        _surface.Child = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                _birdContainer,
                _statusTag
            }
        };

        Content = _surface;
        UpdatePresentation();
    }

    public TapalAssistantBirdState BirdState
    {
        get => GetValue(BirdStateProperty);
        set => SetValue(BirdStateProperty, value);
    }

    public string? StatusLabel
    {
        get => GetValue(StatusLabelProperty);
        set => SetValue(StatusLabelProperty, value);
    }

    public bool IsSolid
    {
        get => GetValue(IsSolidProperty);
        set => SetValue(IsSolidProperty, value);
    }

    public bool IsReducedMotion
    {
        get => GetValue(IsReducedMotionProperty);
        set => SetValue(IsReducedMotionProperty, value);
    }

    public bool IsDocked
    {
        get => GetValue(IsDockedProperty);
        set => SetValue(IsDockedProperty, value);
    }

    public bool IsHidden
    {
        get => GetValue(IsHiddenProperty);
        set => SetValue(IsHiddenProperty, value);
    }

    internal GlassSurface SurfaceChrome => _surface;
    internal StatusTag StatusBadge => _statusTag;
    internal Control BirdGraphic => _birdContainer;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BirdStateProperty ||
            change.Property == StatusLabelProperty ||
            change.Property == IsSolidProperty ||
            change.Property == IsReducedMotionProperty ||
            change.Property == IsDockedProperty ||
            change.Property == IsHiddenProperty)
        {
            UpdatePresentation();
        }
    }

    private void UpdatePresentation()
    {
        IsVisible = !IsHidden;
        _surface.IsSolid = IsSolid;
        Classes.Set("docked", IsDocked);
        Classes.Set("reduced-motion", IsReducedMotion);

        var (tone, defaultText) = BirdState switch
        {
            TapalAssistantBirdState.Listening => (StatusTagTone.Accent, "Listening"),
            TapalAssistantBirdState.Working => (StatusTagTone.Accent, "Working"),
            TapalAssistantBirdState.Moving => (StatusTagTone.Accent, "Updating"),
            TapalAssistantBirdState.NeedsDecision => (StatusTagTone.Warning, "Needs decision"),
            TapalAssistantBirdState.Done => (StatusTagTone.Success, "Done"),
            TapalAssistantBirdState.Rest => (StatusTagTone.Neutral, "Resting"),
            _ => (StatusTagTone.Neutral, "Ready"),
        };

        var label = string.IsNullOrWhiteSpace(StatusLabel) ? defaultText : StatusLabel.Trim();
        _statusTag.Tone = tone;
        _statusTag.Text = label;
        _statusTag.AccessibleLabel = label;

        ApplyBirdPose(BirdState, IsReducedMotion);
        AutomationProperties.SetName(this, $"Tapal assistant bird: {label}");
    }

    private void ApplyBirdPose(TapalAssistantBirdState state, bool reducedMotion)
    {
        _birdContainer.Opacity = state == TapalAssistantBirdState.Rest ? 0.78 : 1.0;
        if (reducedMotion)
        {
            _birdContainer.RenderTransform = null;
            return;
        }

        _birdContainer.RenderTransform = state switch
        {
            TapalAssistantBirdState.Listening => new ScaleTransform(1.04, 1.04),
            TapalAssistantBirdState.Working => new RotateTransform(-4),
            TapalAssistantBirdState.Moving => new TranslateTransform(2, -2),
            TapalAssistantBirdState.NeedsDecision => new TransformGroup
            {
                Children = { new ScaleTransform(1.06, 1.06), new RotateTransform(4) }
            },
            TapalAssistantBirdState.Done => new TranslateTransform(0, -2),
            TapalAssistantBirdState.Rest => new ScaleTransform(0.96, 0.96),
            _ => null,
        };
    }

    private static Viewbox BuildBirdGraphic()
    {
        var canvas = new Canvas
        {
            Width = 346,
            Height = 358,
            IsHitTestVisible = false
        };

        try
        {
            if (AssetLoader.Exists(BirdSvgUri))
            {
                using var stream = AssetLoader.Open(BirdSvgUri);
                var doc = XDocument.Load(stream);
                var pathsRoot = new Canvas
                {
                    Width = 346,
                    Height = 358,
                    RenderTransform = new TranslateTransform(-530, -157),
                    IsHitTestVisible = false
                };

                foreach (var element in doc.Descendants().Where(el => el.Name.LocalName == "path"))
                {
                    var data = element.Attribute("d")?.Value;
                    var fill = element.Attribute("fill")?.Value;
                    if (string.IsNullOrWhiteSpace(data) || string.IsNullOrWhiteSpace(fill))
                        continue;

                    pathsRoot.Children.Add(new Avalonia.Controls.Shapes.Path
                    {
                        Data = PathGeometry.Parse(data),
                        Fill = Brush.Parse(fill),
                        IsHitTestVisible = false
                    });
                }

                if (pathsRoot.Children.Count > 0)
                    canvas.Children.Add(pathsRoot);
            }
        }
        catch
        {
            // Headless unit test contexts without Avalonia resource locator fall back cleanly to an empty canvas.
        }

        return new Viewbox
        {
            Width = 24,
            Height = 24,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = RelativePoint.Center,
            IsHitTestVisible = false,
            Child = canvas
        };
    }
}
