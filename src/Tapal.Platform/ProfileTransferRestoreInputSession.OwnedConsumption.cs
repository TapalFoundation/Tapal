using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    private const long RetainedConsumptionControlBytes = 16 * 1024;
    private const int RetainedConsumptionReferences = 256;
    private readonly bool retainValidation;
    private readonly object? consumptionGate;
    private object ConsumptionGate => consumptionGate ?? throw Invalid();
    private bool retainedValidationBorrowersSettled;
    private bool[]? consumptionClaims;
    private ProfileTransferRestoreInputSummary? retainedSummary;
    private OwnedConsumption? consumption;
    internal bool IsRetainedValidation => retainValidation;

    private static long RetainedConsumptionCharge(int itemCount, bool retained) => retained
        ? checked(RetainedConsumptionControlBytes + (long)RetainedConsumptionReferences * IntPtr.Size + itemCount) : 0;
    private void AllocateRetainedConsumptionControls(int itemCount)
    { if (retainValidation) consumptionClaims = new bool[itemCount]; }
    private void RetireRetainedConsumptionControls()
    {
        if (consumptionClaims is not null) Array.Clear(consumptionClaims);
        consumptionClaims = null; retainedSummary = null;
    }
    internal void RequireSettledRetainedValidation()
    {
        owner.RequireExactTypedInput(this);
        if (!retainValidation || !ActualProducerSucceeded || !retainedValidationBorrowersSettled ||
            !readGateHeld || retired || FirstBodyFailure is not null || FirstRetirementFailure is not null ||
            resourcesClose is not null || consumptionClaims is null || payload is not null || partialStage is not null)
            throw Invalid();
    }
    internal ProfileTransferRestoreInputSummary BorrowSettledRetainedSummary()
    { RequireSettledRetainedValidation(); return retainedSummary ?? throw Invalid(); }

    // Only the same real validation's native/copy/projection borrowers are
    // drained here. Immutable encrypted source, gate, issued offsets and actual
    // relation tapes remain held; this is not PhysicalRetirementConfirmed.
    private async Task SettleRetainedValidationBorrowersAsync()
    {
        Exception? first = null;
        if (actualExtraction is { } extracted)
            try { await extracted.ConfigureAwait(false); } catch (Exception error) { Body(error); }
        try { if (observationReader is { } reader) await reader.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; Retirement(error); }
        try { await RetireExtractionControlsAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; Retirement(error); }
        try { await RetireSqlProjectionAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; Retirement(error); }
        try { await RetireTaskProjectionAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; Retirement(error); }
        try { await RetirePhotoProjectionAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; Retirement(error); }
        try { await RetireDocumentProjectionAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; Retirement(error); }
        try { await CloseCurrentPayloadAsync().ConfigureAwait(false); }
        catch (Exception error) { first ??= error; Retirement(error); }
        if (partialStage is not null || fileFactoryAttempted && !fileFactoryReturned ||
            recordHashAttempted && !recordHashReturned)
        { first ??= new IOException("The retained validation has an unconfirmed plaintext/hash factory owner."); Retirement(first); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        try { recordHash?.Dispose(); recordHash = null; }
        catch (Exception error) { Retirement(error); throw; }
        actualExtraction = null; observationReader = null;
        retainedValidationBorrowersSettled = true;
    }

    internal Task StartOwnedConsumption(Func<OwnedConsumptionItem, CancellationToken, Task> sourceDataConsumer,
        CancellationToken token, PeerImportPlan? exactPlan = null)
    {
        RequireSettledRetainedValidation();
        owner.RequireActualRetainedConsumption(this);
        lock (ConsumptionGate)
        {
            if (configuredImportPreparation is { IsCompleted: false } || peerImportPreparation is { IsCompleted: false })
                throw Invalid();
            if (exactPlan is not null) RequirePeerImportPlan(exactPlan);
            if (consumption is not null) throw Invalid();
            // Separate one-shot child and start promise retained BEFORE any
            // extraction or consumer callback. No target Create/Close is owned.
            var actual = new OwnedConsumption(this, sourceDataConsumer, token, exactPlan);
            consumption = actual;
            return actual.Start();
        }
    }
    private async Task JoinOwnedConsumptionBeforeRetirementAsync()
    {
        if (configuredImportPreparation is { } configured)
            try { await configured.ConfigureAwait(false); } catch (Exception error) { ConsumptionBody(error); }
        if (peerImportPreparation is { } preparation)
            try { await preparation.ConfigureAwait(false); } catch (Exception error) { ConsumptionBody(error); }
        OwnedConsumption? actual; lock (ConsumptionGate) actual = consumption;
        Exception? first = null;
        if (actual is not null)
        {
            await actual.JoinProducerAsync().ConfigureAwait(false);
            try { await actual.RetireAsync().ConfigureAwait(false); }
            catch (Exception error) { first = error; Retirement(error); }
        }
        // The projected model and same-input parent map must stay charged while
        // an actual borrowed callback or copied destination is unconfirmed.
        if (first is null)
        {
            peerImportPlan?.Clear(); peerImportPlan = null; configuredImportPlan = null;
            transientMemory = checked(transientMemory - peerImportMemory - configuredImportMemory);
            peerImportMemory = 0; configuredImportMemory = 0;
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    internal void RequireActualConsumptionExtraction(int index)
    {
        owner.RequireActualRetainedConsumption(this);
        OwnedConsumption? actual; lock (ConsumptionGate) actual = consumption;
        if (!retainValidation || !retainedValidationBorrowersSettled || !ActualProducerSucceeded ||
            !readGateHeld || retired || resourcesClose is not null || !ReferenceEquals(current.Value, this) ||
            actual is null || !actual.IsCurrentItem(index) || index != currentItem || consumptionClaims is null ||
            index < 0 || index >= consumptionClaims.Length || consumptionClaims[index]) throw Invalid();
    }
    // Called only by the real encrypted source after its exact original claim
    // and owner/read-phase checks, before that source's extraction factories.
    internal void ClaimActualConsumptionItem(ProfileTransferValidatedEnvelope actualSource, int index)
    {
        // Called while the real source holds its transfer gate. Do not acquire
        // the owner gate here: the owner->source lock order was checked before
        // entering that gate, and actual close joins this child before release.
        if (!ReferenceEquals(actualSource, source) || !retainValidation || !retainedValidationBorrowersSettled ||
            !ActualProducerSucceeded || !readGateHeld || retired || resourcesClose is not null ||
            !ReferenceEquals(current.Value, this) || consumption is not { } actual ||
            !actual.IsCurrentItem(index) || index != currentItem || consumptionClaims is null ||
            index < 0 || index >= consumptionClaims.Length || consumptionClaims[index]) throw Invalid();
        consumptionClaims[index] = true;
    }
    private void ConsumptionBody(Exception error)
    {
        // A source read may fail while its consumer independently faults. Both
        // enter this exact session-owned first-A latch; ordinary validation is
        // already settled before these callbacks can exist.
        lock (ConsumptionGate) Body(error);
    }
    private void RequireOwnedConsumptionBorrow(OwnedConsumption actual, OwnedConsumptionItem item)
    {
        owner.RequireActualRetainedConsumption(this);
        if (!ReferenceEquals(current.Value, this) || !ReferenceEquals(consumption, actual) ||
            !actual.OwnsCurrentBorrow(item) || !readGateHeld || retired || resourcesClose is not null) throw Invalid();
    }

    internal sealed class OwnedConsumption
    {
        private readonly ProfileTransferRestoreInputSession session;
        private Func<OwnedConsumptionItem, CancellationToken, Task>? consumer;
        private readonly CancellationToken token;
        private readonly PeerImportPlan? importPlan;
        private readonly TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? producer, close, consumerTask;
        private OwnedConsumptionItem? borrowed;
        private int index = -1;
        private bool running;
        private Exception? body, retirement;
        internal OwnedConsumption(ProfileTransferRestoreInputSession session,
            Func<OwnedConsumptionItem, CancellationToken, Task> consumer, CancellationToken token, PeerImportPlan? importPlan)
        { this.session = session; this.consumer = consumer; this.token = token; this.importPlan = importPlan; }
        internal Task Start()
        { producer = RunAsync(); start.TrySetResult(); return producer; }
        internal bool IsCurrentItem(int actualIndex) => running && index == actualIndex && borrowed is null;
        internal bool OwnsCurrentBorrow(OwnedConsumptionItem exact) => running && ReferenceEquals(borrowed, exact);
        internal OwnedConsumptionItem? CurrentBorrow => borrowed;
        private void BodyFailure(Exception error) { body ??= error; session.ConsumptionBody(error); }
        private void RetirementFailure(Exception error) { retirement ??= error; session.Retirement(error); }
        private async Task RunAsync()
        {
            await start.Task.ConfigureAwait(false); var prior = current.Value;
            try
            {
                session.parentInputFrame = prior; current.Value = session; running = true;
                for (var ordinal = 0; ordinal < session.manifest.Items.Count; ordinal++)
                {
                    var actualIndex = importPlan?.ItemAt(ordinal) ?? ordinal;
                    token.ThrowIfCancellationRequested(); index = actualIndex;
                    await session.ExtractAsync(actualIndex).ConfigureAwait(false);
                    borrowed = new(session, this, session.manifest.Items[actualIndex], session.payloadRead ?? throw Invalid());
                    consumerTask = consumer!(borrowed, token) ?? throw Invalid();
                    // Complete callback promise retained in this encompassing
                    // child; actual copied-read promises live on the same borrow.
                    await consumerTask.ConfigureAwait(false); consumerTask = null;
                    await borrowed.JoinCopiedReadsAsync().ConfigureAwait(false);
                    await session.CloseCurrentPayloadAsync().ConfigureAwait(false);
                    borrowed.SeverAfterActualPayloadClose(); borrowed = null; index = -1;
                    if (session.FirstBodyFailure is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
                }
            }
            catch (Exception error) { if (!ReferenceEquals(error, retirement) && !ReferenceEquals(error, session.FirstRetirementFailure)) BodyFailure(error); }
            finally
            {
                try { await CloseResourcesAsync().ConfigureAwait(false); }
                catch (Exception error) { RetirementFailure(error); }
                try { current.Value = prior; session.parentInputFrame = null; prior = null; } catch (Exception error) { RetirementFailure(error); }
            }
            // A copied-read failure may have been retained before the consumer
            // throws or swallows its own error. Preserve that actual first A.
            if (session.FirstBodyFailure is { } a) ExceptionDispatchInfo.Capture(a).Throw();
            if (retirement is { } b) ExceptionDispatchInfo.Capture(b).Throw();
        }
        internal async Task JoinProducerAsync()
        { if (producer is { } actual) try { await actual.ConfigureAwait(false); } catch { /* Real A/B remain separately retained. */ } }
        internal async Task RetireAsync()
        {
            RequireNotCurrent(session.owner);
            await JoinProducerAsync().ConfigureAwait(false);
            await CloseResourcesAsync().ConfigureAwait(false);
            if (retirement is { } b) ExceptionDispatchInfo.Capture(b).Throw();
        }
        private Task CloseResourcesAsync() => close ??= CloseResourcesActualAsync();
        private async Task CloseResourcesActualAsync()
        {
            Exception? first = null;
            if (consumerTask is { } callback)
                try { await callback.ConfigureAwait(false); }
                catch (Exception error) { if (!ReferenceEquals(error, session.FirstRetirementFailure)) BodyFailure(error); }
            if (session.actualExtraction is { } extraction)
                try { await extraction.ConfigureAwait(false); }
                catch (Exception error) { if (!ReferenceEquals(error, session.FirstRetirementFailure)) BodyFailure(error); }
            try { if (borrowed is { } actual) await actual.JoinCopiedReadsAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; RetirementFailure(error); }
            try { await session.RetireTaskProjectionAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; RetirementFailure(error); }
            try { await session.RetireSqlProjectionAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; RetirementFailure(error); }
            try { await session.RetireExtractionControlsAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; RetirementFailure(error); }
            try { await session.CloseCurrentPayloadAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; RetirementFailure(error); }
            if (session.partialStage is { } incomplete)
                try { await incomplete.DisposeAsync().ConfigureAwait(false); session.partialStage = null; }
                catch (Exception error) { first ??= error; RetirementFailure(error); }
            // Every applicable independent close was attempted. An uncertain
            // copied/native close preserves connected aliases and parent gate.
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            if (borrowed is { } held) held.SeverAfterActualPayloadClose();
            borrowed = null; consumer = null; consumerTask = null; index = -1; running = false;
            session.actualExtraction = null;
        }
    }

    // Data-only copied source, issued inside the actual child. It exposes no
    // Stream/path/key/index tape, target writer or semantic import permission.
    // A retained stale reference cannot perform another read after settlement.
    internal sealed partial class OwnedConsumptionItem
    {
        private ProfileTransferRestoreInputSession? session;
        private OwnedConsumption? child;
        private ProfileTransferItem? item;
        private ProfileTransferValidatedPayload.RestoreCopiedRead? read;
        private readonly object gate = new();
        private Task<int>? actualRead;
        private Task? actualPeerTableRead, actualTaskRead, actualAppearanceRead, actualMailAssetRead;
        private OwnedConsumptionRecord? mailAssetBorrow;
        private Task? mailAssetConsumer;
        private bool mailAssetStarted;
        private bool taskStarted, taskReaderSettled, taskSettled;
        private bool appearanceStarted, appearanceReaderSettled, appearanceSettled;
        private Task? joined;
        private bool busy, closing, peerTableStarted;
        internal OwnedConsumptionItem(ProfileTransferRestoreInputSession session, OwnedConsumption child,
            ProfileTransferItem item, ProfileTransferValidatedPayload.RestoreCopiedRead read)
        { this.session = session; this.child = child; this.item = item; this.read = read; }
        internal ProfileTransferItem Item
        { get { RequireCurrent(); return item ?? throw Invalid(); } }
        private void RequireCurrent()
        {
            var actual = session ?? throw Invalid(); var issuer = child ?? throw Invalid();
            actual.RequireOwnedConsumptionBorrow(issuer, this);
            if (closing) throw Invalid();
        }
        internal PeerImportEntry PeerImportDisposition(PeerImportPlan exactPlan)
        {
            RequireCurrent(); var actual = session ?? throw Invalid(); actual.RequirePeerImportPlan(exactPlan);
            return exactPlan.Entry(actual.currentItem);
        }
        internal PeerImportEntry RequireCurrentImportRow(PeerImportPlan exactPlan, ProfileTransferSqlArchiveRow actualRow)
        {
            RequireCurrent();
            return (session ?? throw Invalid()).RequireCurrentImportRow(this, exactPlan, actualRow);
        }
        // Memory custody for the currently borrowed exact supported Cleaning child only.
        // The original row callback/decoder FullTask retains this same owner
        // through native writes and readbacks, then joins its physical close.
        internal ProfileTransferQueuedProjection RequireCurrentCleaningSqlMemory(
            PeerImportPlan exactPlan, ProfileTransferSqlArchiveRow actualRow)
        {
            var entry = RequireCurrentImportRow(exactPlan, actualRow);
            if (!entry.CleaningCohortBatches || entry.Quarantine ||
                !MailCleaningCohortRestorePolicy.IsSourceCatalog(actualRow.SourceCatalog)) throw Invalid();
            RequireCleaningSourceRowContext(actualRow);
            return (session ?? throw Invalid()).sqlProjection ?? throw Invalid();
        }
        internal MailRestoreRoot RequireCurrentMailRoot(PeerImportPlan exactPlan, ProfileTransferSqlArchiveRow actualRow)
        {
            RequireCurrent();
            return (session ?? throw Invalid()).RequireCurrentMailRoot(this, exactPlan, actualRow);
        }
        internal Tapal.Core.Mail.MailRestoreProjection.StructuredMessage RequireCurrentMailMessage(
            PeerImportPlan exactPlan, ProfileTransferSqlArchiveRow actualRow)
        {
            var root=RequireCurrentMailRoot(exactPlan,actualRow);
            if (!PeerImportDisposition(exactPlan).MailMessages || root.Message is not { } message) throw Invalid();
            return message;
        }
        internal Task ReadPeerTableAsync(PeerImportPlan exactPlan,
            Func<ProfileTransferSqlArchiveRow, ProfileTransferCapturePeerMembershipWitness?, CancellationToken, Task> consumer,
            CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(consumer); token.ThrowIfCancellationRequested();
            if (PeerImportDisposition(exactPlan).Table is null) throw Invalid();
            lock (gate)
            {
                if (composerRestoreStarted || peerTableStarted || mailAssetStarted || busy || closing || actualRead is not null) throw Invalid();
                peerTableStarted = true;
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                actualPeerTableRead = ReadPeerTableAfterStartAsync(start.Task, exactPlan, consumer, token);
                start.TrySetResult(); return actualPeerTableRead;
            }
        }
        private async Task ReadPeerTableAfterStartAsync(Task start, PeerImportPlan exactPlan,
            Func<ProfileTransferSqlArchiveRow, ProfileTransferCapturePeerMembershipWitness?, CancellationToken, Task> consumer,
            CancellationToken token)
        {
            await start.ConfigureAwait(false); var actual = session ?? throw Invalid();
            try
            {
                await actual.ReadSqlTableAsync(actual.currentItem, token, async (row, cancellation) =>
                {
                    RequireCurrent();
                    var witness = await actual.BorrowCurrentImportRowAsync(this, exactPlan, row, cancellation).ConfigureAwait(false);
                    RequireCurrent(); await consumer(row, witness, cancellation).ConfigureAwait(false); RequireCurrent();
                }).ConfigureAwait(false);
            }
            catch (Exception error) { actual.ConsumptionBody(error); throw; }
        }
        internal SupportedRestoreTaskCarrier RequireCurrentTaskCarrier(PeerImportPlan exactPlan)
        {
            RequireCurrent(); var actual = session ?? throw Invalid(); actual.RequirePeerImportPlan(exactPlan);
            var entry = exactPlan.Entry(actual.currentItem); var carrier = entry.TaskCarrier ?? throw Invalid();
            if (!entry.Quarantine || entry.Table is not null || carrier.ManifestOrdinal != actual.currentItem ||
                !ReferenceEquals(item, exactPlan.ManifestItem(carrier.ManifestOrdinal)) ||
                !actual.LocalTaskCarrierEligible(actual.currentItem, out var source) || source != carrier.SourceId ||
                carrier.RowsGroup != actual.taskRowsGroups![source] || carrier.MetadataGroup != actual.taskMetadataGroups![source] ||
                carrier.TaskRows != actual.localTaskRows![source] || carrier.ListRows != actual.localTaskListRows![source] || item!.ItemId != carrier.ItemId ||
                item.PlaintextSha256 != carrier.PlaintextSha256 ||
                carrier.ReceiverBytes != TaskRestoreProjection.ReceiverCharge(carrier.TaskRows, carrier.ListRows)) throw Invalid();
            return carrier;
        }
        internal void RequireCurrentTaskRow(PeerImportPlan exactPlan, ProfileTransferTaskSqlRow row)
        {
            RequireCurrentTaskCarrier(exactPlan);
            if (!ReferenceEquals(session!.currentConsumedTaskRow, row) || row.Table is not ("local_tasks" or "local_task_lists") ||
                !ReferenceEquals(session.taskRecord?.Row, row) || session.taskProjection is null || session.taskConsumeTask is null) throw Invalid();
        }
        internal Task ReadOriginalTaskRowsAsync(PeerImportPlan exactPlan,
            Func<ProfileTransferTaskSqlRow, CancellationToken, Task> consumer, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(consumer); token.ThrowIfCancellationRequested();
            RequireCurrentTaskCarrier(exactPlan);
            lock (gate)
            {
                if (composerRestoreStarted || taskStarted || peerTableStarted || mailAssetStarted || busy || closing || actualRead is not null) throw Invalid();
                taskStarted = true;
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                actualTaskRead = ReadOriginalTaskAfterStartAsync(start.Task, exactPlan, consumer, token);
                start.TrySetResult(); return actualTaskRead;
            }
        }
        private async Task ReadOriginalTaskAfterStartAsync(Task start, PeerImportPlan exactPlan,
            Func<ProfileTransferTaskSqlRow, CancellationToken, Task> consumer, CancellationToken token)
        {
            await start.ConfigureAwait(false); var actual = session ?? throw Invalid();
            try
            {
                var carrier = RequireCurrentTaskCarrier(exactPlan);
                await actual.ReadTaskContainerAsync(actual.currentItem, carrier.SourceId, token, this, exactPlan,
                    async (row, cancellation) =>
                    {
                        RequireCurrentTaskRow(exactPlan, row);
                        await consumer(row, cancellation).ConfigureAwait(false);
                        RequireCurrentTaskRow(exactPlan, row);
                    }).ConfigureAwait(false);
                RequireCurrentTaskCarrier(exactPlan);
                if (actual.taskProjection is not null || actual.taskConsumeTask is not null ||
                    actual.taskFrameReadTask is not null || actual.taskReader is not null ||
                    actual.FirstRetirementFailure is not null) throw Invalid();
                taskReaderSettled = true; // Actual parser/model/read/row joins, no reset or renewed claim.
            }
            catch (Exception error)
            {
                actual.ConsumptionBody(error);
                // Original source A survives a model-retirement B from the
                // parser finally. B remains separately held by its original
                // input owner; the distinct Task target must observe A first.
                if (actual.FirstBodyFailure is { } first) ExceptionDispatchInfo.Capture(first).Throw();
                throw;
            }
        }
        internal void ResetOriginalTaskForQuarantine(PeerImportPlan exactPlan)
        {
            RequireCurrentTaskCarrier(exactPlan);
            lock (gate)
            {
                if (!taskStarted || !taskReaderSettled || taskSettled ||
                    actualTaskRead?.IsCompletedSuccessfully != true || busy || closing) throw Invalid();
                // Called only by the original callback AFTER the separate Task
                // target has retained its committed receipt and native settlement.
                (read ?? throw Invalid()).Reset(); taskSettled = true;
            }
        }
        internal SupportedRestoreAppearanceCarrier RequireCurrentAppearanceCarrier(PeerImportPlan exactPlan)
        {
            RequireCurrent(); var actual = session ?? throw Invalid(); actual.RequirePeerImportPlan(exactPlan);
            var entry = exactPlan.Entry(actual.currentItem); var carrier = entry.AppearanceCarrier ?? throw Invalid();
            if (!entry.Quarantine || entry.Table is not null || carrier.ManifestOrdinal != actual.currentItem ||
                !ReferenceEquals(item, exactPlan.ManifestItem(carrier.ManifestOrdinal)) ||
                !actual.LocalAppearanceEligible(actual.currentItem) || carrier.FactOrdinal != actual.appearanceFact ||
                carrier.SourceId != actual.documentFacts![carrier.FactOrdinal]!.SourceId || item!.ItemId != carrier.ItemId ||
                item.PlaintextSha256 != carrier.PlaintextSha256 || carrier.SourcePeakBytes != actual.appearanceSourcePeak ||
                carrier.ReceiverBytes != AppearanceRestoreProjection.ReceiverBytes) throw Invalid();
            return carrier;
        }
        internal Task ReadOriginalAppearanceAsync(PeerImportPlan exactPlan,
            Func<SupportedRestoreAppearanceValues, CancellationToken, Task> consume, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(consume); token.ThrowIfCancellationRequested(); RequireCurrentAppearanceCarrier(exactPlan);
            lock (gate)
            {
                if (composerRestoreStarted || appearanceStarted || taskStarted || peerTableStarted || mailAssetStarted || busy || closing || actualRead is not null) throw Invalid();
                appearanceStarted = true;
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                actualAppearanceRead = ReadOriginalAppearanceAfterStartAsync(start.Task, exactPlan, consume, token);
                start.TrySetResult(); return actualAppearanceRead;
            }
        }
        private async Task ReadOriginalAppearanceAfterStartAsync(Task start, PeerImportPlan exactPlan,
            Func<SupportedRestoreAppearanceValues, CancellationToken, Task> consume, CancellationToken token)
        {
            await start.ConfigureAwait(false); var actual = session ?? throw Invalid();
            try
            {
                var carrier = RequireCurrentAppearanceCarrier(exactPlan); actual.documentProjectionClose = null;
                await actual.ReadDocumentAsync(actual.currentItem, token, async (entry, cancellation) =>
                {
                    RequireCurrentAppearanceCarrier(exactPlan);
                    if (!ReferenceEquals(actual.documentModel, entry) || actual.documentProjection is null) throw Invalid();
                    var values = actual.RequireOriginalAppearanceModel(carrier, entry);
                    await consume(values, cancellation).ConfigureAwait(false);
                    RequireCurrentAppearanceCarrier(exactPlan);
                    if (!ReferenceEquals(actual.documentModel, entry) || actual.documentProjection is null) throw Invalid();
                }).ConfigureAwait(false);
                RequireCurrentAppearanceCarrier(exactPlan);
                if (actual.documentProjection is not null || actual.documentBytes is not null || actual.documentModelCredit != 0 ||
                    actual.FirstRetirementFailure is not null) throw Invalid();
                appearanceReaderSettled = true;
            }
            catch (Exception error)
            {
                actual.ConsumptionBody(error);
                if (actual.FirstBodyFailure is { } first) ExceptionDispatchInfo.Capture(first).Throw();
                throw;
            }
        }
        internal void ResetOriginalAppearanceForQuarantine(PeerImportPlan exactPlan)
        {
            RequireCurrentAppearanceCarrier(exactPlan);
            lock (gate)
            {
                if (!appearanceStarted || !appearanceReaderSettled || appearanceSettled ||
                    actualAppearanceRead?.IsCompletedSuccessfully != true || busy || closing) throw Invalid();
                (read ?? throw Invalid()).Reset(); appearanceSettled = true;
            }
        }
        internal Task<int> ReadCopiedAsync(Memory<byte> offered, CancellationToken token)
        {
            RequireCurrent(); token.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (composerRestoreStarted || peerTableStarted || mailAssetStarted || taskStarted && !taskSettled || appearanceStarted && !appearanceSettled ||
                    busy || closing || offered.IsEmpty || actualRead is { IsCompleted: false }) throw Invalid();
                busy = true;
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                actualRead = ReadAfterAdmissionAsync(start.Task, offered, token);
                start.TrySetResult(); return actualRead;
            }
        }
        private async Task<int> ReadAfterAdmissionAsync(Task start, Memory<byte> offered, CancellationToken token)
        {
            await start.ConfigureAwait(false);
            try { return await (read ?? throw Invalid()).ReadCopiedAsync(offered, token).ConfigureAwait(false); }
            catch (Exception error) { session?.ConsumptionBody(error); throw; }
            finally { offered = default; lock (gate) busy = false; }
        }
        internal Task ReadOriginalMailAssetsAsync(PeerImportPlan exactPlan,
            Func<OwnedConsumptionRecord, CancellationToken, Task> consume, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(consume); token.ThrowIfCancellationRequested();
            var entry = PeerImportDisposition(exactPlan);
            if (!entry.MailAssetPack || entry.Quarantine || entry.Table is not null) throw Invalid();
            exactPlan.RequireMailAssetFileMainOutcome();
            lock (gate)
            {
                if (composerRestoreStarted || mailAssetStarted || appearanceStarted || taskStarted || peerTableStarted || busy || closing || actualRead is not null)
                    throw Invalid();
                mailAssetStarted = true;
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                actualMailAssetRead = ReadOriginalMailAssetsAfterStartAsync(start.Task, exactPlan, consume, token);
                start.TrySetResult(); return actualMailAssetRead;
            }
        }
        private async Task ReadOriginalMailAssetsAfterStartAsync(Task start, PeerImportPlan plan,
            Func<OwnedConsumptionRecord, CancellationToken, Task> consume, CancellationToken token)
        {
            await start.ConfigureAwait(false); var actual = session ?? throw Invalid();
            Exception? first = null;
            try
            {
                RequireCurrent(); actual.RequirePeerImportPlan(plan);
                var input = read ?? throw Invalid();
                // The same real extraction has already claimed this manifest
                // item. Its fresh cursor and original pack buffers are borrowed
                // once; no Reset, Stream or second physical source is issued.
                var reader = ProfileTransferAssetPackCodec.CreateReader(actual.packControl!, actual.packChunk!);
                var header = await reader.ReadHeaderAsync(input.ReadForPackAsync, token).ConfigureAwait(false);
                long ordinal = 0;
                MailAssetRecord ExactRecord(ProfileTransferAssetRecordHeader record)
                {
                    RequireCurrent(); MailAssetRecord? found = null;
                    foreach (var candidate in plan.MailAssets)
                        if (candidate.Item == actual.currentItem && candidate.Target.RecordOrdinal == ordinal)
                        { if (found is not null) throw Invalid(); found = candidate; }
                    var exact = found ?? throw Invalid(); var target = exact.Target;
                    if (target.RecordOrdinal != record.RecordOrdinal || target.ManifestItemId != item!.ItemId ||
                        target.OperationNamespace != header.ArchiveOperationNamespace || target.Root != header.Root ||
                        target.Type != record.Type || target.Disposition != record.ReferenceDisposition ||
                        target.Schema != record.PortableContentSchemaVersion || exact.Group.ManifestItemId != item.ItemId)
                        throw Invalid();
                    return exact;
                }
                void Begin(ProfileTransferAssetRecordHeader record)
                {
                    if (mailAssetBorrow is not null) return;
                    var exact = ExactRecord(record);
                    mailAssetBorrow = new(this, exact);
                    // The complete callback promise is retained before any
                    // record chunk can be offered to its original native writer.
                    var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    mailAssetConsumer = ConsumeAfterStartAsync(begin.Task, mailAssetBorrow, consume, token);
                    begin.TrySetResult();
                }
                async Task Content(ProfileTransferAssetRecordHeader record, ReadOnlyMemory<byte> bytes, CancellationToken ct)
                {
                    ct.ThrowIfCancellationRequested(); Begin(record); ExactRecord(record);
                    actual.ActualRecordHash().AppendData(bytes.Span);
                    var pushed = mailAssetBorrow!.PushCopiedChunkAsync(bytes);
                    if (await Task.WhenAny(pushed, mailAssetConsumer!).ConfigureAwait(false) != pushed && !pushed.IsCompleted)
                        mailAssetBorrow.Fail(new IOException("The original asset consumer ended before its copied record settled."));
                    await pushed.ConfigureAwait(false);
                }
                async Task<string> Digest(ProfileTransferAssetRecordHeader record, CancellationToken ct)
                {
                    ct.ThrowIfCancellationRequested(); Begin(record); var exact = ExactRecord(record);
                    var digest = actual.ActualRecordHash().GetHashAndReset(); string value;
                    try { value = Convert.ToHexStringLower(digest); }
                    finally { CryptographicOperations.ZeroMemory(digest); }
                    if (value != exact.Target.PlaintextSha256) throw Invalid();
                    mailAssetBorrow!.CompleteSource(value);
                    await mailAssetConsumer!.ConfigureAwait(false);
                    await mailAssetBorrow.JoinCopiedReadsAsync().ConfigureAwait(false);
                    return value;
                }
                // Validation's hash is physically retired before this consumer.
                // Reset the factory-return witness for this distinct real hash.
                if (actual.recordHash is not null) throw Invalid();
                actual.recordHashAttempted = false; actual.recordHashReturned = false;
                while (await reader.ReadNextRecordAsync(input.ReadForPackAsync, Content, Digest, token).ConfigureAwait(false) is { } record)
                {
                    var exact = ExactRecord(record.Header);
                    if (record.Terminal.ActualPlaintextLength != exact.Target.PlaintextLength ||
                        record.Terminal.PlaintextSha256 != exact.Target.PlaintextSha256 ||
                        mailAssetBorrow is null || !ReferenceEquals(mailAssetBorrow.Record, exact) ||
                        !mailAssetBorrow.IsSettled) throw Invalid();
                    mailAssetBorrow.Sever(); mailAssetBorrow = null; mailAssetConsumer = null; ordinal++;
                }
                var summary = reader.KnownSummary ?? throw Invalid(); var expected = 0;
                foreach (var record in plan.MailAssets) if (record.Item == actual.currentItem) expected++;
                if (ordinal != expected || summary.Terminal.RecordCount != expected ||
                    summary.Terminal.CompleteEncodedPackLength != item!.PlaintextLength || mailAssetBorrow is not null) throw Invalid();
                await input.JoinBorrowedMemoryAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            { first = error; if (!ReferenceEquals(error,actual.FirstRetirementFailure)) actual.ConsumptionBody(error); mailAssetBorrow?.Fail(error); }
            finally
            {
                if (mailAssetConsumer is { } callback)
                    try { await callback.ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; if (!ReferenceEquals(error,actual.FirstRetirementFailure)) actual.ConsumptionBody(error); }
                if (mailAssetBorrow is { } held)
                    try { await held.JoinCopiedReadsAsync().ConfigureAwait(false); held.Sever(); mailAssetBorrow = null; mailAssetConsumer = null; }
                    catch (Exception error) { first ??= error; actual.Retirement(error); }
                try { actual.recordHash?.Dispose(); actual.recordHash = null; }
                catch (Exception error) { first ??= error; actual.Retirement(error); }
                if (actual.recordHashAttempted && !actual.recordHashReturned)
                { var error = new IOException("The consumed asset hash factory remains unconfirmed."); first ??= error; actual.Retirement(error); }
            }
            if (actual.FirstBodyFailure is { } body) ExceptionDispatchInfo.Capture(body).Throw();
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        private static async Task ConsumeAfterStartAsync(Task start, OwnedConsumptionRecord record,
            Func<OwnedConsumptionRecord, CancellationToken, Task> consume, CancellationToken token)
        {
            await start.ConfigureAwait(false);
            try { await (consume(record, token) ?? throw Invalid()).ConfigureAwait(false); }
            catch (Exception error) { record.Fail(error); throw; }
        }
        internal void RequireRecord(OwnedConsumptionRecord record)
        { RequireCurrent(); if (!mailAssetStarted || !ReferenceEquals(mailAssetBorrow, record)) throw Invalid(); }
        internal void RecordMailAssetBody(Exception error) => session?.ConsumptionBody(error);
        internal void RecordMailAssetRetirement(Exception error) => session?.Retirement(error);
        internal bool IsMailAssetRetirement(Exception error) => ReferenceEquals(session?.FirstRetirementFailure,error);
        internal Task JoinCopiedReadsAsync()
        {
            lock (gate)
            {
                if (joined is not null) return joined;
                closing = true; return joined = JoinCopiedReadsActualAsync();
            }
        }
        private async Task JoinCopiedReadsActualAsync()
        {
            if (actualMailAssetRead is { } assets)
                try { await assets.ConfigureAwait(false); } catch { /* The exact source A/B are retained. */ }
            if (mailAssetBorrow is not null || mailAssetConsumer is { IsCompleted: false } || session?.recordHash is not null)
                throw session?.FirstRetirementFailure ?? new IOException("The original asset record borrowers have not physically retired.");
            if (actualAppearanceRead is { } appearance)
                try { await appearance.ConfigureAwait(false); } catch { /* Original A/B retained, no retry. */ }
            if (appearanceStarted && session is { } appearanceIssuer &&
                (appearanceIssuer.documentProjection is not null || appearanceIssuer.documentBytes is not null ||
                    appearanceIssuer.documentModelCredit != 0))
                throw appearanceIssuer.FirstRetirementFailure ?? new IOException("The original appearance projection has not physically retired.");
            if (actualTaskRead is { } task)
                try { await task.ConfigureAwait(false); } catch { /* Exact source A/B remain retained. */ }
            if (taskStarted && session is { } taskIssuer &&
                (taskIssuer.taskProjection is not null || taskIssuer.taskConsumeTask is { IsCompleted: false } ||
                    taskIssuer.taskFrameReadTask is { IsCompleted: false }))
                throw taskIssuer.FirstRetirementFailure ?? new IOException("The original consumed Task projection has not physically retired.");
            if (actualPeerTableRead is { } table)
                try { await table.ConfigureAwait(false); } catch { /* Exact source A/B remain retained. */ }
            if (peerTableStarted && session is { } issuer &&
                (issuer.sqlProjection is not null || issuer.sqlConsumeTask is { IsCompleted: false }))
                throw issuer.FirstRetirementFailure ?? new IOException("The original consumed SQL projection has not physically retired.");
            if (actualComposerRestoreRead is { } composer)
                try { await composer.ConfigureAwait(false); } catch { /* original source A/B retained */ }
            if (composerRestoreStarted && session is { } composerIssuer &&
                (composerIssuer.composerProjection is not null || composerIssuer.documentProjection is not null ||
                 composerIssuer.composerWire is not null || composerIssuer.documentBytes is not null ||
                 composerIssuer.FirstRetirementFailure is not null))
                throw composerIssuer.FirstRetirementFailure ?? new IOException("The actual Composer source model has not retired.");
            var actual = actualRead;
            if (actual is not null) try { await actual.ConfigureAwait(false); } catch { /* Settled read A retained in actual Session. */ }
            lock (gate) if (busy) throw new IOException("The actual copied destination has not settled.");
            if (read is { } held) await held.JoinBorrowedMemoryAsync().ConfigureAwait(false);
        }
        internal void SeverAfterActualPayloadClose()
        {
            var actual = session ?? throw Invalid();
            if (joined?.IsCompletedSuccessfully != true || actual.payload is not null || actual.partialStage is not null) throw Invalid();
            session = null; child = null; item = null; read = null; actualRead = null; actualPeerTableRead = null; actualTaskRead = null; actualAppearanceRead = null; actualMailAssetRead = null; actualComposerRestoreRead = null; joined = null;
        }
    }
    // Issued only inside the same authenticated pack's one-shot callback. Its
    // single source chunk stays borrowed until the actual native reader copies
    // it. This child settles its own copied memory, never its encompassing item.
    internal sealed class OwnedConsumptionRecord
    {
        private OwnedConsumptionItem? owner;
        internal MailAssetRecord Record { get; }
        private readonly object gate = new();
        private TaskCompletionSource changed = Signal();
        private TaskCompletionSource? copied;
        private ReadOnlyMemory<byte> chunk;
        private int position;
        private long sourceBytes, copiedBytes;
        private bool eof, busy, closing;
        private Exception? first;
        private Task<int>? actualRead;
        private Task? joined;
        private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal OwnedConsumptionRecord(OwnedConsumptionItem owner, MailAssetRecord record) { this.owner = owner; Record = record; }
        internal bool IsSettled => joined?.IsCompletedSuccessfully == true;
        internal void RequireCurrent(PeerImportPlan plan)
        {
            var actual = owner ?? throw Invalid(); actual.RequireRecord(this);
            if (!actual.PeerImportDisposition(plan).MailAssetPack) throw Invalid();
            var found = false;
            foreach (var record in plan.MailAssets) if (ReferenceEquals(record, Record)) found = true;
            if (!found) throw Invalid();
        }
        private void Pulse()
        { var prior = changed; changed = Signal(); prior.TrySetResult(); }
        internal async Task PushCopiedChunkAsync(ReadOnlyMemory<byte> bytes)
        {
            Task complete;
            lock (gate)
            {
                if (first is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
                if (closing || eof || bytes.IsEmpty || !chunk.IsEmpty || copied is not null ||
                    bytes.Length > ProfileTransferAssetPackCodec.ChunkBytes || bytes.Length > Record.Target.PlaintextLength - sourceBytes)
                    throw Invalid();
                sourceBytes = checked(sourceBytes + bytes.Length); chunk = bytes; position = 0;
                copied = Signal(); complete = copied.Task; Pulse();
            }
            try { await complete.ConfigureAwait(false); }
            finally { bytes = default; }
        }
        internal void CompleteSource(string digest)
        {
            lock (gate)
            {
                if (first is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
                if (closing || eof || !chunk.IsEmpty || copied is not null || sourceBytes != Record.Target.PlaintextLength ||
                    digest != Record.Target.PlaintextSha256) throw Invalid();
                eof = true; Pulse();
            }
        }
        internal Task<int> ReadCopiedAsync(Memory<byte> destination, CancellationToken token)
        {
            (owner ?? throw Invalid()).RequireRecord(this); token.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (busy || closing || destination.IsEmpty || actualRead is { IsCompleted: false }) throw Invalid();
                busy = true;
                var start = Signal(); actualRead = ReadActualAsync(start.Task, destination, token);
                start.TrySetResult(); return actualRead;
            }
        }
        private async Task<int> ReadActualAsync(Task start, Memory<byte> destination, CancellationToken token)
        {
            await start.ConfigureAwait(false);
            try
            {
                while (true)
                {
                    Task wait;
                    lock (gate)
                    {
                        if (first is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
                        if (!chunk.IsEmpty)
                        {
                            var n = Math.Min(destination.Length, chunk.Length - position);
                            chunk.Span.Slice(position, n).CopyTo(destination.Span); position += n; copiedBytes = checked(copiedBytes + n);
                            if (position == chunk.Length)
                            { chunk = default; position = 0; var done = copied ?? throw Invalid(); copied = null; done.TrySetResult(); }
                            return n;
                        }
                        if (eof) return 0;
                        wait = changed.Task;
                    }
                    await wait.WaitAsync(token).ConfigureAwait(false);
                }
            }
            catch (Exception error) { Fail(error); throw; }
            finally { destination = default; lock (gate) busy = false; }
        }
        internal void Fail(Exception error)
        {
            lock (gate)
            {
                first ??= error; chunk = default; position = 0;
                var pending = copied; copied = null; pending?.TrySetException(first); Pulse();
            }
            if (owner is { } actual && !actual.IsMailAssetRetirement(error)) actual.RecordMailAssetBody(error);
        }
        internal void RecordRetirement(Exception error)
        { owner?.RecordMailAssetRetirement(error); Fail(error); }
        internal Task JoinCopiedReadsAsync()
        {
            lock (gate)
            {
                if (joined is not null) return joined;
                closing = true; return joined = JoinActualAsync();
            }
        }
        private async Task JoinActualAsync()
        {
            if (actualRead is { } actual) try { await actual.ConfigureAwait(false); } catch { /* Actual source A is retained. */ }
            lock (gate)
                if (busy || !chunk.IsEmpty || copied is not null || first is null && (!eof || copiedBytes != Record.Target.PlaintextLength))
                    throw new IOException("The original asset's copied memory is not settled.");
        }
        internal void Sever()
        {
            lock (gate)
            { if (!IsSettled || busy || !chunk.IsEmpty || copied is not null) throw Invalid(); owner = null; actualRead = null; }
        }
    }
}
