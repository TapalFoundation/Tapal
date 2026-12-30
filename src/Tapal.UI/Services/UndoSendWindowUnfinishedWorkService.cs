// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Abstractions.Recovery;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Core.Contracts;

namespace Tapal.App.Services;

// The product owns this named encrypted document. The existing common session,
// conditional history and authentic original storage binding own their behavior.
// An unconfigured binding is held; it never means an absent recovery document.
public sealed class UndoSendWindowUnfinishedWorkService
{
    private readonly EncryptedPrivateJsonFileStore.ConditionalDocument<FormRecoveryPayload<UndoSendWindowUnfinishedInput>> conditional;
    public UndoSendWindowUnfinishedWorkService(IPlatformServices platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var file = new EncryptedPrivateJsonFileStore(platform,
            Path.Combine(platform.Paths.ConfigDirectory, UndoSendWindowUnfinishedWorkContract.FileName),
            UndoSendWindowUnfinishedWorkContract.EncryptionKeyName, UndoSendWindowUnfinishedWorkContract.EncryptionContext, this);
        conditional = file.CreateConditionalDocument(this, UndoSendWindowUnfinishedWorkDocumentCodec.Codec,
            UndoSendWindowUnfinishedWorkContract.MaximumEncryptedFileBytes);
    }
    internal IConditionalDocumentStore<FormRecoveryPayload<UndoSendWindowUnfinishedInput>> Store => conditional.Store;
    internal bool IsConfiguredForCurrentProfile => conditional.IsConfiguredForCurrentProfile;
    public void ConfigureConditionalDocument(ProfileMutationDomain actualDomain, IProfileMutationParticipant actualParticipant)
        => conditional.Configure(actualDomain, actualParticipant);
}
