// SPDX-License-Identifier: Apache-2.0
// Copyright Tapal contributors
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

/// <summary>One immutable, display-only mapping for a message's locally recorded MIME Importance.</summary>
/// <remarks>Labels bind to the original product catalogue in one shared template. This issues no source or action authority.</remarks>
public sealed class RecordedMailImportanceViewModel
{
    private static readonly RecordedMailImportanceViewModel Unclassified = new(MailImportance.Unknown, "info");
    private static readonly RecordedMailImportanceViewModel Low = new(MailImportance.Low, "chevron");
    private static readonly RecordedMailImportanceViewModel Normal = new(MailImportance.Normal, "info");
    private static readonly RecordedMailImportanceViewModel High = new(MailImportance.High, "chevron-up");

    private RecordedMailImportanceViewModel(MailImportance value, string iconId)
    { Value = value; IconId = iconId; }

    public MailImportance Value { get; }
    public string IconId { get; }
    public bool IsKnown => MailImportancePolicy.IsKnown(Value);
    public bool IsLow => Value == MailImportance.Low;
    public bool IsNormal => Value == MailImportance.Normal;
    public bool IsHigh => Value == MailImportance.High;
    public bool IsUnclassified => !IsKnown;

    public static RecordedMailImportanceViewModel For(MailImportance value) => value switch
    {
        MailImportance.Low => Low,
        MailImportance.Normal => Normal,
        MailImportance.High => High,
        _ => Unclassified
    };
}
