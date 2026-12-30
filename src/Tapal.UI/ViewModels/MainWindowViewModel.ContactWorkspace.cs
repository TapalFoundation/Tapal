using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // This is the query which actually supplied the displayed row cohort, not
    // the editable search field or another query/permission owner. The private
    // row references are copied once from the original completed load.
    private sealed record AppliedContactsQueryContext(
        long LoadGeneration, string Query, IReadOnlyList<ContactViewModel> Rows);

    private AppliedContactsQueryContext? appliedContactsQueryContext;

    private bool ContactRowsMatch(IReadOnlyList<ContactViewModel> rows)
    {
        if (Contacts.Count != rows.Count) return false;
        for (var index = 0; index < rows.Count; index++)
            if (!ReferenceEquals(Contacts[index], rows[index])) return false;
        return true;
    }

    private AppliedContactsQueryContext? AppliedContactsQuery =>
        appliedContactsQueryContext is { } context && ContactRowsMatch(context.Rows)
            ? context : null;

    private bool HasUnappliedContactSearch => AppliedContactsQuery is { } context
        ? !string.Equals(ContactSearchText, context.Query, StringComparison.Ordinal)
        : !string.IsNullOrWhiteSpace(ContactSearchText);

    private string UnappliedContactSearchDetail => HasUnappliedContactSearch
        ? " Search edits have not been applied. Run Search to apply them."
        : string.Empty;

    private Task<bool> LoadContactsAsync(
        CancellationToken cancellationToken, ContactMergeReloadInputWitness? mergeWitness = null,
        OrdinaryContactsAttempt? ordinary = null) =>
        StartContactsReadOriginalTask(cancellationToken, mergeWitness, ordinary);

    private async Task<bool> LoadContactsCoreAsync(
        ContactsReadAttempt original, ContactMergeReloadInputWitness? mergeWitness)
    {
        var cancellationToken = original.Token;
        if (!original.IsCurrent || !AllowsAppEffect(TapalAppEffect.PersonalInformation)) return false;
        if (!initialized)
        {
            return false;
        }

        var generation = original.Generation;
        var searchText = original.Input.SearchText;
        bool OwnsResult() => original.IsCurrent;
        contactMergeScanGeneration++;
        HoldContactMergeScan("Contacts are refreshing. Duplicate choices will be available after a complete scan.",
            mergeWitness, OwnsResult);

        if (!OwnsResult()) return false;
        var accounts = await accountConfigurationStore.ListAsync(cancellationToken);
        if (!OwnsResult()) return false;
        var page = await localStore.ListContactsAsync(
            new ContactQuery(searchText, PageSize),
            new PageRequest(0, PageSize),
            cancellationToken);
        if (!OwnsResult()) return false;
        var items = new List<ContactViewModel>(page.Items.Count);
        foreach (var contact in page.Items)
        {
            var card = contact.EmailAddresses.Count == 0
                ? null
                : await localStore.GetContactCardAsync(contact.EmailAddresses[0], cancellationToken);
            if (!OwnsResult()) return false;
            items.Add(new ContactViewModel(
                contact, card, FindSenderPreference(contact), contactProviderPhotoService.IsCachedProviderPhotoUri));
        }

        if (!OwnsResult()) return false;
        var selectedContactId = SelectedContact?.Id;
        var selectedContactEmail = SelectedContact?.PrimaryEmail;
        contactWritebackAccounts = accounts;
        NotifySelectedGraphContactFolderSyncChanged();
        if (!OwnsResult()) return false;
        NotifySelectedGmailPimSyncChanged();
        if (!OwnsResult()) return false;
        var nextQueryContext = new AppliedContactsQueryContext(
            generation, searchText, Array.AsReadOnly(items.ToArray()));
        var previousQueryContext = appliedContactsQueryContext;
        // A real membership change must expose the captured query to the
        // existing final collection notification, even if a later observer faults.
        // Empty-to-empty keeps its prior scope until selection also returns.
        var stageQueryContext = Contacts.Count != 0 || items.Count != 0;
        if (stageQueryContext)
            appliedContactsQueryContext = nextQueryContext;
        try
        {
            Contacts.Clear();
            if (!OwnsResult()) return false;
            foreach (var item in items)
            {
                if (!OwnsResult()) return false;
                Contacts.Add(item);
                if (!OwnsResult()) return false;
            }
        }
        finally
        {
            // No prefix is an applied result. Do not overwrite a newer context,
            // and let the original collection/observer exception escape.
            if (stageQueryContext &&
                ReferenceEquals(appliedContactsQueryContext, nextQueryContext) &&
                !ContactRowsMatch(items))
                appliedContactsQueryContext = previousQueryContext;
        }

        if (!OwnsResult() || !ContactRowsMatch(items)) return false;
        ProjectContactMergeReloadSelectedContact(
            SelectContactAfterReload(selectedContactId, selectedContactEmail), mergeWitness);
        if (!OwnsResult() || !ContactRowsMatch(items)) return false;
        if (!stageQueryContext)
            appliedContactsQueryContext = nextQueryContext;
        NotifyContactsCompanionChanged(OwnsResult);
        if (!OwnsResult()) return false;
        await RefreshContactMergeCandidatesAsync(cancellationToken, mergeWitness, OwnsResult);
        if (!OwnsResult()) return false;
        await RefreshRecipientSuggestionsAsync(cancellationToken, OwnsResult);
        return OwnsResult();
    }

    private ContactProviderWritebackRoute BuildContactProviderWritebackRoute()
    {
        if (!AllowsAppEffect(TapalAppEffect.PersonalInformation))
            return new ContactProviderWritebackRoute(MailReceivePreviewTitle, MailReceivePreviewDetail,
                MailReceivePreviewDetail, MailReceivePreviewDetail, MailReceivePreviewDetail, false, null);
        var item = ContactsFeaturedContact;
        if (item is null)
        {
            return new ContactProviderWritebackRoute(
                "Address book route unavailable",
                "Select a person to review provider writeback readiness.",
                "Select a contact before reviewing provider writeback.",
                "No contact selected",
                "No contact selected",
                false,
                null);
        }

        var providerId = item.Contact.ExternalUid;
        if (string.IsNullOrWhiteSpace(providerId))
        {
            var detail =
                "This local-only card has no verified provider resource. Provider creation or update is unavailable from this route; the card remains in Tapal.";
            return new ContactProviderWritebackRoute(
                "Local-only contact",
                detail,
                $"Contact writeback held: {detail}",
                "Local-only contact; provider writeback unavailable",
                $"{item.DisplayName}: local-only contact",
                false,
                null);
        }

        var providerKind = InferContactProviderKind(providerId);
        var providerName = ProviderDisplayName(providerKind);
        var sourceAccountId = item.Contact.SourceAccountId;
        if (string.IsNullOrWhiteSpace(sourceAccountId))
        {
            var detail =
                "This provider-linked card has no verified source account. Review its local link before provider writeback or photo fetch.";
            return new ContactProviderWritebackRoute(
                "Provider source account needs review",
                detail,
                $"Contact writeback blocked: {detail}",
                "Contact source account needs review",
                $"{item.DisplayName}: provider source account unverified",
                false,
                null);
        }

        if (providerKind == MailProviderKind.Gmail && contactWritebackAccounts.Any(account =>
                string.Equals(account.AccountId, sourceAccountId, StringComparison.Ordinal) &&
                account.ProviderProfileId == GmailProvider.Descriptor.Id &&
                account.SyncPolicy?.IsEnabled == false))
        {
            const string detail = "This Gmail account is paused. Resume it before reviewing provider contact writeback.";
            return new ContactProviderWritebackRoute(
                "Gmail contact sync paused", detail,
                $"Contact writeback blocked: {detail}", "Gmail contact sync paused",
                $"{item.DisplayName}: Gmail account paused", false, null);
        }

        var candidates = NativeContactWritebackAccountsFor(providerKind, sourceAccountId).ToArray();
        if (candidates.Length == 0)
        {
            var detail =
                $"This card has a {providerName} provider id, but its exact source account is not connected as a {providerName} OAuth account. Review the account link before writeback.";
            return new ContactProviderWritebackRoute(
                $"{providerName} source account route missing",
                detail,
                $"Contact writeback blocked: {detail}",
                "Contact writeback route missing",
                $"{item.DisplayName}: {providerName} source account missing",
                false,
                null);
        }

        if (candidates.Length != 1)
        {
            var detail =
                "The exact source account has more than one connected route. Review the account configuration before provider writeback.";
            return new ContactProviderWritebackRoute(
                "Provider source account route needs review",
                detail,
                $"Contact writeback blocked: {detail}",
                "Contact writeback route ambiguous",
                $"{item.DisplayName}: source account route ambiguous",
                false,
                null);
        }

        var account = candidates[0];
        if (providerKind == MailProviderKind.Gmail &&
            !HasGmailContactPrincipalWitness(item.Contact, account))
        {
            const string detail = "This Gmail-linked card has no matching stable Google subject and account-incarnation witness. Refresh it from the verified source account before writeback.";
            return new ContactProviderWritebackRoute(
                "Gmail contact source needs review", detail,
                $"Contact writeback blocked: {detail}", "Gmail contact source needs review",
                $"{item.DisplayName}: Google source principal unverified", false, null);
        }
        var readyDetail =
            $"Source-account route: {account.DisplayName} ({account.EmailAddress}). Review prepares confirmation only; provider contacts are not changed here.";
        return new ContactProviderWritebackRoute(
            $"{providerName} route ready",
            readyDetail,
            $"Contact writeback review ready: {readyDetail}",
            "Contact writeback review ready",
            $"{item.DisplayName}: {providerName} via {account.EmailAddress}",
            true,
            account);
    }

    private static bool GraphContactWritebackHeld(ContactProviderWritebackRoute route) =>
        route.Account?.ProviderProfileId == GraphProvider.Descriptor.Id;

    private static string BuildContactProviderWritebackConfirmationText(
        ContactViewModel contact,
        StoredImapSmtpAccount account) =>
        $"Sync {contact.DisplayName} to {account.DisplayName} ({account.EmailAddress}). Tapal may create or update provider contact fields for name, email addresses, organization, and notes. Mail is not moved, deleted, or sent.";

    private void RefreshContactProviderWritebackAccountOptions(ContactMergeReloadInputWitness? mergeWitness = null)
    {
        var previouslySelectedAccountId = SelectedContactProviderWritebackAccount?.Account.AccountId;
        ContactProviderWritebackAccountOptions.Clear();
        var contact = ContactsFeaturedContact?.Contact;
        var providerId = contact?.ExternalUid;
        if (string.IsNullOrWhiteSpace(providerId))
        {
            ProjectContactMergeReloadProviderRoute(null, mergeWitness);
            ClearContactProviderFolderChoices();
            return;
        }

        var accounts = NativeContactWritebackAccountsFor(InferContactProviderKind(providerId), contact?.SourceAccountId)
            .Where(account => account.ProviderProfileId != GmailProvider.Descriptor.Id ||
                contact is not null && HasGmailContactPrincipalWitness(contact, account))
            .OrderBy(account => account.DisplayName)
            .ThenBy(account => account.EmailAddress)
            .Select(account => new ContactProviderWritebackAccountRouteViewModel(account))
            .ToArray();
        foreach (var account in accounts)
        {
            ContactProviderWritebackAccountOptions.Add(account);
        }

        ProjectContactMergeReloadProviderRoute(accounts.FirstOrDefault(account =>
            string.Equals(account.Account.AccountId, previouslySelectedAccountId, StringComparison.Ordinal)),
            mergeWitness);
        SeedContactProviderFolderOptionsForSelectedRoute();
    }

    private void SeedContactProviderFolderOptionsForSelectedRoute()
    {
        var route = BuildContactProviderWritebackRoute();
        ClearContactProviderFolderChoices();
        if (!route.CanWrite || route.Account is null)
        {
            return;
        }

        var account = route.Account;
        var option = account.ProviderProfileId == GmailProvider.Descriptor.Id
            ? ContactProviderFolderService.GmailDefaultOption()
            : ContactProviderFolderOptionForSelection(account.ContactFolderSelection);
        var viewModel = new ContactProviderFolderOptionViewModel(option);
        ContactProviderFolderOptions.Add(viewModel);
        SelectedContactProviderFolder = viewModel;
    }

    private ContactProviderFolderOptionViewModel? SelectContactProviderFolderOption(
        ProviderContactFolderSelection? selection)
    {
        if (ContactProviderFolderOptions.Count == 0)
        {
            return null;
        }

        return ContactProviderFolderOptions.FirstOrDefault(option => option.Matches(selection)) ??
            ContactProviderFolderOptions.FirstOrDefault(option =>
                string.Equals(option.Mode, ProviderContactFolderSelection.AllFoldersMode, StringComparison.Ordinal)) ??
            ContactProviderFolderOptions[0];
    }

    private static ContactProviderFolderOption ContactProviderFolderOptionForSelection(
        ProviderContactFolderSelection? selection)
    {
        if (selection?.IsSpecificFolder == true)
        {
            var label = string.IsNullOrWhiteSpace(selection.DisplayName)
                ? selection.FolderId!
                : selection.DisplayName!;
            return new ContactProviderFolderOption(
                ProviderContactFolderSelection.SpecificFolderMode,
                label,
                $"Saved Microsoft folder preference: {label}. Refresh folders to verify this named address book before an explicit read.",
                selection.FolderId,
                label);
        }

        return ContactProviderFolderService.GraphAllFoldersOption();
    }

    private static string GraphContactFolderLabel(ProviderContactFolderSelection? selection)
    {
        if (selection?.IsSpecificFolder != true)
        {
            return "All Graph contact folders";
        }

        return string.IsNullOrWhiteSpace(selection.DisplayName)
            ? selection.FolderId!
            : selection.DisplayName!;
    }

    private IReadOnlyList<StoredImapSmtpAccount> NativeContactWritebackAccountsFor(
        MailProviderKind providerKind, string? sourceAccountId)
    {
        if (string.IsNullOrWhiteSpace(sourceAccountId)) return [];
        var providerProfileId = providerKind switch
        {
            MailProviderKind.Gmail => GmailProvider.Descriptor.Id,
            MailProviderKind.MicrosoftGraph => GraphProvider.Descriptor.Id,
            _ => string.Empty
        };

        if (string.IsNullOrWhiteSpace(providerProfileId))
        {
            return [];
        }

        return contactWritebackAccounts
            .Where(account =>
                string.Equals(account.AccountId, sourceAccountId, StringComparison.Ordinal) &&
                account.ProviderProfileId == providerProfileId &&
                account.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer &&
                (providerKind != MailProviderKind.Gmail || account.SyncPolicy?.IsEnabled != false))
            .ToArray();
    }

    private static bool HasGmailContactPrincipalWitness(Contact contact, StoredImapSmtpAccount account) =>
        account.ProviderProfileId == GmailProvider.Descriptor.Id &&
        account.GooglePrincipal?.IsValid == true && account.AccountIncarnationId is not null &&
        !AccountConfigurationStore.IsConnectionVerificationHeld(account) &&
        contact.ProviderPrincipalWitness is { } witness && witness.IsValidFor(contact) &&
        witness.AccountId == account.AccountId &&
        witness.AccountIncarnationId == account.AccountIncarnationId &&
        witness.Issuer == account.GooglePrincipal.Issuer &&
        witness.Subject == account.GooglePrincipal.Subject;

    private static MailProviderKind InferContactProviderKind(string providerId) =>
        providerId.Trim().StartsWith("people/", StringComparison.OrdinalIgnoreCase)
            ? MailProviderKind.Gmail
            : MailProviderKind.MicrosoftGraph;

    private static string ProviderDisplayName(MailProviderKind providerKind) =>
        providerKind switch
        {
            MailProviderKind.Gmail => "Gmail",
            MailProviderKind.MicrosoftGraph => "Microsoft Graph",
            _ => "Provider"
        };

    private ContactViewModel? SelectContactAfterReload(string? selectedContactId, string? selectedContactEmail)
    {
        if (Contacts.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(selectedContactId))
        {
            var byId = Contacts.FirstOrDefault(contact =>
                string.Equals(contact.Id, selectedContactId, StringComparison.Ordinal));
            if (byId is not null)
            {
                return byId;
            }
        }

        if (!string.IsNullOrWhiteSpace(selectedContactEmail))
        {
            var byEmail = Contacts.FirstOrDefault(contact =>
                string.Equals(contact.PrimaryEmail, selectedContactEmail, StringComparison.OrdinalIgnoreCase));
            if (byEmail is not null)
            {
                return byEmail;
            }
        }

        return null;
    }

    private async Task RefreshContactMergeCandidatesAsync(
        CancellationToken cancellationToken, ContactMergeReloadInputWitness? mergeWitness = null,
        Func<bool>? readContinuation = null)
    {
        if (cancellationToken.IsCancellationRequested || readContinuation?.Invoke() == false) return;
        var generation = ++contactMergeScanGeneration;
        var companionRevision = contactCompanionViewRevision;
        var selectedCompanion = SelectedCompanionItem;
        var searchRevision = contactSearchRevision;
        var searchText = ContactSearchText;
        bool OwnsResult() =>
            readContinuation?.Invoke() != false &&
            contactMergeScanGeneration == generation &&
            contactCompanionViewRevision == companionRevision &&
            ReferenceEquals(SelectedCompanionItem, selectedCompanion) &&
            contactSearchRevision == searchRevision &&
            string.Equals(ContactSearchText, searchText, StringComparison.Ordinal);

        HoldContactMergeScan("Scanning all local contacts for duplicates. Merge choices are unavailable until the scan completes.",
            mergeWitness, OwnsResult);
        if (!OwnsResult()) return;
        try
        {
            var scan = await localStore.ReadCompleteContactScanAsync(
                ContactScanLimits.Default, cancellationToken);
            if (!OwnsResult()) return;
            cancellationToken.ThrowIfCancellationRequested();
            if (scan is null || scan.Status != ContactScanStatus.Complete || scan.Contacts is null)
            {
                HoldContactMergeScan(
                    "The complete local contact scan could not finish. Refresh Contacts to review duplicates; no empty result was assumed.",
                    continuation: OwnsResult);
                if (!OwnsResult()) return;
                _ = AddAuditOwned("TAPAL", "Contact duplicate scan held", scan?.Status.ToString() ?? "Unavailable", OwnsResult);
                return;
            }

            IReadOnlyList<ContactMergeResolution> savedResolutions;
            try
            {
                savedResolutions = await contactMergeResolutionStore.ListAsync(cancellationToken);
            }
            catch (Exception exception) when (IsPrivateDocumentFailure(exception))
            {
                if (!OwnsResult()) return;
                HoldContactMergeScan(
                    "Private duplicate-contact decisions are held until secure storage is restored. Duplicate review remains unavailable.",
                    continuation: OwnsResult);
                if (!OwnsResult()) return;
                _ = AddAuditOwned("TAPAL", "Contact merge decisions held", exception.GetType().Name, OwnsResult);
                return;
            }
            if (!OwnsResult()) return;
            cancellationToken.ThrowIfCancellationRequested();
            var candidates = BuildContactMergeCandidates(scan.Contacts, savedResolutions);
            if (!OwnsResult()) return;
            cancellationToken.ThrowIfCancellationRequested();

            contactMergeScanHeldForChanges = false;
            ContactMergeCandidates.Clear();
            if (!OwnsResult()) return;
            foreach (var candidate in candidates)
            {
                if (!OwnsResult()) return;
                ContactMergeCandidates.Add(candidate);
                if (!OwnsResult()) return;
            }
            ProjectContactMergeReloadCandidate(ContactMergeCandidates.FirstOrDefault(), mergeWitness);
            if (!OwnsResult()) return;
            ContactMergeStatus = HasContactMergeCandidates
                ? $"{CountPhrase(ContactMergeCandidates.Count, "duplicate group", "duplicate groups")} ready for review at the last completed scan."
                : "No duplicate contact groups were found at the last completed local scan. Refresh after contacts change.";
            if (!OwnsResult()) return;
            if (savedResolutions.Any(resolution =>
                    resolution.ProvenanceVersion != ContactMergeDecisionProvenance.CurrentVersion))
                ContactMergeStatus += " Older Keep Separate choices need review again before they hide suggestions.";
            if (!OwnsResult()) return;
            OnPropertyChanged(nameof(ContactMergeSummary));
            if (!OwnsResult()) return;
            OnPropertyChanged(nameof(ContactMergeAccessibilityLabel));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (OwnsResult())
                HoldContactMergeScan("The duplicate-contact scan was canceled. Refresh Contacts before reviewing a group.",
                    continuation: OwnsResult);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!OwnsResult()) return;
            HoldContactMergeScan(
                "The complete local contact scan could not be evaluated. Refresh Contacts before reviewing a group.",
                continuation: OwnsResult);
            if (!OwnsResult()) return;
            _ = AddAuditOwned("TAPAL", "Contact duplicate scan failed", exception.GetType().Name, OwnsResult);
        }
    }

    private void HoldContactMergeScan(string reason, ContactMergeReloadInputWitness? mergeWitness = null,
        Func<bool>? continuation = null)
    {
        if (continuation?.Invoke() == false) return;
        contactMergeScanHeldForChanges = true;
        RetireContactMergeReview();
        if (continuation?.Invoke() == false) return;
        ContactMergeCandidates.Clear();
        if (continuation?.Invoke() == false) return;
        ProjectContactMergeReloadCandidate(null, mergeWitness);
        if (continuation?.Invoke() == false) return;
        ContactMergeStatus = reason;
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactMergeSummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactMergeAccessibilityLabel));
    }

    private static IReadOnlyList<ContactMergeCandidateViewModel> BuildContactMergeCandidates(
        IReadOnlyList<Contact> contacts,
        IReadOnlyList<ContactMergeResolution>? savedResolutions = null)
    {
        var seenGroups = new HashSet<string>(StringComparer.Ordinal);
        var candidates = new List<ContactMergeCandidateViewModel>();
        var groups = contacts
            .SelectMany(contact => contact.EmailAddresses
                .Select(NormalizeContactEmail)
                .Where(email => email.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(email => new { Email = email, Contact = contact }))
            .GroupBy(item => item.Email, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Select(item => item.Contact.Id).Distinct(StringComparer.Ordinal).Count() > 1)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var duplicateContacts = group
                .Select(item => item.Contact)
                .GroupBy(contact => contact.Id, StringComparer.Ordinal)
                .Select(contactGroup => contactGroup.First())
                .OrderByDescending(contact => contact.EmailAddresses.Count)
                .ThenByDescending(contact => contact.DisplayName?.Length ?? 0)
                .ThenBy(contact => contact.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (duplicateContacts.Length < 2)
            {
                continue;
            }

            var groupKey = ContactMergeDecisionProvenance.CreateResolutionKey(duplicateContacts);
            if (groupKey.Length == 0)
            {
                throw new InvalidDataException("A duplicate contact group has no unambiguous identity.");
            }
            if (!seenGroups.Add(groupKey))
            {
                continue;
            }

            var primary = duplicateContacts[0];
            var mergedEmails = duplicateContacts
                .SelectMany(contact => contact.EmailAddresses)
                .Select(email => email.Trim())
                .Where(email => email.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(email => email, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var candidate = new ContactMergeCandidateViewModel(
                primary,
                duplicateContacts.Skip(1).ToArray(),
                mergedEmails);
            if (savedResolutions?.Any(resolution =>
                    ContactMergeDecisionProvenance.MatchesCurrent(resolution, candidate.AllContacts)) == true)
            {
                continue;
            }

            candidates.Add(candidate);
        }

        return candidates;
    }

    private static string NormalizeContactEmail(string? email) =>
        string.IsNullOrWhiteSpace(email)
            ? string.Empty
            : email.Trim().ToLowerInvariant();

    private static string? ChooseContactOrganization(ContactMergeCandidateViewModel candidate) =>
        BestContactText(
            new[] { candidate.SelectedSurvivorContact.Organization }
                .Concat(candidate.NonSurvivorContacts.Select(contact => contact.Organization)));

    private static string? MergeContactNotes(ContactMergeCandidateViewModel candidate)
    {
        var notes = new[] { candidate.SelectedSurvivorContact }
            .Concat(candidate.NonSurvivorContacts)
            .Select(contact => contact.Notes?.Trim())
            .Where(note => !string.IsNullOrWhiteSpace(note))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return notes.Length switch
        {
            0 => null,
            1 => notes[0],
            _ => string.Join(" | ", notes)
        };
    }

    private static string? BestContactText(IEnumerable<string?> values) =>
        values
            .Select(value => value?.Trim())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .OrderByDescending(value => value!.Length)
            .FirstOrDefault();

    private async Task RefreshRecipientSuggestionsAsync(CancellationToken cancellationToken,
        Func<bool>? readContinuation = null)
    {
        if (!initialized || readContinuation?.Invoke() == false)
        {
            return;
        }

        var refreshVersion = Interlocked.Increment(ref recipientSuggestionRefreshVersion);
        var composerStamp = composerPublicationSession.CaptureStamp();
        var recipientInput = Composer.To;
        bool OwnsSuggestions() =>
            readContinuation?.Invoke() != false &&
            refreshVersion == Interlocked.Read(ref recipientSuggestionRefreshVersion) &&
            composerPublicationSession.RecoveryId == composerStamp.RecoveryId &&
            composerPublicationSession.RecoveryEpoch == composerStamp.RecoveryEpoch &&
            string.Equals(Composer.To, recipientInput, StringComparison.Ordinal);
        if (!ComposerRecipientInputWithinLimits)
        {
            if (!OwnsSuggestions()) return;
            RecipientSuggestions.Clear();
            if (!OwnsSuggestions()) return;
            SelectedRecipientSuggestion = null;
            return;
        }
        var token = CurrentRecipientToken(recipientInput);
        var page = await localStore.ListContactsAsync(
            new ContactQuery(token, 8),
            new PageRequest(0, 8),
            cancellationToken);
        if (!OwnsSuggestions()) return;
        var suggestions = new List<ContactViewModel>();
        foreach (var contact in page.Items)
        {
            var card = contact.EmailAddresses.Count == 0
                ? null
                : await localStore.GetContactCardAsync(contact.EmailAddresses[0], cancellationToken);
            if (!OwnsSuggestions()) return;
            suggestions.Add(new ContactViewModel(
                contact, card, FindSenderPreference(contact), contactProviderPhotoService.IsCachedProviderPhotoUri));
        }

        if (!OwnsSuggestions())
        {
            return;
        }

        var selectedEmail = SelectedRecipientSuggestion?.PrimaryEmail;
        var orderedSuggestions = suggestions
            .OrderBy(item => RecipientSuggestionRank(item, token))
            .ThenBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.PrimaryEmail, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        RecipientSuggestions.Clear();
        if (!OwnsSuggestions()) return;
        foreach (var suggestion in orderedSuggestions)
        {
            RecipientSuggestions.Add(suggestion);
            if (!OwnsSuggestions()) return;
        }

        if (!OwnsSuggestions()) return;
        SelectedRecipientSuggestion =
            orderedSuggestions.FirstOrDefault(item =>
                string.Equals(item.PrimaryEmail, selectedEmail, StringComparison.OrdinalIgnoreCase) &&
                IsRecipientSuggestionMatch(item, token)) ??
            RecipientSuggestions.FirstOrDefault();
    }
}
