using System.Xml;
using Tapal.Platform;
using System.Xml.Linq;

namespace Tapal.Import.AppleMail;

public sealed record AppleMailRuleParseResult(
    IReadOnlyList<AppleMailRule> Rules,
    IReadOnlyList<string> Errors)
{
    public bool IsComplete { get; init; } = true;
    public int ReviewCount { get; init; }
    public IReadOnlyList<AppleMailRuleSourceObservation> SourceObservations { get; init; } = [];
}

public sealed class AppleMailRuleParser
{
    private readonly AppleMailPlistTextReader? plistReader;

    public AppleMailRuleParser() { }

    public AppleMailRuleParser(AppleMailPlistTextReader plistReader)
    {
        this.plistReader = plistReader ?? throw new ArgumentNullException(nameof(plistReader));
    }

    public Task<AppleMailRuleParseResult> ParseAsync(IReadOnlyList<string> ruleFiles, CancellationToken cancellationToken) =>
        ParseAsync(ruleFiles, AppleMailRuleParseLimits.Default, cancellationToken);

    public Task<AppleMailRuleParseResult> ParseAsync(IReadOnlyList<string> ruleFiles,
        AppleMailRuleParseLimits limits, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(ruleFiles);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        var count = ruleFiles.Count;
        if (count > limits.MaximumFiles)
            return Task.FromResult(new AppleMailRuleParseResult([], ["Apple rule source-file limit exceeded; no files were processed."])
                { IsComplete = false, ReviewCount = 1 });
        var files = new List<string>(count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = ruleFiles[index];
            if (string.IsNullOrWhiteSpace(file) || file.Length > limits.MaximumPathCharacters || file.Contains('\0'))
                throw new ArgumentException("Apple rule source path is missing or exceeds its path limit.", nameof(ruleFiles));
            if (seen.Add(file)) files.Add(file);
        }
        var capturedFiles = files.ToArray();
        var capturedLimits = limits with { Source = limits.Source with { } };
        return Task.Run(() => ParseCoreAsync(capturedFiles, capturedLimits, cancellationToken), cancellationToken);
    }

    private async Task<AppleMailRuleParseResult> ParseCoreAsync(string[] files,
        AppleMailRuleParseLimits limits, CancellationToken cancellationToken)
    {
        var reader = plistReader ?? new AppleMailPlistTextReader(limits.Source);
        var rules = new List<AppleMailRule>();
        var sourceObservations = new List<AppleMailRuleSourceObservation>();
        var errors = new List<string>();
        var reviews = 0;
        long retained = 0;
        void Review(string detail)
        {
            reviews = checked(reviews + 1);
            if (errors.Count < limits.MaximumErrors)
                errors.Add(detail.Length <= 2048 ? detail : detail[..2047] + "…");
            else errors[^1] = "Further Apple rule diagnostics omitted; ReviewCount includes every observed issue.";
        }
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<AppleMailRule> staged;
            AppleMailObservedPlistXml observed;
            try
            {
                // The base reader hashes admitted source bytes; overrides retain
                // the historical virtual seam without claiming that evidence.
                observed = await reader.ReadWithSourceEvidenceAsync(file, cancellationToken).ConfigureAwait(false);
                staged = ParseFile(file, observed.Xml, rules.Count, limits, cancellationToken);
            }
            catch (Exception error) when (error is not SourceAdmissionException { Reason: SourceAdmissionFailureReason.UnsupportedPlatform } &&
                (error is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or XmlException or TimeoutException))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Review($"{Path.GetFileName(file)}: Apple rule source held for review.");
                continue;
            }
            long size = 0;
            foreach (var rule in staged)
            {
                cancellationToken.ThrowIfCancellationRequested();
                size += RetainedRuleCharacters(rule);
            }
            size += file.Length + (observed.AdmittedSourceSha256?.Length ?? 0);
            if (staged.Count > limits.MaximumRules - rules.Count || size > limits.MaximumRetainedCharacters - retained)
            {
                Review("Apple rule aggregate result limit reached; this file and remaining sources were held. Earlier complete files were retained.");
                break;
            }
            rules.AddRange(staged);
            sourceObservations.Add(new AppleMailRuleSourceObservation(file, observed.AdmittedSourceSha256));
            retained += size;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new AppleMailRuleParseResult(Array.AsReadOnly(rules.ToArray()), Array.AsReadOnly(errors.ToArray()))
            { IsComplete = reviews == 0, ReviewCount = reviews,
                SourceObservations = Array.AsReadOnly(sourceObservations.ToArray()) };
    }

    private static IReadOnlyList<AppleMailRule> ParseFile(string file, string text, int orderOffset,
        AppleMailRuleParseLimits limits, CancellationToken cancellationToken)
    {
        var document = AppleMailPlistXml.ReadDocument(text, limits.Source, cancellationToken);
        var root = document.Root ?? throw new FormatException("Apple rule plist has no root.");
        if (root.Name != "plist") throw new FormatException("Apple rule XML root must be plist.");
        foreach (var node in root.Nodes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node is XText textNode && !string.IsNullOrWhiteSpace(textNode.Value))
                throw new FormatException("Apple plist root contains unexpected scalar text.");
        }
        var values = root.Elements().Take(2).ToArray();
        if (values.Length != 1) throw new FormatException("Apple rule plist must have exactly one root value.");
        var rootValue = ParsePlistValue(values[0], limits, cancellationToken, 0);
        var result = new List<AppleMailRule>();
        var found = 0;
        long retained = 0;
        foreach (var dictionary in FindRuleDictionaries(rootValue, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (found == limits.MaximumRules) throw new InvalidDataException("Apple rule per-file rule limit exceeded.");
            found++;
            if ((long)orderOffset + found > int.MaxValue) throw new InvalidDataException("Apple rule order limit exceeded.");
            var rule = ToRule(file, dictionary, orderOffset + found, cancellationToken);
            if (rule is null) continue;
            retained += RetainedRuleCharacters(rule);
            if (retained > limits.MaximumRetainedCharacters) throw new InvalidDataException("Apple rule per-file result character limit exceeded.");
            result.Add(rule);
        }
        return result;
    }

    private static long RetainedRuleCharacters(AppleMailRule rule)
    {
        long length = (long)rule.SourceId.Length + rule.SourceFile.Length + rule.Name.Length + rule.Pattern.Length +
            (rule.TargetName?.Length ?? 0) + (rule.TargetProviderPath?.Length ?? 0) + rule.UnsupportedReason.Length;
        foreach (var observation in rule.MoveTargetObservations)
            foreach (var field in observation.Fields)
                length += field.FieldName.Length + field.RawPlistType.Length + (field.RawScalarValue?.Length ?? 0);
        return length;
    }

    private static AppleMailRule? ToRule(
        string file,
        IReadOnlyDictionary<string, object?> fields,
        int order, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var name = FirstString(fields, "RuleName", "name", "Name");
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var unsupportedReasons = new List<string>();
        // Preserve historical name/id projection below, but do not silently
        // select the first of conflicting source aliases for an active rule.
        _ = ReadLiteralString(fields, unsupportedReasons, "RuleName", "name", "Name");
        _ = ReadLiteralString(fields, unsupportedReasons, "RuleId", "RuleID", "id", "Identifier");
        var condition = ParseCondition(fields, unsupportedReasons, cancellationToken);
        var action = ParseAction(fields, unsupportedReasons, cancellationToken);
        var enabled = ReadBoolean(fields, unsupportedReasons, false, true, "Active", "Enabled", "IsActive");
        var stop = ReadBoolean(fields, unsupportedReasons, false, true,
            "StopEvaluatingRules", "StopProcessing", "ShouldStopEvaluatingRules");
        var sourceId = FirstString(fields, "RuleId", "RuleID", "id", "Identifier");
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            sourceId = StableId(file, name, order.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return new AppleMailRule(
            SourceId: sourceId,
            SourceFile: file,
            Name: name,
            Order: order,
            IsEnabled: enabled,
            MatchField: condition.Field,
            Pattern: condition.Pattern,
            ActionKind: action.Kind,
            TargetName: action.TargetName,
            TargetProviderPath: action.TargetProviderPath,
            StopProcessing: stop,
            UnsupportedReason: string.Join("; ", unsupportedReasons.Distinct(StringComparer.OrdinalIgnoreCase)))
        {
            MoveTargetObservations = action.MoveTargetObservations
        };
    }

    private static ParsedCondition ParseCondition(
        IReadOnlyDictionary<string, object?> fields,
        List<string> unsupportedReasons, CancellationToken cancellationToken)
    {
        var criteria = ReadArray(fields, unsupportedReasons, "Criteria", "RuleCriteria", "criteria");
        if (criteria.Count != 1)
        {
            unsupportedReasons.Add(criteria.Count == 0
                ? "No criteria found."
                : "Multiple criteria need manual review.");
            return new ParsedCondition(AppleMailRuleMatchField.AnyText, string.Empty);
        }

        if (criteria[0] is not IReadOnlyDictionary<string, object?> criterion)
        {
            unsupportedReasons.Add("Criterion format needs manual review.");
            return new ParsedCondition(AppleMailRuleMatchField.AnyText, string.Empty);
        }

        var header = ReadLiteralString(criterion, unsupportedReasons, "Header", "Field", "CriterionType", "CriteriaHeader");
        var qualifier = ReadLiteralString(criterion, unsupportedReasons, "Qualifier", "Operator", "Comparator");
        var pattern = ReadLiteralString(criterion, unsupportedReasons, "Expression", "Value", "Pattern", "Criterion");
        RejectUnknownFields(criterion, unsupportedReasons, "Criterion", cancellationToken,
            "Header", "Field", "CriterionType", "CriteriaHeader", "Qualifier", "Operator", "Comparator",
            "Expression", "Value", "Pattern", "Criterion");
        if (string.IsNullOrWhiteSpace(pattern))
            unsupportedReasons.Add("Criterion has no match text.");
        else if (!string.Equals(pattern, pattern.Trim(), StringComparison.Ordinal))
            unsupportedReasons.Add("Criterion match text has surrounding whitespace that the local rule evaluator would trim.");

        if (!qualifier.Trim().Equals("contains", StringComparison.OrdinalIgnoreCase))
            unsupportedReasons.Add(string.IsNullOrWhiteSpace(qualifier)
                ? "Criterion qualifier is missing; contains semantics cannot be assumed."
                : $"Criterion qualifier '{qualifier}' cannot be represented by the local contains evaluator.");

        var field = header.Trim().ToLowerInvariant() switch
        {
            "from" => AppleMailRuleMatchField.From,
            "to or cc" => AppleMailRuleMatchField.To,
            "subject" => AppleMailRuleMatchField.Subject,
            _ => UnsupportedField(header, unsupportedReasons)
        };
        // XML already decoded plist strings. URI-unescaping literal match text
        // would change patterns such as "%20" and is not source-rule semantics.
        return new ParsedCondition(field, pattern);
    }

    private static ParsedAction ParseAction(
        IReadOnlyDictionary<string, object?> fields,
        List<string> unsupportedReasons, CancellationToken cancellationToken)
    {
        var candidates = new List<ParsedAction>();
        var move = ReadBoolean(fields, unsupportedReasons, false, false,
            "ShouldTransferMessage", "TransferMessage", "MoveMessage");
        var target = ReadLiteralString(fields, unsupportedReasons, "TransferMessageDestination", "Mailbox", "Destination");
        if (move)
            candidates.Add(MoveAction(target, ObserveMoveTarget(fields,
                "TransferMessageDestination", "Mailbox", "Destination"), unsupportedReasons));
        else if (!string.IsNullOrWhiteSpace(target))
            unsupportedReasons.Add("A transfer destination without an enabled transfer action needs manual review.");

        if (ReadBoolean(fields, unsupportedReasons, false, false, "ShouldMarkAsRead", "MarkAsRead", "MarkRead"))
            candidates.Add(new ParsedAction(AppleMailRuleActionKind.MarkRead, null, null));
        if (ReadBoolean(fields, unsupportedReasons, false, false, "ShouldFlagMessage", "FlagMessage", "MarkFlagged", "Flagged"))
            candidates.Add(new ParsedAction(AppleMailRuleActionKind.Flag, null, null));

        // Unknown active operations/modifiers cannot be silently discarded next
        // to an otherwise supported action. Known structural metadata is allowed.
        RejectUnknownFields(fields, unsupportedReasons, "Rule", cancellationToken,
            "RuleName", "name", "Name", "RuleId", "RuleID", "id", "Identifier",
            "Active", "Enabled", "IsActive", "StopEvaluatingRules", "StopProcessing", "ShouldStopEvaluatingRules",
            "Criteria", "RuleCriteria", "criteria", "AllCriteriaMustBeSatisfied", "AllCriteriaMustMatch",
            "ShouldTransferMessage", "TransferMessage", "MoveMessage", "TransferMessageDestination", "Mailbox", "Destination",
            "ShouldMarkAsRead", "MarkAsRead", "MarkRead", "ShouldFlagMessage", "FlagMessage", "MarkFlagged", "Flagged",
            "Actions", "RuleActions", "actions");
        candidates.AddRange(ParseActionArray(ReadArray(fields, unsupportedReasons, "Actions", "RuleActions", "actions"), unsupportedReasons, cancellationToken));
        if (candidates.Count == 1) return candidates[0];
        unsupportedReasons.Add(candidates.Count == 0 ? "No supported action found." : "Multiple actions need manual review.");
        var observations = candidates.SelectMany(candidate => candidate.MoveTargetObservations).ToArray();
        if (observations.Length > 0 && candidates.Count > 1)
            observations = observations.Select(observation => observation with
                { MappingStatus = AppleMailMoveMappingStatus.Ambiguous }).ToArray();
        return (candidates.FirstOrDefault() ?? new ParsedAction(AppleMailRuleActionKind.MarkRead, null, null)) with
            { MoveTargetObservations = Array.AsReadOnly(observations) };
    }

    private static IReadOnlyList<ParsedAction> ParseActionArray(
        IReadOnlyList<object?> actions,
        List<string> unsupportedReasons, CancellationToken cancellationToken)
    {
        var parsed = new List<ParsedAction>();
        foreach (var actionValue in actions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (actionValue is not IReadOnlyDictionary<string, object?> action)
            {
                unsupportedReasons.Add("Action format needs manual review.");
                continue;
            }
            var type = ReadLiteralString(action, unsupportedReasons, "ActionType", "Type", "Name", "Action");
            var target = ReadLiteralString(action, unsupportedReasons, "Destination", "Mailbox", "Target", "Value");
            RejectUnknownFields(action, unsupportedReasons, "Action", cancellationToken, "ActionType", "Type", "Name", "Action",
                "Destination", "Mailbox", "Target", "Value");
            switch (type.Trim().ToLowerInvariant())
            {
                case "mark read":
                case "markasread":
                case "mark read action":
                    if (!string.IsNullOrEmpty(target)) unsupportedReasons.Add("Mark-read action has an unrepresented value.");
                    parsed.Add(new ParsedAction(AppleMailRuleActionKind.MarkRead, null, null));
                    break;
                case "flag":
                case "flag message":
                case "mark flagged":
                    if (!string.IsNullOrEmpty(target)) unsupportedReasons.Add("Flag action has an unrepresented color or value.");
                    parsed.Add(new ParsedAction(AppleMailRuleActionKind.Flag, null, null));
                    break;
                case "move":
                case "move message":
                case "transfer message":
                case "transfer":
                    parsed.Add(MoveAction(target, ObserveMoveTarget(action,
                        "Destination", "Mailbox", "Target", "Value"), unsupportedReasons));
                    break;
                default:
                    unsupportedReasons.Add($"Action '{type}' needs manual review.");
                    break;
            }
        }
        return parsed;
    }

    private static ParsedAction MoveAction(string target, AppleMailMoveTargetObservation observation,
        List<string> unsupportedReasons)
    {
        unsupportedReasons.Add(string.IsNullOrWhiteSpace(target)
            ? "Move action has no destination."
            : "Apple Mail move destinations require verified source-to-folder mapping; automatic name matching is not faithful.");
        return new ParsedAction(AppleMailRuleActionKind.MoveToFolder, LastRuleTargetSegment(target), target)
            { MoveTargetObservations = [observation] };
    }

    private static AppleMailMoveTargetObservation ObserveMoveTarget(
        IReadOnlyDictionary<string, object?> fields, params string[] keys)
    {
        var observations = new List<AppleMailMoveTargetFieldObservation>();
        foreach (var key in keys.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!fields.TryGetValue(key, out var value)) continue;
            var kind = value switch
            {
                string => AppleMailMoveTargetValueKind.String,
                bool => AppleMailMoveTargetValueKind.Boolean,
                PlistScalar { Kind: "integer" } => AppleMailMoveTargetValueKind.Integer,
                PlistScalar { Kind: "real" } => AppleMailMoveTargetValueKind.Real,
                PlistScalar { Kind: "date" } => AppleMailMoveTargetValueKind.Date,
                PlistScalar { Kind: "data" } => AppleMailMoveTargetValueKind.Data,
                IReadOnlyList<object?> => AppleMailMoveTargetValueKind.Array,
                IReadOnlyDictionary<string, object?> => AppleMailMoveTargetValueKind.Dictionary,
                _ => AppleMailMoveTargetValueKind.Other
            };
            var rawScalar = value switch
            {
                string text => text,
                PlistScalar scalar => scalar.Text,
                _ => null
            };
            var rawType = value switch
            {
                string => "string",
                bool boolean => boolean ? "true" : "false",
                PlistScalar scalar => scalar.Kind,
                IReadOnlyList<object?> => "array",
                IReadOnlyDictionary<string, object?> => "dict",
                _ => "unknown"
            };
            observations.Add(new AppleMailMoveTargetFieldObservation(key, kind, rawType, rawScalar));
        }
        var stringValues = observations.Where(observation => observation.ValueKind == AppleMailMoveTargetValueKind.String)
            .Select(observation => observation.RawScalarValue).Distinct(StringComparer.Ordinal).Count();
        var status = observations.Any(observation => observation.ValueKind != AppleMailMoveTargetValueKind.String) ||
            stringValues > 1
            ? AppleMailMoveMappingStatus.Ambiguous
            : AppleMailMoveMappingStatus.MappingUnavailable;
        return new AppleMailMoveTargetObservation(Array.AsReadOnly(observations.ToArray()), status);
    }

    private static void RejectUnknownFields(IReadOnlyDictionary<string, object?> fields,
        List<string> unsupportedReasons, string scope, CancellationToken cancellationToken, params string[] allowed)
    {
        foreach (var key in fields.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!allowed.Contains(key, StringComparer.OrdinalIgnoreCase))
                unsupportedReasons.Add($"{scope} field '{key}' has unrepresented semantics and needs manual review.");
        }
    }

    private static string ReadLiteralString(IReadOnlyDictionary<string, object?> fields,
        List<string> unsupportedReasons, params string[] keys)
    {
        string? result = null;
        foreach (var key in keys.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!fields.TryGetValue(key, out var value)) continue;
            if (value is not string text)
            {
                unsupportedReasons.Add($"Field '{key}' is not a supported string value.");
                continue;
            }
            if (result is not null && !string.Equals(result, text, StringComparison.Ordinal))
                unsupportedReasons.Add($"Conflicting aliases for '{keys[0]}' need manual review.");
            result ??= text;
        }
        return result ?? string.Empty;
    }

    private static bool ReadBoolean(IReadOnlyDictionary<string, object?> fields,
        List<string> unsupportedReasons, bool fallback, bool required, params string[] keys)
    {
        bool? result = null;
        foreach (var key in keys.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!fields.TryGetValue(key, out var value)) continue;
            bool parsed;
            if (value is bool boolean) parsed = boolean;
            else if (value is PlistScalar { Kind: "integer" } integer && integer.Text.Trim() is "0" or "1")
                parsed = integer.Text.Trim() == "1";
            else if (value is string text && (text.Trim().Equals("YES", StringComparison.OrdinalIgnoreCase) ||
                text.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) || text.Trim() == "1")) parsed = true;
            else if (value is string falseText && (falseText.Trim().Equals("NO", StringComparison.OrdinalIgnoreCase) ||
                falseText.Trim().Equals("false", StringComparison.OrdinalIgnoreCase) || falseText.Trim() == "0")) parsed = false;
            else
            {
                unsupportedReasons.Add($"Boolean field '{key}' needs manual review.");
                continue;
            }
            if (result is not null && result.Value != parsed)
                unsupportedReasons.Add($"Conflicting aliases for '{keys[0]}' need manual review.");
            result ??= parsed;
        }
        if (required && result is null)
            unsupportedReasons.Add($"Missing explicit '{keys[0]}' behavior needs manual review.");
        return result ?? fallback;
    }

    private static IReadOnlyList<object?> ReadArray(IReadOnlyDictionary<string, object?> fields,
        List<string> unsupportedReasons, params string[] keys)
    {
        IReadOnlyList<object?>? result = null;
        foreach (var key in keys.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!fields.TryGetValue(key, out var value)) continue;
            if (value is not IReadOnlyList<object?> list)
            {
                unsupportedReasons.Add($"Array field '{key}' needs manual review.");
                continue;
            }
            if (result is not null) unsupportedReasons.Add($"Multiple representations of '{keys[0]}' need manual review.");
            result ??= list;
        }
        return result ?? [];
    }

    private static AppleMailRuleMatchField UnsupportedField(
        string field,
        List<string> unsupportedReasons)
    {
        unsupportedReasons.Add(string.IsNullOrWhiteSpace(field)
            ? "Criterion field needs manual review."
            : $"Criterion field '{field}' needs manual review.");
        return AppleMailRuleMatchField.AnyText;
    }

    private static IEnumerable<IReadOnlyDictionary<string, object?>> FindRuleDictionaries(object? value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (value is IReadOnlyDictionary<string, object?> dictionary)
        {
            if (!string.IsNullOrWhiteSpace(FirstString(dictionary, "RuleName", "name", "Name")) &&
                (dictionary.ContainsKey("Criteria") || dictionary.ContainsKey("RuleCriteria") ||
                 dictionary.ContainsKey("Actions") || dictionary.ContainsKey("ShouldTransferMessage") ||
                 dictionary.ContainsKey("ShouldMarkAsRead") || dictionary.ContainsKey("ShouldFlagMessage")))
                yield return dictionary;
            foreach (var childValue in dictionary.Values)
                foreach (var child in FindRuleDictionaries(childValue, cancellationToken)) yield return child;
        }
        else if (value is IReadOnlyList<object?> list)
            foreach (var childValue in list)
                foreach (var child in FindRuleDictionaries(childValue, cancellationToken)) yield return child;
    }

    private static object? ParsePlistValue(XElement element, AppleMailRuleParseLimits limits,
        CancellationToken cancellationToken, int depth)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (depth > limits.Source.MaximumDepth) throw new InvalidDataException("Apple plist conversion depth limit exceeded.");
        if (element.Name.NamespaceName.Length != 0) throw new FormatException("Namespaced plist values are unsupported.");
        if (element.HasAttributes) throw new FormatException("Attributes on plist values are unsupported.");
        if (element.Name.LocalName is "dict" or "array")
            foreach (var node in element.Nodes())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (node is XText valueText && !string.IsNullOrWhiteSpace(valueText.Value))
                    throw new FormatException("Apple plist container contains unexpected scalar text.");
            }
        if (element.Name.LocalName == "dict") return ParseDict(element, limits, cancellationToken, depth);
        if (element.Name.LocalName == "array")
        {
            var items = new List<object?>();
            foreach (var child in element.Elements())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (items.Count == limits.MaximumArrayItems) throw new InvalidDataException("Apple plist array item limit exceeded.");
                items.Add(ParsePlistValue(child, limits, cancellationToken, depth + 1));
            }
            return items.ToArray();
        }
        if (element.HasElements) throw new FormatException("Apple plist scalar contains nested elements.");
        var text = element.Value;
        if (text.Length > limits.Source.MaximumFieldCharacters) throw new InvalidDataException("Apple plist scalar field limit exceeded.");
        return element.Name.LocalName switch
        {
            "string" => text,
            "true" when string.IsNullOrWhiteSpace(text) => true,
            "false" when string.IsNullOrWhiteSpace(text) => false,
            _ => new PlistScalar(element.Name.LocalName, text)
        };
    }

    private sealed record PlistScalar(string Kind, string Text)
    {
        public override string ToString() => Text;
    }

    private static Dictionary<string, object?> ParseDict(XElement element, AppleMailRuleParseLimits limits,
        CancellationToken cancellationToken, int depth)
    {
        var dictionary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        string? key = null;
        foreach (var child in element.Elements())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (child.Name == "key")
            {
                if (key is not null) throw new FormatException("Apple rule plist dictionary has a key without a value.");
                if (child.HasElements || child.HasAttributes) throw new FormatException("Apple rule plist key contains nested elements or attributes.");
                key = child.Value;
                if (key.Length > limits.Source.MaximumFieldCharacters) throw new InvalidDataException("Apple plist dictionary key limit exceeded.");
                continue;
            }
            if (key is null) throw new FormatException("Apple rule plist dictionary has a value without a key.");
            if (dictionary.Count == limits.MaximumDictionaryEntries) throw new InvalidDataException("Apple plist dictionary entry limit exceeded.");
            if (!dictionary.TryAdd(key, ParsePlistValue(child, limits, cancellationToken, depth + 1)))
                throw new FormatException($"Apple rule plist dictionary repeats key '{key}'.");
            key = null;
        }
        if (key is not null) throw new FormatException("Apple rule plist dictionary has a key without a value.");
        return dictionary;
    }

    private static string FirstString(
        IReadOnlyDictionary<string, object?> fields,
        params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!fields.TryGetValue(key, out var value))
            {
                continue;
            }

            var text = value switch
            {
                string stringValue => stringValue,
                bool boolValue => boolValue ? "YES" : "NO",
                _ => value?.ToString() ?? string.Empty
            };
            if (!string.IsNullOrWhiteSpace(text))
            {
                return DecodeValue(text);
            }
        }

        return string.Empty;
    }

    private static string LastRuleTargetSegment(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value
            .Replace('\\', '/')
            .TrimEnd('/');
        var segment = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? normalized;
        segment = DecodeValue(segment);
        return segment.EndsWith(".mbox", StringComparison.OrdinalIgnoreCase)
            ? segment[..^".mbox".Length]
            : segment;
    }

    private static string DecodeValue(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value.Trim());
        }
        catch (UriFormatException)
        {
            return value.Trim();
        }
    }

    private static string StableId(params string[] parts)
    {
        var joined = string.Join('\u001f', parts);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(joined)))[..16].ToLowerInvariant();
    }

    private sealed record ParsedCondition(
        AppleMailRuleMatchField Field,
        string Pattern);

    private sealed record ParsedAction(
        AppleMailRuleActionKind Kind,
        string? TargetName,
        string? TargetProviderPath)
    {
        public IReadOnlyList<AppleMailMoveTargetObservation> MoveTargetObservations { get; init; } = [];
    }
}
