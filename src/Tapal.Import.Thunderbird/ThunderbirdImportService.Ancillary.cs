using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Import.Thunderbird;

public sealed partial class ThunderbirdImportService
{
    private sealed partial class ImportExecution
    {
        private string[] addressBooks = [], filterFiles = [];
        private IReadOnlyList<ThunderbirdFilterRule> filterRules = [];
        private IReadOnlyList<ThunderbirdFilterSourceRootIdentity> filterSourceRootIdentities = [];
        private int supportedRules, unsupportedRules;
        private bool ancillarySourcesComplete;
        private bool filterRuleSourcesComplete;

        private async Task ImportAncillaryAsync(IReadOnlyList<ThunderbirdRootDiscovery> configuredRoots,
            bool configuredDiscoveryComplete, bool accountContainsOnlyCurrentFolders)
        {
            // Stage both source categories before any ancillary content read or
            // contact mutation. Message commits from the preceding phase remain.
            // Candidate discovery is not native file/SQLite source admission.
            var maximumAddressBooks = ThunderbirdAddressBookLimits.Default.MaximumFiles;
            var maximumFilterFiles = ThunderbirdFilterRuleLimits.Default.MaximumFiles;
            var traversalLimits = options.AncillaryTraversalLimits with
            {
                MaximumFiles = Math.Min(options.AncillaryTraversalLimits.MaximumFiles,
                    checked(maximumAddressBooks + maximumFilterFiles))
            };
            var discovery = await LocalSourceTraversal.DiscoverAsync(ancillaryProfileDirectory,
                traversalLimits, LocalSourceTraversalScope.Recursive,
                file => IsTopLevelAddressBook(file) || IsFilterRuleFile(file),
                SourceDirectoryLinkPolicy.Reject, cancellationToken);
            ancillaryReview = checked(ancillaryReview + discovery.ReviewCount);
            if (!discovery.IsComplete)
            {
                if (discovery.ReviewCount == 0) ancillaryReview = checked(ancillaryReview + 1);
                AddError("Thunderbird ancillary source discovery is incomplete; contacts and filter rules were held. Unseen source counts are unknown.");
                await ReportAsync();
                return;
            }

            var stagedAddressBooks = new List<string>();
            var stagedFilterFiles = new List<string>();
            foreach (var file in discovery.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsTopLevelAddressBook(file)) stagedAddressBooks.Add(file);
                else if (IsFilterRuleFile(file)) stagedFilterFiles.Add(file);
            }
            var categoryLimitObservations = (stagedAddressBooks.Count > maximumAddressBooks ? 1 : 0) +
                (stagedFilterFiles.Count > maximumFilterFiles ? 1 : 0);
            if (categoryLimitObservations > 0)
            {
                ancillaryReview = checked(ancillaryReview + categoryLimitObservations);
                AddError("Thunderbird ancillary source categories exceed current parser file limits; contacts and filter rules were held.");
                await ReportAsync();
                return;
            }
            // Keep lexical source paths for historical filter IDs. Only bounded,
            // complete candidate sets are sorted; no enumeration prefix is used.
            addressBooks = stagedAddressBooks.OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(path => path, StringComparer.Ordinal).ToArray();
            filterFiles = stagedFilterFiles.OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(path => path, StringComparer.Ordinal).ToArray();
            filterSourceRootIdentities = CaptureFilterSourceRoots(filterFiles, configuredRoots,
                configuredDiscoveryComplete);
            ancillarySourcesComplete = true;
            cancellationToken.ThrowIfCancellationRequested();
            var addressBookResult = await addressBookParser.ParseAsync(addressBooks, cancellationToken);
            ancillaryReview = checked(ancillaryReview + addressBookResult.ReviewCount);
            if (!addressBookResult.IsComplete && addressBookResult.ReviewCount == 0)
                ancillaryReview = checked(ancillaryReview + 1);
            foreach (var ignored in addressBookResult.Errors)
            {
                AddError("A Thunderbird address-book input needs review.");
            }
            await ReportAsync();
            foreach (var contact in addressBookResult.Contacts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fingerprint = LocalImportFingerprint.ForContact(contact);
                var existing = await store.ReadContactAsync(contact.Id, cancellationToken);
                if (existing is not null)
                {
                    if (!string.Equals(LocalImportFingerprint.ForContact(existing), fingerprint, StringComparison.Ordinal))
                    {
                        ancillaryReview = checked(ancillaryReview + 1);
                        AddError("An existing local contact has different content; it was preserved.");
                        await ReportAsync();
                    }
                    continue;
                }
                await RecordContactOwnershipAsync(contact.Id, fingerprint, LocalImportOwnedItemState.Planned);
                await store.UpsertContactsAsync([contact], cancellationToken);
                importedContacts = checked(importedContacts + 1);
                // A successful write is acknowledged immediately, before a later
                // ownership/checkpoint failure can interrupt the remaining work.
                await ReportAsync();
                await RecordContactOwnershipAsync(contact.Id, fingerprint, LocalImportOwnedItemState.Committed);
            }
            var result = await filterRuleParser.ParseAsync(filterFiles, cancellationToken);
            filterRuleSourcesComplete = result.IsComplete;
            var sourceIdentities = filterSourceRootIdentities.ToDictionary(identity => identity.SourceFile, StringComparer.Ordinal);
            var singleAccountRoot = configuredDiscoveryComplete && accountContainsOnlyCurrentFolders &&
                configuredRoots.Count == 1 && configuredRoots[0].State == ThunderbirdRootState.Ready &&
                configuredRoots[0].ServerKeys.Count == 1;
            var scopedRules = new List<ThunderbirdFilterRule>(result.Rules.Count);
            foreach (var rule in result.Rules)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sourceIdentities.TryGetValue(rule.SourceFile, out var identity);
                var scopeIsAccountEquivalent = singleAccountRoot && identity is not null &&
                    identity.State == ThunderbirdFilterSourceAssociationState.ExactRoot && identity.DiscoveryIsComplete &&
                    identity.RootKeys.Count == 1 && identity.ServerKeys.Count == 1 &&
                    string.Equals(identity.RootKeys[0], configuredRoots[0].StableKey, StringComparison.Ordinal) &&
                    string.Equals(identity.ServerKeys[0], configuredRoots[0].ServerKeys[0], StringComparison.Ordinal);
                const string scopeReview = "Filter source scope cannot be represented by the imported account without including other or unverified folders; this rule was held for manual setup.";
                scopedRules.Add(rule with
                {
                    SourceRootIdentity = identity,
                    SourceScope = scopeIsAccountEquivalent ? ThunderbirdFilterSourceScope.AccountEquivalentAtImport : ThunderbirdFilterSourceScope.RequiresReview,
                    UnsupportedReason = scopeIsAccountEquivalent ? rule.UnsupportedReason :
                        string.IsNullOrEmpty(rule.UnsupportedReason) ? scopeReview : rule.UnsupportedReason + "; " + scopeReview
                });
            }
            filterRules = Array.AsReadOnly(scopedRules.ToArray());
            supportedRules = filterRules.Count(rule => rule.IsSupported);
            unsupportedRules = filterRules.Count - supportedRules;
            ancillaryReview = checked(ancillaryReview + unsupportedRules);
            if (unsupportedRules > 0) AddError("Some Thunderbird filter rules need manual translation.");
            ancillaryReview = checked(ancillaryReview + result.ReviewCount);
            if (!result.IsComplete && result.ReviewCount == 0)
                ancillaryReview = checked(ancillaryReview + 1);
            foreach (var ignored in result.Errors)
            {
                AddError("A Thunderbird filter-rule input needs review.");
            }
            await ReportAsync();
        }

        private Task RecordContactOwnershipAsync(string id, string fingerprint, LocalImportOwnedItemState state) =>
            store.RecordLocalImportOwnershipAsync(options.OwnershipRunFingerprint!, LocalImportOwnedItemKind.Contact,
                id, fingerprint, state, DateTimeOffset.UtcNow, cancellationToken);

        private bool IsTopLevelAddressBook(string file)
        {
            var name = Path.GetFileName(file);
            // Discovery constructs candidates with Path.Combine from the lexical
            // root. This comparison distinguishes direct children without
            // normalizing source identity or depending on a later current dir.
            return string.Equals(file, Path.Combine(ancillaryProfileDirectory, name), StringComparison.Ordinal) &&
                (name.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) ||
                 name.EndsWith(".mab", StringComparison.OrdinalIgnoreCase)) &&
                (name.Contains("abook", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("history", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsFilterRuleFile(string file) =>
            Path.GetFileName(file).Equals("msgFilterRules.dat", StringComparison.OrdinalIgnoreCase);

        private IReadOnlyList<ThunderbirdFilterSourceRootIdentity> CaptureFilterSourceRoots(
            IReadOnlyList<string> files, IReadOnlyList<ThunderbirdRootDiscovery> configuredRoots,
            bool configuredDiscoveryComplete)
        {
            // No directory walk or URI inference here: only a complete staged
            // candidate's exact lexical parent may be associated with a root.
            var result = new List<ThunderbirdFilterSourceRootIdentity>(files.Count);
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? parent = null;
                try
                {
                    if (Path.IsPathFullyQualified(file) && !file.Any(char.IsControl))
                    {
                        parent = Path.GetDirectoryName(Path.GetFullPath(file));
                        if (parent is not null) parent = Path.TrimEndingDirectorySeparator(parent);
                    }
                }
                catch (ArgumentException) { /* The source path is not evidence of a root. */ }
                catch (NotSupportedException) { /* Preserve it as unverified. */ }
                catch (PathTooLongException) { /* Preserve it as unverified. */ }
                var matches = parent is null ? Array.Empty<ThunderbirdRootDiscovery>() : configuredRoots
                    .Where(root => string.Equals(root.PhysicalPath, parent, StringComparison.Ordinal)).ToArray();
                var rootKeys = Array.AsReadOnly(matches.Select(root => root.StableKey)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
                var serverKeys = Array.AsReadOnly(matches.SelectMany(root => root.ServerKeys)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
                var state = parent is null ? ThunderbirdFilterSourceAssociationState.UnverifiablePath :
                    rootKeys.Count == 0 ? ThunderbirdFilterSourceAssociationState.Unmatched :
                    rootKeys.Count > 1 ? ThunderbirdFilterSourceAssociationState.AmbiguousRoots :
                    !configuredDiscoveryComplete || matches.Any(root => root.State != ThunderbirdRootState.Ready) ?
                        ThunderbirdFilterSourceAssociationState.PartialRoot :
                    ThunderbirdFilterSourceAssociationState.ExactRoot;
                result.Add(new(file, rootKeys, serverKeys, state, configuredDiscoveryComplete));
            }
            return Array.AsReadOnly(result.ToArray());
        }
    }
}
