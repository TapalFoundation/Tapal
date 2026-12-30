// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public enum DailyBriefDomainKind
{
    SecurityAlert = 0,
    DirectHumanReply = 1,
    CalendarPressure = 2,
    AccountHealth = 3,
    UnfinishedDrafts = 4,
    CleanupSuggestion = 5
}

public sealed record DailyBriefSignalInput(
    string CardId,
    DailyBriefDomainKind DomainKind,
    string AccountScope,
    string Title,
    string Reason,
    string ActionLabel,
    string DeepLinkRoute,
    string CommandId,
    DateTimeOffset SourceFreshnessUtc,
    int UrgencyScore);

public sealed record DailyBriefHierarchyCard(
    string CardId,
    DailyBriefDomainKind DomainKind,
    bool IsDominant,
    string AccountScope,
    string Title,
    string Reason,
    string ActionLabel,
    string DeepLinkRoute,
    string CommandId,
    DateTimeOffset SourceFreshnessUtc,
    string AccessibilityLabel,
    bool IsActionEnabled,
    string? DisabledReason);

public sealed record DailyBriefHierarchyPlan(
    bool IsCalmNoUrgency,
    bool IsCleanupSuppressedByStaleAccountHealth,
    DailyBriefHierarchyCard? DominantCard,
    IReadOnlyList<DailyBriefHierarchyCard> SupportingCards,
    int MutatedMailCount,
    string CalmSummary);

/// <summary>
/// Implements canonical connected Home / Daily Brief hierarchy (<c>H4-246..249</c>, <c>§7.4</c>):
/// 1 dominant card + 3..5 supporting cross-domain cards where security/human-reply/calendar pressure
/// always outrank cleanup, stale account health suppresses confident cleanup, and calm no-urgency
/// states never invent urgency or mutate mail.
/// </summary>
public sealed class TapalConnectedDailyBriefHierarchyService
{
    private readonly HashSet<string> _dismissedCardIds = new(StringComparer.Ordinal);

    public void DismissCard(string cardId)
    {
        if (!string.IsNullOrWhiteSpace(cardId))
        {
            _dismissedCardIds.Add(cardId.Trim());
        }
    }

    public void ClearDismissals() => _dismissedCardIds.Clear();

    public DailyBriefHierarchyPlan ComposeHierarchy(
        IReadOnlyList<DailyBriefSignalInput>? signals,
        bool hasStaleOrDegradedAccountHealth)
    {
        var active = (signals ?? [])
            .Where(s => s is not null && !_dismissedCardIds.Contains(s.CardId))
            .OrderBy(static s => RankDomain(s.DomainKind))
            .ThenByDescending(static s => s.UrgencyScore)
            .ThenBy(static s => s.CardId, StringComparer.Ordinal)
            .ToArray();

        if (active.Length == 0)
        {
            return new DailyBriefHierarchyPlan(
                IsCalmNoUrgency: true,
                IsCleanupSuppressedByStaleAccountHealth: hasStaleOrDegradedAccountHealth,
                DominantCard: null,
                SupportingCards: Array.Empty<DailyBriefHierarchyCard>(),
                MutatedMailCount: 0,
                CalmSummary: hasStaleOrDegradedAccountHealth
                    ? "Account health needs refresh before confident cleanup suggestions are shown."
                    : "All caught up — no urgent replies, security alerts, or calendar conflicts.");
        }

        DailyBriefHierarchyCard ToCard(DailyBriefSignalInput s, bool dominant)
        {
            var suppressCleanup = hasStaleOrDegradedAccountHealth
                                  && s.DomainKind == DailyBriefDomainKind.CleanupSuggestion;
            var disabledReason = suppressCleanup
                ? "Account sync health is stale or degraded; refresh account health before confident bulk cleanup."
                : null;
            var a11y = $"{s.Title}. Account: {s.AccountScope}. Reason: {s.Reason}."
                       + (disabledReason is not null ? $" Disabled: {disabledReason}" : $" Action: {s.ActionLabel}.");
            return new DailyBriefHierarchyCard(
                s.CardId,
                s.DomainKind,
                dominant,
                s.AccountScope,
                s.Title,
                s.Reason,
                s.ActionLabel,
                s.DeepLinkRoute,
                s.CommandId,
                s.SourceFreshnessUtc,
                a11y,
                IsActionEnabled: !suppressCleanup,
                DisabledReason: disabledReason);
        }

        var dominant = ToCard(active[0], dominant: true);
        var supporting = active.Skip(1).Take(5).Select(s => ToCard(s, dominant: false)).ToArray();

        return new DailyBriefHierarchyPlan(
            IsCalmNoUrgency: false,
            IsCleanupSuppressedByStaleAccountHealth: hasStaleOrDegradedAccountHealth,
            DominantCard: dominant,
            SupportingCards: supporting,
            MutatedMailCount: 0,
            CalmSummary: string.Empty);
    }

    private static int RankDomain(DailyBriefDomainKind kind) => kind switch
    {
        DailyBriefDomainKind.SecurityAlert => 0,
        DailyBriefDomainKind.DirectHumanReply => 1,
        DailyBriefDomainKind.CalendarPressure => 2,
        DailyBriefDomainKind.AccountHealth => 3,
        DailyBriefDomainKind.UnfinishedDrafts => 4,
        DailyBriefDomainKind.CleanupSuggestion => 5,
        _ => 99
    };
}
