// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Buffers.Binary;
using Innvt.Framework.Chat.Abstractions;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private sealed partial class SqlAssociationLedger
    {
        // Called only by the original CopyPageAsync after the complete original
        // page and every row have passed semantic validation, before omission.
        // Existing Invocation.Child and incoming source/registry lifetimes own
        // the real callback Task. No new store, source query or row hash exists.
        private async Task ObservePeerMembershipPageAsync(Invocation frame,
            ProfileSqlBorrowedRead retained, PagePlan plan)
        {
            if (owner.RelationObserver is null ||
                ProfileTransferSqlCarrierPolicy.CapturedPeerKind(plan.Table.Name) is not { } kind) return;
            owner.RequireSourceRead();
            if (!ReferenceEquals(retained, owner.Logical) || plan.Catalog is not (100 or 101 or 102 or 103 or 104 or 105 or 106 or 107 or 108 or 109 or 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog) ||
                !PeerChatInputFormats.IsNonzeroLowercaseHex32(retained.ObservedEpoch)) throw ProfileSqlOwnership();
            foreach (var row in plan.Rows)
            {
                owner.RequireSourceRead();
                Cell Field(string name)
                {
                    for (var index = 0; index < plan.Table.Columns.Count; index++)
                        if (plan.Table.Columns[index].Name == name) return row.Cells[index];
                    throw new ProfileSqlMalformedException();
                }
                string id, incarnation; string? parent = null; var removed = false;
                if (kind == ProfileTransferCapturePeerKind.Store)
                {
                    var singleton = Field("id");
                    if (singleton.Kind != ProfileLogicalSqlCellKind.Integer || singleton.Number != 1 ||
                        row.Ordinal != 0) throw new ProfileSqlMalformedException();
                    id = retained.ObservedEpoch!;
                    incarnation = CopyPeerHex(plan, Field("namespace"));
                }
                else
                {
                    id = CopyPeerHex(plan, Field("id"));
                    incarnation = CopyPeerHex(plan, Field("incarnation"));
                    if (kind == ProfileTransferCapturePeerKind.Conversation)
                        parent = CopyPeerHex(plan, Field("account_id"));
                    else if (kind == ProfileTransferCapturePeerKind.Message)
                        parent = CopyPeerHex(plan, Field("conversation_id"));
                    var removal = Field("removed_at_utc");
                    if (removal.Kind != ProfileLogicalSqlCellKind.Null &&
                        (removal.Kind != ProfileLogicalSqlCellKind.TextBytes || removal.Length == 0))
                        throw new ProfileSqlMalformedException();
                    removed = removal.Kind != ProfileLogicalSqlCellKind.Null;
                }
                // Parent row IDs remain inert when a child is seen first.
                // Only complete same-input typed membership resolves the chain.
                var observation = new ProfileCaptureSqlRelationObservation(
                    ProfileCaptureSqlRelationKind.PeerMembership, plan.Table.Ordinal, row.Ordinal, 0, 0,
                    KnownTableId: CaptureKnownTable(plan.Table))
                {
                    PeerMembership = new(kind, plan.Page, row.RowId, id, incarnation, parent, removed, plan.Catalog)
                };
                await ObserveCaptureAsync(frame, observation, CancellationToken.None).ConfigureAwait(false);
                owner.RequireSourceRead();
            }
        }
        private static string CopyPeerHex(PagePlan plan, Cell cell)
        {
            var width = plan.Encoding == ProfileLogicalSqlTextEncoding.Utf8 ? 1 : 2;
            if (cell.Kind != ProfileLogicalSqlCellKind.TextBytes || cell.Length != 32 * width)
                throw new ProfileSqlMalformedException();
            var raw = plan.Borrowed.Span.Slice(cell.Offset, cell.Length);
            Span<char> text = stackalloc char[32];
            for (var index = 0; index < text.Length; index++)
                text[index] = width == 1 ? (char)raw[index] :
                    plan.Encoding == ProfileLogicalSqlTextEncoding.Utf16LittleEndian
                    ? (char)BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(2 * index, 2))
                    : (char)BinaryPrimitives.ReadUInt16BigEndian(raw.Slice(2 * index, 2));
            // Bounded original wire decode; the one shared pure format owner
            // supplies the shape rule, without transport or current authority.
            var copied = new string(text);
            if (!PeerChatInputFormats.IsNonzeroLowercaseHex32(copied)) throw new ProfileSqlMalformedException();
            return copied;
        }
    }
}
