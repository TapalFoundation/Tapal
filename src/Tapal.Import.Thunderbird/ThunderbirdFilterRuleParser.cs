using System.Text.RegularExpressions;
using Tapal.Platform;

namespace Tapal.Import.Thunderbird;

public sealed record ThunderbirdFilterRuleParseResult(
    IReadOnlyList<ThunderbirdFilterRule> Rules,
    IReadOnlyList<string> Errors)
{
    public bool IsComplete { get; init; } = true;
    public int ReviewCount { get; init; }
    public int LimitObservationCount { get; init; }
    public int ProcessedFileCount { get; init; }
}

/// <summary>Local resource policy, not a statement of Thunderbird format maxima.</summary>
public sealed record ThunderbirdFilterRuleLimits(
    LocalSourceTextLimits TextLimits,
    int MaximumFiles,
    int MaximumRules,
    int MaximumFieldsPerRule,
    int MaximumValuesPerRule,
    int MaximumFieldCharacters,
    int MaximumRetainedCharacters,
    int MaximumErrors)
{
    public static ThunderbirdFilterRuleLimits Default { get; } = new(
        new(4 * 1024 * 1024, 4 * 1024 * 1024, 64 * 1024, 100_000),
        256, 10_000, 256, 2048, 64 * 1024, 16 * 1024 * 1024, 256);

    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(TextLimits);
        TextLimits.Validate();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumFiles);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumRules);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumFieldsPerRule);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumValuesPerRule);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumFieldCharacters);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumFieldCharacters, TextLimits.MaximumLineCharacters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumRetainedCharacters);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumRetainedCharacters, Array.MaxLength);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumErrors, 2);
    }
}

public sealed class ThunderbirdFilterRuleParser
{
    private static readonly Regex KeyValueRegex = new(
        @"^(?<key>[A-Za-z0-9_.-]+)\s*=\s*""(?<value>(?:\\""|[^""])*)""\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private static readonly Regex ConditionRegex = new(
        @"\A(?:AND|OR)\s+\((?<field>[^,\)]+),(?<operator>[^,\)]+),(?<value>[^\)]*)\)\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    public Task<ThunderbirdFilterRuleParseResult> ParseAsync(
        IReadOnlyList<string> filterRuleFiles,
        CancellationToken cancellationToken) =>
        ParseAsync(filterRuleFiles, ThunderbirdFilterRuleLimits.Default, cancellationToken);

    public Task<ThunderbirdFilterRuleParseResult> ParseAsync(
        IReadOnlyList<string> filterRuleFiles,
        ThunderbirdFilterRuleLimits limits,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filterRuleFiles);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var snapshotLimits = limits with { TextLimits = limits.TextLimits with { } };
        var count = filterRuleFiles.Count;
        if (count > limits.MaximumFiles)
            return Task.FromResult(new ThunderbirdFilterRuleParseResult(Array.Empty<ThunderbirdFilterRule>(),
                Array.AsReadOnly(new[] { "Filter source file limit exceeded; no files were read." }))
            { IsComplete = false, ReviewCount = 1, LimitObservationCount = 1 });
        var files = new List<string>(count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = filterRuleFiles[index];
            if (string.IsNullOrWhiteSpace(file) || file.Length > 32768 || file.Contains('\0'))
                throw new ArgumentException("Filter source paths must be nonempty bounded local paths.", nameof(filterRuleFiles));
            // Preserve lexical source strings for historical rule IDs. Ordinal
            // deduplication does not collapse distinct case-sensitive filenames.
            if (seen.Add(file)) files.Add(file);
        }
        return ParseCoreAsync(files.ToArray(), snapshotLimits, cancellationToken);
    }

    private static async Task<ThunderbirdFilterRuleParseResult> ParseCoreAsync(
        string[] files, ThunderbirdFilterRuleLimits limits, CancellationToken cancellationToken)
    {
        var rules = new List<ThunderbirdFilterRule>();
        var errors = new List<string>();
        var reviewCount = 0;
        var limitCount = 0;
        var processed = 0;
        long retainedCharacters = 0;
        for (var index = 0; index < files.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rules.Count >= limits.MaximumRules || retainedCharacters >= limits.MaximumRetainedCharacters)
            {
                RecordProblem(index, "aggregate-output-limit", isLimit: true);
                break;
            }
            try
            {
                var text = await BoundedLocalTextReader.ReadAsync(files[index], limits.TextLimits,
                    SourceDirectoryLinkPolicy.Reject, cancellationToken);
                var staged = ParseFile(files[index], text, limits, limits.MaximumRules - rules.Count,
                    limits.MaximumRetainedCharacters - retainedCharacters, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                // No rule prefix from this file is published until the entire
                // file has passed its input, semantic and remaining run budgets.
                rules.AddRange(staged.Rules);
                retainedCharacters += staged.RetainedCharacters;
                processed++;
            }
            catch (FilterBudgetException error)
            {
                cancellationToken.ThrowIfCancellationRequested();
                processed++;
                RecordProblem(index, error.Code, isLimit: true);
                if (error.IsAggregate) break;
            }
            catch (Exception error) when (
                (error is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or RegexMatchTimeoutException) &&
                error is not SourceAdmissionException { Reason: SourceAdmissionFailureReason.UnsupportedPlatform })
            {
                cancellationToken.ThrowIfCancellationRequested();
                processed++;
                var isLimit = error is RegexMatchTimeoutException or LocalSourceTextLimitException or
                    SourceAdmissionException { Reason: SourceAdmissionFailureReason.TooLarge };
                RecordProblem(index, error switch
                {
                    RegexMatchTimeoutException => "regex-work-limit",
                    LocalSourceTextLimitException limit => $"source-text-limit-{limit.Reason}",
                    SourceAdmissionException { Reason: SourceAdmissionFailureReason.TooLarge } => "source-byte-limit",
                    _ => "source-unavailable-or-invalid"
                }, isLimit);
            }
        }

        return new ThunderbirdFilterRuleParseResult(Array.AsReadOnly(rules.ToArray()), Array.AsReadOnly(errors.ToArray()))
        {
            IsComplete = reviewCount == 0,
            ReviewCount = reviewCount,
            LimitObservationCount = limitCount,
            ProcessedFileCount = processed
        };

        void RecordProblem(int index, string code, bool isLimit)
        {
            reviewCount = checked(reviewCount + 1);
            if (isLimit) limitCount = checked(limitCount + 1);
            if (errors.Count < limits.MaximumErrors - 1)
                errors.Add($"Filter source {index + 1}: {code}; this file's rules were not merged.");
            else if (errors.Count == limits.MaximumErrors - 1)
                errors.Add("Additional filter source diagnostics were omitted; exact review counters are retained.");
        }
    }

    private static ParsedFile ParseFile(string file, string text, ThunderbirdFilterRuleLimits limits,
        int remainingRules, long remainingCharacters, CancellationToken cancellationToken)
    {
        var rules = new List<ThunderbirdFilterRule>();
        var current = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> fileVersionValues = [];
        var valueCount = 0;
        long retained = 0;
        using var lines = new StringReader(text);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = lines.ReadLine();
            if (line is null) break;
            var trimmed = line.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#'))
            {
                continue;
            }

            var match = KeyValueRegex.Match(trimmed);
            cancellationToken.ThrowIfCancellationRequested();
            if (!match.Success)
            {
                // Ignoring an unrecognized line could drop an additional action
                // or condition and activate a broader rule than the source.
                throw new FormatException("Unsupported filter-file syntax.");
            }

            var key = match.Groups["key"].Value;
            var value = Unescape(match.Groups["value"].Value, cancellationToken);
            if (key.Equals("name", StringComparison.OrdinalIgnoreCase) && current.Count > 0)
            {
                AddCurrentRule();
                current = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                valueCount = 0;
            }

            AddValue(current, key, value, limits, ref valueCount);
        }

        if (current.Count > 0)
        {
            AddCurrentRule();
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new ParsedFile(rules, retained);

        void AddCurrentRule()
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rule = ReadRule(file, current, rules.Count + 1, fileVersionValues, cancellationToken);
            if (rule is null)
            {
                if (current.TryGetValue("version", out var versions))
                    fileVersionValues = Array.AsReadOnly(versions.ToArray());
                return;
            }
            if (rules.Count >= remainingRules)
                throw new FilterBudgetException("aggregate-rule-limit", isAggregate: true);
            var characters = RetainedCharacters(rule);
            if (characters > remainingCharacters - retained)
                throw new FilterBudgetException("aggregate-text-limit", isAggregate: true);
            retained += characters;
            rules.Add(rule);
        }
    }

    private static ThunderbirdFilterRule? ReadRule(
        string file,
        IReadOnlyDictionary<string, List<string>> fields,
        int order, IReadOnlyList<string> fileVersionValues, CancellationToken cancellationToken)
    {
        if (!TryFirst(fields, "name", out var name, cancellationToken))
        {
            if (fields.ContainsKey("name"))
                throw new FormatException("Filter rule has no name.");
            // Only the known file preamble may exist outside a named rule.
            foreach (var (key, values) in fields)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Retain version evidence even when unsupported or duplicated;
                // named rules from this file will be held rather than guessed.
                if (!key.Equals("version", StringComparison.OrdinalIgnoreCase) &&
                    !(key.Equals("logging", StringComparison.OrdinalIgnoreCase) &&
                      values.Count == 1 && values[0] is "yes" or "no"))
                    throw new FormatException("Unsupported filter-file preamble.");
            }
            return null;
        }

        // Preserve historical identity normalization without trimming search text.
        name = name.Trim();

        var unsupportedReasons = new List<string>();
        if (fileVersionValues.Count != 1 || fileVersionValues[0] != "9")
            unsupportedReasons.Add("Missing, ambiguous or unsupported file version needs manual review; no historical version conversion was inferred.");
        foreach (var (key, values) in fields)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (key.ToLowerInvariant() is not ("name" or "enabled" or "type" or "description" or "condition" or "action" or "actionvalue"))
                unsupportedReasons.Add($"Rule field '{key}' needs manual review.");
            if (values.Count != 1)
                unsupportedReasons.Add($"Repeated rule field '{key}' needs manual review.");
        }
        var condition = ParseCondition(fields, unsupportedReasons, cancellationToken);
        var action = ParseAction(fields, unsupportedReasons, cancellationToken);
        var hasEnabled = TryFirst(fields, "enabled", out var enabledValue, cancellationToken);
        var enabled = hasEnabled && enabledValue.Equals("yes", StringComparison.OrdinalIgnoreCase);
        if (!hasEnabled || !(enabledValue.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                            enabledValue.Equals("no", StringComparison.OrdinalIgnoreCase)))
            unsupportedReasons.Add("Missing or unsupported enabled flag needs manual review.");
        if (!TryFirst(fields, "type", out var type, cancellationToken) || type is not ("1" or "16" or "17"))
            unsupportedReasons.Add("Missing or unsupported filter execution type needs manual review.");
        var typeValues = fields.TryGetValue("type", out var suppliedTypes)
            ? Array.AsReadOnly(suppliedTypes.ToArray()) : Array.AsReadOnly(Array.Empty<string>());
        uint? typeFlags = typeValues.Count == 1 && uint.TryParse(typeValues[0],
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsedFlags)
            ? parsedFlags : null;

        cancellationToken.ThrowIfCancellationRequested();
        return new ThunderbirdFilterRule(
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
            // This legacy field does not encode Thunderbird's executor-specific
            // MOVE continuation. MOVE and explicit multi-action rules remain held.
            StopProcessing: action.Kind == ThunderbirdFilterRuleActionKind.MoveToFolder,
            UnsupportedReason: string.Join("; ", unsupportedReasons.Distinct(StringComparer.OrdinalIgnoreCase)))
        {
            SourceFileVersionValues = fileVersionValues,
            ExecutionTypeValues = typeValues,
            ExecutionTypeFlags = typeFlags
        };
    }

    private static ParsedCondition ParseCondition(
        IReadOnlyDictionary<string, List<string>> fields,
        List<string> unsupportedReasons, CancellationToken cancellationToken)
    {
        if (!TryFirst(fields, "condition", out var conditionValue, cancellationToken))
        {
            unsupportedReasons.Add("No condition found.");
            return new ParsedCondition(ThunderbirdFilterRuleMatchField.AnyText, string.Empty);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var match = ConditionRegex.Match(conditionValue);
        cancellationToken.ThrowIfCancellationRequested();
        if (!match.Success)
        {
            unsupportedReasons.Add("Multiple or unsupported conditions need manual review.");
            return new ParsedCondition(ThunderbirdFilterRuleMatchField.AnyText,
                string.Empty);
        }

        var field = match.Groups["field"].Value.Trim();
        var conditionOperator = match.Groups["operator"].Value.Trim();
        // Search text is not a URI. Percent decoding would change a literal
        // condition, and local normalization cannot preserve edge whitespace.
        var pattern = match.Groups["value"].Value;
        if (pattern.StartsWith('"') || pattern.EndsWith('"'))
            unsupportedReasons.Add("Quoted condition text needs manual review.");
        if (!string.Equals(pattern, pattern.Trim(), StringComparison.Ordinal))
            unsupportedReasons.Add("Match text with leading or trailing whitespace needs manual review.");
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
                "from" => ThunderbirdFilterRuleMatchField.From,
                "to or cc" => ThunderbirdFilterRuleMatchField.To,
                "subject" => ThunderbirdFilterRuleMatchField.Subject,
                // Local To searches both recipient fields; Body searches only
                // the preview. Neither represents these narrower/full scopes.
                "to" or "cc" or "body" => UnsupportedField(field, unsupportedReasons),
                _ => UnsupportedField(field, unsupportedReasons)
            },
            pattern);
    }

    private static ParsedAction ParseAction(
        IReadOnlyDictionary<string, List<string>> fields,
        List<string> unsupportedReasons, CancellationToken cancellationToken)
    {
        if (!TryFirst(fields, "action", out var actionValue, cancellationToken))
        {
            unsupportedReasons.Add("No action found.");
            return new ParsedAction(ThunderbirdFilterRuleActionKind.MarkRead, null, null);
        }

        TryFirst(fields, "actionValue", out var rawActionTarget, cancellationToken);
        var needsTarget = actionValue.Equals("move to folder", StringComparison.OrdinalIgnoreCase);
        if (needsTarget)
            unsupportedReasons.Add("Move execution has conditional stop behavior that the local rule evaluator cannot yet represent; set up and review this rule manually.");
        if (needsTarget && string.IsNullOrWhiteSpace(rawActionTarget))
            unsupportedReasons.Add("Move action has no destination.");
        if (needsTarget && !string.Equals(rawActionTarget, rawActionTarget.Trim(), StringComparison.Ordinal))
            unsupportedReasons.Add("Move destination has leading or trailing whitespace.");
        if (!needsTarget && fields.ContainsKey("actionValue"))
            unsupportedReasons.Add("Action parameters need manual review.");
        return actionValue.ToLowerInvariant() switch
        {
            "mark read" => new ParsedAction(ThunderbirdFilterRuleActionKind.MarkRead, null, null),
            "mark flagged" => new ParsedAction(ThunderbirdFilterRuleActionKind.Flag, null, null),
            "move to folder" => new ParsedAction(
                ThunderbirdFilterRuleActionKind.MoveToFolder,
                // Segment before decoding so an encoded slash remains part of
                // the folder display name, rather than becoming another level.
                LastRuleTargetSegment(rawActionTarget, cancellationToken),
                rawActionTarget),
            // Thunderbird tag keys have no proven local label identity mapping.
            "addtag" or "add tag" or "label" => UnsupportedAction(actionValue, unsupportedReasons),
            _ => UnsupportedAction(actionValue, unsupportedReasons)
        };
    }

    private static bool IsSupportedOperator(string conditionOperator) =>
        conditionOperator.Equals("contains", StringComparison.OrdinalIgnoreCase);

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

    private static string LastRuleTargetSegment(string value, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Replace('\\', '/');
        var end = normalized.Length;
        while (end > 0 && normalized[end - 1] == '/')
        {
            if ((end & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            end--;
        }
        var start = end;
        while (start > 0 && normalized[start - 1] != '/')
        {
            if ((start & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            start--;
        }
        cancellationToken.ThrowIfCancellationRequested();
        var segment = end == 0 ? normalized : normalized[start..end];
        return DecodeThunderbirdValue(segment);
    }

    private static bool TryFirst(
        IReadOnlyDictionary<string, List<string>> fields,
        string key,
        out string value, CancellationToken cancellationToken)
    {
        if (fields.TryGetValue(key, out var values))
        {
            foreach (var item in values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(item)) { value = item; return true; }
            }
        }

        value = string.Empty;
        return false;
    }

    private static void AddValue(
        Dictionary<string, List<string>> fields,
        string key,
        string value, ThunderbirdFilterRuleLimits limits, ref int valueCount)
    {
        if (key.Length > limits.MaximumFieldCharacters || value.Length > limits.MaximumFieldCharacters)
            throw new FilterBudgetException("field-character-limit", isAggregate: false);
        if (valueCount >= limits.MaximumValuesPerRule)
            throw new FilterBudgetException("rule-value-limit", isAggregate: false);
        if (!fields.TryGetValue(key, out var values))
        {
            if (fields.Count >= limits.MaximumFieldsPerRule)
                throw new FilterBudgetException("rule-field-limit", isAggregate: false);
            values = [];
            fields[key] = values;
        }

        values.Add(value);
        valueCount++;
    }

    private static long RetainedCharacters(ThunderbirdFilterRule rule) =>
        (long)rule.SourceId.Length + rule.SourceFile.Length + rule.Name.Length + rule.Pattern.Length +
        (rule.TargetName?.Length ?? 0) + (rule.TargetProviderPath?.Length ?? 0) + rule.UnsupportedReason.Length +
        rule.SourceFileVersionValues.Sum(value => (long)value.Length) +
        rule.ExecutionTypeValues.Sum(value => (long)value.Length);

    private sealed record ParsedFile(List<ThunderbirdFilterRule> Rules, long RetainedCharacters);

    private sealed class FilterBudgetException(string code, bool isAggregate) : Exception(code)
    {
        public string Code { get; } = code;
        public bool IsAggregate { get; } = isAggregate;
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

    private static string Unescape(string value, CancellationToken cancellationToken)
    {
        var decoded = new System.Text.StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var character = value[index];
            if (character == '\\')
            {
                if (++index == value.Length || value[index] is not ('\\' or '"'))
                    throw new FormatException("Unsupported filter string escape.");
                character = value[index];
            }
            decoded.Append(character);
        }
        return decoded.ToString();
    }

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
