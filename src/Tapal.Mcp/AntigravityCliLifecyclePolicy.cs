// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Text.Json;

namespace Tapal.Mcp;

public enum AntigravityCliInstallRoute
{
    DirectStagedDirectoryPlacement = 0,
    OfficialAgyPluginInstallCli = 1
}

public enum AntigravityCliLifecycleStatus
{
    HeldUnverifiedDirectPlacement = 0,
    HeldAwaitingHostExecutionAcceptance = 1,
    RejectedIncompleteTwoFilePair = 2
}

public sealed record AntigravityCliLifecycleAssessment(
    AntigravityCliLifecycleStatus Status,
    bool ClaimsActiveOrManagedInstallation,
    bool TwoFilePairStructurallyValid,
    string Detail,
    string? RecommendedCommand);

/// <summary>
/// Truthfully evaluates Tapal's Antigravity CLI plugin setup lifecycle (<c>L2294</c>).
/// Direct staged placement is never treated as activated or host-update-managed without
/// verified <c>agy plugin install</c> acceptance and separate external-file custody.
/// </summary>
public static class AntigravityCliLifecyclePolicy
{
    public const string OfficialInstallCommandPrefix = "agy plugin install ";

    public static AntigravityCliLifecycleAssessment Evaluate(
        string pluginDirectory,
        string? pluginJsonContent,
        string? mcpConfigContent,
        AntigravityCliInstallRoute route,
        bool hostExecutionVerified = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginDirectory);

        if (!IsValidManifestJson(pluginJsonContent) || !IsValidMcpConfigJson(mcpConfigContent))
        {
            return new AntigravityCliLifecycleAssessment(
                Status: AntigravityCliLifecycleStatus.RejectedIncompleteTwoFilePair,
                ClaimsActiveOrManagedInstallation: false,
                TwoFilePairStructurallyValid: false,
                Detail: "Antigravity CLI plugin requires both a valid plugin.json manifest and mcp_config.json with mcpServers.tapal and TAPAL_MCP_TOKEN.",
                RecommendedCommand: $"{OfficialInstallCommandPrefix}\"{pluginDirectory}\"");
        }

        if (route == AntigravityCliInstallRoute.DirectStagedDirectoryPlacement)
        {
            return new AntigravityCliLifecycleAssessment(
                Status: AntigravityCliLifecycleStatus.HeldUnverifiedDirectPlacement,
                ClaimsActiveOrManagedInstallation: false,
                TwoFilePairStructurallyValid: true,
                Detail: "Direct staged directory placement does not prove Antigravity CLI activation or host-update persistence; use official 'agy plugin install' in deferred host verification while preserving external-file custody.",
                RecommendedCommand: $"{OfficialInstallCommandPrefix}\"{pluginDirectory}\"");
        }

        if (!hostExecutionVerified)
        {
            return new AntigravityCliLifecycleAssessment(
                Status: AntigravityCliLifecycleStatus.HeldAwaitingHostExecutionAcceptance,
                ClaimsActiveOrManagedInstallation: false,
                TwoFilePairStructurallyValid: true,
                Detail: "Two-file Antigravity CLI plugin pair is structurally ready for 'agy plugin install', but live host execution acceptance and update-lifecycle verification remain deferred to the final phase.",
                RecommendedCommand: $"{OfficialInstallCommandPrefix}\"{pluginDirectory}\"");
        }

        return new AntigravityCliLifecycleAssessment(
            Status: AntigravityCliLifecycleStatus.HeldAwaitingHostExecutionAcceptance,
            ClaimsActiveOrManagedInstallation: false,
            TwoFilePairStructurallyValid: true,
            Detail: "Host execution acceptance still requires external-file custody and durable multi-file recovery gates before automatic setup can activate.",
            RecommendedCommand: $"{OfficialInstallCommandPrefix}\"{pluginDirectory}\"");
    }

    private static bool IsValidManifestJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            return doc.RootElement.TryGetProperty("name", out var nameProp) &&
                   nameProp.ValueKind == JsonValueKind.String &&
                   !string.IsNullOrWhiteSpace(nameProp.GetString()) &&
                   doc.RootElement.TryGetProperty("description", out var descProp) &&
                   descProp.ValueKind == JsonValueKind.String &&
                   !string.IsNullOrWhiteSpace(descProp.GetString());
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsValidMcpConfigJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("mcpServers", out var servers) ||
                servers.ValueKind != JsonValueKind.Object ||
                !servers.TryGetProperty("tapal", out var tapal) ||
                tapal.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var hasCommand = tapal.TryGetProperty("command", out var cmd) &&
                             cmd.ValueKind == JsonValueKind.String &&
                             !string.IsNullOrWhiteSpace(cmd.GetString());
            var hasArgs = tapal.TryGetProperty("args", out var args) &&
                          args.ValueKind == JsonValueKind.Array;
            var hasToken = tapal.TryGetProperty("env", out var env) &&
                           env.ValueKind == JsonValueKind.Object &&
                           env.TryGetProperty("TAPAL_MCP_TOKEN", out var token) &&
                           token.ValueKind == JsonValueKind.String &&
                           !string.IsNullOrWhiteSpace(token.GetString());

            return hasCommand && hasArgs && hasToken;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
