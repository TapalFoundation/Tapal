// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public enum AutoAdvanceBehavior
{
    StayOnList = 0,
    NextNewer = 1,
    NextOlder = 2
}

public sealed record AutoAdvancePreference(
    int SchemaVersion,
    AutoAdvanceBehavior DefaultBehavior,
    IReadOnlyDictionary<string, AutoAdvanceBehavior> AccountOverrides);

public sealed record AutoAdvanceEvaluationContext(
    string AccountId,
    string AccountIncarnationId,
    string SourceMessageId,
    string SourceMessageIncarnation,
    string FolderId,
    long ViewGeneration,
    long FocusGeneration,
    bool IsBulkOperation,
    bool IsHeadlessOrNoHandoff,
    bool HasConfirmedSingleRowCommittedEffect,
    bool HasNoEffectOrUnconfirmedOutcome,
    bool IsProtectedMailOrUnresolvedReview,
    bool DidAccountFolderOrFilterChange,
    bool DidDataContextAbaOccur,
    bool DidFocusChangeAfterAction,
    bool DidReloadFail,
    bool WasPageRetired,
    string? NewerNeighborMessageId,
    string? OlderNeighborMessageId);

public sealed record AutoAdvanceDecision(
    bool ShouldAdvance,
    string? TargetMessageId,
    string DispositionCode);

/// <summary>
/// Device/account-scoped post-action auto-advance policy (<c>L2627</c>), failing closed to StayOnList
/// across unresolved reviews, unconfirmed outcomes, protected mail, focus shifts, and A-B-A races.
/// </summary>
public sealed class TapalAutoAdvancePreferenceService
{
    public const int CurrentSchemaVersion = 1;

    public static PreferenceContract<AutoAdvancePreference> Contract { get; } = new(
        "auto-advance",
        CreateDefaults(),
        PreferenceScope.Device,
        PreferenceCommitMode.ExplicitApply,
        PreferencePersistenceKind.EncryptedLocal,
        PreferenceSynchronization.LocalOnly,
        PreferenceTransferPolicy.NotAvailable,
        PreferenceAuditPolicy.ContentFree,
        PreferencePlatformAvailability.AllDeclaredHosts,
        PreferenceLifecycleCapability.CurrentValue | PreferenceLifecycleCapability.Preview |
        PreferenceLifecycleCapability.Apply | PreferenceLifecycleCapability.Reset,
        "Reader auto-advance preference");

    public static AutoAdvancePreference CreateDefaults() =>
        new(CurrentSchemaVersion, AutoAdvanceBehavior.StayOnList, new Dictionary<string, AutoAdvanceBehavior>(StringComparer.Ordinal));

    public AutoAdvanceBehavior ResolveEffectiveBehavior(AutoAdvancePreference? preference, string? accountId)
    {
        if (preference is null || preference.SchemaVersion != CurrentSchemaVersion)
        {
            return AutoAdvanceBehavior.StayOnList;
        }

        if (!string.IsNullOrWhiteSpace(accountId) &&
            preference.AccountOverrides.TryGetValue(accountId, out var overrideMode) &&
            Enum.IsDefined(overrideMode))
        {
            return overrideMode;
        }

        return Enum.IsDefined(preference.DefaultBehavior) ? preference.DefaultBehavior : AutoAdvanceBehavior.StayOnList;
    }

    public AutoAdvanceDecision EvaluatePostActionAdvance(
        AutoAdvancePreference? preference,
        AutoAdvanceEvaluationContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var mode = ResolveEffectiveBehavior(preference, ctx.AccountId);
        if (mode == AutoAdvanceBehavior.StayOnList)
        {
            return new(false, null, "stay_on_list_default");
        }

        if (ctx.IsBulkOperation)
        {
            return new(false, null, "bulk_operation_stays_held");
        }

        if (ctx.IsHeadlessOrNoHandoff)
        {
            return new(false, null, "headless_no_handoff_stays_held");
        }

        if (!ctx.HasConfirmedSingleRowCommittedEffect || ctx.HasNoEffectOrUnconfirmedOutcome)
        {
            return new(false, null, "unconfirmed_or_no_effect_stays_held");
        }

        if (ctx.IsProtectedMailOrUnresolvedReview)
        {
            return new(false, null, "protected_or_unresolved_review_stays_held");
        }

        if (ctx.DidAccountFolderOrFilterChange || ctx.DidDataContextAbaOccur)
        {
            return new(false, null, "scope_or_datacontext_aba_changed");
        }

        if (ctx.DidFocusChangeAfterAction)
        {
            return new(false, null, "newer_user_focus_preserved");
        }

        if (ctx.WasPageRetired || ctx.DidReloadFail)
        {
            return new(false, null, "retired_page_or_failed_reload_held");
        }

        if (string.IsNullOrWhiteSpace(ctx.AccountId) || string.IsNullOrWhiteSpace(ctx.AccountIncarnationId) ||
            string.IsNullOrWhiteSpace(ctx.SourceMessageId) || string.IsNullOrWhiteSpace(ctx.SourceMessageIncarnation))
        {
            return new(false, null, "missing_source_witness");
        }

        var candidate = mode == AutoAdvanceBehavior.NextNewer ? ctx.NewerNeighborMessageId : ctx.OlderNeighborMessageId;
        if (string.IsNullOrWhiteSpace(candidate) || string.Equals(candidate, ctx.SourceMessageId, StringComparison.Ordinal))
        {
            return new(false, null, "no_eligible_neighbor_empty_selection");
        }

        return new(true, candidate, "committed_single_row_advance");
    }
}
