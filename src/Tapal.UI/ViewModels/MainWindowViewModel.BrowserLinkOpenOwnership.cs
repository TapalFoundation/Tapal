using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Core.Mail;
using Tapal.Mime;
using Tapal.Platform;
using Tapal.Providers.Graph;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // The OS handoff and the later mailbox presentation are different facts.
    // These bounded, in-memory receipts survive a changed selection or a
    // failed UI callback; they do not claim that a website loaded successfully.
    private enum BrowserLinkOpenEffectKind
    {
        StartedUnconfirmed,
        AcceptedByOperatingSystem,
        RefusedByOperatingSystem,
        UnknownAfterFault
    }

    private sealed record BrowserLinkOpenEffectReceipt(
        long Attempt, string AccountId, string MessageId,
        string MessageIncarnation, string OriginalSubject,
        string DestinationHost, BrowserLinkOpenEffectKind Kind,
        DateTimeOffset ObservedAtUtc);

    private sealed record BrowserLinkOpenAdmission(
        MailReaderAdmissionWitness ReaderAdmission,
        VerifiedMailReaderReceipt Reader,
        MessageDetailViewModel Detail,
        SafeMessageLink Link,
        long LinkSetterRevision,
        long LinkStorageRevision,
        long StatusAssignmentVersion);

    private readonly object browserLinkOpenEffectGate = new();
    private const int MaximumUnacknowledgedBrowserLinkOutcomes = 32;
    private readonly List<BrowserLinkOpenEffectReceipt> browserLinkOpenEffects = [];
    private long browserLinkOpenNextAttempt;
    private long browserLinkOpenOutcomeRevision;
    private int browserLinkOpenOutcomeNotificationHeld;
    private int browserLinkOpenOutcomeNotificationDepth;
    private int browserLinkOpenActive;

    private bool HasBrowserLinkOpenEffectCapacity
    {
        get
        {
            lock (browserLinkOpenEffectGate)
                return browserLinkOpenEffects.Count <
                    MaximumUnacknowledgedBrowserLinkOutcomes;
        }
    }

    public bool HasUnacknowledgedBrowserLinkOpenOutcomes
    {
        get
        {
            lock (browserLinkOpenEffectGate)
                return browserLinkOpenEffects.Count != 0;
        }
    }

    public string BrowserLinkOpenOutcomeSummary
    {
        get
        {
            lock (browserLinkOpenEffectGate)
            {
                if (browserLinkOpenEffects.Count == 0)
                    return "No browser link handoff result needs acknowledgment.";
                var first = browserLinkOpenEffects[0];
                var subject = first.OriginalSubject;
                var outcome = first.Kind switch
                {
                    BrowserLinkOpenEffectKind.StartedUnconfirmed =>
                        "Operating-system handoff started; its result is still unknown",
                    BrowserLinkOpenEffectKind.AcceptedByOperatingSystem =>
                        "The operating system accepted the browser request; the site outcome is unknown",
                    BrowserLinkOpenEffectKind.RefusedByOperatingSystem =>
                        "The operating system did not open the browser request",
                    _ => "The operating-system handoff outcome is unknown"
                };
                return $"Oldest: {outcome} for {first.DestinationHost}, from message “{subject}” " +
                    $"at {first.ObservedAtUtc.ToLocalTime():g}. " +
                    $"{browserLinkOpenEffects.Count} result(s) awaiting acknowledgment.";
            }
        }
    }

    private static string CompactBrowserOutcomeSubject(string subject)
    {
        var bounded = subject.Length <= 256 ? subject : subject[..256];
        var normalized = string.Join(" ", bounded.Split(
            ['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(normalized)) return "no subject";
        return normalized.Length <= 80 ? normalized : normalized[..80] + "…";
    }

    private bool CanAcknowledgeBrowserLinkOpenOutcome()
    {
        if (disposed || statusPresentationActor is { IsCurrentActor: false } ||
            Volatile.Read(ref browserLinkOpenOutcomeNotificationHeld) != 0 ||
            !CanPublishBrowserLinkOpenResult())
            return false;
        lock (browserLinkOpenEffectGate)
            return browserLinkOpenEffects.Count != 0 &&
                browserLinkOpenEffects[0].Kind !=
                    BrowserLinkOpenEffectKind.StartedUnconfirmed;
    }

    private BrowserLinkOpenAdmission? CaptureBrowserLinkOpenAdmission()
    {
        if (!AllowsAppEffect(TapalAppEffect.ExternalMessageContent) || disposed || statusPresentationActor is { IsCurrentActor: false } ||
            Volatile.Read(ref messageLinkReviewProjectionHeld) != 0 ||
            Volatile.Read(ref browserLinkOpenOutcomeNotificationHeld) != 0 ||
            Volatile.Read(ref browserLinkOpenOutcomeNotificationDepth) != 0 ||
            Volatile.Read(ref browserLinkOpenActive) != 0 ||
            !HasBrowserLinkOpenEffectCapacity ||
            SelectedMessageLink is not { CanOpen: true } link ||
            CaptureCurrentVerifiedMailReader() is not
                { Completion.Kind: MailReaderCompletionKind.VerifiedContent } reader ||
            !ReferenceEquals(reader.Completion.VerifiedDetail, SelectedMessageDetail))
            return null;
        var admission = new BrowserLinkOpenAdmission(
            CaptureMailReaderAdmissionWitness(), reader, SelectedMessageDetail,
            link, selectedMessageLinkSetterRevision,
            selectedMessageLinkStorageRevision,
            Interlocked.Read(ref forwardStatusAssignmentVersion));
        return OwnsBrowserLinkOpenAdmission(admission) ? admission : null;
    }

    private bool OwnsBrowserLinkOpenAdmission(BrowserLinkOpenAdmission admission) =>
        AllowsAppEffect(TapalAppEffect.ExternalMessageContent) &&
        Volatile.Read(ref messageLinkReviewProjectionHeld) == 0 &&
        Volatile.Read(ref browserLinkOpenOutcomeNotificationHeld) == 0 &&
        OwnsMailReaderAdmissionWitness(admission.ReaderAdmission) &&
        ReferenceEquals(CaptureCurrentVerifiedMailReader(), admission.Reader) &&
        ReferenceEquals(SelectedMessageDetail, admission.Detail) &&
        ReferenceEquals(admission.Reader.Completion.VerifiedDetail, admission.Detail) &&
        admission.LinkSetterRevision == selectedMessageLinkSetterRevision &&
        admission.LinkStorageRevision == selectedMessageLinkStorageRevision &&
        ReferenceEquals(SelectedMessageLink, admission.Link);

    private bool RecordBrowserLinkOpenEffect(
        long attempt, BrowserLinkOpenAdmission admission, string host,
        BrowserLinkOpenEffectKind kind)
    {
        var receipt = new BrowserLinkOpenEffectReceipt(
            attempt, admission.ReaderAdmission.RowAccountId ?? string.Empty,
            admission.ReaderAdmission.RowMessageId ?? string.Empty,
            admission.ReaderAdmission.RowLocalIncarnationToken ?? string.Empty,
            CompactBrowserOutcomeSubject(admission.Detail.Subject),
            host, kind, DateTimeOffset.UtcNow);
        lock (browserLinkOpenEffectGate)
        {
            var prior = browserLinkOpenEffects.FindIndex(item => item.Attempt == attempt);
            if (prior >= 0) browserLinkOpenEffects[prior] = receipt;
            else
            {
                if (browserLinkOpenEffects.Count >=
                    MaximumUnacknowledgedBrowserLinkOutcomes) return false;
                browserLinkOpenEffects.Add(receipt);
            }
            browserLinkOpenOutcomeRevision++;
            Volatile.Write(ref browserLinkOpenOutcomeNotificationHeld, 1);
            return true;
        }
    }

    private bool CanPublishBrowserLinkOpenResult()
    {
        lock (mailContentRefreshPublicationGate)
            return !mailContentRefreshPublicationClosed &&
                !Volatile.Read(ref disposed);
    }

    // Retry is a presentation-only action. It never calls the platform
    // service or retries the URL, including for an uncertain OS outcome.
    [RelayCommand]
    private void RefreshBrowserLinkOpenOutcomes() =>
        _ = TryPresentBrowserLinkOpenOutcomes();

    [RelayCommand(CanExecute = nameof(CanAcknowledgeBrowserLinkOpenOutcome))]
    private void AcknowledgeBrowserLinkOpenOutcome()
    {
        // CanExecute may legitimately appear enabled while its own change
        // notification is being delivered. An observer cannot consume a
        // second result as if it were another user acknowledgment.
        if (Volatile.Read(ref browserLinkOpenOutcomeNotificationDepth) != 0 ||
            !CanAcknowledgeBrowserLinkOpenOutcome()) return;
        lock (browserLinkOpenEffectGate)
        {
            if (browserLinkOpenEffects.Count == 0 ||
                browserLinkOpenEffects[0].Kind ==
                    BrowserLinkOpenEffectKind.StartedUnconfirmed) return;
            // An explicit user acknowledgment is the only normal eviction.
            // Unknown or refused outcomes are never silently discarded.
            browserLinkOpenEffects.RemoveAt(0);
            browserLinkOpenOutcomeRevision++;
            Volatile.Write(ref browserLinkOpenOutcomeNotificationHeld, 1);
        }
        _ = TryPresentBrowserLinkOpenOutcomes();
    }

    private bool TryPresentBrowserLinkOpenOutcomes()
    {
        if (statusPresentationActor is { IsCurrentActor: false } ||
            !CanPublishBrowserLinkOpenResult() ||
            Interlocked.CompareExchange(
                ref browserLinkOpenOutcomeNotificationDepth, 1, 0) != 0)
            return false;
        try
        {
            Volatile.Write(ref browserLinkOpenOutcomeNotificationHeld, 1);
            long revision;
            lock (browserLinkOpenEffectGate)
                revision = browserLinkOpenOutcomeRevision;
            var failed = false;
            void Notify(Action callback)
            {
                if (!CanPublishBrowserLinkOpenResult())
                {
                    failed = true;
                    return;
                }
                try { callback(); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    failed = true;
                    Debug.WriteLine($"Browser outcome presentation held: {error.GetType().Name}");
                }
            }
            Notify(() => OnPropertyChanged(nameof(HasUnacknowledgedBrowserLinkOpenOutcomes)));
            Notify(() => OnPropertyChanged(nameof(BrowserLinkOpenOutcomeSummary)));
            if (failed || !CanPublishBrowserLinkOpenResult()) return false;
            lock (browserLinkOpenEffectGate)
            {
                if (browserLinkOpenOutcomeRevision != revision) return false;
                Volatile.Write(ref browserLinkOpenOutcomeNotificationHeld, 0);
            }
            Notify(AcknowledgeBrowserLinkOpenOutcomeCommand.NotifyCanExecuteChanged);
            Notify(OpenReviewedMessageLinkCommand.NotifyCanExecuteChanged);
            if (failed || !CanPublishBrowserLinkOpenResult())
            {
                Volatile.Write(ref browserLinkOpenOutcomeNotificationHeld, 1);
                return false;
            }
            lock (browserLinkOpenEffectGate)
            {
                if (browserLinkOpenOutcomeRevision == revision) return true;
            }
            Volatile.Write(ref browserLinkOpenOutcomeNotificationHeld, 1);
            return false;
        }
        finally
        {
            Volatile.Write(ref browserLinkOpenOutcomeNotificationDepth, 0);
        }
    }

    private async Task OpenReviewedLinkOwnedAsync()
    {
        var admission = CaptureBrowserLinkOpenAdmission();
        if (admission is null ||
            Interlocked.CompareExchange(ref browserLinkOpenActive, 1, 0) != 0)
            return;
        try
        {
            // Publish the busy state before starting the local read or OS
            // handoff. A callback-induced Open during this transition is
            // rejected by the exact active/notification-depth gates.
            if (!TryPresentBrowserLinkOpenOutcomes() ||
                !OwnsBrowserLinkOpenAdmission(admission)) return;
            var start = browserLinkOpenProducers.TryStartLatest(
                flight => RunBrowserLinkOpenAsync(admission, flight));
            if (start.Admission != FilesPageProducerAdmission.Accepted ||
                start.Producer is null)
                return;
            await start.Producer.ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref browserLinkOpenActive, 0);
            try
            {
                _ = await PublishMailContentRefreshProjectionAsync(
                    TryPresentBrowserLinkOpenOutcomes,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Browser link eligibility recovery held: {error.GetType().Name}");
            }
        }
    }

    private async Task RunBrowserLinkOpenAsync(
        BrowserLinkOpenAdmission admission, FilesPageProducerCoordinator.Flight flight)
    {
        if (!flight.IsCurrent) return;
        var row = admission.ReaderAdmission.Row;
        if (row is null ||
            string.IsNullOrWhiteSpace(admission.ReaderAdmission.RowLocalIncarnationToken))
            return;
        Tapal.Core.Domain.MailMessage? message;
        try
        {
            message = await queryService.ReadMessageAsync(
                admission.ReaderAdmission.RowMessageId!, flight.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (flight.Token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Reviewed link read held: {error.GetType().Name}");
            await ReportBrowserLinkOpenHoldAsync(admission, flight,
                "The original message could not be confirmed. No browser request was made.")
                .ConfigureAwait(false);
            return;
        }
        if (!flight.IsCurrent || message is null || !message.HasUsableProjection ||
            !string.Equals(message.Summary.AccountId,
                admission.ReaderAdmission.RowAccountId, StringComparison.Ordinal) ||
            !string.Equals(message.Summary.Id,
                admission.ReaderAdmission.RowMessageId, StringComparison.Ordinal) ||
            !string.Equals(message.Summary.LocalIncarnationToken,
                admission.ReaderAdmission.RowLocalIncarnationToken,
                StringComparison.Ordinal) ||
            !string.Equals(message.Summary.From,
                admission.Detail.From, StringComparison.Ordinal))
        {
            await ReportBrowserLinkOpenHoldAsync(admission, flight,
                "The original message changed. No browser request was made.")
                .ConfigureAwait(false);
            return;
        }

        SafeMessageLink reviewed;
        try
        {
            if (!SafeHtmlRenderer.ExtractLinks(message.HtmlBody,
                    message.PlainTextBody, message.Summary.From)
                .Contains(admission.Link))
            {
                await ReportBrowserLinkOpenHoldAsync(admission, flight,
                    "This link could not be verified in the current message. No browser request was made.")
                    .ConfigureAwait(false);
                return;
            }
            reviewed = SafeHtmlRenderer.AnalyzeLink(
                admission.Link.Destination, admission.Link.DisplayText,
                message.Summary.From);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Reviewed link policy held: {error.GetType().Name}");
            await ReportBrowserLinkOpenHoldAsync(admission, flight,
                "The link safety review could not be confirmed. No browser request was made.")
                .ConfigureAwait(false);
            return;
        }
        if (!reviewed.CanOpen ||
            !Uri.TryCreate(reviewed.Destination, UriKind.Absolute,
                out var destination) ||
            (destination.Scheme != Uri.UriSchemeHttp &&
             destination.Scheme != Uri.UriSchemeHttps))
        {
            await ReportBrowserLinkOpenHoldAsync(admission, flight,
                "Message link blocked by destination safety policy")
                .ConfigureAwait(false);
            return;
        }

        Task<ExternalUriLaunchResult>? launch = null;
        long attempt = 0;
        try
        {
            // The actor turn is the logical effect-start boundary. A
            // queued A cannot be reinterpreted as a newer B reader/link.
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!flight.IsCurrent ||
                    !OwnsBrowserLinkOpenAdmission(admission)) return false;
                attempt = Interlocked.Increment(ref browserLinkOpenNextAttempt);
                if (!RecordBrowserLinkOpenEffect(attempt, admission,
                        reviewed.DestinationHost,
                        BrowserLinkOpenEffectKind.StartedUnconfirmed))
                    return false;
                try
                {
                    launch = platformServices.OpenExternalUriAsync(
                        destination, CancellationToken.None);
                    if (launch is null)
                        _ = RecordBrowserLinkOpenEffect(attempt, admission,
                            reviewed.DestinationHost,
                            BrowserLinkOpenEffectKind.UnknownAfterFault);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    _ = RecordBrowserLinkOpenEffect(attempt, admission,
                        reviewed.DestinationHost,
                        BrowserLinkOpenEffectKind.UnknownAfterFault);
                    Debug.WriteLine($"Reviewed link launch uncertain: {error.GetType().Name}");
                }
                return true;
            }, flight.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Reviewed link actor admission held: {error.GetType().Name}");
        }
        if (attempt == 0) return;
        if (launch is null)
        {
            await PublishBrowserLinkOpenResultAsync(admission,
                reviewed.DestinationHost,
                BrowserLinkOpenEffectKind.UnknownAfterFault).ConfigureAwait(false);
            return;
        }

        BrowserLinkOpenEffectKind kind;
        try
        {
            // Once admitted, cancellation of the mailbox view does not
            // rewrite an OS effect into a never-started action.
            var result = await launch.ConfigureAwait(false);
            kind = result.Succeeded
                ? BrowserLinkOpenEffectKind.AcceptedByOperatingSystem
                : BrowserLinkOpenEffectKind.RefusedByOperatingSystem;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            kind = BrowserLinkOpenEffectKind.UnknownAfterFault;
            Debug.WriteLine($"Reviewed link launch result uncertain: {error.GetType().Name}");
        }
        // This callback-free receipt is written before any later UI,
        // audit, selection or close callback can supersede presentation.
        _ = RecordBrowserLinkOpenEffect(attempt, admission,
            reviewed.DestinationHost, kind);
        // The producer task itself, including its accepted actor result,
        // remains joined by browserLinkOpenProducers.CloseAsync().
        await PublishBrowserLinkOpenResultAsync(
            admission, reviewed.DestinationHost, kind)
            .ConfigureAwait(false);
    }

    private async Task ReportBrowserLinkOpenHoldAsync(
        BrowserLinkOpenAdmission admission,
        FilesPageProducerCoordinator.Flight flight, string detail)
    {
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!flight.IsCurrent || !OwnsBrowserLinkOpenAdmission(admission))
                    return false;
                _ = SetStatusText(detail, version =>
                    version == admission.StatusAssignmentVersion + 1 &&
                    flight.IsCurrent && OwnsBrowserLinkOpenAdmission(admission));
                return true;
            }, flight.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Reviewed link hold presentation failed: {error.GetType().Name}");
        }
    }

    private async Task PublishBrowserLinkOpenResultAsync(
        BrowserLinkOpenAdmission admission, string host,
        BrowserLinkOpenEffectKind kind)
    {
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                // A queued result can be claimed after close has begun. Its
                // typed effect receipt remains, but AuditLog is a live VM
                // collection and must not be mutated after owner closure.
                if (!CanPublishBrowserLinkOpenResult()) return false;
                if (!TryPresentBrowserLinkOpenOutcomes()) return false;
                // The audit entry describes only the OS handoff and may be
                // added after the original message is no longer selected.
                AddAudit(kind == BrowserLinkOpenEffectKind.AcceptedByOperatingSystem
                        ? "User" : "TAPAL",
                    kind switch
                    {
                        BrowserLinkOpenEffectKind.AcceptedByOperatingSystem =>
                            "Reviewed message link handoff accepted",
                        BrowserLinkOpenEffectKind.RefusedByOperatingSystem =>
                            "Message link open refused",
                        _ => "Message link open outcome unknown"
                    }, host);
                if (OwnsBrowserLinkOpenAdmission(admission))
                {
                    var dispatchPlan = externalLinkPreferenceService.ResolveDispatchPlan(externalLinkPreferences);
                    var fallbackNote = dispatchPlan.FellBackToSystemDefault
                        ? " (system default browser used)"
                        : string.Empty;
                    var status = kind switch
                    {
                        BrowserLinkOpenEffectKind.AcceptedByOperatingSystem =>
                            $"The system accepted the request to open {host}{fallbackNote}; the site outcome is unknown",
                        BrowserLinkOpenEffectKind.RefusedByOperatingSystem =>
                            $"The operating system did not open {host}",
                        _ => "The operating-system handoff outcome is unknown"
                    };
                    _ = SetStatusText(status, version =>
                        version == admission.StatusAssignmentVersion + 1 &&
                        OwnsBrowserLinkOpenAdmission(admission));
                }
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
            if (kind == BrowserLinkOpenEffectKind.AcceptedByOperatingSystem)
            {
                await ApplyExternalLinkPostActionAfterOpenAsync(admission).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Keep the separately recorded effect truth if audit or status
            // subscribers fail. A later view may show the retained receipt.
            Debug.WriteLine($"Reviewed link result presentation held: {error.GetType().Name}");
        }
    }

    public EncryptedMailDisposition SelectedMessageEncryptedDisposition
    {
        get
        {
            var attachments = SelectedMessageDetail?.Attachments;
            if (attachments is null || attachments.Count == 0)
            {
                return EncryptedMailRoadmapDispositionPolicy.Classify(null, null);
            }

            var cryptoMime = attachments
                .Select(static a => a.ContentType)
                .FirstOrDefault(static ct => !string.IsNullOrWhiteSpace(ct) &&
                    EncryptedMailRoadmapDispositionPolicy.Classify(ct, null).ProtectionKind != EncryptedMailProtectionKind.None);
            var names = attachments.Select(static a => a.Name).Where(static n => !string.IsNullOrWhiteSpace(n));
            return EncryptedMailRoadmapDispositionPolicy.Classify(cryptoMime, names);
        }
    }

    internal bool IsSelectedMessageUnsupportedEncrypted =>
        SelectedMessageEncryptedDisposition.ProtectionKind != EncryptedMailProtectionKind.None ||
        SelectedMessageDetail?.Attachments.Any(static a =>
            IsUnsupportedCryptographicAttachment(a.Name, a.ContentType)) == true;

    private static bool IsUnsupportedCryptographicAttachment(string? name, string? contentType)
    {
        if (!string.IsNullOrWhiteSpace(contentType) &&
            (contentType.Equals("application/pkcs7-mime", StringComparison.OrdinalIgnoreCase) ||
             contentType.Equals("application/x-pkcs7-mime", StringComparison.OrdinalIgnoreCase) ||
             contentType.Equals("application/pkcs7-signature", StringComparison.OrdinalIgnoreCase) ||
             contentType.Equals("application/x-pkcs7-signature", StringComparison.OrdinalIgnoreCase) ||
             contentType.Equals("application/pgp-encrypted", StringComparison.OrdinalIgnoreCase) ||
             contentType.Equals("application/pgp-signature", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        return name.EndsWith(".p7m", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".p7s", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".pgp", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".gpg", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".asc", StringComparison.OrdinalIgnoreCase);
    }

    internal OpenInProviderFallbackDecision EvaluateSelectedMessageOpenInProviderFallback(bool userExplicitlyConfirmed)
    {
        var trustService = new TapalMessageTrustBandService();
        if (disposed || SelectedMessage is not { } row || SelectedAccount is not { } account || account.IsUnified)
        {
            return new(false, null, null, DisclosesUnsupportedLocalState: true,
                RefusalReason: "no_selected_account_message",
                DisclosureSummary: "Open in provider held: select a concrete account message first.");
        }

        var accountNode = Accounts.FirstOrDefault(a =>
            !a.IsUnified && string.Equals(a.Id, row.AccountId, StringComparison.Ordinal)) ?? account;
        var incarnationId = accountNode.AccountIncarnationId ?? string.Empty;
        var providerKind = Enum.TryParse<MailProviderKind>(accountNode.Provider, ignoreCase: true, out var parsed)
            ? parsed
            : MailProviderKind.ImapSmtp;

        var request = new OpenInProviderFallbackRequest(
            AccountId: row.AccountId,
            AccountIncarnationId: incarnationId,
            AccountEmail: string.IsNullOrWhiteSpace(accountNode.Address) ? accountNode.Name : accountNode.Address,
            ProviderKind: providerKind,
            MessageId: row.Id,
            MessageIncarnationToken: row.Summary.LocalIncarnationToken ?? string.Empty,
            ProviderMessageId: row.Summary.ProviderMessageId,
            IsUnsupportedEncryptedMail: IsSelectedMessageUnsupportedEncrypted,
            UserExplicitlyConfirmed: userExplicitlyConfirmed,
            ViewGeneration: mailWorkspaceSession.ViewGeneration);
        return trustService.EvaluateOpenInProviderFallback(request, request);
    }

    public TapalDavCapabilityStatus DavCapabilityStatus => davCapabilityPolicy.GetStatus();

    public TapalDavActionAdmission EvaluateDavCapabilityAction(
        string actionName,
        string? principalId)
    {
        var account = SelectedAccount is { IsUnified: false } a ? a : null;
        return davCapabilityPolicy.EvaluateAction(
            actionName,
            account?.Id,
            account?.AccountIncarnationId,
            principalId);
    }

    /// <summary>
    /// Full Graph "Open in provider" observation + confirmation binding (<c>L2736</c> / <c>CP-007</c>):
    /// couples <see cref="IGraphSelectedMessageWebRouteClient.ObserveSelectedMessageWebRouteAsync"/> on the
    /// trusted HTTP 200 no-redirect/no-cookie transport with exact-byte MIME packaging inspection and
    /// confirmation-time selection/principal equality checks.
    /// </summary>
    internal async Task<OpenInProviderFallbackDecision> ObserveAndEvaluateSelectedGraphOpenInProviderAsync(
        string accessToken,
        string tenantId,
        string principalObjectId,
        bool isPersonalConsumerAccount,
        bool userExplicitlyConfirmed,
        bool usesTrustedNoRedirectNoCookieTransport = true,
        IGraphSelectedMessageWebRouteClient? routeClientOverride = null,
        CancellationToken cancellationToken = default)
    {
        var trustService = new TapalMessageTrustBandService();
        if (disposed || SelectedMessage is not { } initialRow || SelectedAccount is not { } initialAccount ||
            initialAccount.IsUnified || SelectedMessageDetail is not { } detail)
        {
            return new(false, null, null, DisclosesUnsupportedLocalState: true,
                RefusalReason: "no_selected_account_message",
                DisclosureSummary: "Open in provider held: select a concrete Microsoft Graph message first.");
        }

        var routeClient = routeClientOverride ?? graphSelectedMessageWebRouteClient;
        if (routeClient is null || string.IsNullOrWhiteSpace(accessToken))
        {
            return new(false, null, null, DisclosesUnsupportedLocalState: true,
                RefusalReason: "graph_web_route_client_unavailable",
                DisclosureSummary: "Open in provider held: trusted Graph web-link transport or credential is unavailable.");
        }

        var initialNode = Accounts.FirstOrDefault(a =>
            !a.IsUnified && string.Equals(a.Id, initialRow.AccountId, StringComparison.Ordinal)) ?? initialAccount;
        var initialProviderMessageId = initialRow.Summary.ProviderMessageId ?? string.Empty;
        var initialViewGeneration = mailWorkspaceSession.ViewGeneration;

        var mimeReceipt = await ObserveSelectedMessageMimeSecurityAsync(detail, cancellationToken).ConfigureAwait(false);
        var packagingKind = mimeReceipt?.Observation switch
        {
            MimeBodySecurityObservation.DeclaredMultipartEncrypted => "RFC 3156 OpenPGP",
            MimeBodySecurityObservation.DeclaredSmimeEnvelopedData => "S/MIME EnvelopedData",
            MimeBodySecurityObservation.DeclaredSmimeAuthenticatedEnvelopedData => "S/MIME AuthEnvelopedData",
            _ => IsSelectedMessageUnsupportedEncrypted ? "Unsupported encrypted MIME" : string.Empty
        };
        var mimeEncrypted = !string.IsNullOrWhiteSpace(packagingKind);

        var observedRoute = !string.IsNullOrWhiteSpace(initialProviderMessageId)
            ? await routeClient.ObserveSelectedMessageWebRouteAsync(
                accessToken, initialProviderMessageId, cancellationToken).ConfigureAwait(false)
            : null;

        var routeEvidence = observedRoute is null
            ? null
            : new GraphObservedWebRouteEvidence(
                observedRoute.ProviderMessageId,
                observedRoute.WebLink,
                ObservedFromHttp200: true,
                UsesTrustedNoRedirectNoCookieTransport: usesTrustedNoRedirectNoCookieTransport);

        var initialRequest = new GraphOpenInProviderBindingRequest(
            AccountId: initialRow.AccountId,
            AccountIncarnationId: initialNode.AccountIncarnationId ?? string.Empty,
            AccountEmail: string.IsNullOrWhiteSpace(initialNode.Address) ? initialNode.Name : initialNode.Address,
            TenantId: tenantId,
            PrincipalObjectId: principalObjectId,
            IsPersonalConsumerAccount: isPersonalConsumerAccount,
            MessageId: initialRow.Id,
            MessageIncarnationToken: initialRow.Summary.LocalIncarnationToken ?? string.Empty,
            ProviderMessageId: initialProviderMessageId,
            IsUnsupportedEncryptedMimeObserved: mimeEncrypted,
            ObservedMimePackagingKind: packagingKind,
            ObservedWebRoute: routeEvidence,
            UserExplicitlyConfirmed: userExplicitlyConfirmed,
            ViewGeneration: initialViewGeneration);

        if (disposed || SelectedMessage is not { } currentRow || SelectedAccount is not { } currentAccount || currentAccount.IsUnified)
        {
            return new(false, null, null, DisclosesUnsupportedLocalState: true,
                RefusalReason: "graph_selection_or_principal_changed",
                DisclosureSummary: "Open in provider held: message selection cleared before confirmation.");
        }

        var currentNode = Accounts.FirstOrDefault(a =>
            !a.IsUnified && string.Equals(a.Id, currentRow.AccountId, StringComparison.Ordinal)) ?? currentAccount;

        var confirmationRequest = new GraphOpenInProviderBindingRequest(
            AccountId: currentRow.AccountId,
            AccountIncarnationId: currentNode.AccountIncarnationId ?? string.Empty,
            AccountEmail: string.IsNullOrWhiteSpace(currentNode.Address) ? currentNode.Name : currentNode.Address,
            TenantId: tenantId,
            PrincipalObjectId: principalObjectId,
            IsPersonalConsumerAccount: isPersonalConsumerAccount,
            MessageId: currentRow.Id,
            MessageIncarnationToken: currentRow.Summary.LocalIncarnationToken ?? string.Empty,
            ProviderMessageId: currentRow.Summary.ProviderMessageId ?? string.Empty,
            IsUnsupportedEncryptedMimeObserved: mimeEncrypted,
            ObservedMimePackagingKind: packagingKind,
            ObservedWebRoute: routeEvidence,
            UserExplicitlyConfirmed: userExplicitlyConfirmed,
            ViewGeneration: mailWorkspaceSession.ViewGeneration);

        return trustService.EvaluateObservedGraphOpenInProviderFallback(initialRequest, confirmationRequest);
    }
}
