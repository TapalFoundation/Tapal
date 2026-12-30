using Tapal.Core.Domain;

namespace Tapal.Providers.Graph;

/// <summary>
/// A discovered contact collection path. FolderIds are ordered from the
/// top-level contact folder through the terminal folder; the default Contacts
/// collection has no folder IDs. ReportedParentFolderId is retained from the
/// provider response; a top-level folder's reported parent is not inferred to
/// be the separate default Contacts collection. This is a volatile read
/// candidate, not a persisted contact witness or permission to apply effects.
/// </summary>
public sealed record GraphContactFolderRouteCandidate(
    Guid InventoryRunId,
    GraphContactFolderRoutePrincipalCandidate Principal,
    string? TerminalFolderId,
    string? ReportedParentFolderId,
    IReadOnlyList<string> FolderIds,
    string DisplayName,
    string ContactsCollectionPath);

/// <summary>
/// A possible start for a future per-folder delta read. Default and nested
/// delta addressing have not been established, so their start paths are absent.
/// Provider continuation URLs, if later read, must remain opaque and scoped
/// to this route rather than being parsed to construct a route.
/// </summary>
public sealed record GraphContactFolderDeltaReadCandidate(
    GraphContactFolderRouteCandidate Route,
    string? DocumentedDeltaStartPath);

/// <summary>
/// The saved account incarnation paired with a tenant/user observation made
/// using the same access token as the route inventory. This does not observe
/// the token's literal issuer, establish a durable contact witness, or remain
/// valid after a later account or credential replacement.
/// </summary>
public sealed record GraphContactFolderRoutePrincipalCandidate(
    string AccountId,
    string AccountIncarnationId,
    string ObservedTenantId,
    string ObservedUserObjectId);

public sealed record GraphContactFolderRouteInventoryCandidate(
    Guid InventoryRunId,
    GraphContactFolderRoutePrincipalCandidate Principal,
    IReadOnlyList<GraphContactFolderDeltaReadCandidate> DeltaReads,
    bool DefaultCollectionIncluded,
    bool DefaultFolderAliasResolved);

/// <summary>
/// A contact returned by a complete, fresh route-scoped list. The reported
/// parent is the provider's own contact property, not a folder ID inferred
/// from an opaque continuation URL or from the current UI preference.
/// </summary>
public sealed record GraphContactRouteItemCandidate(
    string ProviderContactId,
    string ReportedParentFolderId,
    Contact Contact);

/// <summary>
/// A volatile full-list read under a freshly discovered route and the same
/// token's observed principal. Default Contacts has no independently resolved
/// folder alias; its observed parent is retained separately. This result is
/// not a durable witness, cursor, or authority to select sync/photo/write.
/// </summary>
public sealed record GraphContactRouteReadCandidate(
    GraphContactFolderRouteCandidate Route,
    IReadOnlyList<GraphContactRouteItemCandidate> Contacts,
    string? ObservedDefaultParentFolderId);

public sealed partial class GraphHttpMailClient
{
    private const int MaxGraphContactRouteFolders = 256;
    private const int MaxGraphContactRouteDepth = 8;
    private const int MaxGraphContactRoutePages = 320;
    private const int MaxGraphContactRouteReadContacts = 2_000;
    private const string ContactDeltaSelect =
        "$select=id,parentFolderId,displayName,emailAddresses,companyName,personalNotes";

    /// <summary>
    /// Discovers the default collection and a bounded hierarchy of contact
    /// folders without changing the selected flat-folder reader or UI. Every
    /// child list must complete and attest its parent; any failure discards the
    /// entire candidate. The exact route-read token must first observe the
    /// saved tenant/user for this account incarnation. Default-folder alias
    /// resolution, nested delta addressing and durable contact binding are
    /// still required before this can drive local effects.
    /// </summary>
    public async Task<GraphContactFolderRouteInventoryCandidate>
        DiscoverContactFolderRouteCandidatesAsync(
            GraphAccountSettings settings,
            string accessToken,
            CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        cancellationToken.ThrowIfCancellationRequested();

        var savedPrincipal = settings.MicrosoftPrincipal;
        if (string.IsNullOrWhiteSpace(settings.AccountId) ||
            !Guid.TryParseExact(settings.AccountIncarnationId, "N", out var incarnation) ||
            incarnation == Guid.Empty ||
            !string.Equals(settings.AccountIncarnationId, incarnation.ToString("N"),
                StringComparison.Ordinal) ||
            savedPrincipal is null ||
            !Guid.TryParseExact(savedPrincipal.TenantId, "D", out var tenant) ||
            tenant == Guid.Empty ||
            !string.Equals(savedPrincipal.TenantId, tenant.ToString("D"),
                StringComparison.Ordinal) ||
            !Guid.TryParseExact(savedPrincipal.UserObjectId, "D", out var user) ||
            user == Guid.Empty ||
            !string.Equals(savedPrincipal.UserObjectId, user.ToString("D"),
                StringComparison.Ordinal) ||
            !string.Equals(savedPrincipal.Issuer,
                $"https://login.microsoftonline.com/{tenant:D}/v2.0",
                StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The saved Microsoft account principal and incarnation cannot admit contact-folder route discovery.");

        // The same immutable token string is passed to the bounded tenant/user
        // observer and every route request below. A UI listing receipt cannot
        // authorize a separate token's route or contact read.
        var observed = await ObserveTenantUserAsync(accessToken, cancellationToken);
        if (!observed.IsObserved ||
            !string.Equals(observed.TenantId, tenant.ToString("D"), StringComparison.Ordinal) ||
            !string.Equals(observed.UserObjectId, user.ToString("D"), StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The current Microsoft token did not observe this account's saved tenant and user.");

        var principal = new GraphContactFolderRoutePrincipalCandidate(
            settings.AccountId, settings.AccountIncarnationId!, observed.TenantId!,
            observed.UserObjectId!);

        var inventoryRunId = Guid.NewGuid();
        var candidates = new List<GraphContactFolderDeltaReadCandidate>
        {
            new(
                new GraphContactFolderRouteCandidate(
                    inventoryRunId, principal, null, null, Array.Empty<string>(),
                    "Contacts", "me/contacts"),
                DocumentedDeltaStartPath: null)
        };
        var seenFolderIds = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<GraphContactChildCollection>();
        pending.Enqueue(new GraphContactChildCollection("me/contactFolders", null, []));
        var pages = new GraphPageBudget(baseUri, MaxGraphContactRoutePages);

        while (pending.Count > 0)
        {
            var collection = pending.Dequeue();
            var nextPath = $"{collection.CollectionPath}?$top=100&$select=id,displayName,parentFolderId";
            var expectedPagePath = new Uri(baseUri, collection.CollectionPath).AbsolutePath;
            do
            {
                pages.Admit(nextPath, collection.CollectionPath);
                var response = await SendJsonAsync<GraphCollectionResponse<GraphContactFolderDto>>(
                    Request(HttpMethod.Get, nextPath, accessToken),
                    cancellationToken, pageBudget: pages,
                    caseInsensitiveAllProperties: true);
                var returned = response.Value ?? throw new InvalidDataException(
                    "Microsoft Graph contact-folder route page has no value collection.");
                pages.AcceptItems(returned.Count);
                foreach (var folder in returned)
                {
                    if (folder is null || string.IsNullOrWhiteSpace(folder.Id) ||
                        folder.Id.Length > MaxGraphCursorCharacters ||
                        !seenFolderIds.Add(folder.Id))
                        throw new InvalidDataException(
                            "Microsoft Graph contact-folder route has a missing, oversized or duplicate ID.");
                    if (seenFolderIds.Count > MaxGraphContactRouteFolders)
                        throw new InvalidDataException(
                            "Microsoft Graph contact-folder route exceeded its folder budget.");
                    if (folder.ParentFolderId is not null &&
                        (string.IsNullOrWhiteSpace(folder.ParentFolderId) ||
                         folder.ParentFolderId.Length > MaxGraphCursorCharacters ||
                         string.Equals(folder.ParentFolderId, folder.Id, StringComparison.Ordinal)))
                        throw new InvalidDataException(
                            "Microsoft Graph contact-folder route has an invalid parent ID.");
                    // A top-level collection response can report its default
                    // Contacts parent ID. Retain it without claiming that it
                    // identifies our separate /me/contacts candidate.
                    if (collection.ParentFolderId is not null &&
                        !string.Equals(folder.ParentFolderId, collection.ParentFolderId,
                            StringComparison.Ordinal))
                        throw new InvalidDataException(
                            "Microsoft Graph contact-folder route has an inconsistent parent ID.");

                    var folderIds = collection.ParentFolderIds.Append(folder.Id).ToArray();
                    if (folderIds.Length > MaxGraphContactRouteDepth)
                        throw new InvalidDataException(
                            "Microsoft Graph contact-folder route exceeded its depth budget.");
                    var folderResourcePath =
                        $"{collection.CollectionPath}/{Uri.EscapeDataString(folder.Id)}";
                    var contactsPath = $"{folderResourcePath}/contacts";
                    pages.ValidateCursor(contactsPath);
                    var route = new GraphContactFolderRouteCandidate(
                        inventoryRunId, principal, folder.Id, folder.ParentFolderId,
                        Array.AsReadOnly(folderIds),
                        string.IsNullOrWhiteSpace(folder.DisplayName)
                            ? "Contacts"
                            : folder.DisplayName,
                        contactsPath);

                    // The existing flat folder delta path is established only
                    // for a top-level folder. No nested delta URL is guessed.
                    var deltaStartPath = folderIds.Length == 1
                        ? $"{contactsPath}/delta?{ContactDeltaSelect}"
                        : null;
                    if (deltaStartPath is not null)
                        pages.ValidateCursor(deltaStartPath);
                    candidates.Add(new GraphContactFolderDeltaReadCandidate(
                        route, deltaStartPath));

                    // Query even at maximum depth so an unobserved ninth
                    // level fails instead of silently truncating the tree.
                    pending.Enqueue(new GraphContactChildCollection(
                        $"{folderResourcePath}/childFolders", folder.Id,
                        Array.AsReadOnly(folderIds)));
                }

                nextPath = response.ODataNextLink;
                pages.CheckContinuation(nextPath, collection.CollectionPath);
                if (nextPath is not null &&
                    !string.Equals(new Uri(baseUri, nextPath).AbsolutePath,
                        expectedPagePath, StringComparison.Ordinal))
                    throw new InvalidDataException(
                        "Microsoft Graph contact-folder continuation changed collections.");
            }
            while (nextPath is not null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new GraphContactFolderRouteInventoryCandidate(
            inventoryRunId, principal, Array.AsReadOnly(candidates.ToArray()),
            DefaultCollectionIncluded: true,
            DefaultFolderAliasResolved: false);
    }

    /// <summary>
    /// Reads one explicitly requested ancestry after fresh, complete route
    /// discovery with this exact token. The list has a finite page/item/byte
    /// budget and returns only a complete candidate; no continuation state is
    /// persisted or promoted. Folder membership on each nondefault contact
    /// must agree with the route's terminal folder ID. The default endpoint
    /// itself establishes collection scope, but its concrete parent alias
    /// remains unresolved even if all returned contacts agree on one ID.
    /// </summary>
    public async Task<GraphContactRouteReadCandidate> ReadContactRouteCandidateAsync(
        GraphAccountSettings settings,
        string accessToken,
        IReadOnlyList<string> requestedFolderIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requestedFolderIds);
        // A caller can supply a mutable or adversarial list. Check its count
        // before allocating, then capture at most the admitted ancestry. Any
        // concurrent count change fails instead of validating one list and
        // using another after route discovery awaits.
        var requestedCount = requestedFolderIds.Count;
        if (requestedCount is < 0 or > MaxGraphContactRouteDepth)
            throw new ArgumentException("The requested Microsoft Graph contact route is invalid.",
                nameof(requestedFolderIds));
        var folderIds = new string[requestedCount];
        for (var index = 0; index < requestedCount; index++)
            folderIds[index] = requestedFolderIds[index];
        if (requestedFolderIds.Count != requestedCount ||
            folderIds.Any(id => string.IsNullOrWhiteSpace(id) ||
                id.Length > MaxGraphCursorCharacters) ||
            folderIds.Distinct(StringComparer.Ordinal).Count() != folderIds.Length)
            throw new ArgumentException("The requested Microsoft Graph contact route is invalid.",
                nameof(requestedFolderIds));

        // Discovery and all contact pages use the same token string and saved
        // settings; no preexisting UI inventory is reused for authority.
        var inventory = await DiscoverContactFolderRouteCandidatesAsync(
            settings, accessToken, cancellationToken);
        var matches = inventory.DeltaReads
            .Select(candidate => candidate.Route)
            .Where(route => route.FolderIds.SequenceEqual(folderIds, StringComparer.Ordinal))
            .Take(2)
            .ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException(
                "The requested Microsoft Graph contact route is absent or ambiguous in the fresh inventory.");

        var route = matches[0];
        var pages = new GraphPageBudget(baseUri, MaxGraphListPages);
        var expectedPath = new Uri(baseUri, route.ContactsCollectionPath).AbsolutePath;
        var nextPath = $"{route.ContactsCollectionPath}?$top=100&$select=id,parentFolderId,displayName,emailAddresses,companyName,personalNotes";
        var seenContactIds = new HashSet<string>(StringComparer.Ordinal);
        var contacts = new List<GraphContactRouteItemCandidate>();
        string? observedDefaultParent = null;
        do
        {
            pages.Admit(nextPath, route.ContactsCollectionPath);
            var response = await SendJsonAsync<GraphCollectionResponse<GraphContactDto>>(
                Request(HttpMethod.Get, nextPath, accessToken),
                cancellationToken, pageBudget: pages,
                caseInsensitiveAllProperties: true);
            var returned = response.Value ?? throw new InvalidDataException(
                "Microsoft Graph route-scoped contact page has no value collection.");
            pages.AcceptItems(returned.Count);
            if (returned.Count > MaxGraphContactRouteReadContacts - contacts.Count ||
                response.ODataDeltaLink is not null)
                throw new InvalidDataException(
                    "Microsoft Graph route-scoped contact list is oversized or has unexpected delta state.");
            foreach (var item in returned)
            {
                if (item is null || string.IsNullOrWhiteSpace(item.Id) ||
                    item.Id.Length > MaxGraphCursorCharacters ||
                    !seenContactIds.Add(item.Id) ||
                    item.Removed is not null ||
                    string.IsNullOrWhiteSpace(item.ParentFolderId) ||
                    item.ParentFolderId.Length > MaxGraphCursorCharacters)
                    throw new InvalidDataException(
                        "Microsoft Graph route-scoped contact has missing or inconsistent identity.");
                if (route.TerminalFolderId is not null &&
                    !string.Equals(item.ParentFolderId, route.TerminalFolderId,
                        StringComparison.Ordinal))
                    throw new InvalidDataException(
                        "Microsoft Graph contact parent does not match its refreshed folder route.");
                if (route.TerminalFolderId is null)
                {
                    if (observedDefaultParent is not null &&
                        !string.Equals(observedDefaultParent, item.ParentFolderId,
                            StringComparison.Ordinal))
                        throw new InvalidDataException(
                            "Microsoft Graph default Contacts returned conflicting parent IDs.");
                    observedDefaultParent = item.ParentFolderId;
                }
                contacts.Add(new GraphContactRouteItemCandidate(
                    item.Id, item.ParentFolderId, ToContact(item)));
            }

            nextPath = response.ODataNextLink;
            pages.CheckContinuation(nextPath, route.ContactsCollectionPath);
            if (nextPath is not null &&
                !string.Equals(new Uri(baseUri, nextPath).AbsolutePath,
                    expectedPath, StringComparison.Ordinal))
                throw new InvalidDataException(
                    "Microsoft Graph contact continuation changed route collections.");
        }
        while (nextPath is not null);

        cancellationToken.ThrowIfCancellationRequested();
        return new GraphContactRouteReadCandidate(route,
            Array.AsReadOnly(contacts.ToArray()), observedDefaultParent);
    }

    private sealed record GraphContactChildCollection(
        string CollectionPath,
        string? ParentFolderId,
        IReadOnlyList<string> ParentFolderIds);
}
