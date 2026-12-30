// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Core.Recovery;
using Innvt.Framework.Core.Lifetime;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{

// One App-owned original request receiver. It starts no producer and owns no
// file/SQL/profile/native permission. The original host and used shared session
// retain it before callbacks, then retain the real full/lower Tasks before any
// await. Only the final portable projection is serialized.
private sealed class MailRulesEditorOriginalAction
{
    internal MailRulesEditorOriginalAction(object originalHost, MailRuleService actualRuleOwner,
        long historicalSequence, MailRulesEditorOriginalOperation operation, MailRulesEditorRawInput inputAtAdmission)
    {
        ArgumentNullException.ThrowIfNull(originalHost);
        ArgumentNullException.ThrowIfNull(actualRuleOwner);
        ArgumentNullException.ThrowIfNull(inputAtAdmission);
        if (historicalSequence <= 0 || !Enum.IsDefined(operation))
            throw new ArgumentException("Retain the complete original Rules request before admission.");
        OriginalHost = originalHost; ActualRuleOwner = actualRuleOwner;
        HistoricalSequence = historicalSequence; Operation = operation; InputAtAdmission = inputAtAdmission;
    }
    internal object OriginalHost { get; }
    internal MailRuleService ActualRuleOwner { get; }
    internal long HistoricalSequence { get; }
    internal MailRulesEditorOriginalOperation Operation { get; }
    internal MailRulesEditorRawInput InputAtAdmission { get; }
    internal FormRecoverySession<MailRulesEditorUnfinishedInput>.OriginalAction? SharedAction { get; private set; }
    internal FormRecoverySession<MailRulesEditorUnfinishedInput>? OriginalSession { get; private set; }
    internal MailRulesEditorOriginalEntry? OriginalEntry { get; private set; }
    internal OperationAdmission.Reservation? OriginalAdmission { get; private set; }
    internal bool OriginalAdmissionBindEntered { get; private set; }
    internal bool OriginalAdmissionBindReturned { get; private set; }
    internal Exception? OriginalAdmissionBindingFailure { get; private set; }
    internal Exception? OriginalAdmissionAbandonFailure { get; private set; }
    internal void RetainOriginalAdmission(OperationAdmission.Reservation actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (OriginalAdmission is not null) throw new InvalidOperationException("Keep the same original Rules reservation.");
        OriginalAdmission = actual;
    }
    internal void BindOriginalAdmission(Task actual)
    {
        if (!ReferenceEquals(actual, ActualFullActionTask) || OriginalAdmission is null || OriginalAdmissionBindEntered)
            throw new InvalidOperationException("Bind the retained original reservation to its actual encompassing Task once.");
        OriginalAdmissionBindEntered = true;
        try { OriginalAdmission.Bind(actual); OriginalAdmissionBindReturned = true; }
        catch (Exception error) { OriginalAdmissionBindingFailure ??= error; throw; }
    }
    internal void AbandonOriginalAdmissionBeforeTask()
    {
        if (ActualFullActionTask is not null || OriginalAdmission is null)
            throw new InvalidOperationException("An actual Rules Task cannot be abandoned as before invocation.");
        try { OriginalAdmission.AbandonBeforeTask(); }
        catch (Exception error) { OriginalAdmissionAbandonFailure ??= error; throw; }
    }
    internal bool OriginalBodyInvocationEntered { get; set; }
    internal Exception? OriginalBodyInvocationFailure { get; set; }
    internal Task? ActualOriginalBodyTask { get; private set; }
    internal Task? FirstConflictingBodyTask { get; private set; }
    internal bool OriginalCoreInvocationEntered { get; set; }
    internal Exception? OriginalCoreInvocationFailure { get; set; }
    internal Task? ActualOriginalCoreTask { get; private set; }
    internal Task? FirstConflictingCoreTask { get; private set; }
    internal void RetainOriginalCoreTask(Task actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualOriginalCoreTask is null) ActualOriginalCoreTask = actual;
        else if (!ReferenceEquals(ActualOriginalCoreTask, actual))
        { FirstConflictingCoreTask ??= actual; throw new InvalidOperationException("Keep the exact original Rules core Task before its await."); }
    }
    private readonly List<(Task ActualTask, Exception Failure)> originalGraphFailures = new();
    internal IReadOnlyList<(Task ActualTask, Exception Failure)> OriginalGraphFailures => originalGraphFailures;
    internal (Task ActualTask, Exception Failure)? FirstUnarchivedGraphFailure { get; private set; }
    internal Exception? OriginalGraphArchiveFailure { get; private set; }

    internal void RetainOriginalEntry(MailRulesEditorOriginalEntry actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (OriginalEntry is not null) throw new InvalidOperationException("Keep the original Rules entry once.");
        OriginalEntry = actual;
    }
    internal void RetainOriginalBodyTask(Task actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualOriginalBodyTask is null) ActualOriginalBodyTask = actual;
        else if (!ReferenceEquals(ActualOriginalBodyTask, actual))
        { FirstConflictingBodyTask ??= actual; throw new InvalidOperationException("Keep both actual Rules body Tasks."); }
    }
    // Direct first custody precedes allocation. Reporting must never stop the
    // encompassing owner from joining the next actually reached child Task.
    internal void RetainOriginalGraphFailure(Task actual, Exception failure)
    {
        OriginalActionFailure ??= failure;
        FirstUnarchivedGraphFailure ??= (actual, failure);
        try
        {
            originalGraphFailures.Add((actual, failure));
            if (FirstUnarchivedGraphFailure is { } held && ReferenceEquals(held.ActualTask, actual) &&
                ReferenceEquals(held.Failure, failure)) FirstUnarchivedGraphFailure = null;
        }
        catch (Exception reporting)
        {
            OriginalGraphArchiveFailure ??= reporting;
            OriginalRetirementObservationFailure ??= reporting;
        }
    }
    private readonly List<MailRulesEditorOriginalLoad> originalNestedLoads = new();
    internal IReadOnlyList<MailRulesEditorOriginalLoad> ActualOriginalNestedLoads => originalNestedLoads;
    internal MailRulesEditorOriginalLoad? FirstUnarchivedNestedLoad { get; private set; }

    internal void RetainOriginalNestedLoad(MailRulesEditorOriginalLoad actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (!ReferenceEquals(actual.OriginalParent, this) || originalNestedLoads.Any(prior => ReferenceEquals(prior, actual)))
            throw new InvalidOperationException("A later Rules reload cannot replace the original action’s own child.");
        FirstUnarchivedNestedLoad ??= actual;
        try
        {
            originalNestedLoads.Add(actual);
            if (ReferenceEquals(FirstUnarchivedNestedLoad, actual)) FirstUnarchivedNestedLoad = null;
        }
        catch (Exception error) { ObserveRetirementObservationFailure(error); throw; }
    }
    internal Task? ActualFullActionTask { get; private set; }
    internal Task? FirstConflictingFullTask { get; private set; }
    internal bool OriginalImportInvocationEntered { get; private set; }
    internal bool OriginalImportReturnObserved { get; private set; }
    internal Task<MailRuleImportExportResult?>? ActualImportTask { get; private set; }
    internal MailRuleImportExportResult? ActualImportReturn { get; private set; }
    internal Exception? OriginalImportFailure { get; private set; }
    internal Task<NativeRulesAttemptResult>? ActualNativeAttemptTask { get; private set; }
    internal Task? ActualNativeRunnerTask { get; private set; }
    internal void RetainNativeAttempt(Task<NativeRulesAttemptResult> actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualNativeAttemptTask is not null) throw new InvalidOperationException("Keep the original native attempt promise.");
        ActualNativeAttemptTask = actual;
    }
    internal void RetainNativeRunner(Task actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualNativeRunnerTask is not null) throw new InvalidOperationException("Keep the original native encompassing runner.");
        ActualNativeRunnerTask = actual;
    }
    internal void RetainImportRequest(MailRuleMutationSnapshot? expected)
    {
        if (Operation != MailRulesEditorOriginalOperation.Import || !BodyEntered || OriginalDocumentSettlement is not null)
            throw new InvalidOperationException("Capture the original import before its service invocation.");
        ActualExpectedDocument = expected;
        ExpectedDocumentDescription = MailRulesEditorDescriptionCopies.Document(expected is null
            ? new(MailRulesDocumentDescriptionKind.MissingReturned, null, null, null)
            : new(MailRulesDocumentDescriptionKind.DocumentReturned, expected.Generation, expected.Fingerprint, expected.Rules));
        OriginalDocumentSettlement = new();
    }
    internal void ObserveImportEntry() => OriginalImportInvocationEntered = true;
    internal void RetainImportTask(Task<MailRuleImportExportResult?> actual) => ActualImportTask = actual;
    internal void ObserveImportReturn(MailRuleImportExportResult? returned)
    { ActualImportReturn = returned; OriginalImportReturnObserved = true; }
    internal void ObserveImportFailure(Exception error) => OriginalImportFailure ??= error;
    internal Task<bool>? ActualPublicationTask { get; private set; }
    internal Task<bool>? FirstConflictingPublicationTask { get; private set; }
    internal MailRuleMutationSnapshot? ActualExpectedDocument { get; private set; }
    internal MailRulesDocumentDescription? ExpectedDocumentDescription { get; private set; }
    internal IReadOnlyList<MailRuleDefinition>? ActualProposedRules { get; private set; }
    internal IReadOnlyList<string>? ActualTouchedIds { get; private set; }
    internal string? OriginalGeneratedRuleId { get; private set; }
    internal ProfileDocumentMutationOwnership.MutationSettlement? OriginalDocumentSettlement { get; private set; }
    internal bool? ActualPublicationReturn { get; private set; }
    // Retain the actual existing Apply capture/producer, not a second writer or journal.
    internal OriginalRulesPublicApplyCapture? ActualOriginalApplyCapture { get; private set; }
    internal OriginalRulesEffectProducer? ActualOriginalEffectProducer { get; private set; }
    internal MailRulesApplyOperationLease? ActualOriginalApplyOperation => ActualOriginalApplyCapture?.Original.Operation;
    internal Task<RuleOriginalApplyResult>? ActualOriginalApplyWriter => ActualOriginalEffectProducer?.ActualWriter;
    internal Task<OriginalRulesPreparedSource>? ActualOriginalPreparationTask { get; private set; }
    internal Task<OriginalRulesPreparedSource>? FirstConflictingPreparationTask { get; private set; }
    internal MailRulesApplyResultLedger.OriginalCaptureOutcomeSlot? ActualOriginalCaptureSlot { get; private set; }
    internal Task<RuleOriginalPreviewCaptureResult>? ActualOriginalCaptureTask { get; private set; }
    internal Task<RuleOriginalPreviewCaptureResult>? FirstConflictingCaptureTask { get; private set; }
    internal RuleOriginalPreviewCaptureResult? ActualOriginalCaptureReturn { get; private set; }
    internal RuleOriginalPreviewCaptureResult? FirstConflictingCaptureReturn { get; private set; }
    internal bool OriginalCaptureInvocationEntered { get; private set; }
    internal bool OriginalPreparationOwnersRequired { get; private set; }
    internal MailRuleDocumentAdmission? ActualOriginalPreparationDocument { get; private set; }
    internal IRetainedMailRuleDocumentOperation? ActualOriginalPreparationDocumentOperation { get; private set; }
    internal bool CaptureOperationDisposeEntered { get; private set; }
    internal bool CaptureOperationDisposeReturned { get; private set; }
    internal Exception? CaptureOperationRetirementFailure { get; private set; }
    internal bool CaptureDocumentDisposeEntered { get; private set; }
    internal ValueTask? ActualOriginalPreparationDocumentDispose { get; private set; }
    internal bool CaptureDocumentDisposeReturned { get; private set; }
    internal Exception? CaptureDocumentRetirementFailure { get; private set; }
    internal IQueueCreationIdentityAdmission? ActualOriginalPreparationAccountWriter { get; private set; }
    internal IDisposable? ActualOriginalPreparationAccountOperation { get; private set; }
    internal bool PreparationAccountOperationDisposeEntered { get; private set; }
    internal bool PreparationAccountOperationDisposeReturned { get; private set; }
    internal Exception? PreparationAccountOperationRetirementFailure { get; private set; }
    internal bool PreparationAccountWriterDisposeEntered { get; private set; }
    internal ValueTask? ActualOriginalPreparationAccountWriterDispose { get; private set; }
    internal bool PreparationAccountWriterDisposeReturned { get; private set; }
    internal Exception? PreparationAccountWriterRetirementFailure { get; private set; }
    internal bool OriginalPreparationTransferredToEffect { get; private set; }
    internal bool OriginalPreparationOwnersObserved => OriginalPreparationOwnersRequired &&
        OriginalRetirementObservationFailure is null &&
        (ActualOriginalApplyCloseTask is not null ? OriginalApplyOwnersRetirementObserved :

        ActualFullActionTask is { IsCompleted: true } && ActualOriginalPreparationTask is { IsCompleted: true } &&
        CaptureDocumentDisposeReturned && CaptureDocumentRetirementFailure is null &&
        (ActualOriginalPreparationDocumentOperation is null || CaptureOperationDisposeReturned) &&
        CaptureOperationRetirementFailure is null &&
        (ActualOriginalPreparationAccountOperation is null || PreparationAccountOperationDisposeReturned) &&
        PreparationAccountOperationRetirementFailure is null &&
        (ActualOriginalPreparationAccountWriter is null || PreparationAccountWriterDisposeReturned) &&
        PreparationAccountWriterRetirementFailure is null);

    internal RuleOriginalApplyResult? ActualOriginalApplyReturn { get; private set; }
    internal RuleOriginalApplyResult? FirstConflictingApplyReturn { get; private set; }
    internal Exception? OriginalActionFailure { get; private set; }
    internal Exception? OriginalPublicationFailure { get; private set; }
    internal Exception? OriginalRetirementObservationFailure { get; private set; }
    internal bool BodyEntered { get; private set; }
    internal bool BodyReturned { get; private set; }
    internal bool GenuineBeforeBodyRefusal { get; private set; }
    internal bool PublicationEntered { get; private set; }
    internal bool ManagedDocumentRetirementObserved { get; private set; }
    internal bool OriginalApplyOwnersRetirementRequired { get; private set; }
    internal Task<OriginalMailRulesCloseSettlement>? ActualOriginalApplyCloseTask { get; private set; }
    internal Task<OriginalMailRulesCloseSettlement>? FirstConflictingApplyCloseTask { get; private set; }
    internal OriginalMailRulesCloseSettlement? ActualOriginalApplyCloseReturn { get; private set; }
    internal OriginalMailRulesCloseSettlement? FirstConflictingApplyCloseReturn { get; private set; }
    internal bool OriginalApplyOwnersRetirementObserved => OriginalApplyOwnersRetirementRequired &&
        ActualFullActionTask is { IsCompleted: true } &&
        ActualOriginalApplyCloseTask is { IsCompletedSuccessfully: true } close &&
        ReferenceEquals(close.Result, ActualOriginalApplyCloseReturn) &&
        ActualOriginalApplyCloseReturn is { AllOwnerRetirementsAttempted: true,
            OwnerRetirementFailed: false, IsEndAcknowledged: true };

    internal void RetainSharedAction(FormRecoverySession<MailRulesEditorUnfinishedInput> session,
        FormRecoverySession<MailRulesEditorUnfinishedInput>.OriginalAction frame)
    {
        ArgumentNullException.ThrowIfNull(session); ArgumentNullException.ThrowIfNull(frame);
        if (SharedAction is not null || OriginalSession is not null || OriginalEntry is null ||
            !ReferenceEquals(frame.OriginalReceiver, this))
            throw new InvalidOperationException("The original Rules action frame and session cannot be replaced.");
        OriginalSession = session; SharedAction = frame;
    }
    internal void RetainFullTask(Task actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualFullActionTask is null) ActualFullActionTask = actual;
        else if (!ReferenceEquals(ActualFullActionTask, actual))
        { FirstConflictingFullTask ??= actual; throw new InvalidOperationException("Keep both conflicting original Rules Tasks."); }
    }
    internal void ObserveBodyEntry()
    {
        if (BodyEntered || GenuineBeforeBodyRefusal)
            throw new InvalidOperationException("A recovered Rules description cannot replay its original body.");
        BodyEntered = true;
    }
    internal void ObserveBodyReturn() => BodyReturned = true;
    internal void ObserveBeforeBodyRefusal()
    {
        if (BodyEntered || PublicationEntered || ActualPublicationTask is not null)
            throw new InvalidOperationException("An entered producer cannot be described as refused before entry.");
        GenuineBeforeBodyRefusal = true;
    }
    internal void RetainPublicationRequest(MailRuleMutationSnapshot? actualExpected,
        MailRulesDocumentDescription capturedExpectedDescription, IReadOnlyList<MailRuleDefinition> actualProposed,
        IReadOnlyList<string> actualTouchedIds, string? originalGeneratedId)
    {
        ArgumentNullException.ThrowIfNull(capturedExpectedDescription);
        ArgumentNullException.ThrowIfNull(actualProposed);
        ArgumentNullException.ThrowIfNull(actualTouchedIds);
        if (OriginalDocumentSettlement is not null || PublicationEntered || !BodyEntered)
            throw new InvalidOperationException("Retain the original publication request once before its producer.");
        ActualExpectedDocument = actualExpected; ExpectedDocumentDescription = capturedExpectedDescription;
        ActualProposedRules = actualProposed; ActualTouchedIds = actualTouchedIds;
        OriginalGeneratedRuleId = originalGeneratedId;
        OriginalDocumentSettlement = new(); // retained before original lower admission or invocation
    }
    internal void ObservePublicationEntry()
    {
        if (PublicationEntered || OriginalDocumentSettlement is null || !BodyEntered)
            throw new InvalidOperationException("Original publication entry must not be inferred from a later Task.");
        PublicationEntered = true; // before invocation, including synchronous failure without returned Task
    }
    internal void RetainPublicationTask(Task<bool> actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualPublicationTask is null) ActualPublicationTask = actual;
        else if (!ReferenceEquals(ActualPublicationTask, actual))
        { FirstConflictingPublicationTask ??= actual; throw new InvalidOperationException("Keep both conflicting original Rules publication Tasks."); }
        if (!PublicationEntered) throw new InvalidOperationException("Keep original invocation distinct from a returned Task.");
    }
    internal void ObservePublicationReturn(bool returned)
    {
        if (ActualPublicationTask is null || ActualPublicationReturn is not null)
            throw new InvalidOperationException("Keep one original returned bool distinct from any later reload.");
        ActualPublicationReturn = returned;
    }
    internal void ObserveManagedDocumentRetirement()
    {
        try { ManagedDocumentRetirementObserved = (PublicationEntered || OriginalImportInvocationEntered) &&
            OriginalDocumentSettlement is { } actual && actual.ManagedWriterRetirementConfirmed; }
        catch (Exception error) { OriginalRetirementObservationFailure ??= error; throw; }
    }
    internal void ObserveApplyOwnerEntry()
    {
        if (Operation != MailRulesEditorOriginalOperation.Apply || !BodyEntered || OriginalApplyOwnersRetirementRequired)
            throw new InvalidOperationException("Only the original Apply may describe its actual reached effect owners.");
        OriginalApplyOwnersRetirementRequired = true;
    }
    // Retain the genuine existing original close Task and typed settlement,
    // rather than accepting a detached bool, synthetic retirement or a matching
    // later read. The original caller must preserve the exact operation/flight
    // correspondence when retaining this Task. No close is invoked here.
    internal void RetainOriginalApplyCloseTask(Task<OriginalMailRulesCloseSettlement> actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualOriginalApplyCloseTask is null) ActualOriginalApplyCloseTask = actual;
        else if (!ReferenceEquals(ActualOriginalApplyCloseTask, actual))
        { FirstConflictingApplyCloseTask ??= actual; throw new InvalidOperationException("Keep both actual original Rules close Tasks."); }
        if (!OriginalApplyOwnersRetirementRequired)
            throw new InvalidOperationException("An imported description cannot supply its original close Task.");
    }
    internal void ObserveOriginalApplyCloseReturn(OriginalMailRulesCloseSettlement actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualOriginalApplyCloseReturn is null) ActualOriginalApplyCloseReturn = actual;
        else if (!ReferenceEquals(ActualOriginalApplyCloseReturn, actual))
        { FirstConflictingApplyCloseReturn ??= actual; throw new InvalidOperationException("Keep both genuine original Rules close returns."); }
        if (ActualOriginalApplyCloseTask is null)
            throw new InvalidOperationException("Keep a typed original close return distinct from later cleanup guesses.");
    }
    internal void RetainOriginalApplyCapture(OriginalRulesPublicApplyCapture actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (Operation != MailRulesEditorOriginalOperation.Apply || ActualOriginalApplyCapture is not null)
            throw new InvalidOperationException("Keep the original Apply capture before announcement and invocation.");
        ActualOriginalApplyCapture = actual;
    }
    internal void RetainOriginalEffectProducer(OriginalRulesEffectProducer actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (Operation != MailRulesEditorOriginalOperation.Apply || ActualOriginalApplyCapture is not { } capture ||
            !ReferenceEquals(actual.Original, capture.Original) || !ReferenceEquals(actual.Context, capture.Effect) ||
            ActualOriginalEffectProducer is not null)
            throw new InvalidOperationException("Keep the exact existing Rules producer belonging to the original captured Apply.");
        ActualOriginalEffectProducer = actual; // retained before its original native/child/store producer enters
    }
    internal void ObserveOriginalApplyReturn(RuleOriginalApplyResult actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualOriginalApplyReturn is null) ActualOriginalApplyReturn = actual;
        else if (!ReferenceEquals(ActualOriginalApplyReturn, actual))
        { FirstConflictingApplyReturn ??= actual; throw new InvalidOperationException("Keep both actual original Apply result observations."); }
        if (Operation != MailRulesEditorOriginalOperation.Apply || !OriginalApplyOwnersRetirementRequired ||
            ActualOriginalEffectProducer is not { } producer ||
            !ReferenceEquals(producer.Outcome.KnownResult, actual) || producer.ActualWriter is null)
            throw new InvalidOperationException("Only the retained actual existing Apply writer supplies its original returned result.");
    }
    internal void RetainOriginalPreparationTask(Task<OriginalRulesPreparedSource> actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualOriginalPreparationTask is null) ActualOriginalPreparationTask = actual;
        else if (!ReferenceEquals(ActualOriginalPreparationTask, actual))
        { FirstConflictingPreparationTask ??= actual; throw new InvalidOperationException("Keep both actual original Rules preparation Tasks."); }
    }
    internal void RetainOriginalPreparationDocument(MailRuleDocumentAdmission actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualOriginalApplyCapture is null || ActualOriginalPreparationDocument is not null)
            throw new InvalidOperationException("Only the same original no-effect branch may retain its admitted document.");
        ActualOriginalPreparationDocument = actual;
        OriginalPreparationOwnersRequired = true;
    }
    internal void RetainOriginalPreparationDocumentOperation(IRetainedMailRuleDocumentOperation actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualOriginalPreparationDocument is null || ActualOriginalPreparationDocumentOperation is not null)
            throw new InvalidOperationException("Keep one actual retained operation belonging to the original no-effect document.");
        ActualOriginalPreparationDocumentOperation = actual;
    }
    internal void ObserveOriginalPreparationDocumentOperationDisposeEntry(IRetainedMailRuleDocumentOperation actual)
    {
        if (!ReferenceEquals(actual, ActualOriginalPreparationDocumentOperation) || CaptureOperationDisposeEntered)
            throw new InvalidOperationException("No later operation may supply the original Dispose observation.");
        CaptureOperationDisposeEntered = true;
    }
    internal void ObserveOriginalPreparationDocumentOperationDisposeReturn() => CaptureOperationDisposeReturned = true;
    internal void ObserveOriginalPreparationDocumentOperationDisposeFailure(Exception error) => CaptureOperationRetirementFailure ??= error;
    internal void ObserveOriginalPreparationDocumentDisposeEntry(MailRuleDocumentAdmission actual)
    {
        if (!ReferenceEquals(actual, ActualOriginalPreparationDocument) || CaptureDocumentDisposeEntered)
            throw new InvalidOperationException("No later document may supply the original DisposeAsync observation.");
        CaptureDocumentDisposeEntered = true;
    }
    internal void RetainOriginalPreparationDocumentDispose(ValueTask actual)
    {
        if (!CaptureDocumentDisposeEntered || ActualOriginalPreparationDocumentDispose is not null)
            throw new InvalidOperationException("Keep the single genuine DisposeAsync return before awaiting it.");
        ActualOriginalPreparationDocumentDispose = actual;
    }
    internal void ObserveOriginalPreparationDocumentDisposeReturn() => CaptureDocumentDisposeReturned = true;
    internal void ObserveOriginalPreparationDocumentDisposeFailure(Exception error) => CaptureDocumentRetirementFailure ??= error;
    internal void RetainOriginalPreparationAccountWriter(IQueueCreationIdentityAdmission actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualOriginalApplyCapture is null || ActualOriginalPreparationAccountWriter is not null)
            throw new InvalidOperationException("Keep the actual account writer reached by the same original preparation.");
        ActualOriginalPreparationAccountWriter = actual; OriginalPreparationOwnersRequired = true;
    }
    internal void RetainOriginalPreparationAccountOperation(IDisposable actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualOriginalPreparationAccountWriter is null || ActualOriginalPreparationAccountOperation is not null)
            throw new InvalidOperationException("Keep the actual account operation retained by the same preparation.");
        ActualOriginalPreparationAccountOperation = actual;
    }
    internal void ObserveOriginalPreparationAccountOperationDisposeEntry(IDisposable actual)
    {
        if (!ReferenceEquals(actual, ActualOriginalPreparationAccountOperation) || PreparationAccountOperationDisposeEntered)
            throw new InvalidOperationException("No later operation may supply original account cleanup.");
        PreparationAccountOperationDisposeEntered = true;
    }
    internal void ObserveOriginalPreparationAccountOperationDisposeReturn() => PreparationAccountOperationDisposeReturned = true;
    internal void ObserveOriginalPreparationAccountOperationDisposeFailure(Exception error) => PreparationAccountOperationRetirementFailure ??= error;
    internal void ObserveOriginalPreparationAccountWriterDisposeEntry(IQueueCreationIdentityAdmission actual)
    {
        if (!ReferenceEquals(actual, ActualOriginalPreparationAccountWriter) || PreparationAccountWriterDisposeEntered)
            throw new InvalidOperationException("No later writer may supply original account cleanup.");
        PreparationAccountWriterDisposeEntered = true;
    }
    internal void RetainOriginalPreparationAccountWriterDispose(ValueTask actual)
    {
        if (!PreparationAccountWriterDisposeEntered || ActualOriginalPreparationAccountWriterDispose is not null)
            throw new InvalidOperationException("Keep the actual account DisposeAsync return before its single await.");
        ActualOriginalPreparationAccountWriterDispose = actual;
    }
    internal void ObserveOriginalPreparationAccountWriterDisposeReturn() => PreparationAccountWriterDisposeReturned = true;
    internal void ObserveOriginalPreparationAccountWriterDisposeFailure(Exception error) => PreparationAccountWriterRetirementFailure ??= error;
    internal void RetainOriginalPreparationTransfer(OriginalRulesEffectOwners actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (OriginalPreparationTransferredToEffect || !ReferenceEquals(actual.Document, ActualOriginalPreparationDocument) ||
            !ReferenceEquals(actual.DocumentOperation, ActualOriginalPreparationDocumentOperation) ||
            !ReferenceEquals(actual.AccountWriter, ActualOriginalPreparationAccountWriter) ||
            !ReferenceEquals(actual.AccountOperation, ActualOriginalPreparationAccountOperation))
            throw new InvalidOperationException("Only the actual four original admissions transfer to the existing effect owner.");
        OriginalPreparationTransferredToEffect = true;
    }
    internal void ObserveOriginalPreparationOperationDisposeEntry(IDisposable actual, bool isAccount)
    {
        if (isAccount) ObserveOriginalPreparationAccountOperationDisposeEntry(actual);
        else if (actual is IRetainedMailRuleDocumentOperation document) ObserveOriginalPreparationDocumentOperationDisposeEntry(document);
        else throw new InvalidOperationException("Keep the original Rules operation type and identity.");
    }
    internal void ObserveOriginalPreparationOperationDisposeReturn(bool isAccount)
    {
        if (isAccount) ObserveOriginalPreparationAccountOperationDisposeReturn();
        else ObserveOriginalPreparationDocumentOperationDisposeReturn();
    }
    internal void ObserveOriginalPreparationOperationDisposeFailure(Exception error, bool isAccount)
    {
        if (isAccount) ObserveOriginalPreparationAccountOperationDisposeFailure(error);
        else ObserveOriginalPreparationDocumentOperationDisposeFailure(error);
    }
    internal void ObserveOriginalPreparationAdmissionDisposeEntry(IAsyncDisposable actual, bool isAccount)
    {
        if (isAccount && actual is IQueueCreationIdentityAdmission account) ObserveOriginalPreparationAccountWriterDisposeEntry(account);
        else if (!isAccount && actual is MailRuleDocumentAdmission document) ObserveOriginalPreparationDocumentDisposeEntry(document);
        else throw new InvalidOperationException("Keep the original Rules admission type and identity.");
    }
    internal void RetainOriginalPreparationAdmissionDispose(ValueTask actual, bool isAccount)
    {
        if (isAccount) RetainOriginalPreparationAccountWriterDispose(actual);
        else RetainOriginalPreparationDocumentDispose(actual);
    }
    internal void ObserveOriginalPreparationAdmissionDisposeReturn(bool isAccount)
    {
        if (isAccount) ObserveOriginalPreparationAccountWriterDisposeReturn();
        else ObserveOriginalPreparationDocumentDisposeReturn();
    }
    internal void ObserveOriginalPreparationAdmissionDisposeFailure(Exception error, bool isAccount)
    {
        if (isAccount) ObserveOriginalPreparationAccountWriterDisposeFailure(error);
        else ObserveOriginalPreparationDocumentDisposeFailure(error);
    }
    internal void RetainOriginalCaptureSlot(MailRulesApplyResultLedger.OriginalCaptureOutcomeSlot actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualOriginalApplyCapture is not { } capture || ActualOriginalCaptureSlot is not null ||
            actual.OperationId != capture.Original.Operation.Id || actual.ExecutionId != capture.Original.ExecutionId)
            throw new InvalidOperationException("Retain the actual existing no-effect slot belonging to this captured Apply.");
        ActualOriginalCaptureSlot = actual;
    }
    internal void ObserveOriginalCaptureInvocationEntry()
    {
        if (ActualOriginalCaptureSlot is null || OriginalCaptureInvocationEntered)
            throw new InvalidOperationException("Keep invocation entry separate from a returned no-effect Task.");
        OriginalCaptureInvocationEntered = true;
    }
    internal void RetainOriginalCaptureTask(Task<RuleOriginalPreviewCaptureResult> actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualOriginalCaptureTask is null) ActualOriginalCaptureTask = actual;
        else if (!ReferenceEquals(ActualOriginalCaptureTask, actual))
        { FirstConflictingCaptureTask ??= actual; throw new InvalidOperationException("Keep both actual original no-effect Tasks."); }
        if (!OriginalCaptureInvocationEntered) throw new InvalidOperationException("A returned Task cannot manufacture original entry.");
    }
    internal void ObserveOriginalCaptureReturn(RuleOriginalPreviewCaptureResult actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ActualOriginalCaptureReturn is null) ActualOriginalCaptureReturn = actual;
        else if (!ReferenceEquals(ActualOriginalCaptureReturn, actual))
        { FirstConflictingCaptureReturn ??= actual; throw new InvalidOperationException("Keep both actual original no-effect results."); }
        if (ActualOriginalCaptureTask is null || ActualOriginalCaptureSlot is null ||
            !ReferenceEquals(ActualOriginalCaptureSlot.KnownResult, actual) ||
            ActualOriginalApplyCapture is not { } capture || !IsExactOriginalRulesPublicCapture(capture, ActualOriginalCaptureSlot))
            throw new InvalidOperationException("Only the same original slot/Task may supply descriptive capture truth.");
    }
    private MailRulesEditorPreviewCaptureDescription? CopyOriginalCaptureReturn()
    {
        if (ActualOriginalCaptureReturn is not { } actual) return null;
        var bytes = actual.Capture.CopyBytes();
        try { return new(actual.ExecutionId, actual.DatabaseEpoch, actual.JournalHeadRevision,
            actual.RequestFingerprint, actual.CaptureSha256, actual.Disposition,
            RuleOriginalEncodedPreviewCapture.FormatVersion, actual.Capture.DocumentGeneration,
            actual.Capture.DocumentFingerprint, actual.Capture.WholeReason, Convert.ToBase64String(bytes)); }
        finally { Array.Clear(bytes); }
    }
    internal void ObserveActionFailure(Exception error) => OriginalActionFailure ??= error;
    internal void ObservePublicationFailure(Exception error) => OriginalPublicationFailure ??= error;
    internal void ObserveRetirementObservationFailure(Exception error) => OriginalRetirementObservationFailure ??= error;

    // The full strict payload capture must deep-copy these named App/domain
    // records and every nested list; it must never inspect this live receiver
    // while decoding or use an imported observation as an actual domain return.
    internal MailRulesEditorSubmittedAction CopyPortableObservation() => new(
        HistoricalSequence, Operation, InputAtAdmission,
        GenuineBeforeBodyRefusal ? MailRulesEditorOriginalBodyObservation.RefusedBeforeBody :
            !BodyEntered ? MailRulesEditorOriginalBodyObservation.NotEntered :
            BodyReturned ? MailRulesEditorOriginalBodyObservation.BodyReturned :
            MailRulesEditorOriginalBodyObservation.EnteredOutcomeUnknown,
        !PublicationEntered ? MailRulesEditorDocumentPublicationObservation.NotInvoked :
            ActualPublicationReturn is true ? MailRulesEditorDocumentPublicationObservation.ProposedReplacementReturned :
            ActualPublicationReturn is false ? MailRulesEditorDocumentPublicationObservation.ExpectedDocumentMismatchReturned :
            MailRulesEditorDocumentPublicationObservation.EnteredOutcomeUnknown,
        new(PublicationEntered || OriginalImportInvocationEntered, ManagedDocumentRetirementObserved,
            OriginalApplyOwnersRetirementRequired, OriginalApplyOwnersRetirementObserved,
            OriginalPreparationOwnersRequired, OriginalPreparationOwnersObserved),
        ExpectedDocumentDescription, ActualProposedRules, ActualTouchedIds,
        OriginalGeneratedRuleId, ActualOriginalApplyReturn, CopyOriginalCaptureReturn(),
        ActualFullActionTask is { IsCompletedSuccessfully: true },
        ActualFullActionTask is { IsFaulted: true } or { IsCanceled: true } ||
            OriginalActionFailure is not null || OriginalPublicationFailure is not null ||
            OriginalCoreInvocationFailure is not null || OriginalCoreInvocationEntered && ActualOriginalCoreTask is null ||
            ActualOriginalCoreTask is { IsFaulted: true } or { IsCanceled: true } ||
            OriginalRetirementObservationFailure is not null || OriginalBodyInvocationFailure is not null ||
            OriginalAdmissionBindingFailure is not null || OriginalAdmissionAbandonFailure is not null ||
            OriginalGraphArchiveFailure is not null || FirstUnarchivedGraphFailure is not null ||
            OriginalImportFailure is not null || OriginalImportInvocationEntered &&
                (ActualImportTask is null || !OriginalImportReturnObserved) ||
            ActualNativeAttemptTask is { IsFaulted: true } or { IsCanceled: true } ||
            ActualNativeRunnerTask is { IsFaulted: true } or { IsCanceled: true } ||
            ActualNativeAttemptTask is { IsCompletedSuccessfully: true } native &&
                (native.Result.ReviewRequired || native.Result.Disposition is NativeRulesAttemptDisposition.AdmissionFaulted or
                    NativeRulesAttemptDisposition.HandlerFaulted or NativeRulesAttemptDisposition.PresentationUnconfirmed),
        OriginalImportInvocationEntered, OriginalImportReturnObserved,
        ActualImportReturn is { } import ? import with { } : null,
        ActualNativeAttemptTask is not null,
        ActualNativeAttemptTask is { IsCompletedSuccessfully: true } returnedNative ? returnedNative.Result with { } : null);
}
}
