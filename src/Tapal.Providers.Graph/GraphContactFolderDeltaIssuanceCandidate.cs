using System.Text;
using Tapal.Core.Domain;
using Tapal.Data.Store.Sqlite;

namespace Tapal.Providers.Graph;

/// <summary>
/// One change observed while reading a freshly discovered named folder's
/// complete delta chain. A tombstone may omit its provider parent; a live
/// contact must report the exact selected folder.
/// </summary>
public sealed record GraphContactFolderIssuedChange(
    string ProviderContactId,
    GraphContactDeltaChangeKind Kind,
    Contact? Contact,
    string? ReportedParentFolderId);

/// <summary>
/// Volatile provider-issued evidence for one selected top-level named folder.
/// Only the Graph provider assembly can construct this immutable candidate:
/// external callers cannot turn a public route or effect assertion into a
/// completed provider read. It is not a durable issuance witness, an observed
/// token issuer, a saved-link reuse permit, or permission to call the atomic
/// store command without current account and local custody admission.
/// </summary>
public sealed class GraphContactFolderDeltaIssuanceCandidate
{
    internal GraphContactFolderDeltaIssuanceCandidate(
        GraphContactFolderRouteCandidate route,
        string savedIssuer,
        string credentialSecretName,
        string writerGeneration,
        Guid issuanceId,
        string terminalDeltaLink,
        GraphContactFolderCursor? consumedPriorCursor,
        IReadOnlyList<GraphContactFolderIssuedChange> orderedChanges)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(orderedChanges);
        if (route.FolderIds is null || route.FolderIds.Count != 1 ||
            string.IsNullOrWhiteSpace(route.TerminalFolderId) ||
            !string.Equals(route.FolderIds[0], route.TerminalFolderId,
                StringComparison.Ordinal) ||
            route.InventoryRunId == Guid.Empty || issuanceId == Guid.Empty ||
            string.IsNullOrWhiteSpace(savedIssuer) ||
            string.IsNullOrWhiteSpace(credentialSecretName) ||
            Encoding.UTF8.GetByteCount(credentialSecretName) > 512 ||
            !Guid.TryParseExact(writerGeneration, "N", out var generation) ||
            generation == Guid.Empty ||
            !string.Equals(writerGeneration, generation.ToString("N"), StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(terminalDeltaLink) ||
            orderedChanges.Count > 2_000)
            throw new InvalidDataException("The issued Graph folder candidate is incomplete.");

        Route = route with
        {
            FolderIds = Array.AsReadOnly(route.FolderIds.ToArray())
        };
        SavedIssuer = savedIssuer;
        CredentialSecretName = credentialSecretName;
        WriterGeneration = writerGeneration;
        IssuanceId = issuanceId;
        TerminalDeltaLink = terminalDeltaLink;
        ConsumedPriorCursor = consumedPriorCursor;
        var captured = new GraphContactFolderIssuedChange[orderedChanges.Count];
        for (var index = 0; index < captured.Length; index++)
        {
            var change = orderedChanges[index] ?? throw new InvalidDataException(
                "The issued Graph folder candidate contains a null change.");
            captured[index] = change with
            {
                Contact = change.Contact is null ? null : change.Contact with
                {
                    EmailAddresses = Array.AsReadOnly(
                        change.Contact.EmailAddresses.ToArray())
                }
            };
        }
        OrderedChanges = Array.AsReadOnly(captured);
    }

    public GraphContactFolderRouteCandidate Route { get; }
    public string SavedIssuer { get; }
    public string CredentialSecretName { get; }
    public string WriterGeneration { get; }
    public Guid IssuanceId { get; }
    public string TerminalDeltaLink { get; }
    private GraphContactFolderCursor? ConsumedPriorCursor { get; }
    public IReadOnlyList<GraphContactFolderIssuedChange> OrderedChanges { get; }
    public bool IsCompleteChain => true;

    // This mapping is intentionally internal. The later account-writer bridge
    // must re-read selected configuration before exposing an effect path.
    internal GraphSelectedContactFolderCommitRequest BindSelectedNamedFolderCommit(
        GraphContactFolderCustodyObservation prior)
    {
        ArgumentNullException.ThrowIfNull(prior);
        // The provider read must have consumed exactly the typed prior link
        // (or the documented start for a clean first generation). A fresh
        // receipt cannot promote a saved cursor and vice versa.
        var priorCursor = prior.Kind switch
        {
            GraphContactFolderCustodyKind.NoCursor
                when prior.Cursor is null && ConsumedPriorCursor is null => null,
            GraphContactFolderCustodyKind.Cursor
                when prior.Cursor is not null && prior.Cursor == ConsumedPriorCursor => prior.Cursor,
            _ => throw new InvalidOperationException(
                "The Graph contact folder read did not consume the exact selected v2 cursor.")
        };
        var query = prior.Query ?? throw new InvalidDataException("The v2 custody query is missing.");
        var principal = Route.Principal;
        if (Route.FolderIds.Count != 1 ||
            !string.Equals(Route.FolderIds[0], query.NamedFolderId, StringComparison.Ordinal) ||
            !string.Equals(Route.TerminalFolderId, query.NamedFolderId, StringComparison.Ordinal) ||
            !string.Equals(principal.AccountId, query.AccountId, StringComparison.Ordinal) ||
            !string.Equals(principal.AccountIncarnationId, query.AccountIncarnationId, StringComparison.Ordinal) ||
            !string.Equals(principal.ObservedTenantId, query.TenantId, StringComparison.Ordinal) ||
            !string.Equals(principal.ObservedUserObjectId, query.UserObjectId, StringComparison.Ordinal) ||
            !string.Equals(SavedIssuer, query.SavedIssuer, StringComparison.Ordinal) ||
            !string.Equals(CredentialSecretName, query.CredentialSecretName, StringComparison.Ordinal) ||
            !string.Equals(WriterGeneration, query.WriterGeneration, StringComparison.Ordinal) ||
            Route.InventoryRunId == Guid.Empty || IssuanceId == Guid.Empty ||
            string.IsNullOrWhiteSpace(TerminalDeltaLink) || !IsCompleteChain)
            throw new InvalidDataException("The issued Graph contact folder does not match selected v2 custody.");

        var effects = new GraphContactFolderEffect[OrderedChanges.Count];
        for (var index = 0; index < effects.Length; index++)
        {
            var change = OrderedChanges[index];
            var kind = change.Kind switch
            {
                GraphContactDeltaChangeKind.Upsert => GraphContactFolderEffectKind.Upsert,
                GraphContactDeltaChangeKind.Delete => GraphContactFolderEffectKind.Delete,
                _ => throw new InvalidDataException("The issued Graph contact change kind is invalid.")
            };
            effects[index] = new GraphContactFolderEffect(
                change.ProviderContactId, kind, change.Contact,
                change.ReportedParentFolderId);
        }
        var expectedGeneration = priorCursor?.Generation ?? 0;
        var batch = new GraphContactFolderEffectBatch(
            query.AccountId, query.AccountIncarnationId, query.TenantId,
            query.UserObjectId, query.SavedIssuer, GraphContactFolderScope.Selected,
            query.NamedFolderId, query.NamedFolderId, Route.InventoryRunId,
            IssuanceId, true, expectedGeneration, TerminalDeltaLink,
            Array.AsReadOnly(effects));
        return new GraphSelectedContactFolderCommitRequest(prior, batch);
    }
}

public sealed partial class GraphHttpMailClient : IGraphSelectedContactFolderIssuer
{
    private const int MaxGraphIssuedContactChanges = 2_000;
    private const int MaxGraphIssuedContactTextBytes = 16 * 1024 * 1024;
    private static readonly UTF8Encoding StrictGraphIssuedContactUtf8 = new(false, true);

    public async Task<GraphSelectedContactFolderCommitRequest> IssueFirstCursorAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphContactFolderCustodyObservation prior,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prior);
        if (prior.Kind != GraphContactFolderCustodyKind.NoCursor || prior.Cursor is not null)
            throw new InvalidOperationException(
                "A saved Graph contact folder cursor requires a separately proven incremental issuer.");
        var query = prior.Query ?? throw new InvalidDataException("The selected folder custody query is missing.");
        var candidate = await ReadFreshContactFolderDeltaIssuanceCandidateAsync(
            settings, accessToken, query.NamedFolderId, cancellationToken);
        return candidate.BindSelectedNamedFolderCommit(prior);
    }

    public async Task<GraphSelectedContactFolderCommitRequest> IssueSavedCursorAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphContactFolderCustodyObservation prior,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prior);
        if (prior.Kind != GraphContactFolderCustodyKind.Cursor || prior.Cursor is null)
            throw new InvalidOperationException("A saved Graph contact folder cursor is required.");
        var query = prior.Query ?? throw new InvalidDataException("The selected folder custody query is missing.");
        var candidate = await ReadSelectedContactFolderDeltaIssuanceCandidateAsync(
            settings, accessToken, query.NamedFolderId, prior.Cursor,
            cancellationToken);
        return candidate.BindSelectedNamedFolderCommit(prior);
    }

    /// <summary>
    /// Produce a fresh, complete read candidate for one explicitly named
    /// top-level folder. No saved delta URL or caller-provided route is used.
    /// The default collection and nested delta routes remain held.
    /// </summary>
    public Task<GraphContactFolderDeltaIssuanceCandidate>
        ReadFreshContactFolderDeltaIssuanceCandidateAsync(
            GraphAccountSettings settings,
            string accessToken,
            string selectedFolderId,
            CancellationToken cancellationToken) =>
        ReadSelectedContactFolderDeltaIssuanceCandidateAsync(
            settings, accessToken, selectedFolderId, null, cancellationToken);

    private async Task<GraphContactFolderDeltaIssuanceCandidate>
        ReadSelectedContactFolderDeltaIssuanceCandidateAsync(
            GraphAccountSettings settings,
            string accessToken,
            string selectedFolderId,
            GraphContactFolderCursor? consumedPriorCursor,
            CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        if (string.IsNullOrWhiteSpace(selectedFolderId) ||
            StrictGraphIssuedContactUtf8.GetByteCount(selectedFolderId) > 2_048)
            throw new ArgumentException("The selected Graph contact folder ID is invalid.",
                nameof(selectedFolderId));
        if (string.IsNullOrWhiteSpace(settings.CredentialSecretName) ||
            StrictGraphIssuedContactUtf8.GetByteCount(settings.CredentialSecretName) > 512 ||
            !Guid.TryParseExact(settings.WriterGeneration, "N", out var generation) ||
            generation == Guid.Empty ||
            !string.Equals(settings.WriterGeneration, generation.ToString("N"), StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The selected Graph account credential or writer generation is unavailable.");
        if (consumedPriorCursor is { } saved &&
            (saved.Generation <= 0 || saved.Generation == long.MaxValue ||
             saved.InventoryRunId == Guid.Empty || saved.IssuanceId == Guid.Empty ||
             string.IsNullOrWhiteSpace(saved.TerminalDeltaLink) ||
             StrictGraphIssuedContactUtf8.GetByteCount(saved.TerminalDeltaLink) > 16_384))
            throw new InvalidDataException("The saved Graph contact folder cursor is invalid.");
        cancellationToken.ThrowIfCancellationRequested();

        // Discovery observes tenant and user with this exact token and checks
        // the saved account incarnation/principal before any delta request.
        var inventory = await DiscoverContactFolderRouteCandidatesAsync(
            settings, accessToken, cancellationToken);
        var matches = inventory.DeltaReads
            .Where(candidate =>
                candidate.Route.FolderIds.Count == 1 &&
                string.Equals(candidate.Route.TerminalFolderId, selectedFolderId,
                    StringComparison.Ordinal))
            .Take(2)
            .ToArray();
        if (matches.Length != 1 ||
            string.IsNullOrWhiteSpace(matches[0].DocumentedDeltaStartPath) ||
            !Equals(matches[0].Route.Principal, inventory.Principal) ||
            matches[0].Route.InventoryRunId != inventory.InventoryRunId)
            throw new InvalidDataException(
                "The selected Graph contact folder has no unique fresh top-level delta route.");

        var route = matches[0].Route;
        var expectedDeltaCollectionPath = route.ContactsCollectionPath + "/delta";
        var expectedDeltaPath = new Uri(baseUri, expectedDeltaCollectionPath).AbsolutePath;
        var pages = new GraphPageBudget(baseUri, MaxGraphListPages);
        // Only the exact terminal link from typed local custody may start an
        // incremental read. First revalidate its issuing origin and freshly
        // rediscovered named collection path before sending it to Graph.
        var nextPath = consumedPriorCursor?.TerminalDeltaLink ??
            matches[0].DocumentedDeltaStartPath!;
        pages.ValidateCollectionRoute(nextPath, expectedDeltaCollectionPath);
        var changes = new List<GraphContactFolderIssuedChange>();
        var textBytes = 0;
        string? terminalLink = null;
        do
        {
            pages.Admit(nextPath, expectedDeltaCollectionPath);
            var response = await SendJsonAsync<GraphCollectionResponse<GraphContactDto>>(
                Request(HttpMethod.Get, nextPath, accessToken),
                cancellationToken, pageBudget: pages, caseInsensitiveAllProperties: true);
            var items = response.Value ?? throw new InvalidDataException(
                "The Graph contact folder delta page has no value collection.");
            pages.AcceptItems(items.Count);
            if (items.Count > MaxGraphIssuedContactChanges - changes.Count ||
                (response.ODataNextLink is not null && response.ODataDeltaLink is not null))
                throw new InvalidDataException(
                    "The Graph contact folder delta chain is oversized or ambiguous.");

            foreach (var item in items)
            {
                if (item is null || string.IsNullOrWhiteSpace(item.Id) ||
                    StrictGraphIssuedContactUtf8.GetByteCount(item.Id) > 2_048)
                    throw new InvalidDataException(
                        "The Graph contact folder delta item has no stable provider ID.");
                textBytes = AddGraphIssuedTextBytes(textBytes, item.Id);
                if (item.ParentFolderId is not null)
                {
                    if (StrictGraphIssuedContactUtf8.GetByteCount(item.ParentFolderId) > 2_048 ||
                        !string.Equals(item.ParentFolderId, selectedFolderId,
                            StringComparison.Ordinal))
                        throw new InvalidDataException(
                            "The Graph contact reports a different parent folder.");
                    textBytes = AddGraphIssuedTextBytes(textBytes, item.ParentFolderId);
                }

                if (item.Removed is not null)
                {
                    changes.Add(new GraphContactFolderIssuedChange(
                        item.Id, GraphContactDeltaChangeKind.Delete, null,
                        item.ParentFolderId));
                    continue;
                }

                if (item.ParentFolderId is null)
                    throw new InvalidDataException(
                        "A live Graph contact has no reported parent folder.");
                var contact = ToContact(item);
                if (!string.Equals(contact.Id, item.Id, StringComparison.Ordinal) ||
                    !string.Equals(contact.ExternalUid, item.Id, StringComparison.Ordinal))
                    throw new InvalidDataException(
                        "A Graph contact has inconsistent provider identity.");
                if (contact.EmailAddresses.Count > 100)
                    throw new InvalidDataException(
                        "A Graph contact has too many email addresses for a local folder receipt.");
                if (StrictGraphIssuedContactUtf8.GetByteCount(contact.DisplayName) > 1024 * 1024 ||
                    (contact.Organization is not null &&
                     StrictGraphIssuedContactUtf8.GetByteCount(contact.Organization) > 1024 * 1024) ||
                    (contact.Notes is not null &&
                     StrictGraphIssuedContactUtf8.GetByteCount(contact.Notes) > 1024 * 1024) ||
                    contact.EmailAddresses.Any(email =>
                        StrictGraphIssuedContactUtf8.GetByteCount(email) > 2_048))
                    throw new InvalidDataException(
                        "A Graph contact field exceeds the local folder effect limit.");
                textBytes = AddGraphIssuedTextBytes(textBytes, contact.DisplayName);
                if (contact.Organization is not null)
                    textBytes = AddGraphIssuedTextBytes(textBytes, contact.Organization);
                if (contact.Notes is not null)
                    textBytes = AddGraphIssuedTextBytes(textBytes, contact.Notes);
                foreach (var email in contact.EmailAddresses)
                    textBytes = AddGraphIssuedTextBytes(textBytes, email);
                contact = contact with
                {
                    EmailAddresses = Array.AsReadOnly(contact.EmailAddresses.ToArray())
                };
                changes.Add(new GraphContactFolderIssuedChange(
                    item.Id, GraphContactDeltaChangeKind.Upsert, contact,
                    item.ParentFolderId));
            }

            nextPath = response.ODataNextLink;
            pages.CheckContinuation(nextPath, expectedDeltaCollectionPath);
            if (nextPath is not null &&
                !string.Equals(new Uri(baseUri, nextPath).AbsolutePath,
                    expectedDeltaPath, StringComparison.Ordinal))
                throw new InvalidDataException(
                    "The Graph contact folder delta continuation changed collections.");
            terminalLink = response.ODataDeltaLink;
            if (terminalLink is not null)
            {
                pages.ValidateCollectionRoute(terminalLink, expectedDeltaCollectionPath);
                if (!string.Equals(new Uri(baseUri, terminalLink).AbsolutePath,
                        expectedDeltaPath, StringComparison.Ordinal))
                    throw new InvalidDataException(
                        "The Graph contact folder terminal link changed collections.");
            }
        }
        while (nextPath is not null);

        if (terminalLink is null)
            throw new InvalidDataException(
                "The Graph contact folder delta chain ended without a terminal link.");
        if (StrictGraphIssuedContactUtf8.GetByteCount(terminalLink) > 16_384)
            throw new InvalidDataException(
                "The Graph contact folder terminal link exceeds the local receipt limit.");
        cancellationToken.ThrowIfCancellationRequested();
        return new GraphContactFolderDeltaIssuanceCandidate(
            route, settings.MicrosoftPrincipal!.Issuer,
            settings.CredentialSecretName, settings.WriterGeneration ?? string.Empty,
            Guid.NewGuid(), terminalLink, consumedPriorCursor,
            Array.AsReadOnly(changes.ToArray()));
    }

    private static int AddGraphIssuedTextBytes(int current, string value)
    {
        var length = StrictGraphIssuedContactUtf8.GetByteCount(value);
        if (length > MaxGraphIssuedContactTextBytes - current)
            throw new InvalidDataException(
                "The Graph contact folder delta exceeds its effect-text budget.");
        return current + length;
    }
}
