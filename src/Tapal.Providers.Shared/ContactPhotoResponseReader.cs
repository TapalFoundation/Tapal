using Tapal.Core.Domain;

namespace Tapal.Providers.Shared;

internal static class ContactPhotoResponseReader
{
    internal const int MaximumPhotoBytes = 5 * 1024 * 1024;

    internal static async Task<ContactPhotoDownload> ReadAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var content = response.Content;
        if (content.Headers.ContentLength is > MaximumPhotoBytes)
        {
            throw new ContactPhotoSizeExceededException();
        }

        await using var source = await content.ReadAsStreamAsync(cancellationToken);
        using var destination = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var remaining = MaximumPhotoBytes - (int)destination.Length;
            var read = await source.ReadAsync(
                chunk.AsMemory(0, Math.Min(chunk.Length, remaining + 1)),
                cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (read > remaining)
            {
                throw new ContactPhotoSizeExceededException();
            }

            var requiredCapacity = (int)destination.Length + read;
            if (destination.Capacity < requiredCapacity)
            {
                destination.Capacity = Math.Min(
                    MaximumPhotoBytes,
                    Math.Max(requiredCapacity, Math.Max(8192, destination.Capacity * 2)));
            }

            destination.Write(chunk, 0, read);
        }

        if (destination.Length == 0)
        {
            return new ContactPhotoDownload([], content.Headers.ContentType?.MediaType ?? string.Empty);
        }

        var contentType = ContactPhotoImageAdmission.Admit(
            destination.GetBuffer().AsSpan(0, (int)destination.Length),
            content.Headers.ContentType?.MediaType);
        return new ContactPhotoDownload(
            destination.ToArray(),
            contentType);
    }
}
