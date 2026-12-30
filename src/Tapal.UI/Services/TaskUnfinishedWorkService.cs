// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Abstractions.Persistence;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Core.Contracts;

namespace Tapal.App.Services;

// Fixed Task product contract, using the sole original encrypted adapter.
public sealed class TaskUnfinishedWorkService
{
    private readonly EncryptedPrivateJsonFileStore.ConditionalDocument<TaskUnfinishedWorkPayload> conditional;
    public TaskUnfinishedWorkService(IPlatformServices platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var file = new EncryptedPrivateJsonFileStore(platform,
            Path.Combine(platform.Paths.ConfigDirectory, TaskUnfinishedWorkContract.FileName),
            TaskUnfinishedWorkContract.EncryptionKeyName, TaskUnfinishedWorkContract.EncryptionContext, this);
        conditional = file.CreateConditionalDocument(this, TaskUnfinishedWorkDocumentCodec.Codec,
            TaskUnfinishedWorkContract.MaximumEncryptedFileBytes);
    }
    internal IConditionalDocumentStore<TaskUnfinishedWorkPayload> Store => conditional.Store;
    internal bool IsConfiguredForCurrentProfile => conditional.IsConfiguredForCurrentProfile;
    public void ConfigureConditionalDocument(ProfileMutationDomain actualDomain, IProfileMutationParticipant actualParticipant)
        => conditional.Configure(actualDomain, actualParticipant);
}
