// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Closed owner port around the single existing row/index/join/replay engine.
    // The original registered current source itself implements it. No wrapper,
    // parsed result, callback receipt or caller-selected path issues an owner.
    // Genuine historical issuance and episode wire/asset framing remain required;
    // this interface does not turn a historical result into a current source.
    private interface IActualPortableSqlCaptureSource
    {
        SqliteLocalMailStore Store { get; }
        ProfileExportOutputRegistry Registry { get; }
        IReadOnlyList<PortableMailCaptureOwner.TableSlot> Tables { get; }
        int SourceCatalog { get; }
        bool UsesTrackedSendSyntax { get; }
        ProfileSqlBorrowedRead Logical { get; }
        Func<ProfileCaptureSqlRelationObservation, CancellationToken, Task>? RelationObserver { get; }
        ProfileExportAssetLedger.SourceSlot MailboxSqlSlot { get; }
        ProfileExportAssetLedger.SourceSlot PhotoSqlSlot { get; }
        void RequireRegisteredOwner();
        void RequireSourceRead();
        void RequireActualCurrentResult(SourceSnapshotResult actual);
        ProfileLogicalSqlSection RequireCompletedSourceSection();
        ProfileExportReferenceSpool ReserveExactRowSpool();
        bool MatchesActualWriterConfiguration(long mode, string? capturedKey);
        bool MatchesActualWriterConfiguration(long mode, ReadOnlySpan<byte> actual,
            ProfileLogicalSqlTextEncoding encoding);
        Task EnsureTableHeaderAsync(PortableMailCaptureOwner.TableSlot slot,
            ProfileTransferQueuedProjection control, CancellationToken token);
        void RecordBody(Exception error);
        void RecordRetirement(Exception error);
        void RecordCaptureObservationFailure(Exception error);
    }

    private sealed partial class PortableMailCaptureOwner
    {
        // Original current capture declares the new portable grammar; this is
        // independent of the observed physical SQL catalogue.
        private const bool UsesTrackedSendSyntax = true;
        SqliteLocalMailStore IActualPortableSqlCaptureSource.Store => Store;
        ProfileExportOutputRegistry IActualPortableSqlCaptureSource.Registry => registry;
        IReadOnlyList<TableSlot> IActualPortableSqlCaptureSource.Tables => tables;
        int IActualPortableSqlCaptureSource.SourceCatalog => SqliteSchema.CurrentVersion;
        bool IActualPortableSqlCaptureSource.UsesTrackedSendSyntax => UsesTrackedSendSyntax;
        ProfileSqlBorrowedRead IActualPortableSqlCaptureSource.Logical => logical ?? throw ProfileSqlOwnership();
        Func<ProfileCaptureSqlRelationObservation, CancellationToken, Task>?
            IActualPortableSqlCaptureSource.RelationObserver => capturedRelationConsumer;
        ProfileExportAssetLedger.SourceSlot IActualPortableSqlCaptureSource.MailboxSqlSlot =>
            new(0, ProfileExportAssetLedger.RootKind.ManagedMailboxBlob, ProfileExportAssetLedger.CarrierKind.Sql);
        ProfileExportAssetLedger.SourceSlot IActualPortableSqlCaptureSource.PhotoSqlSlot =>
            new(1, ProfileExportAssetLedger.RootKind.ContactPhotoCache, ProfileExportAssetLedger.CarrierKind.Sql);
        void IActualPortableSqlCaptureSource.RequireRegisteredOwner() => Store.RequirePortableMailOwner(this);
        void IActualPortableSqlCaptureSource.RequireSourceRead() =>
            read.RequireCurrentOwnership(Store.ProfileMutationParticipant ?? throw ProfileSqlOwnership(), Store);
        void IActualPortableSqlCaptureSource.RequireActualCurrentResult(SourceSnapshotResult actual) =>
            RequireExactAssociationResult(actual);
        private void RequireExactAssociationResult(SourceSnapshotResult actual)
        {
            if (!ReferenceEquals(actual, result) || !ReferenceEquals(actual, source?.Result))
                throw ProfileSqlOwnership();
        }
        ProfileLogicalSqlSection IActualPortableSqlCaptureSource.RequireCompletedSourceSection()
        {
            var actual = result ?? throw ProfileSqlOwnership();
            RequireExactAssociationResult(actual);
            var section = actual.ProfileSql;
            if (section.ReadState != ProfileLogicalSqlReadState.Complete || section.Fault is not null ||
                !ReferenceEquals(section, ObservedSqlSection)) throw ProfileSqlOwnership();
            return section;
        }
        ProfileExportReferenceSpool IActualPortableSqlCaptureSource.ReserveExactRowSpool() =>
            registry.ReserveReferenceSpool();
        bool IActualPortableSqlCaptureSource.MatchesActualWriterConfiguration(long mode, string? capturedKey) =>
            Store.blobStore.MatchesCapturedWriterConfiguration(mode, capturedKey);
        bool IActualPortableSqlCaptureSource.MatchesActualWriterConfiguration(long mode, ReadOnlySpan<byte> actual,
            ProfileLogicalSqlTextEncoding encoding) => Store.blobStore.MatchesCapturedWriterConfiguration(mode, actual, encoding);
        Task IActualPortableSqlCaptureSource.EnsureTableHeaderAsync(TableSlot slot,
            ProfileTransferQueuedProjection control, CancellationToken token) => EnsureTableHeaderAsync(slot, control, token);
        void IActualPortableSqlCaptureSource.RecordBody(Exception error) => RecordBody(error);
        void IActualPortableSqlCaptureSource.RecordRetirement(Exception error) => RecordRetirement(error);
        void IActualPortableSqlCaptureSource.RecordCaptureObservationFailure(Exception error) =>
            RecordCaptureObservationFailure(error);
    }
}
