// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Net;
using System.Text.Json;
using Tapal.Core.Domain;
using Tapal.Providers.Graph;

namespace Tapal.IntegrationTests;

public sealed class GraphSendAcknowledgementTests
{
    private static readonly Uri ApiRoot = new("https://graph.example.test/v1.0/");
    private static readonly GraphAccountSettings Settings = new(
        "graph", "Graph", "sender@example.test", "graph-secret");
    private static readonly GraphDraftRequest Draft = new(
        "sender@example.test", ["reader@example.test"], [], [],
        "Review", "Review this message.", null, [], "tapal-review-operation");

    [Fact]
    public async Task Accepted_request_uses_sendMail_once_without_a_draft_or_response_body_read()
    {
        using var handler = new AcknowledgementHandler(HttpStatusCode.Accepted);
        using var http = new HttpClient(handler);
        var before = DateTimeOffset.UtcNow;
        var result = await new GraphHttpMailClient(http, ApiRoot).SendAsync(
            Settings, "test-token", Draft, CancellationToken.None);
        var after = DateTimeOffset.UtcNow;

        Assert.True(result.Accepted);
        Assert.Null(result.ErrorMessage);
        Assert.InRange(result.ObservedAt, before, after);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal(new Uri(ApiRoot, "me/sendMail"), handler.Uri);
        Assert.True(handler.ResponseContentDisposed);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.True(body.RootElement.GetProperty("saveToSentItems").GetBoolean());
        var headers = body.RootElement.GetProperty("message").GetProperty("internetMessageHeaders");
        var header = Assert.Single(headers.EnumerateArray());
        Assert.Equal(ProviderOperationIdentity.HeaderName, header.GetProperty("name").GetString());
        Assert.Equal(Draft.ClientOperationId, header.GetProperty("value").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Created)]
    [InlineData(HttpStatusCode.NoContent)]
    public async Task Other_success_statuses_do_not_establish_send_acceptance(HttpStatusCode status)
    {
        using var handler = new AcknowledgementHandler(status);
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new GraphHttpMailClient(http, ApiRoot).SendAsync(
                Settings, "test-token", Draft, CancellationToken.None));
        Assert.Equal(1, handler.RequestCount);
        Assert.True(handler.ResponseContentDisposed);
    }

    [Fact]
    public async Task Lost_response_remains_unknown_and_the_adapter_does_not_repeat_send()
    {
        var original = new IOException("The original response was lost.");
        using var handler = new AcknowledgementHandler(HttpStatusCode.Accepted, original);
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<IOException>(() =>
            new GraphHttpMailClient(http, ApiRoot).SendAsync(
                Settings, "test-token", Draft, CancellationToken.None));
        Assert.Same(original, error);
        Assert.Equal(1, handler.RequestCount);
    }

    private sealed class AcknowledgementHandler(HttpStatusCode status, Exception? failure = null)
        : HttpMessageHandler
    {
        private UnreadResponseContent? responseContent;
        public int RequestCount { get; private set; }
        public HttpMethod? Method { get; private set; }
        public Uri? Uri { get; private set; }
        public string? Body { get; private set; }
        public bool ResponseContentDisposed => responseContent?.Disposed == true;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            RequestCount++;
            Method = request.Method;
            Uri = request.RequestUri;
            Body = await request.Content!.ReadAsStringAsync(token);
            if (failure is not null) throw failure;
            responseContent = new UnreadResponseContent();
            return new HttpResponseMessage(status)
            {
                RequestMessage = request,
                Content = responseContent
            };
        }
    }

    private sealed class UnreadResponseContent : HttpContent
    {
        public bool Disposed { get; private set; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("The acknowledgement response body must not be read.");
        protected override bool TryComputeLength(out long length) { length = 0; return true; }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposed = true;
            base.Dispose(disposing);
        }
    }
}
