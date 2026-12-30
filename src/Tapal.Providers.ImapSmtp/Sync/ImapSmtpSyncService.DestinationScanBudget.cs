using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;

namespace Tapal.Providers.ImapSmtp.Sync;

// Every result remains a retained review case. In particular, reaching the
// admitted high-water grants neither historical completeness nor source release.
internal enum ImapDestinationScanAdvanceOutcome
{
    BudgetExhausted,
    ReachedAdmittedHighWaterUnderHold,
    NoPositiveUidIntervalUnderHold,
    ProviderObservationChangedUnderHold,
    NotEligible,
    Stale
}

internal sealed record ImapDestinationScanAdvanceResult(
    ImapDestinationScanAdvanceOutcome Outcome,
    int PagesCommitted,
    uint PersistedThroughUid,
    int Applied,
    int NotApplied);

public sealed partial class ImapSmtpSyncService
{
    // A bounded retained-case primitive, intentionally unselected by normal
    // Sync/Search/Replay. The caller owns one account writer and must still
    // define case scheduling, epoch-change handling, health and retirement.
    internal async Task<ImapDestinationScanAdvanceResult> AdvanceRetainedDestinationScanCaseAsync(
        ImapSmtpAccountSettings settings, ImapDestinationScanIntent intent,
        ProviderAccountWriterLease owner, int maximumPages, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(intent.Request);
        ArgumentNullException.ThrowIfNull(owner);
        if (maximumPages is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(maximumPages), "One retained case permits at most eight UID pages per invocation.");
        if (store is not IImapMoveSeparationStore scanStore ||
            imapGateway is not IImapUidPageGateway pageGateway)
            throw new NotSupportedException("Retained IMAP destination scanning requires its bound store and bounded UID-page gateway.");
        var writer = RequireAccountWriter();
        owner.RequireOwner(writer, settings.AccountId);
        var request = intent.Request;
        if (settings.PreferPop3Import || settings.Imap is null ||
            request.AccountId != settings.AccountId ||
            request.WriterGeneration != settings.WriterGeneration ||
            string.IsNullOrWhiteSpace(request.DestinationFolderProviderPath))
            return new(ImapDestinationScanAdvanceOutcome.NotEligible, 0, 0, 0, 0);

        // Even a previously persisted high-water is only reportable under the
        // current exact configuration; it still grants no completion authority.
        using (owner.RetainOperation(writer, settings.AccountId))
            await accountWriterAdmission!.AdmitAsync(settings, owner, cancellationToken);

        var progress = await scanStore.ReadRetainedImapDestinationScanProgressAsync(
            owner, intent, cancellationToken);
        if (progress.Outcome == ImapDestinationScanProgressOutcome.NotEligible)
            return new(ImapDestinationScanAdvanceOutcome.NotEligible, 0, 0, 0, 0);

        var committed = 0;
        var applied = 0;
        var notApplied = 0;
        var persistedThrough = progress.PersistedThroughUid;
        var start = progress.Start;
        if (progress.Outcome == ImapDestinationScanProgressOutcome.Unstarted)
        {
            if (start is not null || persistedThrough != 0)
                throw new InvalidDataException("An unstarted IMAP destination case has a retained cursor.");
            var path = request.DestinationFolderProviderPath;
            var folder = new RemoteMailFolder(
                StableId(settings.AccountId, "folder", path), path, path,
                WellKnownFolder.Custom, 0, 0, false);
            ImapUidPage firstPage;
            // Retain the writer through admission and the whole provider read.
            // Begin and Apply take separate, non-nested retained operations.
            using (owner.RetainOperation(writer, settings.AccountId))
            {
                await accountWriterAdmission!.AdmitAsync(settings, owner, cancellationToken);
                var secret = await ReadSecretAsync(settings, cancellationToken);
                try
                {
                    firstPage = await pageGateway.FetchUidPageAsync(settings, secret, folder,
                        null, ImapUidPage.MaximumUidSpan, cancellationToken);
                }
                catch (ProviderMessageIdentityChangedException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // The gateway reports an epoch/high-water/path change or
                    // unstable Search/FETCH. No start or page has been issued.
                    // Keep the case under review; a later invocation must
                    // observe it again from durable state.
                    return new(ImapDestinationScanAdvanceOutcome.ProviderObservationChangedUnderHold,
                        0, 0, 0, 0);
                }
                if (firstPage is null || firstPage.RequestedAfterUid != 0 ||
                    firstPage.RequestedUidSpan != ImapUidPage.MaximumUidSpan ||
                    firstPage.NextCursor.AccountId != settings.AccountId ||
                    firstPage.NextCursor.FolderProviderPath != path ||
                    firstPage.NextCursor.UidValidity == 0 ||
                    firstPage.NextCursor.HighWaterExclusive == 0 ||
                    firstPage.NextCursor.ScannedThroughUid !=
                    (uint)Math.Min((ulong)firstPage.NextCursor.HighWaterExclusive - 1,
                        (ulong)ImapUidPage.MaximumUidSpan))
                    throw new InvalidDataException("The IMAP gateway did not return an exact initial destination UID interval.");
                await accountWriterAdmission!.AdmitAsync(settings, owner, cancellationToken);
            }

            // UIDNEXT=1 yields no positive UID interval. An immutable start at
            // this high-water would strand a case without even one page.
            if (firstPage.NextCursor.HighWaterExclusive == 1)
                return new(ImapDestinationScanAdvanceOutcome.NoPositiveUidIntervalUnderHold,
                    0, 0, 0, 0);
            var startRequest = new ImapDestinationScanStartRequest(settings.AccountId,
                request.MessageId, intent.ScanToken, request.WriterGeneration,
                firstPage.NextCursor.UidValidity, firstPage.NextCursor.HighWaterExclusive);
            var admission = await scanStore.BeginUnselectedImapDestinationScanAsync(
                owner, startRequest, cancellationToken);
            if (admission.Outcome is ImapDestinationScanStartOutcome.NotEligible or
                ImapDestinationScanStartOutcome.Conflict)
                return new(ImapDestinationScanAdvanceOutcome.NotEligible, 0, 0, 0, 0);
            start = admission.Start ?? throw new InvalidDataException(
                "An admitted IMAP destination scan has no retained start.");
            if (start.Request != startRequest)
                throw new InvalidDataException("The retained IMAP destination start differs from its provider observation.");
            RequireExactDestinationScanPage(settings, start, path, 0,
                ImapUidPage.MaximumUidSpan, firstPage);
            var firstResult = await ApplyAdmittedDestinationScanPageAsync(scanStore,
                settings, start, folder, firstPage, owner, cancellationToken);
            if (firstResult.Outcome != ImapDestinationScanPageOutcome.Committed)
                return new(firstResult.Outcome == ImapDestinationScanPageOutcome.Stale
                        ? ImapDestinationScanAdvanceOutcome.Stale
                        : ImapDestinationScanAdvanceOutcome.NotEligible,
                    0, firstResult.PersistedThroughUid, 0, 0);
            committed = 1;
            applied = firstResult.Applied;
            notApplied = firstResult.NotApplied;
            persistedThrough = firstResult.PersistedThroughUid;
        }
        else if (progress.Outcome != ImapDestinationScanProgressOutcome.Started || start is null)
        {
            throw new InvalidDataException("The retained IMAP destination scan progress is inconsistent.");
        }

        if (start.Request.AccountId != settings.AccountId ||
            start.Request.MessageId != request.MessageId ||
            start.Request.IntentScanToken != intent.ScanToken ||
            start.Request.AdmittedWriterGeneration != request.WriterGeneration ||
            start.Request.AdmittedWriterGeneration != settings.WriterGeneration ||
            start.Request.HighWaterExclusive == 0 ||
            persistedThrough >= start.Request.HighWaterExclusive)
            return new(ImapDestinationScanAdvanceOutcome.NotEligible,
                committed, persistedThrough, applied, notApplied);

        while (committed < maximumPages &&
               persistedThrough < start.Request.HighWaterExclusive - 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ImapDestinationScanPageResult pageResult;
            try
            {
                pageResult = await ApplyObservedDestinationScanIntervalAsync(settings,
                    intent, start, persistedThrough, owner, cancellationToken);
            }
            catch (DestinationScanProviderObservationChangedException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Earlier pages may already be committed. The exact retained
                // cursor remains the only continuation authority; never
                // reinterpret it under a changed mailbox observation.
                return new(ImapDestinationScanAdvanceOutcome.ProviderObservationChangedUnderHold,
                    committed, persistedThrough, applied, notApplied);
            }
            if (pageResult.Outcome != ImapDestinationScanPageOutcome.Committed)
                return new(pageResult.Outcome == ImapDestinationScanPageOutcome.Stale
                        ? ImapDestinationScanAdvanceOutcome.Stale
                        : ImapDestinationScanAdvanceOutcome.NotEligible,
                    committed,
                    pageResult.Outcome == ImapDestinationScanPageOutcome.Stale
                        ? pageResult.PersistedThroughUid : persistedThrough,
                    applied, notApplied);
            if (pageResult.PersistedThroughUid <= persistedThrough)
                throw new InvalidDataException("A committed IMAP destination page did not advance its retained cursor.");
            committed++;
            applied = checked(applied + pageResult.Applied);
            notApplied = checked(notApplied + pageResult.NotApplied);
            persistedThrough = pageResult.PersistedThroughUid;
        }

        return new(persistedThrough == start.Request.HighWaterExclusive - 1
                ? ImapDestinationScanAdvanceOutcome.ReachedAdmittedHighWaterUnderHold
                : ImapDestinationScanAdvanceOutcome.BudgetExhausted,
            committed, persistedThrough, applied, notApplied);
    }
}
