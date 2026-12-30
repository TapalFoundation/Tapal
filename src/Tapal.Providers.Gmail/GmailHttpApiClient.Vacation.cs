// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using Tapal.Core.Domain;
namespace Tapal.Providers.Gmail;

public interface IGmailVacationReplyClient
{
    Task<GmailVacationReplySettings> ReadVacationReplyAsync(GmailAccountSettings settings,
        string accessToken, CancellationToken cancellationToken);
    Task<GmailVacationReplySettings> WriteVacationReplyAsync(GmailAccountSettings settings,
        string accessToken, GmailVacationReplySettings requested, CancellationToken cancellationToken);
}
public sealed partial class GmailHttpApiClient : IGmailVacationReplyClient
{
    public async Task<GmailVacationReplySettings> ReadVacationReplyAsync(GmailAccountSettings settings,
        string accessToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var response = await SendJsonAsync<GmailVacationSettingsDto>(
            Request(HttpMethod.Get, "users/me/settings/vacation", accessToken), cancellationToken, GmailJsonMaximumSimpleBytes);
        return ReadVacationSettings(response);
    }
    public async Task<GmailVacationReplySettings> WriteVacationReplyAsync(GmailAccountSettings settings,
        string accessToken, GmailVacationReplySettings requested, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings); ArgumentNullException.ThrowIfNull(requested);
        if (!GmailVacationReplyPolicy.IsBoundedSettings(requested))
            throw new ArgumentException("The native vacation settings exceed their supported bounds.", nameof(requested));
        cancellationToken.ThrowIfCancellationRequested();
        _ = JsonTypeInfo<GmailVacationSettingsDto>(); // Original generated contract before mutation.
        var body = new GmailVacationSettingsDto(requested.IsEnabled, requested.Subject,
            requested.PlainTextBody, requested.HtmlBody, requested.ContactsOnly, requested.DomainOnly,
            requested.StartsAtUtc?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            requested.EndsAtUtc?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        var response = await SendJsonAsync<GmailVacationSettingsDto>(
            Request(HttpMethod.Put, "users/me/settings/vacation", accessToken, body), cancellationToken, GmailJsonMaximumSimpleBytes);
        return ReadVacationSettings(response);
    }
    private static GmailVacationReplySettings ReadVacationSettings(GmailVacationSettingsDto value)
    {
        if (value.EnableAutoReply is not { } enabled)
            throw new InvalidDataException("Gmail returned no explicit vacation enable setting.");
        var result = new GmailVacationReplySettings(enabled, value.ResponseSubject ?? string.Empty,
            value.ResponseBodyPlainText ?? string.Empty, value.ResponseBodyHtml ?? string.Empty,
            value.RestrictToContacts == true, value.RestrictToDomain == true,
            ReadVacationInstant(value.StartTime), ReadVacationInstant(value.EndTime));
        if (!GmailVacationReplyPolicy.IsBoundedSettings(result))
            throw new InvalidDataException("Gmail returned unsupported vacation settings.");
        return result;
    }
    private static DateTimeOffset? ReadVacationInstant(string? raw)
    {
        if (raw is null) return null;
        if (raw.Length is < 1 or > 20 || !long.TryParse(raw, NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var milliseconds))
            throw new InvalidDataException("Gmail returned an invalid vacation schedule.");
        try { return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds); }
        catch (ArgumentOutOfRangeException) { throw new InvalidDataException("Gmail returned an unsupported vacation schedule."); }
    }
    private sealed record GmailVacationSettingsDto(bool? EnableAutoReply, string? ResponseSubject,
        string? ResponseBodyPlainText, string? ResponseBodyHtml, bool? RestrictToContacts, bool? RestrictToDomain,
        string? StartTime, string? EndTime);
}
