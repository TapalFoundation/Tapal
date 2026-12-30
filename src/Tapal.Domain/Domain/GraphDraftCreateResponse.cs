// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Core.Domain;

// The exact narrow parsed response is retained before validation or transport
// retirement. A nullable/oversized Id is evidence, never a usable identity.
// No expanded message, recipient, body or attachment fields are allocated.
public sealed record GraphDraftCreateResponse(string? Id, bool? IsDraft);
