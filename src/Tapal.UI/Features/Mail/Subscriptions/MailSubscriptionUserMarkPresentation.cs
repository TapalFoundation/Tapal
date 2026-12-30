// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Tapal.App.Localization;
using Tapal.Core.Contracts;

namespace Tapal.App.Features.Mail.Subscriptions;

public sealed record MailSubscriptionTrackingChoice(MailSubscriptionTrackingState? State, string Label)
{
    public override string ToString() => Label;
}

public sealed class MailSubscriptionUserMarkPresentation : IMultiValueConverter
{
    public static MailSubscriptionUserMarkPresentation Instance { get; } = new();
    public static string StateKey(MailSubscriptionTrackingState state) => state switch
    {
        MailSubscriptionTrackingState.NeedsReview => "mail.subscriptions.state.review",
        MailSubscriptionTrackingState.Active => "mail.subscriptions.state.active",
        MailSubscriptionTrackingState.Unsubscribed => "mail.subscriptions.state.unsubscribed",
        MailSubscriptionTrackingState.Blocked => "mail.subscriptions.state.blocked",
        MailSubscriptionTrackingState.Muted => "mail.subscriptions.state.muted",
        _ => string.Empty
    };
    public static string StateText(MailSubscriptionEntrySnapshot row, TapalShellLocalizationState text)
    {
        var key = StateKey(row.Entry.UserTrackingState);
        if (key.Length == 0) return string.Empty;
        var label = text[key].Text;
        return row.Entry.UserMark is null ? label : text.Format("mail.subscriptions.marked-state", [label]).Text;
    }
    public static string ProvenanceText(MailSubscriptionEntrySnapshot row, TapalShellLocalizationState text) =>
        row.Entry.UserMark is { } mark
            ? text.FormatValues(row.UserMarkIsCurrent ? "mail.subscriptions.user-mark-at" : "mail.subscriptions.historical-mark-at",
                [mark.MarkedAtUtc]).Text
            : text["mail.subscriptions.unmarked"].Text;
    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Count != 2 || values[0] is not MailSubscriptionEntrySnapshot row ||
            values[1] is not TapalShellLocalizationState text) return AvaloniaProperty.UnsetValue;
        return parameter switch
        {
            "state" => StateText(row, text),
            "provenance" => ProvenanceText(row, text),
            _ => AvaloniaProperty.UnsetValue
        };
    }
}
