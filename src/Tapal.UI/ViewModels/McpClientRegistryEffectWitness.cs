using Tapal.Mcp;

namespace Tapal.App.ViewModels;

internal enum McpRevocationObservation { ChangedToRevoked, AlreadyRevoked }

// These are bounded observations of the registry's current answer, not a claim
// of crash durability or an atomic transaction across an injected registry.
internal static class McpClientRegistryEffectWitness
{
    internal static async Task<McpClientRegistrationResult> ConfirmRegistrationAsync(
        IMcpClientRegistry registry, string name, McpClientPolicyPreset policy,
        CancellationToken cancellationToken)
    {
        var registration = McpClientPresentationAdmission.AdmitRegistration(
            await registry.RegisterAsync(name, policy, cancellationToken).ConfigureAwait(false));
        var current = McpClientPresentationAdmission.AdmitList(
            await registry.ListAsync(cancellationToken).ConfigureAwait(false));
        var stored = FindExact(current, registration.Client.Id, registration.Client.TokenHash);
        if (stored is null || stored.RevokedAt is not null ||
            !SameStoredRegistration(stored, registration.Client))
            throw Unconfirmed();
        return registration;
    }

    internal static async Task<McpRevocationObservation> ConfirmRevocationAsync(
        IMcpClientRegistry registry, string clientId, string? tokenHash,
        CancellationToken cancellationToken)
    {
        if (tokenHash is null) throw Unconfirmed();
        var before = McpClientPresentationAdmission.AdmitList(
            await registry.ListAsync(cancellationToken).ConfigureAwait(false));
        var prior = FindExact(before, clientId, tokenHash);
        if (prior is null) throw Unconfirmed();

        var wasActive = prior.RevokedAt is null;
        if (wasActive)
            await registry.RevokeAsync(clientId, cancellationToken).ConfigureAwait(false);

        var after = McpClientPresentationAdmission.AdmitList(
            await registry.ListAsync(cancellationToken).ConfigureAwait(false));
        var current = FindExact(after, clientId, tokenHash);
        if (current is null || current.RevokedAt is null ||
            !SameStoredRegistration(current, prior))
            throw Unconfirmed();
        return wasActive
            ? McpRevocationObservation.ChangedToRevoked
            : McpRevocationObservation.AlreadyRevoked;
    }

    private static AgentClient? FindExact(AgentClient[] clients, string id, string hash)
    {
        foreach (var client in clients)
        {
            if (!string.Equals(client.Id, id, StringComparison.Ordinal)) continue;
            return string.Equals(client.TokenHash, hash, StringComparison.OrdinalIgnoreCase)
                ? client : null;
        }
        return null;
    }

    private static bool SameStoredRegistration(AgentClient left, AgentClient right) =>
        string.Equals(left.Id, right.Id, StringComparison.Ordinal) &&
        string.Equals(left.TokenHash, right.TokenHash, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.DisplayName, right.DisplayName, StringComparison.Ordinal) &&
        left.CreatedAt == right.CreatedAt &&
        left.Policy.SendActions == right.Policy.SendActions &&
        left.Policy.DestructiveActions == right.Policy.DestructiveActions &&
        left.Policy.RequestsPerMinute == right.Policy.RequestsPerMinute &&
        left.Policy.Permissions.SetEquals(right.Policy.Permissions);

    private static InvalidDataException Unconfirmed() =>
        new("The current helper registry effect could not be confirmed.");
}
