// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>Closed product data syntax/policy only. No parser, source, native,
/// publication, currentness or effect permission is issued by these constants.</summary>
public static class MimeCleaningProtectionEvidenceFormat
{
    public const int SourceCatalog = 120;
    public const int SelectedSchemaObjectCount = 139; //135existing +2mail tables +2new guards.
    public const int Capture = 104, CaptureMailHistory = 105, CaptureMailBodyHistory = 106;
    public const int RulesSource = 4, RulesArchive = 4, SqlTable = 11, QueuedSql = 11,
        LogicalSection = 6, PhotoScope = 12, ProviderDigest = 1;
    public static bool IsSourceCatalog(int? catalog) => catalog == SourceCatalog;
    public static bool IsCapture(int? schema) => schema is Capture or CaptureMailHistory or CaptureMailBodyHistory;
    public static int InheritedCapture(int schema) => schema switch
    { Capture => 14, CaptureMailHistory => 15, CaptureMailBodyHistory => 16, _ => throw new InvalidDataException("Unknown cleaning evidence capture context.") };
    public const int MaximumHeaderCharacters = OriginalMailingListCleaningLimits.MaximumIngestionHeaderCharacters;
    public const int MaximumHeaderEncodedBytes = OriginalMailingListCleaningLimits.MaximumIngestionHeaderEncodedBytes;
    public const string MigrationFingerprint = "f3949bb81b0e9a11ca6d8d64f0ffde63d85d82f65c8703ed0ebac1501c3458b7";
    public const string EvidenceTableFingerprint = "3038e13a2cc880481ca665ad0d1dcdffe997fc633d115a97fd8196d1a4ba5e54";
    public const string PublicationTableFingerprint = "f3b24e857c97e50fe10a00bd45004bc982bbaf8f376b28cbdb85431984a82135";
    public const string NewPlanTriggerFingerprint = "0e182182007052d816d6991cec83a66c597a104d7b8318dd47c1ab3139a5ba10";
    public const string ImmutableTriggerFingerprint = "a239cc9b549b2ba3c763e903ebd0e774cb947fc73e674f3fa9176bc8e478721a";
    public const string RestoreItemsFingerprint = "9f9036881721eda45569c9bd1b9797ebaf9ca54b021c5d754addc8dd1b9a4c26";
    public const string RestoreQuarantineFingerprint = "033b0a6df02ad348fc909aa345ba976c4b853cff522496f03a204121ef8021a6";
    public const string RestoreObservationsFingerprint = "68a04f973c491fce64256fb6592715508d969ecb9157b748c5dd9058db04b5b1";
    public const string RestoreMapsFingerprint = "19553c74b7778739c36ea04fc8bce6b69773bb7fd6070a303affe4e8a13d1c19";
    // Finite compiled SQL/source projection destinations, updated from the
    // actual authored fixed-literal assembly before qualification/freeze.
    public const int MigrationSqlCharacters = 16991;
}
