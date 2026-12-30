using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Sync;

namespace Tapal.App.Services;

public sealed partial class AccountConfigurationStore : IRetainedMailFutureRoutingObservationIssuer, IGmailSelectedReplayAdmission, IGmailCategoryCurrentIssuer
{
    public Task RequireSelectedCurrentAsync(
        GmailAccountSettings settings,
        ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RequireSelectedCurrentAsyncProfileDocumentCore1(settings, owner, cancellationToken), cancellationToken);

    private async Task RequireSelectedCurrentAsyncProfileDocumentCore1(
        GmailAccountSettings settings,
        ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(owner);
        if (!QueueReferenceText(settings.CredentialSecretName) ||
            !CanonicalQueueGeneration(settings.WriterGeneration))
            throw new InvalidOperationException("The selected Gmail replay connection is unavailable.");

        owner.RequireOwner(Writer, settings.AccountId);
        var expected = GmailSyncService.CreateOfflineQueueCreationIdentity(settings);
        var current = await CaptureCurrentUnderOwnerAsync(
            settings.AccountId, owner, cancellationToken,
            settings.CredentialSecretName, settings.WriterGeneration);
        if (current != expected)
            throw new InvalidOperationException("The selected Gmail replay account is no longer current.");
    }

    public Task RequireSameCurrentGmailCategoryAsync(
        QueueCreationIdentity expected, string selectedSecretName,
        string selectedWriterGeneration, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RequireSameCurrentGmailCategoryAsyncProfileDocumentCore2(expected, selectedSecretName, selectedWriterGeneration, owner, cancellationToken), cancellationToken);

    private async Task RequireSameCurrentGmailCategoryAsyncProfileDocumentCore2(
        QueueCreationIdentity expected, string selectedSecretName,
        string selectedWriterGeneration, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(owner);
        if (expected.ProviderKind != MailProviderKind.Gmail ||
            !QueueReferenceText(selectedSecretName) ||
            !CanonicalQueueGeneration(selectedWriterGeneration))
            throw new InvalidOperationException("The selected Gmail category connection is unavailable.");
        owner.RequireRetainedOperation(Writer, expected.AccountId);
        var current = await CaptureCurrentUnderOwnerAsync(expected.AccountId, owner,
            cancellationToken, selectedSecretName, selectedWriterGeneration);
        if (current != expected)
            throw new InvalidOperationException("The selected Gmail category account is no longer current.");
    }

    public Task<QueueCreationIdentity> CaptureCurrentAsync(
        string accountId, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => CaptureCurrentAsyncProfileDocumentCore3(accountId, cancellationToken), cancellationToken);

    private async Task<QueueCreationIdentity> CaptureCurrentAsyncProfileDocumentCore3(
        string accountId, CancellationToken cancellationToken)
    {
        if (!QueueReferenceText(accountId))
            throw new InvalidOperationException("Current queue account admission is unavailable.");
        await using var owner = await AcquireAccountSyncLeaseAsync(accountId, cancellationToken);
        using var operation = owner.RetainOperation(Writer, accountId);
        return await CaptureCurrentUnderOwnerAsync(accountId, owner, cancellationToken);
    }

    private async Task<QueueCreationIdentity> CaptureCurrentUnderOwnerAsync(
        string accountId, ProviderAccountWriterLease owner, CancellationToken cancellationToken,
        string? selectedSecretName = null, string? selectedWriterGeneration = null)
    {
        var localStore = writerStore;
        if (!QueueReferenceText(accountId) || localStore is not IAccountRemovalSqlIntentStore removalIntents ||
            localStore is not IRestoredAccountReservationStore restoredReservations)
            throw new InvalidOperationException("Current queue account admission is unavailable.");
        owner.RequireOwner(Writer, accountId);
        if (await removalIntents.ObserveAccountRemovalSqlIntentAsync(accountId, cancellationToken) is not null ||
            await restoredReservations.ObserveRestoredAccountReservationAsync(accountId, cancellationToken) is not null)
            throw new InvalidOperationException("The queued account is held by a removal or restored-account reservation.");

        var configured = (await ListAsync(cancellationToken))
            .Where(account => string.Equals(account.AccountId, accountId, StringComparison.Ordinal))
            .Take(2).ToArray();
        if (configured.Length != 1 ||
            IsConnectionVerificationHeld(configured[0]) ||
            configured[0].SyncPolicy?.IsEnabled == false ||
            !QueueReferenceText(configured[0].EmailAddress) ||
            string.IsNullOrWhiteSpace(configured[0].SecretName) ||
            !CanonicalQueueGeneration(configured[0].AccountIncarnationId))
            throw new InvalidOperationException("The configured queued account is unavailable or unverified.");
        var current = configured[0];
        // The typed queue claim intentionally omits a credential locator. Keep
        // this selected-connection witness ephemeral under the same writer.
        if (selectedSecretName is not null &&
            !string.Equals(current.SecretName, selectedSecretName, StringComparison.Ordinal))
            throw new InvalidOperationException("The selected queue credential is no longer current.");
        if (selectedWriterGeneration is not null &&
            !string.Equals(current.WriterGeneration, selectedWriterGeneration, StringComparison.Ordinal))
            throw new InvalidOperationException("The selected queue connection generation is no longer current.");

        var local = (await localStore.ListAccountsAsync(cancellationToken))
            .Where(account => string.Equals(account.Id, accountId, StringComparison.Ordinal))
            .Take(2).ToArray();
        if (local.Length != 1 || !local[0].IsEnabled ||
            !string.Equals(local[0].AccountIncarnationId, current.AccountIncarnationId, StringComparison.Ordinal) ||
            !string.Equals(local[0].PrimaryAddress, current.EmailAddress, StringComparison.Ordinal))
            throw new InvalidOperationException("The queued account is not the current enabled local lifetime.");

        QueueCreationIdentity identity;
        if (current.ProviderProfileId == GmailProvider.Descriptor.Id)
        {
            if (current.AuthenticationKind != MailAuthenticationKind.OAuth2Bearer ||
                local[0].ProviderKind != MailProviderKind.Gmail)
                throw new InvalidOperationException("The Gmail queued account is not provider-backed.");
            var settings = new GmailAccountSettings(current.AccountId, current.DisplayName,
                current.EmailAddress, current.SecretName)
            {
                AccountIncarnationId = current.AccountIncarnationId,
                GooglePrincipal = current.GooglePrincipal,
                WriterGeneration = current.WriterGeneration
            };
            identity = GmailSyncService.CreateOfflineQueueCreationIdentity(settings);
        }
        else if (current.ProviderProfileId == GraphProvider.Descriptor.Id)
        {
            if (current.AuthenticationKind != MailAuthenticationKind.OAuth2Bearer ||
                local[0].ProviderKind != MailProviderKind.MicrosoftGraph)
                throw new InvalidOperationException("The Microsoft queued account is not provider-backed.");
            var settings = new GraphAccountSettings(current.AccountId, current.DisplayName,
                current.EmailAddress, current.SecretName)
            {
                AccountIncarnationId = current.AccountIncarnationId,
                MicrosoftPrincipal = current.MicrosoftPrincipal,
                WriterGeneration = current.WriterGeneration
            };
            identity = GraphMailSyncService.CreateOfflineQueueCreationIdentity(settings);
        }
        else
        {
            if (local[0].ProviderKind != MailProviderKind.ImapSmtp)
                throw new InvalidOperationException("The IMAP queued account is not provider-backed.");
            var settings = ToSettings(current);
            await AdmitAsync(settings, owner, cancellationToken);
            identity = ImapSmtpSyncService.CreateOfflineQueueCreationIdentity(settings);
        }

        if (identity.AccountId != accountId ||
            identity.AccountIncarnationId != current.AccountIncarnationId ||
            identity.PrimaryAddress != current.EmailAddress ||
            identity.ProviderKind != local[0].ProviderKind)
            throw new InvalidOperationException("The provider queue witness does not match the current account.");
        return identity;
    }

    public Task RequireSameCurrentAsync(
        QueueCreationIdentity expected, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RequireSameCurrentAsyncProfileDocumentCore4(expected, cancellationToken), cancellationToken);

    private async Task RequireSameCurrentAsyncProfileDocumentCore4(
        QueueCreationIdentity expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var current = await CaptureCurrentAsync(expected.AccountId, cancellationToken);
        if (current != expected)
            throw new InvalidOperationException("The retained queue identity is no longer the selected account lifetime.");
    }

    public Task<IQueueCreationIdentitySelection> CaptureCurrentSelectionAsync(
        string accountId, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => CaptureCurrentSelectionAsyncProfileDocumentCore5(accountId, cancellationToken), cancellationToken);

    private async Task<IQueueCreationIdentitySelection> CaptureCurrentSelectionAsyncProfileDocumentCore5(
        string accountId, CancellationToken cancellationToken)
    {
        if (!QueueReferenceText(accountId))
            throw new InvalidOperationException("Current queue account admission is unavailable.");
        await using var owner = await AcquireAccountSyncLeaseAsync(accountId, cancellationToken);
        using var operation = owner.RetainOperation(Writer, accountId);
        var selected = (await ListAsync(cancellationToken))
            .Where(account => string.Equals(account.AccountId, accountId, StringComparison.Ordinal))
            .Take(2).ToArray();
        if (selected.Length != 1 || !QueueReferenceText(selected[0].SecretName) ||
            !CanonicalQueueGeneration(selected[0].WriterGeneration))
            throw new InvalidOperationException("The selected queue connection is unavailable.");
        var current = await CaptureCurrentUnderOwnerAsync(accountId, owner, cancellationToken,
            selected[0].SecretName, selected[0].WriterGeneration);
        return new CurrentQueueSelection(this, current, selected[0].SecretName,
            selected[0].WriterGeneration!);
    }

    public Task<IQueueCreationIdentityAdmission> AcquireSameSelectedAdmissionAsync(
        IQueueCreationIdentitySelection selection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection is not CurrentQueueSelection selected ||
            !ReferenceEquals(selected.Issuer, this))
            throw new InvalidOperationException("The queue selection belongs to another issuer.");
        // Reacquire the writer and revalidate both hidden connection selectors.
        // Neither UI nor MCP can mint or change this private selection object.
        return AcquireSameCurrentAdmissionAsync(selected.Identity, selected.SecretName,
            selected.WriterGeneration, cancellationToken);
    }

    public async Task<IQueueCreationIdentityAdmission> AcquireSameCurrentAdmissionAsync(
        QueueCreationIdentity expected, string selectedSecretName,
        string? selectedWriterGeneration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (!QueueReferenceText(expected.AccountId) || !QueueReferenceText(selectedSecretName) ||
            !CanonicalQueueGeneration(selectedWriterGeneration))
            throw new InvalidOperationException("Current queue account admission is unavailable.");
        var owner = await AcquireAccountSyncLeaseAsync(expected.AccountId, cancellationToken);
        try
        {
            QueueCreationIdentity current;
            var operation = owner.RetainOperation(Writer, expected.AccountId);
            Exception? operationFailure = null;
            try
            {
                current = await CaptureCurrentUnderOwnerAsync(expected.AccountId, owner, cancellationToken,
                    selectedSecretName, selectedWriterGeneration);
                if (current != expected)
                    throw new InvalidOperationException(
                        "The retained queue identity is no longer the selected account lifetime.");
            }
            catch (Exception bodyFailure)
            {
                operationFailure = bodyFailure;
                throw;
            }
            finally
            {
                try { operation.Dispose(); }
                catch (Exception retirementFailure)
                {
                    if (operationFailure is null || ReferenceEquals(operationFailure, retirementFailure)) throw;
                    throw new AggregateException(operationFailure, retirementFailure);
                }
            }
            // The account writer remains owned. A configuration change cannot
            // interleave before the store retains its operation through commit.
            return new CurrentQueueAdmission(this, owner, current, selectedSecretName, selectedWriterGeneration!);
        }
        catch (Exception bodyFailure)
        {
            try { await owner.DisposeAsync(); }
            catch (Exception retirementFailure)
            {
                if (ReferenceEquals(bodyFailure, retirementFailure)) throw;
                throw new AggregateException(bodyFailure, retirementFailure);
            }
            throw;
        }
    }

    IDisposable IRetainedQueueCreationIdentityIssuer.RetainOperation(
        IQueueCreationIdentityAdmission admission, string accountId)
    {
        if (admission is not CurrentQueueAdmission current)
            throw new InvalidOperationException("The queue admission belongs to another issuer.");
        return current.RetainOperation(this, Writer, accountId);
    }

    public Task<IDraftPublicationCreationSelection> CaptureNewDraftSelectionAsync(
        string accountId, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => CaptureNewDraftSelectionAsyncProfileDocumentCore6(accountId, cancellationToken), cancellationToken);

    private async Task<IDraftPublicationCreationSelection> CaptureNewDraftSelectionAsyncProfileDocumentCore6(
        string accountId, CancellationToken cancellationToken)
    {
        var selected = await CaptureCurrentSelectionAsync(accountId, cancellationToken);
        if (selected is not CurrentQueueSelection current || !ReferenceEquals(current.Issuer, this))
            throw new InvalidOperationException("The original draft selection is unavailable.");
        // The caller cannot choose or replay these IDs when minting a new
        // selection. They are captured into the encrypted marker before write.
        return new CurrentDraftSelection(this, current,
            $"draft-{Guid.NewGuid():N}", $"draft-{Guid.NewGuid():N}");
    }

    public async Task<IDraftPublicationCreationAdmission> AcquireSameDraftAdmissionAsync(
        IDraftPublicationCreationSelection selection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection is not CurrentDraftSelection selected || !ReferenceEquals(selected.Issuer, this))
            throw new InvalidOperationException("The original draft selection belongs to another issuer.");
        var admitted = await AcquireSameSelectedAdmissionAsync(selected.Selected, cancellationToken);
        if (admitted is CurrentQueueAdmission current)
            return new CurrentDraftAdmission(this, current, selected.OperationId, selected.MessageId);
        await admitted.DisposeAsync();
        throw new InvalidOperationException("The original draft writer is unavailable.");
    }

    IDisposable IRetainedQueueCreationIdentityIssuer.RetainDraftOperation(
        IDraftPublicationCreationAdmission admission, string accountId,
        string operationId, string messageId)
    {
        if (admission is not CurrentDraftAdmission current)
            throw new InvalidOperationException("The draft admission belongs to another issuer.");
        return current.RetainOperation(this, Writer, accountId, operationId, messageId);
    }

    private sealed class CurrentDraftSelection(
        AccountConfigurationStore issuer, CurrentQueueSelection selected,
        string operationId, string messageId) : IDraftPublicationCreationSelection
    {
        internal AccountConfigurationStore Issuer { get; } = issuer;
        internal CurrentQueueSelection Selected { get; } = selected;
        public QueueCreationIdentity Identity => Selected.Identity;
        public string OperationId { get; } = operationId;
        public string MessageId { get; } = messageId;
    }

    private sealed class CurrentDraftAdmission(
        AccountConfigurationStore issuer, CurrentQueueAdmission current,
        string operationId, string messageId) : IDraftPublicationCreationAdmission
    {
        public QueueCreationIdentity Identity => current.Identity;
        public string OperationId { get; } = operationId;
        public string MessageId { get; } = messageId;

        internal IDisposable RetainOperation(AccountConfigurationStore expectedIssuer,
            ProviderAccountWriter expectedWriter, string accountId,
            string expectedOperationId, string expectedMessageId)
        {
            if (!ReferenceEquals(issuer, expectedIssuer) ||
                !string.Equals(OperationId, expectedOperationId, StringComparison.Ordinal) ||
                !string.Equals(MessageId, expectedMessageId, StringComparison.Ordinal))
                throw new InvalidOperationException("The draft admission does not own the original operation IDs.");
            return current.RetainOperation(expectedIssuer, expectedWriter, accountId);
        }

        public ValueTask DisposeAsync() => current.DisposeAsync();
    }

    private sealed class CurrentQueueSelection(
        AccountConfigurationStore issuer, QueueCreationIdentity identity,
        string secretName, string writerGeneration) : IQueueCreationIdentitySelection
    {
        public AccountConfigurationStore Issuer { get; } = issuer;
        public QueueCreationIdentity Identity { get; } = identity;
        public string SecretName { get; } = secretName;
        public string WriterGeneration { get; } = writerGeneration;
    }

    private sealed class CurrentQueueAdmission(
        AccountConfigurationStore issuer, ProviderAccountWriterLease owner,
        QueueCreationIdentity identity, string selectedSecretName, string selectedWriterGeneration) : IQueueCreationIdentityAdmission
    {
        public QueueCreationIdentity Identity { get; } = identity;
        internal ProviderAccountWriterLease Owner => owner;
        internal string SelectedSecretName => selectedSecretName;
        internal string SelectedWriterGeneration => selectedWriterGeneration;

        internal IDisposable RetainOperation(AccountConfigurationStore expectedIssuer,
            ProviderAccountWriter expectedWriter, string accountId)
        {
            if (!ReferenceEquals(issuer, expectedIssuer) || Identity.AccountId != accountId)
                throw new InvalidOperationException("The queue admission belongs to another account or issuer.");
            return owner.RetainOperation(expectedWriter, accountId);
        }

        public ValueTask DisposeAsync() => owner.DisposeAsync();
    }

    Task<T> IRetainedMailFutureRoutingObservationIssuer.ObserveFutureRoutingUnderAdmissionAsync<T>(
        IQueueCreationIdentityAdmission admission, MailFutureListRoutingScope scope, MailFutureRoutingPageWindow? window,
        Func<IRetainedMailFutureRoutingObservation, CancellationToken, Task<T>> consume, CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunAsync(this,
            () => ObserveFutureRoutingUnderAdmissionCoreAsync(admission,scope,window,consume,token),token);

    private async Task<T> ObserveFutureRoutingUnderAdmissionCoreAsync<T>(IQueueCreationIdentityAdmission admission,
        MailFutureListRoutingScope scope, MailFutureRoutingPageWindow? window,
        Func<IRetainedMailFutureRoutingObservation,CancellationToken,Task<T>> consume,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(consume);
        if(admission is not CurrentQueueAdmission current || !MailFutureRoutingLedgerStorageFormat.IsSupportedScope(scope) ||
            current.Identity.AccountId!=scope.AccountId || current.Identity.AccountIncarnationId!=scope.AccountIncarnationId ||
            current.Identity.ProviderKind!=MailProviderKind.ImapSmtp || writerStore is null || futureRoutingProvider is null)
            throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.SourceChanged);
        // Purpose declarations prebound the new provider/model/snapshot/async overlap.
        // Original account-document/native readers keep their own owners and bounds;
        // no reservation, refund or hard heap/native guarantee is inferred here.
        IDisposable? retained=null; Exception? first=null; T result=default!; CurrentFutureRoutingObservation? observed=null;
        try
        {
            token.ThrowIfCancellationRequested(); retained=current.RetainOperation(this,Writer,scope.AccountId);
            var before=await CaptureCurrentUnderOwnerAsync(scope.AccountId,current.Owner,token,
                current.SelectedSecretName,current.SelectedWriterGeneration).ConfigureAwait(false);
            if(before!=current.Identity) throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.SourceChanged);
            var selected=(await ListAsync(token).ConfigureAwait(false)).Where(item => item.AccountId==scope.AccountId).Take(2).ToArray();
            if(selected.Length!=1 || selected[0].SecretName!=current.SelectedSecretName ||
                selected[0].WriterGeneration!=current.SelectedWriterGeneration ||
                selected[0].AccountIncarnationId!=scope.AccountIncarnationId)
                throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.SourceChanged);
            var settings=ToSettings(selected[0]);
            // Resolve only here, after both the account store and provider singleton exist.
            var provider=futureRoutingProvider();
            Task<MailFutureRoutingProviderObservation> actualProvider=provider.ObserveFutureRoutingWithRetainedWriterAsync(
                settings,scope,window,current.Owner,writerStore,this,token);
            var providerData=await actualProvider.ConfigureAwait(false);
            var after=await CaptureCurrentUnderOwnerAsync(scope.AccountId,current.Owner,token,
                current.SelectedSecretName,current.SelectedWriterGeneration).ConfigureAwait(false);
            if(after!=current.Identity) throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.SourceChanged);
            token.ThrowIfCancellationRequested();
            observed=new(this,current,scope,window,providerData,actualProvider);
            // Actual provider Task/connection retirement is finished BEFORE Data's transaction.
            // This SAME returned callback Task is retained and awaited without cancellation detachment.
            var actualData=consume(observed,token) ?? throw new InvalidOperationException("The original future Data operation returned no Task.");
            result=await actualData.ConfigureAwait(false);
        }
        catch(Exception error) { first=error; }
        finally
        {
            if(observed is not null) observed.Active=false;
            if(retained is not null) try { retained.Dispose(); }
            catch(Exception cleanup)
            {
                if(first is null && result is MailFutureRoutingMutationResult known &&
                    known.Disposition is MailFutureRoutingMutationDisposition.PreparedAcknowledged or
                        MailFutureRoutingMutationDisposition.PageAcknowledged or MailFutureRoutingMutationDisposition.TerminalWorkAcknowledged or
                        MailFutureRoutingMutationDisposition.ActivationAcknowledged or MailFutureRoutingMutationDisposition.RevocationAcknowledged or
                        MailFutureRoutingMutationDisposition.HoldAcknowledged)
                    first=new MailFutureRoutingAcknowledgedCleanupException(known,[cleanup]);
                else first=first is null ? cleanup : new AggregateException(first,cleanup);
            }
        }
        if(first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        return result;
    }

    void IRetainedMailFutureRoutingObservationIssuer.RequireOriginalFutureRoutingObservation(
        IQueueCreationIdentityAdmission admission,IRetainedMailFutureRoutingObservation observation,
        object actualMailStore,MailFutureListRoutingScope scope)
    {
        if(observation is not CurrentFutureRoutingObservation original || !ReferenceEquals(original.Issuer,this) ||
            !ReferenceEquals(original.Admission,admission) || !ReferenceEquals(original.Scope,scope) ||
            !ReferenceEquals(writerStore,actualMailStore) || !original.Active ||
            !original.ActualProvider.IsCompletedSuccessfully || !ReferenceEquals(original.ActualProvider.Result,original.Provider))
            throw new InvalidOperationException("The original future observation is absent, retired, consumed or belongs to another owner.");
        original.Admission.Owner.RequireRetainedOperation(Writer,scope.AccountId);
        if(Interlocked.CompareExchange(ref original.Consumed,1,0)!=0)
            throw new InvalidOperationException("The original future observation has already been consumed.");
    }

    private sealed class CurrentFutureRoutingObservation(AccountConfigurationStore issuer,CurrentQueueAdmission admission,
        MailFutureListRoutingScope scope,MailFutureRoutingPageWindow? window,MailFutureRoutingProviderObservation provider,
        Task<MailFutureRoutingProviderObservation> actualProvider) : IRetainedMailFutureRoutingObservation
    {
        internal AccountConfigurationStore Issuer { get; }=issuer;
        internal CurrentQueueAdmission Admission { get; }=admission;
        internal Task<MailFutureRoutingProviderObservation> ActualProvider { get; }=actualProvider;
        internal bool Active=true;
        internal int Consumed;
        public MailFutureListRoutingScope Scope { get; }=scope;
        public QueueCreationIdentity Identity => Admission.Identity;
        public MailFutureRoutingPageWindow? RequestedWindow { get; }=window;
        public MailFutureRoutingProviderObservation Provider { get; }=provider;
        public override string ToString() => "Original future-routing observation; private details omitted.";
    }

    private static bool CanonicalQueueGeneration(string? value) =>
        Guid.TryParseExact(value, "N", out var parsed) && parsed != Guid.Empty &&
        string.Equals(value, parsed.ToString("N"), StringComparison.Ordinal);

    private static bool QueueReferenceText(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 4096 &&
        value.IndexOf('\0') < 0 && Encoding.UTF8.GetByteCount(value) <= 16384;
    internal Task<ProviderOperationReplaySummary> ReplayFutureOriginalUnderAdmissionAsync(IQueueCreationIdentityAdmission admission,
        IRetainedMailRuleDocumentAdmission document,string executionId,CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunAsync(this,()=>ReplayFutureOriginalUnderAdmissionCoreAsync(admission,document,executionId,token),token);

    private async Task<ProviderOperationReplaySummary> ReplayFutureOriginalUnderAdmissionCoreAsync(IQueueCreationIdentityAdmission admission,
        IRetainedMailRuleDocumentAdmission document,string executionId,CancellationToken token)
    {
        if(admission is not CurrentQueueAdmission current || current.Identity.ProviderKind!=MailProviderKind.ImapSmtp ||
            writerStore is null || futureRoutingProvider is null || !MailFutureRoutingLedgerStorageFormat.Identity(executionId))
            throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.SourceChanged);
        IDisposable? retained=null;Exception? first=null;ProviderOperationReplaySummary? result=null;
        try
        {
            retained=current.RetainOperation(this,Writer,current.Identity.AccountId);
            var before=await CaptureCurrentUnderOwnerAsync(current.Identity.AccountId,current.Owner,token,
                current.SelectedSecretName,current.SelectedWriterGeneration).ConfigureAwait(false);
            if(before!=current.Identity)throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.SourceChanged);
            var rows=(await ListAsync(token).ConfigureAwait(false)).Where(item=>item.AccountId==current.Identity.AccountId).Take(2).ToArray();
            if(rows.Length!=1 || rows[0].SecretName!=current.SelectedSecretName || rows[0].WriterGeneration!=current.SelectedWriterGeneration ||
                rows[0].AccountIncarnationId!=current.Identity.AccountIncarnationId)throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.SourceChanged);
            var provider=futureRoutingProvider();
            var actual=provider.ReplayFutureOriginalWithRetainedWriterAsync(ToSettings(rows[0]),current.Owner,writerStore,this,
                current,document,executionId,token);
            result=await actual.ConfigureAwait(false); // Entire original claim/provider/terminal/physical settlement.
        }
        catch(Exception error){first=error;}
        finally{try{retained?.Dispose();}catch(Exception error){first=first is null?error:new AggregateException(first,error);}}
        if(first is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        return result??throw new InvalidOperationException("The original exact future replay returned no result.");
    }

    // File owner is already held by the original Cleaning publisher. This
    // bounded phase borrows the SAME account writer, then calls only its
    // configured Data snapshot/write. It retires before any per-row command
    // reacquires its genuine provider admission; local accounts need no fake
    // provider secret or queue selection.
    internal Task RunOriginalCleaningAccountPhaseAsync(IOriginalMailingListFrozenCohortStore actualStore,
        OriginalMailingListCleaningScope scope,Func<CancellationToken,Task> dataPhase,CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunAsync(this,async ()=>
        {
            if(!ReferenceEquals(actualStore,writerStore) || !QueueReferenceText(scope.AccountId) ||
                !CanonicalQueueGeneration(scope.ExpectedAccountIncarnationId) ||
                !CanonicalQueueGeneration(scope.ExpectedLocalAccountGeneration))
                throw new InvalidOperationException("The same original Cleaning account/store is required.");
            await using var owner=await AcquireAccountSyncLeaseAsync(scope.AccountId,token);
            using var operation=owner.RetainOperation(Writer,scope.AccountId);
            await dataPhase(token);
        },token);

}
