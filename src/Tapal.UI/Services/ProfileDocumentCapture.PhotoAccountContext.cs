using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;
using FrameWire = Tapal.Platform.ProfileExportPrivateContextFrame;

namespace Tapal.App.Services;

public sealed partial class ProfileDocumentCapture
{
    // Source-only opt-in seam. No coordinator selects it until every required
    // SQL/contact/history/material/pair source is integrated and qualified.
    internal Task CaptureForPhotoAccountTransferAsync(IProfileMutationPause actualPause,
        ProfileExportOutputRegistry actualRegistry, PhotoContextSpool actualSpool,
        QueuedTransferConsumer actualConsumer, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualPause); ArgumentNullException.ThrowIfNull(actualConsumer);
        ArgumentNullException.ThrowIfNull(actualRegistry); ArgumentNullException.ThrowIfNull(actualSpool);
        Operation operation;
        lock (gate)
        {
            if (close is not null || active is not null) throw new InvalidOperationException("The document capture slot is unavailable.");
            actualRegistry.RequirePhotoContextSpool(actualSpool);
            operation = new Operation(this);
            operation.PhotoAccountContext = new PhotoAccountIngress(this, operation, actualRegistry, actualSpool);
            active = operation;
        }
        _ = RunAsync(operation, actualPause, actualConsumer, token);
        return operation.Completion.Task;
    }
    // This increment is the single current mail-accounts source. Backup,
    // prepared/reset and historical documents remain separate pending producers.
    private sealed class PhotoAccountIngress : IAsyncDisposable
    {
        private ProfileDocumentCapture? owner;
        private Operation? operation;
        private readonly ProfileExportOutputRegistry registry;
        private readonly PhotoContextSpool spool;
        private readonly object photoGate = new();
        private CurrentFact? fact;
        private Task? close;
        private bool closing;
        internal PhotoAccountIngress(ProfileDocumentCapture owner, Operation operation,
            ProfileExportOutputRegistry registry, PhotoContextSpool spool)
        { this.owner = owner; this.operation = operation; this.registry = registry; this.spool = spool; }
        private void RequireSource(Slot slot, PhysicalRead physical)
        {
            var actualOwner = owner ?? throw PhotoAccountHeld(); var actualOperation = operation ?? throw PhotoAccountHeld();
            lock (actualOwner.gate)
                if (closing || !ReferenceEquals(actualOwner.active, actualOperation) ||
                    !ReferenceEquals(current.Value, actualOperation) || !ReferenceEquals(actualOperation.Owner, actualOwner))
                    throw PhotoAccountHeld();
            foreach (var held in actualOperation.Reads)
                if (ReferenceEquals(held.Physical, physical) && held.Binding.ActualOwner.GetType() == slot.Definition.OwnerType)
                {
                    held.Read.RequireCurrentOwnership(held.Binding.Participant, held.Binding.ActualOwner);
                    return;
                }
            throw PhotoAccountHeld();
        }
        internal CurrentFact? ReserveCurrentFact(Slot slot, PhysicalRead physical, int ordinal)
        {
            if (slot.Definition.Name != "mail-accounts.json" || slot.Role != ProfileDocumentRole.Current) return null;
            RequireSource(slot, physical);
            lock (photoGate)
            {
                if (closing || close is not null || fact is not null || ordinal < 0) throw PhotoAccountHeld();
                var actual = new CurrentFact(this, slot, physical, ordinal);
                fact = actual; // Before the child's registry admission or source factories.
                physical.RetainProjectionPrerequisite(actual);
                actual.Bind(registry, spool); return actual;
            }
        }
        public ValueTask DisposeAsync()
        {
            TaskCompletionSource start; Task actual;
            lock (photoGate)
            {
                if (close is not null) return new(close);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = CloseAsync(start.Task); closing = true; close = actual;
            }
            start.TrySetResult(); return new(actual);
        }
        private async Task CloseAsync(Task start)
        {
            await start.ConfigureAwait(false);
            if (fact is { } actual) await actual.DisposeAsync().ConfigureAwait(false);
            owner = null; operation = null;
        }
        internal sealed class CurrentFact : IAsyncDisposable
        {
            private readonly PhotoAccountIngress parent;
            private readonly int ordinal;
            private Slot? slot;
            private PhysicalRead? physical;
            private PhotoContextSpool.AccountIngress? ingress;
            private ProfileTransferDocumentProjection? projection;
            private AccountConfigurationPayload? payload;
            private byte[]? frameBytes;
            private FrameWire.Field[]? fields;
            private Task? copy, append, projectionClose, close;
            private readonly object factGate = new();
            private Exception? retirement, bufferRetirement;
            private bool closing;
            internal ProfileDocumentPresence? ObservedPresence { get; private set; }
            internal ProfileDocumentSourceForm? ObservedSourceForm { get; private set; }
            internal int? ObservedSchema { get; private set; }
            internal string? ObservedDocumentRevision { get; private set; }
            internal CurrentFact(PhotoAccountIngress parent, Slot slot, PhysicalRead physical, int ordinal)
            { this.parent = parent; this.slot = slot; this.physical = physical; this.ordinal = ordinal; }
            private void RequireSource() => parent.RequireSource(slot ?? throw PhotoAccountHeld(), physical ?? throw PhotoAccountHeld());
            internal void Bind(ProfileExportOutputRegistry registry, PhotoContextSpool spool)
            {
                RequireSource();
                ingress = registry.BindPhotoAccountIngress(spool, this, 0, ordinal, PhotoContextDocumentRole.Current, historical: false);
            }
            internal void ObserveAbsent()
            { RequireSource(); ObservedPresence = ProfileDocumentPresence.Absent; }
            internal Task CopySameReadAsync(JsonElement actualFullRoot, ProfileDocumentSourceForm form,
                int? schema, long actualFileLength, CancellationToken token)
            {
                RequireSource();
                lock (factGate)
                {
                    if (closing || copy is not null || ingress is null || ObservedPresence is not null) throw PhotoAccountHeld();
                    // The real retained child enters its genuine ingress before
                    // projection/DTO factories and owns their actual close below.
                    var actual = ingress.RunAsync(async (actualIngress, ct) =>
                    {
                        Exception? first = null;
                        try
                        {
                            RequireSource();
                            // ForComposer eagerly owns4096 invocation slots.
                            // Admit these and explicit controls under the actual
                            // ingress BEFORE its projection constructor. They
                            // still overlap every later normalized/typed DTO.
                            const long projectionControls = 16384;
                            const int projectionReferences = 4096 + 128;
                            actualIngress.ReserveModeledPayloadDestinations(projectionControls, projectionReferences);
                            projection = new ProfileTransferDocumentProjection(RecordBody, RecordRetirement, RecordRetirement);
                            physical!.RetainProjectionPrerequisite(projection.CaptureTemporaryRetirement);
                            payload = AccountConfigurationStore.CapturePhotoValidatedPayload(actualFullRoot, projection,
                                actualFileLength, (bytes, references) => actualIngress.ReserveModeledPayloadDestinations(
                                    checked(bytes + projectionControls), checked(references + projectionReferences)));
                            ObservedPresence = ProfileDocumentPresence.Present;
                            ObservedSourceForm = form; ObservedSchema = schema;
                            ObservedDocumentRevision = payload.IsLegacyArray ? null : payload.Document.DocumentRevision;
                            var accountsRoot = actualFullRoot.ValueKind == JsonValueKind.Array ? actualFullRoot : Member(actualFullRoot, "accounts");
                            for (var index = 0; index < payload.Document.Accounts.Count; index++)
                            {
                                RequireSource(); var account = payload.Document.Accounts[index]; var raw = accountsRoot[index];
                                await WriteAccountAsync(actualIngress, account, raw, index, ct).ConfigureAwait(false);
                                if (retirement is not null) return;
                                if (account.GooglePrincipal is { } google)
                                    await WriteGoogleAsync(actualIngress, google, index, false, ct).ConfigureAwait(false);
                                if (retirement is not null) return;
                                if (account.MicrosoftPrincipal is { } microsoft)
                                    await WriteMicrosoftAsync(actualIngress, microsoft, Member(raw, "microsoftPrincipal"), index, false, ct).ConfigureAwait(false);
                                if (retirement is not null) return;
                            }
                            if (!payload.IsLegacyArray)
                            {
                                var receiptsRoot = Member(actualFullRoot, "terminalRemovalReceipts");
                                for (var index = 0; index < payload.Document.TerminalRemovalReceipts.Count; index++)
                                {
                                    RequireSource(); var receipt = payload.Document.TerminalRemovalReceipts[index]; var raw = receiptsRoot[index];
                                    await WriteTerminalAsync(actualIngress, receipt, raw, index, ct).ConfigureAwait(false);
                                    if (retirement is not null) return;
                                    if (receipt.PrincipalSnapshot?.GooglePrincipal is { } google)
                                        await WriteGoogleAsync(actualIngress, google, index, true, ct).ConfigureAwait(false);
                                    if (retirement is not null) return;
                                    if (receipt.PrincipalSnapshot?.MicrosoftPrincipal is { } microsoft)
                                        await WriteMicrosoftAsync(actualIngress, microsoft, Member(Member(raw, "principalSnapshot"), "microsoftPrincipal"), index, true, ct).ConfigureAwait(false);
                                    if (retirement is not null) return;
                                }
                            }
                        }
                        catch (Exception error)
                        {
                            if (!ReferenceEquals(error, retirement))
                            { first = error; RecordBody(error); projection?.RecordBodyFailure(error); }
                        }
                        finally
                        {
                            // Both cleanup steps are attempted independently.
                            // A failed frame zero does not skip the actual DTO
                            // projection join; unknown projection B keeps payload.
                            TryRetireOwnBuffers();
                            await TryRetireProjectionAsync().ConfigureAwait(false);
                        }
                        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                    }, token);
                    var joined = JoinSameReadCopyAsync(actual);
                    copy = joined; return joined;
                }
            }
            private async Task JoinSameReadCopyAsync(Task actualIngressCopy)
            {
                Exception? first = null;
                try { await actualIngressCopy.ConfigureAwait(false); }
                catch (Exception error) { first = error; }
                // Await the genuine spool consumer before surfacing cached B.
                // A remains primary when both source and cleanup failed.
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                if (retirement is { } failed) ExceptionDispatchInfo.Capture(failed).Throw();
            }
            private static int TextBytes(string? actual) => actual is null ? 0 : Utf8.GetByteCount(actual);
            private void ReserveFields(PhotoContextSpool.AccountIngress actual, int count, int payloadBytes)
            {
                var bytes = checked(FrameWire.HeaderBytes + FrameWire.DescriptorBytes * count + payloadBytes);
                actual.ReserveOwnedFrameDestinations(checked(bytes + 64L * count), checked(3 * count + 2));
                fields = new FrameWire.Field[count];
            }
            private async Task AppendAsync(PhotoContextSpool.AccountIngress actual, ushort kind, long arrayOrdinal,
                bool terminal, CancellationToken token)
            {
                Exception? first = null;
                try
                {
                    RequireSource();
                    frameBytes = new byte[FrameWire.Measure(fields!)];
                    FrameWire.Begin(frameBytes, kind, fields!.Length, actual.NextFactOrdinal, 0, 3);
                    actual.CopyCaptureNonce(frameBytes.AsSpan(32, 16));
                    FrameWire.BindDocument(frameBytes, ordinal, PhotoContextDocumentRole.Current, arrayOrdinal, terminal);
                    FrameWire.WriteFields(frameBytes, fields);
                    append = actual.AppendAsync(frameBytes, token);
                    await append.ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    if (!ReferenceEquals(error, retirement))
                    { first = error; RecordBody(error); projection?.RecordBodyFailure(error); }
                }
                finally { TryRetireOwnBuffers(); }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            }
            private async Task WriteAccountAsync(PhotoContextSpool.AccountIngress actual, StoredImapSmtpAccount account,
                JsonElement raw, long index, CancellationToken token)
            {
                ReserveFields(actual, 8, checked(TextBytes(account.AccountId) + TextBytes(account.ProviderProfileId) +
                    TextBytes(account.AccountIncarnationId) + TextBytes(account.WriterGeneration)));
                fields![0] = FrameWire.Field.TextValue(account.AccountId, 3); fields[1] = FrameWire.Field.TextValue(account.ProviderProfileId, 3);
                fields[2] = FrameWire.Field.TextValue(account.AccountIncarnationId, State(raw, "accountIncarnationId"));
                fields[3] = FrameWire.Field.TextValue(account.WriterGeneration, State(raw, "writerGeneration"));
                fields[4] = FrameWire.Field.Integer(account.RequiresConnectionVerification ? 1 : 0);
                fields[5] = FrameWire.Field.Integer(State(raw, "pendingRemoval"));
                fields[6] = FrameWire.Field.Integer(State(raw, "googlePrincipal"));
                fields[7] = FrameWire.Field.Integer(State(raw, "microsoftPrincipal"));
                await AppendAsync(actual, 7, index, false, token).ConfigureAwait(false);
            }
            private async Task WriteTerminalAsync(PhotoContextSpool.AccountIngress actual, AccountConfigurationTerminalReceipt receipt,
                JsonElement raw, long index, CancellationToken token)
            {
                ReserveFields(actual, 10, checked(TextBytes(receipt.AccountId) + 36 + TextBytes(receipt.LocalGeneration) +
                    TextBytes(receipt.AccountIncarnationId) + TextBytes(receipt.ReviewedProviderProfileId) +
                    TextBytes(receipt.ReviewedWriterGeneration) + TextBytes(receipt.RemovalWriterGeneration)));
                fields![0] = FrameWire.Field.TextValue(receipt.AccountId, 3); fields[1] = FrameWire.Field.TextValue(receipt.OperationId.ToString("D"), 3);
                fields[2] = FrameWire.Field.TextValue(receipt.LocalGeneration, 3); fields[3] = FrameWire.Field.Integer((long)receipt.Mode);
                fields[4] = FrameWire.Field.TextValue(receipt.AccountIncarnationId, State(raw, "accountIncarnationId"));
                fields[5] = FrameWire.Field.TextValue(receipt.ReviewedProviderProfileId, 3);
                fields[6] = FrameWire.Field.TextValue(receipt.ReviewedWriterGeneration, 3); fields[7] = FrameWire.Field.TextValue(receipt.RemovalWriterGeneration, 3);
                fields[8] = FrameWire.Field.Integer(receipt.ReviewedProviderKind is { } provider ? (long)provider : 0, State(raw, "reviewedProviderKind"));
                fields[9] = FrameWire.Field.Integer(State(raw, "principalSnapshot"));
                await AppendAsync(actual, 8, index, false, token).ConfigureAwait(false);
            }
            private async Task WriteGoogleAsync(PhotoContextSpool.AccountIngress actual, GoogleOAuthPrincipal principal,
                long index, bool terminal, CancellationToken token)
            {
                ReserveFields(actual, 2, checked(TextBytes(principal.Issuer) + TextBytes(principal.Subject)));
                fields![0] = FrameWire.Field.TextValue(principal.Issuer, 3); fields[1] = FrameWire.Field.TextValue(principal.Subject, 3);
                await AppendAsync(actual, 9, index, terminal, token).ConfigureAwait(false);
            }
            private async Task WriteMicrosoftAsync(PhotoContextSpool.AccountIngress actual, MicrosoftOAuthPrincipal principal,
                JsonElement raw, long index, bool terminal, CancellationToken token)
            {
                ReserveFields(actual, 4, checked(TextBytes(principal.TenantId) + TextBytes(principal.UserObjectId) +
                    TextBytes(principal.Issuer) + TextBytes(principal.PairwiseSubject)));
                fields![0] = FrameWire.Field.TextValue(principal.TenantId, 3); fields[1] = FrameWire.Field.TextValue(principal.UserObjectId, 3);
                fields[2] = FrameWire.Field.TextValue(principal.Issuer, 3);
                fields[3] = FrameWire.Field.TextValue(principal.PairwiseSubject, State(raw, "pairwiseSubject"));
                await AppendAsync(actual, 10, index, terminal, token).ConfigureAwait(false);
            }
            private static JsonElement Member(JsonElement actual, string name)
            {
                if (actual.ValueKind != JsonValueKind.Object) return default;
                foreach (var property in actual.EnumerateObject())
                    if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property.Value;
                return default;
            }
            private static byte State(JsonElement actual, string name)
            {
                var value = Member(actual, name);
                return value.ValueKind switch { JsonValueKind.Undefined => 0, JsonValueKind.Null => 1,
                    JsonValueKind.String when value.GetString()!.Length == 0 => 2, _ => 3 };
            }
            private void RecordBody(Exception error)
            {
                if (parent.owner is { } actualOwner && parent.operation is { } actualOperation)
                    actualOwner.RecordProjectionBody(actualOperation, error);
            }
            private void RecordRetirement(Exception error)
            {
                retirement ??= error;
                parent.registry.RecordRetirementFailure(error);
                if (parent.owner is { } actualOwner && parent.operation is { } actualOperation)
                    actualOwner.RecordProjectionTemporaryFailure(actualOperation, error);
            }
            private void TryRetireOwnBuffers()
            {
                if (bufferRetirement is not null) return; // Uncertain zero preserves the exact owned fields.
                if (append is { IsCompleted: false })
                {
                    bufferRetirement = PhotoAccountHeld(); RecordRetirement(bufferRetirement); return;
                }
                try
                {
                    if (frameBytes is { } actual) CryptographicOperations.ZeroMemory(actual);
                    frameBytes = null;
                    if (fields is { } actualFields) Array.Clear(actualFields);
                    fields = null; append = null;
                }
                catch (Exception error) { bufferRetirement ??= error; RecordRetirement(error); }
            }
            private async Task TryRetireProjectionAsync()
            {
                if (projection is not { } actualProjection) return;
                try
                {
                    projectionClose ??= actualProjection.DisposeAsync().AsTask();
                    await projectionClose.ConfigureAwait(false);
                    // RunCapture holds another alias in projection.known.
                    // Only this same real completed join retires both aliases.
                    projection = null; payload = null;
                }
                catch (Exception error) { RecordRetirement(error); }
            }
            public ValueTask DisposeAsync()
            {
                TaskCompletionSource start; Task actual;
                lock (factGate)
                {
                    if (close is not null) return new(close);
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    actual = CloseAsync(start.Task, copy); close = actual; closing = true;
                }
                start.TrySetResult(); return new(actual);
            }
            private async Task CloseAsync(Task start, Task? actualCopy)
            {
                await start.ConfigureAwait(false);
                if (actualCopy is not null) try { await actualCopy.ConfigureAwait(false); } catch { /* Actual source A/B retained independently. */ }
                if (append is { } actualAppend)
                    try { await actualAppend.ConfigureAwait(false); } catch { /* Actual borrower settled; body A retained. */ }
                if (ingress is { } actualIngress)
                    try { await actualIngress.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { RecordRetirement(error); }
                // Independently join the projection even when ingress or buffer
                // retirement failed. Its cached B keeps payload strongly held.
                await TryRetireProjectionAsync().ConfigureAwait(false);
                TryRetireOwnBuffers();
                if (retirement is { } failed) ExceptionDispatchInfo.Capture(failed).Throw();
                payload = null; ingress = null; physical = null; slot = null;
            }
        }
    }
    private static InvalidOperationException PhotoAccountHeld() =>
        new("The current same-read account photo source child is unavailable.");
}
