using System.Net;
using System.Text.Json;
using Tapal.Core.Contracts;

namespace Tapal.Providers.Graph;

/// <summary>
/// Observes the tenant and user represented by one Microsoft Graph access token.
/// This is not an observation of the token's literal issuer or a saved account's local generation.
/// </summary>
public interface IGraphTenantUserObservationClient
{
    Task<GraphTenantUserObservation> ObserveTenantUserAsync(
        string accessToken,
        CancellationToken cancellationToken);
}

/// <summary>
/// Reads the pairwise OIDC subject from UserInfo using the exact Graph access
/// token that will authorize an action. UserInfo does not return a tenant ID;
/// callers must compare it with a saved consumer ID-token subject.
/// </summary>
public interface IGraphUserInfoSubjectObservationClient
{
    Task<GraphUserInfoSubjectObservation> ObserveUserInfoSubjectAsync(
        string accessToken,
        CancellationToken cancellationToken);
}

public enum GraphTenantUserObservationIssue
{
    None,
    EndpointUnavailable,
    AuthorizationUnavailable,
    ProviderUnavailable,
    InvalidResponse,
    TransportUnavailable
}

public sealed record GraphTenantUserObservation(
    string? TenantId,
    string? UserObjectId,
    GraphTenantUserObservationIssue Issue)
{
    public bool IsObserved => Issue == GraphTenantUserObservationIssue.None &&
                              TenantId is not null && UserObjectId is not null;
}

public sealed record GraphUserInfoSubjectObservation(
    string? PairwiseSubject,
    GraphTenantUserObservationIssue Issue)
{
    public bool IsObserved => Issue == GraphTenantUserObservationIssue.None &&
                              MicrosoftOAuthPrincipal.IsValidPairwiseSubject(PairwiseSubject);
}

public sealed partial class GraphHttpMailClient : IGraphTenantUserObservationClient,
    IGraphUserInfoSubjectObservationClient
{
    public async Task<GraphTenantUserObservation> ObserveTenantUserAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        try
        {
            var (userDocument, userIssue) = await ReadTenantUserDocumentAsync(
                "me?$select=id", accessToken, cancellationToken);
            if (userDocument is null)
                return Held(userIssue);

            string? userObjectId;
            using (userDocument)
            {
                userObjectId = CanonicalGuid(ReadUniqueString(userDocument.RootElement, "id"));
            }

            if (userObjectId is null)
                return Held(GraphTenantUserObservationIssue.InvalidResponse);

            // The very same token string must authorize both observations.
            var (organizationDocument, organizationIssue) = await ReadTenantUserDocumentAsync(
                "organization?$select=id", accessToken, cancellationToken);
            if (organizationDocument is null)
                return Held(organizationIssue);

            using (organizationDocument)
            {
                var organizations = ReadUniqueProperty(organizationDocument.RootElement, "value");
                if (!organizations.HasValue || organizations.Value.ValueKind != JsonValueKind.Array ||
                    organizations.Value.GetArrayLength() != 1 ||
                    ReadUniqueProperty(organizationDocument.RootElement, "@odata.nextLink").HasValue)
                    return Held(GraphTenantUserObservationIssue.InvalidResponse);

                var tenantId = CanonicalGuid(ReadUniqueString(organizations.Value[0], "id"));
                cancellationToken.ThrowIfCancellationRequested();
                return tenantId is null
                    ? Held(GraphTenantUserObservationIssue.InvalidResponse)
                    : new GraphTenantUserObservation(tenantId, userObjectId,
                        GraphTenantUserObservationIssue.None);
            }
        }
        catch (InvalidDataException)
        {
            return Held(GraphTenantUserObservationIssue.InvalidResponse);
        }
        catch (InvalidOperationException)
        {
            return Held(GraphTenantUserObservationIssue.TransportUnavailable);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Held(GraphTenantUserObservationIssue.TransportUnavailable);
        }
        catch (TimeoutException)
        {
            return Held(GraphTenantUserObservationIssue.TransportUnavailable);
        }
        catch (HttpRequestException)
        {
            return Held(GraphTenantUserObservationIssue.TransportUnavailable);
        }
        catch (IOException)
        {
            return Held(GraphTenantUserObservationIssue.TransportUnavailable);
        }
    }

    public async Task<GraphUserInfoSubjectObservation> ObserveUserInfoSubjectAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        try
        {
            // The rooted path stays on this Graph authority, outside /v1.0/.
            // Its bearer is the same immutable token passed to /me and the action.
            var (document, issue) = await ReadTenantUserDocumentAsync(
                "/oidc/userinfo", accessToken, cancellationToken);
            if (document is null)
                return new GraphUserInfoSubjectObservation(null, issue);

            using (document)
            {
                var subject = ReadUniqueString(document.RootElement, "sub");
                cancellationToken.ThrowIfCancellationRequested();
                return MicrosoftOAuthPrincipal.IsValidPairwiseSubject(subject)
                    ? new GraphUserInfoSubjectObservation(subject,
                        GraphTenantUserObservationIssue.None)
                    : new GraphUserInfoSubjectObservation(null,
                        GraphTenantUserObservationIssue.InvalidResponse);
            }
        }
        catch (InvalidDataException)
        {
            return new GraphUserInfoSubjectObservation(null,
                GraphTenantUserObservationIssue.InvalidResponse);
        }
        catch (InvalidOperationException)
        {
            return new GraphUserInfoSubjectObservation(null,
                GraphTenantUserObservationIssue.TransportUnavailable);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new GraphUserInfoSubjectObservation(null,
                GraphTenantUserObservationIssue.TransportUnavailable);
        }
        catch (TimeoutException)
        {
            return new GraphUserInfoSubjectObservation(null,
                GraphTenantUserObservationIssue.TransportUnavailable);
        }
        catch (HttpRequestException)
        {
            return new GraphUserInfoSubjectObservation(null,
                GraphTenantUserObservationIssue.TransportUnavailable);
        }
        catch (IOException)
        {
            return new GraphUserInfoSubjectObservation(null,
                GraphTenantUserObservationIssue.TransportUnavailable);
        }
    }

    private async Task<(JsonDocument? Document, GraphTenantUserObservationIssue Issue)>
        ReadTenantUserDocumentAsync(string path, string accessToken, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, path, accessToken);
        using var response = await SendGraphHeadersWithDeadlineAsync(
            request, GraphSmallBodyDeadline, cancellationToken);

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or
            HttpStatusCode.NotImplemented)
            return (null, GraphTenantUserObservationIssue.EndpointUnavailable);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return (null, GraphTenantUserObservationIssue.AuthorizationUnavailable);
        if (!response.IsSuccessStatusCode)
            return (null, GraphTenantUserObservationIssue.ProviderUnavailable);
        if (response.StatusCode != HttpStatusCode.OK)
            return (null, GraphTenantUserObservationIssue.InvalidResponse);

        return (await ReadBoundedGraphIdentityJsonAsync(response, cancellationToken),
            GraphTenantUserObservationIssue.None);
    }

    private static string? CanonicalGuid(string? value) =>
        Guid.TryParseExact(value, "D", out var parsed) && parsed != Guid.Empty
            ? parsed.ToString("D")
            : null;

    private static GraphTenantUserObservation Held(GraphTenantUserObservationIssue issue) =>
        new(null, null, issue);
}
