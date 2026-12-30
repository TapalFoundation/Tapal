// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal Foundation contributors.
namespace Tapal.App.Services;

// One original call's received tasks and observations, not a completion flag
// that grants storage/source authority or retires an unknown lower operation.
internal sealed class MailReplyWatchMutationObservation
{
    internal readonly ProfileDocumentMutationOwnership.MutationSettlement ProfileSettlement = new();
    internal readonly List<MailReplyWatchDocumentPublication> Publications = new();
    internal Task? FullTask;
    internal readonly List<Task<bool>> AdmissionTasks = new();
    internal bool LeaseAcquisitionEntered;
    internal Task<Tapal.Data.Store.ProfileOwnedDatabaseLease>? LeaseAcquisitionTask;
    internal Tapal.Data.Store.ProfileOwnedDatabaseLease? IssuedLease;
    internal Task? BodyTask;
    internal bool BodyReturned;
    internal object? Result;
    internal Exception? BodyFailure, ReportingFailure;
    internal bool WriteEntered;
    internal Task? WriteTask;
    internal bool WriteReturned;
    internal bool ReadbackEntered;
    internal Task? ReadbackTask;
    internal bool ReadbackReturned;
    internal bool RetirementEntered;
    internal Task? RetirementTask;
    internal bool RetirementReturned;
    internal Exception? RetirementFailure;
}

internal enum MailReplyWatchPublicationPurpose { LegacyMigration, Reminders, ReplyWatches, ReplyWatchProgress, PendingSentState, PendingSentActivation, TrackedSendPreparation, TrackedSendCriticalPhase, TrackedSendWatchChoice }
internal sealed class MailReplyWatchDocumentPublication(MailReplyWatchPublicationPurpose purpose)
{
    internal readonly MailReplyWatchPublicationPurpose Purpose = purpose;
    internal bool WriteEntered, WriteReturned, ReadbackEntered, ReadbackReturned;
    internal Task? WriteTask, ReadbackTask;
}
