// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

/// <summary>
/// Persists the trusted external Stop-history generation and canonical digest head (<c>L1182</c>)
/// inside <see cref="ISecretStore"/> (external to the SQLCipher database file) so valid older
/// database backups lacking newer Stop markers or tombstones are deterministically detected.
/// </summary>
public sealed class SecretStoreProviderContentStopHistoryHeadStore : IProviderContentStopHistoryHeadStore
{
    public const string DefaultSecretName = "tapal.stop.history.head.v1";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private static readonly ProviderContentStopHistoryHeadSnapshot InvalidSentinelHead =
        new(-1, -1, -1, -1, "invalid-external-head", DateTimeOffset.UnixEpoch);

    private readonly ISecretStore secretStore;
    private readonly string secretName;

    public SecretStoreProviderContentStopHistoryHeadStore(
        ISecretStore secretStore,
        string secretName = DefaultSecretName)
    {
        this.secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        if (string.IsNullOrWhiteSpace(secretName))
            throw new ArgumentException("Secret name must not be blank.", nameof(secretName));
        this.secretName = secretName;
    }

    public async Task<ProviderContentStopHistoryHeadSnapshot?> ReadTrustedHeadAsync(
        CancellationToken cancellationToken)
    {
        var raw = await secretStore.ReadAsync(secretName, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        try
        {
            var payload = JsonSerializer.Deserialize<PersistedHeadPayload>(raw, SerializerOptions);
            if (payload is null ||
                payload.Generation is null ||
                payload.LiveOperationCount is null ||
                payload.RetiredOperationCount is null ||
                payload.RemovalTombstoneCount is null ||
                string.IsNullOrWhiteSpace(payload.CanonicalDigestSha256Hex) ||
                string.IsNullOrWhiteSpace(payload.CapturedAtUtc) ||
                !DateTimeOffset.TryParse(
                    payload.CapturedAtUtc,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var capturedAtUtc))
            {
                return InvalidSentinelHead;
            }

            return new ProviderContentStopHistoryHeadSnapshot(
                payload.Generation.Value,
                payload.LiveOperationCount.Value,
                payload.RetiredOperationCount.Value,
                payload.RemovalTombstoneCount.Value,
                payload.CanonicalDigestSha256Hex,
                capturedAtUtc);
        }
        catch (JsonException)
        {
            // Fail closed on corrupt/tampered external metadata so Stop admission halts.
            return InvalidSentinelHead;
        }
    }

    public Task WriteTrustedHeadAsync(
        ProviderContentStopHistoryHeadSnapshot head,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(head);
        var payload = new PersistedHeadPayload
        {
            Generation = head.MonotonicGeneration,
            EntryCount = checked(head.LiveOperationCount + head.RetiredOperationCount + head.RemovalTombstoneCount),
            LiveOperationCount = head.LiveOperationCount,
            RetiredOperationCount = head.RetiredOperationCount,
            RemovalTombstoneCount = head.RemovalTombstoneCount,
            CanonicalDigestSha256Hex = head.CanonicalHeadDigest,
            CapturedAtUtc = head.RecordedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
        };
        var json = JsonSerializer.Serialize(payload, SerializerOptions);
        return secretStore.SaveAsync(secretName, json, cancellationToken);
    }

    private sealed class PersistedHeadPayload
    {
        [JsonPropertyName("generation")]
        public long? Generation { get; set; }

        [JsonPropertyName("entryCount")]
        public long? EntryCount { get; set; }

        [JsonPropertyName("liveOperationCount")]
        public long? LiveOperationCount { get; set; }

        [JsonPropertyName("retiredOperationCount")]
        public long? RetiredOperationCount { get; set; }

        [JsonPropertyName("removalTombstoneCount")]
        public long? RemovalTombstoneCount { get; set; }

        [JsonPropertyName("canonicalDigestSha256Hex")]
        public string? CanonicalDigestSha256Hex { get; set; }

        [JsonPropertyName("capturedAtUtc")]
        public string? CapturedAtUtc { get; set; }
    }
}
