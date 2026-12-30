// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System;

namespace Tapal.Core.Contracts;

/// <summary>Selected current-mail actions. This data is neither approval nor an effect receipt.</summary>
[Flags]
public enum MailSubscriptionCurrentActions
{
    None = 0,
    MarkRead = 1,
    Move = 2,
    MarkReadAndMove = MarkRead | Move
}
