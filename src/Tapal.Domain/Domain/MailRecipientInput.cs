// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Core.Domain;

// The original composer delimiter, bounds and mailbox validator, shared by its
// defaults editor and actual draft capture. This is a pure Mail policy.
public static class MailRecipientInput
{
    public static bool AdmitField(string? input, ref int characters, ref int count)
    {
        if (input is null || input.Length > DraftRequestCapture.MaximumTextCharacters - characters)
            return false;
        characters += input.Length;
        var start = 0;
        for (var index = 0; index <= input.Length; index++)
        {
            if (index < input.Length && input[index] is not (',' or ';' or '\r' or '\n')) continue;
            var address = input.AsSpan(start, index - start).Trim();
            start = index + 1;
            if (address.IsEmpty) continue;
            if (address.Length > DraftRequestCapture.MaximumReferenceCharacters ||
                count >= DraftRequestCapture.MaximumRecipients) return false;
            count++;
        }
        return true;
    }

    // Recipient callers must first admit the complete To/Cc/Bcc cohort using
    // AdmitField. Only the pre-existing alias editor retains its independent
    // historical splitting policy; new defaults callers never bypass admission.
    public static IReadOnlyList<string> Split(string input)
    {
        var result = new List<string>();
        var start = 0;
        for (var index = 0; index <= input.Length; index++)
        {
            if (index < input.Length && input[index] is not (',' or ';' or '\r' or '\n')) continue;
            var address = input.AsSpan(start, index - start).Trim();
            start = index + 1;
            if (!address.IsEmpty) result.Add(address.ToString());
        }
        return result;
    }

    public static bool IsValid(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.IndexOf('@', StringComparison.Ordinal) <= 0)
            return false;
        try
        {
            var address = new System.Net.Mail.MailAddress(value);
            var atIndex = address.Address.IndexOf('@', StringComparison.Ordinal);
            return atIndex > 0 && atIndex < address.Address.Length - 1 &&
                !address.Address.Any(char.IsWhiteSpace);
        }
        catch (FormatException) { return false; }
    }

    public static bool AreValidDefaults(string? cc, string? bcc)
    {
        var characters = 0; var count = 0;
        return AdmitField(cc, ref characters, ref count) &&
            AdmitField(bcc, ref characters, ref count) &&
            Split(cc!).All(IsValid) && Split(bcc!).All(IsValid);
    }

    public static bool IsValidDefaultsEntry(MailIdentityRecipientDefaults item)
    {
        static bool Canonical(string value) => Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty && id.ToString("N") == value;
        return item.SchemaVersion == 1 && Canonical(item.AccountIncarnationId) &&
            Canonical(item.IdentityIncarnationId) && Canonical(item.Revision) &&
            !string.IsNullOrWhiteSpace(item.IdentityId) && item.IdentityId.Length <= DraftRequestCapture.MaximumReferenceCharacters &&
            !item.IdentityId.Any(char.IsControl) && IsValid(item.EmailAddress) && AreValidDefaults(item.Cc, item.Bcc);
    }

    public static IReadOnlyList<string> NormalizeAliases(IEnumerable<string> aliases, string primaryAddress)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(primaryAddress))
        {
            seen.Add(primaryAddress.Trim());
        }

        var result = new List<string>();
        foreach (var alias in aliases.Select(alias => alias.Trim()).Where(alias => alias.Length > 0))
        {
            if (!alias.Contains('@', StringComparison.Ordinal) || !seen.Add(alias))
            {
                continue;
            }

            result.Add(alias);
        }

        return result;
    }

}
