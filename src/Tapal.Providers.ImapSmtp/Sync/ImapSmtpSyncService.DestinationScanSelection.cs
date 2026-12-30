using System.Text;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;

namespace Tapal.Providers.ImapSmtp.Sync;

// A finite account walk is only a selection prerequisite. Every visited case
// remains retained, including one that reaches its admitted UID high-water.
internal sealed record ImapDestinationScanAccountAdvanceResult(
    int CasesVisited,
    int PagesCommitted,
    int Applied,
    int NotApplied,
    int CasesNotEligible,
    int CasesStale,
    int CasesWithChangedProviderObservation,
    int CasesWithoutPositiveUidInterval,
    string? NextAfterMessageId,
    bool WalkExhaustedAsObserved);

public sealed partial class ImapSmtpSyncService
{
    // Uncalled by normal Sync/Search/Replay. The caller must own the account
    // writer and carry NextAfterMessageId across bounded invocations. A later
    // walk must start again at null: immutable cases can be inserted behind a
    // cursor. Exhaustion is only a snapshot of this enumeration, never proof
    // that historical recovery, any case, or the mailbox is complete.
    internal async Task<ImapDestinationScanAccountAdvanceResult> AdvanceRetainedDestinationScanAccountAsync(
        ImapSmtpAccountSettings settings, ProviderAccountWriterLease owner,
        string? afterMessageId, int maximumCases, int maximumPages,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(owner);
        if (maximumCases is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(maximumCases),
                "One retained account walk permits at most sixteen cases.");
        if (maximumPages is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(maximumPages),
                "One retained account walk permits at most eight UID pages.");
        if (store is not IImapMoveSeparationStore scanStore ||
            imapGateway is not IImapUidPageGateway)
            throw new NotSupportedException("Retained IMAP destination selection requires its bound store and bounded UID-page gateway.");

        var writer = RequireAccountWriter();
        owner.RequireOwner(writer, settings.AccountId);
        if (settings.PreferPop3Import || settings.Imap is null)
            throw new InvalidOperationException("Retained destination cases require a current IMAP account configuration.");
        using (owner.RetainOperation(writer, settings.AccountId))
            await accountWriterAdmission!.AdmitAsync(settings, owner, cancellationToken);

        // The store takes its own non-nested retained operation for this exact
        // account. One lookahead distinguishes a budget boundary from the end
        // of this read, without treating either as a completion decision.
        var cases = await scanStore.ListRetainedImapDestinationScanIntentsAsync(
            owner, settings.AccountId, afterMessageId, maximumCases + 1,
            cancellationToken);
        if (cases is null || cases.Count > maximumCases + 1)
            throw new InvalidDataException("The retained IMAP case read exceeded its bounded request.");

        var visited = 0;
        var pages = 0;
        var applied = 0;
        var notApplied = 0;
        var notEligible = 0;
        var stale = 0;
        var changedProviderObservation = 0;
        var noPositiveInterval = 0;
        var cursor = afterMessageId;
        while (visited < maximumCases && visited < cases.Count && pages < maximumPages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var intent = cases[visited] ?? throw new InvalidDataException("A retained IMAP case is missing.");
            if (intent.Request is null || intent.Request.AccountId != settings.AccountId ||
                string.IsNullOrEmpty(intent.Request.MessageId) ||
                (cursor is not null && Encoding.UTF8.GetBytes(intent.Request.MessageId).AsSpan()
                    .SequenceCompareTo(Encoding.UTF8.GetBytes(cursor)) <= 0))
                throw new InvalidDataException("The retained IMAP case read is not in binary message order.");

            // The per-case driver re-admits the exact configuration under this
            // writer and retains it through each bounded provider operation.
            // A changed gateway observation is returned as a held case;
            // cancellation and uncertain admission/store failures propagate.
            var result = await AdvanceRetainedDestinationScanCaseAsync(
                settings, intent, owner, maximumPages - pages, cancellationToken);
            if (result.PagesCommitted < 0 || result.PagesCommitted > maximumPages - pages ||
                result.Applied < 0 || result.NotApplied < 0)
                throw new InvalidDataException("The retained IMAP case exceeded its account work budget.");
            pages = checked(pages + result.PagesCommitted);
            applied = checked(applied + result.Applied);
            notApplied = checked(notApplied + result.NotApplied);
            if (result.Outcome == ImapDestinationScanAdvanceOutcome.NotEligible) notEligible++;
            if (result.Outcome == ImapDestinationScanAdvanceOutcome.Stale) stale++;
            if (result.Outcome == ImapDestinationScanAdvanceOutcome.ProviderObservationChangedUnderHold)
                changedProviderObservation++;
            if (result.Outcome == ImapDestinationScanAdvanceOutcome.NoPositiveUidIntervalUnderHold)
                noPositiveInterval++;
            visited++;
            // A stale page or changed provider observation needs the next
            // invocation to reread this exact case before the enumeration
            // cursor may advance past it.
            if (result.Outcome is ImapDestinationScanAdvanceOutcome.Stale or
                ImapDestinationScanAdvanceOutcome.ProviderObservationChangedUnderHold) break;
            cursor = intent.Request.MessageId;
        }

        var exhaustedAsObserved = stale == 0 && changedProviderObservation == 0 && visited == cases.Count;
        return new(visited, pages, applied, notApplied, notEligible, stale,
            changedProviderObservation, noPositiveInterval, exhaustedAsObserved ? null : cursor,
            exhaustedAsObserved);
    }
}
