using System.Net;

namespace Tapal.Providers.Graph;

/// <summary>
/// An exact Graph response observation, not browser-launch authority. The UI
/// must still bind the same token to the saved Microsoft principal and current
/// account owner, re-observe the selected original MIME, and recheck all of that
/// after explicit review and immediately before an OS browser handoff.
/// </summary>
public sealed record GraphSelectedMessageWebRoute(string ProviderMessageId, string WebLink);

/// <summary>
/// The caller must use the Tapal-owned production transport or explicitly
/// trust the injected client and API root. Response metadata cannot establish
/// network authority for an arbitrary injected handler.
/// </summary>
public interface IGraphSelectedMessageWebRouteClient
{
    Task<GraphSelectedMessageWebRoute?> ObserveSelectedMessageWebRouteAsync(
        string accessToken, string providerMessageId, CancellationToken cancellationToken);
}

public sealed partial class GraphHttpMailClient : IGraphSelectedMessageWebRouteClient
{
    private const int MaxSelectedWebRouteResponseBytes = 16 * 1024;
    private const string OutlookWebRoutePrefix = "https://outlook.office365.com/owa/?";

    // The message ID is never used to synthesize a browser URL. The only URL
    // offered for later review must come from Graph's exact-message response.
    public async Task<GraphSelectedMessageWebRoute?> ObserveSelectedMessageWebRouteAsync(
        string accessToken, string providerMessageId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        if (string.IsNullOrWhiteSpace(providerMessageId) || providerMessageId.Length > 4096 ||
            providerMessageId.Any(static character => char.IsControl(character) ||
                char.IsWhiteSpace(character)))
            return null;

        using var request = Request(HttpMethod.Get,
            $"me/messages/{Uri.EscapeDataString(providerMessageId)}?$select=id,webLink",
            accessToken);
        using var response = await SendGraphHeadersWithDeadlineAsync(
            request, GraphSmallBodyDeadline, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken, messageRequired: true);
        // Get message documents exactly 200 with one message resource. Do not
        // parse or retain a route from a different successful response shape.
        if (response.StatusCode != HttpStatusCode.OK) return null;
        var metadata = await ReadBoundedGraphJsonAsync(response,
            JsonTypeInfo<GraphSelectedWebRouteDto>(), MaxSelectedWebRouteResponseBytes,
            cancellationToken, caseInsensitiveAllProperties: true);

        if (!string.Equals(metadata.Id, providerMessageId, StringComparison.Ordinal) ||
            !AdmitBusinessOutlookWebLink(metadata.WebLink, providerMessageId))
            return null;
        return new GraphSelectedMessageWebRoute(providerMessageId, metadata.WebLink!);
    }

    private static bool AdmitBusinessOutlookWebLink(string? value, string providerMessageId)
    {
        // Microsoft documents this Outlook-on-the-web shape for Graph webLink.
        // Other hosts, sovereign clouds and future provider variants remain held;
        // a caller must separately hold personal accounts even if their link
        // happens to share this shape. A query
        // allowlist prevents tokens or other credentials entering the OS URL.
        if (value is null || value.Length > 8192 ||
            !value.StartsWith(OutlookWebRoutePrefix, StringComparison.Ordinal) ||
            value.Any(static character => char.IsControl(character) ||
                char.IsWhiteSpace(character) || character == '\\' || character == '#') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.IdnHost != "outlook.office365.com" ||
            uri.Port != 443 || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.Fragment.Length != 0 || uri.AbsolutePath != "/owa/")
            return false;

        var itemIdSeen = false;
        var exvsurlSeen = false;
        var viewmodelSeen = false;
        var ispopoutSeen = false;
        var query = value[OutlookWebRoutePrefix.Length..];
        foreach (var field in query.Split('&'))
        {
            var equals = field.IndexOf('=');
            if (equals <= 0 || equals == field.Length - 1)
                return false;
            var name = field[..equals];
            var encoded = field[(equals + 1)..];
            switch (name)
            {
                case "ItemID" when !itemIdSeen:
                    if (!string.Equals(Uri.UnescapeDataString(encoded), providerMessageId,
                            StringComparison.Ordinal)) return false;
                    itemIdSeen = true;
                    break;
                case "exvsurl" when !exvsurlSeen:
                    if (encoded != "1") return false;
                    exvsurlSeen = true;
                    break;
                case "viewmodel" when !viewmodelSeen:
                    if (encoded != "ReadMessageItem") return false;
                    viewmodelSeen = true;
                    break;
                case "ispopout" when !ispopoutSeen:
                    // This optional display flag is documented, but no future
                    // caller is allowed to append or mutate it on this receipt.
                    if (encoded is not ("0" or "1")) return false;
                    ispopoutSeen = true;
                    break;
                default:
                    return false;
            }
        }
        return itemIdSeen && exvsurlSeen && viewmodelSeen;
    }

    private sealed record GraphSelectedWebRouteDto(string? Id, string? WebLink);
}
