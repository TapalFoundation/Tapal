using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>A point-in-time observation of one inactive local archive cohort.
/// It grants no account lifetime, provider access or mutation authority.</summary>
public sealed class LocalArchiveMessageSource
{
    public string AccountId { get; }
    public string MessageId { get; }
    public string FolderId { get; }
    public string MessageGeneration { get; }
    internal string? RawStorageKey { get; }
    internal IReadOnlyList<AttachmentMetadata> Attachments { get; }

    internal LocalArchiveMessageSource(string accountId, string messageId, string folderId,
        string messageGeneration, string? rawStorageKey, IReadOnlyList<AttachmentMetadata> attachments)
    {
        AccountId = accountId; MessageId = messageId; FolderId = folderId;
        MessageGeneration = messageGeneration; RawStorageKey = rawStorageKey;
        Attachments = Array.AsReadOnly(attachments.ToArray());
    }

    public bool MatchesAttachment(AttachmentMetadata captured) =>
        Attachments.Any(actual => actual == captured && LocalArchiveGeneration.IsCanonical(
            actual.AttachmentRowIncarnationToken));
}

/// <summary>The stored row-generation spelling; the all-zero spelling is valid.</summary>
public static class LocalArchiveGeneration
{
    public static bool IsCanonical(string? value) => value is { Length: 32 } &&
        value.All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}

/// <summary>An internally prepared, once-only raw read whose output credit precedes
/// the destination factory. Only the owning store can prepare its actual source.</summary>
public sealed class LocalArchiveRawMimeRead : IAsyncDisposable
{
    private readonly Func<Stream, CancellationToken, Task<long>> copy;
    private readonly Func<ValueTask> close;
    internal LocalArchiveRawMimeRead(Func<Stream, CancellationToken, Task<long>> copy, Func<ValueTask> close)
    { this.copy = copy; this.close = close; }
    public Task<long> CopyToAsync(Stream unpublishedDestination, CancellationToken token) =>
        copy(unpublishedDestination, token);
    public ValueTask DisposeAsync() => close();
}
