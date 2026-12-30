// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Innvt.Framework.AI.Abstractions;
using Innvt.Framework.AI.Ava;

namespace Tapal.Ai;

/// <summary>
/// Tapal provenance-isolated memory facade over Framework's <see cref="IMemKernelStore"/>
/// enforcing <c>User [U] &gt; Tool [T] &gt; Assistant [A]</c> across mailbox policies, verified
/// mailbox facts, and untrusted external email content so prompt injection cannot overwrite
/// user mail rules or privacy settings.
/// </summary>
public sealed class TapalMailboxMemKernelService : IAsyncDisposable, IDisposable
{
    public const string DefaultNamespace = "tapal_mailbox_v1";
    public const string UserPrivacyPolicyPrefix = "user.policy.";
    public const string UserMailRulePrefix = "user.rule.";
    public const string VerifiedMailboxFactPrefix = "mailbox.fact.";
    public const string ExternalEmailNotePrefix = "email.external.";

    private readonly IMemKernelStore _store;
    private readonly bool _ownsStore;

    public TapalMailboxMemKernelService(IMemKernelStore store, bool ownsStore = false)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _ownsStore = ownsStore;
    }

    public IMemKernelStore Store => _store;

    public bool IsNativeBackendActive => _store.IsNativeBackendActive;

    public MemKernelStoreConfig Config => _store.Config;

    public static TapalMailboxMemKernelService CreateInMemory(
        string @namespace = DefaultNamespace,
        int capacityBytes = MemKernelStoreConfig.DefaultCapacityBytes,
        string? persistenceSnapshotPath = null)
    {
        var config = new MemKernelStoreConfig(
            CapacityBytes: capacityBytes,
            PersistenceSnapshotPath: persistenceSnapshotPath,
            Namespace: @namespace,
            EnforceStrictTrustPrecedence: true);
        return new TapalMailboxMemKernelService(CreateInMemoryDisposableStore(config), ownsStore: true);
    }

    /// <summary>
    /// Creates an in-memory <see cref="IMemKernelStore"/> wrapped with synchronous <see cref="IDisposable"/>
    /// support alongside <see cref="IAsyncDisposable"/> for synchronous DI container lifetimes.
    /// </summary>
    public static IMemKernelStore CreateInMemoryDisposableStore(MemKernelStoreConfig? config = null)
    {
        var effective = config ?? new MemKernelStoreConfig();
        effective.Validate();
        return new SyncDisposableMemKernelStore(AvaMemKernelStore.CreateInMemory(effective));
    }

    public static TapalMailboxMemKernelService OpenNative(
        IAvaMemKernelNativeApi nativeApi,
        string @namespace = DefaultNamespace,
        int capacityBytes = MemKernelStoreConfig.DefaultCapacityBytes,
        string? persistenceSnapshotPath = null)
    {
        ArgumentNullException.ThrowIfNull(nativeApi);
        var config = new MemKernelStoreConfig(
            CapacityBytes: capacityBytes,
            PersistenceSnapshotPath: persistenceSnapshotPath,
            Namespace: @namespace,
            EnforceStrictTrustPrecedence: true);
        return new TapalMailboxMemKernelService(AvaMemKernelStore.OpenNative(nativeApi, config), ownsStore: true);
    }

    public static bool TryOpenStagedNative(
        string? baseDirectory,
        [NotNullWhen(true)] out TapalMailboxMemKernelService? service,
        out string? errorMessage,
        string @namespace = DefaultNamespace,
        int capacityBytes = MemKernelStoreConfig.DefaultCapacityBytes,
        string? persistenceSnapshotPath = null)
    {
        service = null;
        var config = new MemKernelStoreConfig(
            CapacityBytes: capacityBytes,
            PersistenceSnapshotPath: persistenceSnapshotPath,
            Namespace: @namespace,
            EnforceStrictTrustPrecedence: true);
        config.Validate();

        if (!AvaNativeLibraryApi.TryLoadDefault(out var api, out errorMessage, baseDirectory))
            return false;

        if (!api.HasMemKernelExports || !api.TryCreateMemKernelNativeApi(out var nativeApi))
        {
            api.TryReleaseUnenteredLibrary();
            errorMessage = "Loaded Ava native library does not export all 7 ava_memkernel_* symbols.";
            return false;
        }

        if (!AvaMemKernelStore.TryOpenNative(nativeApi, config, out var store, out errorMessage))
        {
            api.TryReleaseUnenteredLibrary();
            return false;
        }

        service = new TapalMailboxMemKernelService(store, ownsStore: true);
        return true;
    }

    public Task<MemKernelUpsertResult> RecordUserPrivacyPolicyAsync(
        string policyKey,
        string policyStatement,
        string sourceId = "tapal.user.policy",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        return _store.UpsertFactAsync(
            new MemKernelFact(
                Key: NormalizePrefixedKey(UserPrivacyPolicyPrefix, policyKey, nameof(policyKey)),
                Value: policyStatement,
                TrustRing: MemKernelTrustRing.User,
                Zone: MemKernelZone.Identity,
                SourceId: sourceId.Trim(),
                Tags: ImmutableArray.Create("privacy", "user-policy")),
            ct);
    }

    public Task<MemKernelUpsertResult> RecordUserMailRuleAsync(
        string ruleId,
        string ruleStatement,
        string sourceId = "tapal.user.rule",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        return _store.UpsertFactAsync(
            new MemKernelFact(
                Key: NormalizePrefixedKey(UserMailRulePrefix, ruleId, nameof(ruleId)),
                Value: ruleStatement,
                TrustRing: MemKernelTrustRing.User,
                Zone: MemKernelZone.Identity,
                SourceId: sourceId.Trim(),
                Tags: ImmutableArray.Create("mail-rule", "user-policy")),
            ct);
    }

    public Task<MemKernelUpsertResult> RecordVerifiedMailboxFactAsync(
        string factKey,
        string verifiedStatement,
        string sourceId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        return _store.UpsertFactAsync(
            new MemKernelFact(
                Key: NormalizePrefixedKey(VerifiedMailboxFactPrefix, factKey, nameof(factKey)),
                Value: verifiedStatement,
                TrustRing: MemKernelTrustRing.Tool,
                Zone: MemKernelZone.VerifiedFacts,
                SourceId: sourceId.Trim(),
                Tags: ImmutableArray.Create("verified-mailbox")),
            ct);
    }

    /// <summary>
    /// Records untrusted external email text strictly in the lowest <see cref="MemKernelTrustRing.Assistant"/>
    /// ring (<c>[A]</c>). The trimmed caller-supplied <paramref name="key"/> is preserved verbatim so any
    /// prompt-injection attempt targeting a protected <c>[U]</c> policy/rule or <c>[T]</c> mailbox key
    /// fails closed with <c>trust_ring_violation</c>.
    /// </summary>
    public Task<MemKernelUpsertResult> RecordUntrustedExternalEmailContentAsync(
        string key,
        string emailExcerpt,
        string senderSourceId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(emailExcerpt);
        ArgumentException.ThrowIfNullOrWhiteSpace(senderSourceId);

        return _store.UpsertFactAsync(
            new MemKernelFact(
                Key: key.Trim(),
                Value: emailExcerpt,
                TrustRing: MemKernelTrustRing.Assistant,
                Zone: MemKernelZone.WorkingContext,
                SourceId: senderSourceId.Trim(),
                Tags: ImmutableArray.Create("external-email", "untrusted")),
            ct);
    }

    public Task<MemKernelIngestResult> IngestUntrustedEmailExtractionAsync(
        string task,
        string extractionReport,
        CancellationToken ct = default) =>
        _store.IngestSubagentReportAsync(task, extractionReport, MemKernelTrustRing.Assistant, ct);

    public Task<MemKernelSubagentBrief> BuildMailboxPromptBriefAsync(
        string task,
        int tokenBudget = 1024,
        CancellationToken ct = default) =>
        _store.BuildSubagentBriefAsync(task, tokenBudget, ct);

    public Task<MemKernelQueryResult> QueryTrustedPoliciesAndFactsAsync(
        string queryText,
        int maxResults = 16,
        CancellationToken ct = default) =>
        _store.QueryAsync(
            new MemKernelQuery(
                QueryText: queryText,
                MaxResults: maxResults,
                MaxTrustRingFilter: MemKernelTrustRing.Tool),
            ct);

    public Task<MemKernelQueryResult> QueryAllAsync(
        string queryText,
        int maxResults = 16,
        CancellationToken ct = default) =>
        _store.QueryAsync(
            new MemKernelQuery(
                QueryText: queryText,
                MaxResults: maxResults,
                MaxTrustRingFilter: MemKernelTrustRing.Assistant),
            ct);

    public Task<MemKernelSnapshot> SnapshotAsync(CancellationToken ct = default) =>
        _store.SnapshotAsync(ct);

    public ValueTask DisposeAsync() =>
        _ownsStore ? _store.DisposeAsync() : ValueTask.CompletedTask;

    public void Dispose()
    {
        if (!_ownsStore)
            return;

        if (_store is IDisposable syncDisposable)
        {
            syncDisposable.Dispose();
            return;
        }

        _store.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static string NormalizePrefixedKey(string prefix, string rawKey, string paramName)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
            throw new ArgumentException("MemKernel fact key must not be null, empty, or whitespace.", paramName);

        var trimmed = rawKey.Trim();
        return trimmed.StartsWith(prefix, StringComparison.Ordinal) ? trimmed : $"{prefix}{trimmed}";
    }

    private sealed class SyncDisposableMemKernelStore(IMemKernelStore inner) : IMemKernelStore, IDisposable
    {
        public MemKernelStoreConfig Config => inner.Config;

        public bool IsNativeBackendActive => inner.IsNativeBackendActive;

        public Task<MemKernelSubagentBrief> BuildSubagentBriefAsync(string task, int tokenBudget, CancellationToken ct = default) =>
            inner.BuildSubagentBriefAsync(task, tokenBudget, ct);

        public Task<MemKernelIngestResult> IngestSubagentReportAsync(
            string task,
            string report,
            MemKernelTrustRing trustRing,
            CancellationToken ct = default) =>
            inner.IngestSubagentReportAsync(task, report, trustRing, ct);

        public Task<MemKernelUpsertResult> UpsertFactAsync(MemKernelFact fact, CancellationToken ct = default) =>
            inner.UpsertFactAsync(fact, ct);

        public Task<MemKernelQueryResult> QueryAsync(MemKernelQuery query, CancellationToken ct = default) =>
            inner.QueryAsync(query, ct);

        public Task<MemKernelSnapshot> SnapshotAsync(CancellationToken ct = default) =>
            inner.SnapshotAsync(ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        public void Dispose()
        {
            if (inner is IDisposable syncDisposable)
            {
                syncDisposable.Dispose();
                return;
            }

            inner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
