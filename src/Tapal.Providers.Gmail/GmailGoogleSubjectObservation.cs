using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Tapal.Providers.Gmail;

public interface IGmailGoogleSubjectObservationClient
{
    Task<GmailGoogleSubjectObservation> ObserveGoogleSubjectAsync(
        string accessToken, CancellationToken cancellationToken);
}

public sealed record GmailGoogleSubjectObservation(
    GmailMailboxIdentityObservationOutcome Outcome,
    string? Subject,
    GmailMailboxIdentityObservationIssue Issue);

public sealed partial class GmailHttpApiClient : IGmailGoogleSubjectObservationClient
{
    private const int MaximumGoogleUserInfoBytes = 16 * 1024;
    private static readonly Uri GoogleUserInfoEndpoint = new("https://openidconnect.googleapis.com/v1/userinfo");

    public async Task<GmailGoogleSubjectObservation> ObserveGoogleSubjectAsync(
        string accessToken, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        // This fixed UserInfo route uses its own identity transport, not Request().
        hostAccessAdmission?.Invoke(cancellationToken);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            using var request = new HttpRequestMessage(HttpMethod.Get, GoogleUserInfoEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var response = await identityHttpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.RequestMessage?.RequestUri != GoogleUserInfoEndpoint)
                return UnresolvedGoogleSubject(GmailMailboxIdentityObservationIssue.EndpointUnavailable);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return UnresolvedGoogleSubject(GmailMailboxIdentityObservationIssue.AuthorizationUnavailable);
            if (response.StatusCode != HttpStatusCode.OK)
                return UnresolvedGoogleSubject(GmailMailboxIdentityObservationIssue.ProviderUnavailable);
            if (response.Content.Headers.ContentRange is not null ||
                response.Content.Headers.ContentLength is < 0 or > MaximumGoogleUserInfoBytes ||
                response.Content.Headers.ContentEncoding.Any(value =>
                    !string.Equals(value, "identity", StringComparison.OrdinalIgnoreCase)))
                return UnresolvedGoogleSubject(GmailMailboxIdentityObservationIssue.MalformedResponse);

            var bytes = new byte[MaximumGoogleUserInfoBytes + 1];
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                var count = 0;
                while (count < bytes.Length)
                {
                    var read = await stream.ReadAsync(bytes.AsMemory(count), deadline.Token);
                    if (read == 0) break;
                    count += read;
                }
                deadline.Token.ThrowIfCancellationRequested();
                if (count > MaximumGoogleUserInfoBytes)
                    return UnresolvedGoogleSubject(GmailMailboxIdentityObservationIssue.ResponseTooLarge);
                if (response.Content.Headers.ContentLength is long declared && declared != count)
                    return UnresolvedGoogleSubject(GmailMailboxIdentityObservationIssue.MalformedResponse);

                using var document = JsonDocument.Parse(bytes.AsMemory(0, count),
                    new JsonDocumentOptions { MaxDepth = 8 });
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return UnresolvedGoogleSubject(GmailMailboxIdentityObservationIssue.MalformedResponse);
                string? subject = null;
                var subjectCount = 0;
                foreach (var property in document.RootElement.EnumerateObject())
                    if (property.NameEquals("sub"))
                    {
                        subjectCount++;
                        if (property.Value.ValueKind == JsonValueKind.String)
                            subject = property.Value.GetString();
                    }
                if (subjectCount != 1 || string.IsNullOrEmpty(subject) || subject.Length > 255 ||
                    subject.Any(character => character is < '!' or > '~'))
                    return UnresolvedGoogleSubject(GmailMailboxIdentityObservationIssue.MissingIdentity);
                return new GmailGoogleSubjectObservation(
                    GmailMailboxIdentityObservationOutcome.Observed, subject,
                    GmailMailboxIdentityObservationIssue.None);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return UnresolvedGoogleSubject(GmailMailboxIdentityObservationIssue.TransportFailure);
        }
        catch (HttpRequestException)
        {
            return UnresolvedGoogleSubject(GmailMailboxIdentityObservationIssue.TransportFailure);
        }
        catch (IOException)
        {
            return UnresolvedGoogleSubject(GmailMailboxIdentityObservationIssue.TransportFailure);
        }
        catch (JsonException)
        {
            return UnresolvedGoogleSubject(GmailMailboxIdentityObservationIssue.MalformedResponse);
        }
    }

    private static GmailGoogleSubjectObservation UnresolvedGoogleSubject(
        GmailMailboxIdentityObservationIssue issue) =>
        new(GmailMailboxIdentityObservationOutcome.Uncertain, null, issue);
}
