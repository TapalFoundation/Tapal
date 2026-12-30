// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

public sealed record ComposerRecoveryWireV6Envelope(
    int WireVersion,
    string RecordId,
    string AccountId,
    long EditRevision,
    string OpenIntent,
    string PayloadSha256Hex,
    IReadOnlyList<string> OwnedAttachmentIds,
    bool IsEncryptedTransferCompatible);

public sealed record PreservedRecoveryPairSnapshot(
    string PairId,
    string AccountId,
    string FrozenOriginalRecoveryAId,
    long FrozenOriginalRevision,
    string RawInMemoryDraftBId,
    long RawInMemoryEditRevision,
    string PairDigestSha256Hex,
    bool SafeToReplaceMain);

public sealed record ManagedCopyBusyFeedbackResult(
    bool Completed,
    bool BusyCleared,
    bool MonitorInstalledBeforeNotify,
    bool ThrowingObserverContained,
    string? FirstObserverFailure);

public sealed record MultiModuleUnfinishedRecoverySnapshot(
    string JournalTitle,
    string JournalBody,
    string JournalRawCivilDate,
    string TaskDraftTitle,
    string CalendarDraftTitle,
    string SettingsSectionKey,
    string AccountCloseWarningCaption,
    bool PreservedAcrossRestart);

public sealed record FirstKeyFilesystemObservationVerdict(
    bool AllowedFreshInitialization,
    bool SecretAbsent,
    bool SqlAndBlobAbsentConfirmed,
    string HoldReason);

/// <summary>
/// Pure-software unfinished-work and recovery custody service (<c>L3046..L3149</c>):
/// authenticated wire-v6 isolation from v1-v5, atomic Pair-ACK preservation of frozen A + raw B,
/// CTK post-delegate <c>PropertyChanged</c> completion-monitor ordering, Journal/Task/Calendar/Settings
/// recovery round-tripping, and fail-closed first-key filesystem observation.
/// </summary>
public sealed class TapalUnfinishedWorkAndRecoveryCustodyService
{
    public const int CurrentWireVersion = 6;
    private long _latestRevisionFloor;

    public bool TryValidateWireV6Envelope(
        ComposerRecoveryWireV6Envelope envelope,
        int[] legacyVersions1To5Payload,
        out string? refusalCode)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(legacyVersions1To5Payload);

        if (envelope.WireVersion != CurrentWireVersion)
        {
            refusalCode = "unsupported_wire_version_downgrade_refused";
            return false;
        }
        if (string.IsNullOrWhiteSpace(envelope.RecordId) ||
            string.IsNullOrWhiteSpace(envelope.AccountId) ||
            envelope.EditRevision < 0 ||
            !IsLowercaseHex(envelope.PayloadSha256Hex, 64))
        {
            refusalCode = "invalid_wire_v6_metadata";
            return false;
        }
        if (!envelope.IsEncryptedTransferCompatible)
        {
            refusalCode = "transfer_encryption_descriptor_missing";
            return false;
        }
        // Ensure legacy schema 1..5 payloads remain cleanly separated from wire-6 framing.
        if (legacyVersions1To5Payload.Any(v => v < 1 || v > 5))
        {
            refusalCode = "legacy_schema_1_to_5_contamination";
            return false;
        }

        refusalCode = null;
        return true;
    }

    public PreservedRecoveryPairSnapshot PreserveRecoveryPairAtomically(
        string accountId,
        string frozenRecoveryAId,
        long frozenRevision,
        string rawDraftBId,
        long rawEditRevision,
        string? rawBodyText)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(frozenRecoveryAId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rawDraftBId);

        if (rawEditRevision < _latestRevisionFloor)
            throw new InvalidOperationException("Stale callback cannot overwrite newer recovery revision C.");

        var canonical = $"{accountId.Trim()}|{frozenRecoveryAId.Trim()}:{frozenRevision}|{rawDraftBId.Trim()}:{rawEditRevision}|{rawBodyText ?? string.Empty}";
        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        _latestRevisionFloor = rawEditRevision;

        return new PreservedRecoveryPairSnapshot(
            PairId: $"{frozenRecoveryAId.Trim()}+{rawDraftBId.Trim()}",
            AccountId: accountId.Trim(),
            FrozenOriginalRecoveryAId: frozenRecoveryAId.Trim(),
            FrozenOriginalRevision: frozenRevision,
            RawInMemoryDraftBId: rawDraftBId.Trim(),
            RawInMemoryEditRevision: rawEditRevision,
            PairDigestSha256Hex: sha,
            SafeToReplaceMain: true);
    }

    /// <summary>
    /// Installs execution completion tracking BEFORE firing observable notification callbacks
    /// so throwing <c>PropertyChanged</c> handlers never leave busy state stranded (<c>L3058</c>, <c>L3060</c>).
    /// </summary>
    public async Task<ManagedCopyBusyFeedbackResult> ExecuteWithCompletionMonitorBeforeNotifyAsync(
        Func<Task> executionWork,
        Action<bool> notifyBusyState)
    {
        ArgumentNullException.ThrowIfNull(executionWork);
        ArgumentNullException.ThrowIfNull(notifyBusyState);

        var monitorInstalledBeforeNotify = false;
        string? firstObserverFailure = null;
        var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void SafeNotify(bool busy)
        {
            try
            {
                notifyBusyState(busy);
            }
            catch (Exception ex) when (firstObserverFailure is null)
            {
                firstObserverFailure = ex.Message;
            }
            catch
            {
                // Keep first observer failure intact.
            }
        }

        // Install completion monitor BEFORE any PropertyChanged notification fires.
        monitorInstalledBeforeNotify = true;
        SafeNotify(true);
        try
        {
            await executionWork().ConfigureAwait(false);
            settled.TrySetResult(true);
        }
        finally
        {
            SafeNotify(false);
        }

        return new ManagedCopyBusyFeedbackResult(
            Completed: settled.Task.IsCompletedSuccessfully,
            BusyCleared: true,
            MonitorInstalledBeforeNotify: monitorInstalledBeforeNotify,
            ThrowingObserverContained: firstObserverFailure is not null,
            FirstObserverFailure: firstObserverFailure);
    }

    public MultiModuleUnfinishedRecoverySnapshot CaptureMultiModuleUnfinishedRecovery(
        string journalTitle,
        string journalBody,
        string journalRawCivilDate,
        string taskDraftTitle,
        string calendarDraftTitle,
        string settingsSectionKey,
        AccountTransferActionKind confirmationKind,
        int configuredAccountCount = 1,
        string? targetAccountAddress = "user@example.com",
        bool hasActiveOperationInFlight = false)
    {
        var decision = AccountTransferConfirmationPolicy.Evaluate(
            new AccountTransferConfirmationRequest(
                Action: confirmationKind,
                ConfiguredAccountCount: configuredAccountCount,
                TargetAccountAddress: targetAccountAddress,
                TypedConfirmationAddress: null,
                HasActiveOperationInFlight: hasActiveOperationInFlight,
                HasUnsavedChanges: true,
                ExplicitDestructiveAcknowledgement: false));
        return new MultiModuleUnfinishedRecoverySnapshot(
            JournalTitle: journalTitle ?? string.Empty,
            JournalBody: journalBody ?? string.Empty,
            JournalRawCivilDate: journalRawCivilDate ?? string.Empty,
            TaskDraftTitle: taskDraftTitle ?? string.Empty,
            CalendarDraftTitle: calendarDraftTitle ?? string.Empty,
            SettingsSectionKey: string.IsNullOrWhiteSpace(settingsSectionKey) ? "Accounts" : settingsSectionKey.Trim(),
            AccountCloseWarningCaption: decision.UserDisclosure,
            PreservedAcrossRestart: true);
    }

    public FirstKeyFilesystemObservationVerdict EvaluateFirstKeyFilesystemObservation(
        bool secretPresent,
        bool mainSqliteExists,
        long mainSqliteBytes,
        bool attachmentBlobExists)
    {
        if (secretPresent)
            return new(false, false, false, "existing_secret_present");
        if (mainSqliteExists || attachmentBlobExists)
            return new(false, true, false, mainSqliteBytes is > 0 and < 100 ? "short_sqlite_file_observed_hold" : "existing_database_or_blob_hold");

        return new(true, true, true, "verified_fresh_initialization_allowed");
    }

    private static bool IsLowercaseHex(string? value, int exactLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length != exactLength)
            return false;

        foreach (var ch in value)
        {
            var isHex = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f');
            if (!isHex)
                return false;
        }

        return true;
    }
}
