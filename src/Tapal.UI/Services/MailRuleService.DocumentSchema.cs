// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed partial class MailRuleService
{
    private static readonly UTF8Encoding RuleDocumentUtf8 = new(false, true);
    private static bool IsSupportedFutureDefinitionShape(MailRuleDefinition rule) =>
        rule.MatchField != MailRuleMatchField.ExactFutureListId
            ? rule.FutureListRoutingScope is null
            : !string.IsNullOrWhiteSpace(rule.Name) &&
              MailFutureRoutingLedgerStorageFormat.IsSupportedReference(rule.Id, 8192) &&
              MailFutureRoutingLedgerStorageFormat.IsSupportedScope(rule.FutureListRoutingScope) &&
              rule.Pattern.Length == 0 && rule.ActionKind == MailRuleActionKind.MoveToFolder &&
              rule.TargetId is null && rule.TargetName is null && rule.TargetProviderPath is null &&
              rule.TargetAccountId is null && rule.MatchAccountId is null && rule.MatchFolderIds is null &&
              rule.ThunderbirdImportRunFingerprint is null && rule.ThunderbirdImportCreationToken is null &&
              !rule.ThunderbirdImportCustody;

    private static bool SameFutureOperationalDefinition(MailRuleDefinition left, MailRuleDefinition right) =>
        left.MatchField == MailRuleMatchField.ExactFutureListId && IsValidRule(left) && IsValidRule(right) &&
        left.Id == right.Id && left.FutureListRoutingScope == right.FutureListRoutingScope &&
        left.StopProcessing == right.StopProcessing;

    private static MailRuleDefinition PortableFutureIntent(MailRuleDefinition rule) =>
        rule.MatchField == MailRuleMatchField.ExactFutureListId ? rule with { IsEnabled = false } : rule;

    // The original BCL binder enforces duplicate assignments (including case
    // aliases/escaped names), unknown fields and the seven NEW required Scope
    // fields. This borrowed, allocation-free scan only preserves member presence
    // which typed null would otherwise lose in an old schema. It never creates
    // an envelope, validates crypto, normalizes a name or grants an issuer.
    private sealed class RuleDocumentRawSchema
    {
        private bool hasFutureMember;
        internal bool Supports(int version) => version >= 7 || !hasFutureMember;
        internal void Observe(ReadOnlyMemory<byte> actualJson)
        {
            if (actualJson.Length is <= 0 or > MaximumRulesFileBytes)
                throw new InvalidDataException("The rule document exceeds its bounded input. Preserve it unchanged.");
            var reader = new Utf8JsonReader(actualJson.Span, new JsonReaderOptions { MaxDepth = 64 });
            Span<char> name = stackalloc char[32];
            Span<char> valueScratch = stackalloc char[MailFutureRoutingLedgerStorageFormat.MaximumScopeReferenceCharacters];
            var utf8 = RuleDocumentUtf8;
            var pendingScope = false; var scopeDepth = -1; var scalarMaximum = 0;
            var hasNonNullFutureScope = false;
            var pendingRules = false; var rulesDepth = -1; var ruleDepth = -1;
            var rawRuleCount = 0; var requiredMask = 0; var pendingRequiredBit = 0;
            while (reader.Read())
            {
                if (pendingRequiredBit != 0)
                {
                    if (reader.TokenType != JsonTokenType.String)
                        throw new InvalidDataException("A required rule string is missing or unsupported. Preserve the file unchanged.");
                    requiredMask |= pendingRequiredBit; pendingRequiredBit = 0;
                }
                if (pendingRules)
                {
                    pendingRules = false;
                    if (reader.TokenType != JsonTokenType.StartArray)
                        throw new InvalidDataException("The rules document has no supported array.");
                    rulesDepth = reader.CurrentDepth;
                }
                else if (rulesDepth >= 0 && reader.CurrentDepth == rulesDepth + 1 &&
                    reader.TokenType is not (JsonTokenType.EndObject or JsonTokenType.EndArray or JsonTokenType.PropertyName))
                {
                    if (reader.TokenType != JsonTokenType.StartObject)
                        throw new InvalidDataException("The rules document contains a non-rule value.");
                    // A valid old rule needs at least {id:"",name:"",pattern:""}
                    // with quoted JSON names:32bytes. No legitimate old schema
                    // can contain more than inputLength/32 supported models.
                    if (++rawRuleCount > actualJson.Length / 32)
                        throw new InvalidDataException("The raw rule model count exceeds this actual input.");
                    ruleDepth = reader.CurrentDepth; requiredMask = 0;
                }
                if (ruleDepth >= 0 && reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == ruleDepth)
                {
                    if (requiredMask != 7) throw new InvalidDataException("The rules document omits required rule strings.");
                    ruleDepth = -1;
                }
                if (rulesDepth >= 0 && reader.TokenType == JsonTokenType.EndArray && reader.CurrentDepth == rulesDepth)
                    rulesDepth = -1;
                if (pendingScope)
                {
                    pendingScope = false;
                    hasNonNullFutureScope |= reader.TokenType != JsonTokenType.Null;
                    if (reader.TokenType == JsonTokenType.StartObject) scopeDepth = reader.CurrentDepth;
                }
                if (scopeDepth >= 0 && reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == scopeDepth)
                    scopeDepth = -1;
                if (scopeDepth >= 0 && reader.TokenType == JsonTokenType.String && reader.CurrentDepth == scopeDepth + 1)
                {
                    if (scalarMaximum == 0 || reader.ValueSpan.Length > 6 * scalarMaximum)
                        throw new InvalidDataException("The future-list scope exceeds its supported scalar bound.");
                    int length;
                    try { length = reader.ValueIsEscaped ? reader.CopyString(valueScratch) : utf8.GetCharCount(reader.ValueSpan); }
                    catch (ArgumentException error) { throw new InvalidDataException("The future-list scope has an unsupported scalar.", error); }
                    catch (InvalidOperationException error) { throw new InvalidDataException("The future-list scope contains malformed text.", error); }
                    if (length > scalarMaximum) throw new InvalidDataException("The future-list scope scalar is too long.");
                }
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                if (scopeDepth >= 0 && reader.CurrentDepth == scopeDepth + 1)
                    scalarMaximum = MailFutureRoutingLedgerStorageFormat.MaximumScopeReferenceCharacters;
                if (reader.ValueSpan.Length > 6 * name.Length || reader.ValueSpan.Length > name.Length && !reader.ValueIsEscaped) continue;
                int nameLength;
                try { nameLength = reader.CopyString(name); }
                catch (ArgumentException) { continue; }
                catch (InvalidOperationException error) { throw new InvalidDataException("The rule document has a malformed member name.", error); }
                ReadOnlySpan<char> actualName = name[..nameLength];
                if (reader.CurrentDepth == 1 && actualName.Equals("rules".AsSpan(), StringComparison.OrdinalIgnoreCase)) pendingRules = true;
                if (ruleDepth >= 0 && reader.CurrentDepth == ruleDepth + 1)
                {
                    if (actualName.Equals("id".AsSpan(), StringComparison.OrdinalIgnoreCase)) pendingRequiredBit = 1;
                    else if (actualName.Equals("name".AsSpan(), StringComparison.OrdinalIgnoreCase)) pendingRequiredBit = 2;
                    else if (actualName.Equals("pattern".AsSpan(), StringComparison.OrdinalIgnoreCase)) pendingRequiredBit = 4;
                }
                if (actualName.Equals("futureListRoutingScope".AsSpan(), StringComparison.OrdinalIgnoreCase))
                { hasFutureMember = true; pendingScope = true; }
                if (scopeDepth >= 0 && reader.CurrentDepth == scopeDepth + 1)
                {
                    if (actualName.Equals("observedListId".AsSpan(), StringComparison.OrdinalIgnoreCase))
                        scalarMaximum = ObservedMailingListIdentity.MaximumCharacters;
                    else if (actualName.Equals("accountIncarnationId".AsSpan(), StringComparison.OrdinalIgnoreCase)) scalarMaximum = 32;
                }
            }
            // Only an actual nonnull scope selects the4096 admitted-rule purpose.
            // Explicit null is the same absent-scope ordinary schema7 data; member
            // presence still separately refuses ANY new field in old schemas1..6.
            if (hasNonNullFutureScope && rawRuleCount > MaximumAdmissionRules)
                throw new InvalidDataException("The future-list document exceeds the admitted rule count. Preserve it unchanged.");
        }

    }

    private static IReadOnlyList<MailRuleDefinition> CaptureRuleDescriptions(IReadOnlyList<MailRuleDefinition> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var count = source.Count;
        // Exact old raw fingerprint has ten length-prefixed strings, six
        // integers and a folder-count marker:68bytes before any text/folders.
        // Anything above this lower bound cannot fit the existing64MiB purpose.
        if (count < 0 || count > MaximumRulesFileBytes / 68)
            throw new InvalidDataException("The proposed rule count exceeds its existing fingerprint purpose.");
        long minimumBytes = 68L * count; var hasFuture = false;
        for (var index = 0; index < count; index++)
        {
            var rule = source[index] ?? throw new InvalidDataException("The proposed rules contain a null rule.");
            hasFuture |= rule.FutureListRoutingScope is not null || rule.MatchField == MailRuleMatchField.ExactFutureListId;
            var folders = rule.MatchFolderIds?.Count ?? 0;
            if (folders is < 0 or > MaximumFolderScopeCount || (minimumBytes += 4L * folders) > MaximumRulesFileBytes)
                throw new InvalidDataException("The proposed rule references exceed their existing fingerprint purpose.");
        }
        if (hasFuture && count > MaximumAdmissionRules)
            throw new InvalidDataException("The future-list proposal exceeds the admitted rule count.");
        var captured = new MailRuleDefinition[count]; minimumBytes = 68L * count;
        for (var index = 0; index < count; index++)
        {
            var rule = source[index] ?? throw new InvalidDataException("The proposed rule changed during capture.");
            var folders = rule.MatchFolderIds?.Count ?? 0;
            if (folders is < 0 or > MaximumFolderScopeCount || (minimumBytes += 4L * folders) > MaximumRulesFileBytes ||
                count > MaximumAdmissionRules && (rule.FutureListRoutingScope is not null || rule.MatchField == MailRuleMatchField.ExactFutureListId))
                throw new InvalidDataException("The proposed rule references changed during capture.");
            captured[index] = MailRuleRawDescriptions.Copy(rule);
        }
        if (source.Count != count) throw new InvalidDataException("The proposed rule collection changed during capture.");
        return Array.AsReadOnly(captured);
    }

    private static MailRuleDocument? DeserializeRuleExchangeDocument(string actualText)
    {
        var utf8 = RuleDocumentUtf8;
        var length = utf8.GetByteCount(actualText);
        if (length is <= 0 or > MaximumRulesFileBytes)
            throw new InvalidDataException("The rule exchange payload exceeds its supported size. Preserve it unchanged.");
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        var bytes = buffers is null ? utf8.GetBytes(actualText) : buffers.Produce(() => utf8.GetBytes(actualText));
        try
        {
            var raw = new RuleDocumentRawSchema(); raw.Observe(bytes);
            var value = AppJsonSerializer.Deserialize<MailRuleDocument>(bytes, JsonOptions);
            if (value is not null && !raw.Supports(value.SchemaVersion))
                throw new InvalidDataException("This old rule schema contains future definition fields. Preserve it unchanged.");
            return value;
        }
        catch (Exception error) { buffers?.RecordBodyFailure(error); throw; }
        finally { if (buffers is null) CryptographicOperations.ZeroMemory(bytes); else buffers.Clear(bytes); }
    }

    // One field order serves both original hashing/resource owners. The old
    // 1..6 byte grammar is literal; only schema7 appends a presence marker and
    // seven exact strings. Original maximum/UTF8/producer/clear rules remain in
    // each supplied primitive, before every actual owned buffer factory.
    private static void AppendRuleDocumentFingerprint(MailRuleDocument document,
        Action<int> Integer, Action<string?> Text)
    {
            Text("Tapal.MailRuleDocumentAdmission.v1");
            Integer(document.SchemaVersion);
            Text(document.Generation);
            Text(document.ExportedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            Integer(document.Rules.Count);
            foreach (var rule in document.Rules)
            {
                Text(rule.Id); Text(rule.Name); Integer(rule.Order); Integer(rule.IsEnabled ? 1 : 0);
                Integer((int)rule.MatchField); Text(rule.Pattern); Integer((int)rule.ActionKind);
                Text(rule.TargetId); Text(rule.TargetName); Text(rule.TargetProviderPath); Text(rule.TargetAccountId);
                Integer(rule.StopProcessing ? 1 : 0); Text(rule.MatchAccountId);
                if (rule.MatchFolderIds is null) Integer(-1);
                else
                {
                    Integer(rule.MatchFolderIds.Count);
                    foreach (var folder in rule.MatchFolderIds) Text(folder);
                }
                Text(rule.ThunderbirdImportRunFingerprint);
                Text(rule.ThunderbirdImportCreationToken);
                Integer(rule.ThunderbirdImportCustody ? 1 : 0);
            }
            if (document.SchemaVersion >= 7)
            {
                // Appended after the complete original document field stream,
                // in original rule order; null and a present scope are distinct.
                foreach (var rule in document.Rules)
                {
                    var scope = rule.FutureListRoutingScope; Integer(scope is null ? 0 : 1);
                    if (scope is null) continue;
                    Text(scope.AccountId); Text(scope.AccountIncarnationId); Text(scope.ObservedListId);
                    Text(scope.SourceFolderId); Text(scope.SourceFolderProviderPath);
                    Text(scope.DestinationFolderId); Text(scope.DestinationFolderProviderPath);
                }
            }
    }
}
