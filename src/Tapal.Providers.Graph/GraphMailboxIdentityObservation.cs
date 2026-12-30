using System.Net;
using System.Text.Json;

namespace Tapal.Providers.Graph;

// Observation is not proof that this is the principal previously stored under a local account ID.
public interface IGraphMailboxIdentityObservationClient
{
    Task<GraphMailboxIdentityObservation> ObserveCurrentMailboxIdentityAsync(
        string accessToken,
        CancellationToken cancellationToken);
}

public enum GraphMailboxIdentityObservationOutcome
{
    Observed,
    Unsupported,
    Uncertain
}

public enum GraphMailboxIdentityObservationIssue
{
    None,
    EndpointUnavailable,
    AuthorizationUnavailable,
    ProviderUnavailable,
    ResponseTooLarge,
    MalformedResponse,
    MissingIdentity,
    TransportFailure
}

public sealed record GraphMailboxIdentityObservation(
    GraphMailboxIdentityObservationOutcome Outcome,
    string? ProviderUserId,
    string? Mail,
    string? UserPrincipalName,
    GraphMailboxIdentityObservationIssue Issue);

public sealed partial class GraphHttpMailClient : IGraphMailboxIdentityObservationClient
{
    private const int MaxMailboxIdentityResponseBytes = 16 * 1024;

    public async Task<GraphMailboxIdentityObservation> ObserveCurrentMailboxIdentityAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        try
        {
            using var request = Request(HttpMethod.Get, "me?$select=id,mail,userPrincipalName", accessToken);
            using var response = await SendGraphHeadersWithDeadlineAsync(
                request, GraphSmallBodyDeadline, cancellationToken);

            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
            {
                return Unresolved(GraphMailboxIdentityObservationOutcome.Unsupported,
                    GraphMailboxIdentityObservationIssue.EndpointUnavailable);
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return Unresolved(GraphMailboxIdentityObservationOutcome.Uncertain,
                    GraphMailboxIdentityObservationIssue.AuthorizationUnavailable);
            }

            if (!response.IsSuccessStatusCode)
            {
                return Unresolved(GraphMailboxIdentityObservationOutcome.Uncertain,
                    GraphMailboxIdentityObservationIssue.ProviderUnavailable);
            }

            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentRange is not null ||
                response.Content.Headers.ContentLength is < 0 ||
                response.Content.Headers.ContentEncoding.Any(value =>
                    !string.Equals(value, "identity", StringComparison.OrdinalIgnoreCase)))
            {
                return Unresolved(GraphMailboxIdentityObservationOutcome.Uncertain,
                    GraphMailboxIdentityObservationIssue.MalformedResponse);
            }

            if (response.Content.Headers.ContentLength > MaxMailboxIdentityResponseBytes)
            {
                return Unresolved(GraphMailboxIdentityObservationOutcome.Uncertain,
                    GraphMailboxIdentityObservationIssue.ResponseTooLarge);
            }

            var bytes = new byte[MaxMailboxIdentityResponseBytes + 1];
            var count = 0;
            using (var bodyDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                bodyDeadline.CancelAfter(GraphSmallBodyDeadline);
                await using var stream = await response.Content.ReadAsStreamAsync(bodyDeadline.Token);
                while (count < bytes.Length)
                {
                    var read = await stream.ReadAsync(bytes.AsMemory(count), bodyDeadline.Token);
                    if (read == 0)
                    {
                        break;
                    }

                    count += read;
                }

                bodyDeadline.Token.ThrowIfCancellationRequested();
            }

            if (count > MaxMailboxIdentityResponseBytes)
            {
                return Unresolved(GraphMailboxIdentityObservationOutcome.Uncertain,
                    GraphMailboxIdentityObservationIssue.ResponseTooLarge);
            }

            if (response.Content.Headers.ContentLength is long declaredLength && declaredLength != count)
            {
                return Unresolved(GraphMailboxIdentityObservationOutcome.Uncertain,
                    GraphMailboxIdentityObservationIssue.MalformedResponse);
            }

            try
            {
                using var document = JsonDocument.Parse(
                    bytes.AsMemory(0, count),
                    new JsonDocumentOptions { MaxDepth = 8 });
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return Unresolved(GraphMailboxIdentityObservationOutcome.Uncertain,
                        GraphMailboxIdentityObservationIssue.MalformedResponse);
                }

                string? providerUserId = null;
                string? mail = null;
                string? userPrincipalName = null;
                var idCount = 0;
                var mailCount = 0;
                var upnCount = 0;
                var upnTypeValid = true;
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (property.NameEquals("id"))
                    {
                        idCount++;
                        if (property.Value.ValueKind == JsonValueKind.String)
                        {
                            providerUserId = property.Value.GetString();
                        }
                    }
                    else if (property.NameEquals("mail"))
                    {
                        mailCount++;
                        if (property.Value.ValueKind == JsonValueKind.String)
                        {
                            mail = property.Value.GetString();
                        }
                    }
                    else if (property.NameEquals("userPrincipalName"))
                    {
                        upnCount++;
                        if (property.Value.ValueKind == JsonValueKind.String)
                        {
                            userPrincipalName = property.Value.GetString();
                        }
                        else if (property.Value.ValueKind != JsonValueKind.Null)
                        {
                            upnTypeValid = false;
                        }
                    }
                }

                // A directory principal can have a UPN different from its mailbox address.
                // Return both exact values and leave comparison policy to a future recovery flow.
                return idCount == 1 && IsBoundedOpaqueId(providerUserId) &&
                       mailCount == 1 && IsBoundedMailboxAddress(mail) &&
                       upnCount <= 1 && upnTypeValid &&
                       (userPrincipalName is null || IsBoundedPrincipalName(userPrincipalName))
                    ? new GraphMailboxIdentityObservation(
                        GraphMailboxIdentityObservationOutcome.Observed,
                        providerUserId,
                        mail,
                        userPrincipalName,
                        GraphMailboxIdentityObservationIssue.None)
                    : Unresolved(GraphMailboxIdentityObservationOutcome.Uncertain,
                        GraphMailboxIdentityObservationIssue.MissingIdentity);
            }
            catch (JsonException)
            {
                return Unresolved(GraphMailboxIdentityObservationOutcome.Uncertain,
                    GraphMailboxIdentityObservationIssue.MalformedResponse);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unresolved(GraphMailboxIdentityObservationOutcome.Uncertain,
                GraphMailboxIdentityObservationIssue.TransportFailure);
        }
        catch (InvalidOperationException)
        {
            return Unresolved(GraphMailboxIdentityObservationOutcome.Uncertain,
                GraphMailboxIdentityObservationIssue.TransportFailure);
        }
        catch (TimeoutException)
        {
            return Unresolved(GraphMailboxIdentityObservationOutcome.Uncertain,
                GraphMailboxIdentityObservationIssue.TransportFailure);
        }
        catch (HttpRequestException)
        {
            return Unresolved(GraphMailboxIdentityObservationOutcome.Uncertain,
                GraphMailboxIdentityObservationIssue.TransportFailure);
        }
        catch (IOException)
        {
            return Unresolved(GraphMailboxIdentityObservationOutcome.Uncertain,
                GraphMailboxIdentityObservationIssue.TransportFailure);
        }
    }

    private static GraphMailboxIdentityObservation Unresolved(
        GraphMailboxIdentityObservationOutcome outcome,
        GraphMailboxIdentityObservationIssue issue) =>
        new(outcome, null, null, null, issue);

    private static bool IsBoundedOpaqueId(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= 256 &&
        !value.Any(char.IsWhiteSpace) && !value.Any(char.IsControl);

    private static bool IsBoundedMailboxAddress(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 320)
        {
            return false;
        }

        var at = value.IndexOf('@');
        return at > 0 && at == value.LastIndexOf('@') && at < value.Length - 1 &&
               !value.Any(char.IsWhiteSpace) && !value.Any(char.IsControl);
    }

    private static bool IsBoundedPrincipalName(string value) =>
        value.Length > 0 && value.Length <= 320 &&
        !value.Any(char.IsWhiteSpace) && !value.Any(char.IsControl);
}
