using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.Graph;

namespace Tapal.App.Services;

public enum GraphSelectedContactFolderOutcome
{
    Committed,
    SelectionHeld,
    CustodyHeld,
    NotCommitted,
    Unknown
}

public enum GraphSelectedContactFolderHealthKind
{
    SelectionHeld,
    NoCursor,
    SavedCursor,
    CustodyHeld
}

// A local custody observation only. It cannot attest current provider freshness.
public sealed record GraphSelectedContactFolderHealthObservation(
    GraphSelectedContactFolderHealthKind Kind, long? CursorGeneration = null);

/// <summary>
/// An explicit Graph contact-only selected named-folder entry point. This
/// does not invoke the legacy combined PIM sync or admit default/all/nested
/// folders. The Contacts panel reads local custody on selection and makes a
/// provider request only for the explicit Sync action. Mail sync health and
/// the legacy combined PIM route remain separate.
/// </summary>
public sealed class GraphSelectedContactFolderSyncService
{
    private readonly AccountConfigurationStore configurationStore;
    private readonly IGraphSelectedContactFolderStore contactStore;
    private readonly IGraphSelectedContactFolderIssuer issuer;
    private readonly IOAuthAccessTokenProvider tokenProvider;

    public GraphSelectedContactFolderSyncService(
        AccountConfigurationStore configurationStore,
        IGraphSelectedContactFolderStore contactStore,
        IGraphSelectedContactFolderIssuer issuer,
        IOAuthAccessTokenProvider tokenProvider)
    {
        this.configurationStore = configurationStore;
        this.contactStore = contactStore;
        this.issuer = issuer;
        this.tokenProvider = tokenProvider;
    }

    public async Task<GraphSelectedContactFolderHealthObservation> ObserveSelectedFolderHealthAsync(
        string accountId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        cancellationToken.ThrowIfCancellationRequested();
        await using var owner = await configurationStore.AcquireAccountSyncLeaseAsync(
            accountId, cancellationToken);
        using var operation = owner.RetainOperation(configurationStore.Writer, accountId);
        var selected = await ReadSelectedAsync(accountId, cancellationToken);
        if (selected is null || !IsAdmittedSelection(selected))
            return new(GraphSelectedContactFolderHealthKind.SelectionHeld);

        // The bound writer and exact selected tuple are retained through the
        // independent local read. No token, provider URL or effect is touched.
        var query = ToCustodyQuery(selected);
        var prior = await contactStore.ObserveSelectedGraphContactFolderCustodyAsync(
            owner, query, cancellationToken);
        if (!await SelectionStillMatchesAsync(selected, accountId, cancellationToken))
            return new(GraphSelectedContactFolderHealthKind.SelectionHeld);
        if (prior.Query != query)
            return new(GraphSelectedContactFolderHealthKind.CustodyHeld);
        return prior.Kind switch
        {
            GraphContactFolderCustodyKind.NoCursor when prior.Cursor is null =>
                new(GraphSelectedContactFolderHealthKind.NoCursor),
            GraphContactFolderCustodyKind.Cursor when prior.Cursor is { Generation: > 0 } cursor =>
                new(GraphSelectedContactFolderHealthKind.SavedCursor, cursor.Generation),
            _ => new(GraphSelectedContactFolderHealthKind.CustodyHeld)
        };
    }

    public async Task<GraphSelectedContactFolderOutcome> SyncSelectedFolderAsync(
        string accountId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        HostOAuthInteractiveCapability.RequireProviderAccess(cancellationToken);
        await using var owner = await configurationStore.AcquireAccountSyncLeaseAsync(
            accountId, cancellationToken);
        using var operation = owner.RetainOperation(configurationStore.Writer, accountId);

        // ListAsync releases the encrypted-config process lock before any
        // provider request or SQLite transaction. The same account owner stays
        // retained across every subsequent step, including uncertain readback.
        var selected = await ReadSelectedAsync(accountId, cancellationToken);
        if (selected is null || !IsAdmittedSelection(selected))
            return GraphSelectedContactFolderOutcome.SelectionHeld;
        var settings = ToSettings(selected);
        var query = ToCustodyQuery(selected);
        var prior = await contactStore.ObserveSelectedGraphContactFolderCustodyAsync(
            owner, query, cancellationToken);
        if (prior.Query != query ||
            prior.Kind is not (GraphContactFolderCustodyKind.NoCursor or
            GraphContactFolderCustodyKind.Cursor) ||
            (prior.Kind == GraphContactFolderCustodyKind.NoCursor && prior.Cursor is not null) ||
            (prior.Kind == GraphContactFolderCustodyKind.Cursor && prior.Cursor is null))
            return GraphSelectedContactFolderOutcome.CustodyHeld;

        var token = await tokenProvider.GetAccessTokenAsync(
            "microsoft-graph", selected.SecretName, cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("A Graph access token is unavailable for the selected contact folder.");
        if (!await SelectionStillMatchesAsync(selected, accountId, cancellationToken))
            return GraphSelectedContactFolderOutcome.SelectionHeld;

        // Both issuer routes rediscover the unique top-level named folder and
        // observe tenant/user with this same token. The incremental route may
        // start only at the exact terminal link from typed v2 custody.
        var request = prior.Kind == GraphContactFolderCustodyKind.NoCursor
            ? await issuer.IssueFirstCursorAsync(
                settings, token, prior, cancellationToken)
            : await issuer.IssueSavedCursorAsync(
                settings, token, prior, cancellationToken);
        if (!await SelectionStillMatchesAsync(selected, accountId, cancellationToken))
            return GraphSelectedContactFolderOutcome.SelectionHeld;
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            await contactStore.CommitSelectedGraphContactFolderEffectsAsync(
                owner, request, cancellationToken);
            return GraphSelectedContactFolderOutcome.Committed;
        }
        catch (Exception)
        {
            // A SQLite commit may succeed before its caller observes failure,
            // including cancellation. Read on an independent connection while
            // retaining the owner. Unknown never authorizes a blind replay.
            try
            {
                using var readbackTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var observed = await contactStore.ObserveSelectedGraphContactFolderCustodyAsync(
                    owner, query, readbackTimeout.Token);
                var outcome = SqliteLocalMailStore.ClassifyGraphContactFolderCommit(
                    observed, request.Attempt);
                if (outcome == GraphContactFolderCommitOutcome.Committed &&
                    !await SelectionStillMatchesAsync(selected, accountId, readbackTimeout.Token))
                    return GraphSelectedContactFolderOutcome.Unknown;
                return outcome switch
                {
                    GraphContactFolderCommitOutcome.Committed =>
                        GraphSelectedContactFolderOutcome.Committed,
                    GraphContactFolderCommitOutcome.NotCommitted =>
                        GraphSelectedContactFolderOutcome.NotCommitted,
                    _ => GraphSelectedContactFolderOutcome.Unknown
                };
            }
            catch (Exception)
            {
                return GraphSelectedContactFolderOutcome.Unknown;
            }
        }
    }

    private static GraphContactFolderCustodyQuery ToCustodyQuery(StoredImapSmtpAccount selected)
    {
        var principal = selected.MicrosoftPrincipal!;
        return new GraphContactFolderCustodyQuery(
            selected.AccountId, selected.AccountIncarnationId!, principal.TenantId,
            principal.UserObjectId, principal.Issuer,
            selected.ContactFolderSelection!.FolderId!, selected.SecretName,
            selected.WriterGeneration!);
    }

    private async Task<StoredImapSmtpAccount?> ReadSelectedAsync(
        string accountId, CancellationToken cancellationToken) =>
        (await configurationStore.ListAsync(cancellationToken))
            .SingleOrDefault(account => string.Equals(account.AccountId, accountId,
                StringComparison.Ordinal));

    private async Task<bool> SelectionStillMatchesAsync(
        StoredImapSmtpAccount selected, string accountId,
        CancellationToken cancellationToken)
    {
        var current = await ReadSelectedAsync(accountId, cancellationToken);
        return current is not null && IsAdmittedSelection(current) &&
            string.Equals(current.AccountId, selected.AccountId, StringComparison.Ordinal) &&
            string.Equals(current.ProviderProfileId, selected.ProviderProfileId, StringComparison.Ordinal) &&
            current.AuthenticationKind == selected.AuthenticationKind &&
            string.Equals(current.SecretName, selected.SecretName, StringComparison.Ordinal) &&
            string.Equals(current.CredentialUserName, selected.CredentialUserName, StringComparison.Ordinal) &&
            string.Equals(current.AccountIncarnationId, selected.AccountIncarnationId, StringComparison.Ordinal) &&
            current.MicrosoftPrincipal == selected.MicrosoftPrincipal &&
            string.Equals(current.WriterGeneration, selected.WriterGeneration, StringComparison.Ordinal) &&
            current.ContactFolderSelection == selected.ContactFolderSelection &&
            string.Equals(current.EmailAddress, selected.EmailAddress, StringComparison.Ordinal) &&
            string.Equals(current.DisplayName, selected.DisplayName, StringComparison.Ordinal) &&
            current.MaxMessagesPerFolder == selected.MaxMessagesPerFolder &&
            current.ImapHost == selected.ImapHost && current.ImapPort == selected.ImapPort &&
            current.ImapSecurity == selected.ImapSecurity &&
            current.SmtpHost == selected.SmtpHost && current.SmtpPort == selected.SmtpPort &&
            current.SmtpSecurity == selected.SmtpSecurity;
    }

    private static bool IsAdmittedSelection(StoredImapSmtpAccount account)
    {
        if (account.ProviderProfileId != "microsoft-graph" ||
            account.AuthenticationKind != MailAuthenticationKind.OAuth2Bearer ||
            AccountConfigurationStore.IsConnectionVerificationHeld(account) ||
            !(account.SyncPolicy?.IsEnabled ?? true) ||
            account.ContactFolderSelection is not
                { Mode: ProviderContactFolderSelection.SpecificFolderMode } selected ||
            !selected.IsSpecificFolder ||
            string.IsNullOrWhiteSpace(account.SecretName) ||
            account.MicrosoftPrincipal is not { } principal ||
            !IsCanonicalGuid(account.AccountIncarnationId, "N") ||
            !IsCanonicalGuid(account.WriterGeneration, "N") ||
            !IsCanonicalGuid(principal.TenantId, "D") ||
            !IsCanonicalGuid(principal.UserObjectId, "D"))
            return false;
        return string.Equals(principal.Issuer,
            $"https://login.microsoftonline.com/{principal.TenantId}/v2.0",
            StringComparison.Ordinal);
    }

    private static bool IsCanonicalGuid(string? value, string format) =>
        value is not null && Guid.TryParseExact(value, format, out var parsed) &&
        parsed != Guid.Empty &&
        string.Equals(value, parsed.ToString(format), StringComparison.Ordinal);

    private static GraphAccountSettings ToSettings(StoredImapSmtpAccount account) =>
        new(account.AccountId, account.DisplayName, account.EmailAddress,
            account.SecretName, Math.Clamp(account.MaxMessagesPerFolder, 25, 1000),
            account.ContactFolderSelection!.FolderId)
        {
            AccountIncarnationId = account.AccountIncarnationId,
            MicrosoftPrincipal = account.MicrosoftPrincipal,
            WriterGeneration = account.WriterGeneration
        };
}
