using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Narrow actual Undo open/retirement path. Ordinary original read/write
    // helpers retain their current behavior and overloads.
    private async Task<SqliteConnection> OpenExistingOriginalUndoConnectionAsync(bool readOnly,CancellationToken cancellationToken)
    {
        SqliteRuntime.Initialize();SqliteConnection? connection=null;Exception? first=null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if(!File.Exists(options.DatabasePath))throw new InvalidDataException("The existing original Undo database is unavailable.");
            string? key=null;
            if(options.EncryptAtRest)
            {
                if(secretStore is null)throw new InvalidOperationException("The existing original Undo key store is unavailable.");
                key=await secretStore.ReadAsync(options.EncryptionKeyName,cancellationToken);
                if(string.IsNullOrWhiteSpace(key))throw new InvalidOperationException("The existing original Undo database key is unavailable.");
            }
            connection=AcquireProfileSqlPhysicalResource(() => new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=options.DatabasePath,Pooling=false,
                    Mode=readOnly?SqliteOpenMode.ReadOnly:SqliteOpenMode.ReadWrite}.ToString()));
            await connection.OpenAsync(cancellationToken);
            if(options.EncryptAtRest)
            {
                if(!await derivedKeyCache.TryKeyExistingAsync(connection,options.DatabasePath,key!,cancellationToken))
                    await ExecuteNonQueryAsync(connection,$"PRAGMA key = '{EscapePragmaString(key!)}';",cancellationToken);
                await VerifyEncryptionAvailableAsync(connection,cancellationToken);
            }
            await ExecuteNonQueryAsync(connection,"PRAGMA foreign_keys = ON;",cancellationToken);
            if(readOnly)await ExecuteNonQueryAsync(connection,"PRAGMA query_only = ON;",cancellationToken);
            else RestrictLocalStorePermissions();
            var result=connection;connection=null;return result;
        }
        catch(Exception error){first=error; ProfileMutationDomain.RecordCurrentBodyFailure(error);}
        finally
        {
            if(first is not null)try{derivedKeyCache.Clear();}catch(Exception error){first??=error;}
            if(connection is not null)try{await RetireProfileSqlResourceAsync(connection);}catch(Exception error){first??=error;}
        }
        ExceptionDispatchInfo.Capture(first!).Throw();throw new InvalidOperationException("Unreachable original Undo open.");
    }
}
