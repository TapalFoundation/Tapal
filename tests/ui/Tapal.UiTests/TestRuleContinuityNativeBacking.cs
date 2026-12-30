// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.UiTests;

internal sealed class TestRuleContinuityNativeBacking : IRuleContinuityNativeBacking
{
    private readonly ConcurrentDictionary<string, byte[]> store;
    private readonly SemaphoreSlim gate;
    private readonly IRuleFreshProfileCreationIssuer? trustedFreshIssuer;

    internal TestRuleContinuityNativeBacking(
        ConcurrentDictionary<string, byte[]> store,
        SemaphoreSlim gate,
        IRuleFreshProfileCreationIssuer? trustedFreshIssuer = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.gate = gate ?? throw new ArgumentNullException(nameof(gate));
        this.trustedFreshIssuer = trustedFreshIssuer;
    }

    public async Task<RuleContinuityNativeLease> AcquireAsync(
        RuleContinuityProfileBinding expectedBinding,
        CancellationToken cancellationToken)
    {
        RuleContinuityNativeLeaseOwner.RequireBinding(expectedBinding);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Lease(store, gate, expectedBinding, trustedFreshIssuer);
    }

    private sealed class Lease : RuleContinuityNativeLeaseOwner
    {
        private readonly ConcurrentDictionary<string, byte[]> store;
        private readonly SemaphoreSlim gate;
        private int released;

        internal Lease(
            ConcurrentDictionary<string, byte[]> store,
            SemaphoreSlim gate,
            RuleContinuityProfileBinding binding,
            IRuleFreshProfileCreationIssuer? trustedFreshIssuer)
            : base(binding, trustedFreshIssuer)
        {
            this.store = store;
            this.gate = gate;
        }

        protected override bool ExclusionIsHeld => Volatile.Read(ref released) == 0;

        protected override void ValidateExclusion()
        {
            if (!ExclusionIsHeld)
            {
                throw new InvalidOperationException("Test rules continuity ownership was released.");
            }
        }

        protected override byte[]? ReadCore(RuleContinuityNativeItem item, RuleContinuityNativeCallFacts facts)
        {
            byte[]? copy = null;
            try
            {
                if (!store.TryGetValue(ItemName(item), out var existing))
                {
                    return null;
                }

                if (existing.Length == 0 || existing.Length > MaximumItemBytes(item))
                {
                    throw new InvalidDataException("Rules test native data exceeds its finite slot.");
                }

                copy = (byte[])existing.Clone();
                var result = copy;
                copy = null;
                return result;
            }
            catch (Exception error)
            {
                facts.Record(error);
                throw;
            }
            finally
            {
                if (copy is not null)
                {
                    CryptographicOperations.ZeroMemory(copy);
                }
            }
        }

        protected override bool AddCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
        {
            try
            {
                RequireValue(item, candidate);
                var added = store.TryAdd(ItemName(item), (byte[])candidate.Clone());
                facts.WriteState = added
                    ? RuleContinuityNativeWriteState.Accepted
                    : RuleContinuityNativeWriteState.Refused;
                return added;
            }
            catch (Exception error)
            {
                facts.Record(error);
                throw;
            }
        }

        protected override void ReplaceCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
        {
            try
            {
                RequireValue(item, candidate);
                var key = ItemName(item);
                if (!store.ContainsKey(key))
                {
                    facts.WriteState = RuleContinuityNativeWriteState.Refused;
                    throw new InvalidOperationException("Rules test native item was not found for replace.");
                }

                store[key] = (byte[])candidate.Clone();
                facts.WriteState = RuleContinuityNativeWriteState.Accepted;
            }
            catch (Exception error)
            {
                facts.Record(error);
                throw;
            }
        }

        protected override ValueTask ReleaseExclusionAsync(RuleContinuityNativeCallFacts facts)
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                facts.Cleanup(() => gate.Release());
            }

            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class SelectedProfileTestPlatformServices : IPlatformServices, IDisposable
{
    private readonly IPlatformServices inner;
    private int disposed;

    internal SelectedProfileTestPlatformServices(IPlatformServices inner, AppDataPaths paths)
    {
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        Paths = paths ?? throw new ArgumentNullException(nameof(paths));
    }

    public AppDataPaths Paths { get; }
    public ISecretStore SecretStore => inner.SecretStore;
    public bool PrefersReducedMotion => inner.PrefersReducedMotion;
    public bool PrefersDarkTheme => inner.PrefersDarkTheme;
    public bool IsNetworkAvailable => inner.IsNetworkAvailable;

    public event EventHandler<ReducedMotionPreferenceChangedEventArgs>? ReducedMotionPreferenceChanged
    {
        add => inner.ReducedMotionPreferenceChanged += value;
        remove => inner.ReducedMotionPreferenceChanged -= value;
    }

    public event EventHandler<DarkThemePreferenceChangedEventArgs>? DarkThemePreferenceChanged
    {
        add => inner.DarkThemePreferenceChanged += value;
        remove => inner.DarkThemePreferenceChanged -= value;
    }

    public event EventHandler<NetworkAvailabilityChangedEventArgs>? NetworkAvailabilityChanged
    {
        add => inner.NetworkAvailabilityChanged += value;
        remove => inner.NetworkAvailabilityChanged -= value;
    }

    public event EventHandler? SystemSuspending
    {
        add => inner.SystemSuspending += value;
        remove => inner.SystemSuspending -= value;
    }

    public event EventHandler<SystemResumedEventArgs>? SystemResumed
    {
        add => inner.SystemResumed += value;
        remove => inner.SystemResumed -= value;
    }

    public event EventHandler<NotificationActivatedEventArgs>? NotificationActivated
    {
        add => inner.NotificationActivated += value;
        remove => inner.NotificationActivated -= value;
    }

    public NotificationActivationTarget? TakePendingNotificationActivation() =>
        inner.TakePendingNotificationActivation();

    public Task<NotificationAuthorizationStatus> GetNotificationAuthorizationStatusAsync(CancellationToken ct) =>
        inner.GetNotificationAuthorizationStatusAsync(ct);

    public Task<NotificationAuthorizationStatus> RequestNotificationAuthorizationAsync(CancellationToken ct) =>
        inner.RequestNotificationAuthorizationAsync(ct);

    public Task<NotificationDeliveryResult> ShowNotificationAsync(NotificationRequest request, CancellationToken ct) =>
        inner.ShowNotificationAsync(request, ct);

    public Task<NotificationDeliveryResult> ScheduleNotificationAsync(ScheduledNotificationRequest request, CancellationToken ct) =>
        inner.ScheduleNotificationAsync(request, ct);

    public Task<NotificationDeliveryResult> CancelScheduledNotificationsAsync(string prefix, CancellationToken ct) =>
        inner.CancelScheduledNotificationsAsync(prefix, ct);

    public Task<NotificationScheduleStatus> ProbeScheduledNotificationAsync(string identifier, string? generation, CancellationToken ct) =>
        inner.ProbeScheduledNotificationAsync(identifier, generation, ct);

    public Task<NotificationSoundStatus> GetNotificationSoundStatusAsync(CancellationToken ct) =>
        inner.GetNotificationSoundStatusAsync(ct);

    public Task<bool> OpenNotificationSoundSettingsAsync(CancellationToken ct) =>
        inner.OpenNotificationSoundSettingsAsync(ct);

    public Task<NotificationSoundImportResult> ImportNotificationSoundAsync(Stream source, CancellationToken ct) =>
        inner.ImportNotificationSoundAsync(source, ct);

    public Task<NotificationDeliveryResult> SetBadgeCountAsync(int count, CancellationToken ct) =>
        inner.SetBadgeCountAsync(count, ct);

    public Task<ExternalUriLaunchResult> OpenExternalUriAsync(Uri uri, CancellationToken ct) =>
        inner.OpenExternalUriAsync(uri, ct);

    public Task<LocalFileLaunchResult> OpenLocalFileAsync(string path, CancellationToken ct) =>
        inner.OpenLocalFileAsync(path, ct);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0 && inner is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
