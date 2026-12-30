// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.InteropServices;
using Innvt.Framework.Abstractions.Persistence;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed partial class ProfileDocumentCapture
{
    // This finite read uses the SAME operation, fixed definitions, preflight,
    // source/crypto/buffer/parser and real close, including every known auxiliary
    // slot of those definitions. Its two current facts are NOT
    // a whole-profile snapshot or export/restore permission.
    internal Task<bool> CaptureComposerInputCoverageAsync(IProfileMutationPause actualPause,
        ComposerRecoveryService actualComposer, ComposerRecoverySnapshot rawCurrent, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualPause);
        ArgumentNullException.ThrowIfNull(actualComposer);
        ArgumentNullException.ThrowIfNull(rawCurrent);
        RequireComposerCoverageOwner(actualComposer);
        Operation operation;
        lock (gate)
        {
            if (close is not null || active is not null ||
                !bindings.TryGetValue(typeof(ComposerRecoveryService), out var binding) ||
                !ReferenceEquals(binding.ActualOwner, actualComposer) ||
                definitions.Count(definition => definition.OwnerType == typeof(ComposerRecoveryService)) != 2)
                throw new InvalidOperationException("The original composer coverage source is unavailable.");
            operation = new Operation(this); active = operation; // Before any producer/loan entry.
        }
        return CaptureOriginalAsync();

        async Task<bool> CaptureOriginalAsync()
        {
            var covered = false;
            // Retain and await the encompassing original RunAsync itself,
            // including its caller-context restoration after Completion.
            var actual = RunAsync(operation, actualPause, (snapshot, _, _, _, ct) =>
            {
                var physical = operation.Reads.Single().Physical;
                covered = CompareComposerInput(snapshot, rawCurrent, physical, ct);
                return Task.CompletedTask;
            }, token, composerCoverageOnly: true);
            Exception? first = null;
            try { await actual.ConfigureAwait(false); }
            catch (Exception error) { first = error; }
            try { await operation.Completion.Task.ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
            return covered;
        }
    }

    internal void RequireComposerCoverageOwner(ComposerRecoveryService actualComposer)
    {
        lock (gate)
            if (close is not null || !bindings.TryGetValue(typeof(ComposerRecoveryService), out var binding) ||
                !ReferenceEquals(binding.ActualOwner, actualComposer) ||
                definitions.Count(definition => definition.OwnerType == typeof(ComposerRecoveryService)) != 2)
                throw new InvalidOperationException("The actual configured composer source is unavailable.");
    }

    private static ReadOnlyMemory<byte> GetCoverageUtf8(ReadOnlyMemory<byte> actualPayload, PhysicalRead physical)
    {
        // ReadSlotAsync publishes each current logical payload as the whole
        // original physical-owned byte[]. Borrow only that exact array under
        // this live consumer; no clone, normalization fork or array escapes.
        if (!MemoryMarshal.TryGetArray(actualPayload, out var segment) || segment.Array is null ||
            segment.Offset != 0 || segment.Count != segment.Array.Length)
            throw new InvalidOperationException("The original captured payload backing is unavailable.");
        return GetUtf8Json(segment.Array, physical, out _);
    }

    private static bool CompareComposerInput(ProfileDocumentSnapshot actualRead,
        ComposerRecoverySnapshot rawCurrent, PhysicalRead physical, CancellationToken token)
    {
        var main = actualRead.Documents.Single(fact => fact.RelativeName == "config/composer-recovery.json" &&
            fact.Role == ProfileDocumentRole.Current);
        var archive = actualRead.Documents.Single(fact =>
            fact.RelativeName == "config/" + ComposerPreservedInputContract.FileName && fact.Role == ProfileDocumentRole.Current);
        using var buffers = ProfileDocumentBufferScope.ReserveOptional(264) ??
            throw new InvalidOperationException("The actual composer coverage buffer loan is unavailable.");
        ComposerRecoverySnapshot? snapshot = null;
        Exception? first = null;
        var covered = false;
        try
        {
            if (main is { Presence: ProfileDocumentPresence.Present,
                    SourceForm: ProfileDocumentSourceForm.AuthenticatedEnvelope })
            {
                var normalized = GetCoverageUtf8(main.LogicalPayload, physical);
                physical.ReservePreservedValidation(normalized.Length);
                var parsed = ComposerRecoveryCodec.ReadDocument(normalized.Span, token, buffers);
                if (parsed.Encrypted is { } nested) { nested.Dispose(); throw new InvalidDataException("Unexpected nested composer envelope."); }
                snapshot = parsed.Snapshot ?? throw new InvalidDataException("The captured composer payload is unavailable.");
                covered = ComposerRecoveryCodec.SameUnpreparedEnteredInput(snapshot, rawCurrent);
                if (!covered && snapshot.PreservedInput is not null)
                {
                    // Additional strict pending decoding/canonical/equality is
                    // funded before any extra producer; existing limits remain.
                    physical.ReservePreservedValidation(normalized.Length);
                    covered = ComposerRecoveryCodec.PendingPreservedInputMatches(snapshot, rawCurrent, token);
                }
            }
            if (archive is { Presence: ProfileDocumentPresence.Present,
                    SourceForm: ProfileDocumentSourceForm.AuthenticatedEnvelope })
            {
                var normalized = GetCoverageUtf8(archive.LogicalPayload, physical);
                physical.ReservePreservedValidation(normalized.Length);
                var record = ComposerRecoveryCodec.ValidatePreservedArchiveForCapture(normalized, token, buffers);
                if (record is { State: VersionedDocumentState.Active, ImmutablePayload: { } kept })
                    covered |= ComposerRecoveryCodec.ManagedArchiveContainsSnapshot(kept, rawCurrent, token, enteredInputOnly: true);
            }
            // False is an ordinary observation, not a failed writer/cleanup.
            // Plaintext, retired or absent facts never prove this raw input kept.
        }
        catch (Exception body) { first = body; buffers.RecordBodyFailure(body); }
        finally
        {
            if (snapshot is not null)
                try { ComposerRecoveryCodec.ClearAttachments(snapshot); }
                catch (Exception retirement) { first ??= retirement; buffers.RecordBodyFailure(retirement); }
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        return covered;
    }
}
