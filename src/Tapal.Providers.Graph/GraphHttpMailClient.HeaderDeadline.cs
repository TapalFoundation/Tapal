using System.Runtime.ExceptionServices;
using Tapal.Core.Providers;
using Tapal.Providers.Shared;

namespace Tapal.Providers.Graph;

public sealed partial class GraphHttpMailClient
{
    // ResponseHeadersRead returns before the bounded body reader starts. Give
    // that separate transport phase a finite deadline without changing the
    // caller's cancellation token or its route-specific body deadline.
    private async Task<HttpResponseMessage> SendGraphHeadersWithDeadlineAsync(
        HttpRequestMessage request, TimeSpan headerDeadline, CancellationToken cancellationToken,
        IGraphResponseObservation? observation = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(headerDeadline);
        HttpResponseMessage? response = null;
        try
        {
            var admission = SendAdmittedHeadersAsync(request, deadline.Token, observation);
            if (observation is GraphTrackedSentExchange read) read.AdmissionTask = admission;
            response = await admission;
            deadline.Token.ThrowIfCancellationRequested();
            if (custodyMode == GraphTransportCustodyMode.AppOwnedFactory && request.RequestUri is not null)
            {
                var originDecision = GraphOriginCustodyPolicy.ValidateResponseOrigin(
                    request.RequestUri,
                    (int)response.StatusCode,
                    response.RequestMessage?.RequestUri ?? response.Headers.Location,
                    custodyMode);
                if (!originDecision.Admitted)
                    throw new InvalidOperationException(originDecision.GuaranteeNotice);
            }
            if (observation is GraphTrackedSentExchange returned) returned.HeaderReturned = true;
            return response;
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            var timeout = new TimeoutException(deadline.IsCancellationRequested
                ? "Microsoft Graph response headers exceeded their read deadline."
                : "Microsoft Graph header transport timed out or canceled without caller cancellation.", error);
            observation?.RecordEffectiveFailure(timeout);
            Retire(response, observation, timeout);
            if (observation is GraphTrackedSentExchange read) read.RecordHeaderFailureScopeReturned();
            throw timeout;
        }
        catch (Exception error)
        {
            observation?.RecordEffectiveFailure(error);
            Retire(response, observation, error);
            if (observation is GraphTrackedSentExchange read) read.RecordHeaderFailureScopeReturned();
            throw;
        }

        static void Retire(HttpResponseMessage? actual, IGraphResponseObservation? observation, Exception first)
        {
            try { actual?.Dispose(); }
            catch (Exception cleanup)
            {
                if (observation is null) throw;
                observation.RecordRetirementFailure(cleanup);
                ExceptionDispatchInfo.Capture(first).Throw();
            }
        }
    }
}
