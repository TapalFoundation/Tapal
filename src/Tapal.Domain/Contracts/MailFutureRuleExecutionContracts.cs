// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json.Serialization;
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>Closed action4 origin DATA. Parsing/importing it grants no current
/// file, account, membership, protection, queue or native permission.</summary>
public sealed record RuleOriginalFutureOrigin(
    string ActivationId, long ActivationRevision, uint ObservedUid, long WorkRevision,
    string OriginalPageId, long OriginalPageRevision, uint SourceUidValidity,
    uint ActivationUidnextFloor, MailFutureListRoutingScope Scope,
    string OperationalFingerprint, bool StopProcessing,
    string ContentWitness, string RawPointerWitness, string RawMimeSha256, string ObservedListId);

public sealed record MailFutureRuleExecutionReadRequest(string ActivationId, uint ObservedUid,
    long ExpectedActivationRevision, long ExpectedWorkRevision, string ExpectedDatabaseEpoch,
    string ExpectedDocumentGeneration, string ExpectedDocumentFingerprint);

public enum MailFutureRuleExecutionPreparationDisposition
{ CompleteDataOnly, Unavailable, Changed, UnknownSource, Protected, CapacityHeld, RepresentationHeld, ExistingExecution }

/// <summary>One current bounded source observation. Raw/protection is a later
/// independent read; a final same-store predicate is mandatory before effects.</summary>
public sealed record MailFutureRuleExecutionPreparation(
    RuleOriginalFutureOrigin Origin, string DatabaseEpoch, SelectedOriginalMessageSource Source,
    MailMessageSummary Summary, MailFolder SourceFolder, MailFolder DestinationFolder,
    QueueCreationIdentity Account, string RuleId, string RuleName, int RuleOrder,
    string DocumentGeneration, string DocumentFingerprint);

public sealed record MailFutureRuleExecutionPreparationResult(
    MailFutureRuleExecutionPreparationDisposition Disposition,
    MailFutureRuleExecutionPreparation? Preparation = null, string? ExistingExecutionId = null);

public sealed record MailFutureRuleReplayPreparation(
    string ExecutionId, string OperationId, RuleOriginalFutureOrigin Origin,
    SelectedOriginalMessageSource Source, string DatabaseEpoch, string ContentWitness,
    string RawPointerWitness, string RawMimeSha256, MailMessageSummary Summary);

/// <summary>Original composition supplies the actual MIME implementation.
/// Returned data is observed only from the retained full Task; it grants no
/// SQL/provider admission and never replaces the final same-store predicate.</summary>
public interface ISelectedOriginalFutureProtectionObserver
{
    Task<OriginalCleaningProtectionHeaderObservation?> ObserveAsync(IMailQueryService source,
        SelectedOriginalMessageSource original, string contentWitness, string rawPointerWitness,
        string databaseEpoch, CancellationToken token);
}

public enum MailFutureRuleExecutionDisposition
{ NotEntered, ExistingOriginal, OriginalAcknowledgedLocal, OriginalHeld }

/// <summary>Actual leg truth. Local/outbox acknowledgement never asserts a
/// provider completion. A fault still escapes with its original FIRST.</summary>
public sealed record MailFutureRuleExecutionResult(string ExecutionId,
    MailFutureRuleExecutionDisposition Disposition, RuleOriginalApplyResult? LocalResult = null,
    RuleOriginalExecutionObservation? ExistingOriginal = null,
    MailFutureRuleExecutionPreparationDisposition? PreparationHold = null);

// Authenticated locator DATA only. Even NoMatchingOriginal is not a Clear,
// NoEffect, native grant or permission to bypass the original Prepare protocol.
public enum MailFutureOriginalLocatorDisposition { Unavailable, NoMatchingOriginal, ExistingOriginal, UnfinishedOriginalHeld }
public sealed record MailFutureOriginalLocator(MailFutureOriginalLocatorDisposition Disposition,string? ExecutionId=null);

/// <summary>Closed119 source shape. No catalog/hash/queue flag grants execution.</summary>
public static class FutureRuleExecutionStorageFormat
{
    public const int MinimumCatalog=119;
    public const string JournalFingerprint="83ea4e4003d873d43d6ca59244a9ce1ed23971e46ca8dfe7ca3fd3d7edda78fe";
    public const string QueueFingerprint="54112b3fedd5ce9c00ce3768ba0b67546b9a4fa063a39b603216b2c740d5c420";
    public const string MigrationFingerprint="71c8c10462b35ad0d260f88b96097a11fcce0496826b4db39dc7c9a06cc69d7c";
    public const string RuleOriginalExecutionFormatImmutableFingerprint="184f2d2b3d9df29c322fa0ef94c87870388ef6f4051327e5e64ebb6deb88a9bf";
    public const string QueueFutureRuleFormatImmutableFingerprint="934dbf37bf95d674452412d89e3debd9cd39a9c41356cf58d680e0c632a3f941";
    public const string QueueFutureRuleNoReplaceFingerprint="654cbc4a148c0f6a384ae27efd9ba0ad76e12522b4ab15b374f3958ccadbd6b4";
    public const string QueueFutureRuleOriginInsertFingerprint="9e5cef54b8ce43b27de2313e465a01cf979702845a4262cae21d8249c7d59482";
    public const string RestoreImportItemsV10Fingerprint="1460b71e772e9bf522966f9c1a800ccec7a775cd07a7a4edc7b5e7e5c4adafd7";
    public const string RestoreImportQuarantineItemsV10Fingerprint="033b0a6df02ad348fc909aa345ba976c4b853cff522496f03a204121ef8021a6";
    public const string RestoreImportItemObservationsV10Fingerprint="a34c51c270bcbcbf2014ee4ee30f6aeb8aad51056272ea182d18eeee6fb5c035";
    public const string RestoreImportTypedIdentityMapsV10Fingerprint="88b68174216fc974b211072b0151d28afb0941f6d1a0c33a6fbd156081d6b1b1";
}
