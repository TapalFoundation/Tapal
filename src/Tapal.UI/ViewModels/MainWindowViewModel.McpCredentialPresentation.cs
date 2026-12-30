namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // These receipts retain identity/revision witnesses, never a retired pass
    // or generated entry. Retirement completes before any notification callback.
    private readonly record struct McpRetiredRow(
        McpClientViewModel Client, long Attempt, bool Changed);

    private sealed record McpCredentialRetirement(
        long Intent, long Attempt, long ManualGeneration,
        McpRetiredRow[] Rows, bool TokenChanged, bool GeneratedChanged, bool WasVisible);

    private McpCredentialRetirement QuietRetireMcpPassPresentation(
        IReadOnlyList<McpClientViewModel> clients)
    {
        AssertMcpClientMutation();
        AdvanceMcpClientState();
        var attempt = checked(++mcpPresentationAttemptRevision);
        var approvalRevision = checked(mcpConfigApprovalRevision + 1);
        var rows = new McpRetiredRow[clients.Count];
        var tokenChanged = !string.IsNullOrEmpty(mcpOneTimeToken);
        bool generatedChanged;
        bool wasVisible;
        long generation;
        lock (mcpManualEntrySync)
        {
            generation = checked(mcpManualShowGeneration + 1);
            wasVisible = HasMcpGeneratedConfig;
            generatedChanged = !string.IsNullOrEmpty(mcpGeneratedConfig);
            mcpManualShowGeneration = generation;
            mcpManualEntryPresentation = null;
            mcpGeneratedConfig = string.Empty;
        }
        mcpOneTimeToken = string.Empty;
        mcpConfigApprovalRevision = approvalRevision;
        mcpConfigTicketRevision = 0;
        mcpConfigApprovalTicket = null;
        mcpConfigApprovalClient = null;
        for (var index = 0; index < clients.Count; index++)
        {
            var client = clients[index];
            var changed = !string.IsNullOrEmpty(client.OneTimeToken);
            rows[index] = new(client, client.ForgetOwnedOneTimeToken(this), changed);
        }
        return new(mcpClientIntentRevision, attempt, generation, rows,
            tokenChanged, generatedChanged, wasVisible);
    }

    private McpCredentialRetirement QuietHideMcpManualEntry()
    {
        AssertMcpClientMutation();
        AdvanceMcpClientState();
        var attempt = checked(++mcpPresentationAttemptRevision);
        lock (mcpManualEntrySync)
        {
            var wasVisible = HasMcpGeneratedConfig;
            var generatedChanged = !string.IsNullOrEmpty(mcpGeneratedConfig);
            var generation = checked(mcpManualShowGeneration + 1);
            mcpManualShowGeneration = generation;
            mcpManualEntryPresentation = null;
            mcpGeneratedConfig = string.Empty;
            return new(mcpClientIntentRevision, attempt, generation, [],
                TokenChanged: false, generatedChanged, wasVisible);
        }
    }

    private void AssertMcpRetirementCurrent(McpCredentialRetirement retirement)
    {
        AssertMcpClientMutation();
        if (retirement.Intent != mcpClientIntentRevision ||
            retirement.Attempt != mcpPresentationAttemptRevision ||
            !IsMcpManualShowCurrent(retirement.ManualGeneration))
            throw new McpClientPresentationHeldException();
    }

    private void NotifyMcpCredentialRetirement(McpCredentialRetirement retirement)
    {
        AssertMcpRetirementCurrent(retirement);
        foreach (var row in retirement.Rows)
        {
            if (!row.Changed) continue;
            row.Client.NotifyForgottenOneTimeToken(this, row.Attempt);
            AssertMcpRetirementCurrent(retirement);
        }
        // Storage has already retired. Changed describes that fact; a late
        // Changing notification would imply observers could prevent retirement.
        if (retirement.TokenChanged)
        {
            OnPropertyChanged(nameof(McpOneTimeToken));
            AssertMcpRetirementCurrent(retirement);
        }
        if (retirement.GeneratedChanged)
        {
            OnPropertyChanged(nameof(McpGeneratedConfig));
            AssertMcpRetirementCurrent(retirement);
        }
        NotifyMcpCompanionChanged();
        AssertMcpRetirementCurrent(retirement);
        if (retirement.WasVisible)
        {
            McpManualEntryStatus = "Manual entry hidden. This does not clear an operating-system clipboard or its history.";
            AssertMcpClientMutation();
            if (retirement.Intent != mcpClientIntentRevision ||
                !IsMcpManualShowCurrent(retirement.ManualGeneration))
                throw new McpClientPresentationHeldException();
        }
    }

    private void ForgetMcpIssuedToken(McpClientViewModel client, string expectedToken)
    {
        AssertMcpClientActor();
        // This is a failed-publication finally. A newer choice may own the UI;
        // remove only references to this exact old row/pass and manual owner.
        var rowMatches = client.OwnsExactOneTimeToken(this, expectedToken);
        var tokenMatches = ReferenceEquals(selectedMcpClient, client) &&
            ReferenceEquals(mcpOneTimeToken, expectedToken);
        lock (mcpManualEntrySync)
        {
            var presentation = mcpManualEntryPresentation;
            var entryMatches = presentation is not null &&
                ReferenceEquals(presentation.Client, client) &&
                ReferenceEquals(presentation.Token, expectedToken);
            if (!rowMatches && !tokenMatches && !entryMatches) return;
            AdvanceMcpClientState();
            checked { ++mcpPresentationAttemptRevision; }
            if (entryMatches)
            {
                mcpManualShowGeneration = checked(mcpManualShowGeneration + 1);
                mcpManualEntryPresentation = null;
                if (ReferenceEquals(mcpGeneratedConfig, presentation!.Entry))
                    mcpGeneratedConfig = string.Empty;
            }
            if (rowMatches) client.ForgetOwnedOneTimeToken(this);
            if (tokenMatches) mcpOneTimeToken = string.Empty;
            if (ReferenceEquals(mcpConfigApprovalClient, client))
            {
                mcpConfigApprovalRevision = checked(mcpConfigApprovalRevision + 1);
                mcpConfigTicketRevision = 0;
                mcpConfigApprovalTicket = null;
                mcpConfigApprovalClient = null;
            }
        }
    }

    private long? QuietRetireMcpManualPublication(McpManualEntryPresentation expected)
    {
        AssertMcpClientActor();
        lock (mcpManualEntrySync)
        {
            if (!ReferenceEquals(mcpManualEntryPresentation, expected)) return null;
            AdvanceMcpClientState();
            checked { ++mcpPresentationAttemptRevision; }
            mcpManualShowGeneration = checked(mcpManualShowGeneration + 1);
            mcpManualEntryPresentation = null;
            if (ReferenceEquals(mcpGeneratedConfig, expected.Entry)) mcpGeneratedConfig = string.Empty;
            return mcpManualShowGeneration;
        }
    }
}
