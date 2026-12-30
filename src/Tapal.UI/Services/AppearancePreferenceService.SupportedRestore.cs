using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed partial class AppearancePreferenceService
{
    private bool restoreTargetCreated;
    public ISupportedRestoreAppearanceTarget CreateSupportedRestoreTarget(ProfilePhysicalResourceLoan actualRootPhysical,
        Func<ProfilePhysicalResourceLoan> actualProducerPhysical, Action requireCurrent,
        Action requireConfirmedHigherRetirement, Action<Exception> recordBody, Action<Exception> recordRetirement)
    {
        ArgumentNullException.ThrowIfNull(actualRootPhysical); ArgumentNullException.ThrowIfNull(actualProducerPhysical);
        ArgumentNullException.ThrowIfNull(requireCurrent); ArgumentNullException.ThrowIfNull(requireConfirmedHigherRetirement);
        ArgumentNullException.ThrowIfNull(recordBody); ArgumentNullException.ThrowIfNull(recordRetirement); requireCurrent();
        if (restoreTargetCreated || ProfileDocumentMutationOwnership.GetActualRetirementDomain(this) is not null ||
            Contract.OriginalRestorePolicy != PreferenceOriginalRestorePolicy.CurrentAppearanceFreshTargetPrerequisite ||
            Contract.TransferPolicy != PreferenceTransferPolicy.NotAvailable) throw new InvalidOperationException("The original appearance target is unavailable.");
        restoreTargetCreated = true;
        return new OriginalAppearanceRestoreTarget(this, actualRootPhysical, actualProducerPhysical, requireCurrent,
            requireConfirmedHigherRetirement, recordBody, recordRetirement);
    }
    private sealed class OriginalAppearanceRestoreTarget : ISupportedRestoreAppearanceTarget
    {
        private readonly AppearancePreferenceService store;
        private readonly ProfilePhysicalResourceLoan rootPhysical;
        private readonly Func<ProfilePhysicalResourceLoan> actualProducerPhysical;
        private readonly Action requireCurrent, requireHigherRetirement;
        private readonly Action<Exception> recordBody, recordRetirement;
        private readonly object gate = new();
        private readonly OwnerOnlyFileWriter.RestoreTemporaryCustody temporary;
        private readonly ProfileOwnedDatabaseLease.FreshDocumentLockObservation freshLock = new();
        private readonly SupportedRestoreAppearanceUncertaintyObservation uncertainty = new();
        private Task? producer, close;
        private TaskCompletionSource? physicalCompletion;
        private ProfilePhysicalResourceLoan? actualChildPhysical;
        private Exception? bodyFailure, retirementFailure;
        private SupportedRestoreAppearancePublicationObservation? unknown, published;
        private SupportedRestoreAppearanceValues? verified;
        private int publicationState;
        private bool closing;
        internal OriginalAppearanceRestoreTarget(AppearancePreferenceService store, ProfilePhysicalResourceLoan root,
            Func<ProfilePhysicalResourceLoan> producerPhysical, Action requireCurrent, Action requireHigherRetirement,
            Action<Exception> recordBody, Action<Exception> recordRetirement)
        {
            this.store = store; rootPhysical = root; actualProducerPhysical = producerPhysical;
            this.requireCurrent = requireCurrent; this.requireHigherRetirement = requireHigherRetirement;
            this.recordBody = recordBody; this.recordRetirement = recordRetirement;
            temporary = new(RecordBody, RecordRetirement); // retained before native lifecycle/temp factories
        }
        private void RequireCurrent()
        {
            requireCurrent();
            if (closing || bodyFailure is not null || retirementFailure is not null || rootPhysical.FirstRetirementFailure is not null)
                throw new InvalidOperationException("The original appearance restore owner is no longer current.");
        }
        private void RecordBody(Exception error)
        { lock (gate) bodyFailure ??= error; try { recordBody(error); } catch { /* Earliest actual A retained. */ } }
        private void RecordRetirement(Exception error)
        { lock (gate) retirementFailure ??= error; try { recordRetirement(error); } catch { /* Actual B retained. */ } }
        public SupportedRestoreAppearancePublicationObservation? ActualPublication => Volatile.Read(ref publicationState) switch
        { 2 => published, 1 => unknown, _ => null };
        public SupportedRestoreAppearanceValues? ExactVerifiedValues => Volatile.Read(ref verified);
        public Task? ActualPhysicalSettlement => physicalCompletion?.Task;
        public SupportedRestoreAppearanceUncertaintyObservation PhysicalUncertainty => uncertainty;
        public Task ImportOnceAsync(SupportedRestoreAppearanceCarrier carrier,
            Func<Func<SupportedRestoreAppearanceValues, CancellationToken, Task>, CancellationToken, Task> consumeOriginal,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(carrier); ArgumentNullException.ThrowIfNull(consumeOriginal);
            lock (gate)
            {
                cancellationToken.ThrowIfCancellationRequested(); RequireCurrent();
                if (producer is not null || carrier.ReceiverBytes != AppearanceRestoreProjection.ReceiverBytes ||
                    carrier.SourcePeakBytes < AppearanceRestoreProjection.SourceProjectionBytes) throw new InvalidOperationException("The original appearance carrier is unavailable.");
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                physicalCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                producer = RunActualAsync(start.Task, carrier, consumeOriginal, cancellationToken);
                start.TrySetResult(); return producer;
            }
        }
        private async Task RunActualAsync(Task start, SupportedRestoreAppearanceCarrier carrier,
            Func<Func<SupportedRestoreAppearanceValues, CancellationToken, Task>, CancellationToken, Task> consumeOriginal,
            CancellationToken token)
        {
            await start.ConfigureAwait(false);
            ProfileOwnedDatabaseLease? lifecycle = null; IProfileMutationExecution? execution = null; Exception? first = null;
            try
            {
                RequireCurrent();
                var parent = actualProducerPhysical();
                if (!ReferenceEquals(parent, ProfileMutationDomain.CurrentPhysicalResources)) throw new InvalidOperationException("The original producer loan is unavailable.");
                store.RequireFreshAppearanceTarget(actualLease: null, allowedTemporary: null);
                lifecycle = await ProfileDocumentMutationOwnership.AcquireDocumentLifecycleAsync(store.path, store, token, requireNewLock: true, freshLockObservation: freshLock).ConfigureAwait(false);
                execution = lifecycle.EnterExecution();
                actualChildPhysical = ProfileMutationDomain.CurrentPhysicalResources ?? throw new InvalidOperationException("The actual document loan is unavailable.");
                if (ReferenceEquals(parent, actualChildPhysical)) throw new InvalidOperationException("The document child loan was not admitted.");
                RequireCurrent(); store.RequireFreshAppearanceTarget(actualLease: lifecycle, allowedTemporary: null);
                var seen = 0;
                await consumeOriginal(async (values, cancellation) =>
                {
                    RequireCurrent();
                    if (++seen != 1 || values.SchemaVersion != CurrentSchemaVersion) throw new InvalidOperationException("The original appearance source changed.");
                    unknown = new(carrier, SupportedRestoreAppearancePublicationState.Unknown, values);
                    published = new(carrier, SupportedRestoreAppearancePublicationState.Published, values);
                    var preferences = new AppearancePreferences(values.SchemaVersion, values.ThemeMode, values.Density,
                        values.ReducedMotionOverride, values.HighContrastEnabled, values.UiLanguageTag);
                    using var buffers = ProfileDocumentBufferScope.ReserveOptional() ?? throw new InvalidOperationException("The document buffer loan is unavailable.");
                    try
                    {
                        var text = AppJsonSerializer.Serialize(preferences, JsonOptions) + Environment.NewLine;
                        var expected = buffers.Produce(() => new UTF8Encoding(false, true).GetBytes(text));
                        if (expected.Length > AppearanceRestoreProjection.MaximumOutputBytes) throw new InvalidDataException("The current appearance output exceeds its admitted bound.");
                        var written = await OwnerOnlyFileWriter.WriteAllTextAtomicGuardedAsync(store.path, text, cancellation,
                            gate, () => { RequireCurrent(); store.RequireFreshAppearanceTarget(lifecycle, temporary.TemporaryPath); return true; },
                            () => Volatile.Write(ref publicationState, 1),
                            () => Volatile.Write(ref publicationState, 2), overwrite: false, restoreCustody: temporary).ConfigureAwait(false);
                        if (!written || Volatile.Read(ref publicationState) != 2) throw new InvalidOperationException("The appearance publication was not observed.");
                        RequireCurrent();
                        await VerifyExactPublishedAsync(preferences, expected, buffers, cancellation).ConfigureAwait(false);
                        RequireCurrent(); Volatile.Write(ref verified, values);
                    }
                    catch (Exception error) { RecordBody(error); buffers.RecordBodyFailure(error); throw; }
                }, token).ConfigureAwait(false);
                RequireCurrent(); if (seen != 1 || verified is null) throw new InvalidOperationException("The original appearance source did not settle.");
            }
            catch (Exception error) { RecordBody(error); lock (gate) first = bodyFailure ?? error; }
            finally
            {
                if (execution is not null) try { execution.Dispose(); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                // An unreturned wrapper can still have the exact original slot
                // or genuinely constructed lease retained before the await.
                try { await freshLock.RetireActualRetainedChildAsync().ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                if (freshLock.FactoryAttempted && !freshLock.ActualStreamReturned)
                    uncertainty.RetainUnconfirmedOriginalEffect(SupportedRestoreAppearancePhysicalUncertainty.LockConstructorEffectUnconfirmed);
                temporary.ObserveNeverInvokedFactory();
                if (temporary.PendingPath)
                    uncertainty.RetainUnconfirmedOriginalEffect(SupportedRestoreAppearancePhysicalUncertainty.TemporaryPathEffectUnconfirmed);
                if (actualChildPhysical?.FirstRetirementFailure is { } child) { first ??= child; RecordRetirement(child); }
                try { requireHigherRetirement(); }
                catch (Exception error)
                {
                    first ??= error;
                    if (!ReferenceEquals(error, uncertainty.Refusal)) RecordRetirement(error);
                }
                if (retirementFailure is { } debt) physicalCompletion!.TrySetException(debt);
                else if (uncertainty.Actual != SupportedRestoreAppearancePhysicalUncertainty.None)
                {
                    first ??= uncertainty.Refusal;
                    physicalCompletion!.TrySetException(uncertainty.Refusal);
                }
                else physicalCompletion!.TrySetResult();
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        private async Task VerifyExactPublishedAsync(AppearancePreferences intended, byte[] expected,
            ProfileDocumentBufferScope buffers, CancellationToken token)
        {
            var raw = buffers.Produce(() => new byte[AppearanceRestoreProjection.MaximumOutputBytes + 1]);
            await using var file = ProfileDocumentPhysicalScope<FileStream>.Acquire(() => new FileStream(store.path,
                FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan));
            try
            {
                var count = 0;
                while (count < raw.Length)
                {
                    var read = await file.Actual.ReadAsync(raw.AsMemory(count), token).ConfigureAwait(false);
                    if (read == 0) break; count = checked(count + read);
                }
                if (count > AppearanceRestoreProjection.MaximumOutputBytes || count != expected.Length ||
                    !raw.AsSpan(0, count).SequenceEqual(expected)) throw new InvalidDataException("The actual published appearance bytes differ.");
                var text = new UTF8Encoding(false, true).GetString(raw, 0, count);
                using var parsed = ProfileDocumentPhysicalScope<JsonDocument>.Acquire(() => JsonDocument.Parse(text,
                    new JsonDocumentOptions { MaxDepth = 2 }));
                try
                {
                    if (parsed.Actual.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("The published appearance shape differs.");
                    var fields = 0; var seen = 0;
                    foreach (var member in parsed.Actual.RootElement.EnumerateObject())
                    {
                        var bit = member.Name switch { "schemaVersion" => 1, "themeMode" => 2, "density" => 4,
                            "reducedMotionOverride" => 8, "highContrastEnabled" => 16, "uiLanguageTag" => 32, _ => 0 };
                        if (bit == 0 || (seen & bit) != 0) throw new InvalidDataException("The published appearance members differ.");
                        seen |= bit; fields++;
                    }
                    if (seen != 63 || fields != 6 || parsed.Actual.RootElement.GetProperty("schemaVersion").GetRawText() != "3" ||
                        AppJsonSerializer.Deserialize<AppearancePreferences>(text, JsonOptions) != intended)
                        throw new InvalidDataException("The published appearance values differ.");
                }
                catch (Exception error) { RecordBody(error); parsed.RecordBodyFailure(error); throw; }
            }
            catch (Exception error) { RecordBody(error); file.RecordBodyFailure(error); throw; }
        }
        public ValueTask DisposeAsync() { lock (gate) return new(close ??= CloseActualAsync()); }
        private async Task CloseActualAsync()
        {
            closing = true;
            if (producer is { } actual) try { await actual.ConfigureAwait(false); } catch { /* Original body remains retained. */ }
            if (physicalCompletion is { } physical) await physical.Task.ConfigureAwait(false);
        }
    }
    private void RequireFreshAppearanceTarget(ProfileOwnedDatabaseLease? actualLease, string? allowedTemporary)
    {
        if (path.Length > 4096 || new UTF8Encoding(false, true).GetByteCount(path) > 4096)
            throw new InvalidDataException("The original appearance target path exceeds its admitted bound.");
        actualLease?.RequireActualFreshDocumentLock(path);
        var directory = Path.GetDirectoryName(path)!;
        if (new DirectoryInfo(directory).LinkTarget is not null || Directory.Exists(directory) &&
            (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The selected appearance directory is linked.");
        if (!Directory.Exists(directory)) return;
        var count = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            if (++count > 4096) throw new InvalidDataException("The selected appearance sibling bound was exceeded.");
            if (entry == allowedTemporary)
            { if (new FileInfo(entry).LinkTarget is not null) throw new InvalidDataException("The original temporary path became linked."); continue; }
            var name = Path.GetFileName(entry);
            if (actualLease is not null && string.Equals(entry, Path.GetFullPath(path) + ".lifecycle.lock", StringComparison.Ordinal))
            { actualLease.RequireActualFreshDocumentLock(path); continue; }
            if (name.StartsWith("appearance-preferences", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith(".appearance-preferences", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The fresh appearance target has a conflicting document or temporary member.");
        }
    }
}
