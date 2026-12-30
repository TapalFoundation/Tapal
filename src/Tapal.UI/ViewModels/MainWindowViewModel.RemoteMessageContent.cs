using System.Globalization;
using System.Security.Cryptography;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Shared across reader-detail replacements in this view model. Old image
    // reservations remain charged until their bitmap disposal completes.
    private readonly RemoteMessageDecodedBudget remoteMessageDecodedBudget = new();

    private readonly record struct RemoteContentActionContext(
        MessageRowViewModel Row,
        MessageDetailViewModel Detail,
        MailContentListReceipt? ListReceipt,
        long ContentGeneration,
        long ReaderGeneration,
        string AccountId,
        string MessageId,
        string LocalIncarnationToken,
        string Witness,
        string NormalizedSender);

    private bool TryCaptureRemoteContentAction(out RemoteContentActionContext context)
    {
        context = default;
        if (!AllowsAppEffect(TapalAppEffect.ExternalMessageContent)) return false;
        if (statusPresentationActor is { IsCurrentActor: false } ||
            mailContentPresentationLeaseGate.IsHeld ||
            statusPresentationActor is not null &&
                (mailContentListReceipt is not { } list ||
                 !OwnsMailContentListReceipt(list))) return false;
        var row = SelectedMessage;
        var selected = row?.Summary;
        var detail = SelectedMessageDetail;
        if (disposed || selected is null || !detail.HasUsableProjection ||
            LegacySampleMailboxIdentity.IsReservedAccountId(selected.AccountId) ||
            string.IsNullOrWhiteSpace(selected.LocalIncarnationToken) ||
            string.IsNullOrWhiteSpace(detail.AccountId) ||
            string.IsNullOrWhiteSpace(detail.LocalIncarnationToken) ||
            string.IsNullOrWhiteSpace(detail.RemoteContentWitness) ||
            !string.Equals(detail.AccountId, selected.AccountId, StringComparison.Ordinal) ||
            !string.Equals(detail.MessageId, selected.Id, StringComparison.Ordinal) ||
            !string.Equals(detail.LocalIncarnationToken, selected.LocalIncarnationToken,
                StringComparison.Ordinal)) return false;

        context = new RemoteContentActionContext(row!, detail, mailContentListReceipt,
            mailContentPresentationLeaseGate.Generation,
            mailWorkspaceSession.ReaderGeneration,
            selected.AccountId, selected.Id, selected.LocalIncarnationToken,
            detail.RemoteContentWitness, SenderPreferenceService.NormalizeEmail(detail.From));
        return IsCurrentRemoteContentAction(context);
    }

    private bool IsCurrentRemoteContentAction(RemoteContentActionContext context)
    {
        var selected = Volatile.Read(ref selectedMessage)?.Summary;
        var currentDetail = Volatile.Read(ref selectedMessageDetail);
        return !disposed &&
            mailContentPresentationLeaseGate.CanRead(context.ContentGeneration) &&
            (statusPresentationActor is null ||
                context.ListReceipt is { } receipt &&
                ReferenceEquals(mailContentListReceipt, receipt) &&
                OwnsMailContentListReceipt(receipt)) &&
            context.ReaderGeneration == mailWorkspaceSession.ReaderGeneration &&
            ReferenceEquals(Volatile.Read(ref selectedMessage), context.Row) &&
            SharesReviewedRemoteContent(currentDetail, context.Detail) &&
            selected is not null &&
            string.Equals(selected.AccountId, context.AccountId, StringComparison.Ordinal) &&
            string.Equals(selected.Id, context.MessageId, StringComparison.Ordinal) &&
            string.Equals(selected.LocalIncarnationToken, context.LocalIncarnationToken,
                StringComparison.Ordinal) &&
            string.Equals(context.Detail.AccountId, context.AccountId, StringComparison.Ordinal) &&
            string.Equals(context.Detail.LocalIncarnationToken, context.LocalIncarnationToken,
                StringComparison.Ordinal) &&
            string.Equals(context.Detail.RemoteContentWitness, context.Witness, StringComparison.Ordinal);
    }

    private static bool SharesReviewedRemoteContent(
        MessageDetailViewModel current, MessageDetailViewModel expected) =>
        current.HasUsableProjection && expected.HasUsableProjection &&
        !string.IsNullOrWhiteSpace(expected.RemoteContentWitness) &&
        ReferenceEquals(current.RemoteContentLineage, expected.RemoteContentLineage) &&
        ReferenceEquals(current.RemoteImages, expected.RemoteImages) &&
        string.Equals(current.AccountId, expected.AccountId, StringComparison.Ordinal) &&
        string.Equals(current.MessageId, expected.MessageId, StringComparison.Ordinal) &&
        string.Equals(current.LocalIncarnationToken,
            expected.LocalIncarnationToken, StringComparison.Ordinal) &&
        string.Equals(current.RemoteContentWitness,
            expected.RemoteContentWitness, StringComparison.Ordinal);

    private async Task<MailMessage?> ReadCurrentRemoteContentSourceAsync(
        RemoteContentActionContext context, CancellationToken cancellationToken)
    {
        if (!IsCurrentRemoteContentAction(context)) return null;
        MailMessage? message;
        try
        {
            message = await queryService.ReadMessageAsync(context.MessageId, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsCurrentRemoteContentAction(context) || message is null ||
            !string.Equals(message.Summary.AccountId, context.AccountId, StringComparison.Ordinal) ||
            !string.Equals(message.Summary.Id, context.MessageId, StringComparison.Ordinal) ||
            !string.Equals(message.Summary.LocalIncarnationToken, context.LocalIncarnationToken,
                StringComparison.Ordinal) ||
            !message.HasUsableProjection ||
            !string.Equals(SenderPreferenceService.NormalizeEmail(message.Summary.From),
                context.NormalizedSender, StringComparison.Ordinal) ||
            !string.Equals(MessageDetailViewModel.CreateRemoteContentWitness(message),
                context.Witness, StringComparison.Ordinal)) return null;
        return message;
    }

    private void HoldRemoteContentAction(RemoteContentActionContext context,
        RemoteMessageImageViewModel? image = null,
        Func<bool>? mayPublishHeadline = null)
    {
        if (!IsCurrentRemoteContentAction(context)) return;
        image?.SetUnavailable("The message changed. Refresh it before loading this image.");
        const string headline = "Message content changed or could not be verified. Refresh the message before loading remote images.";
        if (mayPublishHeadline is null) StatusText = headline;
        else if (mayPublishHeadline())
            _ = SetStatusText(headline, _ => IsCurrentRemoteContentAction(context) &&
                mayPublishHeadline());
        NotifyRemoteMessageContentChanged();
    }

    [RelayCommand]
    private async Task LoadRemoteMessageContentOnceAsync()
    {
        if (!TryCaptureRemoteContentAction(out var context)) return;
        if (!context.Detail.RemoteImages.Any(image => image.CanRequestLoad && !image.HasImage))
        {
            _ = SetStatusText("No reviewed remote images are available to load",
                _ => IsCurrentRemoteContentAction(context));
            return;
        }

        await LoadSelectedRemoteMessageContentAsync(userInitiated: true,
            CancellationToken.None, expectedContext: context);
    }

    [RelayCommand]
    private Task TrustSelectedRemoteContentSenderAsync() =>
        RunRemoteSenderTrustActionAsync(trust: true);

    private async Task TrustSelectedRemoteContentSenderUnboundAsync()
    {
        if (!TryCaptureRemoteContentAction(out var context) || !context.Detail.HasRemoteImages) return;
        var sender = context.NormalizedSender;
        if (string.IsNullOrWhiteSpace(sender))
        {
            StatusText = "The selected sender cannot be trusted for remote images";
            return;
        }
        if (await ReadCurrentRemoteContentSourceAsync(context, CancellationToken.None) is null)
        {
            HoldRemoteContentAction(context);
            return;
        }
        if (!IsCurrentRemoteContentAction(context)) return;

        try
        {
            await senderPreferenceService.TrustRemoteContentSenderAsync(sender, CancellationToken.None);
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception))
        {
            if (IsCurrentRemoteContentAction(context))
                StatusText = "Remote image sender trust could not be saved securely";
            AddAudit("TAPAL", "Remote image sender trust held", exception.GetType().Name);
            return;
        }
        remoteContentTrustedSenders.Add(sender);
        AddAudit("User", "Remote image sender trust saved", "Selected sender");
        if (await ReadCurrentRemoteContentSourceAsync(context, CancellationToken.None) is null)
        {
            HoldRemoteContentAction(context);
            return;
        }
        if (!IsCurrentRemoteContentAction(context)) return;
        NotifyRemoteMessageContentChanged();
        StatusText = "Reviewed remote images will load for this sender";
        await LoadSelectedRemoteMessageContentAsync(userInitiated: true,
            CancellationToken.None, expectedContext: context);
    }

    [RelayCommand]
    private Task RemoveSelectedRemoteContentTrustAsync() =>
        RunRemoteSenderTrustActionAsync(trust: false);

    private async Task RemoveSelectedRemoteContentTrustUnboundAsync()
    {
        if (!TryCaptureRemoteContentAction(out var context)) return;
        var sender = context.NormalizedSender;
        if (string.IsNullOrWhiteSpace(sender))
        {
            return;
        }
        if (await ReadCurrentRemoteContentSourceAsync(context, CancellationToken.None) is null)
        {
            HoldRemoteContentAction(context);
            return;
        }
        if (!IsCurrentRemoteContentAction(context)) return;

        try
        {
            await senderPreferenceService.RemoveRemoteContentSenderTrustAsync(sender, CancellationToken.None);
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception))
        {
            if (IsCurrentRemoteContentAction(context))
                StatusText = "Remote image sender trust could not be removed securely";
            AddAudit("TAPAL", "Remote image sender trust removal held", exception.GetType().Name);
            return;
        }
        remoteContentTrustedSenders.Remove(sender);
        AddAudit("User", "Remote image sender trust removed", "Selected sender");
        if (await ReadCurrentRemoteContentSourceAsync(context, CancellationToken.None) is null)
        {
            HoldRemoteContentAction(context);
            return;
        }
        if (!IsCurrentRemoteContentAction(context)) return;
        if (BlockRemoteContent)
        {
            foreach (var image in context.Detail.RemoteImages)
            {
                image.ResetBlocked();
            }
        }

        NotifyRemoteMessageContentChanged();
        var blocksAutomaticImages = BlockRemoteContent;
        var policyRevision = Volatile.Read(ref remoteContentPolicyRevision);
        _ = SetStatusText(blocksAutomaticImages
                ? "Automatic remote images stopped for this sender"
                : "Sender exception removed; the global setting still allows automatic images",
            _ => IsCurrentRemoteContentAction(context) &&
                policyRevision == Volatile.Read(ref remoteContentPolicyRevision) &&
                blocksAutomaticImages == BlockRemoteContent);
    }

    private async Task LoadSelectedRemoteMessageContentAsync(
        bool userInitiated,
        CancellationToken cancellationToken,
        Func<bool>? mayPublishHeadline = null,
        RemoteContentActionContext? expectedContext = null,
        MessageRowViewModel? expectedRow = null,
        MessageDetailViewModel? expectedDetail = null,
        long? onlyIfImageRequest = null)
    {
        if (!AllowsAppEffect(TapalAppEffect.ExternalMessageContent)) return;
        if (!userInitiated && expectedContext is null &&
            (expectedRow is null || expectedDetail is null)) return;
        if (mailContentActorHandoffUnavailable) return;
        if (mailContentRemoteImageFlights is null)
        {
            await LoadSelectedRemoteMessageContentUnboundAsync(
                userInitiated, cancellationToken, mayPublishHeadline,
                expectedContext, expectedRow, expectedDetail);
            return;
        }
        long request;
        if (onlyIfImageRequest is { } observed)
        {
            if (observed == long.MaxValue ||
                Interlocked.CompareExchange(ref remoteImageRequestRevision,
                    observed + 1, observed) != observed) return;
            request = observed + 1;
        }
        else
            request = Interlocked.Increment(ref remoteImageRequestRevision);
        RemoteContentActionContext context = default;
        FilesPageProducerStart start = default;
        Task? actualRemoteRetirement = null;
        // Capture the exact visible reader and register the actual producer
        // together on its actor. An older off-actor follow-up cannot admit a
        // flight for a newly selected message while waiting to be queued.
        _ = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (request != Volatile.Read(ref remoteImageRequestRevision) ||
                !TryCaptureRemoteContentAction(out var current) ||
                !current.Detail.HasRemoteImages ||
                (expectedContext is { } prior &&
                    !IsCurrentRemoteContentAction(prior)) ||
                (expectedRow is not null &&
                    !ReferenceEquals(current.Row, expectedRow)) ||
                (expectedDetail is not null &&
                    !SharesReviewedRemoteContent(current.Detail, expectedDetail))) return false;
            context = current;
            Volatile.Write(ref remoteImageIntentRevision, request);
            start = mailContentRemoteImageFlights.TryStartLatest(flight =>
            {
                actualRemoteRetirement = flight.Retirement.Task;
                if (!userInitiated)
                    Volatile.Write(ref remoteAutomaticImageOperation,
                        new AutomaticRemoteImageOperation(flight, context, request));
                return LoadSelectedRemoteMessageContentActorCoreAsync(
                    flight, context, request, userInitiated,
                    cancellationToken, mayPublishHeadline);
            });
            return true;
        }, cancellationToken);
        if (start.Producer is { } actualProducer)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo? first = null;
            try { await actualProducer; }
            catch (Exception error)
            { first ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error); }
            if (actualRemoteRetirement is { } retirement)
            {
                try { await retirement; }
                catch (Exception error)
                { first ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error); }
            }
            else first ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(
                new InvalidOperationException("The remote-image retirement receipt was not received."));
            first?.Throw();
        }
        else if (start.Admission == FilesPageProducerAdmission.CapacityHeld)
            await ReportRemoteAdmissionHoldAsync(context,
                () => request == Volatile.Read(ref remoteImageRequestRevision) &&
                    request == Volatile.Read(ref remoteImageIntentRevision),
                "Remote image loading is still settling. Review the current message before retrying.",
                resetImageLoading: true);
    }

    private async Task LoadSelectedRemoteMessageContentUnboundAsync(
        bool userInitiated,
        CancellationToken cancellationToken,
        Func<bool>? mayPublishHeadline = null,
        RemoteContentActionContext? expectedContext = null,
        MessageRowViewModel? expectedRow = null,
        MessageDetailViewModel? expectedDetail = null)
    {
        if (!TryCaptureRemoteContentAction(out var context) || !context.Detail.HasRemoteImages) return;
        if ((expectedContext is { } prior && !IsCurrentRemoteContentAction(prior)) ||
            (expectedRow is not null && !ReferenceEquals(context.Row, expectedRow)) ||
            (expectedDetail is not null &&
                !SharesReviewedRemoteContent(context.Detail, expectedDetail)))
            return;

        const int maximumMessageBytes = 20 * 1024 * 1024;
        using var loadBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        loadBudget.CancelAfter(TimeSpan.FromSeconds(20));
        var loadedBytes = context.Detail.RemoteImages
            .Where(image => image.HasImage)
            .Sum(image => image.LoadedBytes);
        var loadedCount = 0;
        foreach (var image in context.Detail.RemoteImages
                     .Where(candidate => candidate.CanRequestLoad && !candidate.HasImage).ToArray())
        {
            if (!IsCurrentRemoteContentAction(context)) return;
            if (loadBudget.IsCancellationRequested)
            {
                if (cancellationToken.IsCancellationRequested) return;
                if (await ReadCurrentRemoteContentSourceAsync(context, cancellationToken) is null)
                {
                    HoldRemoteContentAction(context, mayPublishHeadline: mayPublishHeadline);
                    return;
                }
                if (!IsCurrentRemoteContentAction(context)) return;
                image.SetUnavailable("Tapal stopped remote image loading after the 20-second message budget.");
                break;
            }

            byte[]? content = null;
            Bitmap? decoded = null;
            RemoteMessageDecodedBudget.Candidate? candidateCustody = null;
            var adopted = false;
            try
            {
                var current = await ReadCurrentRemoteContentSourceAsync(context, loadBudget.Token);
                if (current is null)
                {
                    HoldRemoteContentAction(context, image, mayPublishHeadline);
                    return;
                }
                if (!SafeHtmlRenderer.ExtractRemoteImages(current.HtmlBody).Contains(image.Source))
                {
                    HoldRemoteContentAction(context, image, mayPublishHeadline);
                    return;
                }
                if (!IsCurrentRemoteContentAction(context)) return;
                if (!image.CanRequestLoad || image.HasImage) continue;
                if (!userInitiated && BlockRemoteContent &&
                    !IsRemoteSenderTrustedForAutomaticImages(context.NormalizedSender))
                {
                    image.ResetBlocked();
                    return;
                }
                image.SetLoading();
                var result = await remoteMessageContentService.LoadImageAsync(image.Source, loadBudget.Token);
                content = result.Content;
                // A content/row change during the network await must drop the
                // fetched bytes before any bitmap or failure status is shown.
                var after = await ReadCurrentRemoteContentSourceAsync(context, loadBudget.Token);
                if (after is null || !SafeHtmlRenderer.ExtractRemoteImages(after.HtmlBody).Contains(image.Source))
                {
                    HoldRemoteContentAction(context, image, mayPublishHeadline);
                    return;
                }
                if (!IsCurrentRemoteContentAction(context)) return;
                if (!userInitiated && BlockRemoteContent &&
                    !IsRemoteSenderTrustedForAutomaticImages(context.NormalizedSender))
                {
                    image.ResetBlocked();
                    return;
                }

                if (result.Outcome != RemoteImageLoadOutcome.Loaded || content is null)
                {
                    image.SetUnavailable(result.Detail);
                    continue;
                }

                if (loadedBytes + content.Length > maximumMessageBytes)
                {
                    image.SetUnavailable("The message reached Tapal's 20 MB remote-image preview budget.");
                    continue;
                }

                decoded = BoundedImagePreview.TryDecode(content);
                if (!IsCurrentRemoteContentAction(context)) return;
                if (!userInitiated && BlockRemoteContent &&
                    !IsRemoteSenderTrustedForAutomaticImages(context.NormalizedSender))
                {
                    image.ResetBlocked();
                    return;
                }
                if (decoded is null)
                {
                    image.SetUnavailable(
                        "The reviewed remote image could not be decoded within Tapal's bounded preview.");
                    continue;
                }
                bool CanAdopt() => IsCurrentRemoteContentAction(context) &&
                    (userInitiated || !BlockRemoteContent ||
                     IsRemoteSenderTrustedForAutomaticImages(context.NormalizedSender));
                var accepted = image.TryAdoptLoaded(decoded, content.Length, result.Detail,
                    CanAdopt, () => adopted = true, out var budgetRefused,
                    out candidateCustody);
                if (budgetRefused)
                {
                    if (!IsCurrentRemoteContentAction(context)) return;
                    if (!userInitiated && BlockRemoteContent &&
                        !IsRemoteSenderTrustedForAutomaticImages(context.NormalizedSender))
                    {
                        image.ResetBlocked();
                        return;
                    }
                    if (!image.IsLoading || image.HasImage) return;
                    image.SetUnavailable(
                        "Tapal's 32 MiB decoded remote-image display budget is full.");
                    continue;
                }
                if (!accepted) return;
                loadedBytes += content.Length;
                loadedCount++;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (!IsCurrentRemoteContentAction(context)) return;
                if (await ReadCurrentRemoteContentSourceAsync(context, cancellationToken) is null)
                {
                    HoldRemoteContentAction(context, image, mayPublishHeadline);
                    return;
                }
                if (!IsCurrentRemoteContentAction(context)) return;
                image.SetUnavailable("Tapal stopped remote image loading after the 20-second message budget.");
                break;
            }
            catch (OperationCanceledException)
            {
                if (!IsCurrentRemoteContentAction(context)) return;
                if (await ReadCurrentRemoteContentSourceAsync(context, CancellationToken.None) is null)
                {
                    HoldRemoteContentAction(context, image, mayPublishHeadline);
                    return;
                }
                if (!IsCurrentRemoteContentAction(context)) return;
                image.SetUnavailable("Remote image loading was canceled because the selected message changed.");
                return;
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or InvalidOperationException or NotSupportedException)
            {
                if (IsCurrentRemoteContentAction(context))
                    image.SetUnavailable("The downloaded raster image could not be decoded safely.");
            }
            finally
            {
                try
                {
                    if (!adopted)
                    {
                        if (candidateCustody is not null)
                            candidateCustody.Dispose();
                        else
                            decoded?.Dispose();
                    }
                }
                finally
                {
                    if (content is not null)
                        CryptographicOperations.ZeroMemory(content);
                }
            }
        }

        if (!IsCurrentRemoteContentAction(context)) return;
        if (await ReadCurrentRemoteContentSourceAsync(context, cancellationToken) is null)
        {
            HoldRemoteContentAction(context, mayPublishHeadline: mayPublishHeadline);
            return;
        }
        if (!IsCurrentRemoteContentAction(context)) return;
        NotifyRemoteMessageContentChanged();
        var headline = loadedCount > 0
            ? $"Loaded {loadedCount.ToString(CultureInfo.InvariantCulture)} reviewed remote image(s)"
            : "No remote images were loaded; blocked and failed items remain visible";
        if (mayPublishHeadline is null) StatusText = headline;
        else if (mayPublishHeadline())
            _ = SetStatusText(headline, _ => IsCurrentRemoteContentAction(context) &&
                mayPublishHeadline());
        AddAudit(
            userInitiated ? "User" : "TAPAL",
            userInitiated ? "Remote images loaded once" : "Trusted remote images loaded",
            $"{loadedCount.ToString(CultureInfo.InvariantCulture)} image(s)");
    }

    private void NotifyRemoteMessageContentChanged()
    {
        _ = TryNotifyRemoteMessageContentChanged(() => true);
    }

    private bool TryNotifyRemoteMessageContentChanged(Func<bool> stillOwns)
    {
        string[] names =
        [
            nameof(HasRemoteMessageContent),
            nameof(IsSelectedSenderRemoteContentTrusted),
            nameof(CanLoadRemoteMessageContent),
            nameof(CanTrustSelectedRemoteContentSender),
            nameof(CanRemoveSelectedRemoteContentTrust),
            nameof(RemoteMessageContentCountLabel),
            nameof(RemoteMessageContentStatus),
            nameof(RemoteContentTrustedSenderSettingsStatus)
        ];
        foreach (var name in names)
        {
            if (!stillOwns()) return false;
            OnPropertyChanged(name);
            if (!stillOwns()) return false;
        }
        return true;
    }

    private static void DisposeRemoteImages(MessageDetailViewModel detail)
    {
        foreach (var image in detail.RemoteImages)
        {
            image.Dispose();
        }
    }

}
