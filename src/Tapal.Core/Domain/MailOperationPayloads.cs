using System.Text.Json;

namespace Tapal.Core.Domain;

public sealed record RemoteMessageLocation(
    string FolderProviderPath,
    string ProviderMessageId);

public sealed record RemoteAttachment(
    string FileName,
    string ContentType,
    byte[] Content);

public sealed record SendMailRequest(
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string Subject,
    string PlainTextBody,
    string? HtmlBody,
    IReadOnlyList<RemoteAttachment> Attachments,
    string? ClientOperationId = null);

public sealed record SaveDraftOperation(
    SendMailRequest Draft,
    string DraftsFolderProviderPath);

public sealed record MoveMailOperation(
    RemoteMessageLocation Message,
    string DestinationFolderProviderPath);

public sealed record DeleteMailOperation(
    RemoteMessageLocation Message,
    bool Permanent);

public sealed record FlagMailOperation(
    RemoteMessageLocation Message,
    bool IsFlagged);

public sealed record MarkReadMailOperation(
    RemoteMessageLocation Message,
    bool IsRead);

public sealed record ArchiveMailOperation(
    RemoteMessageLocation Message,
    string ArchiveFolderProviderPath);

public sealed record LabelMailOperation(
    RemoteMessageLocation Message,
    string LabelProviderPath,
    string LabelName);

public static class ProviderNeutralMailOperationPayloads
{
    public static Type PayloadTypeFor(MessageOperationKind kind) =>
        kind switch
        {
            MessageOperationKind.Send => typeof(SendMailRequest),
            MessageOperationKind.SaveDraft => typeof(SaveDraftOperation),
            MessageOperationKind.Move or MessageOperationKind.Restore => typeof(MoveMailOperation),
            MessageOperationKind.Delete => typeof(DeleteMailOperation),
            MessageOperationKind.Flag or MessageOperationKind.Unflag => typeof(FlagMailOperation),
            MessageOperationKind.MarkRead or MessageOperationKind.MarkUnread => typeof(MarkReadMailOperation),
            MessageOperationKind.Archive => typeof(ArchiveMailOperation),
            MessageOperationKind.ApplyLabel or MessageOperationKind.RemoveLabel => typeof(LabelMailOperation),
            _ => throw new NotSupportedException($"Operation kind '{kind}' is not supported by the provider-neutral mail queue.")
        };

    public static string Serialize(MessageOperationKind kind, object payload)
    {
        var expectedType = PayloadTypeFor(kind);
        if (!expectedType.IsInstanceOfType(payload))
        {
            throw new InvalidOperationException(
                $"Operation kind '{kind}' requires payload type '{expectedType.Name}', " +
                $"but received '{payload.GetType().Name}'.");
        }

        return JsonSerializer.Serialize(payload, expectedType);
    }

    public static TPayload Deserialize<TPayload>(QueuedMailOperation operation)
    {
        var expectedType = PayloadTypeFor(operation.Kind);
        if (expectedType != typeof(TPayload))
        {
            throw new InvalidOperationException(
                $"Operation kind '{operation.Kind}' requires payload type '{expectedType.Name}', " +
                $"but '{typeof(TPayload).Name}' was requested.");
        }

        var payload = JsonSerializer.Deserialize<TPayload>(operation.SerializedPayload);
        return payload ?? throw new InvalidOperationException($"Operation '{operation.Id}' has an invalid provider-neutral payload.");
    }

    public static object Deserialize(QueuedMailOperation operation)
    {
        var expectedType = PayloadTypeFor(operation.Kind);
        var payload = JsonSerializer.Deserialize(operation.SerializedPayload, expectedType);
        return payload ?? throw new InvalidOperationException($"Operation '{operation.Id}' has an invalid provider-neutral payload.");
    }
}
