using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public sealed partial class ProfileManagedAssetCapture
    {
        private Func<ProfileExportOutputRegistry.AssetPackProducer.RecordProducer, CancellationToken, Task>? actualClosedRecordConsumer;
        internal ProfileExportOutputRegistry.AssetPackProducer ActualCapturePack
        {
            get
            {
                lock (gate)
                { if (capturedUnion is null || sealedBody || outer is not null || body is not null) throw ManagedAssetHeld(); return pack ?? throw ManagedAssetHeld(); }
            }
        }
        internal void BindActualClosedRecordObserver(
            Func<ProfileExportOutputRegistry.AssetPackProducer.RecordProducer, CancellationToken, Task> consumer)
        {
            ArgumentNullException.ThrowIfNull(consumer);
            mailRead.RequireCurrentOwnership(store.ProfileMutationParticipant ?? throw ManagedAssetHeld(), store);
            lock (gate)
            {
                if (capturedUnion is null || sealedBody || outer is not null || body is not null || actualClosedRecordConsumer is not null)
                    throw ManagedAssetHeld();
                actualClosedRecordConsumer = consumer;
            }
        }
    }
}
