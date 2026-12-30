// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Abstractions.Persistence;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Core.Contracts;

namespace Tapal.App.Services;

// Product contract only; the sole original encrypted conditional adapter owns
// the physical producer, original queue/lifecycle/settlement and history wire.
public sealed class CalendarUnfinishedWorkService
{
    private readonly EncryptedPrivateJsonFileStore.ConditionalDocument<CalendarUnfinishedWorkPayload> conditional;
    public CalendarUnfinishedWorkService(IPlatformServices platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var file = new EncryptedPrivateJsonFileStore(platform,
            Path.Combine(platform.Paths.ConfigDirectory, CalendarUnfinishedWorkContract.FileName),
            CalendarUnfinishedWorkContract.EncryptionKeyName, CalendarUnfinishedWorkContract.EncryptionContext, this);
        conditional = file.CreateConditionalDocument(this, CalendarUnfinishedWorkDocumentCodec.Codec,
            CalendarUnfinishedWorkContract.MaximumEncryptedFileBytes);
    }
    internal IConditionalDocumentStore<CalendarUnfinishedWorkPayload> Store => conditional.Store;
    internal bool IsConfiguredForCurrentProfile => conditional.IsConfiguredForCurrentProfile;
    public void ConfigureConditionalDocument(ProfileMutationDomain actualDomain, IProfileMutationParticipant actualParticipant)
        => conditional.Configure(actualDomain, actualParticipant);
}
