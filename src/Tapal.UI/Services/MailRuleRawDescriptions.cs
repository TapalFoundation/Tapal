// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.App.Services;

// Product rule descriptions retain exact raw ordering/scope. Portable copies
// never reconstruct a live issuer, writer, retry arm or publication permission.
internal static class MailRuleRawDescriptions
{
    internal static MailRuleDefinition Copy(MailRuleDefinition rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (rule.MatchFolderIds is not { } source) return rule with { };
        var count = source.Count;
        if (count is < 0 or > MailRuleService.MaximumFolderScopeCount)
            throw new InvalidDataException("The raw rule folder description exceeds its supported count.");
        var values = new string[count];
        for (var index = 0; index < count; index++) values[index] = source[index];
        if (source.Count != count) throw new InvalidDataException("The raw rule folder description changed during capture.");
        return rule with { MatchFolderIds = Array.AsReadOnly(values) };
    }

    internal static bool SameRawFields(MailRuleDefinition left, MailRuleDefinition right) =>
        left.Id == right.Id && left.Name == right.Name && left.Order == right.Order &&
        left.IsEnabled == right.IsEnabled && left.MatchField == right.MatchField &&
        left.FutureListRoutingScope == right.FutureListRoutingScope &&
        left.Pattern == right.Pattern && left.ActionKind == right.ActionKind &&
        left.TargetId == right.TargetId && left.TargetName == right.TargetName &&
        left.TargetProviderPath == right.TargetProviderPath &&
        left.TargetAccountId == right.TargetAccountId && left.StopProcessing == right.StopProcessing &&
        left.MatchAccountId == right.MatchAccountId &&
        left.ThunderbirdImportRunFingerprint == right.ThunderbirdImportRunFingerprint &&
        (left.MatchFolderIds is null ? right.MatchFolderIds is null :
            right.MatchFolderIds is not null && left.MatchFolderIds.SequenceEqual(right.MatchFolderIds, StringComparer.Ordinal));

    internal static bool SameExact(MailRuleDefinition left, MailRuleDefinition right) =>
        SameRawFields(left, right) &&
        left.ThunderbirdImportCreationToken == right.ThunderbirdImportCreationToken &&
        left.ThunderbirdImportCustody == right.ThunderbirdImportCustody;
}
