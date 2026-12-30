using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed record LocalImportRollbackPreview(
    string RunFingerprint,
    ImportRunKind Kind,
    ImportRunOutcome Outcome,
    int MessageCount,
    int ContactCount,
    int RuleCount,
    int IdentityCount,
    int PlannedCount,
    int CommittedCount,
    DateTimeOffset UpdatedAtUtc)
{
    public int TotalCount => MessageCount + ContactCount + RuleCount + IdentityCount;
    // Receipt hints only. The store must verify current creation ownership and
    // content atomically before any message is actually removed.
    public int EligibleMessageCount { get; init; }
    public int UnverifiedMessageCount => MessageCount - EligibleMessageCount;
    public bool IsClosureOnly { get; init; }
}

public sealed record LocalImportRollbackResult(
    int RemovedCount,
    int AlreadyMissingCount,
    int PreservedChangedCount,
    int MessageCount,
    int ContactCount,
    int RuleCount,
    int IdentityCount)
{
    public int PreservedUnverifiedMessageCount { get; init; }
    public int PreservedUnverifiedContactCount { get; init; }
    public int PreservedUnverifiedIdentityCount { get; init; }
    public int PreservedCount => PreservedChangedCount + PreservedUnverifiedMessageCount +
        PreservedUnverifiedContactCount + PreservedUnverifiedIdentityCount;
}

public sealed class LocalImportRollbackService
{
    private readonly ILocalMailStore localStore;
    private readonly LocalIdentityStore localIdentityStore;
    private readonly MailRuleService mailRuleService;
    private readonly ImportRunOutcomeStore outcomeStore;
    private readonly LocalImportMessageRollbackLimits messageRollbackLimits;
    private readonly SemaphoreSlim rollbackGate = new(1, 1);

    public LocalImportRollbackService(
        ILocalMailStore localStore,
        LocalIdentityStore localIdentityStore,
        MailRuleService mailRuleService,
        ImportRunOutcomeStore outcomeStore,
        LocalImportMessageRollbackLimits? messageRollbackLimits = null)
    {
        this.localStore = localStore;
        this.localIdentityStore = localIdentityStore;
        this.mailRuleService = mailRuleService;
        this.outcomeStore = outcomeStore;
        this.messageRollbackLimits = messageRollbackLimits ?? LocalImportMessageRollbackLimits.Default;
    }

    public async Task<LocalImportRollbackPreview?> GetLatestPreviewAsync(
        CancellationToken cancellationToken)
    {
        var ownership = await localStore.ListLocalImportOwnershipSummariesAsync(256, cancellationToken);
        if (ownership.Count == 0)
        {
            return null;
        }

        var outcomes = (await outcomeStore.ListAsync(cancellationToken))
            .Where(state => state.Outcome != ImportRunOutcome.Running && state.RolledBackAtUtc is null)
            .ToDictionary(state => state.RunFingerprint, StringComparer.Ordinal);
        foreach (var summary in ownership)
        {
            if (!outcomes.TryGetValue(summary.RunFingerprint, out var outcome))
            {
                continue;
            }

            var items = await localStore.ListLocalImportOwnedItemsAsync(summary.RunFingerprint, cancellationToken);
            var active = items.Where(IsActive).ToArray();
            var closureOnly = active.Length == 0 && items.Count > 0 &&
                items.All(item => item.State is LocalImportOwnedItemState.RolledBack or LocalImportOwnedItemState.Preserved);
            if (active.Length == 0 && !closureOnly)
            {
                continue;
            }

            return new LocalImportRollbackPreview(
                summary.RunFingerprint,
                outcome.Kind,
                outcome.Outcome,
                active.Count(item => item.Kind == LocalImportOwnedItemKind.Message),
                active.Count(item => item.Kind == LocalImportOwnedItemKind.Contact),
                active.Count(item => item.Kind == LocalImportOwnedItemKind.Rule),
                active.Count(item => item.Kind == LocalImportOwnedItemKind.Identity),
                summary.PlannedCount,
                summary.CommittedCount,
                summary.UpdatedAtUtc)
            {
                EligibleMessageCount = active.Count(IsMessageVerificationCandidate),
                IsClosureOnly = closureOnly
            };
        }

        return null;
    }

    public async Task<LocalImportRollbackResult> RollbackAsync(
        string runFingerprint,
        CancellationToken cancellationToken,
        bool closureOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runFingerprint);
        await rollbackGate.WaitAsync(cancellationToken);
        try
        {
            var outcome = (await outcomeStore.ListAsync(cancellationToken)).FirstOrDefault(state =>
                string.Equals(state.RunFingerprint, runFingerprint, StringComparison.Ordinal));
            if (outcome is null || outcome.Outcome == ImportRunOutcome.Running || outcome.RolledBackAtUtc is not null)
            {
                throw new InvalidOperationException("This import run is not available for rollback.");
            }

            var items = (await localStore.ListLocalImportOwnedItemsAsync(runFingerprint, cancellationToken))
                .Where(IsActive)
                .ToArray();
            if (closureOnly && items.Length > 0)
                throw new InvalidOperationException("This import has active items again. Refresh its review before deciding whether to remove them.");
            // Hold this generation before any rollback mutation, including
            // partial/uncertain outcomes. A different run has distinct rule IDs.
            if (outcome.Kind == ImportRunKind.Thunderbird)
                await localStore.InvalidateThunderbirdImportRunAsync(runFingerprint, cancellationToken);
            var rulesSnapshot = items.Any(item => item.Kind == LocalImportOwnedItemKind.Rule)
                ? await mailRuleService.ReadMutationSnapshotAsync(cancellationToken) : null;
            var currentRules = rulesSnapshot?.Rules.ToList() ?? new List<MailRuleDefinition>();
            var removable = new List<LocalImportOwnedItem>();
            var alreadyMissing = new List<LocalImportOwnedItem>();
            var preserved = new List<LocalImportOwnedItem>();
            var unsupportedMessageReceipts = new List<LocalImportOwnedItem>();
            var removedMessages = 0;
            var missingMessages = 0;
            var changedMessages = 0;
            var unverifiedMessages = 0;
            var removedContacts = 0;
            var missingContacts = 0;
            var changedContacts = 0;
            var unverifiedContacts = 0;
            var removedIdentities = 0;
            var missingIdentities = 0;
            var changedIdentities = 0;
            var unverifiedIdentities = 0;

            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.Kind == LocalImportOwnedItemKind.Message)
                {
                    LocalImportMessageRollbackDisposition disposition;
                    try
                    {
                        disposition = await localStore.RollbackOwnedImportMessageAsync(
                            item, messageRollbackLimits, DateTimeOffset.UtcNow, cancellationToken);
                    }
                    catch (NotSupportedException)
                    {
                        // A store without the atomic command can only preserve
                        // the receipt. Never fall back to generic message delete.
                        cancellationToken.ThrowIfCancellationRequested();
                        unsupportedMessageReceipts.Add(item);
                        continue;
                    }

                    // The store already transitioned each successful receipt in
                    // the same transaction as its message decision. Do not CAS it
                    // again through the legacy generic receipt API.
                    switch (disposition)
                    {
                        case LocalImportMessageRollbackDisposition.Removed:
                            removedMessages++;
                            break;
                        case LocalImportMessageRollbackDisposition.AlreadyMissing:
                            missingMessages++;
                            break;
                        case LocalImportMessageRollbackDisposition.PreservedChanged:
                            changedMessages++;
                            break;
                        case LocalImportMessageRollbackDisposition.PreservedUnverified:
                            unverifiedMessages++;
                            break;
                        case LocalImportMessageRollbackDisposition.ReceiptChanged:
                            throw new InvalidOperationException("A message import receipt changed while rollback was running. Review the remaining items before retrying.");
                        default:
                            throw new InvalidOperationException("The store returned an unsupported message rollback result.");
                    }
                    continue;
                }
                if (item.Kind == LocalImportOwnedItemKind.Contact)
                {
                    LocalImportContactRollbackDisposition disposition;
                    try
                    {
                        disposition = await localStore.RollbackOwnedImportContactAsync(
                            item, DateTimeOffset.UtcNow, cancellationToken);
                    }
                    catch (NotSupportedException)
                    {
                        await SetTerminalStateAsync(item, LocalImportOwnedItemState.Preserved, cancellationToken);
                        unverifiedContacts++;
                        continue;
                    }

                    switch (disposition)
                    {
                        case LocalImportContactRollbackDisposition.Removed:
                            removedContacts++;
                            break;
                        case LocalImportContactRollbackDisposition.AlreadyMissing:
                            missingContacts++;
                            break;
                        case LocalImportContactRollbackDisposition.PreservedChanged:
                            changedContacts++;
                            break;
                        case LocalImportContactRollbackDisposition.PreservedUnverified:
                            unverifiedContacts++;
                            break;
                        case LocalImportContactRollbackDisposition.ReceiptChanged:
                            throw new InvalidOperationException("A contact import receipt changed while rollback was running. Review the remaining items before retrying.");
                        default:
                            throw new InvalidOperationException("The store returned an unsupported contact rollback result.");
                    }
                    continue;
                }
                if (item.Kind == LocalImportOwnedItemKind.Identity)
                {
                    // Claim the separate SQLite receipt before mutating the file.
                    // A crash after this point leaves a conservative Preserved
                    // receipt, never a retryable permission to remove a replacement.
                    await SetTerminalStateAsync(item, LocalImportOwnedItemState.Preserved, cancellationToken);
                    var disposition = await localIdentityStore.TryRemoveImportedIdentityAsync(item, cancellationToken);
                    if (disposition is LocalImportIdentityRollbackDisposition.Removed or
                        LocalImportIdentityRollbackDisposition.AlreadyMissing)
                    {
                        await SetTerminalStateAsync(item, LocalImportOwnedItemState.RolledBack,
                            cancellationToken, LocalImportOwnedItemState.Preserved);
                        if (disposition == LocalImportIdentityRollbackDisposition.Removed) removedIdentities++;
                        else missingIdentities++;
                    }
                    else
                    {
                        if (disposition == LocalImportIdentityRollbackDisposition.PreservedUnverified)
                            unverifiedIdentities++;
                        else
                            changedIdentities++;
                    }
                    continue;
                }
                // A planned Thunderbird receipt may follow an uncertain file
                // publication. Only an acknowledged committed receipt grants
                // selected rollback authority over a tokenized imported rule.
                if (item.Kind == LocalImportOwnedItemKind.Rule &&
                    item.RuleCreation is not null &&
                    item.State != LocalImportOwnedItemState.Committed)
                {
                    preserved.Add(item);
                    continue;
                }
                var currentFingerprint = CurrentRuleFingerprint(item, currentRules);
                if (currentFingerprint is null)
                {
                    alreadyMissing.Add(item);
                }
                else if (string.Equals(currentFingerprint, item.ContentFingerprint, StringComparison.Ordinal))
                {
                    removable.Add(item);
                }
                else
                {
                    preserved.Add(item);
                }
            }

            var rules = removable
                .Where(item => item.Kind == LocalImportOwnedItemKind.Rule)
                .Select(item => item.LocalId)
                .ToHashSet(StringComparer.Ordinal);
            if (rules.Count > 0)
            {
                if (!await mailRuleService.TrySavePreservingUntouchedAsync(rulesSnapshot,
                        currentRules.Where(rule => !rules.Contains(rule.Id)).ToArray(), cancellationToken))
                    throw new InvalidOperationException(
                        "The rules document changed during rollback. No rule removal was published; review the remaining items before retrying.");
            }

            foreach (var item in removable.Concat(alreadyMissing))
            {
                await SetTerminalStateAsync(item, LocalImportOwnedItemState.RolledBack, cancellationToken);
            }

            foreach (var item in preserved.Concat(unsupportedMessageReceipts))
            {
                await SetTerminalStateAsync(item, LocalImportOwnedItemState.Preserved, cancellationToken);
            }

            if (!await outcomeStore.MarkRolledBackAsync(runFingerprint, DateTimeOffset.UtcNow, cancellationToken))
            {
                throw new InvalidOperationException("The imported items were processed, but the rollback receipt could not be saved.");
            }

            return new LocalImportRollbackResult(
                removable.Count + removedMessages + removedContacts + removedIdentities,
                alreadyMissing.Count + missingMessages + missingContacts + missingIdentities,
                preserved.Count + changedMessages + changedContacts + changedIdentities,
                MessageCount: removedMessages,
                removedContacts,
                rules.Count,
                removedIdentities)
            {
                PreservedUnverifiedMessageCount = unverifiedMessages + unsupportedMessageReceipts.Count,
                PreservedUnverifiedContactCount = unverifiedContacts,
                PreservedUnverifiedIdentityCount = unverifiedIdentities
            };
        }
        finally
        {
            rollbackGate.Release();
        }
    }

    private static string? CurrentRuleFingerprint(
        LocalImportOwnedItem item,
        IReadOnlyList<MailRuleDefinition> rules)
    {
        switch (item.Kind)
        {
            case LocalImportOwnedItemKind.Message:
                throw new InvalidOperationException("Message rollback requires atomic creation-bound ownership verification.");

            case LocalImportOwnedItemKind.Rule:
                var matches = rules.Where(candidate =>
                    string.Equals(candidate.Id, item.LocalId, StringComparison.Ordinal)).Take(2).ToArray();
                return matches.Length switch
                {
                    0 => null,
                    1 when (item.RuleCreation is not null ||
                            item.LocalId.StartsWith("thunderbird-rule-", StringComparison.Ordinal)) &&
                           (!item.LocalId.StartsWith("thunderbird-rule-", StringComparison.Ordinal) ||
                            item.RuleCreation is null || !matches[0].ThunderbirdImportCustody ||
                            !string.Equals(matches[0].ThunderbirdImportCreationToken,
                                item.RuleCreation.CreationToken, StringComparison.Ordinal) ||
                            !string.Equals(matches[0].MatchAccountId,
                                item.RuleCreation.AccountId, StringComparison.Ordinal) ||
                            !string.Equals(matches[0].ThunderbirdImportRunFingerprint,
                                item.RunFingerprint, StringComparison.Ordinal)) => string.Empty,
                    1 => FingerprintRule(matches[0]),
                    _ => string.Empty // Ambiguous ID: never remove either row.
                };

            default:
                return string.Empty;
        }
    }

    private async Task SetTerminalStateAsync(
        LocalImportOwnedItem item,
        LocalImportOwnedItemState newState,
        CancellationToken cancellationToken,
        LocalImportOwnedItemState? expectedState = null)
    {
        if (!await localStore.SetLocalImportOwnedItemStateAsync(
                item.RunFingerprint,
                item.Kind,
                item.LocalId,
                item.ContentFingerprint,
                expectedState ?? item.State,
                newState,
                DateTimeOffset.UtcNow,
                cancellationToken))
        {
            throw new InvalidOperationException("An import ownership item changed while rollback was running.");
        }
    }

    internal static string FingerprintRule(MailRuleDefinition rule) =>
        MailRuleService.FingerprintForImport(rule);

    private static bool IsActive(LocalImportOwnedItem item) =>
        item.State is LocalImportOwnedItemState.Planned or LocalImportOwnedItemState.Committed;

    private static bool IsMessageVerificationCandidate(LocalImportOwnedItem item) =>
        item.Kind == LocalImportOwnedItemKind.Message &&
        item.State == LocalImportOwnedItemState.Committed &&
        item.MessageCreation is not null &&
        LocalImportFingerprint.ClassifyMessage(item.ContentFingerprint) == LocalImportMessageFingerprintKind.RawMimeBytesV2;
}
