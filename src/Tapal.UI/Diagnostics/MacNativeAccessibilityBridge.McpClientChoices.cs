using System.Globalization;
using Avalonia.Threading;
using Tapal.App.ViewModels;
using Tapal.Mcp;

namespace Tapal.App.Diagnostics;

internal static partial class MacNativeAccessibilityBridge
{
    private const string CapturedMcpChoicePrefix = "settings-agents-choice-";
    private static long nextMcpChoicePublicationId;
    private static NativeMcpChoicePublication? publishedMcpChoices;
    private sealed record NativeAgentChoiceRow(string Title, string Help, string ActionId,
        McpClientViewModel? Client = null, McpPolicyOptionViewModel? Policy = null,
        McpConfigTargetViewModel? Target = null, int PageDirection = 0);
    private sealed record NativeMcpChoicePublication(MainWindowViewModel Owner,
        MainWindowViewModel.McpNativeChoiceSnapshot Snapshot, long Epoch, long ChangeRevision,
        long NotificationRevision, long Id, int Page, bool Visible, NativeAgentChoiceRow[] Rows);

    private static bool IsMcpChoicePublicationCurrent(NativeMcpChoicePublication publication) =>
        Dispatcher.UIThread.CheckAccess() && OperatingSystem.IsMacOS() &&
        Volatile.Read(ref accessibilityDispatcherShuttingDown) == 0 && !agentsChoicesEntryPointUnavailable &&
        ReferenceEquals(subscribedViewModel, publication.Owner) &&
        publication.Epoch == Volatile.Read(ref mcpClientSubscriptionEpoch) &&
        publication.ChangeRevision == Volatile.Read(ref mcpClientChangeRevision) &&
        publication.NotificationRevision == Volatile.Read(ref mainAgentNotificationRevision) &&
        publication.NotificationRevision == Volatile.Read(ref mainAgentAppliedRevision) &&
        publication.Id == Volatile.Read(ref nextMcpChoicePublicationId) &&
        publication.Page == agentClientChoicePageIndex &&
        publication.Owner.IsMcpNativeChoiceSnapshotCurrent(publication.Snapshot);

    internal static bool IsCurrentAgentChoiceAction(MainWindowViewModel owner, string actionId) =>
        TryRunNativeManagedChoice(owner.NativeManagedBridgeLifetime, () => IsCurrentAgentChoiceActionOnUi(owner, actionId));

    private static bool IsCurrentAgentChoiceActionOnUi(MainWindowViewModel owner, string actionId)
    {
        if (!Dispatcher.UIThread.CheckAccess()) return false;
        var publication = publishedMcpChoices;
        return publication is { Visible: true } && ReferenceEquals(publication.Owner, owner) &&
            IsMcpChoicePublicationCurrent(publication) && owner.IsSettingsSection &&
            owner.IsSettingsAgentsSection && !owner.IsFirstRunOnboardingActive &&
            publication.Rows.Any(row => string.Equals(row.ActionId, actionId, StringComparison.Ordinal));
    }

    internal static bool TryRunCapturedMcpChoice(MainWindowViewModel owner, string actionId) =>
        TryRunNativeManagedChoice(owner.NativeManagedBridgeLifetime, () => TryRunCapturedMcpChoiceOnUi(owner, actionId));

    private static bool TryRunCapturedMcpChoiceOnUi(MainWindowViewModel owner, string actionId)
    {
        if (!Dispatcher.UIThread.CheckAccess()) return false;
        var publication = publishedMcpChoices;
        if (publication is null || !IsCurrentAgentChoiceAction(owner, actionId)) return false;
        var row = publication.Rows.FirstOrDefault(item => string.Equals(item.ActionId, actionId, StringComparison.Ordinal));
        if (row is null || !ReferenceEquals(publishedMcpChoices, publication) ||
            !IsMcpChoicePublicationCurrent(publication)) return false;
        if (row.PageDirection != 0)
        {
            var count = publication.Snapshot.Clients.Length;
            var lastPage = count == 0 ? 0 : (count - 1) / AgentClientChoicePageSize;
            var page = publication.Page + row.PageDirection;
            if (page < 0 || page > lastPage) return false;
            publishedMcpChoices = null;
            lastAgentChoiceRows = null;
            agentClientChoicePageIndex = page;
            QueueAccessibilityStateRefresh("Helper app choices page changed");
            return true;
        }
        // The captured managed object is the action target. No await, callback
        // or fresh ID lookup occurs between the exact witness and its setter.
        return owner.TryApplyMcpNativeChoice(publication.Snapshot, row.Client, row.Policy, row.Target);
    }

    // Raw semantic page identifiers are retired. Only a published opaque choice
    // can consume the exact page and collection which produced that element.
    internal static bool TryMoveAgentClientChoicePage(MainWindowViewModel owner, int direction, string actionId) => false;

    private static void TrySetAgentChoices(MainWindowViewModel owner, bool visible)
    {
        if (agentsChoicesEntryPointUnavailable || !Dispatcher.UIThread.CheckAccess() ||
            Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0) return;
        var snapshot = owner.CaptureMcpNativeChoiceSnapshot();
        var previous = publishedMcpChoices;
        if (snapshot is not null && previous is not null && ReferenceEquals(previous.Owner, owner) &&
            previous.Visible == visible && IsMcpChoicePublicationCurrent(previous)) return;

        // Publication starts by retiring authority for every earlier native
        // element. Reentrant native callbacks during Begin/Append/End are held.
        publishedMcpChoices = null;
        lastAgentChoiceRows = null;
        var epoch = Volatile.Read(ref mcpClientSubscriptionEpoch);
        if (snapshot is null)
        {
            // Unbound design and headless VMs do not publish MCP choice actions.
            try
            {
                TapalBeginAvaloniaNativeAccessibilityAgentChoices();
                if (epoch != Volatile.Read(ref mcpClientSubscriptionEpoch) ||
                    Volatile.Read(ref accessibilityDispatcherShuttingDown) != 0) return;
                TapalEndAvaloniaNativeAccessibilityAgentChoices();
            }
            catch (EntryPointNotFoundException) { agentsChoicesEntryPointUnavailable = true; }
            return;
        }

        var count = snapshot.Clients.Length;
        var lastPage = count == 0 ? 0 : (count - 1) / AgentClientChoicePageSize;
        agentClientChoicePageIndex = Math.Clamp(agentClientChoicePageIndex, 0, lastPage);
        var id = checked(++nextMcpChoicePublicationId);
        var rows = BuildCapturedMcpChoiceRows(snapshot, visible, agentClientChoicePageIndex, id);
        var publication = new NativeMcpChoicePublication(owner, snapshot, epoch,
            Volatile.Read(ref mcpClientChangeRevision), Volatile.Read(ref mainAgentNotificationRevision),
            id, agentClientChoicePageIndex, visible, rows);
        try
        {
            if (!IsMcpChoicePublicationCurrent(publication)) return;
            TapalBeginAvaloniaNativeAccessibilityAgentChoices();
            if (!IsMcpChoicePublicationCurrent(publication)) return;
            foreach (var row in rows)
            {
                if (!IsMcpChoicePublicationCurrent(publication)) return;
                TapalAppendAvaloniaNativeAccessibilityAgentChoice(row.Title, row.Help, row.ActionId);
                if (!IsMcpChoicePublicationCurrent(publication)) return;
            }
            TapalEndAvaloniaNativeAccessibilityAgentChoices();
            if (!IsMcpChoicePublicationCurrent(publication)) return;
            lastAgentChoiceRows = rows;
            Volatile.Write(ref mcpClientPublishedRevision, publication.ChangeRevision);
            publishedMcpChoices = publication;
        }
        catch (EntryPointNotFoundException)
        {
            agentsChoicesEntryPointUnavailable = true;
            publishedMcpChoices = null;
            lastAgentChoiceRows = null;
            AppStartupTrace.Write("Native helper choices unavailable; updated native accessibility package required.");
        }
        catch
        {
            publishedMcpChoices = null;
            lastAgentChoiceRows = null;
            throw;
        }
    }

    private static NativeAgentChoiceRow[] BuildCapturedMcpChoiceRows(
        MainWindowViewModel.McpNativeChoiceSnapshot snapshot, bool visible, int page, long publicationId)
    {
        if (!visible) return [];
        var rows = new List<NativeAgentChoiceRow>(40);
        string NextActionId() => CapturedMcpChoicePrefix + publicationId.ToString(CultureInfo.InvariantCulture) +
            "-" + rows.Count.ToString(CultureInfo.InvariantCulture);
        // Only fixed code-owned labels and ordinal numbers cross the native
        // ABI. The exact objects and registry IDs remain in managed memory.
        foreach (var policy in snapshot.Policies.Take(8))
            rows.Add(new NativeAgentChoiceRow($"Choose helper policy {policy.Preset}" +
                (ReferenceEquals(policy, snapshot.SelectedPolicy) ? ", selected" : string.Empty),
                "Select the access policy for a new helper app.", NextActionId(), Policy: policy));
        foreach (var target in snapshot.Targets.Take(16))
        {
            var held = target.Target is McpConfigTarget.AntigravityDesktop or McpConfigTarget.AntigravityCli or
                McpConfigTarget.OllamaDesktop or McpConfigTarget.OllamaCli;
            var help = target.Target switch
            {
                McpConfigTarget.AntigravityDesktop =>
                    "Tapal manual entry for Antigravity 2.0 is held because its custom editor and path are unverified.",
                McpConfigTarget.AntigravityCli =>
                    "Tapal manual entry for Antigravity CLI is held until its complete plugin configuration is verified.",
                McpConfigTarget.OllamaDesktop or McpConfigTarget.OllamaCli =>
                    "Ollama has no direct MCP host configuration here. Use a supported MCP host or a verified bridge.",
                _ => "Select this host for manual helper setup."
            };
            rows.Add(new NativeAgentChoiceRow($"{(held ? "Inspect" : "Choose")} helper host {target.Target}" +
                (held ? ", Tapal manual entry unavailable" : string.Empty) +
                (ReferenceEquals(target, snapshot.SelectedTarget) ? ", selected" : string.Empty),
                help, NextActionId(), Target: target));
        }
        var count = snapshot.Clients.Length;
        var pageStart = page * AgentClientChoicePageSize;
        for (var index = pageStart; index < Math.Min(pageStart + AgentClientChoicePageSize, count); index++)
        {
            var client = snapshot.Clients[index];
            if (!IsRegistryAgentClientId(client.Id)) continue;
            rows.Add(new NativeAgentChoiceRow($"Select helper app {index + 1} of {count}" +
                (ReferenceEquals(client, snapshot.SelectedClient) ? ", selected" : string.Empty),
                "Select this registered helper app in Tapal.", NextActionId(), Client: client));
        }
        if (page > 0)
            rows.Add(new NativeAgentChoiceRow("Previous helper app choices", "Show the previous page of registered helper apps.",
                NextActionId(), PageDirection: -1));
        var lastPage = count == 0 ? 0 : (count - 1) / AgentClientChoicePageSize;
        if (page < lastPage)
            rows.Add(new NativeAgentChoiceRow("Next helper app choices", "Show the next page of registered helper apps.",
                NextActionId(), PageDirection: 1));
        return rows.ToArray();
    }
}
