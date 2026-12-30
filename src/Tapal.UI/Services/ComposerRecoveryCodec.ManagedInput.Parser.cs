// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

internal static partial class ComposerRecoveryCodec
{
    private ref partial struct Parser
    {
        private ComposerRecoveryPreservedState PreservationReference()
        {
            Require(JsonTokenType.StartObject);
            // Probe only the bounded discriminator on a COPY of the original
            // reader. The original parser still owns every consumed token,
            // duplicate/closed-field rule, cancellation and attachment loan.
            var probe = reader;
            var depth = probe.CurrentDepth;
            var scanned = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (++scanned > MaximumTokens) throw Limit();
                if (!probe.Read() || probe.TokenType == JsonTokenType.EndObject && probe.CurrentDepth == depth)
                    throw Invalid();
                if (probe.TokenType != JsonTokenType.PropertyName || probe.CurrentDepth != depth + 1) continue;
                if (probe.ValueSpan.Length > 256 * 6) throw Limit();
                var name = probe.GetString() ?? throw Invalid();
                Scalar(name, 256, ct);
                if (name.ToLowerInvariant() != "schemaversion") continue;
                ct.ThrowIfCancellationRequested();
                if (!probe.Read() || probe.TokenType != JsonTokenType.Number || !probe.TryGetInt32(out var version))
                    throw Invalid();
                return version switch
                {
                    ComposerPreservedInputContract.ReferenceSchemaVersion => LegacyPreservationReference(),
                    ComposerManagedInputReferenceContract.SchemaVersion => ManagedPreservationReference(),
                    _ => throw Invalid()
                };
            }
        }

        private ComposerManagedInputReference ManagedPreservationReference()
        {
            Require(JsonTokenType.StartObject);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int schema = 0, format = 0;
            long revision = 0;
            string? identity = null, digest = null;
            ComposerManagedInputTransition? transition = null;
            while (Next() != JsonTokenType.EndObject)
            {
                var key = Property(seen); Next();
                switch (key)
                {
                    case "schemaversion": schema = Integer(); break;
                    case "archiverecordidentity": identity = ReferenceText(32); break;
                    case "archiverevision": revision = Long(); break;
                    case "archivepayloadsha256": digest = ReferenceText(64); break;
                    case "archiveformat": format = Integer(); break;
                    case "transition": transition = reader.TokenType == JsonTokenType.Null ? null : ManagedTransition(); break;
                    default: throw Invalid();
                }
            }
            if (seen.Count != 6 || identity is null || digest is null) throw Invalid();
            var reference = new ComposerManagedInputReference(schema, identity, revision, digest,
                (ComposerPreservedArchiveFormat)format, transition);
            ComposerManagedInputReferenceContract.Validate(reference, ct);
            return reference;
        }

        private ComposerManagedInputTransition ManagedTransition()
        {
            Require(JsonTokenType.StartObject);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? operation = null, mainId = null, guardDigest = null, targetDigest = null, pending = null;
            int intent = 0;
            int? contentVersion = null;
            long? mainRevision = null;
            long guardRevision = -1, targetArchiveRevision = 0;
            bool mainRetired = false;
            ComposerPreservedInputSlotToken? slot = null;
            while (Next() != JsonTokenType.EndObject)
            {
                var key = Property(seen); Next();
                switch (key)
                {
                    case "operationidentity": operation = ReferenceText(32); break;
                    case "intent": intent = Integer(); break;
                    case "expectedmainrecoveryid": mainId = reader.TokenType == JsonTokenType.Null ? null : ReferenceText(4096); break;
                    case "expectedmainrevision": mainRevision = reader.TokenType == JsonTokenType.Null ? null : Long(); break;
                    case "expectedmainretired": mainRetired = Boolean(); break;
                    case "guardsnapshotoriginalrevision": guardRevision = Long(); break;
                    case "guardsnapshotsha256": guardDigest = ReferenceText(64); break;
                    case "targetarchivepayloadsha256": targetDigest = ReferenceText(64); break;
                    case "targetarchiverevision": targetArchiveRevision = Long(); break;
                    case "slot": slot = reader.TokenType == JsonTokenType.Null ? null : ManagedSlotToken(); break;
                    case "pendingtargetcontentschemaversion": contentVersion = reader.TokenType == JsonTokenType.Null ? null : Integer(); break;
                    case "pendingtargetbase64":
                        if (reader.TokenType != JsonTokenType.Null)
                        {
                            Require(JsonTokenType.String);
                            if (reader.ValueIsEscaped || reader.ValueSpan.Length >
                                ComposerPreservedInputContract.MaximumPendingCurrentBase64Characters) throw Limit();
                            pending = reader.GetString() ?? throw Invalid();
                        }
                        break;
                    default: throw Invalid();
                }
            }
            if (seen.Count != 12 || operation is null || guardDigest is null || targetDigest is null) throw Invalid();
            return new(operation, (ComposerManagedInputIntent)intent, mainId, mainRevision, mainRetired,
                guardRevision, guardDigest, targetDigest, targetArchiveRevision, slot, contentVersion, pending);
        }

        private ComposerPreservedInputSlotToken ManagedSlotToken()
        {
            Require(JsonTokenType.StartObject);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int slot = -1;
            long generation = 0;
            string? digest = null;
            while (Next() != JsonTokenType.EndObject)
            {
                var key = Property(seen); Next();
                switch (key)
                {
                    case "slot": slot = Integer(); break;
                    case "generation": generation = Long(); break;
                    case "snapshotsha256": digest = ReferenceText(64); break;
                    default: throw Invalid();
                }
            }
            if (seen.Count != 3 || digest is null) throw Invalid();
            return new(slot, generation, digest);
        }
    }
}
