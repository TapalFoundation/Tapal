using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Text;
using System.Security.Cryptography;
using System.Buffers.Binary;
using Tapal.Platform;

namespace Tapal.Mcp;

public sealed record McpConfigInstallResult(
    McpConfigTarget Target,
    string DisplayName,
    bool IsInstalled,
    string Detail,
    string? Path,
    IReadOnlyList<McpConfigFileOperation>? Operations = null);

public sealed record McpConfigFileOperation(
    string Path,
    bool ExistedBefore,
    string SanitizedPreview);

public sealed record McpConfigDryRunResult(
    McpConfigTarget Target,
    string DisplayName,
    bool CanInstall,
    string Detail,
    string? Path,
    IReadOnlyList<McpConfigFileOperation> Operations);

public sealed record McpConfigRollbackResult(
    bool Succeeded,
    string Detail,
    IReadOnlyList<string> Paths);

// The ticket is an unrelated random handle. Exact config bytes are not exposed
// through the public preview properties, and its keyed fingerprint is private.
public sealed record McpConfigApprovalPreview(
    IReadOnlyList<McpConfigDryRunResult> Previews,
    string? ApprovalTicket,
    string Detail);

public sealed class McpConfigInstaller : IAsyncDisposable
{
    private const string ServerName = "tapal";
    private const string TapalBlockPattern = @"(?s)# Tapal MCP begin.*?# Tapal MCP end\s*";
    private const int MaxConfigBytes = 8 * 1024 * 1024;
    private const string AutomaticPublicationHeldDetail =
        "Automatic helper app setup is held until external file identity, metadata-preserving conditional publication, and durable multi-file recovery are verified. Use manual setup for supported hosts; no app files changed.";
    private static readonly TimeSpan ConfigRegexTimeout = TimeSpan.FromSeconds(2);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly McpConfigGenerator generator;
    private readonly string homeDirectory;
    private readonly SemaphoreSlim installGate = new(1, 1);
    private readonly byte[] approvalKey = RandomNumberGenerator.GetBytes(32);
    private readonly object disposalLock = new();
    private Task? disposalTask;
    private bool closing;
    private PendingApproval? pendingApproval;
    private IReadOnlyList<PlannedFileChange> lastAppliedOperations = [];
    private IReadOnlyList<PlannedFileChange> unconfirmedOperations = [];
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // There is deliberately no Ready variant. Adding one requires replacing
    // the path-based publisher with retained external-file custody and durable
    // batch recovery, rather than flipping a feature flag.
    private abstract record AutomaticPublicationAdmission
    {
        public sealed record Held(string Detail) : AutomaticPublicationAdmission;
    }
    private static readonly AutomaticPublicationAdmission CurrentAutomaticPublicationAdmission =
        new AutomaticPublicationAdmission.Held(AutomaticPublicationHeldDetail);

    private sealed record PendingApproval(string Ticket, byte[] Fingerprint);
    private sealed record DirectoryState(string Path, bool Existed);
    private sealed class PlannedFileChange(
        string path,
        bool existedBefore,
        string sanitizedPreview,
        byte[]? originalBytes,
        byte[]? updatedBytes)
    {
        public string Path { get; } = path;
        public bool ExistedBefore { get; } = existedBefore;
        public string SanitizedPreview { get; } = sanitizedPreview;
        public byte[]? OriginalBytes { get; } = originalBytes;
        public byte[]? UpdatedBytes { get; } = updatedBytes;

        public void ClearBytesExcept(HashSet<byte[]> retained)
        {
            if (OriginalBytes is not null && !retained.Contains(OriginalBytes))
                CryptographicOperations.ZeroMemory(OriginalBytes);
            if (UpdatedBytes is not null && !retained.Contains(UpdatedBytes))
                CryptographicOperations.ZeroMemory(UpdatedBytes);
        }
    }
    private sealed record PlannedPreview(
        McpConfigTarget Target,
        string DisplayName,
        bool CanInstall,
        string Detail,
        string? Path,
        IReadOnlyList<PlannedFileChange> Operations);
    private sealed record ApprovalPlan(
        IReadOnlyList<McpConfigTargetProfile> Profiles,
        IReadOnlyList<PlannedPreview> Previews,
        IReadOnlyList<PlannedFileChange> Operations,
        IReadOnlyList<DirectoryState> Directories,
        bool CanInstall,
        string Detail);

    public McpConfigInstaller(McpConfigGenerator generator, string? homeDirectory = null)
    {
        this.generator = generator;
        this.homeDirectory = string.IsNullOrWhiteSpace(homeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDirectory;
    }

    public IReadOnlyList<McpConfigTargetProfile> Profiles => generator.GetProfiles(homeDirectory);

    public ValueTask DisposeAsync()
    {
        lock (disposalLock)
        {
            if (disposalTask is null)
            {
                Volatile.Write(ref closing, true);
                disposalTask = DisposeCoreAsync();
            }
            return new ValueTask(disposalTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        // Do not dispose the semaphore: a caller may already be queued on it.
        await installGate.WaitAsync();
        try
        {
            ClearPendingApproval();
            ClearUnretainedBytes(RetainedOperations(), []);
            lastAppliedOperations = [];
            unconfirmedOperations = [];
            CryptographicOperations.ZeroMemory(approvalKey);
        }
        finally
        {
            installGate.Release();
        }
    }

    private void ThrowIfClosing()
    {
        if (Volatile.Read(ref closing))
            throw new ObjectDisposedException(nameof(McpConfigInstaller));
    }

    private static void ClearUnretainedBytes(
        IEnumerable<PlannedFileChange> candidates,
        IReadOnlyList<PlannedFileChange> retained)
    {
        var retainedBytes = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        foreach (var operation in retained)
        {
            if (operation.OriginalBytes is not null)
                retainedBytes.Add(operation.OriginalBytes);
            if (operation.UpdatedBytes is not null)
                retainedBytes.Add(operation.UpdatedBytes);
        }
        foreach (var operation in candidates)
            operation.ClearBytesExcept(retainedBytes);
    }

    private static IEnumerable<PlannedFileChange> AllPlanOperations(ApprovalPlan plan) =>
        plan.Previews.SelectMany(preview => preview.Operations).Concat(plan.Operations);

    private IReadOnlyList<PlannedFileChange> RetainedOperations() =>
        unconfirmedOperations.Count == 0 ? lastAppliedOperations :
        [.. lastAppliedOperations, .. unconfirmedOperations];

    private const string UnconfirmedPublicationDetail =
        "A prior helper config publication was not confirmed. Inspect the target manually, then restart Tapal and preview again.";

    private async Task<PlannedPreview> PreviewProfileAsync(
        McpConfigTargetProfile profile,
        string token,
        CancellationToken cancellationToken)
    {
        var target = profile.Target;
        if (profile.InstallMode == McpConfigInstallMode.BridgeRequired)
        {
            return new PlannedPreview(
                target,
                profile.DisplayName,
                false,
                profile.Description,
                null,
                []);
        }
        if (!profile.IsAutomatic)
        {
            return new PlannedPreview(
                target, profile.DisplayName, false, profile.Description, profile.ConfigPath, []);
        }

        try
        {
            McpConfigGenerator.RequireFiniteToken(token);
            var operations = profile.InstallMode switch
            {
                McpConfigInstallMode.TomlFile =>
                    [await CreateTomlOperationAsync(profile.ConfigPath, token, cancellationToken)],
                McpConfigInstallMode.AntigravityCliPlugin =>
                    await CreateAntigravityCliPluginOperationsAsync(profile.ConfigPath, token, cancellationToken),
                _ =>
                    [await CreateJsonOperationAsync(profile.ConfigPath, token, cancellationToken)]
            };

            return new PlannedPreview(
                target,
                profile.DisplayName,
                true,
                $"{operations.Count} file change(s) ready. {profile.RestartHint}",
                profile.ConfigPath,
                operations);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            JsonException or ArgumentException or DecoderFallbackException or EncoderFallbackException or
            RegexMatchTimeoutException)
        {
            var detail = exception switch
            {
                RegexMatchTimeoutException => "MCP config scan exceeded its deadline; review the config manually.",
                JsonException => "MCP config is not a supported JSON object; review the original file manually.",
                DecoderFallbackException or EncoderFallbackException =>
                    "MCP config encoding could not be read safely; review the original file manually.",
                UnauthorizedAccessException => "MCP config permission was denied; review the target file.",
                _ => "MCP config preview could not be completed safely; review the target and retry."
            };
            return new PlannedPreview(
                target,
                profile.DisplayName,
                false,
                detail,
                profile.ConfigPath,
                []);
        }
    }

    public async Task<McpConfigApprovalPreview> PreviewForApprovalAsync(
        string token,
        CancellationToken cancellationToken)
    {
        await installGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfClosing();
            // A new or failed preview always revokes the previous approval.
            ClearPendingApproval();
            if (unconfirmedOperations.Count > 0)
                return new McpConfigApprovalPreview([], null, UnconfirmedPublicationDetail);
            if (CurrentAutomaticPublicationAdmission is AutomaticPublicationAdmission.Held held)
                return HeldAutomaticPreview(held.Detail);
            var plan = await BuildApprovalPlanAsync(token, cancellationToken);
            try
            {
                var publicPreviews = SanitizePreviews(plan.Previews);
                if (!plan.CanInstall)
                    return new McpConfigApprovalPreview(publicPreviews, null, plan.Detail);

                var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                pendingApproval = new PendingApproval(ticket, Fingerprint(plan));
                return new McpConfigApprovalPreview(publicPreviews, ticket,
                    "Review these changes, then choose Configure Apps to approve this exact plan.");
            }
            finally
            {
                ClearUnretainedBytes(AllPlanOperations(plan), RetainedOperations());
            }
        }
        finally
        {
            installGate.Release();
        }
    }

    public async Task<IReadOnlyList<McpConfigInstallResult>> InstallApprovedAsync(
        string token,
        string? approvalTicket,
        CancellationToken cancellationToken)
    {
        await installGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfClosing();
            if (unconfirmedOperations.Count > 0)
            {
                ClearPendingApproval();
                return RefusedInstallResults(UnconfirmedPublicationDetail);
            }
            if (CurrentAutomaticPublicationAdmission is AutomaticPublicationAdmission.Held held)
            {
                ClearPendingApproval();
                return RefusedInstallResults(held.Detail);
            }
            // Consume before any generation, file read, directory creation, or write.
            var approval = pendingApproval;
            pendingApproval = null;
            if (approval is null || string.IsNullOrEmpty(approvalTicket) ||
                !string.Equals(approval.Ticket, approvalTicket, StringComparison.Ordinal))
            {
                if (approval is not null)
                    CryptographicOperations.ZeroMemory(approval.Fingerprint);
                return RefusedInstallResults(
                    "No current approval matches this configuration. Preview Changes again.");
            }

            ApprovalPlan? plan = null;
            IReadOnlyList<PlannedFileChange>? previous = null;
            var hasStructuredOutcome = false;
            try
            {
                plan = await BuildApprovalPlanAsync(token, cancellationToken);
                var publicPreviews = SanitizePreviews(plan.Previews);
                if (!plan.CanInstall)
                    return InstallResults(publicPreviews, false,
                        "Helper configuration changed since preview. Preview Changes again; no files changed.");

                var currentFingerprint = Fingerprint(plan);
                try
                {
                    if (!CryptographicOperations.FixedTimeEquals(
                            approval.Fingerprint, currentFingerprint))
                        return InstallResults(publicPreviews, false,
                            "Helper configuration changed since preview. Preview Changes again; no files changed.");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(currentFingerprint);
                }

                previous = lastAppliedOperations;
                ApplyBatchOutcome outcome;
                try
                {
                    outcome = await ApplyBatchAsync(plan.Operations, cancellationToken);
                }
                catch
                {
                    // Without a structured compensation result, keep every selected
                    // operation until disposal and refuse another install.
                    unconfirmedOperations = plan.Operations;
                    throw;
                }
                lastAppliedOperations = outcome.Pending.Count > 0 ? outcome.Pending :
                    outcome.Succeeded && outcome.Applied.Count > 0 ? outcome.Applied : previous;
                unconfirmedOperations = outcome.Unconfirmed is null ? [] : [outcome.Unconfirmed];
                hasStructuredOutcome = true;
                return InstallResults(publicPreviews, outcome.Succeeded, outcome.Detail);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(approval.Fingerprint);
                // Only a structured outcome identifies the selected operation
                // whose publication may be unconfirmed. On an unhandled Apply
                // exception, clear duplicate previews but preserve selected bytes.
                if (plan is not null)
                {
                    if (previous is null || hasStructuredOutcome)
                        ClearUnretainedBytes(AllPlanOperations(plan), RetainedOperations());
                    else
                        ClearUnretainedBytes(
                            plan.Previews.SelectMany(preview => preview.Operations),
                            plan.Operations.Concat(RetainedOperations()).ToArray());
                }
                if (hasStructuredOutcome && previous is not null)
                    ClearUnretainedBytes(previous, RetainedOperations());
            }
        }
        finally
        {
            installGate.Release();
        }
    }

    private async Task<ApprovalPlan> BuildApprovalPlanAsync(
        string token,
        CancellationToken cancellationToken)
    {
        var profiles = Profiles.OrderBy(profile => (int)profile.Target).ToArray();
        var previews = new List<PlannedPreview>(profiles.Length);
        try
        {
            foreach (var profile in profiles)
                previews.Add(await PreviewProfileAsync(profile, token, cancellationToken));

            if (profiles.Length == 0 ||
                profiles.Any(profile => profile.IsAutomatic &&
                    !previews.Any(preview => preview.Target == profile.Target &&
                        preview.CanInstall && preview.Operations.Count > 0)))
                return new ApprovalPlan(profiles, previews, [], [], false,
                    "One or more automatic helper targets could not be previewed. Review them and preview again.");
            if (!TryDeduplicate(previews.SelectMany(preview => preview.Operations), out var operations))
                return new ApprovalPlan(profiles, previews, [], [], false,
                    "Shared helper targets disagree. Review them and preview again.");
            if (operations.Count == 0)
                return new ApprovalPlan(profiles, previews, [], [], false,
                    "No automatic helper configuration is ready for approval.");

            try
            {
                var directories = CaptureDirectoryState(operations);
                return new ApprovalPlan(profiles, previews, operations, directories, true, string.Empty);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return new ApprovalPlan(profiles, previews, [], [], false,
                    "A helper configuration parent directory could not be checked safely. Review it and preview again.");
            }
        }
        catch
        {
            ClearUnretainedBytes(previews.SelectMany(preview => preview.Operations), []);
            throw;
        }
    }

    private static IReadOnlyList<DirectoryState> CaptureDirectoryState(
        IReadOnlyList<PlannedFileChange> operations)
    {
        var directories = new Dictionary<string, DirectoryState>(PathComparer);
        foreach (var operation in operations)
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(operation.Path)) ??
                throw new IOException("A helper configuration path has no parent directory.");
            while (!directories.ContainsKey(directory))
            {
                var info = new DirectoryInfo(directory);
                if (info.LinkTarget is not null)
                    throw new IOException("Helper configuration parent symlinks are not changed automatically.");
                if (!info.Exists && File.Exists(directory))
                    throw new IOException("A helper configuration parent is not a directory.");
                directories.Add(directory, new DirectoryState(directory, info.Exists));
                var parent = Path.GetDirectoryName(directory);
                if (parent is null || PathComparer.Equals(parent, directory))
                    break;
                directory = parent;
            }
        }
        return directories.Values.OrderBy(item => item.Path, StringComparer.Ordinal).ToArray();
    }

    private byte[] Fingerprint(ApprovalPlan plan)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, approvalKey);
        AppendString(hash, "Tapal.McpConfigApproval.v1");
        AppendInt(hash, plan.Profiles.Count);
        foreach (var profile in plan.Profiles)
        {
            AppendInt(hash, (int)profile.Target);
            AppendString(hash, profile.DisplayName);
            AppendInt(hash, (int)profile.InstallMode);
            AppendString(hash, string.IsNullOrEmpty(profile.ConfigPath)
                ? string.Empty : Path.GetFullPath(profile.ConfigPath));
            AppendString(hash, profile.Description);
            AppendInt(hash, profile.IsAutomatic ? 1 : 0);
            AppendString(hash, profile.RestartHint);
        }
        AppendInt(hash, plan.Previews.Count);
        foreach (var preview in plan.Previews)
        {
            AppendInt(hash, (int)preview.Target);
            AppendString(hash, preview.DisplayName);
            AppendInt(hash, preview.CanInstall ? 1 : 0);
            AppendString(hash, string.IsNullOrEmpty(preview.Path)
                ? string.Empty : Path.GetFullPath(preview.Path));
            AppendInt(hash, preview.Operations.Count);
            foreach (var operation in preview.Operations)
                AppendString(hash, Path.GetFullPath(operation.Path));
        }
        AppendInt(hash, plan.Operations.Count);
        foreach (var operation in plan.Operations.OrderBy(item => item.Path, StringComparer.Ordinal))
        {
            AppendString(hash, Path.GetFullPath(operation.Path));
            AppendInt(hash, operation.ExistedBefore ? 1 : 0);
            AppendBytes(hash, operation.OriginalBytes);
            AppendBytes(hash, operation.UpdatedBytes);
        }
        AppendInt(hash, plan.Directories.Count);
        foreach (var directory in plan.Directories)
        {
            AppendString(hash, directory.Path);
            AppendInt(hash, directory.Existed ? 1 : 0);
        }
        return hash.GetHashAndReset();
    }

    private static void AppendInt(IncrementalHash hash, int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        hash.AppendData(bytes);
    }

    private static void AppendString(IncrementalHash hash, string value)
    {
        var bytes = StrictUtf8.GetBytes(value);
        try { AppendBytes(hash, bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void AppendBytes(IncrementalHash hash, byte[]? bytes)
    {
        AppendInt(hash, bytes?.Length ?? -1);
        if (bytes is not null)
            hash.AppendData(bytes);
    }

    private void ClearPendingApproval()
    {
        if (pendingApproval is { } approval)
            CryptographicOperations.ZeroMemory(approval.Fingerprint);
        pendingApproval = null;
    }

    private McpConfigApprovalPreview HeldAutomaticPreview(string detail)
    {
        var previews = Profiles.Select(profile => new McpConfigDryRunResult(
            profile.Target,
            profile.DisplayName,
            false,
            profile.IsAutomatic ? detail : profile.Description,
            string.IsNullOrEmpty(profile.ConfigPath) ? null : profile.ConfigPath,
            [])).ToArray();
        return new McpConfigApprovalPreview(previews, null, detail);
    }

    private static IReadOnlyList<McpConfigDryRunResult> SanitizePreviews(
        IReadOnlyList<PlannedPreview> privatePreviews) =>
        privatePreviews.Select(preview => new McpConfigDryRunResult(
            preview.Target, preview.DisplayName, preview.CanInstall, preview.Detail, preview.Path,
            preview.Operations.Select(operation => new McpConfigFileOperation(
                operation.Path, operation.ExistedBefore, operation.SanitizedPreview)).ToArray())).ToArray();

    private IReadOnlyList<McpConfigInstallResult> RefusedInstallResults(string detail) =>
        Profiles.Select(profile => new McpConfigInstallResult(
            profile.Target, profile.DisplayName, false, detail,
            string.IsNullOrEmpty(profile.ConfigPath) ? null : profile.ConfigPath)).ToArray();

    private static IReadOnlyList<McpConfigInstallResult> InstallResults(
        IReadOnlyList<McpConfigDryRunResult> previews, bool succeeded, string detail) =>
        previews.Select(preview => new McpConfigInstallResult(
                preview.Target, preview.DisplayName, succeeded && preview.CanInstall,
                preview.CanInstall ? detail : preview.Detail, preview.Path, preview.Operations))
            .ToArray();

    public async Task<McpConfigRollbackResult> RollbackLastInstallAsync(
        CancellationToken cancellationToken)
    {
        await installGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfClosing();
            ClearPendingApproval();
            if (unconfirmedOperations.Count > 0)
                return new McpConfigRollbackResult(false, UnconfirmedPublicationDetail, []);
            if (lastAppliedOperations.Count == 0)
                return new McpConfigRollbackResult(false,
                    "No applied MCP config install is available to roll back.", []);
            var previous = lastAppliedOperations;
            var outcome = await RollbackOperationsAsync(previous, cancellationToken);
            lastAppliedOperations = outcome.Pending;
            ClearUnretainedBytes(previous, lastAppliedOperations);
            return new McpConfigRollbackResult(outcome.Succeeded, outcome.Detail, outcome.RestoredPaths);
        }
        finally
        {
            installGate.Release();
        }
    }

    private async Task<PlannedFileChange> CreateTomlOperationAsync(
        string path,
        string token,
        CancellationToken cancellationToken)
    {
        var snapshot = await ReadSnapshotAsync(path, cancellationToken);
        var transferred = false;
        try
        {
            var existing = snapshot.Content;
            var block = generator.Generate(McpConfigTarget.CodexTerminal, token, ServerName).TrimEnd();
            var updated = Regex.IsMatch(existing, TapalBlockPattern, RegexOptions.CultureInvariant, ConfigRegexTimeout)
                ? Regex.Replace(existing, TapalBlockPattern,
                    _ => block + Environment.NewLine, RegexOptions.CultureInvariant, ConfigRegexTimeout)
                : string.IsNullOrWhiteSpace(existing)
                    ? block + Environment.NewLine
                    : existing.TrimEnd() + Environment.NewLine + Environment.NewLine + block + Environment.NewLine;
            var operation = CreateOperation(path, snapshot, updated,
                generator.Generate(McpConfigTarget.CodexTerminal, "<redacted-token>", ServerName));
            transferred = true;
            return operation;
        }
        finally
        {
            if (!transferred)
                CryptographicOperations.ZeroMemory(snapshot.Bytes);
        }
    }

    private async Task<PlannedFileChange> CreateJsonOperationAsync(
        string path,
        string token,
        CancellationToken cancellationToken)
    {
        var snapshot = await ReadSnapshotAsync(path, cancellationToken);
        var transferred = false;
        try
        {
            var root = ReadJsonObject(snapshot.Content);
            UpsertMcpServer(root, token);
            var operation = CreateOperation(
                path,
                snapshot,
                root.ToJsonString(JsonOptions) + Environment.NewLine,
                generator.Generate(McpConfigTarget.ClaudeCodeDesktop, "<redacted-token>", ServerName));
            transferred = true;
            return operation;
        }
        finally
        {
            if (!transferred)
                CryptographicOperations.ZeroMemory(snapshot.Bytes);
        }
    }

    private async Task<IReadOnlyList<PlannedFileChange>> CreateAntigravityCliPluginOperationsAsync(
        string mcpConfigPath,
        string token,
        CancellationToken cancellationToken)
    {
        var pluginDirectory = Path.GetDirectoryName(mcpConfigPath) ?? homeDirectory;
        var pluginJsonPath = Path.Combine(pluginDirectory, "plugin.json");
        var pluginJson = new JsonObject
        {
            ["name"] = "tapal-mcp",
            ["description"] = "Connects Antigravity CLI agents to the local Tapal mail client."
        };
        var operations = new List<PlannedFileChange>(2);
        var pluginSnapshot = await ReadSnapshotAsync(pluginJsonPath, cancellationToken);
        try
        {
            operations.Add(CreateOperation(
                pluginJsonPath,
                pluginSnapshot,
                pluginJson.ToJsonString(JsonOptions) + Environment.NewLine,
                pluginJson.ToJsonString(JsonOptions) + Environment.NewLine));
            operations.Add(await CreateJsonOperationAsync(mcpConfigPath, token, cancellationToken));
            return operations;
        }
        catch
        {
            ClearUnretainedBytes(operations, []);
            if (operations.Count == 0)
                CryptographicOperations.ZeroMemory(pluginSnapshot.Bytes);
            throw;
        }
    }

    private static PlannedFileChange CreateOperation(
        string path,
        FileSnapshot snapshot,
        string updated,
        string tapalOnlyPreview)
    {
        var fullPath = Path.GetFullPath(path);
        if (StrictUtf8.GetByteCount(updated) > MaxConfigBytes)
            throw new IOException("Generated MCP config exceeds the 8 MiB automatic setup limit; review it manually.");
        var updatedBytes = StrictUtf8.GetBytes(updated);
        try
        {
            return new PlannedFileChange(
                fullPath,
                snapshot.Existed,
                tapalOnlyPreview,
                snapshot.Existed ? snapshot.Bytes : null,
                updatedBytes);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(updatedBytes);
            throw;
        }
    }

    private sealed record FileSnapshot(bool Existed, byte[] Bytes, string Content);
    private sealed record ApplyBatchOutcome(
        bool Succeeded, string Detail, IReadOnlyList<PlannedFileChange> Applied,
        IReadOnlyList<PlannedFileChange> Pending, PlannedFileChange? Unconfirmed);
    private sealed record RollbackOutcome(
        bool Succeeded, string Detail, IReadOnlyList<string> RestoredPaths,
        IReadOnlyList<PlannedFileChange> Pending);

    private static bool TryDeduplicate(
        IEnumerable<PlannedFileChange> candidates,
        out IReadOnlyList<PlannedFileChange> operations)
    {
        var byPath = new Dictionary<string, PlannedFileChange>(PathComparer);
        foreach (var operation in candidates)
        {
            var path = Path.GetFullPath(operation.Path);
            if (byPath.TryGetValue(path, out var previous))
            {
                if (previous.ExistedBefore != operation.ExistedBefore ||
                    !OriginalBytesEqual(previous.OriginalBytes, operation.OriginalBytes) ||
                    !OriginalBytesEqual(previous.UpdatedBytes, operation.UpdatedBytes))
                {
                    operations = [];
                    return false;
                }
                continue;
            }
            byPath.Add(path, operation);
        }
        operations = byPath.Values.ToArray();
        return true;
    }

    private static bool OriginalBytesEqual(byte[]? left, byte[]? right) =>
        left is null ? right is null : right is not null && left.AsSpan().SequenceEqual(right);

    private static async Task<ApplyBatchOutcome> ApplyBatchAsync(
        IReadOnlyList<PlannedFileChange> operations, CancellationToken cancellationToken)
    {
        var applied = new List<PlannedFileChange>();
        PlannedFileChange? publishing = null;
        try
        {
            foreach (var operation in operations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte[] original = operation.ExistedBefore
                    ? operation.OriginalBytes ??
                        throw new IOException("The MCP config preview lacks original bytes.")
                    : [];
                var updated = operation.UpdatedBytes ??
                    throw new IOException("The MCP config preview lacks publication bytes.");
                if (operation.ExistedBefore && original.AsSpan().SequenceEqual(updated))
                {
                    await RequireCurrentAsync(operation.Path, true, original, cancellationToken);
                    continue;
                }
                publishing = operation;
                await PublishAtomicAsync(operation.Path, operation.ExistedBefore, original,
                    updated, cancellationToken);
                applied.Add(operation);
                publishing = null;
            }
            return new ApplyBatchOutcome(true,
                $"Configured {operations.Count} unique MCP config file(s).", applied, [], null);
        }
        catch (Exception exception) when (IsFileOperationFailure(exception))
        {
            // Only files whose publication returned successfully belong to this compensation.
            // A failing rename can have an uncertain outcome; its path needs review.
            var rollback = await RollbackOperationsAsync(applied, CancellationToken.None);
            var detail = "MCP config install stopped before every target was confirmed. " +
                (rollback.Succeeded
                    ? "Completed writes were restored; inspect the failing target before retrying."
                    : $"Rollback needs attention: {rollback.Detail}");
            return new ApplyBatchOutcome(false, detail, applied, rollback.Pending, publishing);
        }
    }

    private static async Task<RollbackOutcome> RollbackOperationsAsync(
        IReadOnlyList<PlannedFileChange> operations, CancellationToken cancellationToken)
    {
        var pending = operations.ToList();
        var restored = new List<string>();
        try
        {
            // Reject a known conflict before restoring any file in this batch.
            foreach (var operation in operations)
                await RequireCurrentAsync(operation.Path, true,
                    operation.UpdatedBytes ??
                        throw new IOException("The MCP config rollback lacks publication bytes."),
                    cancellationToken);
            foreach (var operation in operations.Reverse())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var expected = operation.UpdatedBytes ??
                    throw new IOException("The MCP config rollback lacks publication bytes.");
                if (operation.ExistedBefore)
                {
                    var original = operation.OriginalBytes ??
                        throw new IOException("The MCP config rollback lacks original bytes.");
                    await PublishAtomicAsync(operation.Path, true, expected, original, cancellationToken);
                }
                else
                {
                    await RequireCurrentAsync(operation.Path, true, expected, cancellationToken);
                    File.Delete(operation.Path);
                }
                pending.Remove(operation);
                restored.Add(operation.Path);
            }
            return new RollbackOutcome(true, $"Rolled back {restored.Count} MCP config file(s).",
                restored, []);
        }
        catch (Exception exception) when (IsFileOperationFailure(exception))
        {
            return new RollbackOutcome(false,
                $"Rollback stopped after restoring {restored.Count} file(s). " +
                $"The remaining {pending.Count} file(s) were retained for review or retry.",
                restored, pending);
        }
    }

    private static async Task PublishAtomicAsync(
        string path, bool existedBefore, ReadOnlyMemory<byte> expectedBytes,
        ReadOnlyMemory<byte> updatedBytes, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path) ??
            throw new IOException("The MCP config path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory,
            $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        var createdTemporaryFile = false;
        try
        {
            FileStream stream;
            if (OperatingSystem.IsWindows())
            {
                stream = WindowsOwnerOnlyTemporaryFile.Create(temporaryPath, ref createdTemporaryFile);
            }
            else
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                };
                stream = new FileStream(temporaryPath, options);
                createdTemporaryFile = true;
            }
            await using (stream)
            {
                if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(temporaryPath) !=
                    (UnixFileMode.UserRead | UnixFileMode.UserWrite))
                    throw new IOException("Private MCP config file mode could not be established.");
                await stream.WriteAsync(updatedBytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            await RequireCurrentAsync(path, existedBefore, expectedBytes, cancellationToken);
            // Same-directory rename publishes complete bytes. The current-state check
            // protects ordinary intervening edits, not an adversarial external writer
            // racing between this check and the platform rename.
            File.Move(temporaryPath, path, overwrite: existedBefore);
            createdTemporaryFile = false;
        }
        finally
        {
            if (createdTemporaryFile)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                    System.Security.SecurityException) { }
            }
        }
    }

    private static async Task RequireCurrentAsync(
        string path, bool expectedExists, ReadOnlyMemory<byte> expectedBytes,
        CancellationToken cancellationToken)
    {
        var current = await ReadSnapshotAsync(path, cancellationToken);
        try
        {
            if (current.Existed != expectedExists ||
                expectedExists && !current.Bytes.AsSpan().SequenceEqual(expectedBytes.Span))
                throw new IOException($"MCP config changed since preview or publication: {path}");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(current.Bytes);
        }
    }

    private static async Task<FileSnapshot> ReadSnapshotAsync(
        string path, CancellationToken cancellationToken)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget is not null)
            throw new IOException($"MCP config symlinks are not changed automatically: {path}");
        if (!file.Exists)
        {
            if (Directory.Exists(path))
                throw new IOException($"MCP config target is a directory: {path}");
            return new FileSnapshot(false, [], string.Empty);
        }
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, bufferSize: 16 * 1024,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        var initialLength = stream.Length;
        if (initialLength > MaxConfigBytes)
            throw new IOException("MCP config exceeds the 8 MiB automatic setup limit; review it manually.");

        using var content = new MemoryStream(capacity: (int)initialLength);
        var chunk = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken);
                if (read == 0) break;
                if (content.Length > MaxConfigBytes - read)
                    throw new IOException("MCP config grew beyond the 8 MiB automatic setup limit; review it manually.");
                content.Write(chunk, 0, read);
            }
            if (stream.Length != content.Length)
                throw new IOException("MCP config changed while being read; review and retry.");

            var bytes = content.ToArray();
            try
            {
                var decoded = StrictUtf8.GetString(bytes);
                if (decoded.Length > 0 && decoded[0] == '\uFEFF') decoded = decoded[1..];
                return new FileSnapshot(true, bytes, decoded);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(bytes);
                throw;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(chunk);
            CryptographicOperations.ZeroMemory(content.GetBuffer().AsSpan(0, (int)content.Length));
        }
    }

    private static JsonObject ReadJsonObject(string text) =>
        string.IsNullOrWhiteSpace(text) ? [] :
        JsonNode.Parse(text) as JsonObject ??
            throw new JsonException("MCP config root must be a JSON object.");

    private static bool IsFileOperationFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or OperationCanceledException or
            DecoderFallbackException or NotSupportedException;

    private void UpsertMcpServer(JsonObject root, string token)
    {
        if (!root.TryGetPropertyValue("mcpServers", out var node))
        {
            node = new JsonObject();
            var mcpServers = (JsonObject)node;
            root["mcpServers"] = mcpServers;
        }

        if (node is not JsonObject servers)
            throw new JsonException("Existing mcpServers must be a JSON object.");

        servers[ServerName] = generator.CreateStdioServerEntry(token);
    }
}
