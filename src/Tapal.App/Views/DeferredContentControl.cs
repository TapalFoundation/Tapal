using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;

namespace Tapal.App.Views;

public sealed class DeferredContentControl : ContentControl
{
    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<DeferredContentControl, bool>(nameof(IsActive));

    public static readonly StyledProperty<IDataTemplate?> DeferredTemplateProperty =
        AvaloniaProperty.Register<DeferredContentControl, IDataTemplate?>(nameof(DeferredTemplate));

    public static readonly StyledProperty<bool> ReleaseWhenInactiveProperty =
        AvaloniaProperty.Register<DeferredContentControl, bool>(nameof(ReleaseWhenInactive));

    public static readonly StyledProperty<bool> DetachWhenInactiveProperty =
        AvaloniaProperty.Register<DeferredContentControl, bool>(nameof(DetachWhenInactive));

    private bool isActivated;
    private Control? detachedContent;

    static DeferredContentControl()
    {
        IsActiveProperty.Changed.AddClassHandler<DeferredContentControl>((control, _) => control.ApplyActivationState());
        DeferredTemplateProperty.Changed.AddClassHandler<DeferredContentControl>((control, _) => control.TryActivate());
        ReleaseWhenInactiveProperty.Changed.AddClassHandler<DeferredContentControl>((control, _) => control.ApplyActivationState());
        DetachWhenInactiveProperty.Changed.AddClassHandler<DeferredContentControl>((control, _) => control.ApplyActivationState());
    }

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public IDataTemplate? DeferredTemplate
    {
        get => GetValue(DeferredTemplateProperty);
        set => SetValue(DeferredTemplateProperty, value);
    }

    public bool ReleaseWhenInactive
    {
        get => GetValue(ReleaseWhenInactiveProperty);
        set => SetValue(ReleaseWhenInactiveProperty, value);
    }

    public bool DetachWhenInactive
    {
        get => GetValue(DetachWhenInactiveProperty);
        set => SetValue(DetachWhenInactiveProperty, value);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (detachedContent is not null)
        {
            detachedContent.DataContext = DataContext;
        }

        if (isActivated)
        {
            if (!DetachWhenInactive)
            {
                Content = DataContext;
            }
            else if (IsActive)
            {
                Content = detachedContent;
            }
        }
        else
        {
            TryActivate();
        }
    }

    private void TryActivate()
    {
        if (isActivated)
        {
            if (IsActive && DetachWhenInactive && Content is null)
            {
                Content = detachedContent;
            }

            return;
        }

        if (!IsActive || DeferredTemplate is null || DataContext is null)
        {
            return;
        }

        if (DetachWhenInactive)
        {
            detachedContent = DeferredTemplate.Build(DataContext);
            if (detachedContent is null)
            {
                return;
            }

            detachedContent.DataContext = DataContext;
            ContentTemplate = null;
            Content = detachedContent;
        }
        else
        {
            ContentTemplate = DeferredTemplate;
            Content = DataContext;
        }

        isActivated = true;
    }

    private void ApplyActivationState()
    {
        if (IsActive)
        {
            TryActivate();
            return;
        }

        if (!isActivated)
        {
            return;
        }

        if (ReleaseWhenInactive)
        {
            Content = null;
            ContentTemplate = null;
            detachedContent = null;
            isActivated = false;
        }
        else if (DetachWhenInactive)
        {
            Content = null;
        }
    }
}
