using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed partial class SqliteLocalTaskStore
{
    // New private consumer entry. Ordinary ReadProfileTaskSnapshotAsync and every
    // existing create/migrate/query/update/notification body remain unchanged.
    // The real store/read identity is checked before composing this exact TaskSqlRead.
    internal async Task<ProfileTransferTaskSqlMetadata> CaptureTaskForPortableTransferAsync(
        ProfileMutationReadLease actualRead,ProfilePhysicalResourceLoan actualOutputResources,
        Func<IReadOnlyList<ProfileTransferTaskSqlRow>,ProfileTransferDocumentProjection,CancellationToken,Task> retainedRowConsumer,
        Func<ProfileTransferTaskSqlMetadata,ProfileTransferDocumentProjection,CancellationToken,Task> retainedMetadataConsumer,
        CancellationToken token, TaskCreationCapture? capturedCreationRelations = null)
    {
        var actualCreationRelations = capturedCreationRelations is null ? null :
            capturedCreationRelations as TaskCreationCaptureReceiver ?? throw new TaskSqlOwnershipException();
        ArgumentNullException.ThrowIfNull(actualRead);ArgumentNullException.ThrowIfNull(actualOutputResources);
        ArgumentNullException.ThrowIfNull(retainedRowConsumer);ArgumentNullException.ThrowIfNull(retainedMetadataConsumer);
        IProfileMutationParticipant participant;
        lock(taskProfileGate)participant=taskProfileParticipant??throw new TaskSqlOwnershipException();
        ProfileMutationDomain.RequireConfiguredParticipant(participant,this);actualRead.RequireCurrentOwnership(participant,this);
        actualCreationRelations?.RequireExactCapture(this, actualRead, actualOutputResources);
        TaskSqlRead? retained=null;
        var temporaries=new PortableTaskTemporaryGroup(error=>
        {
            var actual=retained??throw new TaskSqlOwnershipException();
            actual.RecordRetirement(error);actual.Physical.RecordRetirementFailure(error);
        });
        async Task ConsumeActualPage(ProfileLogicalSqlTable table,ReadOnlyMemory<byte> borrowedFrame)
        {
            var actual=retained??throw new TaskSqlOwnershipException();RequireTaskSqlRead(actual);
            if (actualCreationRelations is not null)
            {
                var actualTable = false;
                foreach (var observed in actual.Tables)
                    if (ReferenceEquals(observed.PageSchema, table)) { actualTable = true; break; }
                if (!actualTable) throw new TaskSqlOwnershipException();
                actualCreationRelations.ReserveActualPage(actual, table, borrowedFrame.Length);
            }
            var owner=new ProfileTransferDocumentProjection(error=>actual.Record(error,PortableTaskSourceFault(error,ProfileLogicalSqlFault.Read)),
                error=>{actual.RecordRetirement(error);actual.Physical.RecordRetirementFailure(error);},actualOutputResources.RecordRetirementFailure);
            actualOutputResources.Retain(owner); // Exact output receiver before parsing or text factories.
            Exception? first=null;
            try
            {
                if (actualCreationRelations is not null)
                    actualCreationRelations.BeginActualProjection(actual, owner);
                temporaries.Register(owner.CaptureTemporaryRetirement); // Actual group's lower prerequisite already retained before DB effects.
                var rows=ProfileTransferDocumentArchiveCodec.ProjectTaskPage(owner,table,actual.TextEncoding??throw new TaskSqlOwnershipException(),borrowedFrame,token);
                await owner.ConsumeAsync(async()=>
                {
                    try
                    {
                        var actualRows = actualCreationRelations is null ? rows : actualCreationRelations.ResolveActualPage(
                            actual, table, rows, owner, token);
                        await retainedRowConsumer(actualRows,owner,token).ConfigureAwait(false);
                        if (actualCreationRelations is not null)
                            actualCreationRelations.ConfirmActualPageWritten(actual, owner);
                    }
                    catch(Exception error){actual.Record(error,ProfileLogicalSqlFault.Consumer);throw;}
                }).ConfigureAwait(false);
            }
            catch(Exception error){first=error;owner.RecordBodyFailure(error);}
            finally
            {
                try{await temporaries.RetireAsync(owner.CaptureTemporaryRetirement).ConfigureAwait(false);}catch(Exception error){first??=error;}
                // The consumer must join its actual borrowed-memory work before
                // return. This closes only its exact output owner; failed cached B
                // stays in that loan, never a raw repeated zero attempt.
                try
                {
                    var actualProjectionClose = actualOutputResources.RetireAsync(owner);
                    if (actualCreationRelations is not null)
                        actualCreationRelations.RetainActualProjectionClose(actual, owner, actualProjectionClose);
                    await actualProjectionClose.ConfigureAwait(false);
                    if (actualCreationRelations is not null)
                        actualCreationRelations.CompleteActualPage(actual, owner);
                }
                catch(Exception error){first??=error;}
            }
            if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
        }
        var actualSource=new TaskSqlRead(this,actualRead,participant,ConsumeActualPage);retained=actualSource;
        if (actualCreationRelations is not null)
            actualCreationRelations.BindActualSource(actualSource, () => RequireTaskSqlRead(actualSource));
        actualRead.RetainPhysicalOwner(actualSource.Physical);
        actualSource.Physical.Retain(temporaries); // Before actual descriptor/native/key/connection factories.
        return await actualRead.RunRetainedAsync(participant,this,async()=>
        {
        var source=await ReadProfileTaskSnapshotCoreAsync(actualSource,token).ConfigureAwait(false);
        if (actualCreationRelations is not null)
            actualCreationRelations.ConfirmActualSource(actualSource, source);
        // The actual read's registered producer remains live through metadata
        // consumer drain, even after the Core confirms its lower SQL close.
        // The existing producer returns its actual read/commit/retirement history.
        // No new SQL read, helper factory, migration or legacy import is admitted.
        if (actualCreationRelations is not null)
            actualCreationRelations.ReserveActualMetadata(actualSource, source);
        var metadataOwner=new ProfileTransferDocumentProjection(error=>actualSource.Record(error,PortableTaskSourceFault(error,ProfileLogicalSqlFault.Schema)),
            actualOutputResources.RecordRetirementFailure,actualOutputResources.RecordRetirementFailure);
        actualOutputResources.Retain(metadataOwner);Exception? metadataFirst=null;ProfileTransferTaskSqlMetadata? metadata=null;
        try
        {
            metadata=ProfileTransferDocumentArchiveCodec.ProjectTaskMetadata(metadataOwner,ObserveTaskMetadata(source));
            await metadataOwner.ConsumeAsync(async()=>
            {
                try{await retainedMetadataConsumer(metadata,metadataOwner,token).ConfigureAwait(false);}
                catch(Exception error){actualSource.Record(error,ProfileLogicalSqlFault.Consumer);throw;}
            }).ConfigureAwait(false);
        }
        catch(Exception error){metadataFirst=error;metadataOwner.RecordBodyFailure(error);}
        finally
        {
            try{await metadataOwner.CaptureTemporaryRetirement.DisposeAsync().ConfigureAwait(false);}catch(Exception error){metadataFirst??=error;}
            try{await actualOutputResources.RetireAsync(metadataOwner).ConfigureAwait(false);}catch(Exception error){metadataFirst??=error;}
        }
        if(metadataFirst is not null)ExceptionDispatchInfo.Capture(metadataFirst).Throw();return metadata!;
        },token).ConfigureAwait(false);
    }
    private static ProfileLogicalSqlFault PortableTaskSourceFault(Exception error,ProfileLogicalSqlFault fallback)=>
        error is ProfileTransferTaskUnsupportedSchemaException?ProfileLogicalSqlFault.UnsupportedCatalog:TaskSqlClassify(error,fallback);
    private static ProfileTransferTaskSqlMetadata ObserveTaskMetadata(ProfileTaskSqlSnapshot source)
    {
        // Exception details remain structurally absent; only actual presence and
        // count are observed. Schema/content hashes remain inert data, not grants.
        var schema=source.Schema.Select(s=>new ProfileTransferTaskSqlSchemaObject(s.Name,s.Kind,s.Table,s.RootPage,s.Sql)).ToArray();
        var tables=source.Tables.Select(t=>
        {
            var o=t.Observation;
            return new ProfileTransferTaskSqlTableObservation(t.PageSchema.Ordinal,t.PageSchema.Name,t.PhysicalKind,t.PageSchema.SchemaSha256,
                t.PageSchema.HasSourceRowId,(byte)t.ObservationState,Array.AsReadOnly(t.ObservedColumns.Select(c=>
                    new ProfileTransferTaskSqlColumn(c.Name,c.DeclaredType,c.PrimaryKeyOrder,c.NotNull,c.Hidden,c.DefaultSql)).ToArray()),
                o.ObservedRowCount,o.ObservedRawBytes,o.DeliveredRowCount,o.DeliveredPageCount,o.DeliveredEncodedBytes,
                o.DirectBlobCarrierCount,o.SerializedOrInlineCarrierCount,o.DeliveredPageSequenceSha256,
                ProfileTransferDocumentArchiveCodec.IsDerivedTaskTable(t.PageSchema.Name));
        }).ToArray();
        return new((byte)source.ReadState,source.Fault.HasValue?(byte)source.Fault.Value:null,(byte)source.StoragePresence,
            source.TextEncoding.HasValue?(byte)source.TextEncoding.Value:null,source.UserVersion,source.ActualReadCommitKnown,
            Array.AsReadOnly(schema),Array.AsReadOnly(tables),source.FirstFailure is null?ProfileTransferDocumentExcludedPresence.Absent:
                ProfileTransferDocumentExcludedPresence.Present,source.RetirementFailures.Count);
    }
    // Only exact actual memory barriers can enter this private finite registry.
    // It has no source read admission and never waits on the encompassing TaskSqlRead.
    // Successful page barriers are pruned; failed exact fields/tasks/B stay held.
    private sealed class PortableTaskTemporaryGroup(Action<Exception> observer):IAsyncDisposable
    {
        private readonly object gate=new();
        private readonly Dictionary<IAsyncDisposable,Task?> members=new(64,ReferenceEqualityComparer.Instance);
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IAsyncDisposable,Task> attempts=new();
        private Task? close;private Exception? failure;
        internal void Register(IAsyncDisposable actual)
        {
            lock(gate)
            {
                if(close is not null||failure is not null||members.Count>=64||members.ContainsKey(actual))throw new TaskSqlOwnershipException();
                members.Add(actual,null);
            }
        }
        private void Record(Exception error)
        {lock(gate)failure??=error;try{observer(error);}catch{/* Exact B already retained in this actual lower prerequisite. */}}
        internal Task RetireAsync(IAsyncDisposable actual)
        {
            TaskCompletionSource completion;
            lock(gate)
            {
                if(attempts.TryGetValue(actual,out var known))return known;
                if(!members.ContainsKey(actual))throw new TaskSqlOwnershipException();
                completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
                attempts.Add(actual,completion.Task);members[actual]=completion.Task;
            }
            _=RetireCoreAsync(actual,completion);return completion.Task;
        }
        private async Task RetireCoreAsync(IAsyncDisposable actual,TaskCompletionSource completion)
        {
            try{await actual.DisposeAsync().ConfigureAwait(false);lock(gate)members.Remove(actual);completion.TrySetResult();}
            catch(Exception error){Record(error);completion.TrySetException(error);}
        }
        public ValueTask DisposeAsync()
        {
            TaskCompletionSource completion;IAsyncDisposable[] retained;
            lock(gate)
            {
                if(close is not null)return new(close);
                retained=members.Keys.ToArray();completion=new(TaskCreationOptions.RunContinuationsAsynchronously);close=completion.Task;
            }
            _=CloseCoreAsync(retained,completion);return new(completion.Task);
        }
        private async Task CloseCoreAsync(IAsyncDisposable[] retained,TaskCompletionSource completion)
        {
            Exception? first=null;
            try
            {
                foreach(var actual in retained)try{await RetireAsync(actual).ConfigureAwait(false);}catch(Exception error){first??=error;}
                lock(gate)first=failure??first;if(first is not null)throw first;completion.TrySetResult();
            }
            catch(Exception error){Record(error);completion.TrySetException(error);}
        }
    }
}
