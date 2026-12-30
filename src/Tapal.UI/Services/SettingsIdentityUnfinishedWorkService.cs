// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Abstractions.Persistence;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Core.Contracts;

namespace Tapal.App.Services;

// Fixed App Settings identity contract, using the original encrypted adapter.
public sealed class SettingsIdentityUnfinishedWorkService
{
    private readonly EncryptedPrivateJsonFileStore.ConditionalDocument<SettingsIdentityUnfinishedWorkPayload> conditional;
    public SettingsIdentityUnfinishedWorkService(IPlatformServices platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var file = new EncryptedPrivateJsonFileStore(platform,
            Path.Combine(platform.Paths.ConfigDirectory, SettingsIdentityUnfinishedWorkContract.FileName),
            SettingsIdentityUnfinishedWorkContract.EncryptionKeyName, SettingsIdentityUnfinishedWorkContract.EncryptionContext, this);
        conditional = file.CreateConditionalDocument(this, SettingsIdentityUnfinishedWorkDocumentCodec.Codec,
            SettingsIdentityUnfinishedWorkContract.MaximumEncryptedFileBytes);
    }
    internal IConditionalDocumentStore<SettingsIdentityUnfinishedWorkPayload> Store => conditional.Store;
    internal bool IsConfiguredForCurrentProfile => conditional.IsConfiguredForCurrentProfile;
    public void ConfigureConditionalDocument(ProfileMutationDomain actualDomain, IProfileMutationParticipant actualParticipant)
        => conditional.Configure(actualDomain, actualParticipant);
}
