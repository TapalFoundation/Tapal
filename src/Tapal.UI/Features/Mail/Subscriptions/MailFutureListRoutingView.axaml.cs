// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Data.Converters;
using System;
using System.Collections.Generic;
using System.Globalization;
using Tapal.App.Localization;

namespace Tapal.App.Features.Mail.Subscriptions;

public partial class MailFutureListRoutingView : UserControl
{
    public MailFutureListRoutingView() => AvaloniaXamlLoader.Load(this);
}

// View-specific text only. All date/locale policy stays in the original
// immutable Shell composition; no raw IDs or source-witness facts are invented.
public sealed class MailFutureRoutingSourceText : IMultiValueConverter
{
    public static MailFutureRoutingSourceText Instance { get; } = new();
    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Count != 2 || values[0] is not ObservedMailingListSource source ||
            values[1] is not TapalShellLocalizationState localization) return string.Empty;
        return source.HasKnownDate
            ? localization.FormatValues("mail.future-routing.source-time", [source.ReceivedAt]).Text
            : localization["mail.future-routing.source-date-unknown"].Text;
    }
}
