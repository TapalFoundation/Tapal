// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalMessageToLocalNoteService? messageToLocalNoteService;

    internal TapalMessageToLocalNoteService LocalNoteService =>
        messageToLocalNoteService ??= new TapalMessageToLocalNoteService();

    public LocalNoteFromMailDraftState CreateLocalNoteDraftFromMessage(
        string databaseEpoch,
        MailSourceLifetimeClaim sourceMail,
        string? suggestedTitle,
        string? initialBody,
        bool includeAttachmentMetadataPreview = false) =>
        LocalNoteService.CreateDraftFromMessage(
            databaseEpoch, sourceMail, suggestedTitle, initialBody, includeAttachmentMetadataPreview);

    public LocalNoteSourceReturnDecision EvaluateLocalNoteSourceReturn(
        LocalNoteFromMailDraftState draft,
        MailSourceLifetimeClaim? currentStoreClaim) =>
        LocalNoteService.EvaluateReturnToSource(draft, currentStoreClaim);
}
