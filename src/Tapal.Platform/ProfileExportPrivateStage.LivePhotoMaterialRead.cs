using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

public sealed partial class ProfileExportPrivateStage
{
    // A real Spool checkpoint/lookup command may read only its already written
    // material prefix. No descriptor escapes and the appendable tape is never
    // declared frozen. Every native read/flush is held by the actual Invocation.
    internal Task<int> ReadAppendablePhotoMaterialChunkAsync(PhotoContextSpool actual,
        long exactPrefixEnd, long offset, Memory<byte> borrowedDestination, CancellationToken token)
    {
        RequirePrivateContextCommand(actual); RequireNotCurrentProducer();
        actual.RequireLiveClosedImageStageRead(this, exactPrefixEnd);
        Admission<int> admitted;
        lock (gate)
        {
            RequireAdmission(token);
            if (privateContextTape != 4 || !created || referenceReading || sealedStage || seal is not null ||
                exactPrefixEnd < 0 || exactPrefixEnd > written || offset < 0 || offset > exactPrefixEnd ||
                borrowedDestination.Length <= 0 || borrowedDestination.Length > ProfileTransferEnvelopeLimits.PlaintextChunkBytes)
                throw Unavailable();
            admitted = ReserveLocked(frame => ReadAppendablePhotoMaterialActualAsync(frame, actual,
                exactPrefixEnd, offset, borrowedDestination, token));
        }
        admitted.Start.TrySetResult(); return admitted.Actual;
    }

    private async Task<int> ReadAppendablePhotoMaterialActualAsync(Invocation frame, PhotoContextSpool actual,
        long exactPrefixEnd, long offset, Memory<byte> borrowedDestination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); actual.RequireLiveClosedImageStageRead(this, exactPrefixEnd);
        var actualFile = file ?? throw Unavailable();
        long appendEnd; lock (gate) appendEnd = written;
        if (actualFile.Length != appendEnd || actualFile.Position != appendEnd || exactPrefixEnd > appendEnd)
            throw Unavailable();
        Exception? body = null, retirement = null; var amount = 0;
        try
        {
            frame.ActualFlush = actualFile.FlushAsync(CancellationToken.None);
            await frame.ActualFlush.ConfigureAwait(false);
            if (actualFile.Length != appendEnd || actualFile.Position != appendEnd) throw Unavailable();
            // This prefix boundary is an actual checkpoint, not native EOF:
            // later deferred metadata may already follow it on the same tape.
            if (offset < exactPrefixEnd)
            {
                actualFile.Position = offset;
                var count = (int)Math.Min(borrowedDestination.Length, exactPrefixEnd - offset);
                frame.ActualRead = actualFile.ReadAsync(chunk.Bytes.AsMemory(0, count), CancellationToken.None);
                amount = await frame.ActualRead.ConfigureAwait(false);
                if (amount <= 0 || amount > count || actualFile.Position != checked(offset + amount) ||
                    actualFile.Length != appendEnd) throw new EndOfStreamException("The private image prefix is truncated.");
            }
        }
        catch (Exception error) { body = error; RecordBodyFailure(error); }
        finally
        {
            // Restore only after the retained actual flush/read has settled.
            // A failed restoration is cached physical B and prevents reuse.
            try
            {
                actualFile.Position = appendEnd;
                if (actualFile.Position != appendEnd || actualFile.Length != appendEnd) throw Unavailable();
            }
            catch (Exception error) { retirement = error; RecordRetirementFailure(error); }
        }
        if (body is not null) ExceptionDispatchInfo.Capture(body).Throw();
        if (retirement is not null) ExceptionDispatchInfo.Capture(retirement).Throw();
        // Native IO never borrows the caller destination; copying occurs only
        // after successful settlement and restoration of the real append end.
        if (amount != 0) chunk.Bytes.AsSpan(0, amount).CopyTo(borrowedDestination.Span);
        return amount;
    }
}
