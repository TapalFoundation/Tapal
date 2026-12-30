// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Net;
using System.Text;
namespace Tapal.Core.Domain;

public enum GraphAutomaticReplyStatus { Disabled, AlwaysEnabled, Scheduled }
public enum GraphExternalReplyAudience { None, ContactsOnly, All }

/// <summary>Preserves the provider's lexical time and zone; an unknown zone is never guessed as UTC.</summary>
public sealed record GraphAutomaticReplyTime(string DateTime, string TimeZone)
{
    private static readonly string[] Formats = ["yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"];
    public bool HasValidLocalDateTime => System.DateTime.TryParseExact(DateTime, Formats,
        CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    public bool TryReadUtc(out DateTimeOffset instant)
    {
        instant = default;
        if (!string.Equals(TimeZone, "UTC", StringComparison.OrdinalIgnoreCase) ||
            !System.DateTime.TryParseExact(DateTime, Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
            return false;
        instant = new DateTimeOffset(System.DateTime.SpecifyKind(value, DateTimeKind.Utc)); return true;
    }
    public static GraphAutomaticReplyTime FromUtc(DateTimeOffset value) =>
        new(value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture), "UTC");
}

/// <summary>Configuration data only. Missing messages and times remain unknown, not empty/default.</summary>
public sealed record GraphAutomaticReplySettings(GraphAutomaticReplyStatus Status, GraphExternalReplyAudience Audience,
    string? InternalReplyMessage, string? ExternalReplyMessage, GraphAutomaticReplyTime? StartsAt,
    GraphAutomaticReplyTime? EndsAt);

/// <summary>Only explicitly selected message replacements are sent; disable changes status alone.</summary>
public sealed record GraphAutomaticReplyUpdate(GraphAutomaticReplySettings Requested,
    bool ReplaceInternalMessage, bool ReplaceExternalMessage, bool DisableOnly);

public sealed record GraphAutomaticReplyPlan(VacationReplyWindow Window, GraphExternalReplyAudience Audience,
    string? NewInternalHtml, string? NewExternalHtml, bool ReplaceInternalMessage, bool ReplaceExternalMessage)
{
    public GraphAutomaticReplyUpdate ApplyTo(GraphAutomaticReplySettings observed) => new(
        new(GraphAutomaticReplyStatus.Scheduled, Audience,
            ReplaceInternalMessage ? NewInternalHtml : observed.InternalReplyMessage,
            ReplaceExternalMessage ? NewExternalHtml : observed.ExternalReplyMessage,
            GraphAutomaticReplyTime.FromUtc(Window.StartsAt), GraphAutomaticReplyTime.FromUtc(Window.EndsAt)),
        ReplaceInternalMessage, ReplaceExternalMessage, false);
}

public static class GraphAutomaticReplyPolicy
{
    public const string ReadScope = "MailboxSettings.Read";
    public const string WriteScope = "MailboxSettings.ReadWrite";
    public const int MaximumMessageCharacters = 32_768;
    public const int MaximumCombinedUtf8Bytes = 65_536;
    // Two bounded messages + bounded UTC/zone framing fit below this original-reader cap.
    public const int MaximumResponseBytes = 512 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool TryCaptureScheduled(string? internalText, string? externalText,
        bool replaceInternal, bool replaceExternal, GraphExternalReplyAudience? audience,
        string? startUtc, string? endUtc, DateTimeOffset now, out GraphAutomaticReplyPlan? plan)
    {
        plan = null;
        if (audience is null || !Enum.IsDefined(audience.Value) ||
            !VacationReplyWindow.TryCaptureUtc(startUtc, endUtc, now, out var window) ||
            !IsBoundedMessages(internalText, externalText) ||
            replaceInternal && string.IsNullOrWhiteSpace(internalText) ||
            replaceExternal && string.IsNullOrWhiteSpace(externalText)) return false;
        // This is encoding entered plain text, not rendering/sanitizing provider HTML.
        string? Encode(string? text) => WebUtility.HtmlEncode(text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal).Replace("\n", "<br>", StringComparison.Ordinal);
        var inner = replaceInternal ? Encode(internalText) : null;
        var outer = replaceExternal ? Encode(externalText) : null;
        if (!IsBoundedMessages(inner, outer)) return false;
        plan = new(window, audience.Value, inner, outer, replaceInternal, replaceExternal); return true;
    }
    public static bool IsBoundedSettings(GraphAutomaticReplySettings value) =>
        Enum.IsDefined(value.Status) && Enum.IsDefined(value.Audience) &&
        IsBoundedMessages(value.InternalReplyMessage, value.ExternalReplyMessage) &&
        BoundedTime(value.StartsAt) && BoundedTime(value.EndsAt);
    public static bool IsSupportedUpdate(GraphAutomaticReplyUpdate update, DateTimeOffset now)
    {
        var value = update.Requested;
        if (!IsBoundedSettings(value)) return false;
        if (update.DisableOnly) return value.Status == GraphAutomaticReplyStatus.Disabled &&
            !update.ReplaceInternalMessage && !update.ReplaceExternalMessage;
        return value.Status == GraphAutomaticReplyStatus.Scheduled && value.StartsAt is not null && value.EndsAt is not null &&
            value.StartsAt.TryReadUtc(out var from) && value.EndsAt.TryReadUtc(out var through) && from < through && through > now &&
            (!update.ReplaceInternalMessage || !string.IsNullOrWhiteSpace(value.InternalReplyMessage)) &&
            (!update.ReplaceExternalMessage || !string.IsNullOrWhiteSpace(value.ExternalReplyMessage));
    }
    public static bool MatchesUpdate(GraphAutomaticReplySettings actual, GraphAutomaticReplyUpdate update)
    {
        var expected = update.Requested;
        if (actual.Status != expected.Status) return false;
        if (update.DisableOnly) return actual.Status == GraphAutomaticReplyStatus.Disabled;
        return actual.Audience == expected.Audience && SameTime(actual.StartsAt, expected.StartsAt) && SameTime(actual.EndsAt, expected.EndsAt) &&
            (!update.ReplaceInternalMessage || actual.InternalReplyMessage == expected.InternalReplyMessage) &&
            (!update.ReplaceExternalMessage || actual.ExternalReplyMessage == expected.ExternalReplyMessage);
    }
    public static bool SameTime(GraphAutomaticReplyTime? left, GraphAutomaticReplyTime? right) =>
        left == right || left is not null && right is not null && left.TryReadUtc(out var a) && right.TryReadUtc(out var b) && a == b;
    private static bool BoundedTime(GraphAutomaticReplyTime? value) => value is null ||
        value.DateTime is { Length: > 0 and <= 64 } && value.TimeZone is { Length: > 0 and <= 128 } && value.HasValidLocalDateTime &&
        !value.DateTime.Any(char.IsControl) && !value.TimeZone.Any(char.IsControl);
    private static bool IsBoundedMessages(string? first, string? second)
    {
        if (first?.Length > MaximumMessageCharacters || second?.Length > MaximumMessageCharacters) return false;
        try { return checked(StrictUtf8.GetByteCount(first ?? "") + StrictUtf8.GetByteCount(second ?? "")) <= MaximumCombinedUtf8Bytes; }
        catch (EncoderFallbackException) { return false; }
    }
}
