// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Net;
using System.Text.Json.Serialization;
using Tapal.Core.Domain;
namespace Tapal.Providers.Graph;

public interface IGraphAutomaticReplyClient
{
    Task<GraphAutomaticReplySettings> ReadAutomaticRepliesAsync(GraphAccountSettings settings, string accessToken, CancellationToken cancellationToken);
    Task<GraphAutomaticReplySettings> WriteAutomaticRepliesAsync(GraphAccountSettings settings, string accessToken,
        GraphAutomaticReplyUpdate update, CancellationToken cancellationToken);
}
public sealed partial class GraphHttpMailClient : IGraphAutomaticReplyClient
{
    public async Task<GraphAutomaticReplySettings> ReadAutomaticRepliesAsync(GraphAccountSettings settings,
        string accessToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var value = await SendJsonAsync<GraphAutomaticRepliesDto>(Request(HttpMethod.Get,
            "me/mailboxSettings/automaticRepliesSetting", accessToken), cancellationToken,
            maximumResponseBytes: GraphAutomaticReplyPolicy.MaximumResponseBytes, caseInsensitiveAllProperties: true, requiredSuccessStatus: HttpStatusCode.OK);
        return ReadAutomaticReplySettings(value);
    }
    public async Task<GraphAutomaticReplySettings> WriteAutomaticRepliesAsync(GraphAccountSettings settings,
        string accessToken, GraphAutomaticReplyUpdate update, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings); ArgumentNullException.ThrowIfNull(update);
        if (!GraphAutomaticReplyPolicy.IsSupportedUpdate(update, DateTimeOffset.UtcNow))
            throw new ArgumentException("The automatic-reply change is outside its reviewed bounds.", nameof(update));
        cancellationToken.ThrowIfCancellationRequested();
        _ = JsonTypeInfo<GraphMailboxAutomaticReplyUpdate>();
        var requested = update.Requested;
        var patch = new GraphAutomaticRepliesPatch(update.DisableOnly ? "disabled" : "scheduled",
            update.DisableOnly ? null : requested.Audience switch
            { GraphExternalReplyAudience.None => "none", GraphExternalReplyAudience.ContactsOnly => "contactsOnly", _ => "all" },
            update.ReplaceInternalMessage ? requested.InternalReplyMessage : null,
            update.ReplaceExternalMessage ? requested.ExternalReplyMessage : null,
            update.DisableOnly ? null : new GraphDateTimeTimeZone(requested.StartsAt!.DateTime, requested.StartsAt.TimeZone),
            update.DisableOnly ? null : new GraphDateTimeTimeZone(requested.EndsAt!.DateTime, requested.EndsAt.TimeZone));
        var returned = await SendJsonAsync<GraphMailboxAutomaticReplyResponse>(Request(HttpMethod.Patch,
            "me/mailboxSettings", accessToken, new GraphMailboxAutomaticReplyUpdate(patch)), cancellationToken,
            maximumResponseBytes: GraphAutomaticReplyPolicy.MaximumResponseBytes, caseInsensitiveAllProperties: true, requiredSuccessStatus: HttpStatusCode.OK);
        return ReadAutomaticReplySettings(returned.AutomaticRepliesSetting ??
            throw new InvalidDataException("Microsoft returned no automatic-reply settings after the update."));
    }
    private static GraphAutomaticReplySettings ReadAutomaticReplySettings(GraphAutomaticRepliesDto value)
    {
        if (!Enum.TryParse<GraphAutomaticReplyStatus>(value.Status, true, out var status) ||
            value.Status is null || !string.Equals(status.ToString(), value.Status, StringComparison.OrdinalIgnoreCase) ||
            !Enum.TryParse<GraphExternalReplyAudience>(value.ExternalAudience, true, out var audience) ||
            value.ExternalAudience is null || !string.Equals(audience.ToString(), value.ExternalAudience, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Microsoft returned an unknown or missing automatic-reply state or audience.");
        static GraphAutomaticReplyTime? Time(GraphDateTimeTimeZone? time) => time is null ? null :
            new(time.DateTime, time.TimeZone);
        var settings = new GraphAutomaticReplySettings(status, audience, value.InternalReplyMessage, value.ExternalReplyMessage,
            Time(value.ScheduledStartDateTime), Time(value.ScheduledEndDateTime));
        if (!GraphAutomaticReplyPolicy.IsBoundedSettings(settings))
            throw new InvalidDataException("Microsoft returned unsupported automatic-reply settings.");
        return settings;
    }
    private sealed record GraphAutomaticRepliesDto(string? Status, string? ExternalAudience, string? InternalReplyMessage,
        string? ExternalReplyMessage, GraphDateTimeTimeZone? ScheduledStartDateTime, GraphDateTimeTimeZone? ScheduledEndDateTime);
    private sealed record GraphMailboxAutomaticReplyResponse(GraphAutomaticRepliesDto? AutomaticRepliesSetting);
    private sealed record GraphMailboxAutomaticReplyUpdate(GraphAutomaticRepliesPatch AutomaticRepliesSetting);
    private sealed record GraphAutomaticRepliesPatch(string Status,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExternalAudience,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InternalReplyMessage,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExternalReplyMessage,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GraphDateTimeTimeZone? ScheduledStartDateTime,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GraphDateTimeTimeZone? ScheduledEndDateTime);
}
