// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.Core.Domain;

namespace Tapal.UnitTests;

public sealed class AccountTransferConfirmationPolicyTests
{
    [Fact]
    public void Export_blocks_zero_accounts_and_excludes_secrets_when_configured()
    {
        var blocked = AccountTransferConfirmationPolicy.Evaluate(
            new AccountTransferConfirmationRequest(
                Action: AccountTransferActionKind.ExportSettingsBackup,
                ConfiguredAccountCount: 0,
                TargetAccountAddress: null,
                TypedConfirmationAddress: null,
                HasActiveOperationInFlight: false,
                HasUnsavedChanges: false,
                ExplicitDestructiveAcknowledgement: false));

        Assert.False(blocked.IsAllowed);
        Assert.Equal("export_blocked_zero_accounts", blocked.ReasonCode);
        Assert.True(blocked.ExcludesSecretsAndMailPayloads);

        var allowed = AccountTransferConfirmationPolicy.Evaluate(
            new AccountTransferConfirmationRequest(
                Action: AccountTransferActionKind.ExportSettingsBackup,
                ConfiguredAccountCount: 2,
                TargetAccountAddress: null,
                TypedConfirmationAddress: null,
                HasActiveOperationInFlight: false,
                HasUnsavedChanges: false,
                ExplicitDestructiveAcknowledgement: false));

        Assert.True(allowed.IsAllowed);
        Assert.True(allowed.ExcludesSecretsAndMailPayloads);
        Assert.Contains("excluding passwords", allowed.UserDisclosure, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Import_keeps_imported_connections_held_and_preserves_unsaved_state()
    {
        var decision = AccountTransferConfirmationPolicy.Evaluate(
            new AccountTransferConfirmationRequest(
                Action: AccountTransferActionKind.ImportSettingsBackup,
                ConfiguredAccountCount: 1,
                TargetAccountAddress: null,
                TypedConfirmationAddress: null,
                HasActiveOperationInFlight: false,
                HasUnsavedChanges: true,
                ExplicitDestructiveAcknowledgement: false));

        Assert.True(decision.IsAllowed);
        Assert.True(decision.ImportedConnectionsRemainHeld);
        Assert.True(decision.PreserveDirtyInputAndContextualCaption);
        Assert.Equal("import_assigns_held_new_local_ids", decision.ReasonCode);
    }

    [Fact]
    public void Destructive_local_deletion_requires_explicit_ack_exact_address_and_idle_task_state()
    {
        var missingAck = AccountTransferConfirmationPolicy.Evaluate(
            new AccountTransferConfirmationRequest(
                Action: AccountTransferActionKind.RemoveAccountDeleteLocalData,
                ConfiguredAccountCount: 1,
                TargetAccountAddress: "ada@example.test",
                TypedConfirmationAddress: "ada@example.test",
                HasActiveOperationInFlight: false,
                HasUnsavedChanges: false,
                ExplicitDestructiveAcknowledgement: false));

        Assert.False(missingAck.IsAllowed);
        Assert.True(missingAck.RequiresExplicitConfirmation);
        Assert.Equal("explicit_target_confirmation_required", missingAck.ReasonCode);

        var inFlight = AccountTransferConfirmationPolicy.Evaluate(
            new AccountTransferConfirmationRequest(
                Action: AccountTransferActionKind.RemoveAccountDeleteLocalData,
                ConfiguredAccountCount: 1,
                TargetAccountAddress: "ada@example.test",
                TypedConfirmationAddress: "ada@example.test",
                HasActiveOperationInFlight: true,
                HasUnsavedChanges: false,
                ExplicitDestructiveAcknowledgement: true));

        Assert.False(inFlight.IsAllowed);
        Assert.True(inFlight.PreserveDirtyInputAndContextualCaption);
        Assert.Equal("operation_in_flight_held", inFlight.ReasonCode);

        var confirmed = AccountTransferConfirmationPolicy.Evaluate(
            new AccountTransferConfirmationRequest(
                Action: AccountTransferActionKind.RemoveAccountDeleteLocalData,
                ConfiguredAccountCount: 1,
                TargetAccountAddress: "ada@example.test",
                TypedConfirmationAddress: "  ADA@example.test ",
                HasActiveOperationInFlight: false,
                HasUnsavedChanges: false,
                ExplicitDestructiveAcknowledgement: true));

        Assert.True(confirmed.IsAllowed);
        Assert.Equal("destructive_removal_confirmed", confirmed.ReasonCode);
    }
}
