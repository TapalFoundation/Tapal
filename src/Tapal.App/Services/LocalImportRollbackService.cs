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
}

public sealed record LocalImportRollbackResult(
    int RemovedCount,
    int AlreadyMissingCount,
    int PreservedChangedCount,
    int MessageCount,
    int ContactCount,
    int RuleCount,
    int IdentityCount);

public sealed class LocalImportRollbackService
{
    private readonly ILocalMailStore localStore;
    private readonly LocalIdentityStore localIdentityStore;
    private readonly MailRuleService mailRuleService;
    private readonly ImportRunOutcomeStore outcomeStore;
    private readonly SemaphoreSlim rollbackGate = new(1, 1);

    public LocalImportRollbackService(
        ILocalMailStore localStore,
        LocalIdentityStore localIdentityStore,
        MailRuleService mailRuleService,
        ImportRunOutcomeStore outcomeStore)
    {
        this.localStore = localStore;
        this.localIdentityStore = localIdentityStore;
        this.mailRuleService = mailRuleService;
        this.outcomeStore = outcomeStore;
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
        foreach (var summary in ownership.Where(summary => summary.ActiveCount > 0))
        {
            if (!outcomes.TryGetValue(summary.RunFingerprint, out var outcome))
            {
                continue;
            }

            var items = await localStore.ListLocalImportOwnedItemsAsync(summary.RunFingerprint, cancellationToken);
            var active = items.Where(IsActive).ToArray();
            if (active.Length == 0)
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
                summary.UpdatedAtUtc);
        }

        return null;
    }

    public async Task<LocalImportRollbackResult> RollbackAsync(
        string runFingerprint,
        CancellationToken cancellationToken)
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
            var currentRules = (await mailRuleService.LoadAsync(cancellationToken)).ToList();
            var currentProfiles = (await localIdentityStore.ListAsync(cancellationToken)).ToList();
            var removable = new List<LocalImportOwnedItem>();
            var alreadyMissing = new List<LocalImportOwnedItem>();
            var preserved = new List<LocalImportOwnedItem>();

            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var currentFingerprint = await CurrentFingerprintAsync(
                    item,
                    currentRules,
                    currentProfiles,
                    cancellationToken);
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

            var messages = removable
                .Where(item => item.Kind == LocalImportOwnedItemKind.Message)
                .Select(item => item.LocalId)
                .ToArray();
            var contacts = removable
                .Where(item => item.Kind == LocalImportOwnedItemKind.Contact)
                .Select(item => item.LocalId)
                .ToArray();
            var rules = removable
                .Where(item => item.Kind == LocalImportOwnedItemKind.Rule)
                .Select(item => item.LocalId)
                .ToHashSet(StringComparer.Ordinal);
            var identities = removable
                .Where(item => item.Kind == LocalImportOwnedItemKind.Identity)
                .Select(item => item.LocalId)
                .ToHashSet(StringComparer.Ordinal);

            if (messages.Length > 0)
            {
                await localStore.DeleteMessagesAsync(messages, cancellationToken);
            }

            if (contacts.Length > 0)
            {
                await localStore.DeleteContactsAsync(contacts, cancellationToken);
            }

            if (rules.Count > 0)
            {
                await mailRuleService.SaveAsync(
                    currentRules.Where(rule => !rules.Contains(rule.Id)).ToArray(),
                    cancellationToken);
            }

            if (identities.Count > 0)
            {
                foreach (var profile in currentProfiles.Where(profile =>
                             profile.Identities.Any(identity => identities.Contains(identity.Id))))
                {
                    await localIdentityStore.SaveAsync(
                        profile with
                        {
                            Identities = profile.Identities
                                .Where(identity => !identities.Contains(identity.Id))
                                .ToArray()
                        },
                        cancellationToken);
                }
            }

            foreach (var item in removable.Concat(alreadyMissing))
            {
                await SetTerminalStateAsync(item, LocalImportOwnedItemState.RolledBack, cancellationToken);
            }

            foreach (var item in preserved)
            {
                await SetTerminalStateAsync(item, LocalImportOwnedItemState.Preserved, cancellationToken);
            }

            if (!await outcomeStore.MarkRolledBackAsync(runFingerprint, DateTimeOffset.UtcNow, cancellationToken))
            {
                throw new InvalidOperationException("The imported items were processed, but the rollback receipt could not be saved.");
            }

            return new LocalImportRollbackResult(
                removable.Count,
                alreadyMissing.Count,
                preserved.Count,
                messages.Length,
                contacts.Length,
                rules.Count,
                identities.Count);
        }
        finally
        {
            rollbackGate.Release();
        }
    }

    private async Task<string?> CurrentFingerprintAsync(
        LocalImportOwnedItem item,
        IReadOnlyList<MailRuleDefinition> rules,
        IReadOnlyList<LocalIdentityProfile> profiles,
        CancellationToken cancellationToken)
    {
        switch (item.Kind)
        {
            case LocalImportOwnedItemKind.Message:
                var message = await localStore.ReadMessageAsync(item.LocalId, cancellationToken);
                if (message is null)
                {
                    return null;
                }

                var raw = await localStore.ReadRawMimeAsync(item.LocalId, cancellationToken);
                return raw is null ? string.Empty : LocalImportFingerprint.ForMessageRaw(raw);

            case LocalImportOwnedItemKind.Contact:
                var contact = await localStore.ReadContactAsync(item.LocalId, cancellationToken);
                return contact is null ? null : LocalImportFingerprint.ForContact(contact);

            case LocalImportOwnedItemKind.Rule:
                var rule = rules.FirstOrDefault(candidate =>
                    string.Equals(candidate.Id, item.LocalId, StringComparison.Ordinal));
                return rule is null ? null : FingerprintRule(rule);

            case LocalImportOwnedItemKind.Identity:
                var identity = profiles
                    .SelectMany(profile => profile.Identities)
                    .FirstOrDefault(candidate => string.Equals(candidate.Id, item.LocalId, StringComparison.Ordinal));
                return identity is null ? null : LocalImportFingerprint.ForIdentity(identity);

            default:
                return string.Empty;
        }
    }

    private async Task SetTerminalStateAsync(
        LocalImportOwnedItem item,
        LocalImportOwnedItemState newState,
        CancellationToken cancellationToken)
    {
        if (!await localStore.SetLocalImportOwnedItemStateAsync(
                item.RunFingerprint,
                item.Kind,
                item.LocalId,
                item.ContentFingerprint,
                item.State,
                newState,
                DateTimeOffset.UtcNow,
                cancellationToken))
        {
            throw new InvalidOperationException("An import ownership item changed while rollback was running.");
        }
    }

    internal static string FingerprintRule(MailRuleDefinition rule) =>
        LocalImportFingerprint.ForCanonicalText(string.Join(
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

    private static bool IsActive(LocalImportOwnedItem item) =>
        item.State is LocalImportOwnedItemState.Planned or LocalImportOwnedItemState.Committed;
}
