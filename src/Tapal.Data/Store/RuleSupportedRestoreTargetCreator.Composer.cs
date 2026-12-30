// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;

namespace Tapal.Data.Store;

public sealed partial class RuleSupportedRestoreTargetCreator
{
    private readonly Func<RuleDesktopProfileSelection, ProfileMutationDomain, Action<IAsyncDisposable>, ProfilePhysicalResourceLoan,
        Func<ProfilePhysicalResourceLoan>, Action, Action, Action<Exception>, Action<Exception>,
        ISupportedRestoreComposerTarget>? composerTargetFactory;

    internal ISupportedRestoreComposerTarget CreateActualComposerTarget(
        RuleDesktopProfileSelection selected, Action requireCurrent)
    {
        requireCurrent();
        var factory = composerTargetFactory ?? throw RuleFreshProfileCreator.Held();
        rootOwnership.RequireExactSupportedRestoreProfileControls(selected.ProfileDirectory);
        var domain = ProfileMutationDomain.ConfigureOriginalSupportedRestore(rootOwnership, selected.ProfileDirectory);
        var domainClose = new OriginalComposerDomainClose(domain);
        rootOwnership.RetainActualOwner(domainClose);
        rootOwnership.PhysicalResources.Retain(domainClose); // before any binding or lower factory
        IAsyncDisposable? retainedTarget = null;
        void RetainActualTarget(IAsyncDisposable actual)
        {
            requireCurrent();
            if (retainedTarget is not null) throw RuleFreshProfileCreator.Held();
            rootOwnership.RetainActualOwner(actual); rootOwnership.PhysicalResources.Retain(actual);
            retainedTarget = actual;
        }
        var target = factory(selected, domain, RetainActualTarget, rootOwnership.PhysicalResources, () =>
        {
            requireCurrent(); rootOwnership.RequireExactSupportedRestoreProfileControls(selected.ProfileDirectory);
            return RuleProfileRootIoAdmission.CurrentPhysicalResources ?? throw RuleFreshProfileCreator.Held();
        }, requireCurrent, rootOwnership.RequireConfirmedHigherRetirement,
            rootOwnership.RecordBodyFailure, rootOwnership.RecordRetirementFailure) ?? throw RuleFreshProfileCreator.Held();
        if (!ReferenceEquals(retainedTarget, target)) throw RuleFreshProfileCreator.Held();
        return target;
    }

    private sealed class OriginalComposerDomainClose(ProfileMutationDomain actualDomain) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(actualDomain.CloseProfileMutationDomainAsync());
    }
}
