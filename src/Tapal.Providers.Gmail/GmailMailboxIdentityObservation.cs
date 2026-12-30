using System.Net;
using System.Text.Json;

namespace Tapal.Providers.Gmail;

// Observation is not proof that this is the mailbox previously stored under a local account ID.
public interface IGmailMailboxIdentityObservationClient
{
    Task<GmailMailboxIdentityObservation> ObserveCurrentMailboxIdentityAsync(
        string accessToken,
        CancellationToken cancellationToken);
}

public enum GmailMailboxIdentityObservationOutcome
{
    Observed,
    Unsupported,
    Uncertain
}

public enum GmailMailboxIdentityObservationIssue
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

public sealed record GmailMailboxIdentityObservation(
    GmailMailboxIdentityObservationOutcome Outcome,
    string? EmailAddress,
    GmailMailboxIdentityObservationIssue Issue);

public sealed partial class GmailHttpApiClient : IGmailMailboxIdentityObservationClient
{
    private const int MaxMailboxIdentityResponseBytes = 16 * 1024;

    public async Task<GmailMailboxIdentityObservation> ObserveCurrentMailboxIdentityAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        try
        {
            using var request = Request(HttpMethod.Get, "users/me/profile", accessToken);
            using var response = await SendGmailSmallHeadersWithDeadlineAsync(request, cancellationToken);

            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
            {
                return Unresolved(GmailMailboxIdentityObservationOutcome.Unsupported,
                    GmailMailboxIdentityObservationIssue.EndpointUnavailable);
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return Unresolved(GmailMailboxIdentityObservationOutcome.Uncertain,
                    GmailMailboxIdentityObservationIssue.AuthorizationUnavailable);
            }

            if (!response.IsSuccessStatusCode)
            {
                return Unresolved(GmailMailboxIdentityObservationOutcome.Uncertain,
                    GmailMailboxIdentityObservationIssue.ProviderUnavailable);
            }

            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentRange is not null ||
                response.Content.Headers.ContentLength is < 0 ||
                response.Content.Headers.ContentEncoding.Any(value =>
                    !string.Equals(value, "identity", StringComparison.OrdinalIgnoreCase)))
            {
                return Unresolved(GmailMailboxIdentityObservationOutcome.Uncertain,
                    GmailMailboxIdentityObservationIssue.MalformedResponse);
            }

            if (response.Content.Headers.ContentLength > MaxMailboxIdentityResponseBytes)
            {
                return Unresolved(GmailMailboxIdentityObservationOutcome.Uncertain,
                    GmailMailboxIdentityObservationIssue.ResponseTooLarge);
            }

            var bytes = new byte[MaxMailboxIdentityResponseBytes + 1];
            var count = 0;
            using (var bodyDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                bodyDeadline.CancelAfter(TimeSpan.FromMinutes(2));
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
                return Unresolved(GmailMailboxIdentityObservationOutcome.Uncertain,
                    GmailMailboxIdentityObservationIssue.ResponseTooLarge);
            }

            if (response.Content.Headers.ContentLength is long declaredLength && declaredLength != count)
            {
                return Unresolved(GmailMailboxIdentityObservationOutcome.Uncertain,
                    GmailMailboxIdentityObservationIssue.MalformedResponse);
            }

            try
            {
                using var document = JsonDocument.Parse(
                    bytes.AsMemory(0, count),
                    new JsonDocumentOptions { MaxDepth = 8 });
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return Unresolved(GmailMailboxIdentityObservationOutcome.Uncertain,
                        GmailMailboxIdentityObservationIssue.MalformedResponse);
                }

                string? emailAddress = null;
                var emailAddressCount = 0;
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (property.NameEquals("emailAddress"))
                    {
                        emailAddressCount++;
                        if (property.Value.ValueKind == JsonValueKind.String)
                        {
                            emailAddress = property.Value.GetString();
                        }
                    }
                }

                return emailAddressCount == 1 && IsBoundedMailboxAddress(emailAddress)
                    ? new GmailMailboxIdentityObservation(
                        GmailMailboxIdentityObservationOutcome.Observed,
                        emailAddress,
                        GmailMailboxIdentityObservationIssue.None)
                    : Unresolved(GmailMailboxIdentityObservationOutcome.Uncertain,
                        GmailMailboxIdentityObservationIssue.MissingIdentity);
            }
            catch (JsonException)
            {
                return Unresolved(GmailMailboxIdentityObservationOutcome.Uncertain,
                    GmailMailboxIdentityObservationIssue.MalformedResponse);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unresolved(GmailMailboxIdentityObservationOutcome.Uncertain,
                GmailMailboxIdentityObservationIssue.TransportFailure);
        }
        catch (TimeoutException)
        {
            return Unresolved(GmailMailboxIdentityObservationOutcome.Uncertain,
                GmailMailboxIdentityObservationIssue.TransportFailure);
        }
        catch (HttpRequestException)
        {
            return Unresolved(GmailMailboxIdentityObservationOutcome.Uncertain,
                GmailMailboxIdentityObservationIssue.TransportFailure);
        }
        catch (IOException)
        {
            return Unresolved(GmailMailboxIdentityObservationOutcome.Uncertain,
                GmailMailboxIdentityObservationIssue.TransportFailure);
        }
    }

    private static GmailMailboxIdentityObservation Unresolved(
        GmailMailboxIdentityObservationOutcome outcome,
        GmailMailboxIdentityObservationIssue issue) =>
        new(outcome, null, issue);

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
}
