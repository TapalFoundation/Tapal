using System.Runtime.ExceptionServices;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.Data.Store;

/// <summary>
/// Exact bounded routing data for an explicitly selected existing profile. This
/// is not a creator/native/marker/SQL continuity acknowledgement or effect right.
/// </summary>
public sealed class RuleDesktopProfileSelection
{
    internal RuleDesktopProfileSelection(string root, RuleContinuityProfileBinding binding, string attempt, string generation)
    {
        Binding = binding; CreationAttemptId = attempt; AuthorityGeneration = generation;
        ProfileDirectory = Path.Combine(root, binding.ProfileFingerprint);
        PrivateRulesRoot = Path.Combine(ProfileDirectory, "rules");
        Options = new(Path.Combine(ProfileDirectory, "store", "tapal.db"), Path.Combine(ProfileDirectory, "blobs"),
            true, true, "tapal.profile." + binding.InstallationId + "." + binding.ProfileFingerprint + ".sqlcipher.v1")
        { RequiredExistingProfile = binding };
    }
    public RuleContinuityProfileBinding Binding { get; }
    public string CreationAttemptId { get; }
    public string AuthorityGeneration { get; }
    public string ProfileDirectory { get; }
    public string PrivateRulesRoot { get; }
    public TapalStoreOptions Options { get; }
    public void RequireExistingRouting()
    {
        FreshProfilePhysicalClaim.RequirePrivateDirectory(ProfileDirectory);
        FreshProfilePhysicalClaim.RequirePrivateDirectory(Path.GetDirectoryName(Options.DatabasePath)!);
        FreshProfilePhysicalClaim.RequirePrivateDirectory(Options.BlobRoot);
        FreshProfilePhysicalClaim.RequirePrivateFile(Options.DatabasePath);
        foreach (var leaf in new[] { "config", "cache", "logs", "rules" })
        FreshProfilePhysicalClaim.RequirePrivateDirectory(Path.Combine(ProfileDirectory, leaf));
    }
}

/// <summary>
/// Explicit configured startup only; ordinary desktop wrappers remain. Explicit
/// new-profile admission is the sole creating
/// route. Existing selection never creates a namespace, profile, DB, key or
/// marker. The namespace/selection records route data; parse success is never
/// fresh enrollment, history adoption or Apply/replay/Undo authority. Normal
/// fixed-path startup is unchanged. Every cooperating creator uses this exact
/// catalog lease before creator/lifecycle/native ownership. Raw/older writers,
/// hardlinks and hostile ancestor replacement remain outside that contract.
/// </summary>
public static partial class RuleDesktopProfileCatalog
{
    private const string NamespaceFile = "installation.v1";
    private static string Root(string productionDataDirectory) => Path.Combine(Path.GetFullPath(productionDataDirectory), "profiles-v1");

    public static Task<RuleDesktopProfileSelection> CreateEnrolledDistinctAsync(
        string productionDataDirectory, ISecretStore existingProductionSecrets, CancellationToken cancellationToken)
    {
        RequireDesktop();
        return CreateEnrolledDistinctOnConfiguredPlatformAsync(productionDataDirectory, existingProductionSecrets,
            creator => new DesktopRuleContinuityNativeBacking(creator), cancellationToken);
    }

    public static async Task<RuleDesktopProfileSelection> CreateEnrolledDistinctOnConfiguredPlatformAsync(
        string productionDataDirectory, ISecretStore existingProductionSecrets,
        Func<IRuleFreshProfileCreationIssuer?, IRuleContinuityNativeBacking> actualHostNativeFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(existingProductionSecrets); ArgumentNullException.ThrowIfNull(actualHostNativeFactory);
        RequireSupportedProfilePlatform(); cancellationToken.ThrowIfCancellationRequested();
        var data = Path.GetFullPath(productionDataDirectory); var root = Root(data);
        var rootOwnership = RuleProfileRootIoAdmission.Reserve(data);
        ProfileOwnedDatabaseLease? catalog = null; RuleFreshProfileCreator? creator = null;
        RuleDesktopProfileSelection? selected = null; Exception? first = null;
        try
        {
            await rootOwnership.RunRetainedAsync(async () =>
            {
                    await rootOwnership.AcquireApplicationAsync(allowProvision: true, exclusive: !Directory.Exists(root),
                    () => CreateMissingPrivateParents(data), cancellationToken).ConfigureAwait(false);
                    // Absence does not trigger this method. Only the explicit startup
                    // command may positively create a new allocation collection.
                    if (new DirectoryInfo(root).LinkTarget is not null || new FileInfo(root).LinkTarget is not null) throw Held();
                    if (!Directory.Exists(root))
                {
                        CreateMissingPrivateParents(data);
                        FreshProfilePhysicalClaim.CreatePrivateDistinctDirectory(root);
                        await rootOwnership.AcquireCollectionControlAsync(root, true).ConfigureAwait(false);
                        var installation = Guid.NewGuid().ToString("N");
                        await WriteNewExactAsync(Path.Combine(root, NamespaceFile), "TPPI1|" + installation + "\n").ConfigureAwait(false);
                        await WriteNewExactAsync(Path.Combine(root, "catalog.v1"), "TPCAT1\n").ConfigureAwait(false);
                }
                    else await rootOwnership.AcquireCollectionControlAsync(root, true).ConfigureAwait(false);
                    FreshProfilePhysicalClaim.RequirePrivateDirectory(root);
                    // An existing collection with missing/partial namespace/control
                    // remains held. It is never reminted, reset or adopted.
                    var installationId = await ReadInstallationAsync(root).ConfigureAwait(false);
                    FreshProfilePhysicalClaim.RequirePrivateFile(Path.Combine(root, "catalog.v1"));
                    catalog = await rootOwnership.AcquireLifecycleAsync(Path.Combine(root, "catalog.v1"), false, CancellationToken.None).ConfigureAwait(false);
                    using var catalogExecution = catalog.EnterExecution();
                    if (await ReadInstallationAsync(root).ConfigureAwait(false) != installationId) throw Held();
                    creator = new(root, installationId, existingProductionSecrets);
                    var creation = await creator.CreateDistinctAsync(CancellationToken.None).ConfigureAwait(false);
                    var binding = creation.Binding; var attempt = creation.CreationAttemptId;
                    // Concrete production native provider, exact actual creator issuer;
                    // no generic secret fallback or nominal successful adapter.
                    var enrollment = new RuleFreshProfileEnrollmentSession(creator, actualHostNativeFactory(creator) ?? throw Held());
                    var known = await enrollment.EnrollAsync(creation, CancellationToken.None).ConfigureAwait(false);
                    known.RequireCompletedRoutingFacts();
                    if (known.Binding != binding || known.CreationAttemptId != attempt ||
                    !RuleFreshProfileCreator.Hex(known.AuthorityGeneration, 32)) throw Held();
                    selected = new(root, binding, attempt, known.AuthorityGeneration!);
                    foreach (var leaf in new[] { "config", "cache", "logs" })
                    FreshProfilePhysicalClaim.CreatePrivateDistinctDirectory(Path.Combine(selected.ProfileDirectory, leaf));
                    await WriteNewExactAsync(Path.Combine(root, binding.ProfileFingerprint + ".selected.v1"),
                    SelectionText(selected)).ConfigureAwait(false);
                    selected.RequireExistingRouting();

                    return true;
            }).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; rootOwnership.RecordBodyFailure(error); }
        finally
        {
            // Admitted SQL/native/file tasks have been awaited before their
            // physical owners. Attempt all cleanup, retaining the first fault.
            if (creator is not null) try { await creator.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (catalog is not null) try { await catalog.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            try { await rootOwnership.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return selected!;
    }

    public static Task<RuleDesktopProfileSelection> SelectExistingAsync(
        string productionDataDirectory, string explicitProfileId, CancellationToken cancellationToken)
    {
        RequireDesktop(); return SelectExistingOnConfiguredPlatformAsync(productionDataDirectory, explicitProfileId, cancellationToken);
    }

    public static async Task<RuleDesktopProfileSelection> SelectExistingOnConfiguredPlatformAsync(
        string productionDataDirectory, string explicitProfileId, CancellationToken cancellationToken)
    {
        RequireSupportedProfilePlatform(); cancellationToken.ThrowIfCancellationRequested();
        if (!RuleFreshProfileCreator.Hex(explicitProfileId, 64)) throw Held();
        var root = Root(productionDataDirectory);
        var rootOwnership = RuleProfileRootIoAdmission.Reserve(productionDataDirectory);
        ProfileOwnedDatabaseLease? catalog = null; RuleDesktopProfileSelection? selected = null; Exception? first = null;
        try
        {
            await rootOwnership.RunRetainedAsync(async () =>
            {
                    await rootOwnership.AcquireApplicationAsync(false, false, null, cancellationToken).ConfigureAwait(false);
                    FreshProfilePhysicalClaim.RequirePrivateDirectory(root);
                    await rootOwnership.AcquireCollectionControlAsync(root, false).ConfigureAwait(false);
                    // Existing-only lease requires both control file and retained lock.
                    catalog = await rootOwnership.AcquireLifecycleAsync(Path.Combine(root, "catalog.v1"), true, cancellationToken).ConfigureAwait(false);
                    using var catalogExecution = catalog.EnterExecution();
                    var installation = await ReadInstallationAsync(root).ConfigureAwait(false);
                    var text = await ReadExactBoundedAsync(Path.Combine(root, explicitProfileId + ".selected.v1"), 203).ConfigureAwait(false);
                    var fields = text.Split('|');
                    if (fields.Length != 6 || fields[0] != "TPPS1" || fields[1] != installation || fields[2] != explicitProfileId ||
                    !RuleFreshProfileCreator.Hex(fields[3], 32) || !RuleFreshProfileCreator.Hex(fields[4], 32) ||
                    fields[5].Length != 33 || fields[5][32] != '\n' || !RuleFreshProfileCreator.Hex(fields[5][..32], 32)) throw Held();
                    selected = new(root, new(installation, explicitProfileId, fields[3]), fields[4], fields[5][..32]);
                    if (text != SelectionText(selected)) throw Held();
                    var claim = await ReadExactBoundedAsync(Path.Combine(root, explicitProfileId + ".creation.v1"), 176).ConfigureAwait(false);
                    if (claim != "TPFC1|" + installation + "|" + explicitProfileId + "|" + selected.CreationAttemptId +
                    "\nEPOCH|" + selected.Binding.DatabaseEpoch + "\n") throw Held();
                    selected.RequireExistingRouting();

                    return true;
            }).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; rootOwnership.RecordBodyFailure(error); }
        finally
        {
            if (catalog is not null) try { await catalog.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            try { await rootOwnership.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return selected!;
    }

    public static async Task<IReadOnlyList<string>> ListRecordedProfileIdsAsync(string productionDataDirectory,
        CancellationToken cancellationToken)
    {
        RequireSupportedProfilePlatform(); cancellationToken.ThrowIfCancellationRequested();
        var root = Root(productionDataDirectory);
        var rootOwnership = RuleProfileRootIoAdmission.Reserve(productionDataDirectory);
        ProfileOwnedDatabaseLease? catalog = null; Exception? first = null; List<string> result = [];
        try
        {
            await rootOwnership.RunRetainedAsync(async () =>
            {
                    if (new DirectoryInfo(root).LinkTarget is not null || new FileInfo(root).LinkTarget is not null) throw Held();
                    if (!Directory.Exists(root)) return true;
                    FreshProfilePhysicalClaim.RequirePrivateDirectory(root);
                    await rootOwnership.AcquireApplicationAsync(false, false, null, cancellationToken).ConfigureAwait(false);
                    await rootOwnership.AcquireCollectionControlAsync(root, false).ConfigureAwait(false);
                    catalog = await rootOwnership.AcquireLifecycleAsync(Path.Combine(root, "catalog.v1"), true, cancellationToken).ConfigureAwait(false);
                    using var catalogExecution = catalog.EnterExecution();
                    await ReadInstallationAsync(root).ConfigureAwait(false);
                    {
                    using var recordedProfiles = ProfilePhysicalResourceScope<IEnumerator<string>>.Create(
                    () => Directory.EnumerateFiles(root, "*.selected.v1", SearchOption.TopDirectoryOnly).GetEnumerator(),
                    ProfileMutationDomain.CurrentPhysicalResources);
                    try
                {
                        while (recordedProfiles.Value.MoveNext())
                    {
                            var path = recordedProfiles.Value.Current;
                            if (result.Count >= 64) throw new InvalidDataException("Profile choices exceed the finite startup display limit; no records were changed.");
                            var leaf = Path.GetFileName(path);
                            if (leaf.Length != 76 || !leaf.EndsWith(".selected.v1", StringComparison.Ordinal) ||
                            !RuleFreshProfileCreator.Hex(leaf[..64], 64)) throw Held();
                            FreshProfilePhysicalClaim.RequirePrivateFile(path); result.Add(leaf[..64]);
                    }
                }
                    catch (Exception error) { recordedProfiles.RecordBodyFailure(error); throw; }
                    }
                    result.Sort(StringComparer.Ordinal);

                    return true;
            }).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; rootOwnership.RecordBodyFailure(error); }
        finally
        {
            if (catalog is not null) try { await catalog.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            try { await rootOwnership.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result.AsReadOnly();
    }

    private static string SelectionText(RuleDesktopProfileSelection selection) => "TPPS1|" +
        selection.Binding.InstallationId + "|" + selection.Binding.ProfileFingerprint + "|" +
        selection.Binding.DatabaseEpoch + "|" + selection.CreationAttemptId + "|" + selection.AuthorityGeneration + "\n";
    private static async Task<string> ReadInstallationAsync(string root)
    {
        var text = await ReadExactBoundedAsync(Path.Combine(root, NamespaceFile), 39).ConfigureAwait(false);
        if (text.Length != 39 || !text.StartsWith("TPPI1|", StringComparison.Ordinal) || text[^1] != '\n' ||
            !RuleFreshProfileCreator.Hex(text.Substring(6, 32), 32)) throw Held();
        return text.Substring(6, 32);
    }
    private static async Task WriteNewExactAsync(string path, string text)
    {
        var rootOwnership = RuleProfileRootIoAdmission.Current ?? throw Held();
        var resources = ProfileMutationDomain.CurrentPhysicalResources!;
        FileStream? file = null; Exception? first = null;
        try
        {
            file = await rootOwnership.CreatePrivateFileAsync(path).ConfigureAwait(false);
            await file.WriteAsync(Encoding.ASCII.GetBytes(text), CancellationToken.None).ConfigureAwait(false);
            await file.FlushAsync(CancellationToken.None).ConfigureAwait(false); file.Flush(flushToDisk: true);
        }
        catch (Exception error) { first = error; rootOwnership.RecordBodyFailure(error); }
        finally { if (file is not null) try { await resources.RetireAsync(file).ConfigureAwait(false); } catch (Exception error) { first ??= error; } }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        if (await ReadExactBoundedAsync(path, text.Length).ConfigureAwait(false) != text) throw Held();
    }
    private static async Task<string> ReadExactBoundedAsync(string path, int exactLength)
    {
        FreshProfilePhysicalClaim.RequirePrivateFile(path);
        var bytes = new byte[exactLength]; var tail = new byte[1];
        await using var actualFile = ProfilePhysicalResourceScope<FileStream>.Create(
            () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous),
            ProfileMutationDomain.CurrentPhysicalResources);
        try
        {
            if (actualFile.Value.Length != exactLength) throw Held();
            await actualFile.Value.ReadExactlyAsync(bytes, CancellationToken.None).ConfigureAwait(false);
            if (await actualFile.Value.ReadAsync(tail, CancellationToken.None).ConfigureAwait(false) != 0 ||
                bytes.AsSpan().IndexOfAnyExceptInRange((byte)1, (byte)127) >= 0) throw Held();
            return Encoding.ASCII.GetString(bytes);
        }
        catch (Exception error) { actualFile.RecordBodyFailure(error); throw; }
    }
    private static void CreateMissingPrivateParents(string path)
    {
        var pending = new Stack<string>(); var current = path;
        while (!Directory.Exists(current))
        {
            if (File.Exists(current) || new DirectoryInfo(current).LinkTarget is not null || new FileInfo(current).LinkTarget is not null) throw Held();
            pending.Push(current); current = Path.GetDirectoryName(current) ?? throw Held();
        }
        // Inspect all existing ancestors; no linked/root adoption or chmod of
        // existing user's data directories. Only new private children are made.
        for (DirectoryInfo? item = new(current); item is not null; item = item.Parent)
            if (item.LinkTarget is not null || (item.Attributes & FileAttributes.ReparsePoint) != 0) throw Held();
        while (pending.Count != 0) FreshProfilePhysicalClaim.CreatePrivateDistinctDirectory(pending.Pop());
        // Existing OS application-data parents may have their ordinary mode;
        // only the new profile collection/children must be privately created.
    }
    private static void RequireSupportedProfilePlatform()
    {
        if (!(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() || OperatingSystem.IsIOS() || OperatingSystem.IsAndroid()))
            throw new PlatformNotSupportedException("Explicit profile creation/selection has no native backing on this platform.");
    }
    private static void RequireDesktop()
    {
        if (!(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()))
            throw new PlatformNotSupportedException("Explicit Rules profile creation/selection is available only on the supported desktop native route.");
    }
    private static InvalidOperationException Held() => new("The explicitly selected profile is held; existing profiles and keys were preserved.");
}
