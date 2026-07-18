using System.Diagnostics;
using System.Xml.Linq;

namespace Tapal.Import.AppleMail;

public sealed record AppleMailRuleParseResult(
    IReadOnlyList<AppleMailRule> Rules,
    IReadOnlyList<string> Errors);

public sealed class AppleMailRuleParser
{
    private readonly AppleMailPlistTextReader plistReader;

    public AppleMailRuleParser()
        : this(new AppleMailPlistTextReader())
    {
    }

    public AppleMailRuleParser(AppleMailPlistTextReader plistReader)
    {
        this.plistReader = plistReader;
    }

    public async Task<AppleMailRuleParseResult> ParseAsync(
        IReadOnlyList<string> ruleFiles,
        CancellationToken cancellationToken)
    {
        var rules = new List<AppleMailRule>();
        var errors = new List<string>();
        foreach (var file in ruleFiles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var text = await plistReader.ReadXmlAsync(file, cancellationToken);
                rules.AddRange(ParseFile(file, text, rules.Count));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                errors.Add($"{file}: Apple Mail rule import skipped: {exception.Message}");
            }
        }

        return new AppleMailRuleParseResult(rules, errors);
    }

    private static IReadOnlyList<AppleMailRule> ParseFile(
        string file,
        string text,
        int orderOffset)
    {
        if (!text.TrimStart().StartsWith('<'))
        {
            throw new FormatException("Only XML Apple Mail rule plists are supported; binary plists need manual export/conversion.");
        }

        var document = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
        var rootValue = ParsePlistValue(document.Root?.Elements().FirstOrDefault() ??
            throw new FormatException("Apple Mail rule plist has no root value."));
        return FindRuleDictionaries(rootValue)
            .Select((rule, index) => ToRule(file, rule, orderOffset + index + 1))
            .Where(rule => rule is not null)
            .Select(rule => rule!)
            .ToArray();
    }

    private static AppleMailRule? ToRule(
        string file,
        IReadOnlyDictionary<string, object?> fields,
        int order)
    {
        var name = FirstString(fields, "RuleName", "name", "Name");
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var unsupportedReasons = new List<string>();
        var condition = ParseCondition(fields, unsupportedReasons);
        var action = ParseAction(fields, unsupportedReasons);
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
            IsEnabled: FirstBool(fields, true, "Active", "Enabled", "IsActive"),
            MatchField: condition.Field,
            Pattern: condition.Pattern,
            ActionKind: action.Kind,
            TargetName: action.TargetName,
            TargetProviderPath: action.TargetProviderPath,
            StopProcessing: FirstBool(fields, true, "StopEvaluatingRules", "StopProcessing", "ShouldStopEvaluatingRules"),
            UnsupportedReason: string.Join("; ", unsupportedReasons.Distinct(StringComparer.OrdinalIgnoreCase)));
    }

    private static ParsedCondition ParseCondition(
        IReadOnlyDictionary<string, object?> fields,
        List<string> unsupportedReasons)
    {
        var criteria = FirstArray(fields, "Criteria", "RuleCriteria", "criteria");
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

        var header = FirstString(criterion, "Header", "Field", "CriterionType", "CriteriaHeader");
        var qualifier = FirstString(criterion, "Qualifier", "Operator", "Comparator");
        var pattern = FirstString(criterion, "Expression", "Value", "Pattern", "Criterion");
        if (string.IsNullOrWhiteSpace(pattern))
        {
            unsupportedReasons.Add("Criterion has no match text.");
        }

        if (!string.IsNullOrWhiteSpace(qualifier) && !IsSupportedQualifier(qualifier))
        {
            unsupportedReasons.Add($"Criterion qualifier '{qualifier}' needs manual review.");
        }

        return new ParsedCondition(
            header.ToLowerInvariant() switch
            {
                "from" or "sender" => AppleMailRuleMatchField.From,
                "to" or "cc" or "to or cc" or "any recipient" or "recipient" => AppleMailRuleMatchField.To,
                "subject" => AppleMailRuleMatchField.Subject,
                "body" or "message content" or "content" => AppleMailRuleMatchField.Body,
                _ => UnsupportedField(header, unsupportedReasons)
            },
            DecodeValue(pattern));
    }

    private static ParsedAction ParseAction(
        IReadOnlyDictionary<string, object?> fields,
        List<string> unsupportedReasons)
    {
        var candidates = new List<ParsedAction>();
        if (FirstBool(fields, false, "ShouldTransferMessage", "TransferMessage", "MoveMessage") ||
            !string.IsNullOrWhiteSpace(FirstString(fields, "TransferMessageDestination", "Mailbox", "Destination")))
        {
            var target = FirstString(fields, "TransferMessageDestination", "Mailbox", "Destination");
            candidates.Add(new ParsedAction(AppleMailRuleActionKind.MoveToFolder, LastRuleTargetSegment(target), target));
        }

        if (FirstBool(fields, false, "ShouldMarkAsRead", "MarkAsRead", "MarkRead"))
        {
            candidates.Add(new ParsedAction(AppleMailRuleActionKind.MarkRead, null, null));
        }

        if (FirstBool(fields, false, "ShouldFlagMessage", "FlagMessage", "MarkFlagged", "Flagged"))
        {
            candidates.Add(new ParsedAction(AppleMailRuleActionKind.Flag, null, null));
        }

        candidates.AddRange(ParseActionArray(FirstArray(fields, "Actions", "RuleActions", "actions"), unsupportedReasons));
        if (candidates.Count == 1)
        {
            return candidates[0];
        }

        unsupportedReasons.Add(candidates.Count == 0
            ? "No supported action found."
            : "Multiple actions need manual review.");
        return candidates.FirstOrDefault() ?? new ParsedAction(AppleMailRuleActionKind.MarkRead, null, null);
    }

    private static IReadOnlyList<ParsedAction> ParseActionArray(
        IReadOnlyList<object?> actions,
        List<string> unsupportedReasons)
    {
        var parsed = new List<ParsedAction>();
        foreach (var actionValue in actions)
        {
            if (actionValue is not IReadOnlyDictionary<string, object?> action)
            {
                unsupportedReasons.Add("Action format needs manual review.");
                continue;
            }

            var type = FirstString(action, "ActionType", "Type", "Name", "Action");
            var target = FirstString(action, "Destination", "Mailbox", "Target", "Value");
            switch (type.ToLowerInvariant())
            {
                case "mark read":
                case "markasread":
                case "mark read action":
                    parsed.Add(new ParsedAction(AppleMailRuleActionKind.MarkRead, null, null));
                    break;
                case "flag":
                case "flag message":
                case "mark flagged":
                    parsed.Add(new ParsedAction(AppleMailRuleActionKind.Flag, null, null));
                    break;
                case "move":
                case "move message":
                case "transfer message":
                case "transfer":
                    parsed.Add(new ParsedAction(AppleMailRuleActionKind.MoveToFolder, LastRuleTargetSegment(target), target));
                    break;
                default:
                    unsupportedReasons.Add($"Action '{type}' needs manual review.");
                    break;
            }
        }

        return parsed;
    }

    private static bool IsSupportedQualifier(string qualifier)
    {
        var normalized = qualifier.Replace("_", " ", StringComparison.Ordinal).Trim();
        return normalized.Equals("contains", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("is equal to", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("is", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("begins with", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("ends with", StringComparison.OrdinalIgnoreCase);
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

    private static IEnumerable<IReadOnlyDictionary<string, object?>> FindRuleDictionaries(object? value)
    {
        if (value is IReadOnlyDictionary<string, object?> dictionary)
        {
            if (!string.IsNullOrWhiteSpace(FirstString(dictionary, "RuleName", "name", "Name")) &&
                (dictionary.ContainsKey("Criteria") ||
                 dictionary.ContainsKey("RuleCriteria") ||
                 dictionary.ContainsKey("Actions") ||
                 dictionary.ContainsKey("ShouldTransferMessage") ||
                 dictionary.ContainsKey("ShouldMarkAsRead") ||
                 dictionary.ContainsKey("ShouldFlagMessage")))
            {
                yield return dictionary;
            }

            foreach (var child in dictionary.Values.SelectMany(FindRuleDictionaries))
            {
                yield return child;
            }
        }
        else if (value is IReadOnlyList<object?> list)
        {
            foreach (var child in list.SelectMany(FindRuleDictionaries))
            {
                yield return child;
            }
        }
    }

    private static object? ParsePlistValue(XElement element)
    {
        return element.Name.LocalName switch
        {
            "dict" => ParseDict(element),
            "array" => element.Elements().Select(ParsePlistValue).ToArray(),
            "string" => element.Value,
            "integer" => element.Value,
            "real" => element.Value,
            "date" => element.Value,
            "true" => true,
            "false" => false,
            _ => element.Value
        };
    }

    private static Dictionary<string, object?> ParseDict(XElement element)
    {
        var dictionary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        string? key = null;
        foreach (var child in element.Elements())
        {
            if (child.Name.LocalName == "key")
            {
                key = child.Value;
                continue;
            }

            if (key is null)
            {
                continue;
            }

            dictionary[key] = ParsePlistValue(child);
            key = null;
        }

        return dictionary;
    }

    private static IReadOnlyList<object?> FirstArray(
        IReadOnlyDictionary<string, object?> fields,
        params string[] keys)
    {
        foreach (var key in keys)
        {
            if (fields.TryGetValue(key, out var value) && value is IReadOnlyList<object?> list)
            {
                return list;
            }
        }

        return [];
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

    private static bool FirstBool(
        IReadOnlyDictionary<string, object?> fields,
        bool fallback,
        params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!fields.TryGetValue(key, out var value))
            {
                continue;
            }

            if (value is bool boolValue)
            {
                return boolValue;
            }

            var text = value?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            if (text.Equals("YES", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("1", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (text.Equals("NO", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("0", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return fallback;
    }

    private static string LastRuleTargetSegment(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = DecodeValue(value)
            .Replace('\\', '/')
            .TrimEnd('/');
        var segment = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? normalized;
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
        string? TargetProviderPath);
}

public class AppleMailPlistTextReader
{
    public virtual async Task<string> ReadXmlAsync(
        string file,
        CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(file, cancellationToken);
        if (IsXml(bytes))
        {
            return System.Text.Encoding.UTF8.GetString(bytes);
        }

        if (IsBinaryPlist(bytes))
        {
            return await ConvertBinaryPlistAsync(file, cancellationToken);
        }

        throw new FormatException("Apple Mail rule plist is neither XML nor binary plist.");
    }

    private static bool IsXml(IReadOnlyList<byte> bytes)
    {
        var index = 0;
        while (index < bytes.Count)
        {
            var value = bytes[index];
            if (value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                index++;
                continue;
            }

            return value == (byte)'<';
        }

        return false;
    }

    private static bool IsBinaryPlist(IReadOnlyList<byte> bytes)
    {
        ReadOnlySpan<byte> binaryHeader = "bplist"u8;
        if (bytes.Count < binaryHeader.Length)
        {
            return false;
        }

        for (var index = 0; index < binaryHeader.Length; index++)
        {
            if (bytes[index] != binaryHeader[index])
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<string> ConvertBinaryPlistAsync(
        string file,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsMacOS() || !File.Exists("/usr/bin/plutil"))
        {
            throw new FormatException("Binary Apple Mail rule plists require macOS plutil conversion; convert the plist to XML and retry.");
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("/usr/bin/plutil")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.StartInfo.ArgumentList.Add("-convert");
        process.StartInfo.ArgumentList.Add("xml1");
        process.StartInfo.ArgumentList.Add("-o");
        process.StartInfo.ArgumentList.Add("-");
        process.StartInfo.ArgumentList.Add(file);

        if (!process.Start())
        {
            throw new FormatException("Could not start macOS plutil to convert binary Apple Mail rules.");
        }

        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output) || !output.TrimStart().StartsWith('<'))
        {
            var reason = string.IsNullOrWhiteSpace(error) ? "plutil returned no XML output." : error.Trim();
            throw new FormatException($"Binary Apple Mail rule plist conversion failed: {reason}");
        }

        return output;
    }
}
