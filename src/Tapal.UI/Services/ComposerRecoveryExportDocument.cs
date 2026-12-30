using System.Security.Cryptography;
using MimeKit;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Protocol;

namespace Tapal.App.Services;

/// <summary>
/// A private, user-requested portable copy of one captured submission. Creating or
/// writing it never changes recovery ownership, queue state or provider state.
/// </summary>
public sealed class ComposerRecoveryExportDocument : IDisposable
{
    private readonly MimeMessage message;
    private readonly IReadOnlyList<RemoteAttachment> ownedAttachments;
    private readonly IDisposable? preparedPayloadOwner;
    private bool disposed;

    private ComposerRecoveryExportDocument(MimeMessage message, SendMailRequest request,
        QueuedMailOperation operation, IDisposable? preparedPayloadOwner = null)
    {
        this.message = message;
        ownedAttachments = request.Attachments;
        this.preparedPayloadOwner = preparedPayloadOwner;
        SourceOperationId = operation.Id;
        IsPreparedDraft = preparedPayloadOwner is not null;
        SuggestedFileName = $"Tapal-{(IsPreparedDraft ? "draft-" : string.Empty)}recovery-{operation.CreatedAt:yyyyMMdd-HHmmss}.eml";
    }

    public string SourceOperationId { get; }
    public string SuggestedFileName { get; }
    public bool IsPreparedDraft { get; }

    public static ComposerRecoveryExportDocument Create(ComposerRecoverySnapshot snapshot)
    {
        var operation = snapshot.PreparedScheduledSend?.Operation ?? snapshot.PreparedSend;
        if (operation is not { Kind: MessageOperationKind.Send })
            throw new ArgumentException("A captured send is required for a recovery copy.", nameof(snapshot));

        // Parse the immutable captured payload, not the currently editable composer.
        // Deserialization owns fresh attachment buffers; disposal cannot alter the
        // fallback snapshot, recovery file or a provider's queued payload.
        var request = (QueuedOutboundPayloadAdmission.Admit(operation) == QueuedOutboundPayloadShape.TrackedSend
            ? TrackedSendOperationPayloads.DeserializeForPrivateReview(operation)
            : ProviderNeutralMailOperationPayloads.Deserialize<SendMailRequest>(operation))
            with { ClientOperationId = operation.Id };
        MimeMessage? prepared = null;
        try
        {
            prepared = MimeKitMessageMapper.ToMimeMessage(request);
            prepared.Date = operation.CreatedAt;
            prepared.Headers["X-Unsent"] = "1";
            return new ComposerRecoveryExportDocument(prepared, request, operation);
        }
        catch
        {
            try { prepared?.Dispose(); }
            finally
            {
                foreach (var attachment in request.Attachments)
                    CryptographicOperations.ZeroMemory(attachment.Content);
            }
            throw;
        }
    }

    public static ComposerRecoveryExportDocument CreatePreparedDraft(ComposerRecoverySnapshot snapshot)
    {
        if (snapshot.IsRetired || snapshot.SchemaVersion is not (2 or 3 or 4 or 5 or ComposerRecoveryService.CurrentSchemaVersion) ||
            snapshot.PreparedDraft is not { } preparedDraft)
            throw new ArgumentException("A current prepared draft is required for a private recovery copy.", nameof(snapshot));

        // Keep the bounded decoded owner alive through the user's picker and
        // document write. Its bytes are cleared only when the document closes.
        var owner = PreparedDraftPayload.Decode(preparedDraft.Operation, preparedDraft.DraftFolderId);
        MimeMessage? message = null;
        try
        {
            var request = owner.Payload.Draft;
            message = MimeKitMessageMapper.ToMimeMessage(request);
            message.Date = preparedDraft.Operation.CreatedAt;
            message.Headers["X-Unsent"] = "1";
            return new ComposerRecoveryExportDocument(message, request, preparedDraft.Operation, owner);
        }
        catch
        {
            try { message?.Dispose(); }
            finally { owner.Dispose(); }
            throw;
        }
    }

    public Task WriteAsync(Stream destination, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("A writable destination is required.", nameof(destination));
        var options = FormatOptions.Default.Clone();
        // Bcc is part of the private recovery copy. No SMTP transport is involved.
        options.HiddenHeaders.Clear();
        return message.WriteToAsync(options, destination, cancellationToken);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { message.Dispose(); }
        finally
        {
            if (preparedPayloadOwner is not null) preparedPayloadOwner.Dispose();
            else foreach (var attachment in ownedAttachments)
                CryptographicOperations.ZeroMemory(attachment.Content);
        }
    }
}
