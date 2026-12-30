// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;

namespace Tapal.Core.Mail;

// Strict historical mail-wire text admission only; this grants no live authority.
public static class MailWireTextInput
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static bool Valid(string? value, int maximumUtf8Bytes, bool allowEmpty = false)
    {
        if (value is null || (!allowEmpty && string.IsNullOrWhiteSpace(value)) ||
            value.Any(char.IsControl)) return false;
        try { return Utf8.GetByteCount(value) <= maximumUtf8Bytes; }
        catch (EncoderFallbackException) { return false; }
    }
}
