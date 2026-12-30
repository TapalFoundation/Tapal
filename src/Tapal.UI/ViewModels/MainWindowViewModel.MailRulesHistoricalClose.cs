using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // An original result remains the caller's typed store observation. This
    // receipt reports retirement and M1 End only; it grants no SQL, Undo or
    // presentation authority. It is allocated before releasing close's start.
    private sealed class OriginalMailRulesCloseSettlement
    {
        internal HistoricalMutationReceipt? HistoricalEnd { get; set; }
        internal Exception? FirstFailure { get; set; }
        internal bool AllOwnerRetirementsAttempted { get; set; }
        internal bool OwnerRetirementFailed { get; set; }
        internal bool ApplyLeaseRetained { get; set; }
        internal bool OriginalHistoricalFlightRetained { get; set; }
        internal bool ActualEndProducerJoined { get; set; }
        internal bool IsEndAcknowledged => OriginalHistoricalFlightRetained && ActualEndProducerJoined &&
            HistoricalEnd?.Kind == HistoricalMutationReceiptKind.Completed;
    }

    // Cached on the existing exact historical flight. This is its close
    // companion, not another operation lease or a replacement Apply owner.
    private sealed class OriginalMailRulesCloseFlight(
        MailRulesApplyOperationLease operation, Task? actualProducer,
        IDisposable? accountOperation, IQueueCreationIdentityAdmission? accountWriter,
        IRetainedMailRuleDocumentOperation? documentOperation, MailRuleDocumentAdmission? document,
        Exception? firstFailure)
    {
        internal MailRulesApplyOperationLease Operation { get; } = operation;
        internal Task? ActualProducer { get; } = actualProducer;
        internal Exception? InitialFirstFailure { get; } = firstFailure;
        internal IDisposable? AccountOperation { get; } = accountOperation;
        internal IQueueCreationIdentityAdmission? AccountWriter { get; } = accountWriter;
        internal IRetainedMailRuleDocumentOperation? DocumentOperation { get; } = documentOperation;
        internal MailRuleDocumentAdmission? Document { get; } = document;
        internal OriginalMailRulesCloseSettlement Receipt { get; } = new() { FirstFailure = firstFailure };
        internal HistoricalMutationReceipt UnconfirmedEnd { get; } = new(HistoricalMutationReceiptKind.ActorFault);
        internal Exception InvalidEnclosingJoin { get; } = new InvalidOperationException(
            "An original Rules close cannot join its encompassing operation.");
        internal HistoricalMutationEffect?[] Children { get; } = new HistoricalMutationEffect?[HistoricalMaximumMutationEffects];
        internal int ChildCount { get; set; }
        internal Task? EndProducer { get; set; }
        internal Task<OriginalMailRulesCloseSettlement>? Producer { get; set; }
        internal TaskCompletionSource<bool> Start { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool Matches(MailRulesApplyOperationLease expectedOperation, Task? expectedProducer,
            IDisposable? expectedAccountOperation, IQueueCreationIdentityAdmission? expectedAccountWriter,
            IRetainedMailRuleDocumentOperation? expectedDocumentOperation, MailRuleDocumentAdmission? expectedDocument,
            Exception? expectedFirstFailure) =>
            ReferenceEquals(Operation, expectedOperation) && ReferenceEquals(ActualProducer, expectedProducer) &&
            ReferenceEquals(AccountOperation, expectedAccountOperation) && ReferenceEquals(AccountWriter, expectedAccountWriter) &&
            ReferenceEquals(DocumentOperation, expectedDocumentOperation) && ReferenceEquals(Document, expectedDocument) &&
            ReferenceEquals(InitialFirstFailure, expectedFirstFailure);
    }

    // The future coupled effect caller must retain its actual typed known or
    // uncertain result before entering this method and await this receipt before
    // any audit, Undo, result/status or follow-up presentation. It must preserve
    // FirstFailure through those later callbacks. Pure preview capture has no M1
    // mail mutation and must not fabricate a historical flight to call this.
    private Task<OriginalMailRulesCloseSettlement> CloseOriginalMailRulesOwnersBeforePublicationAsync(
        MailRulesApplyOperationLease operation, HistoricalMutationFlight historical,
        Task? actualProducer, IDisposable? accountOperation,
        IQueueCreationIdentityAdmission? accountWriter,
        IRetainedMailRuleDocumentOperation? documentOperation, MailRuleDocumentAdmission? document,
        Exception? firstFailure = null)
    {
        OriginalMailRulesCloseFlight close;
        lock (historicalOwnershipGate)
        {
            if (historical.OriginalRulesClose is { } prior)
            {
                if (!prior.Matches(operation, actualProducer, accountOperation, accountWriter, documentOperation, document, firstFailure))
                    throw new InvalidOperationException("The original Rules close already owns different retirements.");
                return prior.Producer!;
            }
            close = new(operation, actualProducer, accountOperation, accountWriter, documentOperation, document, firstFailure);
            // Seal under the same gate that admits and registers every effect.
            // Active stays true until RequestEnd: actual children and retained
            // issuer cleanup still hold the mailbox stale during retirement.
            close.Receipt.OriginalHistoricalFlightRetained = historical.Active &&
                historicalMutationFlights.Contains(historical) && historical.BodyStarted &&
                historical.Entry?.Kind == HistoricalMutationReceiptKind.Completed;
            historical.OriginalRulesClose = close;
            foreach (var child in historical.Effects) close.Children[close.ChildCount++] = child;
            close.Producer = RunOriginalMailRulesCloseAsync(historical, close);
        }
        // Both the exact close promise and real producer are retained before any
        // child/issuer/end work can run. No outer Settlement is awaited here.
        close.Start.TrySetResult(true);
        return close.Producer!;
    }

    private async Task<OriginalMailRulesCloseSettlement> RunOriginalMailRulesCloseAsync(
        HistoricalMutationFlight historical, OriginalMailRulesCloseFlight close)
    {
        await close.Start.Task.ConfigureAwait(false);
        try
        {
            if (close.ActualProducer is { } actual)
            {
                if (ReferenceEquals(actual, historical.Body) || ReferenceEquals(actual, historical.Producer) ||
                    ReferenceEquals(actual, historical.Retirement.Task) || ReferenceEquals(actual, historical.End.Task) ||
                    ReferenceEquals(actual, close.Operation.Settlement.Task))
                    RecordOriginalRulesCloseFailure(close, close.InvalidEnclosingJoin);
                else
                    try { await actual.ConfigureAwait(false); }
                    catch (Exception error) { RecordOriginalRulesCloseFailure(close, error); }
            }
            for (var index = 0; index < close.ChildCount; index++)
            {
                var child = close.Children[index]!;
                // The registered producer can fault after an actor has started
                // the real service. Such a fault never substitutes for joining
                // the real ServiceTask returned by that exact delegate.
                if (child.Producer is { } producer)
                    try { await producer.ConfigureAwait(false); }
                    catch (Exception error) { RecordOriginalRulesCloseFailure(close, error); }
                if (child.ServiceTask is { } service && !ReferenceEquals(service, child.Producer))
                    try { await service.ConfigureAwait(false); }
                    catch (Exception error) { RecordOriginalRulesCloseFailure(close, error); }
            }
        }
        catch (Exception error) { RecordOriginalRulesCloseFailure(close, error); }
        finally
        {
            // Actual acquisition is document admission then its operation,
            // account writer then its operation. Retire each owner once in reverse
            // order. Failure of one never skips any later retirement or M1 End.
            try { close.AccountOperation?.Dispose(); }
            catch (Exception error) { RecordOriginalRulesCloseFailure(close, error, retirement: true); }
            if (close.AccountWriter is { } accountWriter)
                try { await accountWriter.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { RecordOriginalRulesCloseFailure(close, error, retirement: true); }
            try { close.DocumentOperation?.Dispose(); }
            catch (Exception error) { RecordOriginalRulesCloseFailure(close, error, retirement: true); }
            if (close.Document is { } document)
                try { await document.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { RecordOriginalRulesCloseFailure(close, error, retirement: true); }
            close.Receipt.AllOwnerRetirementsAttempted = true;
            await JoinOriginalRulesHistoricalEndAsync(historical, close).ConfigureAwait(false);
        }
        lock (mailRulesApplyOperationGate)
            close.Receipt.ApplyLeaseRetained = activeMailRulesApplyOperations.TryGetValue(close.Operation.Id, out var active) &&
                ReferenceEquals(active, close.Operation);
        return close.Receipt;
    }

    private void RecordOriginalRulesCloseFailure(
        OriginalMailRulesCloseFlight close, Exception error, bool retirement = false)
    {
        // Ordering is earliest observed: a producer error passed by the caller
        // precedes child/retirement/End errors; otherwise this first exact
        // catch wins. No later fault metadata or observer can replace it.
        lock (historicalOwnershipGate)
        {
            close.Receipt.FirstFailure ??= error;
            close.Receipt.OwnerRetirementFailed |= retirement;
        }
    }

    private async Task JoinOriginalRulesHistoricalEndAsync(
        HistoricalMutationFlight historical, OriginalMailRulesCloseFlight close)
    {
        Task? requestFailureProducer = null;
        try { close.Receipt.HistoricalEnd = await RequestHistoricalMutationEnd(historical).ConfigureAwait(false); }
        catch (Exception error)
        {
            RecordOriginalRulesCloseFailure(close, error);
            lock (historicalOwnershipGate) requestFailureProducer = historicalOwnershipIngressTask;
            // Request can fail after its real ingress worker starts. Join that
            // worker before settling the refused/uncertain request, not merely
            // a completion bit or a posted UI action.
            if (requestFailureProducer is not null)
                try { await requestFailureProducer.ConfigureAwait(false); }
                catch (Exception joinError) { RecordOriginalRulesCloseFailure(close, joinError); }
            lock (historicalOwnershipGate)
            {
                if (historicalMutationEndTickets.TryGetValue(historical.Id, out var pending) && ReferenceEquals(pending, historical))
                    historicalMutationEndTickets.Remove(historical.Id);
                historical.End.TrySetResult(close.UnconfirmedEnd);
            }
            close.Receipt.HistoricalEnd = await historical.End.Task.ConfigureAwait(false);
        }
        Task? actualEnd;
        lock (historicalOwnershipGate) actualEnd = close.EndProducer;
        if (actualEnd is not null && !ReferenceEquals(actualEnd, requestFailureProducer))
            try { await actualEnd.ConfigureAwait(false); }
            catch (Exception error) { RecordOriginalRulesCloseFailure(close, error); }
        close.Receipt.ActualEndProducerJoined = true;
        historical.Close = close.Receipt.HistoricalEnd;
        historical.Interrupted |= close.Receipt.FirstFailure is not null || !close.Receipt.IsEndAcknowledged;
    }

    // Called inside the actual ingress catch before any fallible held-state
    // diagnostic. Only a genuine original Rules close receives this recorder.
    private void RecordOriginalRulesEndFailure(HistoricalMutationFlight[] tickets, Exception error)
    {
        foreach (var ticket in tickets)
            if (ticket.OriginalRulesClose is { } close) RecordOriginalRulesCloseFailure(close, error);
    }

    private void SettleOriginalRulesEndTicketsOnExceptionalExit(HistoricalMutationFlight[] tickets)
    {
        foreach (var ticket in tickets)
            if (ticket.OriginalRulesClose is { } close)
                ticket.End.TrySetResult(close.UnconfirmedEnd);
    }
}
