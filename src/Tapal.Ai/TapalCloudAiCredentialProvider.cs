// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.AI.Abstractions;

namespace Tapal.Ai;

/// <summary>
/// Fail-closed <see cref="IAiCloudCredentialProvider"/> enforcing Tapal's live
/// <see cref="IAiAnalysisPolicy"/> before reading protected credential material from host storage.
/// </summary>
public sealed class TapalCloudAiCredentialProvider : IAiCloudCredentialProvider
{
    public const string SecretKeyPrefix = "tapal.ai.cloud.credential.";
    private const int MaxProviderIdLength = 64;

    private readonly IAiAnalysisPolicy _analysisPolicy;
    private readonly Func<string, CancellationToken, Task<string?>>? _secretReader;

    public TapalCloudAiCredentialProvider(
        IAiAnalysisPolicy analysisPolicy,
        Func<string, CancellationToken, Task<string?>>? secretReader = null)
    {
        ArgumentNullException.ThrowIfNull(analysisPolicy);
        _analysisPolicy = analysisPolicy;
        _secretReader = secretReader;
    }

    public static string BuildSecretKey(string providerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        var trimmed = providerId.Trim();
        if (trimmed.Length > MaxProviderIdLength)
            throw new ArgumentException($"Cloud provider identifier exceeds {MaxProviderIdLength} characters.", nameof(providerId));

        foreach (var ch in trimmed)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is ':' or '-' or '_' or '.'))
                throw new ArgumentException("Cloud provider identifier contains disallowed characters.", nameof(providerId));
        }

        if (trimmed.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Cloud provider identifier cannot contain '..'.", nameof(providerId));

        return SecretKeyPrefix + trimmed.ToLowerInvariant();
    }

    public async Task<AiCloudCredentialLease> TryAcquireAsync(string providerId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ct.ThrowIfCancellationRequested();

        var secretKey = BuildSecretKey(providerId);
        var policy = await _analysisPolicy.ApplyAsync(
            new AiAnalysisOptions(IsEnabled: true, UseLocalEmbeddings: false, AllowCloudConnectors: true),
            ct).ConfigureAwait(false);

        if (!policy.IsEnabled || !policy.AllowCloudConnectors)
        {
            return new AiCloudCredentialLease(
                ProviderId: providerId,
                Status: AiCloudCredentialStatus.RevokedOrDenied,
                SecretMaterial: null,
                ExpiresAtUtc: null,
                DiagnosticCode: "tapal_cloud_ai_denied_by_policy");
        }

        if (_secretReader is null)
        {
            return new AiCloudCredentialLease(
                ProviderId: providerId,
                Status: AiCloudCredentialStatus.NotConfigured,
                SecretMaterial: null,
                ExpiresAtUtc: null,
                DiagnosticCode: "cloud_credentials_not_configured");
        }

        try
        {
            var secret = await _secretReader(secretKey, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(secret))
            {
                return new AiCloudCredentialLease(
                    ProviderId: providerId,
                    Status: AiCloudCredentialStatus.NotConfigured,
                    SecretMaterial: null,
                    ExpiresAtUtc: null,
                    DiagnosticCode: "cloud_credentials_not_configured");
            }

            return new AiCloudCredentialLease(
                ProviderId: providerId,
                Status: AiCloudCredentialStatus.Available,
                SecretMaterial: secret,
                ExpiresAtUtc: null,
                DiagnosticCode: "tapal_secret_store_lease");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new AiCloudCredentialLease(
                ProviderId: providerId,
                Status: AiCloudCredentialStatus.ProtectedStorageUnavailable,
                SecretMaterial: null,
                ExpiresAtUtc: null,
                DiagnosticCode: "protected_storage_unavailable");
        }
    }
}
