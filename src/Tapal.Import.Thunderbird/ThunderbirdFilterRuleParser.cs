using System.Text.RegularExpressions;

namespace Tapal.Import.Thunderbird;

public sealed record ThunderbirdFilterRuleParseResult(
    IReadOnlyList<ThunderbirdFilterRule> Rules,
    IReadOnlyList<string> Errors);

public sealed class ThunderbirdFilterRuleParser
{
    private static readonly Regex KeyValueRegex = new(
        @"^(?<key>[A-Za-z0-9_.-]+)\s*=\s*""(?<value>(?:\\""|[^""])*)""\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ConditionRegex = new(
        @"\((?<field>[^,\)]+),(?<operator>[^,\)]+),(?<value>[^\)]*)\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public async Task<ThunderbirdFilterRuleParseResult> ParseAsync(
        IReadOnlyList<string> filterRuleFiles,
        CancellationToken cancellationToken)
    {
        var rules = new List<ThunderbirdFilterRule>();
        var errors = new List<string>();
        foreach (var file in filterRuleFiles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var lines = await File.ReadAllLinesAsync(file, cancellationToken);
                rules.AddRange(ParseFile(file, lines));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                errors.Add($"{file}: filter rule import skipped: {exception.Message}");
            }
        }

        return new ThunderbirdFilterRuleParseResult(rules, errors);
    }

    private static IReadOnlyList<ThunderbirdFilterRule> ParseFile(
        string file,
        IReadOnlyList<string> lines)
    {
        var rules = new List<ThunderbirdFilterRule>();
        var current = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#'))
            {
                continue;
            }

            var match = KeyValueRegex.Match(trimmed);
            if (!match.Success)
            {
                continue;
            }

            var key = match.Groups["key"].Value;
            var value = Unescape(match.Groups["value"].Value);
            if (key.Equals("name", StringComparison.OrdinalIgnoreCase) && current.Count > 0)
            {
                AddRule(file, current, rules);
                current = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            }

            AddValue(current, key, value);
        }

        if (current.Count > 0)
        {
            AddRule(file, current, rules);
        }

        return rules;
    }

    private static void AddRule(
        string file,
        IReadOnlyDictionary<string, List<string>> fields,
        List<ThunderbirdFilterRule> rules)
    {
        if (!TryFirst(fields, "name", out var name))
        {
            return;
        }

        var order = rules.Count + 1;
        var unsupportedReasons = new List<string>();
        var condition = ParseCondition(fields, unsupportedReasons);
        var action = ParseAction(fields, unsupportedReasons);
        var enabled = !TryFirst(fields, "enabled", out var enabledValue) ||
            !enabledValue.Equals("no", StringComparison.OrdinalIgnoreCase);

        rules.Add(new ThunderbirdFilterRule(
            SourceId: StableId(file, name, order.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            SourceFile: file,
            Name: name,
            Order: order,
            IsEnabled: enabled,
            MatchField: condition.Field,
            Pattern: condition.Pattern,
            ActionKind: action.Kind,
            TargetName: action.TargetName,
            TargetProviderPath: action.TargetProviderPath,
            StopProcessing: true,
            UnsupportedReason: string.Join("; ", unsupportedReasons.Distinct(StringComparer.OrdinalIgnoreCase))));
    }

    private static ParsedCondition ParseCondition(
        IReadOnlyDictionary<string, List<string>> fields,
        List<string> unsupportedReasons)
    {
        if (!TryFirst(fields, "condition", out var conditionValue))
        {
            unsupportedReasons.Add("No condition found.");
            return new ParsedCondition(ThunderbirdFilterRuleMatchField.AnyText, string.Empty);
        }

        var matches = ConditionRegex.Matches(conditionValue);
        if (matches.Count != 1)
        {
            unsupportedReasons.Add("Multiple or unsupported conditions need manual review.");
            return new ParsedCondition(ThunderbirdFilterRuleMatchField.AnyText, ExtractFirstConditionValue(matches));
        }

        var match = matches[0];
        var field = match.Groups["field"].Value.Trim();
        var conditionOperator = match.Groups["operator"].Value.Trim();
        var pattern = DecodeThunderbirdValue(match.Groups["value"].Value.Trim());
        if (string.IsNullOrWhiteSpace(pattern))
        {
            unsupportedReasons.Add("Condition has no match text.");
        }

        if (!IsSupportedOperator(conditionOperator))
        {
            unsupportedReasons.Add($"Condition operator '{conditionOperator}' needs manual review.");
        }

        return new ParsedCondition(
            field.ToLowerInvariant() switch
            {
                "from" or "sender" => ThunderbirdFilterRuleMatchField.From,
                "to" or "to or cc" or "cc" => ThunderbirdFilterRuleMatchField.To,
                "subject" => ThunderbirdFilterRuleMatchField.Subject,
                "body" => ThunderbirdFilterRuleMatchField.Body,
                _ => UnsupportedField(field, unsupportedReasons)
            },
            pattern);
    }

    private static ParsedAction ParseAction(
        IReadOnlyDictionary<string, List<string>> fields,
        List<string> unsupportedReasons)
    {
        if (!TryFirst(fields, "action", out var actionValue))
        {
            unsupportedReasons.Add("No action found.");
            return new ParsedAction(ThunderbirdFilterRuleActionKind.MarkRead, null, null);
        }

        TryFirst(fields, "actionValue", out var rawActionTarget);
        var target = DecodeThunderbirdValue(rawActionTarget);
        return actionValue.ToLowerInvariant() switch
        {
            "mark read" or "markread" => new ParsedAction(ThunderbirdFilterRuleActionKind.MarkRead, null, null),
            "mark flagged" or "markflagged" or "flag" => new ParsedAction(ThunderbirdFilterRuleActionKind.Flag, null, null),
            "move to folder" or "movetofolder" => new ParsedAction(
                ThunderbirdFilterRuleActionKind.MoveToFolder,
                LastRuleTargetSegment(target),
                target),
            "addtag" or "add tag" or "label" => new ParsedAction(
                ThunderbirdFilterRuleActionKind.ApplyLabel,
                string.IsNullOrWhiteSpace(target) ? null : target,
                target),
            _ => UnsupportedAction(actionValue, unsupportedReasons)
        };
    }

    private static bool IsSupportedOperator(string conditionOperator) =>
        conditionOperator.Equals("contains", StringComparison.OrdinalIgnoreCase) ||
        conditionOperator.Equals("is", StringComparison.OrdinalIgnoreCase) ||
        conditionOperator.Equals("begins with", StringComparison.OrdinalIgnoreCase) ||
        conditionOperator.Equals("ends with", StringComparison.OrdinalIgnoreCase);

    private static ThunderbirdFilterRuleMatchField UnsupportedField(
        string field,
        List<string> unsupportedReasons)
    {
        unsupportedReasons.Add($"Condition field '{field}' needs manual review.");
        return ThunderbirdFilterRuleMatchField.AnyText;
    }

    private static ParsedAction UnsupportedAction(
        string action,
        List<string> unsupportedReasons)
    {
        unsupportedReasons.Add($"Action '{action}' needs manual review.");
        return new ParsedAction(ThunderbirdFilterRuleActionKind.MarkRead, null, null);
    }

    private static string ExtractFirstConditionValue(MatchCollection matches) =>
        matches.Count == 0 ? string.Empty : DecodeThunderbirdValue(matches[0].Groups["value"].Value.Trim());

    private static string LastRuleTargetSegment(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Replace('\\', '/');
        var segment = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? normalized;
        return DecodeThunderbirdValue(segment);
    }

    private static bool TryFirst(
        IReadOnlyDictionary<string, List<string>> fields,
        string key,
        out string value)
    {
        if (fields.TryGetValue(key, out var values))
        {
            value = values.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item)) ?? string.Empty;
            return !string.IsNullOrWhiteSpace(value);
        }

        value = string.Empty;
        return false;
    }

    private static void AddValue(
        Dictionary<string, List<string>> fields,
        string key,
        string value)
    {
        if (!fields.TryGetValue(key, out var values))
        {
            values = [];
            fields[key] = values;
        }

        values.Add(value);
    }

    private static string DecodeThunderbirdValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        try
        {
            return Uri.UnescapeDataString(value).Trim();
        }
        catch (UriFormatException)
        {
            return value.Trim();
        }
    }

    private static string Unescape(string value) =>
        value.Replace("\\\"", "\"", StringComparison.Ordinal)
            .Replace("\\\\", "\\", StringComparison.Ordinal)
            .Trim();

    private static string StableId(params string[] parts)
    {
        var joined = string.Join('\u001f', parts);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(joined)))[..16].ToLowerInvariant();
    }

    private sealed record ParsedCondition(
        ThunderbirdFilterRuleMatchField Field,
        string Pattern);

    private sealed record ParsedAction(
        ThunderbirdFilterRuleActionKind Kind,
        string? TargetName,
        string? TargetProviderPath);
}
