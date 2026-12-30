// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

/// <summary>
/// Per-account notification delivery modes disclosed by Tapal (CMP-013, plan section 10.7).
/// No third-party Tapal cloud proxy relay mode exists.
/// </summary>
public enum NotificationDeliveryMode
{
    DirectDeviceFetch = 0,
    CertifiedProviderNativePush = 1
}

public sealed record AccountNotificationDeliveryTruth(
    string AccountId,
    string AccountLabel,
    NotificationDeliveryMode Mode,
    string ModeDisplayLabel,
    bool IsInstantPushClaimed,
    DateTimeOffset? LastSuccessfulCheckUtc,
    DateTimeOffset? NextPossibleCheckUtc,
    string ExpectedDelaySummary,
    string OsBatteryOrBackgroundRestrictionNote,
    string PreviewPrivacyMode,
    bool ManualRefreshAvailable,
    string OfflineAndClosedAppLimitDisclosure,
    bool RequiresProviderPushCertification);

public sealed record NotificationModeChangeDisclosure(
    string AccountId,
    NotificationDeliveryMode CurrentMode,
    NotificationDeliveryMode TargetMode,
    bool IsModeChangePermitted,
    string ReliabilityImpactSummary,
    string DataPathSummary,
    string BlockingOrRequirementReason);

/// <summary>
/// Exposes truthful per-account Direct-device periodic fetch vs certified Provider-native push
/// notification status, timing, OS background limits, and mode-switch disclosures.
/// </summary>
public sealed class TapalNotificationDeliveryTruthService
{
    public AccountNotificationDeliveryTruth EvaluateAccountTruth(
        string accountId,
        string accountLabel,
        NotificationDeliveryMode configuredMode,
        bool hasCertifiedNativePushSupport,
        DateTimeOffset? lastSuccessfulCheckUtc,
        TimeSpan fetchInterval,
        string osBatteryOrBackgroundNote,
        string previewPrivacyMode,
        bool isOnline)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        // Fail closed to DirectDeviceFetch if provider-native push is not certified.
        var effectiveMode = configuredMode == NotificationDeliveryMode.CertifiedProviderNativePush &&
                            hasCertifiedNativePushSupport
            ? NotificationDeliveryMode.CertifiedProviderNativePush
            : NotificationDeliveryMode.DirectDeviceFetch;

        var normalizedInterval = fetchInterval <= TimeSpan.Zero ? TimeSpan.FromMinutes(15) : fetchInterval;
        DateTimeOffset? nextCheck = effectiveMode == NotificationDeliveryMode.DirectDeviceFetch &&
                                    lastSuccessfulCheckUtc is { } last
            ? last + normalizedInterval
            : null;

        var label = effectiveMode == NotificationDeliveryMode.CertifiedProviderNativePush
            ? "Provider native (certified push)"
            : "Direct device (periodic local fetch)";

        var expectedDelay = effectiveMode == NotificationDeliveryMode.CertifiedProviderNativePush
            ? "Provider native push triggers within seconds when online and permitted by OS push transport."
            : $"Local fetch polls roughly every {(int)normalizedInterval.TotalMinutes} minute(s); never instant push.";

        var batteryNote = string.IsNullOrWhiteSpace(osBatteryOrBackgroundNote)
            ? "OS battery optimization, Low Power / Doze, or background app limits can delay scheduled checks."
            : osBatteryOrBackgroundNote.Trim();

        var offlineNote = effectiveMode == NotificationDeliveryMode.CertifiedProviderNativePush
            ? (isOnline
                ? "Offline delivery waits until network connectivity and certified provider wakeups resume."
                : "Currently offline; native wakeups resume when connectivity returns.")
            : "When offline or when the app is closed under OS background limits, new mail is not checked until Tapal resumes or you refresh manually.";

        return new AccountNotificationDeliveryTruth(
            accountId,
            string.IsNullOrWhiteSpace(accountLabel) ? accountId : accountLabel.Trim(),
            effectiveMode,
            label,
            IsInstantPushClaimed: effectiveMode == NotificationDeliveryMode.CertifiedProviderNativePush,
            lastSuccessfulCheckUtc,
            nextCheck,
            expectedDelay,
            batteryNote,
            NotificationPreferenceService.NormalizePrivacyMode(previewPrivacyMode),
            ManualRefreshAvailable: true,
            offlineNote,
            RequiresProviderPushCertification: !hasCertifiedNativePushSupport);
    }

    public NotificationModeChangeDisclosure ExplainModeChange(
        AccountNotificationDeliveryTruth current,
        NotificationDeliveryMode targetMode,
        bool hasCertifiedNativePushSupport)
    {
        ArgumentNullException.ThrowIfNull(current);

        if (targetMode == NotificationDeliveryMode.CertifiedProviderNativePush && !hasCertifiedNativePushSupport)
        {
            return new NotificationModeChangeDisclosure(
                current.AccountId,
                current.Mode,
                targetMode,
                IsModeChangePermitted: false,
                ReliabilityImpactSummary: "No mode change applied; account continues periodic Direct-device checks.",
                DataPathSummary: "No Tapal cloud relay exists; credentials and sync stay direct on device.",
                BlockingOrRequirementReason: "Certified native provider push is unavailable for this account/platform build.");
        }

        var dataPath = targetMode == NotificationDeliveryMode.CertifiedProviderNativePush
            ? "Direct OS push gateway wakes Tapal, which then fetches directly from your mail provider."
            : "Direct device-to-provider polling only; no intermediary push service or Tapal relay receives mail.";

        var impact = targetMode == NotificationDeliveryMode.CertifiedProviderNativePush
            ? "Lower alert latency when permitted by OS push policy; still falls back to manual/resume check offline."
            : "Delayed periodic checks gated by OS background and battery rules; manual refresh always available.";

        return new NotificationModeChangeDisclosure(
            current.AccountId,
            current.Mode,
            targetMode,
            IsModeChangePermitted: true,
            ReliabilityImpactSummary: impact,
            DataPathSummary: dataPath,
            BlockingOrRequirementReason: string.Empty);
    }
}
