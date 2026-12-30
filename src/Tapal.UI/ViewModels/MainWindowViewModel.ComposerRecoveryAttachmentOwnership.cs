using System.Security.Cryptography;
using Tapal.App.Services;
using Tapal.Data.Store.Documents;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // These four slots replace only the original recovery references. Root has
    // already retained the service-issued result lifetime before this partially
    // constructed Main is bound, so constructor failure cannot lose its outputs.
    private ComposerRecoveryAttachmentConsumer? composerRecoveryAttachmentConsumer;
    private readonly ComposerRecoverySnapshot?[] ordinaryComposerRecoveryAttachmentSlots = new ComposerRecoverySnapshot?[4];
    private bool soleMemoryUncertainEmergencyCopySaved;
    private string? lastEmergencyUncertainCopyPath;

    public bool HasSoleMemoryUncertainComposerSubmission =>
        uncertainComposerSubmission is { } fallback &&
        (composerRecoveryState is null ||
         composerRecoveryState.IsRetired ||
         !string.Equals(composerRecoveryState.RecoveryId, fallback.RecoveryId, StringComparison.Ordinal));

    internal string? LastEmergencyUncertainCopyPath => lastEmergencyUncertainCopyPath;

    private ComposerRecoverySnapshot? GetComposerRecoveryAttachmentSlot(int index)
        => composerRecoveryAttachmentConsumer is { } actual ? actual.Get(index) : ordinaryComposerRecoveryAttachmentSlots[index];
    private readonly long[] composerRecoveryAttachmentSlotIntents = new long[4];
    private void SetComposerRecoveryAttachmentSlot(int index, ComposerRecoverySnapshot? value)
        => _ = TrySetComposerRecoveryAttachmentSlotOwned(index, value, static () => true);
    private bool TrySetComposerRecoveryAttachmentSlotOwned(int index, ComposerRecoverySnapshot? value, Func<bool> owns)
    {
        ArgumentNullException.ThrowIfNull(owns);
        var prior = GetComposerRecoveryAttachmentSlot(index);
        var intent = Interlocked.Increment(ref composerRecoveryAttachmentSlotIntents[index]);
        bool Current() => intent == Interlocked.Read(ref composerRecoveryAttachmentSlotIntents[index]) && owns();
        if (!Current()) return false;
        // Future native withdrawal and its recheck belong HERE; its frozen
        // ordinary-setter literal must be explicitly composed exactly once.
        if (composerRecoveryAttachmentConsumer is { } actual) actual.Set(index, value);
        else ordinaryComposerRecoveryAttachmentSlots[index] = value;
        var stored = Current() && ReferenceEquals(GetComposerRecoveryAttachmentSlot(index), value);
        if (prior is not null && !ReferenceEquals(prior, value))
        {
            RetireDisplacedComposerSnapshotAttachments(prior);
        }
        return stored;
    }
    private ComposerRecoveryCodec.Captured CaptureActualComposerAttachments(ComposerRecoverySnapshot source, CancellationToken token)
        => composerRecoveryAttachmentConsumer is null ? ComposerRecoveryCodec.Capture(source, token) :
            composerRecoveryService.CaptureForActualComposerConsumer(source, token, composerRecoveryAttachmentConsumer);
    private static ComposerRecoverySnapshot BindComposerRecoveryAlias(ComposerRecoverySnapshot original, ComposerRecoverySnapshot alias)
        => ComposerRecoveryAttachmentOutput.BindAlias(original, alias);

    internal bool TryCheckSoleMemoryUncertainCloseGuard(out string warning)
    {
        if (!disposed && HasSoleMemoryUncertainComposerSubmission && !soleMemoryUncertainEmergencyCopySaved)
        {
            warning =
                "Keep Tapal open and save a recovery copy: your captured send exists only in memory because local recovery storage could not confirm it.";
            HasComposerRecovery = true;
            ComposerRecoveryStatus = warning;
            StatusText = "Recovery copy needed before closing";
            OnPropertyChanged(nameof(CanExportComposerRecovery));
            return true;
        }

        warning = string.Empty;
        return false;
    }

    private async Task TryPersistEmergencyUncertainSubmissionCopyAsync()
    {
        if (!HasSoleMemoryUncertainComposerSubmission ||
            soleMemoryUncertainEmergencyCopySaved ||
            uncertainComposerSubmission is not { } fallback ||
            (fallback.PreparedSend is null && fallback.PreparedScheduledSend is null))
        {
            return;
        }

        try
        {
            using var document = ComposerRecoveryExportDocument.Create(fallback);
            await using var memory = new MemoryStream();
            await document.WriteAsync(memory, CancellationToken.None).ConfigureAwait(false);
            var recoveryDir = Path.Combine(platformServices.Paths.DataDirectory, "recovery");
            Directory.CreateDirectory(recoveryDir);
            var emergencyPath = Path.Combine(
                recoveryDir,
                $"emergency-{fallback.RecoveryId}-{fallback.Revision}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..8]}.eml");
            var bytes = memory.ToArray();
            try
            {
                await OwnerOnlyFileWriter.WriteAllBytesAtomicCreateNewAsync(
                    emergencyPath,
                    bytes,
                    CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
            soleMemoryUncertainEmergencyCopySaved = true;
            lastEmergencyUncertainCopyPath = emergencyPath;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Emergency uncertain recovery export held: {error.GetType().Name}");
        }
    }

    internal void RetireAllComposerRecoveryAttachmentBytesOnDisposal()
    {
        var toZero = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < 4; index++)
        {
            var current = GetComposerRecoveryAttachmentSlot(index);
            if (composerRecoveryAttachmentConsumer is { } actual) actual.Set(index, null);
            else ordinaryComposerRecoveryAttachmentSlots[index] = null;

            if (current is not null && !ComposerRecoveryAttachmentOutput.ClearOwned(current))
            {
                foreach (var attachment in current.Attachments)
                {
                    if (attachment.Content is { Length: > 0 } content)
                        toZero.Add(content);
                }
            }
        }
        if (composerDraftPublication is { } publication)
        {
            composerDraftPublication = null;
            if (publication.Expected is { } expected && !ComposerRecoveryAttachmentOutput.ClearOwned(expected))
            {
                foreach (var attachment in expected.Attachments)
                {
                    if (attachment.Content is { Length: > 0 } content)
                        toZero.Add(content);
                }
            }
            if (publication.Marker is { } marker && !ComposerRecoveryAttachmentOutput.ClearOwned(marker))
            {
                foreach (var attachment in marker.Attachments)
                {
                    if (attachment.Content is { Length: > 0 } content)
                        toZero.Add(content);
                }
            }
        }
        foreach (var attachment in Composer.Attachments)
        {
            if (attachment.Content is { Length: > 0 } content)
                toZero.Add(content);
        }
        foreach (var buffer in toZero)
        {
            if (buffer.Length > 0)
                CryptographicOperations.ZeroMemory(buffer);
        }
    }

    private void RetireDisplacedComposerSnapshotAttachments(ComposerRecoverySnapshot? snapshot)
    {
        if (snapshot is null || snapshot.Attachments.Count == 0) return;
        if (ComposerRecoveryAttachmentOutput.ClearOwned(snapshot)) return;
        RetireUnretainedAttachmentArrays(snapshot.Attachments.Select(attachment => attachment.Content));
    }

    private void RetireUnretainedAttachmentArrays(IEnumerable<byte[]?> candidates)
    {
        HashSet<byte[]>? retained = null;
        foreach (var candidate in candidates)
        {
            if (candidate is null || candidate.Length == 0) continue;
            retained ??= CollectRetainedComposerAttachmentArrays();
            if (!retained.Contains(candidate))
            {
                CryptographicOperations.ZeroMemory(candidate);
            }
        }
    }

    private HashSet<byte[]> CollectRetainedComposerAttachmentArrays()
    {
        var retained = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < 4; index++)
        {
            var slotSnapshot = GetComposerRecoveryAttachmentSlot(index);
            if (slotSnapshot is null) continue;
            foreach (var attachment in slotSnapshot.Attachments)
                retained.Add(attachment.Content);
        }
        if (composerDraftPublication is { } publication)
        {
            if (publication.Expected is not null)
            {
                foreach (var attachment in publication.Expected.Attachments)
                    retained.Add(attachment.Content);
            }
            if (publication.Marker is not null)
            {
                foreach (var attachment in publication.Marker.Attachments)
                    retained.Add(attachment.Content);
            }
        }
        foreach (var attachment in Composer.Attachments)
        {
            retained.Add(attachment.Content);
        }
        return retained;
    }
}
