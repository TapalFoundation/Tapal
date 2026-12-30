// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Core.Recovery;

namespace Tapal.App.Services;

// This receiver stays in the original host. Portable data below is a copied
// description; it never creates a Task, participant or retired writer.
internal sealed class MailReminderDefaultsOriginalAction(
    long historicalOrdinal, MailReminderDefaultsActionKind kind,
    MailReminderDefaultsRawInput requestedRaw, long originalRawIntent,
    long originalContext, long snoozeAssignment, long followUpAssignment, long noteAssignment,
    long originalForwardStatusVersion, long originalSelectedStatusIntent, object? originalSelectedMessage)
{
    internal readonly long HistoricalOrdinal = historicalOrdinal;
    internal readonly MailReminderDefaultsActionKind Kind = kind;
    internal readonly MailReminderDefaultsRawInput RequestedRaw = requestedRaw;
    internal readonly long OriginalRawIntent = originalRawIntent;
    internal readonly long OriginalContext = originalContext;
    internal readonly long SnoozeAssignment = snoozeAssignment;
    internal readonly long FollowUpAssignment = followUpAssignment;
    internal readonly long NoteAssignment = noteAssignment;
    internal long LastOwnedForwardStatusVersion = originalForwardStatusVersion;
    internal readonly long OriginalSelectedStatusIntent = originalSelectedStatusIntent;
    internal readonly object? OriginalSelectedMessage = originalSelectedMessage;
    internal FormRecoverySession<MailReminderDefaultsUnfinishedInput>? Session;
    internal FormRecoverySession<MailReminderDefaultsUnfinishedInput>.OriginalAction? Frame;
    internal MailReminderDefaultsRawInput? BodyBackingRaw;
    internal MailReminderDefaultsParsedSaveRequest? ParsedSave;
    internal bool BodyEntered, RefusedBeforeProducer, ProducerInvocationEntered;
    internal bool DomainReturnObserved, FullReturnObserved;
    internal ProfileDocumentMutationOwnership.MutationSettlement? OriginalDomainSettlement;
    internal MailReminderPreferenceService.OriginalResetObservation? OriginalReset;
    internal Task<MailReminderPreferences>? ActualLowerTask;
    internal Task? ActualFullTask;
    internal MailReminderPreferences? ActualReturnedPreferences;
    internal Exception? BodyFailure, FullTailFailure, BookkeepingFailure;
    internal object? FirstUnarchivedFact;
    internal readonly List<object> OriginalFacts = new();
    internal readonly List<Exception> OriginalFailures = new();

    internal void RetainBeforeContinuation(object actualFact)
    {
        FirstUnarchivedFact ??= actualFact;
        try
        {
            OriginalFacts.Add(actualFact);
            if (ReferenceEquals(FirstUnarchivedFact, actualFact)) FirstUnarchivedFact = null;
        }
        catch (Exception error)
        {
            BookkeepingFailure ??= error;
            throw;
        }
    }

    internal ProfileDocumentMutationOwnership.MutationSettlement RetainLowerSettlement()
    {
        if (OriginalDomainSettlement is not null || OriginalReset is not null)
            throw new InvalidOperationException("This original reminder action already owns its lower settlement.");
        var actual = OriginalDomainSettlement = new();
        RetainBeforeContinuation(actual);
        return actual;
    }

    internal MailReminderPreferenceService.OriginalResetObservation RetainResetObservation()
    {
        if (Kind != MailReminderDefaultsActionKind.Reset || OriginalDomainSettlement is not null || OriginalReset is not null)
            throw new InvalidOperationException("This original reminder Reset cannot replace its outer or nested Save receiver.");
        var actual = OriginalReset = new();
        RetainBeforeContinuation(actual);
        return actual;
    }

    internal void RecordFailure(Exception error, bool fullTail)
    {
        if (fullTail) FullTailFailure ??= error;
        else BodyFailure ??= error;
        try { OriginalFailures.Add(error); }
        catch (Exception reporting)
        {
            BookkeepingFailure ??= reporting;
        }
    }

    internal MailReminderDefaultsActionObservation Describe()
    {
        var outer = OriginalReset?.Outer ?? OriginalDomainSettlement;
        var nested = OriginalReset;
        return new(HistoricalOrdinal, Kind, RequestedRaw, BodyBackingRaw, ParsedSave,
            BodyEntered, RefusedBeforeProducer, ProducerInvocationEntered,
            DomainReturnObserved, ActualReturnedPreferences, FullReturnObserved,
            BodyFailure is not null || FullTailFailure is not null || BookkeepingFailure is not null ||
                nested?.NestedBodyFailure is not null,
            outer is not null, outer?.ManagedWriterRetirementConfirmed == true,
            nested?.NestedSaveInvocationEntered == true, nested?.NestedReturnObserved == true,
            nested?.ActualNestedReturn, nested is not null, nested?.NestedSave.ManagedWriterRetirementConfirmed == true);
    }
}
