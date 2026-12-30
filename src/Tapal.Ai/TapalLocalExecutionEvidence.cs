// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.Ai;

/// <summary>
/// Observed execution location for a Tapal AI provider request.
/// </summary>
public enum TapalExecutionLocationKind
{
    Unknown = 0,
    LocalOnly = 1,
    Remote = 2,
    Hybrid = 3,
}

/// <summary>
/// Outcome of validating fresh trusted local-only execution evidence before AI entry.
/// </summary>
public sealed record TapalLocalEntryValidationResult(
    bool IsAllowed,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>
/// Freshness-bounded execution-location and policy-generation witness evaluated before every local AI entry.
/// </summary>
public sealed record TapalLocalExecutionEvidence(
    TapalExecutionLocationKind Location,
    DateTimeOffset ObservedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    long PolicyGeneration,
    string? ProviderInstanceId = null,
    bool IsConflicted = false,
    string? DiagnosticReason = null)
{
    private static readonly TimeSpan AllowedClockSkew = TimeSpan.FromMinutes(1);

    public TapalLocalEntryValidationResult EvaluateLocalOnlyEntry(
        DateTimeOffset nowUtc,
        long? expectedPolicyGeneration = null,
        string? expectedProviderInstanceId = null)
    {
        if (IsConflicted)
        {
            return new TapalLocalEntryValidationResult(
                IsAllowed: false,
                ErrorCode: "tapal_local_execution_conflicted",
                ErrorMessage: DiagnosticReason ?? "Local AI execution location evidence is conflicted; local-only execution refused.");
        }

        if (Location != TapalExecutionLocationKind.LocalOnly)
        {
            return Location switch
            {
                TapalExecutionLocationKind.Remote => new TapalLocalEntryValidationResult(
                    IsAllowed: false,
                    ErrorCode: "tapal_local_execution_remote_refused",
                    ErrorMessage: DiagnosticReason ?? "Remote execution location cannot satisfy local-only AI routing."),
                TapalExecutionLocationKind.Hybrid => new TapalLocalEntryValidationResult(
                    IsAllowed: false,
                    ErrorCode: "tapal_local_execution_hybrid_refused",
                    ErrorMessage: DiagnosticReason ?? "Hybrid execution location cannot satisfy local-only AI routing."),
                _ => new TapalLocalEntryValidationResult(
                    IsAllowed: false,
                    ErrorCode: "tapal_local_execution_unknown",
                    ErrorMessage: DiagnosticReason ?? "Execution location is unknown; local-only AI routing refused fail-closed."),
            };
        }

        if (ObservedAtUtc > nowUtc.Add(AllowedClockSkew) ||
            ExpiresAtUtc <= ObservedAtUtc ||
            ExpiresAtUtc <= nowUtc)
        {
            return new TapalLocalEntryValidationResult(
                IsAllowed: false,
                ErrorCode: "tapal_local_execution_expired",
                ErrorMessage: DiagnosticReason ?? "Trusted local AI execution evidence expired; refresh readiness before retrying.");
        }

        if (expectedPolicyGeneration is { } expectedGeneration && PolicyGeneration != expectedGeneration)
        {
            return new TapalLocalEntryValidationResult(
                IsAllowed: false,
                ErrorCode: "tapal_local_policy_generation_stale",
                ErrorMessage: DiagnosticReason ?? "Trusted local AI policy generation changed before entry.");
        }

        if (!string.IsNullOrWhiteSpace(expectedProviderInstanceId) &&
            !string.Equals(ProviderInstanceId, expectedProviderInstanceId, StringComparison.Ordinal))
        {
            return new TapalLocalEntryValidationResult(
                IsAllowed: false,
                ErrorCode: "tapal_local_provider_instance_mismatch",
                ErrorMessage: DiagnosticReason ?? "Loaded AI provider instance does not match the expected local instance.");
        }

        return new TapalLocalEntryValidationResult(IsAllowed: true);
    }
}

/// <summary>
/// Captures fresh trusted local execution-location evidence prior to each AI invocation.
/// </summary>
public interface ITapalLocalExecutionEvidenceSource
{
    ValueTask<TapalLocalExecutionEvidence> CaptureAsync(CancellationToken ct = default);

    long CurrentPolicyGeneration { get; }

    string? ExpectedProviderInstanceId => null;
}
