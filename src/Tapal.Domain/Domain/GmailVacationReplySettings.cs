// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
namespace Tapal.Core.Domain;

/// <summary>Provider settings data, not a delivery receipt or permission.</summary>
public sealed record GmailVacationReplySettings(bool IsEnabled, string Subject, string PlainTextBody,
    string HtmlBody, bool ContactsOnly, bool DomainOnly, DateTimeOffset? StartsAtUtc, DateTimeOffset? EndsAtUtc)
{
    public bool HasHtmlBody => HtmlBody.Length != 0;
}
public enum GmailVacationReplyInputIssue
{ None, TextLimit, InvalidText, EmptyReply, ExplicitOffsetRequired, InvalidWindow, MillisecondPrecisionRequired }
public sealed record GmailVacationReplyPlan(string Subject, string PlainTextBody, DateTimeOffset StartsAt, DateTimeOffset EndsAt)
{
    public GmailVacationReplySettings ToProviderSettings() => new(true, Subject, PlainTextBody,
        string.Empty, true, false, StartsAt.ToUniversalTime(), EndsAt.ToUniversalTime());
}
public static class GmailVacationReplyPolicy
{
    // Optional permission only; never part of baseline requested account scopes.
    public const string SettingsScope = "https://www.googleapis.com/auth/gmail.settings.basic";
    public const int MaximumSubjectCharacters = 1024;
    public const int MaximumBodyCharacters = 32_768;
    public const int MaximumCombinedUtf8Bytes = 65_536;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    public static bool TryCaptureScheduled(string? subject, string? body, string? start, string? end,
        DateTimeOffset now, out GmailVacationReplyPlan? plan, out GmailVacationReplyInputIssue issue)
    {
        plan = null;
        if (!IsBoundedText(subject, body, string.Empty, out issue)) return false;
        if (string.IsNullOrWhiteSpace(subject) && string.IsNullOrWhiteSpace(body)) { issue = GmailVacationReplyInputIssue.EmptyReply; return false; }
        if (!VacationReplyWindow.TryReadExplicitOffset(start, out var from) || !VacationReplyWindow.TryReadExplicitOffset(end, out var through))
        { issue = GmailVacationReplyInputIssue.ExplicitOffsetRequired; return false; }
        if (from >= through) { issue = GmailVacationReplyInputIssue.InvalidWindow; return false; }
        if (from.Ticks % TimeSpan.TicksPerMillisecond != 0 || through.Ticks % TimeSpan.TicksPerMillisecond != 0)
        { issue = GmailVacationReplyInputIssue.MillisecondPrecisionRequired; return false; }
        var captured = new GmailVacationReplyPlan(subject!, body!, from, through);
        if (!IsSupportedScheduled(captured.ToProviderSettings(), now))
        { issue = GmailVacationReplyInputIssue.InvalidWindow; return false; }
        plan = captured; issue = GmailVacationReplyInputIssue.None; return true;
    }
    public static bool IsSupportedScheduled(GmailVacationReplySettings settings, DateTimeOffset now) =>
        IsBoundedSettings(settings) && settings.IsEnabled && settings.ContactsOnly && !settings.DomainOnly &&
        !settings.HasHtmlBody && (!string.IsNullOrWhiteSpace(settings.Subject) || !string.IsNullOrWhiteSpace(settings.PlainTextBody)) &&
        settings.StartsAtUtc is not null && settings.EndsAtUtc is not null && settings.EndsAtUtc > now;
    public static bool IsBoundedSettings(GmailVacationReplySettings settings) =>
        IsBoundedText(settings.Subject, settings.PlainTextBody, settings.HtmlBody, out _) &&
        (settings.StartsAtUtc is null || settings.EndsAtUtc is null || settings.StartsAtUtc < settings.EndsAtUtc) &&
        (settings.StartsAtUtc is null || settings.StartsAtUtc.Value.Ticks % TimeSpan.TicksPerMillisecond == 0) &&
        (settings.EndsAtUtc is null || settings.EndsAtUtc.Value.Ticks % TimeSpan.TicksPerMillisecond == 0);
    private static bool IsBoundedText(string? subject, string? body, string? html, out GmailVacationReplyInputIssue issue)
    {
        issue = GmailVacationReplyInputIssue.TextLimit;
        if (subject is null || body is null || html is null || subject.Length > MaximumSubjectCharacters ||
            body.Length > MaximumBodyCharacters || html.Length > MaximumBodyCharacters) return false;
        try
        {
            if (checked(StrictUtf8.GetByteCount(subject) + StrictUtf8.GetByteCount(body) + StrictUtf8.GetByteCount(html)) >
                MaximumCombinedUtf8Bytes) return false;
        }
        catch (EncoderFallbackException) { issue = GmailVacationReplyInputIssue.InvalidText; return false; }
        issue = GmailVacationReplyInputIssue.None; return true;
    }
}
