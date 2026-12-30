using System.ComponentModel;

namespace Tapal.App.ViewModels;

/// <summary>
/// The confirmation bar's single presentation owner. A failing observer must not
/// prevent Avalonia or native accessibility from receiving the closed state.
/// </summary>
public sealed class DestructiveConfirmationPresentation : INotifyPropertyChanged
{
    private PropertyChangedEventHandler? propertyChanged;

    public event PropertyChangedEventHandler? PropertyChanged
    {
        add => propertyChanged += value;
        remove => propertyChanged -= value;
    }

    public bool IsOpen { get; private set; }

    public string Text { get; private set; } = string.Empty;

    public bool CanConfirm { get; private set; }

    // Notifications are delivered to each subscriber even when another throws.
    // An open state is never retained after an observer failure.
    internal bool IsCurrentState(bool isOpen, string text) =>
        IsOpen == isOpen && CanConfirm == isOpen &&
        string.Equals(Text, isOpen ? text : string.Empty, StringComparison.Ordinal);

    internal bool Publish(bool isOpen, string text)
    {
        if (IsCurrentState(isOpen, text)) return true;
        IsOpen = isOpen;
        Text = isOpen ? text : string.Empty;
        CanConfirm = isOpen;
        if (NotifyAll()) return true;

        Close();
        return false;
    }

    internal void Close()
    {
        IsOpen = false;
        Text = string.Empty;
        CanConfirm = false;
        // A persistently failing subscriber cannot suppress the other listeners.
        NotifyAll();
    }

    private bool NotifyAll()
    {
        var delivered = true;
        var subscribers = propertyChanged?.GetInvocationList();
        if (subscribers is null) return true;

        foreach (var name in new[] { nameof(Text), nameof(IsOpen), nameof(CanConfirm) })
        {
            var args = new PropertyChangedEventArgs(name);
            foreach (PropertyChangedEventHandler subscriber in subscribers)
            {
                try
                {
                    subscriber(this, args);
                }
                catch
                {
                    delivered = false;
                }
            }
        }

        return delivered;
    }
}
