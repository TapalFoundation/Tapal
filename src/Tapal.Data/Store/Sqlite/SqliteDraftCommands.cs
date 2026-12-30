using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<QueuedMailOperation> SaveDraftOperationAsync(
        QueuedMailOperation operation, string draftFolderId, CancellationToken cancellationToken)
    {
        // Compatibility callers can receive success only for an acknowledged
        // historical local save. Pending/held work must never be replayed here.
        var result = await PublishDraftOperationAsync(operation, draftFolderId, cancellationToken);
        if (result.Kind is DraftPublicationWriteKind.Committed or DraftPublicationWriteKind.AlreadyCommitted)
            return operation;
        throw new DraftPublicationRefusedException(result);
    }
}
