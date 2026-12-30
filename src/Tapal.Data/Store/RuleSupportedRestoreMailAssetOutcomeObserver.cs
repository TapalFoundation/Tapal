// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Mail;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.Data.Store;

// Explicit cold operation. The transferred host and existing controls remain
// actual owners; saved identities and decoded receipts remain observation data.
public sealed class RuleSupportedRestoreMailAssetOutcomeObserver : IAsyncDisposable
{
    private readonly RuleProfileRootIoAdmission root;
    private readonly string directory;
    private readonly ISecretStore secrets;
    private readonly SupportedRestoreMailAssetRestartRequest request;
    private readonly object gate=new();
    private Task<SupportedRestoreMailAssetOutcomeObservation>? producer;
    private Task? close;
    private SupportedRestoreMailAssetOutcomeObservation? observed;
    private RuleSupportedRestoreMailAssetOutcomeObserver(string directory,ISecretStore secrets,IAsyncDisposable actualHost,
        SupportedRestoreMailAssetRestartRequest request)
    {
        this.directory=directory;this.secrets=secrets;this.request=request;
        root=RuleProfileRootIoAdmission.Reserve(directory,this);
        try{root.RetainActualOwner(actualHost);root.PhysicalResources.Retain(actualHost);}
        catch{root.RetireFailedConstructor();throw;}
    }
    public static RuleSupportedRestoreMailAssetOutcomeObserver CreateExplicit(string productionDataDirectory,
        ISecretStore actualSecrets,IAsyncDisposable actualOwnedHost,SupportedRestoreMailAssetRestartRequest expected)
    {
        ArgumentNullException.ThrowIfNull(actualSecrets);ArgumentNullException.ThrowIfNull(actualOwnedHost);ValidateRequest(expected);
        return new(Path.GetFullPath(productionDataDirectory),actualSecrets,actualOwnedHost,expected);
    }
    public static void ValidateRequest(SupportedRestoreMailAssetRestartRequest expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if(!MailAssetRestoreOutcomeCodec.Hex(expected.InstallationId,32) || !MailAssetRestoreOutcomeCodec.Hex(expected.ProfileId,64) ||
            !MailAssetRestoreOutcomeCodec.Hex(expected.CreationAttemptId,32) || !MailAssetRestoreOutcomeCodec.Hex(expected.TargetEpoch,32) ||
            !MailAssetRestoreOutcomeCodec.Hex(expected.MainAttemptId,32) || expected.MaximumRecords is <1 or >MailAssetRestoreOutcomeCodec.MaximumRecords ||
            expected.MaximumIntentBytes is <4096 or >MailAssetRestoreOutcomeCodec.MaximumIntentBytes ||
            expected.MaximumMainImageBytes is <4096 or >MailAssetRestoreOutcomeCodec.MaximumMainImageBytes ||
            ObserverWorkingCharge(expected)>expected.MaximumOwnedMemoryBytes ||
            MailAssetRestoreOutcomeCodec.StagingCharge(expected.MaximumRecords,expected.MaximumIntentBytes,expected.MaximumMainImageBytes)>expected.MaximumStagingBytes ||
            expected.MaximumOpenDescriptors<40)throw new InvalidOperationException("The explicit MailV1 observer credit or route is unavailable.");
    }
    private static long ObserverWorkingCharge(SupportedRestoreMailAssetRestartRequest request)=>checked(
        MailAssetRestoreOutcomeCodec.WorkingCharge(request.MaximumRecords,request.MaximumIntentBytes,request.MaximumMainImageBytes)+
        2*(PlatformHistoricalKeyInputBudget.RestoreReceiverAllowance+65536)+
        MailAssetRestoreOutcomeCodec.MaximumTargetRows*8192L+MailAssetRestoreOutcomeCodec.MaximumUses*8192L+262144);
    public SupportedRestoreMailAssetOutcomeObservation? ActualObservation=>Volatile.Read(ref observed);
    public Task<SupportedRestoreMailAssetOutcomeObservation> ObserveOnceAsync(CancellationToken token)
    {
        root.RequireNotCurrentProducer();lock(gate)
        {
            if(producer is not null)return producer;if(close is not null)throw new InvalidOperationException("The explicit MailV1 observer is closed.");
            token.ThrowIfCancellationRequested();producer=root.RunRetainedAsync(async()=>
            {
                var selected=await RuleDesktopProfileCatalog.ObserveExistingRestoreRouteAsync(directory,request,token).ConfigureAwait(false);
                var originalStore=new SqliteLocalMailStore(selected.Options,secrets);
                return await originalStore.ObserveOriginalMailAssetOutcomeAsync(request,
                    actual=>Volatile.Write(ref observed,actual),token).ConfigureAwait(false);
            });return producer;
        }
    }
    public ValueTask DisposeAsync()
    {root.RequireNotCurrentProducer();lock(gate)return new(close??=CloseAsync());}
    private async Task CloseAsync()
    {
        Exception? first=null;if(producer is { } actual)try{await actual.ConfigureAwait(false);}catch(Exception error){first=error;}
        var settled=false;try{await root.DisposeAsync().ConfigureAwait(false);settled=true;}catch(Exception error){first??=error;}
        if(settled && observed is { } saved)Volatile.Write(ref observed,saved with{PhysicalSettlementKnown=true});
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
    }
}
