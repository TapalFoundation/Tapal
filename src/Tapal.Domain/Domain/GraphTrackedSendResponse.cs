// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Core.Domain;

// This denotes the actual send-existing-ID202 response only. It does not prove
// delivery, a Sent message, its internet Message-ID, or reply-watch activation.
public sealed record GraphTrackedSendResponse(DateTimeOffset AcceptedAtUtc);
