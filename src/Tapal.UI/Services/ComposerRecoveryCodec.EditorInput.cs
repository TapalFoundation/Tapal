// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.App.Services;

internal static partial class ComposerRecoveryCodec
{
    // Generated capture time, content-format version and main CAS revision are
    // not entered editor values. Equal input still requires the SAME real draft
    // identity and every raw field/attachment byte, and neither prepared nor
    // retired state. Callers preserve the actual durable source metadata rather
    // than rewriting it to a provisional builder timestamp.
    internal static bool SameUnpreparedEnteredInput(ComposerRecoverySnapshot left,
        ComposerRecoverySnapshot right) =>
        left.RecoveryId is not null && left.RecoveryId == right.RecoveryId &&
        !left.IsRetired && !right.IsRetired && left.PreparedSend is null && right.PreparedSend is null &&
        left.PreparedDraft is null && right.PreparedDraft is null &&
        left.PreparedScheduledSend is null && right.PreparedScheduledSend is null &&
        !left.TrackRepliesForPreparedSend && !right.TrackRepliesForPreparedSend &&
        SameEditorPayload(left, right);

    internal static bool SameEditorPayload(ComposerRecoverySnapshot replacement, ComposerRecoverySnapshot current)
    {
        using var replacementUse = ComposerRecoveryAttachmentOutput.BorrowActualBytes(replacement);
        try
        {
            using var currentUse = ComposerRecoveryAttachmentOutput.BorrowActualBytes(current);
            try
            {
                if (replacement.From != current.From || replacement.To != current.To ||
                    replacement.Cc != current.Cc || replacement.Bcc != current.Bcc ||
                    replacement.Subject != current.Subject || replacement.Body != current.Body ||
                    replacement.RecipientDefaults != current.RecipientDefaults ||
                    replacement.Attachments.Count != current.Attachments.Count) return false;
                for (var index = 0; index < current.Attachments.Count; index++)
                {
                    var original = current.Attachments[index];
                    var candidate = replacement.Attachments[index];
                    if (original.FileName != candidate.FileName || original.ContentType != candidate.ContentType ||
                        !original.Content.AsSpan().SequenceEqual(candidate.Content)) return false;
                }
                return true;
            }
            catch (Exception error)
            { replacementUse?.RecordBodyFailure(error); currentUse?.RecordBodyFailure(error); throw; }
        }
        catch (Exception error) { replacementUse?.RecordBodyFailure(error); throw; }
    }
}
