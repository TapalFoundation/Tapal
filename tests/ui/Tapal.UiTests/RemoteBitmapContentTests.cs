using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using Tapal.App.Services;

namespace Tapal.UiTests;

public sealed class RemoteBitmapContentTests
{
    [Theory]
    [InlineData(3, int.MinValue)]
    [InlineData(3, 0)]
    [InlineData(3, int.MaxValue)]
    [InlineData(0, 3)]
    [InlineData(-3, 3)]
    [InlineData(int.MaxValue, 3)]
    public async Task Invalid_or_excessive_dimensions_are_blocked_without_throwing(int width, int height)
    {
        var result = await LoadAsync(Bitmap(width, height));

        Assert.Equal(RemoteImageLoadOutcome.Blocked, result.Outcome);
        Assert.Null(result.Content);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(-3)]
    public async Task Valid_bottom_up_and_top_down_bitmap_bytes_are_preserved(int height)
    {
        var bytes = Bitmap(3, height);
        var result = await LoadAsync(bytes);

        Assert.Equal(RemoteImageLoadOutcome.Loaded, result.Outcome);
        Assert.Equal(bytes, result.Content);
        Assert.Contains("3 by 3", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Truncated_bitmap_information_header_is_blocked()
    {
        var result = await LoadAsync(Bitmap(3, 3)[..26]);

        Assert.Equal(RemoteImageLoadOutcome.Blocked, result.Outcome);
        Assert.Null(result.Content);
    }

    [Fact]
    public async Task Header_length_beyond_payload_is_blocked()
    {
        var bytes = Bitmap(3, 3);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(14, 4), uint.MaxValue);

        var result = await LoadAsync(bytes);

        Assert.Equal(RemoteImageLoadOutcome.Blocked, result.Outcome);
    }

    [Fact]
    public async Task Core_header_uses_unsigned_short_dimensions()
    {
        var bytes = new byte[26 + (12 * 3)];
        bytes[0] = (byte)'B';
        bytes[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2, 4), bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10, 4), 26);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14, 4), 12);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(18, 2), 3);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(20, 2), 3);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(24, 2), 24);

        var result = await LoadAsync(bytes);

        Assert.Equal(RemoteImageLoadOutcome.Loaded, result.Outcome);
        Assert.Equal(bytes, result.Content);
        Assert.Contains("3 by 3", result.Detail, StringComparison.Ordinal);
    }

    private static byte[] Bitmap(int width, int height)
    {
        // A complete 3x3, 24-bit fixture; invalid dimensions only change its header.
        var bytes = new byte[54 + (12 * 3)];
        bytes[0] = (byte)'B';
        bytes[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2, 4), bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22, 4), height);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(28, 2), 24);
        return bytes;
    }

    private static async Task<RemoteImageLoadResult> LoadAsync(byte[] bytes)
    {
        using var service = new RemoteMessageContentService(
            new BitmapHandler(bytes),
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        return await service.LoadImageAsync(
            new RemoteMessageImageSource(
                "https://images.example.com/preview.bmp", "images.example.com", "Preview",
                IsLikelyTracker: false, CanLoad: true, "Reviewed image"),
            CancellationToken.None);
    }

    private sealed class BitmapHandler(byte[] bytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/bmp");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
