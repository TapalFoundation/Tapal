using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private int selectedMimeSecurityObservationActive;

    /// <summary>
    /// On-demand read for a future encrypted-mail review. A receipt is only an
    /// exact-source point-in-time observation; provider handoff must independently
    /// recheck the current row, raw pointer, account principal and provider route.
    /// </summary>
    private async Task<SelectedMessageMimeSecurityReceipt?> ObserveSelectedMessageMimeSecurityAsync(
        MessageDetailViewModel detail, CancellationToken cancellationToken)
    {
        var flight = CaptureSelectedAccountFlight();
        var row = SelectedMessage;
        var summary = row?.Summary;
        var localIncarnationToken = summary?.LocalIncarnationToken;
        var rowRevision = row?.SummaryRevision ?? -1L;
        var readerGeneration = mailWorkspaceSession.ReaderGeneration;
        var viewGeneration = mailWorkspaceSession.ViewGeneration;
        var rawPointerWitness = detail.RawPointerWitness;

        bool IsCurrent() =>
            !cancellationToken.IsCancellationRequested &&
            OwnsSelectedAccountFlight(flight) &&
            readerGeneration == mailWorkspaceSession.ReaderGeneration &&
            viewGeneration == mailWorkspaceSession.ViewGeneration &&
            ReferenceEquals(SelectedMessage, row) &&
            ReferenceEquals(SelectedMessageDetail, detail) &&
            row is not null && summary is not null &&
            row.SummaryRevision == rowRevision &&
            ReferenceEquals(row.Summary, summary) &&
            (flight.Account is { IsUnified: true } ||
             (flight.Account is { IsUnified: false } scopedAccount &&
              string.Equals(scopedAccount.Id, summary.AccountId, StringComparison.Ordinal))) &&
            !LegacySampleMailboxIdentity.IsReservedAccountId(summary.AccountId) &&
            !string.IsNullOrWhiteSpace(localIncarnationToken) &&
            !string.IsNullOrWhiteSpace(rawPointerWitness) &&
            detail.RawMimeStatus == MailReaderRawStatus.Complete &&
            string.Equals(detail.AccountId, summary.AccountId, StringComparison.Ordinal) &&
            string.Equals(detail.MessageId, summary.Id, StringComparison.Ordinal) &&
            string.Equals(detail.LocalIncarnationToken, localIncarnationToken,
                StringComparison.Ordinal) &&
            string.Equals(detail.RawPointerWitness, rawPointerWitness, StringComparison.Ordinal);

        // Flow analysis does not infer nullable captures through IsCurrent().
        // Freeze explicit non-null locals before the awaited exact-source read.
        if (row is null || summary is null || localIncarnationToken is null ||
            rawPointerWitness is null || !IsCurrent()) return null;
        // One selected-original buffer/parser owner per window. A later UI
        // action may retry after this point-in-time observation completes.
        if (Interlocked.CompareExchange(ref selectedMimeSecurityObservationActive, 1, 0) != 0)
            return null;
        try
        {
            if (!IsCurrent()) return null;
            var receipt = await SelectedMessageMimeSecurityReader.ObserveAsync(
                queryService, summary.AccountId, summary.Id, localIncarnationToken,
                rawPointerWitness, cancellationToken);
            if (!IsCurrent()) return null;
            return receipt;
        }
        finally
        {
            Volatile.Write(ref selectedMimeSecurityObservationActive, 0);
        }
    }
}
