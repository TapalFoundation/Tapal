// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Text;
using Innvt.Framework.Core.Localization;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed class JournalEntryRow(JournalEntrySnapshot original, string untitled)
{
    public JournalEntrySnapshot Original { get; } = original;
    public string Title { get; } = string.IsNullOrWhiteSpace(original.Entry.Title) ? untitled : original.Entry.Title;
    public string Date { get; } = SafeTextFormatter.Value(original.Entry.LocalDate, CultureInfo.CurrentCulture, "D");
    public string Preview { get; } = string.Concat(original.Entry.Body.EnumerateRunes().Take(100).Select(value => value.ToString()))
        .Replace('\r', ' ').Replace('\n', ' ');
    public bool Deleted => Original.Entry.DeletedAtUtc is not null;
}

public sealed record JournalSourceRow(JournalLink Original, string Label, string Status);

/// <summary>Owned immutable presentation shape. Commands check current route and exact borrowed row identities.</summary>
public sealed record JournalWorkspaceState(IReadOnlyList<JournalEntryRow> Entries,
    IReadOnlyList<JournalSourceRow> Sources, string Status, int Offset, long Total,
    bool HasMore, bool IsBusy, bool EditorOpen, bool DeletedOnly, bool HasSavedEntry)
{
    // The exact successful read query belongs to this published page, not the draft filters.
    public JournalQuery? AppliedQuery { get; init; }
}
