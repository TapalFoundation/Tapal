// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public enum TapalDavCapabilityState
{
    Unavailable = 0,
    RequiresExplicitPrincipalAndIncarnation = 1
}

public sealed record TapalDavCapabilityStatus(
    TapalDavCapabilityState State,
    bool IsCalDavEnabled,
    bool IsCardDavEnabled,
    string UserFacingMessage,
    string DiagnosticCode);

public sealed record TapalDavActionAdmission(
    bool IsAdmitted,
    TapalDavCapabilityStatus CapabilityStatus,
    string? AccountId,
    string? AccountIncarnationId,
    string? PrincipalId,
    string? RefusalReason,
    string UserFacingMessage);

public interface ITapalDavCapabilityPolicy
{
    TapalDavCapabilityStatus GetStatus();

    TapalDavActionAdmission EvaluateAction(
        string actionName,
        string? accountId,
        string? accountIncarnationId,
        string? principalId);
}

/// <summary>
/// Truthful explicit CalDAV/CardDAV route (<c>L1667</c>): explicitly reports DAV as
/// <see cref="TapalDavCapabilityState.Unavailable"/> in this build rather than wiring
/// unverified sync/writeback, and enforces account/principal/incarnation ownership prerequisites.
/// </summary>
public sealed class TapalDavCapabilityRoutePolicy : ITapalDavCapabilityPolicy
{
    public const string UnavailableMessage =
        "CalDAV and CardDAV are explicitly unavailable in this build until live-provider qualification completes.";

    public static readonly TapalDavCapabilityStatus DefaultUnavailableStatus = new(
        State: TapalDavCapabilityState.Unavailable,
        IsCalDavEnabled: false,
        IsCardDavEnabled: false,
        UserFacingMessage: UnavailableMessage,
        DiagnosticCode: "dav_capability_unavailable");

    public TapalDavCapabilityStatus GetStatus() => DefaultUnavailableStatus;

    public TapalDavActionAdmission EvaluateAction(
        string actionName,
        string? accountId,
        string? accountIncarnationId,
        string? principalId)
    {
        if (string.IsNullOrWhiteSpace(actionName))
        {
            return new(
                IsAdmitted: false,
                CapabilityStatus: DefaultUnavailableStatus,
                AccountId: accountId,
                AccountIncarnationId: accountIncarnationId,
                PrincipalId: principalId,
                RefusalReason: "invalid_dav_action_name",
                UserFacingMessage: UnavailableMessage);
        }

        if (string.IsNullOrWhiteSpace(accountId) ||
            string.IsNullOrWhiteSpace(accountIncarnationId) ||
            string.IsNullOrWhiteSpace(principalId))
        {
            return new(
                IsAdmitted: false,
                CapabilityStatus: DefaultUnavailableStatus with
                {
                    State = TapalDavCapabilityState.RequiresExplicitPrincipalAndIncarnation,
                    DiagnosticCode = "dav_missing_account_principal_or_incarnation"
                },
                AccountId: accountId,
                AccountIncarnationId: accountIncarnationId,
                PrincipalId: principalId,
                RefusalReason: "dav_missing_account_principal_or_incarnation",
                UserFacingMessage: "CalDAV and CardDAV require verified account, principal, and incarnation ownership and remain unavailable in this build.");
        }

        return new(
            IsAdmitted: false,
            CapabilityStatus: DefaultUnavailableStatus,
            AccountId: accountId,
            AccountIncarnationId: accountIncarnationId,
            PrincipalId: principalId,
            RefusalReason: "dav_capability_unavailable",
            UserFacingMessage: UnavailableMessage);
    }
}
