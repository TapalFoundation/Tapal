// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;

namespace Tapal.Providers.ImapSmtp.Sync;

public sealed class ImapHistoryInputSupersededException : InvalidOperationException
{
    public ImapHistoryInputSupersededException() : base("The original selected historical-header input changed before this entry.") { }
}
// The selected user action retains these exact original child tasks and known
// results. This is descriptive App product ownership, not a replay controller.
public sealed class ImapHistoricalHeaderOperation
{
    public ImapHistoryTransactionObservation SourceTransaction { get; } = new();
    public ImapHistoryTransactionObservation SessionTransaction { get; } = new();
    public ImapHistoryTransactionObservation PageTransaction { get; } = new();
    public Task<ImapHistorySource>? SourceRead { get; internal set; }
    public Task<ImapHistoryWriteResult>? SessionWrite { get; internal set; }
    public Task<ImapUidPage>? ProviderRead { get; internal set; }
    public Task<ImapHistoryWriteResult>? PageWrite { get; internal set; }
    public ImapHistoryWriteResult? CreatedSession { get; internal set; }
    public ImapUidPage? ReturnedPage { get; internal set; }
    public ImapHistoryWriteResult? KnownResult { get; internal set; }
    public ImapHistoryRequestIdentity? RequestedPage { get; internal set; }
    public Exception? OriginalFailure { get; internal set; }
    public Exception? OperationCleanupFailure { get; internal set; }
    public Exception? AccountCleanupFailure { get; internal set; }
}

public sealed partial class ImapSmtpSyncService
{
    public Task<ImapHistoryWriteResult> StartHistoricalHeadersAsync(ImapSmtpAccountSettings originalSettings,
        RemoteMailFolder originalFolder, string originalLocalFolderId, string originalSessionId,
        ImapHistoricalHeaderOperation originalOperation, Func<bool> originalInputCurrent, CancellationToken token) =>
        RunWithAccountWriterAsync(originalSettings.AccountId, owner => RunHistoricalHeadersWithWriterAsync(
            originalSettings, originalFolder, originalLocalFolderId, originalSessionId, null,
            originalOperation, originalInputCurrent, owner, token), token, originalOperation);

    public Task<ImapHistoryWriteResult> ContinueHistoricalHeadersAsync(ImapSmtpAccountSettings originalSettings,
        RemoteMailFolder originalFolder, ImapHistorySession originalSession,
        ImapHistoricalHeaderOperation originalOperation, Func<bool> originalInputCurrent, CancellationToken token) =>
        RunWithAccountWriterAsync(originalSettings.AccountId, owner => RunHistoricalHeadersWithWriterAsync(
            originalSettings, originalFolder, originalSession.Source.LocalFolderId, originalSession.SessionId, originalSession,
            originalOperation, originalInputCurrent, owner, token), token, originalOperation);

    private async Task<ImapHistoryWriteResult> RunHistoricalHeadersWithWriterAsync(ImapSmtpAccountSettings settings,
        RemoteMailFolder folder, string localFolderId, string sessionId, ImapHistorySession? originalSession,
        ImapHistoricalHeaderOperation observed, Func<bool> inputCurrent, ProviderAccountWriterLease owner, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(observed); ArgumentNullException.ThrowIfNull(inputCurrent);
        ArgumentNullException.ThrowIfNull(settings); ArgumentNullException.ThrowIfNull(folder);
        if (settings.PreferPop3Import || settings.Imap is null || settings.AccountIncarnationId is null ||
            settings.WriterGeneration is null || store is not IImapHistoricalHeaderStore history ||
            imapGateway is not IImapUidPageGateway pages || FolderId(settings, folder) != localFolderId)
            throw new NotSupportedException("Historical headers require the actual configured IMAP account, exact local folder and original bounded UID gateway.");
        ImapHistoryInput.Hex(sessionId); ImapHistoryInput.Text(folder.ProviderPath);
        IDisposable? retained = null; Exception? first = null; ImapHistoryWriteResult? result = null;
        void RequireInput()
        {
            token.ThrowIfCancellationRequested();
            if (!inputCurrent()) throw new ImapHistoryInputSupersededException();
        }
        try
        {
            RequireInput(); retained = owner.RetainOperation(RequireAccountWriter(), settings.AccountId);
            await accountWriterAdmission!.AdmitAsync(settings, owner, token).ConfigureAwait(false); RequireInput();
            ImapHistorySession session;
            if (originalSession is null)
            {
                observed.SourceRead = history.CaptureHistoricalHeaderSourceAsync(settings.AccountId, settings.AccountIncarnationId,
                    localFolderId, folder.ProviderPath, settings.WriterGeneration, owner, observed.SourceTransaction, token);
                var source = await observed.SourceRead.ConfigureAwait(false); RequireInput();
                observed.SessionWrite = history.CreateHistoricalHeaderSessionAsync(source, sessionId, owner, observed.SessionTransaction, token);
                observed.CreatedSession = await observed.SessionWrite.ConfigureAwait(false);
                session = observed.CreatedSession.Session; RequireInput();
            }
            else
            {
                ImapHistoryInput.Session(originalSession); session = originalSession;
                if (session.TargetActivation != ImapHistoryTargetActivation.LocalOriginal || session.Source.AccountId != settings.AccountId ||
                    session.Source.AccountIncarnationId != settings.AccountIncarnationId || session.Source.WriterGeneration != settings.WriterGeneration ||
                    session.Source.FolderProviderPath != folder.ProviderPath || session.Source.LocalFolderId != localFolderId ||
                    session.Phase == ImapHistoryPhase.ExhaustedAsObserved)
                    throw new InvalidOperationException("Historical source stamps changed or this imported/finished session is not resumable.");
            }
            var cursor = session.UidValidity is { } epoch && session.HighWaterExclusive is { } high
                ? new ImapUidPageCursor(settings.AccountId, folder.ProviderPath, epoch, high, session.ScannedThroughUid) : null;
            var secret = await ReadSecretAsync(settings, token).ConfigureAwait(false); RequireInput();
            await accountWriterAdmission!.AdmitAsync(settings, owner, token).ConfigureAwait(false); RequireInput();
            observed.ProviderRead = pages.FetchUidPageAsync(settings, secret, folder, cursor, ImapUidPage.MaximumUidSpan, token);
            var page = await observed.ProviderRead.ConfigureAwait(false); observed.ReturnedPage = page;
            RequireInput();
            if (page.NextCursor.AccountId != session.Source.AccountId || page.NextCursor.FolderProviderPath != session.Source.FolderProviderPath ||
                page.RequestedAfterUid != session.ScannedThroughUid || page.RequestedUidSpan != ImapUidPage.MaximumUidSpan)
                throw new InvalidDataException("The actual UID page changed its original historical source request.");
            var snapshots = page.Summaries.Select(summary => new ProviderMessageSnapshot(
                ToSummary(settings, folder, summary with { BodyPreview = string.Empty }),
                new RemoteMessageLocation(folder.ProviderPath, summary.ProviderMessageId, summary.UidValidity))).ToArray();
            await accountWriterAdmission!.AdmitAsync(settings, owner, token).ConfigureAwait(false); RequireInput();
            // Same account operation, exact session revision and actual page enter
            // the one original local transaction. No generic sync checkpoint write.
            var pageId = Guid.NewGuid().ToString("N");
            observed.RequestedPage = new ImapHistoryRequestIdentity(session.SessionId, pageId, session.Revision);
            observed.PageWrite = history.CommitHistoricalHeaderPageAsync(session, pageId,
                page.NextCursor.UidValidity, page.NextCursor.HighWaterExclusive, page.NextCursor.ScannedThroughUid,
                Array.AsReadOnly(snapshots), owner, observed.PageTransaction, token);
            result = await observed.PageWrite.ConfigureAwait(false); observed.KnownResult = result;
        }
        catch (Exception error)
        {
            first = error; observed.OriginalFailure ??= error;
            if (error is ImapHistoryAcknowledgedCleanupException acknowledged) observed.KnownResult = acknowledged.Acknowledged;
        }
        finally
        {
            if (retained is not null) try { retained.Dispose(); }
                catch (Exception cleanup) { observed.OperationCleanupFailure ??= cleanup; first ??= cleanup; }
        }
        if (first is not null)
        {
            if (observed.OriginalFailure is null && result is not null)
                throw new ImapHistoryAcknowledgedCleanupException(result, [first]);
            ExceptionDispatchInfo.Capture(first).Throw();
        }
        return result ?? throw new InvalidOperationException("Historical headers returned no original result.");
    }

    public Task<ImapHistoryWriteResult> PauseHistoricalHeadersAsync(ImapSmtpAccountSettings settings,
        ImapHistorySession originalSession, ImapHistoricalHeaderOperation observed, CancellationToken token) =>
        RunWithAccountWriterAsync(settings.AccountId, async owner =>
        {
            if (store is not IImapHistoricalHeaderStore history || settings.AccountId != originalSession.Source.AccountId ||
                settings.AccountIncarnationId != originalSession.Source.AccountIncarnationId || settings.WriterGeneration != originalSession.Source.WriterGeneration)
                throw new InvalidOperationException("The stopped historical session no longer has its original configured source.");
            IDisposable? retained = null; Exception? first = null; ImapHistoryWriteResult? result = null;
            try
            {
                retained = owner.RetainOperation(RequireAccountWriter(), settings.AccountId);
                await accountWriterAdmission!.AdmitAsync(settings, owner, token).ConfigureAwait(false);
                observed.SessionWrite = history.PauseHistoricalHeaderSessionAsync(originalSession, owner, observed.SessionTransaction, token);
                result = await observed.SessionWrite.ConfigureAwait(false); observed.KnownResult = result;
            }
            catch (Exception error)
            {
                first = error; observed.OriginalFailure ??= error;
                if (error is ImapHistoryAcknowledgedCleanupException acknowledged) observed.KnownResult = acknowledged.Acknowledged;
            }
            finally
            {
                if (retained is not null) try { retained.Dispose(); }
                    catch (Exception cleanup) { observed.OperationCleanupFailure ??= cleanup; first ??= cleanup; }
            }
            if (first is not null)
            {
                if (observed.OriginalFailure is null && result is not null) throw new ImapHistoryAcknowledgedCleanupException(result, [first]);
                ExceptionDispatchInfo.Capture(first).Throw();
            }
            return result ?? throw new InvalidOperationException("The original stopped historical session returned no result.");
        }, token, observed);
}
