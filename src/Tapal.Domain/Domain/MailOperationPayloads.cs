using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Tapal.Core.Domain;

public sealed record RemoteMessageLocation(
    string FolderProviderPath,
    string ProviderMessageId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? UidValidity = null);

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

// A durable choice and original request, never current provider or replay authority.
public sealed record TrackedSendOperation(
    int Version,
    string ProviderKind,
    string CorrelationId,
    SendMailRequest Request);

// A witness to the exact admitted outer JSON; not a live account/effect grant.
public sealed record TrackedSendPayloadWitness(
    MailProviderKind ProviderKind, string CorrelationId, int Utf8Length, string Sha256);

public static class TrackedSendOperationPayloads
{
    public const int CurrentVersion = 1;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static bool IsCanonicalCorrelation(string? value) =>
        value is { Length: 32 } && Guid.TryParseExact(value, "N", out var parsed) &&
        parsed != Guid.Empty && string.Equals(value, parsed.ToString("N"), StringComparison.Ordinal);

    // The original capture has already detached editor/attachment ownership.
    // Keep its exact inner JSON, and admit the full outer extent before allocation.
    public static string WrapCapturedSend(string capturedSendJson, MailProviderKind provider,
        string correlationId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capturedSendJson);
        if (!IsCanonicalCorrelation(correlationId) ||
            provider is not (MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph))
            throw Invalid();
        if (QueuedOutboundPayloadAdmission.InspectSendPayload(capturedSendJson, cancellationToken).Shape !=
            QueuedOutboundPayloadShape.Send) throw Invalid();
        var prefix = "{\"Version\":1,\"ProviderKind\":\"" + provider +
            "\",\"CorrelationId\":\"" + correlationId + "\",\"Request\":";
        var bytes = checked(Utf8.GetByteCount(capturedSendJson) + prefix.Length + 1);
        cancellationToken.ThrowIfCancellationRequested();
        if (bytes > DraftRequestCapture.MaximumJsonBytes) throw Invalid();
        return string.Concat(prefix, capturedSendJson, "}");
    }

    public static void RequireOriginalBinding(QueuedMailOperation operation,
        QueuedOutboundPayloadInspection inspection)
    {
        if (inspection.Shape != QueuedOutboundPayloadShape.TrackedSend) return;
        RequireOperationId(operation, inspection);
        if (operation.CreationIdentity is not { } identity ||
            identity.AccountId != operation.AccountId || identity.ProviderKind != inspection.TrackedProvider)
            throw Invalid();
        // SQL/account admission must still prove this data against the original live owner.
    }

    public static TrackedSendOperation Deserialize(QueuedMailOperation operation,
        MailProviderKind expectedProvider, CancellationToken cancellationToken = default)
    {
        var inspection = QueuedOutboundPayloadAdmission.Inspect(operation, cancellationToken);
        if (inspection.Shape != QueuedOutboundPayloadShape.TrackedSend ||
            inspection.TrackedProvider != expectedProvider) throw Invalid();
        RequireOriginalBinding(operation, inspection);
        return ReadAdmitted(operation);
    }

    public static TrackedSendPayloadWitness CaptureWitness(QueuedMailOperation operation,
        MailProviderKind expectedProvider, CancellationToken cancellationToken = default)
    {
        var inspection = QueuedOutboundPayloadAdmission.Inspect(operation, cancellationToken);
        if (inspection.Shape != QueuedOutboundPayloadShape.TrackedSend ||
            inspection.TrackedProvider != expectedProvider || inspection.TrackedWitness is not { } witness)
            throw Invalid();
        RequireOriginalBinding(operation, inspection);
        return witness;
    }

    // Private EML review may recover content; it issues no Send/account/history permission.
    // The caller owns the newly decoded attachment arrays and must clear them.
    public static SendMailRequest DeserializeForPrivateReview(QueuedMailOperation operation,
        CancellationToken cancellationToken = default)
    {
        var inspection = QueuedOutboundPayloadAdmission.Inspect(operation, cancellationToken);
        if (inspection.Shape != QueuedOutboundPayloadShape.TrackedSend) throw Invalid();
        RequireOperationId(operation, inspection);
        return ReadAdmitted(operation).Request;
    }

    private static void RequireOperationId(QueuedMailOperation operation,
        QueuedOutboundPayloadInspection inspection)
    {
        if (operation.Kind != MessageOperationKind.Send ||
            operation.Id != "send-" + inspection.TrackingCorrelationId) throw Invalid();
    }

    private static TrackedSendOperation ReadAdmitted(QueuedMailOperation operation) =>
        JsonSerializer.Deserialize(operation.SerializedPayload, DomainJsonSerializerContext.Default.TrackedSendOperation)
        ?? throw Invalid();

    private static InvalidOperationException Invalid() =>
        new("The original tracked send request needs review. Its tracking choice was retained.");
}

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
        ArgumentNullException.ThrowIfNull(payload);
        var expectedType = PayloadTypeFor(kind);
        if (!expectedType.IsInstanceOfType(payload))
        {
            throw new InvalidOperationException(
                $"Operation kind '{kind}' requires payload type '{expectedType.Name}', " +
                $"but received '{payload.GetType().Name}'.");
        }

        return JsonSerializer.Serialize(payload, PayloadTypeInfoFor(kind));
    }

    public static TPayload Deserialize<TPayload>(
        QueuedMailOperation operation, CancellationToken cancellationToken = default)
    {
        var expectedType = PayloadTypeFor(operation.Kind);
        if (expectedType != typeof(TPayload))
        {
            throw new InvalidOperationException(
                $"Operation kind '{operation.Kind}' requires payload type '{expectedType.Name}', " +
                $"but '{typeof(TPayload).Name}' was requested.");
        }

        AdmitOutboundNeutralPayload(operation, cancellationToken);

        var payload = JsonSerializer.Deserialize(
            operation.SerializedPayload,
            (JsonTypeInfo<TPayload>)PayloadTypeInfoFor(operation.Kind));
        return payload ?? throw new InvalidOperationException($"Operation '{operation.Id}' has an invalid provider-neutral payload.");
    }

    public static object Deserialize(
        QueuedMailOperation operation, CancellationToken cancellationToken = default)
    {
        AdmitOutboundNeutralPayload(operation, cancellationToken);
        var payload = JsonSerializer.Deserialize(
            operation.SerializedPayload,
            PayloadTypeInfoFor(operation.Kind));
        return payload ?? throw new InvalidOperationException($"Operation '{operation.Id}' has an invalid provider-neutral payload.");
    }

    private static void AdmitOutboundNeutralPayload(
        QueuedMailOperation operation, CancellationToken cancellationToken)
    {
        if (operation.Kind is not (MessageOperationKind.Send or MessageOperationKind.SaveDraft)) return;
        var shape = QueuedOutboundPayloadAdmission.Admit(operation, cancellationToken);
        if (shape == QueuedOutboundPayloadShape.TrackedSend)
            throw new InvalidOperationException("A tracked send requires its explicit original provider route.");
        if (operation.Kind == MessageOperationKind.SaveDraft && shape != QueuedOutboundPayloadShape.NeutralDraft)
            throw new InvalidOperationException("A direct provider draft is not a provider-neutral SaveDraft payload.");
    }

    private static JsonTypeInfo PayloadTypeInfoFor(MessageOperationKind kind) =>
        DomainJsonSerializerContext.Default.GetTypeInfo(PayloadTypeFor(kind)) ??
        throw new InvalidOperationException($"No generated JSON contract exists for operation kind '{kind}'.");
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(SendMailRequest))]
[JsonSerializable(typeof(TrackedSendOperation))]
[JsonSerializable(typeof(SaveDraftOperation))]
[JsonSerializable(typeof(MoveMailOperation))]
[JsonSerializable(typeof(DeleteMailOperation))]
[JsonSerializable(typeof(FlagMailOperation))]
[JsonSerializable(typeof(MarkReadMailOperation))]
[JsonSerializable(typeof(ArchiveMailOperation))]
[JsonSerializable(typeof(LabelMailOperation))]
[JsonSerializable(typeof(ProviderOperationCanonicalMessage))]
internal sealed partial class DomainJsonSerializerContext : JsonSerializerContext;
