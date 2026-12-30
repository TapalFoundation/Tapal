// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;
using Tapal.Providers.ImapSmtp.Sync;

namespace Tapal.App.Services;

public sealed partial class BackgroundSyncCoordinator
{
    // Uses the same configured IMAP service and account writer; this never calls
    // SyncAccount/SyncAll or activates queue replay/destination evidence drivers.
    internal Task<Tapal.Core.Contracts.ImapHistoryWriteResult> RunHistoricalHeaderPageAsync(
        ImapSmtpAccountSettings originalSettings, RemoteMailFolder originalFolder, string localFolderId,
        string originalSessionId, ImapHistorySession? originalSession,
        ImapHistoricalHeaderOperation originalOperation, Func<bool> originalInputCurrent, CancellationToken token) =>
        originalSession is null
            ? imapSmtpSyncService.StartHistoricalHeadersAsync(originalSettings, originalFolder, localFolderId,
                originalSessionId, originalOperation, originalInputCurrent, token)
            : imapSmtpSyncService.ContinueHistoricalHeadersAsync(originalSettings, originalFolder, originalSession,
                originalOperation, originalInputCurrent, token);

    internal Task<Tapal.Core.Contracts.ImapHistoryWriteResult> PauseHistoricalHeaderSessionAsync(
        ImapSmtpAccountSettings originalSettings, ImapHistorySession originalSession,
        ImapHistoricalHeaderOperation originalOperation, CancellationToken token) =>
        imapSmtpSyncService.PauseHistoricalHeadersAsync(originalSettings, originalSession, originalOperation, token);
}
