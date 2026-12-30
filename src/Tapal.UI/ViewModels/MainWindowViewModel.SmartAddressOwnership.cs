using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long smartAddressPreferenceRevision;
    private long smartAddressRefreshIntentRevision;

    private readonly record struct SmartAddressRefreshContext(
        MessageRowViewModel Row,
        MessageDetailViewModel Detail,
        MailContentListReceipt ListReceipt,
        long ContentGeneration,
        long ReaderGeneration,
        long RowStorageRevision,
        long RowSetterRevision,
        long DetailStorageRevision,
        long DetailSetterRevision,
        long PreferenceRevision,
        long RefreshIntentRevision,
        bool UseSmartAddresses,
        MailMessageSummary Summary);

    private bool TryCaptureSmartAddressRefresh(
        long refreshIntent, out SmartAddressRefreshContext context)
    {
        context = default;
        if (disposed || statusPresentationActor is not { IsCurrentActor: true } ||
            mailContentPresentationLeaseGate.IsHeld ||
            mailContentListReceipt is not { } receipt ||
            !OwnsMailContentListReceipt(receipt) ||
            selectedMessage is not { } row ||
            selectedMessageDetail is not { } detail) return false;
        var summary = row.Summary;
        if (string.IsNullOrWhiteSpace(summary.LocalIncarnationToken) ||
            string.IsNullOrWhiteSpace(detail.AccountId) ||
            string.IsNullOrWhiteSpace(detail.LocalIncarnationToken) ||
            !string.Equals(detail.AccountId, summary.AccountId, StringComparison.Ordinal) ||
            !string.Equals(detail.MessageId, summary.Id, StringComparison.Ordinal) ||
            !string.Equals(detail.LocalIncarnationToken, summary.LocalIncarnationToken,
                StringComparison.Ordinal)) return false;
        context = new(row, detail, receipt,
            mailContentPresentationLeaseGate.Generation,
            mailWorkspaceSession.ReaderGeneration,
            selectedMessageStorageRevision, selectedMessageSetterRevision,
            selectedMessageDetailStorageRevision, selectedMessageDetailSetterRevision,
            Volatile.Read(ref smartAddressPreferenceRevision),
            refreshIntent,
            UseSmartAddresses, summary);
        return OwnsSmartAddressRefreshBase(context) &&
            ReferenceEquals(selectedMessageDetail, detail);
    }

    private bool OwnsSmartAddressRefreshBase(SmartAddressRefreshContext context)
    {
        var summary = selectedMessage?.Summary;
        return !disposed &&
            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
            mailContentPresentationLeaseGate.CanRead(context.ContentGeneration) &&
            ReferenceEquals(mailContentListReceipt, context.ListReceipt) &&
            OwnsMailContentListReceipt(context.ListReceipt) &&
            context.ReaderGeneration == mailWorkspaceSession.ReaderGeneration &&
            context.RowStorageRevision == selectedMessageStorageRevision &&
            context.RowSetterRevision == selectedMessageSetterRevision &&
            ReferenceEquals(selectedMessage, context.Row) &&
            context.PreferenceRevision == Volatile.Read(ref smartAddressPreferenceRevision) &&
            context.RefreshIntentRevision ==
                Volatile.Read(ref smartAddressRefreshIntentRevision) &&
            context.UseSmartAddresses == UseSmartAddresses &&
            summary is not null &&
            string.Equals(summary.AccountId, context.Summary.AccountId,
                StringComparison.Ordinal) &&
            string.Equals(summary.Id, context.Summary.Id, StringComparison.Ordinal) &&
            string.Equals(summary.LocalIncarnationToken,
                context.Summary.LocalIncarnationToken, StringComparison.Ordinal);
    }

    private bool OwnsSmartAddressOriginal(SmartAddressRefreshContext context) =>
        OwnsSmartAddressRefreshBase(context) &&
        context.DetailStorageRevision == selectedMessageDetailStorageRevision &&
        context.DetailSetterRevision == selectedMessageDetailSetterRevision &&
        ReferenceEquals(selectedMessageDetail, context.Detail);

    private async Task RefreshSelectedMessageSmartAddressDisplayOwnedAsync(
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return;
        // Reserve the latest UI intent before any actor-queue wait. An older
        // failed lookup or capacity notice cannot headline a newer retry.
        var refreshIntent = Interlocked.Increment(
            ref smartAddressRefreshIntentRevision);
        SmartAddressRefreshContext context = default;
        FilesPageProducerStart start = default;
        _ = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (cancellationToken.IsCancellationRequested ||
                refreshIntent != Volatile.Read(ref smartAddressRefreshIntentRevision) ||
                !TryCaptureSmartAddressRefresh(refreshIntent, out context)) return false;
            start = mailContentSmartAddressFlights!.TryStartLatest(flight =>
                RunSmartAddressRefreshAsync(flight, context, cancellationToken));
            return start.Admission == FilesPageProducerAdmission.Accepted;
        }, cancellationToken);
        if (start.Producer is not null)
            await start.Producer;
        else if (start.Admission == FilesPageProducerAdmission.CapacityHeld)
            await ReportSmartAddressRefreshHoldAsync(context,
                "Address labels are still settling. Reopen this message to refresh them.");
    }

    private async Task RunSmartAddressRefreshAsync(
        FilesPageProducerCoordinator.Flight flight,
        SmartAddressRefreshContext context,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            flight.Token, cancellationToken);
        try
        {
            var lookup = await BuildSmartAddressLookupAsync(
                [context.Summary], linked.Token);
            if (!flight.IsCurrent || linked.IsCancellationRequested) return;
            var candidate = BuildSmartAddressDetail(context.Detail, lookup);
            var committed = false;
            SelectedMessageDetailStoreAdmission storeAdmission = default;
            var outcome = await mailContentSmartAddressFlights!.TryPublishAsync(flight,
                current =>
                {
                    bool OwnsOriginal() => current() &&
                        OwnsSmartAddressOriginal(context);
                    bool OwnsTransition() => current() &&
                        OwnsSmartAddressRefreshBase(context) &&
                        (ReferenceEquals(selectedMessageDetail, context.Detail) &&
                            selectedMessageDetailStorageRevision == context.DetailStorageRevision &&
                            selectedMessageDetailSetterRevision ==
                                (storeAdmission.SetterRevision == 0 ? context.DetailSetterRevision : storeAdmission.SetterRevision) &&
                            (storeAdmission.SetterRevision == 0 || storeAdmission.SetterRevision == context.DetailSetterRevision + 1) ||
                         ReferenceEquals(selectedMessageDetail, candidate) &&
                            selectedMessageDetailStorageRevision == context.DetailStorageRevision + 1 &&
                            storeAdmission.SetterRevision == context.DetailSetterRevision + 1 &&
                            selectedMessageDetailSetterRevision == storeAdmission.SetterRevision);
                    if (!OwnsOriginal()) return false;
                    try
                    {
                        // This copy preserves the exact reviewed source,
                        // lineage and image objects. An admitted Load Once or
                        // automatic image flight therefore keeps its original
                        // authorization and can finish in the new detail.
                        if (!OwnsOriginal()) return false;
                        var result = TryStoreSelectedMessageDetail(candidate,
                            OwnsTransition, advancePresentation: null,
                            takeRejectedResources: false, out storeAdmission);
                        committed = result ==
                            SelectedMessageDetailStoreResult.CommittedCurrent &&
                            OwnsTransition();
                        if (committed &&
                            Volatile.Read(ref verifiedMailReaderReceipt) is
                                { } priorReader &&
                            ReferenceEquals(priorReader.Completion.VerifiedDetail,
                                context.Detail) &&
                            priorReader.DetailStorageRevision ==
                                context.DetailStorageRevision)
                        {
                            // A reviewed display-only successor keeps the
                            // original typed reader observation. Any new
                            // reader or unverified detail invalidates it.
                            committed = TryAdoptVerifiedMailReaderDetailSuccessor(
                                context.Detail, candidate,
                                context.DetailStorageRevision, OwnsTransition);
                        }
                        if (!committed &&
                            current() &&
                            OwnsSmartAddressRefreshBase(context) &&
                            ReferenceEquals(selectedMessageDetail, candidate) &&
                            mailContentPresentationLeaseGate.CanRead(
                                context.ContentGeneration))
                            HoldFailedCurrentMailContentPublication();
                        return committed;
                    }
                    catch
                    {
                        if (current() &&
                            OwnsSmartAddressRefreshBase(context) &&
                            ReferenceEquals(selectedMessageDetail, candidate))
                            HoldFailedCurrentMailContentPublication();
                        throw;
                    }
                });
            if (outcome != MailContentActorPublicationKind.CommittedCurrent ||
                !committed) return;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // A newer reader, preference or owner superseded this lookup.
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await ReportSmartAddressRefreshHoldAsync(context,
                "Address labels could not be verified. Reopen this message to refresh them.",
                flight);
            System.Diagnostics.Debug.WriteLine(
                $"Smart address refresh held: {error.GetType().Name}");
        }
    }

    private async Task ReportSmartAddressRefreshHoldAsync(
        SmartAddressRefreshContext context, string detail,
        FilesPageProducerCoordinator.Flight? flight = null)
    {
        try
        {
            bool OwnsNotice() => (flight is null || flight.IsCurrent) &&
                OwnsSmartAddressOriginal(context);
            _ = await PublishMailContentRefreshProjectionAsync(() =>
                OwnsNotice() &&
                SetStatusText(detail,
                    _ => OwnsNotice()),
                CancellationToken.None);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Smart address hold notification failed: {error.GetType().Name}");
        }
    }
}
