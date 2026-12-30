using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Domain;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum MailRuleMatchField
{
    From,
    To,
    Subject,
    Preview,
    AnyText,
    ExactFutureListId
}

public enum MailRuleActionKind
{
    MarkRead,
    Flag,
    MoveToFolder,
    ApplyLabel
}

public sealed record MailRuleDefinition(
    string Id,
    string Name,
    int Order,
    bool IsEnabled,
    MailRuleMatchField MatchField,
    string Pattern,
    MailRuleActionKind ActionKind,
    string? TargetId,
    string? TargetName,
    string? TargetProviderPath,
    string? TargetAccountId,
    bool StopProcessing)
{
    /// <summary>Null retains all-visible-account behavior; a value matches only this exact local account.</summary>
    public string? MatchAccountId { get; init; }
    /// <summary>Null preserves legacy scope; an empty list matches nothing. IDs never expand to new folders.</summary>
    public IReadOnlyList<string>? MatchFolderIds { get; init; }
    /// <summary>New Thunderbird imports require this durable active source run; null is legacy/user scope.</summary>
    public string? ThunderbirdImportRunFingerprint { get; init; }
    /// <summary>Creation identity for a future Thunderbird import; null is historical/unproven.</summary>
    public string? ThunderbirdImportCreationToken { get; init; }
    /// <summary>Monotonic file-local custody. Once revoked, an editor cannot restore it.</summary>
    public bool ThunderbirdImportCustody { get; init; }
    /// <summary>Saved future-only intent; this immutable value grants no activation or provider authority.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MailFutureListRoutingScope? FutureListRoutingScope { get; init; }
}

public sealed record MailRulePreview(
    string RuleId,
    string RuleName,
    int RuleOrder,
    string MessageId,
    string AccountId,
    string Subject,
    MailRuleActionKind ActionKind,
    string? TargetId,
    string? TargetName,
    string? TargetProviderPath,
    string Summary,
    bool HasConflict,
    string Conflict)
{
    internal MailRuleDefinition? RuleSnapshot { get; init; }
    internal WellKnownFolder? TargetFolderKind { get; init; }
}

public sealed record MailRuleDocument(
    int SchemaVersion,
    DateTimeOffset ExportedAtUtc,
    IReadOnlyList<MailRuleDefinition> Rules)
{
    /// <summary>Required in schema 4; a fresh generation for each local publication.</summary>
    public string? Generation { get; init; }
}

public sealed record MailRuleImportExportResult(
    int RuleCount,
    string Path,
    string Message);

public sealed partial class MailRuleService
{
    public const int CurrentSchemaVersion = 7;
    public const int MaximumFolderScopeCount = 20_000;
    internal const int MaximumFolderScopeCharacters = 2 * 1024 * 1024;

    public static PreferenceContract<MailRuleDefinition[]> Contract { get; } =
        new(
            "mail-rules",
            [],
            PreferenceScope.Workspace,
            PreferenceCommitMode.PreviewThenApply,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.Redacted,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Preview |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport |
            PreferenceLifecycleCapability.Export,
            "Mail rules changed",
            PreferenceDataKind.UserAuthoredCollection);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly EncryptedPrivateJsonFileStore rulesFileStore;

    public MailRuleService(IPlatformServices platformServices,
        Func<Tapal.Data.Store.IMailFutureRoutingLedgerStore>? futureRoutingStoreFactory=null,
        Func<Tapal.Core.Contracts.IRetainedMailFutureRoutingObservationIssuer>? futureRoutingAccountIssuerFactory=null)
    {
        this.futureRoutingStoreFactory=futureRoutingStoreFactory;
        this.futureRoutingAccountIssuerFactory=futureRoutingAccountIssuerFactory;

        DefaultRulesPath = Path.GetFullPath(Path.Combine(platformServices.Paths.ConfigDirectory, "tapal-mail-rules.json"));
        DefaultExchangePath = Path.GetFullPath(Path.Combine(platformServices.Paths.ConfigDirectory, "tapal-mail-rules-export.json"));
        rulesFileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            DefaultRulesPath,
            "tapal.mail-rules.key.v1",
            "Tapal.MailRules.v1",
            actualProfileOwner: this);
    }

    public string DefaultRulesPath { get; }

    public string DefaultExchangePath { get; }

    public Task<IReadOnlyList<MailRuleDefinition>> LoadAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => Task.Run(() => LoadAsyncProfileDocumentCore1(cancellationToken), cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<MailRuleDefinition>> LoadAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        var ownership = await MailRuleDocumentLease.AcquireAsync(DefaultRulesPath, cancellationToken, this);
        Exception? primary = null;
        try
        {
            using var profileDocumentExecution = ownership.EnterProfileExecution();
            var document = await LoadDocumentUnderLeaseAsync(cancellationToken);
            return document is null ? [] : Normalize(document.Rules);
        }
        catch (Exception error) { primary = error; throw; }
        finally { await DisposeRuleOwnershipAsync(ownership, primary); }
    }

    /// <summary>
    /// Fresh-read guard for one previewed action. This does not lock the rule file
    /// against a change after the read or fence a subsequent mail-store mutation.
    /// </summary>
    internal Task<bool> IsCurrentForApplyAsync(MailRuleDefinition snapshot, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => Task.Run(() => IsCurrentForApplyAsyncProfileDocumentCore2(snapshot, cancellationToken), cancellationToken), cancellationToken);

    private async Task<bool> IsCurrentForApplyAsyncProfileDocumentCore2(MailRuleDefinition snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        if (!snapshot.IsEnabled || snapshot.MatchField == MailRuleMatchField.ExactFutureListId ||
            string.IsNullOrWhiteSpace(snapshot.Id) || !IsValidRule(snapshot))
            return false;

        // Preview snapshots and LoadAsync results are both normalized. An ID
        // collision in the current file is ambiguous, so neither row can act.
        MailRuleDefinition? persisted = null;
        foreach (var rule in await LoadAsync(cancellationToken))
        {
            if (!string.Equals(rule.Id, snapshot.Id, StringComparison.Ordinal)) continue;
            if (persisted is not null) return false;
            persisted = rule;
        }

        return persisted is { IsEnabled: true } && SameNormalizedApplyFingerprint(snapshot, persisted);
    }

    private static bool SameNormalizedApplyFingerprint(MailRuleDefinition left, MailRuleDefinition right) =>
        string.Equals(left.Id, right.Id, StringComparison.Ordinal) &&
        string.Equals(left.Name, right.Name, StringComparison.Ordinal) &&
        left.Order == right.Order &&
        left.IsEnabled == right.IsEnabled &&
        left.MatchField == right.MatchField &&
        left.FutureListRoutingScope == right.FutureListRoutingScope &&
        string.Equals(left.Pattern, right.Pattern, StringComparison.Ordinal) &&
        left.ActionKind == right.ActionKind &&
        string.Equals(left.TargetId, right.TargetId, StringComparison.Ordinal) &&
        string.Equals(left.TargetName, right.TargetName, StringComparison.Ordinal) &&
        string.Equals(left.TargetProviderPath, right.TargetProviderPath, StringComparison.Ordinal) &&
        string.Equals(left.TargetAccountId, right.TargetAccountId, StringComparison.Ordinal) &&
        left.StopProcessing == right.StopProcessing &&
        string.Equals(left.MatchAccountId, right.MatchAccountId, StringComparison.Ordinal) &&
        string.Equals(left.ThunderbirdImportRunFingerprint, right.ThunderbirdImportRunFingerprint, StringComparison.Ordinal) &&
        (left.MatchFolderIds is null
            ? right.MatchFolderIds is null
            : right.MatchFolderIds is not null &&
              left.MatchFolderIds.SequenceEqual(right.MatchFolderIds, StringComparer.Ordinal));

    /// <summary>
    /// Creates the private rules document only when it is absent. Existing
    /// documents must be edited with a freshly read mutation snapshot and
    /// <see cref="TrySaveMutationAsync"/>; an unversioned replacement could
    /// erase another import or editor change.
    /// </summary>
    public Task SaveAsync(
        IReadOnlyList<MailRuleDefinition> rules,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore3(rules, cancellationToken), cancellationToken);

    private async Task SaveAsyncProfileDocumentCore3(
        IReadOnlyList<MailRuleDefinition> rules, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var captured = CaptureRuleDescriptions(rules);
        await Task.Run(async () =>
        {
            var normalized = Normalize(captured);
            if (!await TrySaveMutationAsync(null, normalized, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException(
                    "Mail rules already exist. Read a mutation snapshot and conditionally save changes.");
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<MailRuleImportExportResult> ExportAsync(
        IReadOnlyList<MailRuleDefinition> rules,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ExportAsyncProfileDocumentCore4(rules, cancellationToken), cancellationToken);

    private async Task<MailRuleImportExportResult> ExportAsyncProfileDocumentCore4(
        IReadOnlyList<MailRuleDefinition> rules, CancellationToken cancellationToken)
    {
        var captured = CaptureRuleDescriptions(rules);
        return await Task.Run(async () =>
        {
            await WriteExchangeDocumentAsync(captured, cancellationToken).ConfigureAwait(false);
            return new MailRuleImportExportResult(captured.Count, DefaultExchangePath,
                $"Exported {captured.Count} mail rule(s).");
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<MailRuleImportExportResult> ImportAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => Task.Run(() => ImportAsyncProfileDocumentCore5(cancellationToken), cancellationToken), cancellationToken);

    private async Task<MailRuleImportExportResult> ImportAsyncProfileDocumentCore5(CancellationToken cancellationToken)
    {
        var expected = await ReadMutationSnapshotAsync(cancellationToken);
        return await TryImportAsync(expected, cancellationToken) ??
            throw new InvalidOperationException("Mail rules changed while importing the exchange document.");
    }

    public Task<MailRuleImportExportResult?> TryImportAsync(
        MailRuleMutationSnapshot? expected, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => Task.Run(() => TryImportAsyncProfileDocumentCore6(expected, cancellationToken), cancellationToken), cancellationToken);

    internal Task<MailRuleImportExportResult?> TryImportObservedAsync(
        MailRuleMutationSnapshot? expected, CancellationToken cancellationToken,
        ProfileDocumentMutationOwnership.MutationSettlement originalSettlement) =>
        ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this,
            () => Task.Run(() => TryImportAsyncProfileDocumentCore6(expected, cancellationToken), cancellationToken), cancellationToken, originalSettlement);

    private async Task<MailRuleImportExportResult?> TryImportAsyncProfileDocumentCore6(
        MailRuleMutationSnapshot? expected, CancellationToken cancellationToken)
    {
        if (!File.Exists(DefaultExchangePath))
        {
            throw new FileNotFoundException("Mail rules import file was not found.", DefaultExchangePath);
        }

        var text = await ProfileDocumentPhysicalFile.ReadAllTextAsync(DefaultExchangePath, cancellationToken);
        var document = DeserializeRuleExchangeDocument(text) ??
            throw new InvalidOperationException("Mail rules import file could not be read.");
        if (!IsSupportedDocument(document))
        {
            throw new InvalidDataException("The mail rules document has an unsupported schema or invalid rule scope.");
        }

        var rules = Normalize(document.Rules.Select(PortableFutureIntent).ToArray());
        if (!await TrySaveMutationAsync(expected, rules, cancellationToken)) return null;
        return new MailRuleImportExportResult(
            rules.Count,
            DefaultExchangePath,
            $"Imported {rules.Count} mail rule(s).");
    }

    public IReadOnlyList<MailRulePreview> Preview(
        IReadOnlyList<MailRuleDefinition> rules,
        IReadOnlyList<MailMessageSummary> messages,
        IReadOnlyDictionary<string, MailFolder> foldersById,
        IReadOnlyDictionary<string, MailLabel> labelsById,
        IReadOnlyDictionary<string, string?>? activeThunderbirdRuns = null,
        IReadOnlyDictionary<string, MailProviderKind>? providerKindsByAccount = null)
    {
        var previews = new List<MailRulePreview>();
        var terminalActions = new Dictionary<string, MailRulePreview>(StringComparer.Ordinal);
        var enabledRules = Normalize(rules).Where(rule => rule.IsEnabled && rule.MatchField != MailRuleMatchField.ExactFutureListId &&
                HasCurrentThunderbirdImportRun(rule, activeThunderbirdRuns))
            .Select(rule => (Rule: rule, FolderIds: rule.MatchFolderIds?.ToHashSet(StringComparer.Ordinal))).ToArray();
        foreach (var message in messages)
        {
            foreach (var (rule, folderIds) in enabledRules)
            {
                if (rule.MatchFolderIds is not null &&
                    (!foldersById.TryGetValue(message.FolderId, out var sourceFolder) ||
                     !string.Equals(sourceFolder.AccountId, message.AccountId, StringComparison.Ordinal))) continue;
                if (!Matches(rule, message, folderIds))
                {
                    continue;
                }

                var preview = BuildPreview(rule, message, foldersById, labelsById, terminalActions,
                    providerKindsByAccount is null ||
                    !providerKindsByAccount.TryGetValue(message.AccountId, out var providerKind) ||
                    providerKind == MailProviderKind.MicrosoftGraph);
                previews.Add(preview);
                if (!preview.HasConflict &&
                    preview.ActionKind is MailRuleActionKind.MoveToFolder)
                {
                    terminalActions[message.Id] = preview;
                }

                if (rule.StopProcessing)
                {
                    break;
                }
            }
        }

        return previews
            .OrderBy(preview => preview.RuleOrder)
            .ThenBy(preview => preview.Subject, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<MailRuleDefinition> Normalize(IEnumerable<MailRuleDefinition> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var captured = rules.Select(rule => rule is null
            ? throw new InvalidDataException("The mail rules contain a null rule.")
            : rule with { MatchFolderIds = CaptureFolderScope(rule.MatchFolderIds) }).ToArray();
        if (!captured.All(IsValidRule))
            throw new InvalidDataException("The mail rules contain an invalid rule or account scope.");
        return captured
            .Where(rule => !string.IsNullOrWhiteSpace(rule.Name))
            .OrderBy(rule => rule.Order)
            .ThenBy(rule => rule.Name, StringComparer.OrdinalIgnoreCase)
            .Select((rule, index) => rule with
            {
                Id = string.IsNullOrWhiteSpace(rule.Id) ? $"rule-{Guid.NewGuid():N}" : rule.Id,
                Name = rule.Name.Trim(),
                Order = index + 1,
                Pattern = rule.Pattern.Trim()
            })
            .ToArray();
    }

    private static bool IsSupportedDocument(MailRuleDocument document) =>
        (document.SchemaVersion is >= 1 and <= CurrentSchemaVersion) &&
        (document.SchemaVersion < 4 || IsRuleGeneration(document.Generation)) &&
        document.Rules is not null && document.Rules.All(rule =>
            IsValidRule(rule) && (document.SchemaVersion >= 7 ||
                rule.MatchField != MailRuleMatchField.ExactFutureListId && rule.FutureListRoutingScope is null) &&
            (document.SchemaVersion != 1 || rule.MatchAccountId is null) &&
            (document.SchemaVersion >= 3 || rule.MatchFolderIds is null) &&
            (document.SchemaVersion >= 5 || rule.ThunderbirdImportRunFingerprint is null) &&
            (document.SchemaVersion >= 6 || rule.ThunderbirdImportCreationToken is null &&
                !rule.ThunderbirdImportCustody));

    private static bool IsValidRule(MailRuleDefinition? rule) =>
        rule is not null && rule.Id is not null && rule.Name is not null && rule.Pattern is not null &&
        Enum.IsDefined(rule.MatchField) && Enum.IsDefined(rule.ActionKind) && IsSupportedFutureDefinitionShape(rule) && IsValidScope(rule.MatchAccountId) &&
        (rule.MatchFolderIds is null || rule.MatchAccountId is not null && IsValidFolderScope(rule.MatchFolderIds)) &&
        (rule.ThunderbirdImportRunFingerprint is null ||
         rule.Id.StartsWith("thunderbird-rule-", StringComparison.Ordinal) &&
         rule.MatchAccountId is not null && rule.MatchFolderIds is not null &&
         IsThunderbirdRunFingerprint(rule.ThunderbirdImportRunFingerprint)) &&
        (rule.ThunderbirdImportCreationToken is null ||
         rule.ThunderbirdImportRunFingerprint is not null &&
         IsRuleGeneration(rule.ThunderbirdImportCreationToken)) &&
        (!rule.ThunderbirdImportCustody || rule.ThunderbirdImportCreationToken is not null);

    internal static bool RequiresThunderbirdImportRun(MailRuleDefinition rule) =>
        rule.ThunderbirdImportRunFingerprint is not null ||
        rule.MatchFolderIds is not null && rule.Id.StartsWith("thunderbird-rule-", StringComparison.Ordinal);

    internal static bool HasCurrentThunderbirdImportRun(MailRuleDefinition rule,
        IReadOnlyDictionary<string, string?>? activeRuns)
    {
        if (!RequiresThunderbirdImportRun(rule)) return true;
        return rule.MatchAccountId is { } account &&
            rule.ThunderbirdImportRunFingerprint is { } expected &&
            activeRuns is not null && activeRuns.TryGetValue(account, out var current) &&
            string.Equals(expected, current, StringComparison.Ordinal);
    }

    private static bool IsThunderbirdRunFingerprint(string value) =>
        value.Length == 24 && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsValidFolderScope(IReadOnlyList<string> folders)
    {
        if (folders.Count > MaximumFolderScopeCount) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long characters = 0;
        foreach (var folder in folders)
        {
            if (folder is null || folder.Length > 4096 || !IsValidScope(folder) || !seen.Add(folder)) return false;
            characters += folder.Length;
            if (characters > MaximumFolderScopeCharacters) return false;
        }
        return true;
    }

    private static IReadOnlyList<string>? CaptureFolderScope(IReadOnlyList<string>? folders)
    {
        if (folders is null) return null;
        var count = folders.Count;
        if (count > MaximumFolderScopeCount)
            throw new InvalidDataException("The rule folder scope exceeds its local limit.");
        var snapshot = new string[count];
        for (var index = 0; index < count; index++) snapshot[index] = folders[index];
        if (!IsValidFolderScope(snapshot)) throw new InvalidDataException("The rule folder scope is invalid.");
        Array.Sort(snapshot, StringComparer.Ordinal);
        return Array.AsReadOnly(snapshot);
    }

    internal static bool MatchesScope(MailRuleDefinition rule, string accountId, string folderId,
        IReadOnlySet<string>? capturedFolderIds = null) =>
        (rule.MatchAccountId is null || string.Equals(rule.MatchAccountId, accountId, StringComparison.Ordinal)) &&
        (rule.MatchFolderIds is null || (capturedFolderIds?.Contains(folderId) ??
            rule.MatchFolderIds.Contains(folderId, StringComparer.Ordinal)));

    private static bool IsValidScope(string? scope)
    {
        if (scope is null) return true;
        if (string.IsNullOrWhiteSpace(scope) || !string.Equals(scope, scope.Trim(), StringComparison.Ordinal)) return false;
        for (var index = 0; index < scope.Length; index++)
        {
            if (char.IsControl(scope[index]) || char.IsLowSurrogate(scope[index])) return false;
            if (char.IsHighSurrogate(scope[index]) &&
                (++index == scope.Length || !char.IsLowSurrogate(scope[index]))) return false;
        }
        return true;
    }

    /// <summary>Shared creation/rollback fingerprint; null-scope legacy hashes stay byte-for-byte unchanged.</summary>
    internal static string FingerprintForImport(MailRuleDefinition rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (rule.MatchField == MailRuleMatchField.ExactFutureListId)
        {
            if (!IsValidRule(rule)) throw new InvalidDataException("The future-list definition is invalid.");
            return MailFutureRoutingLedgerStorageFormat.CreateOperationalFingerprint(rule.Id,
                rule.FutureListRoutingScope!, rule.StopProcessing);
        }
        rule = rule with { MatchFolderIds = CaptureFolderScope(rule.MatchFolderIds) };
        if (!IsValidRule(rule)) throw new InvalidDataException("Cannot fingerprint an invalid rule or account scope.");
        var legacyHash = LocalImportFingerprint.ForCanonicalText(string.Join(
            '\u001f',
            rule.Id,
            rule.Name,
            rule.Order.ToString(System.Globalization.CultureInfo.InvariantCulture),
            rule.IsEnabled ? "1" : "0",
            rule.MatchField.ToString(),
            rule.Pattern,
            rule.ActionKind.ToString(),
            rule.TargetId ?? string.Empty,
            rule.TargetName ?? string.Empty,
            rule.TargetProviderPath ?? string.Empty,
            rule.TargetAccountId ?? string.Empty,
            rule.StopProcessing ? "1" : "0"));
        if (rule.MatchAccountId is not { } scope) return legacyHash;
        // The legacy hash is fixed length; the final field carries its UTF-16
        // length explicitly. No account-ID delimiter can alter this encoding.
        var accountHash = LocalImportFingerprint.ForCanonicalText("tapal-rule-account-scope-v2\n" + legacyHash + "\n" +
            scope.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + scope);
        if (rule.MatchFolderIds is null) return accountHash;
        var folderEncoding = new System.Text.StringBuilder("tapal-rule-folder-scope-v3\n" + accountHash + "\n");
        folderEncoding.Append(rule.MatchFolderIds.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':');
        foreach (var folderId in rule.MatchFolderIds)
            folderEncoding.Append(folderId.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':').Append(folderId);
        var folderHash = LocalImportFingerprint.ForCanonicalText(folderEncoding.ToString());
        if (rule.ThunderbirdImportRunFingerprint is null) return folderHash;
        var runHash = LocalImportFingerprint.ForCanonicalText("tapal-rule-thunderbird-run-v5\n" + folderHash + "\n" +
            rule.ThunderbirdImportRunFingerprint);
        if (rule.ThunderbirdImportCreationToken is null) return runHash;
        return LocalImportFingerprint.ForCanonicalText("tapal-rule-thunderbird-custody-v6\n" + runHash + "\n" +
            rule.ThunderbirdImportCreationToken + "\n" + (rule.ThunderbirdImportCustody ? "1" : "0"));
    }

    private async Task WriteExchangeDocumentAsync(
        IReadOnlyList<MailRuleDefinition> rules,
        CancellationToken cancellationToken)
    {
        var document = NewDocument(rules);
        _ = FingerprintRuleDocument(document, MaximumRulesFileBytes); // Original bounded strict field stream before JSON growth.
        await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
            DefaultExchangePath,
            AppJsonSerializer.Serialize(document, JsonOptions) + Environment.NewLine,
            cancellationToken);
    }

    private static MailRuleDocument NewDocument(IReadOnlyList<MailRuleDefinition> rules) =>
        new(
            CurrentSchemaVersion,
            DateTimeOffset.UtcNow,
            Normalize(rules).Select(PortableFutureIntent).Select(rule => rule with
            {
                ThunderbirdImportCreationToken = null,
                ThunderbirdImportCustody = false
            }).ToArray()) { Generation = Guid.NewGuid().ToString("N") };

    private IReadOnlyList<RuleApplyActionProposal> PreviewFutureOriginalAction(IReadOnlyList<MailRuleDefinition> rules,
        MailMessageSummary message,MailProviderKind provider,IReadOnlyDictionary<string,MailFolder> folders,
        RuleOriginalFutureOrigin origin)
    {
        var matches=rules.Where(rule=>rule.IsEnabled && rule.MatchField==MailRuleMatchField.ExactFutureListId &&
            rule.FutureListRoutingScope==origin.Scope &&
            MailFutureRoutingLedgerStorageFormat.CreateOperationalFingerprint(rule.Id,origin.Scope,rule.StopProcessing)==origin.OperationalFingerprint)
            .Take(2).ToArray();
        if(matches.Length!=1 || provider!=MailProviderKind.ImapSmtp || message.AccountId!=origin.Scope.AccountId ||
            message.FolderId!=origin.Scope.SourceFolderId ||
            !ObservedMailingListIdentity.Comparer.Equals(origin.ObservedListId,origin.Scope.ObservedListId))
            return Array.Empty<RuleApplyActionProposal>();
        // Use the ORIGINAL target/action construction only, not Contains or the
        // manual matcher. The exact future source proof was established by Data.
        var rule=matches[0] with {TargetId=origin.Scope.DestinationFolderId,
            TargetProviderPath=origin.Scope.DestinationFolderProviderPath,TargetAccountId=origin.Scope.AccountId};
        var preview=BuildPreview(rule,message,folders,new Dictionary<string,MailLabel>(StringComparer.Ordinal),
            new Dictionary<string,MailRulePreview>(StringComparer.Ordinal),false);
        if(preview.HasConflict || preview.ActionKind!=MailRuleActionKind.MoveToFolder)
            return Array.Empty<RuleApplyActionProposal>();
        return Array.AsReadOnly(new[]{new RuleApplyActionProposal(preview.RuleId,preview.RuleName,preview.RuleOrder,
            RuleApplyActionKind.MoveToFolder,preview.TargetId,preview.TargetName,preview.TargetProviderPath,preview.TargetFolderKind)});
    }

    private static MailRulePreview BuildPreview(
        MailRuleDefinition rule,
        MailMessageSummary message,
        IReadOnlyDictionary<string, MailFolder> foldersById,
        IReadOnlyDictionary<string, MailLabel> labelsById,
        IReadOnlyDictionary<string, MailRulePreview> terminalActions,
        bool holdAfterMove)
    {
        var conflict = string.Empty;
        var targetName = rule.TargetName;
        var targetProviderPath = rule.TargetProviderPath;
        WellKnownFolder? targetFolderKind = null;

        if (rule.ActionKind == MailRuleActionKind.MoveToFolder)
        {
            if (string.IsNullOrWhiteSpace(rule.TargetId) ||
                !foldersById.TryGetValue(rule.TargetId, out var folder))
            {
                conflict = "Move target folder no longer exists.";
            }
            else if (!string.Equals(folder.AccountId, message.AccountId, StringComparison.Ordinal))
            {
                conflict = "Move target belongs to a different account.";
            }
            else if (terminalActions.TryGetValue(message.Id, out var earlierMove))
            {
                conflict = string.Equals(earlierMove.TargetId, folder.Id, StringComparison.Ordinal)
                    ? $"Earlier rule already moves this message to {folder.Name}."
                    : $"Earlier rule already moves this message to {earlierMove.TargetName}.";
            }
            else if (string.Equals(message.FolderId, folder.Id, StringComparison.Ordinal))
            {
                conflict = "Message is already in the move target folder.";
            }
            else
            {
                targetName = folder.Name;
                targetProviderPath = folder.ProviderPath ?? folder.Name;
                targetFolderKind = folder.Kind;
            }
        }
        else if (rule.ActionKind == MailRuleActionKind.ApplyLabel)
        {
            if (string.IsNullOrWhiteSpace(rule.TargetId) ||
                !labelsById.TryGetValue(rule.TargetId, out var label))
            {
                conflict = "Label/category target no longer exists.";
            }
            else if (!string.Equals(label.AccountId, message.AccountId, StringComparison.Ordinal))
            {
                conflict = "Label/category target belongs to a different account.";
            }
            else
            {
                targetName = label.Name;
                targetProviderPath = label.ProviderPath;
            }
        }

        // This Graph client uses ordinary message IDs. A MOVE may replace that
        // ID, so later queued actions cannot safely use the previewed ID. An
        // unknown preview provider is held until the store can identify it.
        if (string.IsNullOrEmpty(conflict) && holdAfterMove &&
            terminalActions.TryGetValue(message.Id, out var priorMove))
        {
            conflict = $"Earlier rule moves this message to {priorMove.TargetName}; the next provider message ID is unconfirmed.";
        }

        return new MailRulePreview(
            rule.Id,
            rule.Name,
            rule.Order,
            message.Id,
            message.AccountId,
            message.Subject,
            rule.ActionKind,
            rule.TargetId,
            targetName,
            targetProviderPath,
            SummaryFor(rule, message, targetName),
            HasConflict: !string.IsNullOrWhiteSpace(conflict),
            Conflict: conflict)
        {
            RuleSnapshot = rule,
            TargetFolderKind = targetFolderKind
        };
    }

    private static string SummaryFor(
        MailRuleDefinition rule,
        MailMessageSummary message,
        string? targetName) =>
        rule.ActionKind switch
        {
            MailRuleActionKind.MarkRead => $"{rule.Name}: mark '{message.Subject}' read",
            MailRuleActionKind.Flag => $"{rule.Name}: flag '{message.Subject}'",
            MailRuleActionKind.MoveToFolder => $"{rule.Name}: move '{message.Subject}' to {targetName ?? "missing folder"}",
            MailRuleActionKind.ApplyLabel => $"{rule.Name}: apply {targetName ?? "missing label"} to '{message.Subject}'",
            _ => $"{rule.Name}: act on '{message.Subject}'"
        };

    private static bool Matches(MailRuleDefinition rule, MailMessageSummary message, IReadOnlySet<string>? folderIds)
    {
        if (!MatchesScope(rule, message.AccountId, message.FolderId, folderIds)) return false;
        if (string.IsNullOrWhiteSpace(rule.Pattern))
        {
            return false;
        }

        var pattern = rule.Pattern.Trim();
        return rule.MatchField switch
        {
            MailRuleMatchField.From => Contains(message.From, pattern),
            MailRuleMatchField.To => message.To.Concat(message.Cc).Any(value => Contains(value, pattern)),
            MailRuleMatchField.Subject => Contains(message.Subject, pattern),
            MailRuleMatchField.Preview => Contains(message.BodyPreview, pattern),
            MailRuleMatchField.AnyText =>
                Contains(message.From, pattern) ||
                message.To.Concat(message.Cc).Any(value => Contains(value, pattern)) ||
                Contains(message.Subject, pattern) ||
                Contains(message.BodyPreview, pattern),
            _ => false
        };
    }

    private static bool Contains(string value, string pattern) =>
        value.Contains(pattern, StringComparison.OrdinalIgnoreCase);
}
