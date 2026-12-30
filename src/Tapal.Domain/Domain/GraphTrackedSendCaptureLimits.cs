// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Core.Domain;

// Logical retained wire/text credit, not a bound on CLR/native/transport heap.
// The tracked adapter uses these same bounds before creating derived identity
// text or admitting its original transport request.
public static class GraphTrackedSendCaptureLimits
{
    public const int MaximumResponseWireBytes = 8 * 1024 * 1024;
    public const int MaximumImmutableIdCharacters = 4096;
    public const int MaximumEscapedBaseUriCharacters = 32768;
    public const int MaximumDerivedUriCharacters = MaximumEscapedBaseUriCharacters +
        9 * MaximumImmutableIdCharacters + 64;
    public const long AdditionalPhaseCreditBytes = 6L * MaximumResponseWireBytes +
        3L * sizeof(char) * MaximumDerivedUriCharacters;
}
