using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.Data.Store;

/// <summary>
/// Explicit distinct creation, selected by trusted composition. Never call this
/// from missing-file initialization/rebuild/restore or use it to attach an old
/// fixed-path database. One configured instance has one creation attempt. An
/// existing private allocation root and installation namespace are required;
/// establishing/selecting them in production remains a separate integration.
/// All cooperating creators claim the profile before creating its directories;
/// raw writers, hard-link aliases and hostile ancestor replacement are outside
/// this cooperating filesystem contract, not silently detected by data parsing.
/// </summary>
public sealed class RuleFreshProfileCreator : IRuleFreshProfileCreationIssuer, IAsyncDisposable
{
    private readonly string root;
    private readonly string installationId;
    private readonly ISecretStore sqlEncryptionSecrets;
    private readonly RuleProfileRootIoAdmission rootOwnership;
    internal RuleProfileRootIoAdmission RootOwnership => rootOwnership;
    private readonly object gate = new();
    private Task<OwnedRuleFreshProfileCreationLease>? creation;
    private Task? producer;
    private OwnedRuleFreshProfileCreationLease? latest;
    private Task? close;
    private int closing;

    public RuleFreshProfileCreator(string existingPrivateProfilesRoot, string configuredInstallationId,
        ISecretStore sqlEncryptionSecrets)
    {
        if (!Hex(configuredInstallationId, 32)) throw Held();
        ArgumentNullException.ThrowIfNull(sqlEncryptionSecrets);
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(existingPrivateProfilesRoot));
        installationId = configuredInstallationId;
        this.sqlEncryptionSecrets = sqlEncryptionSecrets;
        rootOwnership = RuleProfileRootIoAdmission.Reserve(Path.GetDirectoryName(root) ?? throw Held(), this);
        try { rootOwnership.Observe(() => { FreshProfilePhysicalClaim.RequirePrivateDirectory(root); return true; }); }
        catch { rootOwnership.RetireFailedConstructor(); throw; }
    }

    public Task<OwnedRuleFreshProfileCreationLease> CreateDistinctAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (closing != 0 || creation is not null) throw Held();
            // Retain the completion promise before any filesystem/SQL launch.
            var promise = new TaskCompletionSource<OwnedRuleFreshProfileCreationLease>(TaskCreationOptions.RunContinuationsAsynchronously);
            creation = promise.Task;
            producer = CompleteCreationAsync(promise);
            return creation;
        }
    }

    private async Task CompleteCreationAsync(TaskCompletionSource<OwnedRuleFreshProfileCreationLease> promise)
    {
        // This private async bridge catches every producer failure; the retained
        // promise represents all actual work and cleanup, including setup faults.
        try { promise.TrySetResult(await rootOwnership.RunRetainedAsync(CreateActualAsync).ConfigureAwait(false)); }
        catch (Exception failure) { promise.TrySetException(failure); }
    }

    private async Task<OwnedRuleFreshProfileCreationLease> CreateActualAsync()
    {
        FreshProfilePhysicalClaim? claim = null; ProfileOwnedDatabaseLease? lifecycle = null;
        SqliteConnection? connection = null; SqliteLocalMailStore? store = null;
        OwnedRuleFreshProfileCreationLease? lease = null; Exception? first = null;
        try
        {
            await rootOwnership.AcquireApplicationAsync(allowProvision: true, exclusive: false,
                bootstrapMissingApplication: null, CancellationToken.None).ConfigureAwait(false);
            FreshProfilePhysicalClaim.RequirePrivateDirectory(root);
            await rootOwnership.AcquireCollectionControlAsync(root, true).ConfigureAwait(false);
            if (Volatile.Read(ref closing) != 0) throw Held();
            // A single internally generated identity; collisions/existing paths
            // refuse this attempt. No remint loop, imported history or adoption.
            var profile = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            var attempt = Guid.NewGuid().ToString("N");
            claim = await FreshProfilePhysicalClaim.CreateAsync(root, installationId, profile, attempt, rootOwnership).ConfigureAwait(false);
            store = new SqliteLocalMailStore(claim.Options, sqlEncryptionSecrets);
            lifecycle = await rootOwnership.AcquireLifecycleAsync(claim.Options.DatabasePath, requireExisting: false, CancellationToken.None).ConfigureAwait(false);
            using var lifecycleExecution = lifecycle.EnterExecution();
            connection = await store.InitializeClaimedFreshProfileAsync(claim).ConfigureAwait(false);
            var actual = await store.ReadClaimedFreshProfileJournalAsync(connection).ConfigureAwait(false);
            if (actual.JournalHead != 0 || actual.CompleteOriginalCount != 0 || !actual.AccountsEmpty) throw Held();
            await claim.BindActualEpochAsync(actual.DatabaseEpoch).ConfigureAwait(false);
            claim.CreateExactMarkerDirectories(actual.DatabaseEpoch);
            if (Volatile.Read(ref closing) != 0 || !claim.IsCurrentlyOwned) throw Held();
            lease = new(this, claim, lifecycle, connection, store,
                new(installationId, profile, actual.DatabaseEpoch));
            rootOwnership.RetainActualOwner(lease);
            lock (gate)
            {
                if (closing != 0 || !lease.OwnsActualResources) throw Held();
                Volatile.Write(ref latest, lease);
            }
            // Transfer every physical owner together, only after issuer storage.
            claim = null; lifecycle = null; connection = null; store = null;
            return lease;
        }
        catch (Exception failure) { first = failure; rootOwnership.RecordBodyFailure(failure); }
        finally
        {
            // Failure leaves the claimed profile, DB and provenance on disk.
            // Never delete/repair/reset it or retry native enrollment implicitly.
            if (connection is not null) try { await lifecycle!.RetireIndependentResourceAsync(connection).ConfigureAwait(false); } catch (Exception error) { first ??= error; rootOwnership.RecordRetirementFailure(error); }
            if (store is not null) try { store.RetireFreshProfileInitializationSecrets(); } catch (Exception error) { first ??= error; }
            if (lifecycle is not null) try { await lifecycle.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (claim is not null) try { await claim.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        }
        ExceptionDispatchInfo.Capture(first!).Throw(); throw Held();
    }

    public bool OwnsReceipt(IRuleFreshProfileCreationReceipt receipt) =>
        receipt is OwnedRuleFreshProfileCreationLease actual &&
        ReferenceEquals(Volatile.Read(ref latest), actual) && ReferenceEquals(actual.Issuer, this) &&
        Volatile.Read(ref closing) == 0 && actual.OwnsActualResources;

    internal void Retire(OwnedRuleFreshProfileCreationLease exact) =>
        Interlocked.CompareExchange(ref latest, null, exact);

    public ValueTask DisposeAsync()
    {
        rootOwnership.RequireNotCurrentProducer();
        TaskCompletionSource admitted; Task<OwnedRuleFreshProfileCreationLease>? actualCreation; Task? actualProducer;
        lock (gate)
        {
            if (close is not null) return new(close);
            actualCreation = creation; actualProducer = producer;
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            closing = 1; close = admitted.Task;
        }
        _ = CompleteCloseAsync(actualCreation, actualProducer, rootOwnership, admitted);
        return new(admitted.Task);
    }
    private static async Task CompleteCloseAsync(Task<OwnedRuleFreshProfileCreationLease>? actualCreation,
        Task? actualProducer, RuleProfileRootIoAdmission actualRootOwnership, TaskCompletionSource completion)
    {
        try { await CloseAsync(actualCreation, actualProducer, actualRootOwnership).ConfigureAwait(false); completion.TrySetResult(); }
        catch (Exception error) { completion.TrySetException(error); }
    }
    private static async Task CloseAsync(Task<OwnedRuleFreshProfileCreationLease>? actualCreation, Task? actualProducer,
        RuleProfileRootIoAdmission actualRootOwnership)
    {
        Exception? first = null; OwnedRuleFreshProfileCreationLease? actual = null;
        if (actualCreation is not null) try { actual = await actualCreation.ConfigureAwait(false); } catch (Exception error) { first = error; }
        if (actualProducer is not null) try { await actualProducer.ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        if (actual is not null) try { await actual.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        try { await actualRootOwnership.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    internal static bool Hex(string? value, int length) => value is not null && value.Length == length &&
        value.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;
    internal static InvalidOperationException Held() => new("Distinct profile creation is held.");
}

// Only this actual CreateNew path constructs a claim. It is not a boolean from
// an empty/existing DB. The receipt retains its exact physical claim stream and
// later lifecycle; normal startup/recovery cannot construct or import it.
internal sealed class FreshProfilePhysicalClaim : IAsyncDisposable
{
    private FileStream? claim;
    private readonly RuleProfileRootIoAdmission rootOwnership;
    private readonly object closeGate = new();
    private Task? close;
    private readonly string claimPath;
    private readonly string profileDirectory;
    private long claimLength;
    private bool epochBound;
    internal string InstallationId { get; }
    internal string Profile { get; }
    internal string Attempt { get; }
    internal TapalStoreOptions Options { get; }
    internal string RulesRoot { get; }

    private FreshProfilePhysicalClaim(string root, string installation, string profile, string attempt, RuleProfileRootIoAdmission rootOwnership)
    {
        this.rootOwnership = rootOwnership; claimPath = Path.Combine(root, profile + ".creation.v1");
        profileDirectory = Path.Combine(root, profile);
        InstallationId = installation; Profile = profile; Attempt = attempt;
        RulesRoot = Path.Combine(profileDirectory, "rules");
        Options = new(Path.Combine(profileDirectory, "store", "tapal.db"), Path.Combine(profileDirectory, "blobs"),
            EncryptAtRest: true, EnableFullTextSearch: true,
            EncryptionKeyName: "tapal.profile." + installation + "." + profile + ".sqlcipher.v1");
    }

    internal static async Task<FreshProfilePhysicalClaim> CreateAsync(string root, string installation,
        string profile, string attempt, RuleProfileRootIoAdmission actualRootOwnership)
    {
        actualRootOwnership.RequireCurrent(); RequirePrivateDirectory(root);
        var result = new FreshProfilePhysicalClaim(root, installation, profile, attempt, actualRootOwnership);
        actualRootOwnership.RetainLower(result); // before claim/private-directory/native effects
        try
        {
            await actualRootOwnership.CreatePrivateFileAsync(result.claimPath, actual => result.claim = actual).ConfigureAwait(false);
            var bytes = Encoding.ASCII.GetBytes("TPFC1|" + installation + "|" + profile + "|" + attempt + "\n");
            result.claim!.Write(bytes); result.claim.Flush(flushToDisk: true); result.claimLength = bytes.Length;
            CreatePrivateDistinctDirectory(result.profileDirectory);
            await actualRootOwnership.AcquireNewProfileControlAsync(result.profileDirectory).ConfigureAwait(false);
            CreatePrivateDistinctDirectory(Path.GetDirectoryName(result.Options.DatabasePath)!);
            CreatePrivateDistinctDirectory(result.Options.BlobRoot);
            CreatePrivateDistinctDirectory(result.RulesRoot);
            var resources = ProfileMutationDomain.CurrentPhysicalResources!;
            var emptyDatabase = await actualRootOwnership.CreatePrivateFileAsync(result.Options.DatabasePath).ConfigureAwait(false);
            Exception? first = null;
            try { emptyDatabase.Flush(flushToDisk: true); }
            catch (Exception error) { first = error; actualRootOwnership.RecordBodyFailure(error); }
            finally { try { await resources.RetireAsync(emptyDatabase).ConfigureAwait(false); } catch (Exception error) { first ??= error; } }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            if (!result.IsCurrentlyOwned) throw RuleFreshProfileCreator.Held();
            return result;
        }
        catch (Exception error) { actualRootOwnership.RecordBodyFailure(error); throw; }
    }

    internal bool IsCurrentlyOwned
    {
        get
        {
            try
            {
                return rootOwnership.Observe(() =>
                {
                        var stream = Volatile.Read(ref claim);
                        if (stream is null || stream.SafeFileHandle.IsClosed || stream.Length != claimLength) return false;
                        RequirePrivateFile(claimPath); RequirePrivateDirectory(profileDirectory);
                        RequirePrivateFile(Options.DatabasePath);
                        return new FileInfo(claimPath).Length == claimLength;
                });
            }
            catch (Exception) { return false; }
        }
    }
    internal async Task BindActualEpochAsync(string epoch)
    {
        if (epochBound || !IsCurrentlyOwned || !RuleFreshProfileCreator.Hex(epoch, 32)) throw RuleFreshProfileCreator.Held();
        // The actual migration-generated epoch is durable provenance data only.
        var bytes = Encoding.ASCII.GetBytes("EPOCH|" + epoch + "\n");
        await claim!.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
        await claim.FlushAsync(CancellationToken.None).ConfigureAwait(false); claim.Flush(flushToDisk: true);
        claimLength = checked(claimLength + bytes.Length); epochBound = true;
        if (!IsCurrentlyOwned) throw RuleFreshProfileCreator.Held();
    }
    internal void CreateExactMarkerDirectories(string epoch)
    {
        if (!epochBound || !IsCurrentlyOwned) throw RuleFreshProfileCreator.Held();
        var installation = Path.Combine(RulesRoot, InstallationId); CreatePrivateDistinctDirectory(installation);
        var profile = Path.Combine(installation, Profile); CreatePrivateDistinctDirectory(profile);
        CreatePrivateDistinctDirectory(Path.Combine(profile, epoch));
    }
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource admitted;
        lock (closeGate)
        {
            if (close is not null) return new(close);
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); close = admitted.Task;
        }
        _ = CloseClaimAsync(admitted); return new(admitted.Task);
    }
    private async Task CloseClaimAsync(TaskCompletionSource completion)
    {
        try
        {
            rootOwnership.RequireConfirmedHigherRetirement();
            if (claim is { } actual) await actual.DisposeAsync().ConfigureAwait(false);
            claim = null; completion.TrySetResult();
        }
        catch (Exception error) { rootOwnership.RecordRetirementFailure(error); completion.TrySetException(error); }
    }

    internal static FileStream CreatePrivateFile(string path)
    {
        if (OperatingSystem.IsWindows()) { var created = false; return WindowsOwnerOnlyTemporaryFile.Create(path, ref created); }
        if (!SupportedUnix()) throw new PlatformNotSupportedException("Private fresh profile storage is unsupported.");
        return new(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough, BufferSize = 4096,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
    }
    internal static void CreatePrivateDistinctDirectory(string path)
    {
        if (File.Exists(path) || Directory.Exists(path) || new DirectoryInfo(path).LinkTarget is not null ||
            new FileInfo(path).LinkTarget is not null) throw RuleFreshProfileCreator.Held();
        if (OperatingSystem.IsWindows()) CreateWindowsPrivateDirectory(path);
        else if (SupportedUnix()) Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else throw new PlatformNotSupportedException("Private fresh profile storage is unsupported.");
        RequirePrivateDirectory(path);
    }
    private static bool SupportedUnix() => OperatingSystem.IsMacOS() ||
        OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst();
    internal static void RequirePrivateDirectory(string path)
    {
        var info = new DirectoryInfo(path); if (!info.Exists) throw RuleFreshProfileCreator.Held();
        for (DirectoryInfo? node = info; node is not null; node = node.Parent)
            if ((node.Attributes & FileAttributes.ReparsePoint) != 0 || node.LinkTarget is not null) throw RuleFreshProfileCreator.Held();
        if (OperatingSystem.IsWindows()) RequireWindowsPrivate(info, true);
        else if (!SupportedUnix() || File.GetUnixFileMode(path) != (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute))
            throw RuleFreshProfileCreator.Held();
        if (OperatingSystem.IsMacOS())
        {
            // The same reviewed local-volume qualification as the dedicated
            // desktop Rules exclusion; no network-storage success fallback.
            var drive = new DriveInfo(path);
            if (drive.DriveType != DriveType.Fixed || drive.DriveFormat.ToLowerInvariant() is not
                ("apfs" or "hfs" or "hfs+" or "hfsplus" or "hfsx")) throw RuleFreshProfileCreator.Held();
        }
    }
    internal static void RequirePrivateFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || info.LinkTarget is not null)
            throw RuleFreshProfileCreator.Held();
        if (OperatingSystem.IsWindows()) RequireWindowsPrivate(info, false);
        else if (!SupportedUnix() || File.GetUnixFileMode(path) != (UnixFileMode.UserRead | UnixFileMode.UserWrite)) throw RuleFreshProfileCreator.Held();
    }
    [SupportedOSPlatform("windows")]
    private static void CreateWindowsPrivateDirectory(string path) => WithWindowsIdentity((impersonated, identity) =>
    {
            if (impersonated is not null) throw RuleFreshProfileCreator.Held();
            var owner = identity.User ?? throw RuleFreshProfileCreator.Held();
            var security = new DirectorySecurity(); security.SetOwner(owner); security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new(owner, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(path).Create(security);
    });
    [SupportedOSPlatform("windows")]
    private static void RequireWindowsPrivate(FileSystemInfo info, bool directory) => WithWindowsIdentity((impersonated, identity) =>
    {
            if (impersonated is not null) throw RuleFreshProfileCreator.Held();
            var owner = identity.User ?? throw RuleFreshProfileCreator.Held();
            FileSystemSecurity security = directory ? ((DirectoryInfo)info).GetAccessControl() : ((FileInfo)info).GetAccessControl();
            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
            if (security.GetOwner(typeof(SecurityIdentifier)) != owner || !security.AreAccessRulesProtected || rules.Count != 1 ||
            rules[0] is not FileSystemAccessRule rule || rule.IsInherited || rule.IdentityReference != owner ||
            rule.AccessControlType != AccessControlType.Allow || rule.FileSystemRights != FileSystemRights.FullControl ||
            rule.PropagationFlags != PropagationFlags.None || rule.InheritanceFlags !=
            (directory ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None)) throw RuleFreshProfileCreator.Held();
    });
    [SupportedOSPlatform("windows")]
    private static void WithWindowsIdentity(Action<WindowsIdentity?, WindowsIdentity> actualProducer)
    {
        var resources = ProfileMutationDomain.CurrentPhysicalResources;
        if (resources is null)
        {
            using var impersonated = WindowsIdentity.GetCurrent(ifImpersonating: true);
            if (impersonated is not null) throw RuleFreshProfileCreator.Held();
            using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            actualProducer(impersonated, identity); return;
        }
        using var impersonatedOwner = ProfilePhysicalResourceScope<WindowsIdentityOwner>.Create(() => new(), resources);
        using var identityOwner = ProfilePhysicalResourceScope<WindowsIdentityOwner>.Create(() => new(), resources);
        try
        {
            impersonatedOwner.Value.Actual = WindowsIdentity.GetCurrent(ifImpersonating: true);
            if (impersonatedOwner.Value.Actual is not null) throw RuleFreshProfileCreator.Held();
            identityOwner.Value.Actual = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            actualProducer(impersonatedOwner.Value.Actual, identityOwner.Value.Actual ?? throw RuleFreshProfileCreator.Held());
        }
        catch (Exception error)
        {
            identityOwner.RecordBodyFailure(error); impersonatedOwner.RecordBodyFailure(error); throw;
        }
    }
    [SupportedOSPlatform("windows")]
    private sealed class WindowsIdentityOwner : IDisposable
    {
        internal WindowsIdentity? Actual;
        public void Dispose() { Actual?.Dispose(); Actual = null; }
    }
}
