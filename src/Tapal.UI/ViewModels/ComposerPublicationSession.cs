using Tapal.App.Services;

namespace Tapal.App.ViewModels;

internal sealed record ComposerSendIntent(TimeSpan Delay, bool IsSendLater, bool TrackReplies,
    ComposerPublicationStamp Stamp, long TrackingIntentRevision, long IdentityIntentRevision, long EditorRevision);

// Owns the editable draft's identity and revision across asynchronous publication.
// The view model remains the binding surface and applies presentation outcomes.
internal sealed class ComposerPublicationSession
{
    private long recoveryEpoch;
    private long contentRevision;
    private string recoveryId = Guid.NewGuid().ToString("N");
    private ComposerSendIntent? pendingSendIntent;
    private ComposerPublicationStamp pendingSendStamp;

    internal string RecoveryId
    {
        get => recoveryId;
        set => recoveryId = value;
    }

    internal long RecoveryEpoch => Interlocked.Read(ref recoveryEpoch);
    internal long ContentRevision => Interlocked.Read(ref contentRevision);

    internal long AdvanceRecoveryEpoch()
    {
        var advanced = Interlocked.Increment(ref recoveryEpoch);
        pendingSendIntent = null;
        return advanced;
    }

    internal void NoteContentChanged()
    {
        Interlocked.Increment(ref contentRevision);
        pendingSendIntent = null;
    }

    internal ComposerPublicationStamp CaptureStamp() =>
        new(recoveryId, RecoveryEpoch, ContentRevision);

    internal bool IsCurrent(ComposerPublicationStamp stamp) =>
        stamp.RecoveryId == recoveryId && stamp.RecoveryEpoch == RecoveryEpoch &&
        stamp.ContentRevision == ContentRevision;

    internal ComposerSendIntent? PendingSendIntent
    {
        get => pendingSendIntent is not null && IsCurrent(pendingSendStamp) ? pendingSendIntent : null;
        set
        {
            pendingSendIntent = value;
            if (value is not null) pendingSendStamp = CaptureStamp();
        }
    }

    // Capture all data used to prepare a draft before the first destination or
    // account lookup. DraftRequestCapture owns bounded copies of attachment bytes.
    internal ComposerDraftPublicationCapture CaptureDraft(ComposeDraftViewModel composer, CancellationToken token)
    {
        var stamp = CaptureStamp();
        var request = ComposerDraftSaveCapture.Capture(composer, token);
        try
        {
            var snapshot = new ComposerRecoverySnapshot(
                ComposerRecoveryService.CurrentSchemaVersion, DateTimeOffset.UtcNow,
                composer.From, composer.To, composer.Cc, composer.Bcc,
                composer.Subject, composer.Body, [], RecoveryId: stamp.RecoveryId)
            {
                RecipientDefaults = composer.CaptureRecipientDefaults() ??
                    Tapal.Core.Domain.ComposerRecipientDefaultsState.Unproven(composer.Cc, composer.Bcc)
            };
            if (!IsCurrent(stamp)) throw new InvalidOperationException("The composer changed during draft capture.");
            return new ComposerDraftPublicationCapture(stamp, request, snapshot);
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }
}

internal readonly record struct ComposerPublicationStamp(string RecoveryId, long RecoveryEpoch, long ContentRevision);

internal sealed class ComposerDraftPublicationCapture(
    ComposerPublicationStamp stamp, Tapal.Core.Domain.DraftRequestCapture request,
    ComposerRecoverySnapshot snapshot) : IDisposable
{
    internal ComposerPublicationStamp Stamp { get; } = stamp;
    internal Tapal.Core.Domain.DraftRequestCapture Request { get; } = request;
    internal ComposerRecoverySnapshot Snapshot { get; } = snapshot;

    public void Dispose() => Request.Dispose();
}
