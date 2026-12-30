using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Avalonia.Media.Imaging;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly SemaphoreSlim remoteTrustEffectSlot = new(1, 1);
    // An uncertain removal stays fail-closed for this session even when an
    // unrelated settings reload rereads the old private document.
    private readonly ConcurrentDictionary<string, byte> remoteTrustRemovalHolds =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> remoteTrustAfterClearAllows =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> remoteSenderTrustIntent =
        new(StringComparer.OrdinalIgnoreCase);
    private long remoteSenderTrustIntentRevision;
    private long remoteGlobalTrustClearIntentRevision;
    private long remoteImageRequestRevision;
    private long remoteImageIntentRevision;
    private long remoteContentPolicyRevision;
    // 0 = no clear, 1 = clear attempted/unknown, 2 = clear acknowledged.
    // The session gate also rejects a stale settings reload after clear.
    private int remoteTrustAllRevocationState;
    private sealed class AutomaticRemoteImageOperation(
        FilesPageProducerCoordinator.Flight flight,
        RemoteContentActionContext context, long request)
    {
        internal FilesPageProducerCoordinator.Flight Flight { get; } = flight;
        internal RemoteContentActionContext Context { get; } = context;
        internal long Request { get; } = request;
        internal int SenderSettingsRevoked;
    }

    private AutomaticRemoteImageOperation? remoteAutomaticImageOperation;

    private void RevokeCurrentAutomaticRemoteImagesForSenderSettings()
    {
        var automatic = Volatile.Read(ref remoteAutomaticImageOperation);
        if (automatic is null) return;
        // Reserve the privacy intent before invoking cancellation callbacks.
        // The producer owns the exact-detail cleanup and joins it in finally.
        Volatile.Write(ref automatic.SenderSettingsRevoked, 1);
        mailContentRemoteImageFlights?.RevokeCurrentIf(automatic.Flight);
    }

    private async Task ResetSenderRevokedAutomaticRemoteImagesAsync(
        AutomaticRemoteImageOperation operation)
    {
        bool Owns() =>
            ReferenceEquals(Volatile.Read(ref remoteAutomaticImageOperation), operation) &&
            Volatile.Read(ref operation.SenderSettingsRevoked) != 0 &&
            operation.Request == Volatile.Read(ref remoteImageRequestRevision) &&
            operation.Request == Volatile.Read(ref remoteImageIntentRevision) &&
            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
            IsCurrentRemoteContentAction(operation.Context);

        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!Owns()) return false;
                foreach (var image in operation.Context.Detail.RemoteImages)
                {
                    if (!Owns()) return false;
                    if (!image.IsLoading) continue;
                    try
                    {
                        if (!image.TryResetBlockedOwned(Owns)) return false;
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        // Storage may already be reset. An equal-state retry
                        // drains this image's pending notification family.
                        System.Diagnostics.Debug.WriteLine(
                            $"Remote image cancellation notification held: {error.GetType().Name}");
                        if (!Owns()) return false;
                        try
                        {
                            if (!image.TryResetBlockedOwned(Owns)) return false;
                        }
                        catch (Exception retryError) when (retryError is not OutOfMemoryException)
                        {
                            System.Diagnostics.Debug.WriteLine(
                                $"Remote image cancellation retry held: {retryError.GetType().Name}");
                            return false;
                        }
                    }
                }
                return Owns() && TryNotifyRemoteMessageContentChanged(Owns);
            }, CancellationToken.None);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Remote image cancellation projection held: {error.GetType().Name}");
        }
    }

    private bool HasUnconfirmedRemoteTrustRemoval =>
        Volatile.Read(ref remoteTrustAllRevocationState) == 1 ||
        remoteTrustRemovalHolds.Values.Any(state => state == 0);

    private bool IsRemoteSenderTrustedForAutomaticImages(string sender) =>
        Volatile.Read(ref senderSettingsSnapshotTrustHeld) == 0 &&
        Volatile.Read(ref senderSettingsTrustedServiceIntentRevision) ==
            senderPreferenceService.MutationIntentRevision &&
        senderPreferenceService.PendingMutationCount == 0 &&
        !remoteTrustRemovalHolds.ContainsKey(sender) &&
        (Volatile.Read(ref remoteTrustAllRevocationState) == 0 ||
            remoteTrustAfterClearAllows.ContainsKey(sender)) &&
        remoteContentTrustedSenders.Contains(sender);

    private bool OwnsRemoteSenderTrustIntent(string sender, long revision) =>
        remoteSenderTrustIntent.TryGetValue(sender, out var current) &&
        current == revision;

    private void RetireCurrentRemoteImagesForTrustRevocation(
        RemoteContentActionContext context, Func<bool> stillOwns)
    {
        bool Owns() => stillOwns() &&
            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
            IsCurrentRemoteContentAction(context);
        if (BlockRemoteContent)
        {
            foreach (var image in context.Detail.RemoteImages)
            {
                if (!Owns()) return;
                try
                {
                    if (!image.TryResetBlockedOwned(Owns)) return;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    // Storage may already be reset when an observer throws.
                    // One exact-owner, equal-state retry drains its remaining
                    // image/placeholder/accessibility notification family.
                    System.Diagnostics.Debug.WriteLine(
                        $"Remote image revocation notification held: {error.GetType().Name}");
                    if (!Owns()) return;
                    try
                    {
                        if (!image.TryResetBlockedOwned(Owns)) return;
                    }
                    catch (Exception retryError) when (retryError is not OutOfMemoryException)
                    {
                        System.Diagnostics.Debug.WriteLine(
                            $"Remote image revocation notification retry held: {retryError.GetType().Name}");
                    }
                }
            }
        }
        try
        {
            _ = TryNotifyRemoteMessageContentChanged(Owns);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The grant gate was removed before any observer ran. A callback
            // fault cannot reauthorize an automatic image request.
            System.Diagnostics.Debug.WriteLine(
                $"Remote image revocation notification held: {error.GetType().Name}");
        }
    }

    private Task RunRemoteSenderTrustActionAsync(bool trust)
    {
        if (mailContentActorHandoffUnavailable) return Task.CompletedTask;
        if (mailContentRemoteTrustFlights is null)
            return trust
                ? TrustSelectedRemoteContentSenderUnboundAsync()
                : RemoveSelectedRemoteContentTrustUnboundAsync();
        if (!TryCaptureRemoteContentAction(out var context) ||
            !context.Detail.HasRemoteImages ||
            string.IsNullOrWhiteSpace(context.NormalizedSender))
            return Task.CompletedTask;
        var sender = context.NormalizedSender;
        var intent = Interlocked.Increment(ref remoteSenderTrustIntentRevision);
        var clearIntent = Volatile.Read(ref remoteGlobalTrustClearIntentRevision);
        var imageRequestAtAdmission = Volatile.Read(ref remoteImageRequestRevision);
        remoteSenderTrustIntent.AddOrUpdate(sender, intent,
            (key, prior) => intent);
        if (!trust)
        {
            // A removal must block automatic publication immediately, even
            // while an older accepted trust write owns the effect slot.
            remoteTrustRemovalHolds.AddOrUpdate(sender, (byte)0,
                (key, state) => (byte)0);
            remoteTrustAfterClearAllows.TryRemove(sender, out _);
            remoteContentTrustedSenders.Remove(sender);
        }
        var start = mailContentRemoteTrustFlights.TryStartLatest(flight =>
            RunRemoteSenderTrustActionCoreAsync(
                flight, context, trust, intent, clearIntent,
                imageRequestAtAdmission));
        if (!trust)
        {
            mailContentRemoteImageFlights?.RevokeCurrent();
            RetireCurrentRemoteImagesForTrustRevocation(context,
                () => OwnsRemoteSenderTrustIntent(sender, intent));
            try
            {
                _ = SetStatusText("Removing sender trust securely...",
                    _ => OwnsRemoteSenderTrustIntent(sender, intent) &&
                        clearIntent == Volatile.Read(ref remoteGlobalTrustClearIntentRevision) &&
                        IsCurrentRemoteContentAction(context));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Remote trust intent notification held: {error.GetType().Name}");
            }
        }
        return start.Producer ?? (start.Admission == FilesPageProducerAdmission.CapacityHeld
            ? ReportRemoteAdmissionHoldAsync(context,
                () => OwnsRemoteSenderTrustIntent(sender, intent) &&
                    clearIntent == Volatile.Read(ref remoteGlobalTrustClearIntentRevision),
                "Sender trust is still settling. Review the current message before retrying.")
            : Task.CompletedTask);
    }

    private Task RunClearRemoteContentSenderTrustAsync()
    {
        if (mailContentActorHandoffUnavailable) return Task.CompletedTask;
        if (mailContentRemoteTrustFlights is null)
            return ClearRemoteContentSenderTrustUnboundAsync();
        var intent = Interlocked.Increment(ref remoteGlobalTrustClearIntentRevision);
        var senderIntentAtAdmission =
            Volatile.Read(ref remoteSenderTrustIntentRevision);
        // Global clear reserves its fail-closed policy on the invoking actor.
        // It cannot wait behind an older provider write to stop image grants.
        Volatile.Write(ref remoteTrustAllRevocationState, 1);
        remoteTrustAfterClearAllows.Clear();
        remoteContentTrustedSenders.Clear();
        var start = mailContentRemoteTrustFlights.TryStartLatest(
            flight => RunClearRemoteContentSenderTrustCoreAsync(
                flight, intent, senderIntentAtAdmission));
        mailContentRemoteImageFlights?.RevokeCurrent();
        try
        {
            if (TryCaptureRemoteContentAction(out var context))
                RetireCurrentRemoteImagesForTrustRevocation(context,
                    () => intent == Volatile.Read(ref remoteGlobalTrustClearIntentRevision) &&
                        senderIntentAtAdmission == Volatile.Read(ref remoteSenderTrustIntentRevision));
            else
                OnPropertyChanged(nameof(RemoteContentTrustedSenderSettingsStatus));
            _ = SetStatusText("Clearing trusted image senders securely...",
                _ => intent == Volatile.Read(ref remoteGlobalTrustClearIntentRevision) &&
                    senderIntentAtAdmission == Volatile.Read(ref remoteSenderTrustIntentRevision) &&
                    !disposed);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Global remote trust intent notification held: {error.GetType().Name}");
        }
        return start.Producer ?? (start.Admission == FilesPageProducerAdmission.CapacityHeld
            ? ReportGlobalRemoteTrustHoldAsync(
                "Trusted-sender clearing is still settling. Review the saved preferences before retrying.",
                () => intent == Volatile.Read(ref remoteGlobalTrustClearIntentRevision) &&
                    senderIntentAtAdmission == Volatile.Read(ref remoteSenderTrustIntentRevision))
            : Task.CompletedTask);
    }

    private async Task<bool> PublishGlobalRemoteTrustStepAsync(
        FilesPageProducerCoordinator.Flight flight,
        Func<Func<bool>, bool> actorSteps)
    {
        var owner = mailContentRemoteTrustFlights;
        if (owner is null) return false;
        var outcome = await owner.TryPublishAsync(flight, current =>
        {
            bool Owns() => current() &&
                (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
                !disposed;
            return actorSteps(Owns);
        });
        return outcome == MailContentActorPublicationKind.CommittedCurrent;
    }

    private async Task ReportGlobalRemoteTrustHoldAsync(
        string detail, Func<bool>? stillOwns = null)
    {
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (disposed || stillOwns?.Invoke() == false) return false;
                if (!SetStatusText(detail,
                        _ => !disposed && stillOwns?.Invoke() != false)) return false;
                if (stillOwns?.Invoke() == false) return false;
                OnPropertyChanged(nameof(RemoteContentTrustedSenderSettingsStatus));
                return !disposed && stillOwns?.Invoke() != false;
            }, CancellationToken.None);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Remote trust clear hold notification failed: {error.GetType().Name}");
        }
    }

    private async Task RunClearRemoteContentSenderTrustCoreAsync(
        FilesPageProducerCoordinator.Flight flight,
        long intent,
        long senderIntentAtAdmission)
    {
        var effectAttempted = false;
        var effectAcknowledged = false;
        var slotOwned = false;
        try
        {
            await remoteTrustEffectSlot.WaitAsync(flight.Token);
            slotOwned = true;
            var hidden = await PublishGlobalRemoteTrustStepAsync(flight,
                current => current() &&
                    intent == Volatile.Read(ref remoteGlobalTrustClearIntentRevision));
            if (!hidden) return;

            effectAttempted = true;
            await senderPreferenceService.ClearRemoteContentSenderTrustAsync(
                CancellationToken.None);
            effectAcknowledged = true;
            var projected = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (disposed) return false;
                var ownsIntent = intent ==
                    Volatile.Read(ref remoteGlobalTrustClearIntentRevision);
                if (!ownsIntent)
                {
                    AddAudit("User", "Trusted image senders cleared",
                        "Superseded current view");
                    return !disposed;
                }
                Volatile.Write(ref remoteTrustAllRevocationState, 2);
                remoteTrustAfterClearAllows.Clear();
                foreach (var sender in remoteTrustRemovalHolds.Keys)
                {
                    if (!remoteSenderTrustIntent.TryGetValue(sender,
                            out var senderIntent) ||
                        senderIntent <= senderIntentAtAdmission)
                        remoteTrustRemovalHolds.TryRemove(sender, out _);
                }
                remoteContentTrustedSenders.Clear();
                AddAudit("User", "Trusted image senders cleared",
                    "Sender exceptions removed; global image choice preserved");
                if (disposed) return false;
                if (TryCaptureRemoteContentAction(out var selected))
                {
                    bool OwnsSelected() => !disposed &&
                        IsCurrentRemoteContentAction(selected);
                    if (!TryNotifyRemoteMessageContentChanged(OwnsSelected)) return false;
                }
                else
                    OnPropertyChanged(nameof(RemoteContentTrustedSenderSettingsStatus));
                if (flight.IsCurrent && ownsIntent &&
                    !SetStatusText("Trusted image senders forgotten",
                        _ => !disposed && flight.IsCurrent &&
                            intent == Volatile.Read(ref remoteGlobalTrustClearIntentRevision)))
                    return false;
                return !disposed;
            }, CancellationToken.None);
            if (!projected)
                await ReportGlobalRemoteTrustHoldAsync(
                    "Image sender grants were cleared, but the current view needs review.",
                    () => flight.IsCurrent &&
                        intent == Volatile.Read(ref remoteGlobalTrustClearIntentRevision));
        }
        catch (OperationCanceledException) when (!effectAttempted &&
            flight.Token.IsCancellationRequested)
        {
            // A newer trust command superseded this clear before its write.
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await ReportGlobalRemoteTrustHoldAsync(effectAcknowledged
                ? "Image sender grants were cleared, but the current view needs review."
                : effectAttempted
                    ? "Clearing saved image sender grants could not be confirmed. Automatic grants remain paused."
                    : "Automatic image grants were paused, but saved clearing did not start. Review before retrying.",
                () => flight.IsCurrent &&
                    intent == Volatile.Read(ref remoteGlobalTrustClearIntentRevision));
            System.Diagnostics.Debug.WriteLine(
                $"Remote trust clear held: {error.GetType().Name}");
        }
        finally
        {
            if (slotOwned) remoteTrustEffectSlot.Release();
        }
    }

    private async Task ReportRemoteAdmissionHoldAsync(
        RemoteContentActionContext context,
        Func<bool> stillOwns,
        string detail, bool resetImageLoading = false)
    {
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                bool Owns() => stillOwns() &&
                    IsCurrentRemoteContentAction(context);
                if (!Owns()) return false;
                if (resetImageLoading)
                {
                    foreach (var image in context.Detail.RemoteImages)
                    {
                        if (!Owns()) return false;
                        if (image.IsLoading && !image.TrySetUnavailableOwned(
                                "The earlier remote image request was superseded; retry Load Once.",
                                Owns)) return false;
                    }
                    if (!TryNotifyRemoteMessageContentChanged(Owns)) return false;
                }
                return SetStatusText(detail,
                    _ => Owns());
            }, CancellationToken.None);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Remote action admission notification held: {error.GetType().Name}");
        }
    }

    private async Task<bool> PublishRemoteTrustStepAsync(
        FilesPageProducerCoordinator.Flight flight,
        RemoteContentActionContext context,
        long intent,
        long clearIntent,
        Func<Func<bool>, bool> actorSteps)
    {
        var owner = mailContentRemoteTrustFlights;
        if (owner is null) return false;
        var outcome = await owner.TryPublishAsync(flight, current =>
        {
            bool Owns() => current() &&
                (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
                OwnsRemoteSenderTrustIntent(context.NormalizedSender, intent) &&
                clearIntent == Volatile.Read(ref remoteGlobalTrustClearIntentRevision) &&
                IsCurrentRemoteContentAction(context);
            return actorSteps(Owns);
        });
        return outcome == MailContentActorPublicationKind.CommittedCurrent;
    }

    private async Task RunRemoteSenderTrustActionCoreAsync(
        FilesPageProducerCoordinator.Flight flight,
        RemoteContentActionContext context,
        bool trust,
        long intent,
        long clearIntent,
        long imageRequestAtAdmission)
    {
        var sender = context.NormalizedSender;
        var effectAttempted = false;
        var effectAcknowledged = false;
        var effectSlotOwned = false;
        var shouldLoadImages = false;
        try
        {
            var captured = await mailContentRemoteTrustFlights!.TryPublishAsync(flight, current =>
            {
                return current() &&
                    OwnsRemoteSenderTrustIntent(sender, intent) &&
                    clearIntent == Volatile.Read(ref remoteGlobalTrustClearIntentRevision) &&
                    IsCurrentRemoteContentAction(context);
            });
            if (captured != MailContentActorPublicationKind.CommittedCurrent) return;
            if (await ReadCurrentRemoteContentSourceAsync(context, flight.Token) is null)
            {
                await ReportRemoteTrustHoldAsync(context, intent, clearIntent,
                    "The selected message changed. Refresh before changing remote-image sender trust.");
                return;
            }

            await remoteTrustEffectSlot.WaitAsync(flight.Token);
            effectSlotOwned = true;
            // The durable sender preference begins only after one final actor
            // verification. Once issued, do not cancel or relabel its outcome
            // when a newer account/reader supersedes this presentation.
            if (!await PublishRemoteTrustStepAsync(flight, context,
                    intent, clearIntent,
                    current => current())) return;
            effectAttempted = true;
            if (trust)
                await senderPreferenceService.TrustRemoteContentSenderAsync(
                    sender, CancellationToken.None);
            else
                await senderPreferenceService.RemoveRemoteContentSenderTrustAsync(
                    sender, CancellationToken.None);
            effectAcknowledged = true;
            var sourceVerifiedAfterEffect = false;
            try
            {
                sourceVerifiedAfterEffect =
                    await ReadCurrentRemoteContentSourceAsync(context, CancellationToken.None)
                        is not null;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // The saved preference is still acknowledged. Only current
                // message presentation loses verification.
                System.Diagnostics.Debug.WriteLine(
                    $"Remote sender post-effect source held: {error.GetType().Name}");
            }

            var projected = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (disposed) return false;
                bool OwnsIntent() =>
                    OwnsRemoteSenderTrustIntent(sender, intent) &&
                    clearIntent == Volatile.Read(ref remoteGlobalTrustClearIntentRevision);
                bool OwnsCurrentMessage() => OwnsIntent() &&
                    IsCurrentRemoteContentAction(context);
                if (OwnsIntent() && trust)
                {
                    remoteContentTrustedSenders.Add(sender);
                    remoteTrustRemovalHolds.TryRemove(sender, out _);
                    if (Volatile.Read(ref remoteTrustAllRevocationState) != 0)
                        remoteTrustAfterClearAllows.TryAdd(sender, 0);
                }
                else if (OwnsIntent())
                {
                    remoteContentTrustedSenders.Remove(sender);
                    remoteTrustRemovalHolds.AddOrUpdate(sender, (byte)1,
                        (key, state) => (byte)1);
                }
                AddAudit("User", trust
                    ? "Remote image sender trust saved"
                    : "Remote image sender trust removed", "Selected sender");
                if (disposed) return false;
                if (!OwnsIntent()) return true;
                if (!OwnsCurrentMessage())
                {
                    // Trust is device-wide. A's acknowledged write must also
                    // refresh B when B happens to show the same sender.
                    if (TryCaptureRemoteContentAction(out var visible))
                        return TryNotifyRemoteMessageContentChanged(() =>
                            IsCurrentRemoteContentAction(visible));
                    OnPropertyChanged(nameof(RemoteContentTrustedSenderSettingsStatus));
                    return !disposed;
                }
                if (!trust && BlockRemoteContent)
                {
                    foreach (var image in context.Detail.RemoteImages)
                    {
                        bool Owns() => !disposed &&
                            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
                            OwnsCurrentMessage();
                        if (!image.TryResetBlockedOwned(Owns)) return false;
                    }
                }
                if (!OwnsCurrentMessage()) return true;
                if (!TryNotifyRemoteMessageContentChanged(OwnsCurrentMessage))
                    return false;
                if (!OwnsCurrentMessage()) return true;
                var blocksAutomaticImages = BlockRemoteContent;
                var policyRevision = Volatile.Read(ref remoteContentPolicyRevision);
                if (!SetStatusText(!sourceVerifiedAfterEffect
                        ? "Sender preference changed, but this message changed. Refresh before loading its images."
                        : trust
                            ? "Reviewed remote images will load for this sender"
                            : blocksAutomaticImages
                                ? "Automatic remote images stopped for this sender"
                                : "Sender exception removed; the global setting still allows automatic images",
                    _ => OwnsCurrentMessage() &&
                        policyRevision == Volatile.Read(ref remoteContentPolicyRevision) &&
                        blocksAutomaticImages == BlockRemoteContent)) return false;
                shouldLoadImages = trust && sourceVerifiedAfterEffect &&
                    OwnsCurrentMessage();
                return !disposed;
            }, CancellationToken.None);
            if (!projected && IsCurrentRemoteContentAction(context))
                await ReportRemoteTrustHoldAsync(context, intent, clearIntent,
                    "Sender preference changed, but its image presentation needs review. Reload the message.");
        }
        catch (OperationCanceledException) when (!effectAttempted && flight.Token.IsCancellationRequested)
        {
            // Superseded before the sender-preference effect was issued.
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var detail = effectAcknowledged
                ? "Sender preference changed, but its current presentation needs review. Reload the message."
                : effectAttempted
                    ? "Sender-preference change could not be confirmed. Review the saved preference before retrying."
                    : !trust && !string.IsNullOrEmpty(sender) &&
                        remoteTrustRemovalHolds.ContainsKey(sender)
                        ? "Automatic images were paused, but saved sender-trust removal was not confirmed. Review the saved preference before retrying."
                    : "Sender trust could not be verified. Refresh the message before retrying.";
            await ReportRemoteTrustHoldAsync(context, intent, clearIntent, detail);
            System.Diagnostics.Debug.WriteLine(
                $"Remote sender trust {(effectAcknowledged ? "post-effect" : "effect")} held: {error.GetType().Name}");
        }
        finally
        {
            if (effectSlotOwned) remoteTrustEffectSlot.Release();
        }
        if (effectAcknowledged &&
            OwnsRemoteSenderTrustIntent(sender, intent) &&
            clearIntent == Volatile.Read(ref remoteGlobalTrustClearIntentRevision))
        {
            var senderSnapshotReloaded = await ReloadSenderPreferencesAsync(CancellationToken.None);
            if (!senderSnapshotReloaded)
            {
                shouldLoadImages = false;
                await ReportRemoteTrustHoldAsync(context, intent, clearIntent,
                    "Sender preference changed, but updated sender settings could not be confirmed. Refresh before loading images.");
            }
        }
        if (shouldLoadImages &&
            OwnsRemoteSenderTrustIntent(sender, intent) &&
            clearIntent == Volatile.Read(ref remoteGlobalTrustClearIntentRevision) &&
            IsCurrentRemoteContentAction(context))
        {
            try
            {
                await LoadSelectedRemoteMessageContentAsync(
                    userInitiated: false, CancellationToken.None,
                    expectedContext: context,
                    onlyIfImageRequest: imageRequestAtAdmission);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Trusted remote image follow-up held: {error.GetType().Name}");
            }
        }
    }

    private async Task ReportRemoteTrustHoldAsync(
        RemoteContentActionContext context,
        long intent,
        long clearIntent,
        string detail)
    {
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (disposed ||
                    !OwnsRemoteSenderTrustIntent(context.NormalizedSender, intent) ||
                    clearIntent != Volatile.Read(ref remoteGlobalTrustClearIntentRevision) ||
                    !IsCurrentRemoteContentAction(context)) return false;
                if (!SetStatusText(detail,
                        _ => OwnsRemoteSenderTrustIntent(context.NormalizedSender, intent) &&
                            clearIntent == Volatile.Read(ref remoteGlobalTrustClearIntentRevision) &&
                            IsCurrentRemoteContentAction(context))) return false;
                if (!OwnsRemoteSenderTrustIntent(context.NormalizedSender, intent) ||
                    !IsCurrentRemoteContentAction(context)) return false;
                return TryNotifyRemoteMessageContentChanged(() =>
                    OwnsRemoteSenderTrustIntent(context.NormalizedSender, intent) &&
                    clearIntent == Volatile.Read(ref remoteGlobalTrustClearIntentRevision) &&
                    IsCurrentRemoteContentAction(context));
            }, CancellationToken.None);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Remote trust hold notification failed: {error.GetType().Name}");
        }
    }

    private async Task<bool> PublishRemoteImageStepAsync(
        FilesPageProducerCoordinator.Flight flight,
        RemoteContentActionContext context,
        long intent,
        Func<Func<bool>, bool> actorSteps)
    {
        var owner = mailContentRemoteImageFlights;
        if (owner is null) return false;
        var outcome = await owner.TryPublishAsync(flight, current =>
        {
            bool Owns() => current() &&
                intent == Volatile.Read(ref remoteImageIntentRevision) &&
                (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
                IsCurrentRemoteContentAction(context);
            return actorSteps(Owns);
        });
        return outcome == MailContentActorPublicationKind.CommittedCurrent;
    }

    private async Task ReportRemoteImageHoldAsync(
        FilesPageProducerCoordinator.Flight flight,
        RemoteContentActionContext context,
        long intent,
        RemoteMessageImageViewModel? image,
        string reason,
        Func<bool>? mayPublishHeadline)
    {
        try
        {
            _ = await PublishRemoteImageStepAsync(flight, context, intent, current =>
            {
                if (!current()) return false;
                if (image is not null && !image.TrySetUnavailableOwned(reason, current))
                    return false;
                if (!current()) return false;
                bool MaySetRemoteHeadline() => mayPublishHeadline?.Invoke() != false;
                if (MaySetRemoteHeadline() &&
                    !SetStatusText(
                        "Message content changed or could not be verified. Refresh before loading remote images.",
                        _ => current() && MaySetRemoteHeadline()) &&
                    MaySetRemoteHeadline()) return false;
                if (!current()) return false;
                return TryNotifyRemoteMessageContentChanged(current);
            });
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Remote image hold notification failed: {error.GetType().Name}");
        }
    }

    private async Task LoadSelectedRemoteMessageContentActorCoreAsync(
        FilesPageProducerCoordinator.Flight flight,
        RemoteContentActionContext context,
        long intent,
        bool userInitiated,
        CancellationToken cancellationToken,
        Func<bool>? mayPublishHeadline)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, flight.Token);
        using var loadBudget = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        loadBudget.CancelAfter(TimeSpan.FromSeconds(20));
        RemoteMessageImageViewModel[] candidates = [];
        var loadedBytes = 0;
        var loadedCount = 0;
        try
        {
            var captured = await mailContentRemoteImageFlights!.TryPublishAsync(flight, current =>
            {
                if (!current() ||
                    intent != Volatile.Read(ref remoteImageIntentRevision) ||
                    !IsCurrentRemoteContentAction(context) ||
                    !context.Detail.HasRemoteImages) return false;
                candidates = context.Detail.RemoteImages
                    // A newer flight must reclaim a spinner left by the
                    // superseded flight on this same detail instance.
                    .Where(image => image.Source.CanLoad &&
                        !image.IsLikelyTracker && !image.HasImage).ToArray();
                loadedBytes = context.Detail.RemoteImages
                    .Where(image => image.HasImage).Sum(image => image.LoadedBytes);
                return current() &&
                    intent == Volatile.Read(ref remoteImageIntentRevision) &&
                    IsCurrentRemoteContentAction(context);
            });
            if (captured != MailContentActorPublicationKind.CommittedCurrent) return;

            const int maximumMessageBytes = 20 * 1024 * 1024;
            foreach (var image in candidates)
            {
                if (!flight.IsCurrent || linked.IsCancellationRequested) return;
                byte[]? content = null;
                Bitmap? decoded = null;
                RemoteMessageDecodedBudget.Candidate? candidateCustody = null;
                var adopted = false;
                try
                {
                    var source = await ReadCurrentRemoteContentSourceAsync(
                        context, loadBudget.Token);
                    if (source is null ||
                        !SafeHtmlRenderer.ExtractRemoteImages(source.HtmlBody)
                            .Contains(image.Source))
                    {
                        await ReportRemoteImageHoldAsync(flight, context, intent, image,
                            "The message changed. Refresh it before loading this image.",
                            mayPublishHeadline);
                        return;
                    }
                    var admitted = await PublishRemoteImageStepAsync(flight, context, intent, current =>
                    {
                        if (!current() || !image.Source.CanLoad ||
                            image.IsLikelyTracker || image.HasImage) return false;
                        if (!userInitiated && BlockRemoteContent &&
                            !IsRemoteSenderTrustedForAutomaticImages(context.NormalizedSender))
                        {
                            _ = image.TryResetBlockedOwned(current);
                            return false;
                        }
                        return image.TrySetLoadingOwned(current);
                    });
                    if (!admitted) return;

                    // The sender view can be invalidated while the accepted
                    // actor spinner turn is awaited. Recheck the automatic
                    // grant at the actual network-effect boundary. An
                    // explicit Load Once is a separate user authorization.
                    if (!flight.IsCurrent || linked.IsCancellationRequested)
                        return;
                    if (!userInitiated && BlockRemoteContent &&
                        !IsRemoteSenderTrustedForAutomaticImages(context.NormalizedSender))
                    {
                        _ = await PublishRemoteImageStepAsync(flight, context,
                            intent, current => image.TryResetBlockedOwned(current));
                        return;
                    }

                    var result = await remoteMessageContentService.LoadImageAsync(
                        image.Source, loadBudget.Token);
                    content = result.Content;
                    var after = await ReadCurrentRemoteContentSourceAsync(
                        context, loadBudget.Token);
                    if (after is null ||
                        !SafeHtmlRenderer.ExtractRemoteImages(after.HtmlBody)
                            .Contains(image.Source))
                    {
                        await ReportRemoteImageHoldAsync(flight, context, intent, image,
                            "The message changed. Refresh it before loading this image.",
                            mayPublishHeadline);
                        return;
                    }
                    if (result.Outcome != RemoteImageLoadOutcome.Loaded || content is null)
                    {
                        if (!await PublishRemoteImageStepAsync(flight, context, intent, current =>
                            {
                                if (!current()) return false;
                                if (!userInitiated && BlockRemoteContent &&
                                    !IsRemoteSenderTrustedForAutomaticImages(context.NormalizedSender))
                                    return image.TryResetBlockedOwned(current);
                                return image.TrySetUnavailableOwned(result.Detail, current);
                            })) return;
                        continue;
                    }
                    if (content.Length > maximumMessageBytes - loadedBytes)
                    {
                        if (!await PublishRemoteImageStepAsync(flight, context, intent, current =>
                            {
                                if (!current()) return false;
                                return image.TrySetUnavailableOwned(
                                    "The message reached Tapal's 20 MB remote-image preview budget.",
                                    current);
                            })) return;
                        continue;
                    }

                    decoded = BoundedImagePreview.TryDecode(content);
                    if (decoded is null)
                    {
                        if (!await PublishRemoteImageStepAsync(flight, context, intent,
                            current =>
                            {
                                if (!current()) return false;
                                if (!userInitiated && BlockRemoteContent &&
                                    !IsRemoteSenderTrustedForAutomaticImages(context.NormalizedSender))
                                    return image.TryResetBlockedOwned(current);
                                return image.TrySetUnavailableOwned(
                                    "The reviewed remote image could not be decoded within Tapal's bounded preview.",
                                    current);
                            })) return;
                        continue;
                    }
                    var candidate = decoded;
                    var budgetRefused = false;
                    var committed = await PublishRemoteImageStepAsync(flight, context, intent, current =>
                    {
                        if (!current() || candidate is null) return false;
                        if (!userInitiated && BlockRemoteContent &&
                            !IsRemoteSenderTrustedForAutomaticImages(context.NormalizedSender))
                        {
                            _ = image.TryResetBlockedOwned(current);
                            return false;
                        }
                        bool CanAdopt() => current() &&
                            (userInitiated || !BlockRemoteContent ||
                             IsRemoteSenderTrustedForAutomaticImages(context.NormalizedSender));
                        var accepted = image.TryAdoptLoaded(
                            candidate, content.Length, result.Detail, CanAdopt,
                            () => adopted = true, out budgetRefused,
                            out candidateCustody);
                        if (!budgetRefused) return accepted;
                        if (!current() || image.HasImage || !image.IsLoading) return false;
                        if (!userInitiated && BlockRemoteContent &&
                            !IsRemoteSenderTrustedForAutomaticImages(context.NormalizedSender))
                            return image.TryResetBlockedOwned(current);
                        return image.TrySetUnavailableOwned(
                            "Tapal's 32 MiB decoded remote-image display budget is full.",
                            current);
                    });
                    if (!committed) return;
                    if (!adopted) continue;
                    loadedBytes += content.Length;
                    loadedCount++;
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException)
                {
                    await ReportRemoteImageHoldAsync(flight, context, intent, image,
                        "Tapal stopped remote image loading after the 20-second message budget.",
                        mayPublishHeadline);
                    return;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    await ReportRemoteImageHoldAsync(flight, context, intent, image,
                        "The reviewed remote image could not be loaded safely.",
                        mayPublishHeadline);
                    System.Diagnostics.Debug.WriteLine(
                        $"Remote image actor result held: {error.GetType().Name}");
                    return;
                }
                finally
                {
                    try
                    {
                        if (!adopted)
                        {
                            if (candidateCustody is not null)
                                candidateCustody.Dispose();
                            else
                                decoded?.Dispose();
                        }
                    }
                    finally
                    {
                        // Keep the disposal fault and failed-budget charge,
                        // while always clearing the separately owned bytes.
                        if (content is not null)
                            CryptographicOperations.ZeroMemory(content);
                    }
                }
            }

            if (await ReadCurrentRemoteContentSourceAsync(context, linked.Token) is null)
            {
                await ReportRemoteImageHoldAsync(flight, context, intent, null,
                    "The message changed. Refresh it before loading remote images.",
                    mayPublishHeadline);
                return;
            }
            _ = await PublishRemoteImageStepAsync(flight, context, intent, current =>
            {
                if (!current()) return false;
                if (!TryNotifyRemoteMessageContentChanged(current)) return false;
                bool MaySetRemoteHeadline() => mayPublishHeadline?.Invoke() != false;
                if (MaySetRemoteHeadline() &&
                    !SetStatusText(loadedCount > 0
                            ? $"Loaded {loadedCount.ToString(CultureInfo.InvariantCulture)} reviewed remote image(s)"
                            : "No remote images were loaded; blocked and failed items remain visible",
                        _ => current() && MaySetRemoteHeadline()) &&
                    MaySetRemoteHeadline()) return false;
                if (!current()) return false;
                AddAudit(userInitiated ? "User" : "TAPAL",
                    userInitiated ? "Remote images loaded once" : "Trusted remote images loaded",
                    $"{loadedCount.ToString(CultureInfo.InvariantCulture)} image(s)");
                return current();
            });
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // A newer reader or shutdown owns the image presentation.
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (context.Detail is not null)
                await ReportRemoteImageHoldAsync(flight, context, intent, null,
                    "Remote images could not be verified. Refresh the message before retrying.",
                    mayPublishHeadline);
            System.Diagnostics.Debug.WriteLine(
                $"Remote image producer held: {error.GetType().Name}");
        }
        finally
        {
            var automatic = Volatile.Read(ref remoteAutomaticImageOperation);
            if (automatic is not null && ReferenceEquals(automatic.Flight, flight))
            {
                if (Volatile.Read(ref automatic.SenderSettingsRevoked) != 0)
                    await ResetSenderRevokedAutomaticRemoteImagesAsync(automatic);
                Interlocked.CompareExchange(ref remoteAutomaticImageOperation, null, automatic);
            }
        }
    }
}
