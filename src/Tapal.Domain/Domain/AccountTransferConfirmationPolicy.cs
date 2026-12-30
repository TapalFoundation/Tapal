// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.Core.Domain;

public enum AccountTransferActionKind
{
    ExportSettingsBackup = 1,
    ImportSettingsBackup = 2,
    RemoveAccountKeepLocalArchive = 3,
    RemoveAccountDeleteLocalData = 4
}

public sealed record AccountTransferConfirmationRequest(
    AccountTransferActionKind Action,
    int ConfiguredAccountCount,
    string? TargetAccountAddress,
    string? TypedConfirmationAddress,
    bool HasActiveOperationInFlight,
    bool HasUnsavedChanges,
    bool ExplicitDestructiveAcknowledgement);

public sealed record AccountTransferConfirmationDecision(
    bool IsAllowed,
    bool RequiresExplicitConfirmation,
    bool ImportedConnectionsRemainHeld,
    bool ExcludesSecretsAndMailPayloads,
    bool PreserveDirtyInputAndContextualCaption,
    string ReasonCode,
    string UserDisclosure);

/// <summary>
/// Pure domain evaluator for CP-003 account transfer, backup, and destructive removal UX safety
/// (<c>L2716</c>, <c>L3110</c>). Enforces zero-account export refusal, zero-secret transfer
/// disclosure, held post-import status, and explicit target-address confirmation on local deletion.
/// </summary>
public static class AccountTransferConfirmationPolicy
{
    public static AccountTransferConfirmationDecision Evaluate(AccountTransferConfirmationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!Enum.IsDefined(request.Action))
        {
            return new(false, true, true, true, request.HasUnsavedChanges || request.HasActiveOperationInFlight,
                "unknown_action",
                "Select a supported account transfer or removal action.");
        }

        if (request.HasActiveOperationInFlight)
        {
            return new(false, true, true, true, true,
                "operation_in_flight_held",
                "An account transfer or recovery task is still running; dirty input and the contextual caption stay visible until it settles.");
        }

        return request.Action switch
        {
            AccountTransferActionKind.ExportSettingsBackup => EvaluateExport(request),
            AccountTransferActionKind.ImportSettingsBackup => new(
                IsAllowed: true,
                RequiresExplicitConfirmation: false,
                ImportedConnectionsRemainHeld: true,
                ExcludesSecretsAndMailPayloads: true,
                PreserveDirtyInputAndContextualCaption: request.HasUnsavedChanges,
                ReasonCode: "import_assigns_held_new_local_ids",
                UserDisclosure: "Imported identities receive new local IDs and stay held until sign-in and provider verification complete."),
            AccountTransferActionKind.RemoveAccountKeepLocalArchive => new(
                IsAllowed: !string.IsNullOrWhiteSpace(request.TargetAccountAddress),
                RequiresExplicitConfirmation: true,
                ImportedConnectionsRemainHeld: true,
                ExcludesSecretsAndMailPayloads: true,
                PreserveDirtyInputAndContextualCaption: request.HasUnsavedChanges,
                ReasonCode: string.IsNullOrWhiteSpace(request.TargetAccountAddress)
                    ? "missing_target_account"
                    : "archive_removal_requires_confirmation",
                UserDisclosure: "Keeping the local archive preserves offline mail while detaching active account sync."),
            AccountTransferActionKind.RemoveAccountDeleteLocalData => EvaluateDestructiveDelete(request),
            _ => throw new InvalidOperationException("Unreachable account transfer action.")
        };
    }

    private static AccountTransferConfirmationDecision EvaluateExport(AccountTransferConfirmationRequest request)
    {
        if (request.ConfiguredAccountCount <= 0)
        {
            return new(false, false, true, true, request.HasUnsavedChanges,
                "export_blocked_zero_accounts",
                "Connect or import a mail account before exporting settings so an empty export cannot overwrite a saved backup.");
        }

        return new(true, false, true, true, request.HasUnsavedChanges,
            "export_settings_without_secrets",
            "Settings backup exports account addresses and login usernames while excluding passwords, app passwords, tokens, and downloaded mail.");
    }

    private static AccountTransferConfirmationDecision EvaluateDestructiveDelete(AccountTransferConfirmationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.TargetAccountAddress))
        {
            return new(false, true, true, true, true,
                "missing_target_account",
                "Select an account before requesting local-data removal.");
        }

        var addressesMatch = string.Equals(
            request.TargetAccountAddress.Trim(),
            request.TypedConfirmationAddress?.Trim(),
            StringComparison.OrdinalIgnoreCase);

        if (!request.ExplicitDestructiveAcknowledgement || !addressesMatch)
        {
            return new(false, true, true, true, true,
                "explicit_target_confirmation_required",
                "Confirm the exact account address and acknowledge local-data deletion before removing cached mail.");
        }

        return new(true, true, true, true, false,
            "destructive_removal_confirmed",
            "Explicit target-address confirmation satisfied for destructive account removal admission.");
    }
}
