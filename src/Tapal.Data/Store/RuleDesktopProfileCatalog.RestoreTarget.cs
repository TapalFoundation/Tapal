using System.Runtime.ExceptionServices;

namespace Tapal.Data.Store;

public static partial class RuleDesktopProfileCatalog
{
    // Only the configured distinct-target creator reaches this explicit route.
    // It holds the catalog through target fence/import lifetime. No .selected
    // record is written here, even after a known fence or during disposal.
    internal static async Task<(string Root, string Installation, ProfileOwnedDatabaseLease Catalog)> AcquireRestoreTargetCatalogAsync(
        string productionDataDirectory)
    {
        RequireSupportedProfilePlatform();
        var data = Path.GetFullPath(productionDataDirectory); var root = Root(data);
        var rootOwnership = RuleProfileRootIoAdmission.Current ?? throw Held();
        ProfileOwnedDatabaseLease? catalog = null; Exception? first = null;
        try
        {
            await rootOwnership.AcquireApplicationAsync(true, !Directory.Exists(root),
                () => CreateMissingPrivateParents(data), CancellationToken.None).ConfigureAwait(false);
            if (new DirectoryInfo(root).LinkTarget is not null || new FileInfo(root).LinkTarget is not null) throw Held();
            if (!Directory.Exists(root))
            {
                CreateMissingPrivateParents(data); FreshProfilePhysicalClaim.CreatePrivateDistinctDirectory(root);
                await rootOwnership.AcquireCollectionControlAsync(root, true).ConfigureAwait(false);
                await WriteNewExactAsync(Path.Combine(root, NamespaceFile), "TPPI1|" + Guid.NewGuid().ToString("N") + "\n").ConfigureAwait(false);
                await WriteNewExactAsync(Path.Combine(root, "catalog.v1"), "TPCAT1\n").ConfigureAwait(false);
            }
            else await rootOwnership.AcquireCollectionControlAsync(root, true).ConfigureAwait(false);
            FreshProfilePhysicalClaim.RequirePrivateDirectory(root);
            var installation = await ReadInstallationAsync(root).ConfigureAwait(false);
            FreshProfilePhysicalClaim.RequirePrivateFile(Path.Combine(root, "catalog.v1"));
            catalog = await rootOwnership.AcquireLifecycleAsync(Path.Combine(root, "catalog.v1"), true, CancellationToken.None).ConfigureAwait(false);
            if (await ReadInstallationAsync(root).ConfigureAwait(false) != installation) throw Held();
            var result = (root, installation, catalog); catalog = null; return result;
        }
        catch (Exception error) { first = error; rootOwnership.RecordBodyFailure(error); }
        finally { if (catalog is not null) try { await catalog.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; } }
        ExceptionDispatchInfo.Capture(first!).Throw(); throw Held();
    }
}
