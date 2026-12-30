using Tapal.Core.Contracts;

namespace Tapal.Platform;

public sealed partial class ProfileTransferValidatedPayload
{
    private ProfileTransferRestoreInputSession? actualRestoreSession;
    private FileStream? actualRestoreStage;
    private RestoreCopiedRead? actualRestoreRead;
    private Task? actualRestoreStageClose;
    internal bool ActualRestoreStageRetirementConfirmed { get; private set; }
    internal void BindActualRestoreStage(ProfileTransferRestoreInputSession session, FileStream actual)
    {
        session.RequirePayload(this);
        if (actualRestoreSession is not null || !ReferenceEquals(plaintextStage, actual)) throw new InvalidOperationException("The actual typed plaintext stage is held.");
        actualRestoreSession = session; actualRestoreStage = actual;
    }
    internal RestoreCopiedRead IssueActualRestoreCopiedRead(ProfileTransferRestoreInputSession session, byte[] actualOwnedBuffer)
    {
        session.RequirePayload(this);
        if (!ReferenceEquals(actualRestoreSession, session) || actualRestoreRead is not null || actualRestoreStage is null)
            throw new InvalidOperationException("The actual typed plaintext reader is held.");
        actualRestoreRead = new(this, session, actualRestoreStage, actualOwnedBuffer);
        return actualRestoreRead;
    }
    private Task RetireActualRestoreStageAsync() => actualRestoreStageClose ??= RetireActualRestoreStageCoreAsync();
    private async Task RetireActualRestoreStageCoreAsync()
    {
        if (actualRestoreRead is { } read) await read.JoinBorrowedMemoryAsync().ConfigureAwait(false);
        if (actualRestoreStage is { } stage) await stage.DisposeAsync().ConfigureAwait(false);
        actualRestoreStage = null; plaintextStage = null; actualRestoreRead = null;
        ActualRestoreStageRetirementConfirmed = true;
    }

    // This privately issued copied bridge receives its real FileStream from the
    // source-created payload, not a caller. Native IO sees only the session's
    // independently admitted buffer; codec offered destinations are copied
    // synchronously after the real noncancelable read task settles.
    internal sealed class RestoreCopiedRead(ProfileTransferValidatedPayload payload,
        ProfileTransferRestoreInputSession session, FileStream actualStage, byte[] actualOwnedBuffer)
        : IProfileTransferCaptureArchiveCopiedSource
    {
        private Task<int>? actualRead;
        private Task? join;
        private bool busy, closing;
        private long position;
        internal void Reset()
        {
            session.RequirePayload(payload);
            if (busy || closing || actualRead is { IsCompleted: false }) throw new InvalidOperationException("The actual copied payload read is held.");
            position = 0; actualStage.Position = 0;
        }
        public async Task<int> ReadCopiedAsync(Memory<byte> offeredControl, CancellationToken token)
        {
            session.RequirePayload(payload); token.ThrowIfCancellationRequested();
            if (busy || closing || offeredControl.Length == 0) throw new InvalidOperationException("The actual copied payload read is held.");
            busy = true;
            try
            {
                var amount = (int)Math.Min(Math.Min(offeredControl.Length, actualOwnedBuffer.Length), payload.Item.PlaintextLength - position);
                if (amount == 0) return 0;
                if (amount < 0) throw new InvalidDataException("The actual typed payload read passed its manifest bound.");
                var read = actualStage.ReadAsync(actualOwnedBuffer.AsMemory(0, amount), CancellationToken.None).AsTask();
                actualRead = read;
                var n = await read.ConfigureAwait(false);
                if (n <= 0 || n > amount) throw new EndOfStreamException("The actual typed plaintext payload is truncated.");
                actualOwnedBuffer.AsMemory(0, n).CopyTo(offeredControl); position = checked(position + n);
                return n;
            }
            finally { busy = false; }
        }
        internal Task<int> ReadForPackAsync(Memory<byte> offeredControl, CancellationToken token) => ReadCopiedAsync(offeredControl, token);
        public Task JoinBorrowedMemoryAsync() => join ??= JoinActualAsync();
        private async Task JoinActualAsync()
        {
            closing = true;
            if (actualRead is { } task) try { await task.ConfigureAwait(false); } catch (Exception) { /* actual IO settled body A */ }
            if (busy) throw new InvalidOperationException("The actual payload copy has not settled its offered destination.");
        }
    }
}
