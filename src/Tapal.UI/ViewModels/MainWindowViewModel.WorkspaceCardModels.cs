// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using CommunityToolkit.Mvvm.ComponentModel;
using Tapal.App.Services;
using Tapal.Core.Intelligence;

namespace Tapal.App.ViewModels;

public sealed record SearchFilterChipViewModel(string Key, string Label, string Value)
{
    public string DisplayText => $"{Label}: {Value}";

    public string AccessibilityLabel => $"Active search filter {DisplayText}";

    public string RemoveAccessibilityLabel => $"Remove search filter {DisplayText}";

    public string RemoveHelpText => "Removes only this search filter and refreshes the current mail view.";
}

public sealed record DailyBriefLaneOptionViewModel(
    DailyBriefLane Lane,
    string Label,
    string Detail)
{
    public string AccessibilityLabel => $"{Label}. {Detail}";

    public override string ToString() => Label;
}

public sealed record OnboardingStoryChapterViewModel(string Label, string Title, string Body, string Detail)
{
    public string AccessibilityLabel => $"{Label}. {Title}. {Body} {Detail}";
}

public sealed record ContactProviderWritebackRoute(
    string Label,
    string Detail,
    string Status,
    string StatusText,
    string AuditDetail,
    bool CanWrite,
    StoredImapSmtpAccount? Account);

public sealed class ContactProviderWritebackAccountRouteViewModel
{
    public ContactProviderWritebackAccountRouteViewModel(StoredImapSmtpAccount account)
    {
        Account = account;
    }

    public StoredImapSmtpAccount Account { get; }

    public string Label => $"{Account.DisplayName} ({Account.EmailAddress})";

    public string Detail => $"Use {Account.DisplayName} as the provider address-book route.";

    public string AccessibilityLabel => $"{Label}. {Detail}";

    public override string ToString() => Label;
}

public sealed record ContactProviderFolderOptionViewModel(ContactProviderFolderOption Option)
{
    public string Mode => Option.Mode;

    public string Label => Option.Label;

    public string Detail => Option.Detail;

    public string? FolderId => Option.FolderId;

    public ProviderContactFolderSelection ToSelection() => Option.ToSelection();

    public bool Matches(ProviderContactFolderSelection? selection)
    {
        if (selection?.IsSpecificFolder == true)
        {
            return string.Equals(Mode, ProviderContactFolderSelection.SpecificFolderMode, StringComparison.Ordinal) &&
                string.Equals(FolderId, selection.FolderId, StringComparison.Ordinal);
        }

        return string.Equals(Mode, ProviderContactFolderSelection.AllFoldersMode, StringComparison.Ordinal);
    }

    public override string ToString() => Label;
}

public sealed partial class McpStatusViewModel : ViewModelBase
{
    public McpStatusViewModel(string state, string toolSurface, string transport)
    {
        this.state = state;
        this.toolSurface = toolSurface;
        this.transport = transport;
    }

    [ObservableProperty]
    private string state;

    [ObservableProperty]
    private string toolSurface;

    [ObservableProperty]
    private string transport;
}
