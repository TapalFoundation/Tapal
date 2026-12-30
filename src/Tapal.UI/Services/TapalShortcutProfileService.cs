// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public enum ShortcutProfileKind
{
    TapalDefault = 0,
    AppleMail = 1,
    GmailWeb = 2,
    OutlookDesktop = 3,
    FastTriage = 4,
    MinimalSafe = 5
}

public enum CanonicalPreferenceScope
{
    DeviceLocal = 0,
    AccountScoped = 1,
    SendingIdentityScoped = 2,
    ProviderCapabilityScoped = 3,
    SessionTransient = 4
}

public sealed record ShortcutBindingDescriptor(
    string ActionId,
    string CommandLabel,
    string DefaultGesture,
    string ActiveGesture,
    string AccessibleEquivalentLabel,
    bool IsDestructiveOrSensitive,
    bool RequiresReviewBeforeExecute,
    string HelpGroup);

public sealed record ShortcutRemapPreviewResult(
    bool CanApply,
    string ActionId,
    string ProposedGesture,
    string? ConflictingActionId,
    string? ConflictingCommandLabel,
    string? RefusalReason);

public sealed record SettingsSearchMatch(
    string SectionId,
    string SectionTitle,
    string MatchReason,
    CanonicalPreferenceScope Scope);

/// <summary>
/// Manages 6 device-local named shortcut profiles, safe non-destructive key remapping with
/// conflict preview and review-bypass protection, Settings search/return state, and canonical
/// 5-scope preference classification (<c>H4-226..235</c>).
/// </summary>
public sealed class TapalShortcutProfileService
{
    private sealed record ActionSeed(
        string ActionId,
        string Label,
        string AccessibleEquivalent,
        bool IsSensitive,
        bool RequiresReview,
        string Group,
        Dictionary<ShortcutProfileKind, string> ProfileGestures);

    private static readonly ActionSeed[] Seeds =
    [
        new("mail.compose", "New Message", "Toolbar New Message button", false, false, "Compose", new()
        {
            [ShortcutProfileKind.TapalDefault] = "Ctrl+N",
            [ShortcutProfileKind.AppleMail] = "Cmd+N",
            [ShortcutProfileKind.GmailWeb] = "C",
            [ShortcutProfileKind.OutlookDesktop] = "Ctrl+N",
            [ShortcutProfileKind.FastTriage] = "N",
            [ShortcutProfileKind.MinimalSafe] = "Ctrl+N"
        }),
        new("mail.reply", "Reply", "Toolbar Reply button", false, false, "Mail", new()
        {
            [ShortcutProfileKind.TapalDefault] = "Ctrl+R",
            [ShortcutProfileKind.AppleMail] = "Cmd+R",
            [ShortcutProfileKind.GmailWeb] = "R",
            [ShortcutProfileKind.OutlookDesktop] = "Ctrl+R",
            [ShortcutProfileKind.FastTriage] = "R",
            [ShortcutProfileKind.MinimalSafe] = "Ctrl+R"
        }),
        new("mail.archive", "Archive Selected", "Toolbar Archive button", false, false, "Mail", new()
        {
            [ShortcutProfileKind.TapalDefault] = "Ctrl+Shift+A",
            [ShortcutProfileKind.AppleMail] = "Ctrl+Cmd+A",
            [ShortcutProfileKind.GmailWeb] = "E",
            [ShortcutProfileKind.OutlookDesktop] = "Backspace",
            [ShortcutProfileKind.FastTriage] = "E",
            [ShortcutProfileKind.MinimalSafe] = "Ctrl+Shift+A"
        }),
        new("shell.commands", "Open Command Palette", "Rail Commands button", false, false, "Navigation", new()
        {
            [ShortcutProfileKind.TapalDefault] = "Ctrl+K",
            [ShortcutProfileKind.AppleMail] = "Cmd+K",
            [ShortcutProfileKind.GmailWeb] = "/",
            [ShortcutProfileKind.OutlookDesktop] = "Alt+Q",
            [ShortcutProfileKind.FastTriage] = "Ctrl+K",
            [ShortcutProfileKind.MinimalSafe] = "Ctrl+K"
        }),
        new("mail.send", "Send Message (Review Gated)", "Composer Send button", true, true, "Protected Actions", new()
        {
            [ShortcutProfileKind.TapalDefault] = "Ctrl+Enter",
            [ShortcutProfileKind.AppleMail] = "Cmd+Shift+D",
            [ShortcutProfileKind.GmailWeb] = "Ctrl+Enter",
            [ShortcutProfileKind.OutlookDesktop] = "Ctrl+Enter",
            [ShortcutProfileKind.FastTriage] = "Ctrl+Enter",
            [ShortcutProfileKind.MinimalSafe] = "Ctrl+Enter"
        }),
        new("mail.delete", "Delete Selected (Confirm Gated)", "Toolbar Delete button", true, true, "Protected Actions", new()
        {
            [ShortcutProfileKind.TapalDefault] = "Delete",
            [ShortcutProfileKind.AppleMail] = "Backspace",
            [ShortcutProfileKind.GmailWeb] = "#",
            [ShortcutProfileKind.OutlookDesktop] = "Delete",
            [ShortcutProfileKind.FastTriage] = "Delete",
            [ShortcutProfileKind.MinimalSafe] = "Shift+Delete"
        }),
        new("mail.unsubscribe", "Unsubscribe (Review Gated)", "Reader Unsubscribe button", true, true, "Protected Actions", new()
        {
            [ShortcutProfileKind.TapalDefault] = "Ctrl+Shift+U",
            [ShortcutProfileKind.AppleMail] = "Cmd+Shift+U",
            [ShortcutProfileKind.GmailWeb] = "Ctrl+Shift+U",
            [ShortcutProfileKind.OutlookDesktop] = "Ctrl+Shift+U",
            [ShortcutProfileKind.FastTriage] = "Ctrl+Shift+U",
            [ShortcutProfileKind.MinimalSafe] = "Ctrl+Shift+U"
        }),
        new("mail.export", "Export Original EML (Review Gated)", "Reader Export EML button", true, true, "Protected Actions", new()
        {
            [ShortcutProfileKind.TapalDefault] = "Ctrl+Shift+E",
            [ShortcutProfileKind.AppleMail] = "Cmd+Shift+E",
            [ShortcutProfileKind.GmailWeb] = "Ctrl+Shift+E",
            [ShortcutProfileKind.OutlookDesktop] = "Ctrl+Shift+E",
            [ShortcutProfileKind.FastTriage] = "Ctrl+Shift+E",
            [ShortcutProfileKind.MinimalSafe] = "Ctrl+Shift+E"
        })
    ];

    private static readonly (string Id, string Title, string Keywords, CanonicalPreferenceScope Scope)[] SettingsIndex =
    [
        ("appearance", "Appearance & High Contrast", "theme dark light glass high contrast reduced motion density", CanonicalPreferenceScope.DeviceLocal),
        ("shortcuts", "Keyboard Shortcuts", "shortcut keymap profile remap conflict accessible", CanonicalPreferenceScope.DeviceLocal),
        ("notifications", "Sounds & Focus Notifications", "sound focus quiet hours category alert badge", CanonicalPreferenceScope.AccountScoped),
        ("rail", "Context Rail Layout", "rail pin reorder hide collapse restore module", CanonicalPreferenceScope.DeviceLocal),
        ("sender", "Sender & Read Receipts", "signature alias undo send read receipt cc bcc", CanonicalPreferenceScope.SendingIdentityScoped),
        ("routing", "Provider Capabilities & Network", "provider route tls proxy capability imap gmail graph", CanonicalPreferenceScope.ProviderCapabilityScoped)
    ];

    private readonly Dictionary<string, string> _customOverrides = new(StringComparer.Ordinal);
    private ShortcutProfileKind _activeProfile = ShortcutProfileKind.TapalDefault;
    private string? _lastSettingsReturnOrigin;

    public ShortcutProfileKind ActiveProfile => _activeProfile;
    public CanonicalPreferenceScope PolicyScope => CanonicalPreferenceScope.DeviceLocal;
    public string? LastSettingsReturnOrigin => _lastSettingsReturnOrigin;

    public void SelectProfile(ShortcutProfileKind profile)
    {
        if (!Enum.IsDefined(profile))
        {
            throw new ArgumentOutOfRangeException(nameof(profile));
        }

        _activeProfile = profile;
        _customOverrides.Clear();
    }

    public void ResetToActiveProfileDefaults() => _customOverrides.Clear();

    public IReadOnlyList<ShortcutBindingDescriptor> GetBindings() =>
        Seeds.Select(s =>
        {
            var def = s.ProfileGestures[_activeProfile];
            var active = _customOverrides.TryGetValue(s.ActionId, out var custom) ? custom : def;
            return new ShortcutBindingDescriptor(
                s.ActionId,
                s.Label,
                def,
                active,
                s.AccessibleEquivalent,
                s.IsSensitive,
                s.RequiresReview,
                s.Group);
        }).ToArray();

    public ShortcutRemapPreviewResult PreviewRemap(string actionId, string proposedGesture)
    {
        if (string.IsNullOrWhiteSpace(actionId) || string.IsNullOrWhiteSpace(proposedGesture))
        {
            return new(false, actionId ?? string.Empty, proposedGesture ?? string.Empty, null, null,
                "Action ID and gesture are required.");
        }

        var trimmedGesture = proposedGesture.Trim();
        var seed = Seeds.FirstOrDefault(s => string.Equals(s.ActionId, actionId, StringComparison.Ordinal));
        if (seed is null)
        {
            return new(false, actionId, trimmedGesture, null, null, "Unknown action ID.");
        }

        if (seed.IsSensitive || seed.RequiresReview)
        {
            return new(false, actionId, trimmedGesture, null, null,
                "Sensitive or review-gated commands (send, delete, unsubscribe, export) cannot be remapped to bypass confirmation.");
        }

        var existing = GetBindings().FirstOrDefault(b =>
            !string.Equals(b.ActionId, actionId, StringComparison.Ordinal) &&
            string.Equals(b.ActiveGesture, trimmedGesture, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return new(false, actionId, trimmedGesture, existing.ActionId, existing.CommandLabel,
                $"Conflicts with '{existing.CommandLabel}' ({existing.ActionId}).");
        }

        return new(true, actionId, trimmedGesture, null, null, null);
    }

    public ShortcutRemapPreviewResult TryApplyRemap(string actionId, string proposedGesture)
    {
        var preview = PreviewRemap(actionId, proposedGesture);
        if (preview.CanApply)
        {
            _customOverrides[actionId] = preview.ProposedGesture;
        }
        return preview;
    }

    public IReadOnlyList<SettingsSearchMatch> SearchSettingsSections(string? query)
    {
        var normalized = (query ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normalized))
        {
            return SettingsIndex.Select(s => new SettingsSearchMatch(s.Id, s.Title, "All settings", s.Scope)).ToArray();
        }

        return SettingsIndex
            .Where(s => s.Title.Contains(normalized, StringComparison.OrdinalIgnoreCase)
                        || s.Keywords.Contains(normalized, StringComparison.OrdinalIgnoreCase)
                        || s.Id.Contains(normalized, StringComparison.OrdinalIgnoreCase))
            .Select(s => new SettingsSearchMatch(s.Id, s.Title, $"Matched '{normalized}'", s.Scope))
            .ToArray();
    }

    public void RecordSettingsReturnOrigin(string? originRoute)
    {
        _lastSettingsReturnOrigin = string.IsNullOrWhiteSpace(originRoute) ? null : originRoute.Trim();
    }

    public string ConsumeSettingsReturnRoute(string fallbackRoute = "mail") =>
        _lastSettingsReturnOrigin ?? fallbackRoute;
}
