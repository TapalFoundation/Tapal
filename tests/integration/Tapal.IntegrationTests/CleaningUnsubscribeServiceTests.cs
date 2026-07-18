using System.Net;
using Tapal.App.Services;

namespace Tapal.IntegrationTests;

public sealed class CleaningUnsubscribeServiceTests
{
    [Fact]
    public async Task One_click_unsubscribe_posts_rfc8058_payload()
    {
        var handler = new RecordingHandler(HttpStatusCode.NoContent);
        var service = new CleaningUnsubscribeService(new HttpClient(handler));

        var result = await service.ExecuteOneClickAsync("https://unsubscribe.example.com/list", CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(204, result.StatusCode);
        Assert.Equal(HttpMethod.Post, handler.RequestMethod);
        Assert.Equal("https://unsubscribe.example.com/list", handler.RequestUri?.ToString());
        Assert.Equal("List-Unsubscribe=One-Click", handler.RequestBody);
    }

    [Fact]
    public async Task One_click_unsubscribe_reports_http_failure_and_rejects_unsafe_http()
    {
        var handler = new RecordingHandler(HttpStatusCode.ServiceUnavailable);
        var service = new CleaningUnsubscribeService(new HttpClient(handler));

        var failed = await service.ExecuteOneClickAsync("https://unsubscribe.example.com/list", CancellationToken.None);
        var unsafeHttp = await service.ExecuteOneClickAsync("http://unsubscribe.example.com/list", CancellationToken.None);

        Assert.False(failed.Succeeded);
        Assert.Equal(503, failed.StatusCode);
        Assert.Contains("503", failed.Detail, StringComparison.Ordinal);
        Assert.False(unsafeHttp.Succeeded);
        Assert.Null(unsafeHttp.StatusCode);
        Assert.Equal(1, handler.RequestCount);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode statusCode;

        public RecordingHandler(HttpStatusCode statusCode)
        {
            this.statusCode = statusCode;
        }

        public int RequestCount { get; private set; }

        public HttpMethod? RequestMethod { get; private set; }

        public Uri? RequestUri { get; private set; }

        public string RequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            RequestMethod = request.Method;
            RequestUri = request.RequestUri;
            RequestBody = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent("ok")
            };
        }
    }
}
