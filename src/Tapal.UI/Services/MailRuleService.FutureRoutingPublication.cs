// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public enum MailFutureRoutingReviewDisposition { Complete,Unavailable,SourceChanged,ProofUnavailable,RulesCapacityHeld,RulesNeedReview }
/// <summary>Issuer-owned immutable file REVIEW, including absence/legacy. It carries no account or publication authority.</summary>
public sealed class MailFutureRoutingFileSnapshot
{
    internal MailFutureRoutingFileSnapshot(MailRuleService issuer,MailRuleDocument? document,string? fingerprint)
    { Issuer=issuer;Document=document;Fingerprint=fingerprint; }
    internal MailRuleService Issuer { get; }
    internal MailRuleDocument? Document { get; }
    public bool Exists=>Document is not null;
    public int? SchemaVersion=>Document?.SchemaVersion;
    public string? Generation=>Document?.Generation;
    public string? Fingerprint { get; }
    public IReadOnlyList<MailRuleDefinition> Rules=>Document?.Rules??Array.Empty<MailRuleDefinition>();
    public override string ToString()=>"Future-routing file review; private details omitted.";
}
/// <summary>Issuer-owned user REVIEW, possibly absent/legacy file. It is never the later ledger preparation BASE.</summary>
public sealed class MailFutureRoutingReviewSnapshot
{
    internal MailFutureRoutingReviewSnapshot(MailRuleService issuer,MailFutureRoutingFileSnapshot file,
        MailRuleDefinition proposed,MailFutureRoutingPreparationObservation preparation,IQueueCreationIdentitySelection selection)
    { Issuer=issuer;File=file;ProposedRule=proposed;Preparation=preparation;Selection=selection; }
    internal MailRuleService Issuer { get; }
    internal MailRuleDocument? ObservedDocument=>File.Document;
    internal IQueueCreationIdentitySelection Selection { get; }
    public MailFutureRoutingFileSnapshot File { get; }
    public bool FileExisted=>File.Exists;
    public int? FileSchemaVersion=>File.SchemaVersion;
    public string? FileGeneration=>File.Generation;
    public string? FileFingerprint=>File.Fingerprint;
    public MailRuleDefinition ProposedRule { get; }
    public MailFutureRoutingPreparationObservation Preparation { get; }
    public override string ToString()=>"Future-routing user review; private file/source details omitted.";
}
public sealed record MailFutureRoutingReviewResult(MailFutureRoutingReviewDisposition Disposition,
    MailFutureRoutingReviewSnapshot? Review,int? ObservedRules=null,int? MaximumRules=null,int? AdditionalRulesNeeded=null)
{
    public MailFutureRoutingExistingActiveReview? ExistingActiveReview { get; init; }
    public override string ToString()=>"Future-routing review result; no activation grant.";
}

/// <summary>Issuer-owned review of one actual already-published policy. Its
/// saved activation is historical DATA until a fresh original-owner check.</summary>
public sealed class MailFutureRoutingExistingActiveReview
{
    internal MailFutureRoutingExistingActiveReview(MailRuleService issuer, MailFutureRoutingFileSnapshot file,
        MailRuleDefinition definition, SelectedOriginalMessageSource source, IQueueCreationIdentitySelection selectedAccount,
        MailFutureRoutingActivation activation, string databaseEpoch)
    { Issuer=issuer;File=file;Definition=definition;Source=source;SelectedAccount=selectedAccount;
      Activation=activation;DatabaseEpoch=databaseEpoch; }
    internal MailRuleService Issuer { get; }
    public MailFutureRoutingFileSnapshot File { get; }
    public MailRuleDefinition Definition { get; }
    public SelectedOriginalMessageSource Source { get; }
    public IQueueCreationIdentitySelection SelectedAccount { get; }
    public MailFutureRoutingActivation Activation { get; }
    public string ActivationId=>Activation.Id;
    public long ExpectedRevision=>Activation.Revision;
    public string RuleId=>Activation.RuleId;
    public string RuleFingerprint=>Activation.RuleFingerprint;
    public string DatabaseEpoch { get; }
    public MailFutureListRoutingScope Scope=>Activation.Scope;
    public bool StopProcessing=>Definition.StopProcessing;
    public override string ToString()=>"Existing future-routing review; private identities omitted.";
}
public enum MailFutureRoutingExistingActiveRevalidationDisposition { CurrentActiveVerified,Unavailable }
/// <summary>Actual returned verification DATA, not a new file Save or activation
/// ACK. Only the original joined service Task may establish this observation.</summary>
public sealed record MailFutureRoutingExistingActiveRevalidationResult(
    MailFutureRoutingExistingActiveRevalidationDisposition Disposition, MailFutureRoutingLifecycleResult Lifecycle)
{
    public bool CurrentActiveVerified=>Disposition==MailFutureRoutingExistingActiveRevalidationDisposition.CurrentActiveVerified;
}
public enum MailFutureRoutingFileKnowledge
{ NotEntered,Unchanged,BaseInitializedKnown,EnabledDefinitionKnown,DisabledDefinitionKnown,PublicationUnconfirmed }
public enum MailFutureRoutingLifecycleDisposition
{ ActiveAcknowledged,RevokedAcknowledged,PreparedHeld,DefinitionChanged,SourceChanged,Conflict,CapacityHeld,
  PublicationUnconfirmed,SqlCommitUnconfirmed,ObservedOnly,ImportedInert,Revoked,Unavailable }
/// <summary>Per-operation file/ledger facts. This does not start or certify a worker, native action or automatic moving.</summary>
public sealed record MailFutureRoutingLifecycleResult(MailFutureRoutingLifecycleDisposition Disposition,
    MailFutureRoutingFileKnowledge FileKnowledge,bool BaseInitializationKnown,MailFutureRoutingMutationResult? Ledger)
{
    public int? ObservedRules { get; init; }
    public int? AdditionalRulesNeeded { get; init; }
    public int? MaximumRules { get; init; }
    /// <summary>Actual original Save invocation entered; never a physical-write or successful-publication assertion.</summary>
    public bool InitialFileWriteEntered { get; init; }
    public bool PublicationWriteEntered { get; init; }
    public override string ToString()=>"Future-routing lifecycle result; no worker/effect acknowledgement.";
}
/// <summary>Preserves exact FIRST plus known inner outcome and separately observed cleanup; never a clean-retirement assertion.</summary>
public sealed class MailFutureRoutingLifecycleException(MailFutureRoutingLifecycleResult partial,Exception first,
    IReadOnlyList<Exception> cleanupFailures,Exception? producerFailure,bool managedRetirementReturned,bool managedWriterRetirementConfirmed)
    : IOException("The original future lifecycle needs attention; inspect its retained outcome before retrying.",first)
{
    public MailFutureRoutingLifecycleResult PartialResult { get; }=partial;
    public Exception FirstFailure { get; }=first;
    public Exception? ProducerFailure { get; }=producerFailure;
    public IReadOnlyList<Exception> CleanupFailures { get; }=cleanupFailures;
    public bool ManagedRetirementReturned { get; }=managedRetirementReturned;
    public bool ManagedWriterRetirementConfirmed { get; }=managedWriterRetirementConfirmed;
}

public sealed partial class MailRuleService : IRetainedMailFutureRulePublicationIssuer
{
    private readonly Func<IMailFutureRoutingLedgerStore>? futureRoutingStoreFactory;
    private readonly Func<IRetainedMailFutureRoutingObservationIssuer>? futureRoutingAccountIssuerFactory;

    public Task<MailFutureRoutingLifecycleResult> PublishFutureRoutingDefinitionAsync(
        MailFutureRoutingReviewSnapshot review,string activationId,CancellationToken token) =>
        RunFutureRoutingPublicationAsync(review,activationId,null,token);
    public Task<MailFutureRoutingLifecycleResult> RecoverFutureRoutingPublicationAsync(
        MailFutureRoutingReviewSnapshot review,string activationId,long expectedRevision,CancellationToken token) =>
        RunFutureRoutingPublicationAsync(review,activationId,expectedRevision,token);
    public Task<MailFutureRoutingLifecycleResult> DisableFutureRoutingDefinitionAsync(
        MailFutureRoutingFileSnapshot file,string activationId,long expectedRevision,CancellationToken token) =>
        RunFutureRoutingStopOrReconcileAsync(file,activationId,expectedRevision,null,true,token);
    public Task<MailFutureRoutingLifecycleResult> ReconcileFutureRoutingLifecycleAsync(
        MailFutureRoutingFileSnapshot file,string activationId,long expectedRevision,
        IQueueCreationIdentitySelection? selectedAccount,CancellationToken token) =>
        RunFutureRoutingStopOrReconcileAsync(file,activationId,expectedRevision,selectedAccount,false,token);

    public Task<MailFutureRoutingFileSnapshot> ReadFutureRoutingFileBaseAsync(CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunAsync(this,()=>Task.Run(()=>ReadFutureRoutingFileBaseCoreAsync(token),token),token);
    private async Task<MailFutureRoutingFileSnapshot> ReadFutureRoutingFileBaseCoreAsync(CancellationToken token)
    {
        MailRuleDocumentLease? file=null;Exception? first=null;MailFutureRoutingFileSnapshot? result=null;
        try
        {
            file=await MailRuleDocumentLease.AcquireAsync(DefaultRulesPath,token,this).ConfigureAwait(false);
            var exactFile=file;
            result=await exactFile.RunRetainedAsync(async () =>
            {
                var document=await ReadFutureFileUnderLeaseAsync(token).ConfigureAwait(false);
                var fingerprint=document is null ? null:FingerprintRuleDocument(document,MaximumRulesFileBytes);
                if(document is not null) document=document with {Rules=CaptureRuleDescriptions(document.Rules)};
                return new MailFutureRoutingFileSnapshot(this,document,fingerprint);
            },token).ConfigureAwait(false);
        }
        catch(Exception error) { first=error;file?.RecordBodyFailure(error); }
        finally { if(file is not null) try { await file.DisposeAsync().ConfigureAwait(false); } catch(Exception cleanup) { first??=cleanup; } }
        if(first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result??throw new InvalidOperationException("The original future file review returned no result.");
    }

    public Task<MailFutureRoutingObservation<MailFutureRoutingActivation>?> ReadFutureRoutingStatusAsync(
        MailFutureRoutingLedgerQuery query,PageRequest page,CancellationToken token) =>
        ReadFutureRoutingStatusCoreAsync(query,page,token);
    private async Task<MailFutureRoutingObservation<MailFutureRoutingActivation>?> ReadFutureRoutingStatusCoreAsync(
        MailFutureRoutingLedgerQuery query,PageRequest page,CancellationToken token)
    {
        // Providerless even for archived/disabled/historical/ImportedInert owners.
        // No file equality or phase observation grants current execution.
        if(futureRoutingStoreFactory is null) return null;
        return await futureRoutingStoreFactory().ReadFutureRoutingActivationsAsync(query,page,token).ConfigureAwait(false);
    }

    public Task<MailFutureRoutingReviewResult> ReadFutureRoutingPublicationBaseAsync(MailRuleDefinition proposed,
        SelectedOriginalMessageSource source,IQueueCreationIdentitySelection selectedAccount,CancellationToken token) =>
        ReadFutureRoutingPublicationReviewAsync(proposed,source,selectedAccount,allowExistingActive:false,token);

    // Same original review, with an explicit product purpose. Existing-active
    // discovery precedes the only-new-rule capacity check; no duplicate policy
    // or random proposed ID is substituted for the actual existing rule.
    public Task<MailFutureRoutingReviewResult> ReadSubscriptionFutureRoutingChoiceReviewAsync(MailRuleDefinition proposed,
        SelectedOriginalMessageSource source,IQueueCreationIdentitySelection selectedAccount,CancellationToken token) =>
        ReadFutureRoutingPublicationReviewAsync(proposed,source,selectedAccount,allowExistingActive:true,token);

    private Task<MailFutureRoutingReviewResult> ReadFutureRoutingPublicationReviewAsync(MailRuleDefinition proposed,
        SelectedOriginalMessageSource source,IQueueCreationIdentitySelection selectedAccount,bool allowExistingActive,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(proposed);ArgumentNullException.ThrowIfNull(source);ArgumentNullException.ThrowIfNull(selectedAccount);
        var captured=CaptureRuleDescriptions([proposed]);
        if(captured.Count!=1 || !IsValidRule(captured[0]) || !MailFutureRoutingLedgerStorageFormat.IsSupportedReference(captured[0].Name) ||
            captured[0].MatchField!=MailRuleMatchField.ExactFutureListId ||
            captured[0].FutureListRoutingScope is not { } scope || source.AccountId!=scope.AccountId ||
            source.AccountIncarnationId!=scope.AccountIncarnationId)
            throw new ArgumentException("Choose one exact current future-list source and definition.");
        _=MailFutureRoutingLedgerStorageFormat.CreateOperationalFingerprint(captured[0].Id,scope,captured[0].StopProcessing);
        return ProfileDocumentMutationOwnership.RunAsync(this,()=>Task.Run(()=>
            ReadFutureRoutingPublicationBaseCoreAsync(captured[0],source,selectedAccount,token,allowExistingActive),token),token);
    }
    private async Task<MailFutureRoutingReviewResult> ReadFutureRoutingPublicationBaseCoreAsync(MailRuleDefinition proposed,
        SelectedOriginalMessageSource source,IQueueCreationIdentitySelection selection,CancellationToken token,bool allowExistingActive=false)
    {
        var storeFactory=futureRoutingStoreFactory;var accountFactory=futureRoutingAccountIssuerFactory;
        if(storeFactory is null || accountFactory is null)
            return new(MailFutureRoutingReviewDisposition.Unavailable,null);
        MailRuleDocumentLease? file=null;IQueueCreationIdentityAdmission? account=null;
        Exception? first=null;MailFutureRoutingReviewResult? result=null;
        try
        {
            // Original lock order: file FIRST → same selected account SECOND → Data THIRD.
            file=await MailRuleDocumentLease.AcquireAsync(DefaultRulesPath,token,this).ConfigureAwait(false);
            var exactFile=file;
            result=await exactFile.RunRetainedAsync(async () =>
            {
                var document=await ReadFutureFileUnderLeaseAsync(token).ConfigureAwait(false);
                ExistingActiveFutureCandidate? existing=null;
                if(allowExistingActive)
                {
                    if(document is not null && (document.Rules.Count>MaximumAdmissionRules || !HasUniqueRuleAdmissionIdentities(document.Rules)))
                        return new MailFutureRoutingReviewResult(MailFutureRoutingReviewDisposition.RulesNeedReview,null);
                    var discovered=await FindExistingActiveFutureCandidateAsync(document,proposed,source,token).ConfigureAwait(false);
                    if(discovered.Disposition==ExistingActiveFutureDiscoveryDisposition.Ambiguous)
                        return new MailFutureRoutingReviewResult(MailFutureRoutingReviewDisposition.RulesNeedReview,null);
                    if(discovered.Disposition==ExistingActiveFutureDiscoveryDisposition.Unavailable)
                        return new MailFutureRoutingReviewResult(MailFutureRoutingReviewDisposition.Unavailable,null);
                    existing=discovered.Candidate;
                    if(existing is not null)proposed=existing.Rule with {IsEnabled=false};
                }
                if(document is not null && (document.Rules.Count>MaximumAdmissionRules ||
                    document.Rules.Count==MaximumAdmissionRules && !document.Rules.Any(rule=>rule.Id==proposed.Id)))
                    return new MailFutureRoutingReviewResult(MailFutureRoutingReviewDisposition.RulesCapacityHeld,null,
                        document.Rules.Count,MaximumAdmissionRules,document.Rules.Any(rule=>rule.Id==proposed.Id)?0:1);
                if(document is not null && !HasUniqueRuleAdmissionIdentities(document.Rules))
                    return new MailFutureRoutingReviewResult(MailFutureRoutingReviewDisposition.RulesNeedReview,null,
                        document.Rules.Count,MaximumAdmissionRules);
                var fingerprint=document is null ? null:FingerprintRuleDocument(document,MaximumRulesFileBytes);
                if(document is not null) document=document with {Rules=CaptureRuleDescriptions(document.Rules)};
                proposed=CaptureFuturePublicationRule(document?.Rules??Array.Empty<MailRuleDefinition>(),proposed);
                var issuer=accountFactory();
                account=await issuer.AcquireSameSelectedAdmissionAsync(selection,token).ConfigureAwait(false);
                var scope=proposed.FutureListRoutingScope!;
                if(account.Identity.AccountId!=scope.AccountId || account.Identity.AccountIncarnationId!=scope.AccountIncarnationId ||
                    source.AccountId!=scope.AccountId || source.AccountIncarnationId!=scope.AccountIncarnationId)
                    return new MailFutureRoutingReviewResult(MailFutureRoutingReviewDisposition.SourceChanged,null);
                if(existing is not null)
                {
                    // An already-published setup has no new preparation cut.
                    // Its old preparation message may have moved; never invent
                    // a current source-message proof merely to reuse the policy.
                    return new MailFutureRoutingReviewResult(MailFutureRoutingReviewDisposition.Complete,null)
                    {ExistingActiveReview=new(this,new(this,document,fingerprint),existing.Rule,source,selection,
                        existing.Activation,existing.DatabaseEpoch)};
                }
                var actual=storeFactory().ReadFutureRoutingPreparationAsync(new(scope,source),account,token);
                var observed=await actual.ConfigureAwait(false);
                return observed.Status switch
                {
                    MailFutureRoutingPreparationReadStatus.Complete when observed.Observation is { } preparation =>
                        new(MailFutureRoutingReviewDisposition.Complete,
                            new(this,new MailFutureRoutingFileSnapshot(this,document,fingerprint),proposed,preparation,selection)),
                    MailFutureRoutingPreparationReadStatus.SourceChanged=>new(MailFutureRoutingReviewDisposition.SourceChanged,null),
                    MailFutureRoutingPreparationReadStatus.ProofUnavailable=>new(MailFutureRoutingReviewDisposition.ProofUnavailable,null),
                    _=>new(MailFutureRoutingReviewDisposition.Unavailable,null)
                };
            },token).ConfigureAwait(false);
        }
        catch(Exception error) { first=error;file?.RecordBodyFailure(error); }
        finally
        {
            // Reverse physical retirement; both actual Tasks join before return.
            if(account is not null) try { await account.DisposeAsync().ConfigureAwait(false); } catch(Exception cleanup) { first??=cleanup; }
            if(file is not null) try { await file.DisposeAsync().ConfigureAwait(false); } catch(Exception cleanup) { first??=cleanup; }
        }
        if(first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result??throw new InvalidOperationException("The original future review returned no observation.");
    }
    private enum ExistingActiveFutureDiscoveryDisposition { None,Available,Ambiguous,Unavailable }

    private sealed record ExistingActiveFutureCandidate(MailRuleDefinition Rule,MailFutureRoutingActivation Activation,string DatabaseEpoch);
    private sealed record ExistingActiveFutureDiscovery(ExistingActiveFutureDiscoveryDisposition Disposition,
        ExistingActiveFutureCandidate? Candidate);

    // Bounded original ledger pages and the already bounded original file.
    // At most one matching candidate is retained; a second is ambiguous. A
    // changed total/epoch/order cannot masquerade as a complete discovery.
    private async Task<ExistingActiveFutureDiscovery> FindExistingActiveFutureCandidateAsync(MailRuleDocument? document,
        MailRuleDefinition proposed,SelectedOriginalMessageSource source,CancellationToken token)
    {
        if(document is null || document.SchemaVersion<CurrentSchemaVersion)
            return new(ExistingActiveFutureDiscoveryDisposition.None,null); // Original new-publication upgrade stays available.
        if(document.SchemaVersion!=CurrentSchemaVersion || proposed.FutureListRoutingScope is not { } scope ||
            source.AccountId!=scope.AccountId || source.AccountIncarnationId!=scope.AccountIncarnationId || futureRoutingStoreFactory is null)
            return new(ExistingActiveFutureDiscoveryDisposition.Unavailable,null);
        var store=futureRoutingStoreFactory();
        ExistingActiveFutureCandidate? found=null;
        string? epoch=null,previousId=null;long? total=null;
        var offset=0;
        while(offset<MailFutureRoutingLedgerLimits.MaximumActivations)
        {
            var page=await store.ReadFutureRoutingActivationsAsync(new(OwnerAccountId:scope.AccountId),
                new(offset,MailFutureRoutingLedgerLimits.MaximumPageSize),token).ConfigureAwait(false);
            if(page.Rows.Offset!=offset || page.Rows.Limit!=MailFutureRoutingLedgerLimits.MaximumPageSize ||
                page.Rows.Items.Count>MailFutureRoutingLedgerLimits.MaximumPageSize || page.Rows.Total is <0 or >MailFutureRoutingLedgerLimits.MaximumActivations ||
                (long)offset+page.Rows.Items.Count>page.Rows.Total ||
                epoch is not null && page.DatabaseEpoch!=epoch || total is not null && page.Rows.Total!=total ||
                page.Rows.HasMore!=((long)offset+page.Rows.Items.Count<page.Rows.Total) ||
                page.Rows.Items.Count==0 && page.Rows.HasMore)
                return new(ExistingActiveFutureDiscoveryDisposition.Unavailable,null);
            epoch=page.DatabaseEpoch;total=page.Rows.Total;
            foreach(var activation in page.Rows.Items)
            {
                if(previousId is not null && StringComparer.Ordinal.Compare(previousId,activation.Id)>=0)
                    return new(ExistingActiveFutureDiscoveryDisposition.Unavailable,null);
                previousId=activation.Id;
                if(activation.Phase!=MailFutureRoutingPhase.Active || activation.Scope!=scope ||
                    activation.SourceDatabaseEpoch!=epoch || activation.OwnerAccountId!=scope.AccountId ||
                    activation.PublishedFileGeneration is null || activation.PublishedFileSha256 is null)continue;
                MailRuleDefinition? matching=null;
                foreach(var rule in document.Rules)
                    if(rule.Id==activation.RuleId && rule.IsEnabled && rule.StopProcessing==proposed.StopProcessing &&
                        FutureOperationalDefinitionMatches(rule,activation))
                    {
                        if(matching is not null)return new(ExistingActiveFutureDiscoveryDisposition.Ambiguous,null);
                        matching=rule;
                    }
                if(matching is null)continue;
                if(found is not null)return new(ExistingActiveFutureDiscoveryDisposition.Ambiguous,null);
                found=new(matching,activation,epoch);
            }
            offset=checked(offset+page.Rows.Items.Count);
            if(!page.Rows.HasMore)return new(found is null?ExistingActiveFutureDiscoveryDisposition.None:
                ExistingActiveFutureDiscoveryDisposition.Available,found);
        }
        return total==offset ? new(found is null?ExistingActiveFutureDiscoveryDisposition.None:
            ExistingActiveFutureDiscoveryDisposition.Available,found) : new(ExistingActiveFutureDiscoveryDisposition.Unavailable,null);
    }

    public async Task<MailFutureRoutingExistingActiveRevalidationResult> RevalidateExistingFutureRoutingAsync(
        MailFutureRoutingExistingActiveReview review,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(review);
        if(!ReferenceEquals(review.Issuer,this) || !ReferenceEquals(review.File.Issuer,this) ||
            review.Definition.Id!=review.RuleId || !review.Definition.IsEnabled ||
            review.Definition.FutureListRoutingScope!=review.Scope || review.Activation.SourceDatabaseEpoch!=review.DatabaseEpoch ||
            review.Source.AccountId!=review.Scope.AccountId || review.Source.AccountIncarnationId!=review.Scope.AccountIncarnationId ||
            !FutureOperationalDefinitionMatches(review.Definition,review.Activation))
            throw new ArgumentException("The original existing-active future review is required.");
        FutureLifecycleProgress? progress=null;
        var result=await RunFutureLifecycleObservedAsync(actual=>
        {
            progress=actual;
            return StopOrReconcileFutureCoreAsync(review.File,review.ActivationId,review.ExpectedRevision,
                review.SelectedAccount,false,actual,token,review);
        },token).ConfigureAwait(false);
        // This point follows the actual original account/file/managed owner
        // full return. The lifecycle stays ObservedOnly + Unchanged, never ACK.
        return new(progress?.ExistingActiveCurrentVerified==true &&
            result.Disposition==MailFutureRoutingLifecycleDisposition.ObservedOnly &&
            result.FileKnowledge==MailFutureRoutingFileKnowledge.Unchanged &&
            result.Ledger is {Disposition:MailFutureRoutingMutationDisposition.LifecycleObserved,Activation:{ } active} &&
            active==review.Activation && active.Phase==MailFutureRoutingPhase.Active
            ? MailFutureRoutingExistingActiveRevalidationDisposition.CurrentActiveVerified
            : MailFutureRoutingExistingActiveRevalidationDisposition.Unavailable,result);
    }

    // These observations retain managed outcomes; they never certify a native
    // unlock, worker readiness or a provider effect. Every actual Task still joins.
    private sealed class FutureLifecycleProgress
    {
        internal MailFutureRoutingFileKnowledge File=MailFutureRoutingFileKnowledge.NotEntered;
        internal bool BaseKnown,InitialEntered,PublicationEntered,ExistingActiveCurrentVerified;
        internal int? ObservedRules,AdditionalRulesNeeded;
        internal MailFutureRoutingMutationResult? Ledger;
        internal MailFutureRoutingLifecycleDisposition? FailureDisposition;
        internal Exception? ProducerFailure;
        // Actual original writer retains at most64 retirement failures, plus
        // this purpose's account/file and outer drain/dispose observations.
        internal readonly List<Exception> Cleanup=new(68);
        internal MailFutureRoutingLifecycleResult Result(MailFutureRoutingLifecycleDisposition disposition) =>
            new(FailureDisposition??disposition,File,BaseKnown,Ledger)
            { InitialFileWriteEntered=InitialEntered,PublicationWriteEntered=PublicationEntered,
              ObservedRules=ObservedRules,AdditionalRulesNeeded=AdditionalRulesNeeded,
              MaximumRules=ObservedRules is null?null:MaximumAdmissionRules };
    }

    private async Task<MailFutureRoutingLifecycleResult> RunFutureLifecycleObservedAsync(
        Func<FutureLifecycleProgress,Task<MailFutureRoutingLifecycleResult>> actualBody,CancellationToken token)
    {
        if(futureRoutingStoreFactory is null || futureRoutingAccountIssuerFactory is null ||
            ProfileDocumentMutationOwnership.GetActualRetirementDomain(this) is null)
            return new(MailFutureRoutingLifecycleDisposition.Unavailable,MailFutureRoutingFileKnowledge.NotEntered,false,null);
        var progress=new FutureLifecycleProgress();var settlement=new ProfileDocumentMutationOwnership.MutationSettlement();
        MailFutureRoutingLifecycleResult? returned=null;Exception? first=null;
        try
        {
            var actualOuter=ProfileDocumentMutationOwnership.RunObservedAsync(this,async () =>
            {
                var actualInner=Task.Run(()=>actualBody(progress),token);
                try
                {
                    returned=await actualInner.ConfigureAwait(false); // Retain known inner result BEFORE outer drain/disposal.
                    return returned;
                }
                catch(Exception body) { progress.ProducerFailure=body;throw; }
            },token,settlement);
            return await actualOuter.ConfigureAwait(false);
        }
        catch(Exception error)
        {
            first=error;
            if(error is MailFutureRoutingAcknowledgedCleanupException known) progress.Ledger=known.Acknowledged;
            if(error is MailFutureRoutingCommitUncertainException)
                progress.FailureDisposition=MailFutureRoutingLifecycleDisposition.SqlCommitUnconfirmed;
        }
        if(settlement.ActualWriter is { } writer)
            foreach(var retirement in writer.RetirementFailures)
                if(!progress.Cleanup.Contains(retirement))progress.Cleanup.Add(retirement);
        if(settlement.DrainFailure is { } drain && !progress.Cleanup.Contains(drain))progress.Cleanup.Add(drain);
        if(settlement.DisposeFailure is { } dispose && !progress.Cleanup.Contains(dispose))progress.Cleanup.Add(dispose);
        var partial=returned??progress.Result(progress.Ledger is { } ledger ? FutureLifecycleDisposition(ledger):
            progress.File==MailFutureRoutingFileKnowledge.PublicationUnconfirmed ? MailFutureRoutingLifecycleDisposition.PublicationUnconfirmed:
                MailFutureRoutingLifecycleDisposition.Unavailable);
        throw new MailFutureRoutingLifecycleException(partial,first!,Array.AsReadOnly(progress.Cleanup.ToArray()),
            progress.ProducerFailure??settlement.BodyFailure,settlement.ManagedRetirementReturned,settlement.ManagedWriterRetirementConfirmed);
    }
    private static MailFutureRoutingLifecycleDisposition FutureLifecycleDisposition(MailFutureRoutingMutationResult result)=>result.Disposition switch
    {
        MailFutureRoutingMutationDisposition.ActivationAcknowledged=>MailFutureRoutingLifecycleDisposition.ActiveAcknowledged,
        MailFutureRoutingMutationDisposition.RevocationAcknowledged=>MailFutureRoutingLifecycleDisposition.RevokedAcknowledged,
        MailFutureRoutingMutationDisposition.SourceChanged=>MailFutureRoutingLifecycleDisposition.SourceChanged,
        MailFutureRoutingMutationDisposition.DefinitionChanged=>MailFutureRoutingLifecycleDisposition.DefinitionChanged,
        MailFutureRoutingMutationDisposition.Conflict=>MailFutureRoutingLifecycleDisposition.Conflict,
        MailFutureRoutingMutationDisposition.CapacityHeld=>MailFutureRoutingLifecycleDisposition.CapacityHeld,
        MailFutureRoutingMutationDisposition.LifecycleObserved when result.Activation?.Phase==MailFutureRoutingPhase.ImportedInert=>MailFutureRoutingLifecycleDisposition.ImportedInert,
        MailFutureRoutingMutationDisposition.LifecycleObserved when result.Activation?.Phase==MailFutureRoutingPhase.Revoked=>MailFutureRoutingLifecycleDisposition.Revoked,
        MailFutureRoutingMutationDisposition.LifecycleObserved=>MailFutureRoutingLifecycleDisposition.ObservedOnly,
        _=>MailFutureRoutingLifecycleDisposition.PreparedHeld
    };

    private Task<MailFutureRoutingLifecycleResult> RunFutureRoutingPublicationAsync(MailFutureRoutingReviewSnapshot review,
        string activationId,long? expectedRevision,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(review);
        if(!ReferenceEquals(review.Issuer,this) || !ReferenceEquals(review.File.Issuer,this) || !MailFutureRoutingLedgerStorageFormat.Identity(activationId) ||
            expectedRevision is <1 || !IsValidRule(review.ProposedRule) || review.ProposedRule.FutureListRoutingScope is null)
            throw new ArgumentException("Choose the original exact future-routing review.");
        return RunFutureLifecycleObservedAsync(progress=>PublishFutureRoutingCoreAsync(review,activationId,expectedRevision,progress,token),token);
    }
    private async Task<MailFutureRoutingLifecycleResult> PublishFutureRoutingCoreAsync(MailFutureRoutingReviewSnapshot review,
        string activationId,long? expectedRevision,FutureLifecycleProgress progress,CancellationToken token)
    {
        var store=futureRoutingStoreFactory!();var issuer=futureRoutingAccountIssuerFactory!();
        MailRuleDocumentLease? file=null;MailRuleDocumentAdmission? admission=null;IQueueCreationIdentityAdmission? account=null;
        Exception? first=null;MailFutureRoutingLifecycleResult? result=null;
        try
        {
            file=await MailRuleDocumentLease.AcquireAsync(DefaultRulesPath,token,this).ConfigureAwait(false);
            var exactFile=file;
            result=await exactFile.RunRetainedAsync(async () =>
            {
                var currentRead=ReadFutureFileUnderLeaseAsync(token);var current=await currentRead.ConfigureAwait(false);
                progress.File=MailFutureRoutingFileKnowledge.Unchanged;
                if(!MatchesFutureFileReview(review.File,current))return progress.Result(MailFutureRoutingLifecycleDisposition.DefinitionChanged);
                var proposed=CaptureFuturePublicationRule(current?.Rules??Array.Empty<MailRuleDefinition>(),review.ProposedRule) with {IsEnabled=true};
                var scope=proposed.FutureListRoutingScope!;
                // Existing inert/terminal identity is observed providerlessly
                // BEFORE initialization, credentials or network. It is never reused.
                var priorView=await store.ReadFutureRoutingActivationsAsync(new(ActivationId:activationId),new(0,1),token).ConfigureAwait(false);
                var prior=priorView.Rows.Items.SingleOrDefault();
                if(prior?.Phase==MailFutureRoutingPhase.ImportedInert)return progress.Result(MailFutureRoutingLifecycleDisposition.ImportedInert);
                if(prior?.Phase==MailFutureRoutingPhase.Revoked)return progress.Result(MailFutureRoutingLifecycleDisposition.Revoked);
                if(priorView.DatabaseEpoch!=review.Preparation.DatabaseEpoch)return progress.Result(MailFutureRoutingLifecycleDisposition.SourceChanged);
                if(expectedRevision is null ? prior is not null : prior is null || prior.Revision!=expectedRevision ||
                    prior.Phase is not (MailFutureRoutingPhase.Prepared or MailFutureRoutingPhase.Held) ||
                    prior.PublishedFileGeneration is not null || prior.PageId is not null)
                    return progress.Result(MailFutureRoutingLifecycleDisposition.Conflict);
                if(current?.Rules.Count>MaximumAdmissionRules || current is not null &&
                    current.Rules.Count==MaximumAdmissionRules && !current.Rules.Any(rule=>rule.Id==proposed.Id))
                { progress.ObservedRules=current!.Rules.Count;progress.AdditionalRulesNeeded=current.Rules.Any(rule=>rule.Id==proposed.Id)?0:1;
                    return progress.Result(MailFutureRoutingLifecycleDisposition.CapacityHeld); }
                // REVIEW may have been absent/legacy. Initial creation/upgrade is
                // an explicit separately-known Save, BEFORE the immutable ledger BASE.
                if(current is null || current.SchemaVersion<CurrentSchemaVersion)
                {
                    var initial=new MailRuleDocument(CurrentSchemaVersion,DateTimeOffset.UtcNow,
                        current is null ? Array.Empty<MailRuleDefinition>():CaptureRuleDescriptions(current.Rules))
                        {Generation=Guid.NewGuid().ToString("N")};
                    _=CaptureRuleAdmissionSnapshot(initial); // Refuse ambiguous IDs/cap BEFORE initial publication.
                    var initialized=await SaveFutureFileUnderLeaseAsync(initial,true,progress,token).ConfigureAwait(false);
                    current=initialized.Document;currentRead=initialized.Readback;progress.BaseKnown=true;
                    progress.File=MailFutureRoutingFileKnowledge.BaseInitializedKnown;
                }
                var baseSnapshot=CaptureRuleAdmissionSnapshot(current!);
                admission=new MailRuleDocumentAdmission(this,baseSnapshot,exactFile);
                // Account writer is acquired SECOND, while original file remains owned.
                account=await issuer.AcquireSameSelectedAdmissionAsync(review.Selection,token).ConfigureAwait(false);
                if(account.Identity.AccountId!=scope.AccountId || account.Identity.AccountIncarnationId!=scope.AccountIncarnationId ||
                    review.Preparation.Source.AccountId!=scope.AccountId || review.Preparation.Source.AccountIncarnationId!=scope.AccountIncarnationId)
                    return progress.Result(MailFutureRoutingLifecycleDisposition.SourceChanged);
                MailFutureRoutingActivation? prepared;
                if(expectedRevision is null)
                {
                    var observation=review.Preparation;
                    var preparing=new FutureRulePublication(this,store,admission,new(activationId,1,observation.DatabaseEpoch,
                        baseSnapshot.Generation,baseSnapshot.Fingerprint,MailFutureRuleFileObservation.PreparationBaseRead,
                        baseSnapshot.Generation,baseSnapshot.Fingerprint),currentRead,current,null,progress);
                    try
                    {
                        progress.Ledger=await store.PrepareFutureRoutingPublicationAsync(new(activationId,proposed.Id,scope,proposed.StopProcessing,
                            observation.Source,observation.ContentWitness,observation.RawPointerWitness,observation.RawMimeSha256,
                            baseSnapshot.Generation,baseSnapshot.Fingerprint,observation.DatabaseEpoch),preparing,admission,account,token).ConfigureAwait(false);
                    }
                    finally { Volatile.Write(ref preparing.Active,0); }
                    if(progress.Ledger.Disposition!=MailFutureRoutingMutationDisposition.PreparedAcknowledged)
                        return progress.Result(FutureLifecycleDisposition(progress.Ledger));
                    prepared=progress.Ledger.Activation;
                }
                else
                {
                    // Explicit recovery is a NEW known publication. Matching file
                    // bytes never reconstruct an ACK lost in an earlier process.
                    prepared=prior;
                    if(prepared is null || prepared.Revision!=expectedRevision ||
                        prepared.Phase is not (MailFutureRoutingPhase.Prepared or MailFutureRoutingPhase.Held) ||
                        prepared.PublishedFileGeneration is not null || prepared.PageId is not null ||
                        prepared.Scope!=scope || prepared.RuleId!=proposed.Id ||
                        prepared.RuleFingerprint!=MailFutureRoutingLedgerStorageFormat.CreateOperationalFingerprint(proposed.Id,scope,proposed.StopProcessing) ||
                        prepared.PreparationMessageId!=review.Preparation.Source.MessageId ||
                        prepared.PreparationMessageIncarnation!=review.Preparation.Source.MessageLocalIncarnationToken ||
                        prepared.PreparationContentWitness!=review.Preparation.ContentWitness ||
                        prepared.PreparationRawPointerWitness!=review.Preparation.RawPointerWitness ||
                        prepared.PreparationRawMimeSha256!=review.Preparation.RawMimeSha256)
                        return progress.Result(MailFutureRoutingLifecycleDisposition.Conflict);
                }
                if(prepared is null)throw new InvalidOperationException("The known original preparation has no activation.");
                if(prepared.Phase is not (MailFutureRoutingPhase.Prepared or MailFutureRoutingPhase.Held) ||
                    prepared.PublishedFileGeneration is not null || prepared.PageId is not null)
                    return progress.Result(MailFutureRoutingLifecycleDisposition.Conflict);
                var replacementRules=ReplaceFutureRule(current!.Rules,proposed);
                var replacement=new MailRuleDocument(CurrentSchemaVersion,DateTimeOffset.UtcNow,replacementRules)
                    {Generation=Guid.NewGuid().ToString("N")};
                _=CaptureRuleAdmissionSnapshot(replacement); // Original bounded complete document, no public Save/reentrant lease.
                var published=await SaveFutureFileUnderLeaseAsync(replacement,false,progress,token).ConfigureAwait(false);
                admission.AdvanceFutureCurrent(this,CaptureRuleAdmissionSnapshot(published.Document),published.Save,published.Readback);
                progress.File=MailFutureRoutingFileKnowledge.EnabledDefinitionKnown;
                var receipt=new FutureRulePublication(this,store,admission,FutureFileFacts(prepared,MailFutureRuleFileObservation.KnownEnabledPublication),
                    published.Readback,published.Document,published.Save,progress);
                try
                {
                    progress.Ledger=await store.SettleFutureRoutingPublicationAsync(new(prepared.Id,prepared.Revision,
                        review.Preparation.DatabaseEpoch),receipt,admission,account,token).ConfigureAwait(false);
                }
                finally { Volatile.Write(ref receipt.Active,0); }
                return progress.Result(FutureLifecycleDisposition(progress.Ledger));
            },token).ConfigureAwait(false);
        }
        catch(Exception error) { first=error;file?.RecordBodyFailure(error); }
        finally
        {
            if(account is not null)try { await account.DisposeAsync().ConfigureAwait(false); }catch(Exception cleanup){progress.Cleanup.Add(cleanup);first??=cleanup;}
            // Dispose only ONE owner of the SAME file descriptor, after the
            // retained producer and every real Data/file operation have joined.
            try { if(admission is not null)await admission.DisposeAsync().ConfigureAwait(false);else if(file is not null)await file.DisposeAsync().ConfigureAwait(false); }
            catch(Exception cleanup){progress.Cleanup.Add(cleanup);first??=cleanup;}
        }
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
        return result??throw new InvalidOperationException("The original future publisher returned no result.");
    }

    private Task<MailFutureRoutingLifecycleResult> RunFutureRoutingStopOrReconcileAsync(MailFutureRoutingFileSnapshot snapshot,
        string activationId,long expectedRevision,IQueueCreationIdentitySelection? selection,bool disable,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if(!ReferenceEquals(snapshot.Issuer,this) || !MailFutureRoutingLedgerStorageFormat.Identity(activationId) || expectedRevision<1)
            throw new ArgumentException("Choose the original current file review and activation.");
        return RunFutureLifecycleObservedAsync(progress=>StopOrReconcileFutureCoreAsync(snapshot,activationId,expectedRevision,
            selection,disable,progress,token),token);
    }
    private async Task<MailFutureRoutingLifecycleResult> StopOrReconcileFutureCoreAsync(MailFutureRoutingFileSnapshot snapshot,
        string activationId,long expectedRevision,IQueueCreationIdentitySelection? selection,bool disable,
        FutureLifecycleProgress progress,CancellationToken token,MailFutureRoutingExistingActiveReview? existingActive=null)
    {
        var store=futureRoutingStoreFactory!();MailRuleDocumentLease? file=null;MailRuleDocumentAdmission? admission=null;
        IQueueCreationIdentityAdmission? account=null;Exception? first=null;MailFutureRoutingLifecycleResult? result=null;
        try
        {
            file=await MailRuleDocumentLease.AcquireAsync(DefaultRulesPath,token,this).ConfigureAwait(false);var exactFile=file;
            result=await exactFile.RunRetainedAsync(async () =>
            {
                var actualRead=ReadFutureFileUnderLeaseAsync(token);var current=await actualRead.ConfigureAwait(false);
                progress.File=MailFutureRoutingFileKnowledge.Unchanged;
                if(!MatchesFutureFileReview(snapshot,current))return progress.Result(MailFutureRoutingLifecycleDisposition.DefinitionChanged);
                var observation=await store.ReadFutureRoutingActivationsAsync(new(ActivationId:activationId),new(0,1),token).ConfigureAwait(false);
                var value=observation.Rows.Items.SingleOrDefault();
                if(value is null || value.Revision!=expectedRevision)return progress.Result(MailFutureRoutingLifecycleDisposition.Conflict);
                if(value.Phase==MailFutureRoutingPhase.ImportedInert)return progress.Result(MailFutureRoutingLifecycleDisposition.ImportedInert);
                if(value.Phase==MailFutureRoutingPhase.Revoked)return progress.Result(MailFutureRoutingLifecycleDisposition.Revoked);
                if(existingActive is not null && (disable || selection is null || value!=existingActive.Activation ||
                    observation.DatabaseEpoch!=existingActive.DatabaseEpoch || value.Phase!=MailFutureRoutingPhase.Active))
                    return progress.Result(MailFutureRoutingLifecycleDisposition.Conflict);
                var matches=current?.Rules.Where(rule=>rule.Id==value.RuleId).ToArray()??Array.Empty<MailRuleDefinition>();
                var operational=matches.Length==1 && FutureOperationalDefinitionMatches(matches[0],value);
                if(existingActive is not null && (!operational || !matches[0].IsEnabled ||
                    matches[0].StopProcessing!=existingActive.StopProcessing || matches[0].Id!=existingActive.RuleId))
                    return progress.Result(MailFutureRoutingLifecycleDisposition.DefinitionChanged);
                Task? actualSave=null;var kind=disable ? MailFutureRuleFileObservation.LocalStopRead:MailFutureRuleFileObservation.CurrentRead;
                if(disable && operational && matches[0].IsEnabled)
                {
                    var replacement=new MailRuleDocument(CurrentSchemaVersion,DateTimeOffset.UtcNow,
                        ReplaceFutureRule(current!.Rules,matches[0] with {IsEnabled=false})) {Generation=Guid.NewGuid().ToString("N")};
                    _=CaptureRuleAdmissionSnapshot(replacement);
                    var saved=await SaveFutureFileUnderLeaseAsync(replacement,false,progress,token).ConfigureAwait(false);
                    current=saved.Document;actualRead=saved.Readback;actualSave=saved.Save;
                    progress.File=MailFutureRoutingFileKnowledge.DisabledDefinitionKnown;kind=MailFutureRuleFileObservation.KnownDisabledPublication;
                }
                if(current is {SchemaVersion:CurrentSchemaVersion})admission=new(this,CaptureRuleAdmissionSnapshot(current),exactFile);
                // A status-only/local stop does not manufacture provider login.
                // Optional current check obtains the real account only AFTER file.
                if(!disable && selection is not null && operational && matches[0].IsEnabled && value.Phase==MailFutureRoutingPhase.Active)
                {
                    account=await futureRoutingAccountIssuerFactory!().AcquireSameSelectedAdmissionAsync(selection,token).ConfigureAwait(false);
                    if(account.Identity.AccountId!=value.Scope.AccountId || account.Identity.AccountIncarnationId!=value.Scope.AccountIncarnationId)
                        return progress.Result(MailFutureRoutingLifecycleDisposition.SourceChanged);
                }
                var receipt=new FutureRulePublication(this,store,admission,FutureFileFacts(value,kind),actualRead,current,actualSave,progress);
                try { progress.Ledger=await store.SettleFutureRoutingPublicationAsync(new(value.Id,value.Revision,observation.DatabaseEpoch),
                    receipt,admission,account,token).ConfigureAwait(false); }
                finally { Volatile.Write(ref receipt.Active,0); }
                if(existingActive is not null && account is not null &&
                    progress.Ledger.Disposition==MailFutureRoutingMutationDisposition.LifecycleObserved &&
                    progress.Ledger.Activation==value && value.Phase==MailFutureRoutingPhase.Active)
                    progress.ExistingActiveCurrentVerified=true;
                return progress.Result(FutureLifecycleDisposition(progress.Ledger));
            },token).ConfigureAwait(false);
        }
        catch(Exception error){first=error;file?.RecordBodyFailure(error);}
        finally
        {
            if(account is not null)try{await account.DisposeAsync().ConfigureAwait(false);}catch(Exception cleanup){progress.Cleanup.Add(cleanup);first??=cleanup;}
            try{if(admission is not null)await admission.DisposeAsync().ConfigureAwait(false);else if(file is not null)await file.DisposeAsync().ConfigureAwait(false);}
            catch(Exception cleanup){progress.Cleanup.Add(cleanup);first??=cleanup;}
        }
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
        return result??throw new InvalidOperationException("The original future lifecycle returned no result.");
    }

    private async Task<MailRuleDocument?> ReadFutureFileUnderLeaseAsync(CancellationToken token)
    {
        var document=await LoadDocumentUnderLeaseAsync(token,publishUpgrade:false).ConfigureAwait(false);
        // The ORIGINAL bounded loader returns null ONLY on its actual
        // FileNotFound/DirectoryNotFound path; malformed, inaccessible, missing
        // key and unsupported content throw. No File.Exists absence surrogate.
        return document;
    }
    private bool MatchesFutureFileReview(MailFutureRoutingFileSnapshot snapshot,MailRuleDocument? current) =>
        ReferenceEquals(snapshot.Issuer,this) && (current is null ? !snapshot.Exists : snapshot.Exists &&
            current.SchemaVersion==snapshot.SchemaVersion && current.Generation==snapshot.Generation &&
            FingerprintRuleDocument(current,MaximumRulesFileBytes)==snapshot.Fingerprint);
    private static bool FutureOperationalDefinitionMatches(MailRuleDefinition rule,MailFutureRoutingActivation activation) =>
        rule.MatchField==MailRuleMatchField.ExactFutureListId && rule.FutureListRoutingScope==activation.Scope &&
        MailFutureRoutingLedgerStorageFormat.CreateOperationalFingerprint(rule.Id,rule.FutureListRoutingScope!,rule.StopProcessing)==activation.RuleFingerprint;
    private static MailRuleDefinition CaptureFuturePublicationRule(IReadOnlyList<MailRuleDefinition> current,MailRuleDefinition proposed)
    {
        var same=current.Where(rule=>rule.Id==proposed.Id).ToArray();
        if(same.Length>1 || same.Length==1 && same[0].MatchField!=MailRuleMatchField.ExactFutureListId)
            throw new InvalidDataException("The selected rule identity is ambiguous or belongs to a different rule.");
        var order=same.Length==1 ? same[0].Order : current.Count==0 ? 1 :
            checked(current.Max(rule=>rule.Order)+1); // Refuse exhausted Int32 before Prepare/Save; preserve every unrelated raw order.
        return proposed with {Order=order,Name=proposed.Name.Trim()};
    }
    private static IReadOnlyList<MailRuleDefinition> ReplaceFutureRule(IReadOnlyList<MailRuleDefinition> current,MailRuleDefinition proposed)
    {
        var found=current.Where(rule=>rule.Id==proposed.Id).ToArray();
        if(found.Length>1 || found.Length==1 && found[0].MatchField!=MailRuleMatchField.ExactFutureListId)
            throw new InvalidDataException("The original future rule identity is ambiguous or belongs to a different rule.");
        if(found.Length==0 && current.Count>=MaximumAdmissionRules)throw new InvalidDataException("The original rules document is at capacity.");
        var next=new List<MailRuleDefinition>(checked(current.Count+(found.Length==0?1:0)));
        foreach(var rule in current)next.Add(rule.Id==proposed.Id?proposed:rule);
        if(found.Length==0)next.Add(proposed);
        return Array.AsReadOnly(next.ToArray());
    }
    private async Task<(MailRuleDocument Document,Task Save,Task<MailRuleDocument?> Readback)> SaveFutureFileUnderLeaseAsync(
        MailRuleDocument replacement,bool initialization,FutureLifecycleProgress progress,CancellationToken token)
    {
        var expected=FingerprintRuleDocument(replacement,MaximumRulesFileBytes);
        var metadata=AppJsonSerializer.TypeInfo<MailRuleDocument>(JsonOptions); // Finish argument factories BEFORE invocation observation.
        // Set at the actual original Save invocation boundary: even its
        // synchronous exception does not become a no-write assertion.
        if(initialization)progress.InitialEntered=true;else progress.PublicationEntered=true;
        progress.File=MailFutureRoutingFileKnowledge.PublicationUnconfirmed;
        var actualSave=rulesFileStore.SaveAsync(replacement,metadata,token,MaximumRulesFileBytes);
        await actualSave.ConfigureAwait(false);
        // Readback is mandatory after known Save, despite later user cancellation.
        var actualRead=ReadFutureFileUnderLeaseAsync(CancellationToken.None);
        var readback=await actualRead.ConfigureAwait(false);
        if(readback is null || readback.SchemaVersion!=CurrentSchemaVersion || readback.Generation!=replacement.Generation ||
            FingerprintRuleDocument(readback,MaximumRulesFileBytes)!=expected)
            throw new InvalidDataException("The original known file Save did not retain its exact readback.");
        return(readback,actualSave,actualRead);
    }

    private static MailFutureRulePublicationFacts FutureFileFacts(MailFutureRoutingActivation value,MailFutureRuleFileObservation kind) =>
        new(value.Id,value.Revision,value.SourceDatabaseEpoch,value.BaseFileGeneration,value.BaseFileSha256,kind,null,null);
    private sealed class FutureRulePublication(MailRuleService issuer,IMailFutureRoutingLedgerStore store,
        MailRuleDocumentAdmission? admission,MailFutureRulePublicationFacts facts,Task<MailRuleDocument?> actualRead,
        MailRuleDocument? document,Task? actualSave,FutureLifecycleProgress progress):IRetainedMailFutureRulePublication
    {
        internal readonly MailRuleService Issuer=issuer;
        internal readonly IMailFutureRoutingLedgerStore Store=store;
        internal readonly MailRuleDocumentAdmission? Admission=admission;
        internal readonly MailFutureRulePublicationFacts Facts=facts;
        internal readonly Task<MailRuleDocument?> ActualRead=actualRead;
        internal readonly MailRuleDocument? Document=document;
        internal readonly Task? ActualSave=actualSave;
        internal readonly FutureLifecycleProgress Progress=progress;
        internal int Active=1,Consumed,CommitRetained,UncertainRetained;
    }
    MailFutureRulePublicationFacts IRetainedMailFutureRulePublicationIssuer.RequireOriginalFutureRulePublication(
        IRetainedMailFutureRulePublication publication,object actualStore,IRetainedMailRuleDocumentOperation? actualPostOperation)
    {
        if(publication is not FutureRulePublication original || !ReferenceEquals(original.Issuer,this) ||
            !ReferenceEquals(original.Store,actualStore) || Volatile.Read(ref original.Active)!=1 ||
            !original.ActualRead.IsCompletedSuccessfully || !ReferenceEquals(original.ActualRead.Result,original.Document) ||
            (original.Facts.Observation is MailFutureRuleFileObservation.KnownEnabledPublication or MailFutureRuleFileObservation.KnownDisabledPublication) &&
                original.ActualSave?.IsCompletedSuccessfully!=true)
            throw new InvalidOperationException("The original file publication is unavailable or belongs to another operation.");
        if(original.Admission is null ? actualPostOperation is not null :
            actualPostOperation is not RetainedRuleOperation post || !post.IsAlive ||
            !ReferenceEquals(post.Admission,original.Admission) || post.Generation!=original.Admission.Snapshot.Generation ||
            post.Fingerprint!=original.Admission.Snapshot.Fingerprint)
            throw new InvalidOperationException("The original post-document operation is not physically retained.");
        if(Interlocked.CompareExchange(ref original.Consumed,1,0)!=0)
            throw new InvalidOperationException("The original file observation was already consumed.");
        return original.Facts with {CurrentGeneration=actualPostOperation?.Generation,CurrentFingerprint=actualPostOperation?.Fingerprint};
    }
    void IRetainedMailFutureRulePublicationIssuer.RetainOriginalFutureRoutingCommit(
        IRetainedMailFutureRulePublication publication,object actualStore,MailFutureRoutingMutationResult committed)
    {
        // Pure target retention from the actual original transaction AFTER
        // Commit returned. No user callback, caller ACK or replacement Task.
        if(publication is not FutureRulePublication original || !ReferenceEquals(original.Issuer,this) ||
            !ReferenceEquals(original.Store,actualStore) || Volatile.Read(ref original.Active)!=1 ||
            Volatile.Read(ref original.Consumed)!=1 || committed.Activation is { } activation && activation.Id!=original.Facts.ActivationId ||
            Interlocked.CompareExchange(ref original.CommitRetained,1,0)!=0)
            throw new InvalidOperationException("The actual committed future result has no retained original owner.");
        original.Progress.Ledger=committed;
    }
    void IRetainedMailFutureRulePublicationIssuer.RetainOriginalFutureRoutingUncertainty(
        IRetainedMailFutureRulePublication publication,object actualStore)
    {
        // The original transaction invokes this ONLY after actual Commit entry
        // failed without a returned ACK. Preserve it before outer FIRST reporting.
        if(publication is not FutureRulePublication original || !ReferenceEquals(original.Issuer,this) ||
            !ReferenceEquals(original.Store,actualStore) || Volatile.Read(ref original.Active)!=1 ||
            Volatile.Read(ref original.Consumed)!=1 || Volatile.Read(ref original.CommitRetained)!=0 ||
            Interlocked.CompareExchange(ref original.UncertainRetained,1,0)!=0)
            throw new InvalidOperationException("The actual uncertain future commit has no retained original owner.");
        original.Progress.FailureDisposition=MailFutureRoutingLifecycleDisposition.SqlCommitUnconfirmed;
    }
}
