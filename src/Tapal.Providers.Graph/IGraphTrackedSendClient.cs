// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.Providers.Graph;

// Explicit tracked route only. Ordinary Mail.Send-only accounts keep their
// existing sendMail method; a client without this port cannot drop tracking.
public interface IGraphTrackedSendClient
{
    Task<GraphDraftCreateResponse> CreateTrackedDraftAsync(GraphAccountSettings settings, string accessToken,
        GraphDraftRequest request, ClaimedGraphDraftCapture originalCapture, CancellationToken cancellationToken);
    Task<GraphTrackedSendResponse> SendTrackedDraftAsync(GraphAccountSettings settings, string accessToken,
        string immutableId, ClaimedGraphSendCapture originalCapture, CancellationToken cancellationToken);
}
