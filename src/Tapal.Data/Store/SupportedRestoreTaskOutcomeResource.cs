using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store.Blob;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.Data.Store;

// The actual original Main callback creates this child and its actual Task
// target retains it before launching any protocol/native/key factory. It is
// deliberately not an uncertainty-producing aggregate in a generic loan.
internal sealed class SupportedRestoreTaskOutcomeResource : IAsyncDisposable
{
    internal const string IntentLeaf = "task-restore.intent.v1.blob";
    internal const string PrecommitLeaf = "task-restore.precommit.v1.blob";
    internal const string AckLeaf = "task-restore.ack.v1.blob";
    internal const string OriginalTaskKey = "tapal.local-tasks.sqlite.key.v1";
    private readonly SqliteLocalMailStore.OriginalTaskRestoreTransaction original;
    private readonly ISupportedRestoreLocalTaskTarget target;
    private readonly string directory;
    private readonly SupportedRestoreTaskOutcomeBinding binding;
    private readonly AuthenticatedBlobFileCodec.RestorePublicationCustody[] custody;
    private readonly byte[]?[] wire = new byte[3][];
    private byte[]? key, readback;
    private ProfilePhysicalResourceLoan? physical;
    private SupportedRestoreTaskOutcomeRecord? intent, precommit, ack;
    private SupportedRestoreTaskDurableObservation? unknown, acknowledged;
    private string? precommitSha;
    private Task? close;
    private Exception? bodyFailure, retirementFailure;
    private int liveCommit, durableAck;
    private bool begun, preparedAck;
    internal SupportedRestoreTaskOutcomeResource(SqliteLocalMailStore.OriginalTaskRestoreTransaction original,
        ISupportedRestoreLocalTaskTarget actualTarget, string genuineDirectory, SupportedRestoreTaskOutcomeBinding binding)
    {
        this.original = original; target = actualTarget; directory = genuineDirectory; this.binding = binding;
        if (directory.Length > 4096)
            throw Held();
        custody = [new(target.PhysicalUncertainty), new(target.PhysicalUncertainty), new(target.PhysicalUncertainty)];
    }
    private static InvalidOperationException Held() => new("The original Task outcome operation is unavailable.");
    internal SupportedRestoreTaskDurableObservation? ActualObservation => Volatile.Read(ref durableAck) == 1 ? acknowledged : unknown;
    internal void RequireAdmitted(ISupportedRestoreLocalTaskTarget exactTarget, SupportedRestoreTaskCarrier carrier, string databasePath)
    {
        original.RequireOriginal();
        if (!ReferenceEquals(target, exactTarget) || !ReferenceEquals(binding.Carrier, carrier) ||
            Path.GetDirectoryName(databasePath) != directory || close is not null || begun) throw Held();
    }
    private void RequireActual()
    {
        original.RequireOriginal();
        if (physical is null || !ReferenceEquals(ProfileMutationDomain.CurrentPhysicalResources, physical) || close is not null)
            throw Held();
        FreshProfilePhysicalClaim.RequirePrivateDirectory(directory);
    }
    internal async Task BeginAsync(ISecretStore actualSecrets, ProfilePhysicalResourceLoan actualChild,
        string taskNamespace, long baseline, CancellationToken token)
    {
        original.RequireOriginal();
        if (begun || !ReferenceEquals(ProfileMutationDomain.CurrentPhysicalResources, actualChild) || baseline != 0)
            throw Held();
        begun = true; physical = actualChild;
        RequireActual();
        foreach (var leaf in new[] { IntentLeaf, PrecommitLeaf, AckLeaf })
        {
            var path = Path.Combine(directory, leaf);
            if (File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null) throw Held();
        }
        // The actual established provider operation is retained by the same
        // child loan before launch. This route never provisions a key.
        var encoded = await ProfileSecretRead.ReadAsync(actualSecrets, OriginalTaskKey, actualChild, token, RecordBody).ConfigureAwait(false);
        RequireActual(); key = new byte[32];
        if (encoded is not { Length: 44 } || !Convert.TryFromBase64String(encoded, key, out var count) || count != 32 ||
            Convert.ToBase64String(key) != encoded) throw Held();
        intent = new(SupportedRestoreTaskOutcomeRole.Intent, binding, taskNamespace, baseline, baseline,
            Array.Empty<SupportedRestoreTaskOutcomeMap>(), null);
        unknown = new(SupportedRestoreTaskDurableAcknowledgement.Unknown, intent, null, null, null);
        await PublishRoleAsync(intent, 0, token).ConfigureAwait(false);
    }
    internal string HashCanonicalPhysical(byte[] canonical)
    {
        try { RequireActual(); return HashOwnedBytes(canonical, physical!); }
        catch (Exception error) { RecordBody(error); throw; }
        finally { CryptographicOperations.ZeroMemory(canonical); }
    }
    internal async Task PrepareAcknowledgementAsync(IReadOnlyList<SupportedRestoreTaskOutcomeMap> maps,
        IReadOnlyList<SupportedRestoreTaskListOutcomeMap> listMaps, long finalCounter, CancellationToken token)
    {
        RequireActual();
        if (intent is null || precommit is not null || maps.Count != binding.Carrier.TaskRows || listMaps.Count != binding.Carrier.ListRows || finalCounter != binding.Carrier.TaskRows)
            throw Held();
        precommit = new(SupportedRestoreTaskOutcomeRole.Precommit, binding, intent.TaskNamespace, intent.BaselineCounter,
            finalCounter, maps, null) { ListMaps = listMaps };
        precommitSha = await PublishRoleAsync(precommit, 1, token).ConfigureAwait(false);
        ack = new(SupportedRestoreTaskOutcomeRole.Acknowledgement, binding, intent.TaskNamespace, intent.BaselineCounter,
            finalCounter, Array.Empty<SupportedRestoreTaskOutcomeMap>(), precommitSha);
        wire[2] = TaskRestoreOutcomeCodec.Encode(ack); // every ACK DTO/buffer before actual commit
        unknown = new(SupportedRestoreTaskDurableAcknowledgement.Unknown, intent, precommit, null, null);
        acknowledged = new(SupportedRestoreTaskDurableAcknowledgement.Acknowledged, intent, precommit, ack, null);
        preparedAck = true;
    }
    // Called immediately after the original Task CommitAsync actually returns.
    // No guard, callback, property evaluation, allocation or file operation.
    internal void ObserveOriginalCommitReturned() => Volatile.Write(ref liveCommit, 1);
    internal async Task PublishAcknowledgementAsync(CancellationToken token)
    {
        RequireActual();
        if (!preparedAck || Volatile.Read(ref liveCommit) != 1 || ack is null || wire[2] is null) throw Held();
        await PublishRoleAsync(ack, 2, token).ConfigureAwait(false);
        Volatile.Write(ref durableAck, 1); // exact saved readback, independent of later cleanup
    }
    private async Task<string> PublishRoleAsync(SupportedRestoreTaskOutcomeRecord record, int slot, CancellationToken token)
    {
        RequireActual();
        var bytes = wire[slot] ??= TaskRestoreOutcomeCodec.Encode(record);
        var leaf = Leaf(record.Role); var path = Path.Combine(directory, leaf);
        AuthenticatedBlobWriteResult published;
        using (var contentOwner = ProfilePhysicalResourceScope<MemoryStream>.Create(() => new MemoryStream(bytes, false), physical))
        {
            try
            {
                published = await AuthenticatedBlobFileCodec.WriteAtomicallyAsync(path, contentOwner.Value, key!, Aad(binding, record.Role),
                    token, overwrite: false, restoreCustody: custody[slot]).ConfigureAwait(false);
            }
            catch (Exception error) { RecordBody(custody[slot].BodyFailure ?? error); contentOwner.RecordBodyFailure(error); throw; }
        }
        RequireActual();
        FreshProfilePhysicalClaim.RequirePrivateFile(path);
        readback = await AuthenticatedBlobFileCodec.ReadAsync(path, key!, Aad(binding, record.Role), token,
            TaskRestoreOutcomeCodec.MaximumPlaintext(record.Role, binding.Carrier.ContentRows), requireCurrentFormat: true).ConfigureAwait(false);
        try
        {
            if (published.PlaintextLength != bytes.Length || !bytes.AsSpan().SequenceEqual(readback)) throw Held();
            _ = TaskRestoreOutcomeCodec.Decode(readback, record.Role, checked((int)binding.Carrier.ContentRows));
        }
        finally { CryptographicOperations.ZeroMemory(readback); readback = null; }
        RequireActual(); return published.Sha256Hash;
    }
    internal static string HashOwnedBytes(byte[] bytes, ProfilePhysicalResourceLoan actualLoan)
    {
        using var hashOwner = ProfilePhysicalResourceScope<IncrementalHash>.Create(
            () => IncrementalHash.CreateHash(HashAlgorithmName.SHA256), actualLoan);
        try { hashOwner.Value.AppendData(bytes); return Convert.ToHexStringLower(hashOwner.Value.GetHashAndReset()); }
        catch (Exception error) { hashOwner.RecordBodyFailure(error); throw; }
    }
    internal static async Task<SupportedRestoreTaskDurableObservation> ReadHistoricalAsync(string directory,
        ISecretStore actualSecrets, ProfilePhysicalResourceLoan actualLoan, SupportedRestoreTaskRestartRequest request, CancellationToken token)
    {
        if (!ReferenceEquals(ProfileMutationDomain.CurrentPhysicalResources, actualLoan) || RuleProfileRootIoAdmission.Current is null)
            throw Held();
        FreshProfilePhysicalClaim.RequirePrivateDirectory(directory);
        byte[]? existingKey = null, rawIntent = null, rawPrecommit = null, rawAck = null;
        try
        {
            var encoded = await ProfileSecretRead.ReadAsync(actualSecrets, OriginalTaskKey, actualLoan, token).ConfigureAwait(false);
            existingKey = new byte[32];
            if (encoded is not { Length: 44 } || !Convert.TryFromBase64String(encoded, existingKey, out var count) || count != 32 ||
                Convert.ToBase64String(existingKey) != encoded) throw Held();
            // Presence is a separate bounded original path observation. Missing
            // roles issue no no-effect/rollback proof; authentic earlier roles
            // survive a missing ACK and can support a separate current comparison.
            var intentPresent = ObserveSavedRole(directory, SupportedRestoreTaskOutcomeRole.Intent);
            var precommitPresent = ObserveSavedRole(directory, SupportedRestoreTaskOutcomeRole.Precommit);
            var ackPresent = ObserveSavedRole(directory, SupportedRestoreTaskOutcomeRole.Acknowledgement);
            if (!intentPresent)
            {
                if (precommitPresent || ackPresent) throw Held();
                return new(SupportedRestoreTaskDurableAcknowledgement.Unknown, null, null, null, "IntentMissing");
            }
            rawIntent = await ReadSavedRoleAsync(directory, existingKey, request, SupportedRestoreTaskOutcomeRole.Intent, token).ConfigureAwait(false);
            var intent = TaskRestoreOutcomeCodec.Decode(rawIntent, SupportedRestoreTaskOutcomeRole.Intent, request.MaximumTaskRows);
            RequireRequestedBinding(intent.Binding, request);
            if (!precommitPresent)
            {
                if (ackPresent) throw Held();
                return new(SupportedRestoreTaskDurableAcknowledgement.Unknown, intent, null, null, "PrecommitMissing");
            }
            rawPrecommit = await ReadSavedRoleAsync(directory, existingKey, request, SupportedRestoreTaskOutcomeRole.Precommit, token).ConfigureAwait(false);
            var precommit = TaskRestoreOutcomeCodec.Decode(rawPrecommit, SupportedRestoreTaskOutcomeRole.Precommit, request.MaximumTaskRows);
            if (intent.Binding != precommit.Binding || intent.TaskNamespace != precommit.TaskNamespace) throw Held();
            if (!ackPresent)
                return new(SupportedRestoreTaskDurableAcknowledgement.Unknown, intent, precommit, null, "AcknowledgementMissing");
            rawAck = await ReadSavedRoleAsync(directory, existingKey, request, SupportedRestoreTaskOutcomeRole.Acknowledgement, token).ConfigureAwait(false);
            var ack = TaskRestoreOutcomeCodec.Decode(rawAck, SupportedRestoreTaskOutcomeRole.Acknowledgement, request.MaximumTaskRows);
            if (intent.Binding != ack.Binding || intent.TaskNamespace != ack.TaskNamespace || precommit.FinalCounter != ack.FinalCounter ||
                ack.PrecommitSha256 != HashOwnedBytes(rawPrecommit, actualLoan)) throw Held();
            return new(SupportedRestoreTaskDurableAcknowledgement.Acknowledged, intent, precommit, ack, null);
        }
        finally
        {
            // Each original helper has its own cached physical scope. Retain
            // actual failures in that loan; these clears do not retire old debt.
            if (rawAck is not null) CryptographicOperations.ZeroMemory(rawAck);
            if (rawPrecommit is not null) CryptographicOperations.ZeroMemory(rawPrecommit);
            if (rawIntent is not null) CryptographicOperations.ZeroMemory(rawIntent);
            if (existingKey is not null) CryptographicOperations.ZeroMemory(existingKey);
        }
    }
    private static bool ObserveSavedRole(string directory, SupportedRestoreTaskOutcomeRole role)
    {
        var path = Path.Combine(directory, Leaf(role));
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                new FileInfo(path).LinkTarget is not null) throw Held();
            FreshProfilePhysicalClaim.RequirePrivateFile(path); return true;
        }
        catch (FileNotFoundException) { return false; }
        // Unavailable parents/permissions/I/O remain actual failures, not absence.
    }
    private static Task<byte[]> ReadSavedRoleAsync(string directory, byte[] key, SupportedRestoreTaskRestartRequest request,
        SupportedRestoreTaskOutcomeRole role, CancellationToken token) =>
        AuthenticatedBlobFileCodec.ReadAsync(Path.Combine(directory, Leaf(role)), key,
            Aad(request.InstallationId, request.ProfileId, request.TargetEpoch, request.MainAttemptId, role), token,
            TaskRestoreOutcomeCodec.MaximumPlaintext(role, request.MaximumTaskRows), requireCurrentFormat: true);
    internal static void RequireRequestedBinding(SupportedRestoreTaskOutcomeBinding binding, SupportedRestoreTaskRestartRequest request)
    {
        TaskRestoreOutcomeCodec.ValidateBinding(binding, request.MaximumTaskRows);
        if (binding.InstallationId != request.InstallationId || binding.ProfileId != request.ProfileId ||
            binding.CreationAttemptId != request.CreationAttemptId || binding.TargetEpoch != request.TargetEpoch ||
            binding.MainAttemptId != request.MainAttemptId || binding.ManifestItems > request.MaximumManifestItems) throw Held();
    }
    internal static string Leaf(SupportedRestoreTaskOutcomeRole role) => role switch
    { SupportedRestoreTaskOutcomeRole.Intent => IntentLeaf, SupportedRestoreTaskOutcomeRole.Precommit => PrecommitLeaf,
        SupportedRestoreTaskOutcomeRole.Acknowledgement => AckLeaf, _ => throw Held() };
    internal static string Aad(SupportedRestoreTaskOutcomeBinding b, SupportedRestoreTaskOutcomeRole role) =>
        Aad(b.InstallationId, b.ProfileId, b.TargetEpoch, b.MainAttemptId, role);
    internal static string Aad(string installation, string profile, string epoch, string attempt, SupportedRestoreTaskOutcomeRole role) =>
        "tapal.task-restore-outcome/version1/" + (int)role + "/" + installation + "/" + profile + "/" + epoch + "/" + attempt;
    internal void RecordBody(Exception error) => bodyFailure ??= error;
    public ValueTask DisposeAsync() => new(close ??= CloseActualAsync());
    private Task CloseActualAsync()
    {
        // Every actual codec helper has already joined its own original scope.
        // Independently clear each retained plaintext/key buffer; neither an
        // uncertain original path nor an actual B is claimed removed here.
        if (readback is { } raw) try { CryptographicOperations.ZeroMemory(raw); readback = null; }
            catch (Exception error) { retirementFailure ??= error; }
        for (var i = 0; i < wire.Length; i++)
            if (wire[i] is { } bytes) try { CryptographicOperations.ZeroMemory(bytes); wire[i] = null; }
                catch (Exception error) { retirementFailure ??= error; }
        if (key is { } actualKey) try { CryptographicOperations.ZeroMemory(actualKey); key = null; }
            catch (Exception error) { retirementFailure ??= error; }
        foreach (var originalCustody in custody)
        { originalCustody.RetainUnknown(); retirementFailure ??= originalCustody.CleanupFailure; bodyFailure ??= originalCustody.BodyFailure; }
        return retirementFailure is { } realCleanup ? Task.FromException(realCleanup) : Task.CompletedTask;
    }
}
