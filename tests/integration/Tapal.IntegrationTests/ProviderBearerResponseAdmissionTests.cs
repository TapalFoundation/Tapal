using System.Net;
using System.Net.Http.Headers;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;

namespace Tapal.IntegrationTests;

public sealed class ProviderBearerResponseAdmissionTests
{
    private static readonly Uri ApiRoot = new("https://provider.example.test/v1/");

    [Theory]
    [InlineData(false, ResponseMetadata.Missing)]
    [InlineData(false, ResponseMetadata.Different)]
    [InlineData(false, ResponseMetadata.RequestMutated)]
    [InlineData(true, ResponseMetadata.Missing)]
    [InlineData(true, ResponseMetadata.Different)]
    [InlineData(true, ResponseMetadata.RequestMutated)]
    public async Task State_read_rejects_unadmitted_response_metadata_before_not_found(
        bool graph, ResponseMetadata metadata)
    {
        using var handler = new ReportedRequestHandler(HttpStatusCode.NotFound, metadata);
        using var http = new HttpClient(handler);
        var error = graph
            ? await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new GraphHttpMailClient(http, ApiRoot).GetMessageStateAsync(
                    new GraphAccountSettings("account", "Graph", "reader@example.test", "secret"),
                    "private-access-token", "message-1", CancellationToken.None))
            : await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new GmailHttpApiClient(http, ApiRoot).GetMessageStateAsync(
                    new GmailAccountSettings("account", "Gmail", "reader@example.test", "secret"),
                    "private-access-token", "message-1", CancellationToken.None));

        Assert.Contains("response URI", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-access-token", error.Message, StringComparison.Ordinal);
        Assert.True(handler.LastContent?.Disposed == true);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task State_read_rejects_redirect_with_or_without_location_before_route_classification(
        bool graph, bool withLocation)
    {
        using var handler = new ReportedRequestHandler(HttpStatusCode.Redirect,
            ResponseMetadata.Matching, withLocation);
        using var http = new HttpClient(handler);
        var error = graph
            ? await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new GraphHttpMailClient(http, ApiRoot).GetMessageStateAsync(
                    new GraphAccountSettings("account", "Graph", "reader@example.test", "secret"),
                    "private-access-token", "message-1", CancellationToken.None))
            : await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new GmailHttpApiClient(http, ApiRoot).GetMessageStateAsync(
                    new GmailAccountSettings("account", "Gmail", "reader@example.test", "secret"),
                    "private-access-token", "message-1", CancellationToken.None));

        Assert.Contains("redirected", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-access-token", error.Message, StringComparison.Ordinal);
        Assert.True(handler.LastContent?.Disposed == true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matching_rate_limit_metadata_keeps_the_provider_classification(bool graph)
    {
        using var handler = new ReportedRequestHandler(HttpStatusCode.TooManyRequests,
            ResponseMetadata.Matching);
        using var http = new HttpClient(handler);
        if (graph)
            await Assert.ThrowsAsync<GraphRateLimitException>(() =>
                new GraphHttpMailClient(http, ApiRoot).GetMessageStateAsync(
                    new GraphAccountSettings("account", "Graph", "reader@example.test", "secret"),
                    "private-access-token", "message-1", CancellationToken.None));
        else
            await Assert.ThrowsAsync<GmailRateLimitException>(() =>
                new GmailHttpApiClient(http, ApiRoot).GetMessageStateAsync(
                    new GmailAccountSettings("account", "Gmail", "reader@example.test", "secret"),
                    "private-access-token", "message-1", CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Raw_mime_rejects_unadmitted_response_before_reading_private_bytes(bool graph)
    {
        using var handler = new ReportedRequestHandler(HttpStatusCode.OK, ResponseMetadata.Different);
        using var http = new HttpClient(handler);
        if (graph)
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new GraphHttpMailClient(http, ApiRoot).GetRawMimeAsync(
                    new GraphAccountSettings("account", "Graph", "reader@example.test", "secret"),
                    "private-access-token", "message-1", CancellationToken.None));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new GmailHttpApiClient(http, ApiRoot).GetRawMimeAsync(
                    new GmailAccountSettings("account", "Gmail", "reader@example.test", "secret"),
                    "private-access-token", "message-1", CancellationToken.None));

        Assert.True(handler.LastContent?.Disposed == true);
    }

    public enum ResponseMetadata { Matching, Missing, Different, RequestMutated }

    private sealed class ReportedRequestHandler(
        HttpStatusCode status, ResponseMetadata metadata, bool withLocation = false) : HttpMessageHandler
    {
        private HttpRequestMessage? alternateRequest;
        public TrackedContent? LastContent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var content = new TrackedContent();
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            LastContent = content;
            var response = new HttpResponseMessage(status) { Content = content };
            if (withLocation)
                response.Headers.Location = new Uri("https://outside.example.test/private");
            switch (metadata)
            {
                case ResponseMetadata.Matching:
                    response.RequestMessage = request;
                    break;
                case ResponseMetadata.Different:
                    alternateRequest = new HttpRequestMessage(request.Method,
                        "https://outside.example.test/elsewhere");
                    response.RequestMessage = alternateRequest;
                    break;
                case ResponseMetadata.RequestMutated:
                    request.RequestUri = new Uri("https://outside.example.test/elsewhere");
                    response.RequestMessage = request;
                    break;
            }
            return Task.FromResult(response);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) alternateRequest?.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class TrackedContent : ByteArrayContent
    {
        public TrackedContent() : base([]) { }
        public bool Disposed { get; private set; }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposed = true;
            base.Dispose(disposing);
        }
    }
}
