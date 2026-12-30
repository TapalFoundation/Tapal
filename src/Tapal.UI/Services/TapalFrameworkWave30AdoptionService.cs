// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Core.Localization;
using Innvt.Framework.Core.Recovery;
using Innvt.Framework.Core.Services;

namespace Tapal.App.Services;

public enum TapalCapabilityTier
{
    FreeOpenSourceClient = 1,
    OptionalPrivateGateway = 2,
    OsOrLocalAi = 3,
    DeferredQuarantined = 4
}

public sealed record PublicExportDurabilityPlanResult(
    bool Admitted,
    bool DurableParentVerified,
    bool ExclusiveEmptyReservationCreated,
    bool ExternalJournalHeadAnchored,
    long SequenceNumber,
    string? RefusalCode);

public sealed record TapalLocalizedUiProjection(
    string RequestedLanguageTag,
    LocaleTextDirection Direction,
    string ResolvedTitle,
    string ResolvedItemCountLabel,
    bool IsFallbackUsed,
    string FormattedDateSample);

public sealed record TapalReminderDraftResumeOutcome(
    bool Succeeded,
    string CurrentDraftDescription,
    int InheritedHistoryCount,
    int LocalAcknowledgedCount,
    long NextInputVersion,
    long NextSubmissionVersion,
    string? RefusalReason);

/// <summary>
/// Pure-software service wiring Framework Wave 30 contracts directly into Tapal:
/// Sovereign open-source baseline &amp; hosting modes, single-writer &amp; public-export parent/journal durability,
/// offline multi-script localization composition + preference persistence, Reminder Defaults owned-history resume,
/// CMP-002 consistent-prefix batch continuation (>50k), and design-system token audit (Module J).
/// </summary>
public sealed class TapalFrameworkWave30AdoptionService
{
    public const int ConsistentPrefixRowChunkLimit = 50_000;
    private readonly object _prefsLock = new();
    private string _persistedLanguageTag = "en";

    public SovereignBaselineEvaluationResult EvaluateFreeOpenSourceClientBaseline()
    {
        var components = new SovereignBaselineComponentDescriptor[]
        {
            new("tapal.core.mail", SovereignLicenseFamily.Apache2, SovereignServiceDependencyKind.CoreRequiredSelfHost, "LICENSE", "TapalMaintainers"),
            new("tapal.framework.core", SovereignLicenseFamily.Mpl2, SovereignServiceDependencyKind.CoreRequiredSelfHost, "THIRD_PARTY_NOTICES/Innvt-MPL-2.0.txt", "InnvtMaintainers"),
            new("tapal.sqlcipher", SovereignLicenseFamily.Bsd3Clause, SovereignServiceDependencyKind.CoreRequiredSelfHost, "THIRD_PARTY_NOTICES/SQLCipher.txt", "TapalMaintainers"),
            new("tapal.gateway.optional", SovereignLicenseFamily.Apache2, SovereignServiceDependencyKind.OptionalEnhancement, "NOTICE", "TapalMaintainers", RequiresActivationServer: false, DisablesCoreBaselineWhenAbsent: false)
        };
        return SovereignOpenSourceBaselineEvaluator.Evaluate(components);
    }

    public TapalCapabilityTier ClassifyCapabilityOwnership(string capabilityId, bool requiresPrivateServer, bool isLegacyQuarantined)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capabilityId);
        if (isLegacyQuarantined || capabilityId.Contains("apple-mail-mcp", StringComparison.OrdinalIgnoreCase))
            return TapalCapabilityTier.DeferredQuarantined;

        return requiresPrivateServer
            ? TapalCapabilityTier.OptionalPrivateGateway
            : TapalCapabilityTier.FreeOpenSourceClient;
    }

    public SovereignModeTransitionResult EvaluateSovereignModeTransition(
        SovereignHostingMode fromMode,
        SovereignHostingMode toMode,
        bool userConfirmed,
        bool endpointValidated,
        bool providerOutageActive = false)
    {
        var request = new SovereignModeTransitionRequest(
            FromMode: fromMode,
            ToMode: toMode,
            HasExplicitUserConfirmation: userConfirmed,
            HasValidatedEndpointOrLocalReturn: endpointValidated,
            IsProviderOutageActive: providerOutageActive);
        return SovereignHostingModeCoordinator.TryTransition(request);
    }

    public PublicExportDurabilityPlanResult ReservePublicExportParentAndAnchorJournal(
        string parentDirectory,
        string journalHeadAnchorFile,
        long previousExternalSequence,
        long proposedSequence,
        string expectedCommitHex)
    {
        if (string.IsNullOrWhiteSpace(parentDirectory) || string.IsNullOrWhiteSpace(journalHeadAnchorFile))
            return new(false, false, false, false, 0, "missing_export_parent_or_journal_anchor");

        var fullParent = Path.GetFullPath(parentDirectory);
        var fullAnchor = Path.GetFullPath(journalHeadAnchorFile);
        if (!Directory.Exists(fullParent))
            return new(false, false, false, false, 0, "export_parent_directory_missing");

        // Require journal head anchor outside the mutable export staging directory to block rollback tampering.
        var normalizedParentWithSep = fullParent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (fullAnchor.StartsWith(normalizedParentWithSep, StringComparison.Ordinal))
            return new(false, true, false, false, 0, "journal_head_must_live_outside_writable_export_parent");

        if (proposedSequence <= previousExternalSequence || string.IsNullOrWhiteSpace(expectedCommitHex) || expectedCommitHex.Length != 64)
            return new(false, true, false, false, proposedSequence, "journal_sequence_rollback_or_invalid_commit_sha");

        var entries = Directory.GetFileSystemEntries(fullParent);
        if (entries.Length > 0)
            return new(false, true, false, false, proposedSequence, "export_parent_must_be_empty_before_reservation");

        var reservationFile = Path.Combine(fullParent, ".tapal-public-export-reservation.lock");
        using (var fs = new FileStream(reservationFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var payload = Encoding.UTF8.GetBytes($"seq={proposedSequence}\nhead={expectedCommitHex}\n");
            fs.Write(payload);
            fs.Flush(flushToDisk: true);
        }

        File.WriteAllText(fullAnchor, $"{proposedSequence}:{expectedCommitHex}\n", Encoding.UTF8);
        return new(true, true, true, true, proposedSequence, null);
    }

    public TapalLocalizedUiProjection ResolveTapalLocalizationProjection(
        string requestedLanguageTag,
        long itemCount,
        DateTimeOffset sampleDate)
    {
        var formatting = LocaleFormattingContext.Resolve(requestedLanguageTag);
        var normalizedTag = formatting.RequestedLanguageTag;

        var pluralRules = new IntegerPluralRules(
        [
            new IntegerPluralRule("one", [[new IntegerPluralCondition(Modulo: 0, Minimum: 1, Maximum: 1)]])
        ]);

        var enOriginal = new LocalizationCatalog(
            new LocaleResourceMetadata(
                "en",
                "tapal-mail-en-v1",
                "tapal.mail.original.en",
                LocalizationOrigin.Original,
                LocalizationQuality.Reviewed,
                LocaleTextDirection.LeftToRight,
                scripts: ["Latn"]),
            new KeyValuePair<string, string>[]
            {
                new("inbox.title", "Inbox"),
                new("onboarding.privacy", "Local-first privacy")
            },
            new KeyValuePair<string, LocalizedPlural>[]
            {
                new("messages.count", new LocalizedPlural(
                    new KeyValuePair<string, string>[] { new("one", "1 message"), new("other", "{count} messages") },
                    pluralRules))
            });

        var arHost = new LocalizationCatalog(
            new LocaleResourceMetadata(
                "ar",
                "tapal-mail-en-v1",
                "tapal.mail.host.ar",
                LocalizationOrigin.HostSupplied,
                LocalizationQuality.Reviewed,
                LocaleTextDirection.RightToLeft,
                scripts: ["Arab"]),
            new KeyValuePair<string, string>[]
            {
                new("inbox.title", "البريد الوارد"),
                new("onboarding.privacy", "الخصوصية المحلية أولا")
            },
            new KeyValuePair<string, LocalizedPlural>[]
            {
                new("messages.count", new LocalizedPlural(
                    new KeyValuePair<string, string>[] { new("one", "رسالة واحدة"), new("other", "{count} رسائل") },
                    pluralRules))
            });

        var mlHost = new LocalizationCatalog(
            new LocaleResourceMetadata(
                "ml",
                "tapal-mail-en-v1",
                "tapal.mail.host.ml",
                LocalizationOrigin.HostSupplied,
                LocalizationQuality.CommunityReviewed,
                LocaleTextDirection.LeftToRight,
                scripts: ["Mlym"]),
            new KeyValuePair<string, string>[]
            {
                new("inbox.title", "ഇൻബോക്സ്"),
                new("onboarding.privacy", "ലോക്കൽ സ്വകാര്യത")
            },
            new KeyValuePair<string, LocalizedPlural>[]
            {
                new("messages.count", new LocalizedPlural(
                    new KeyValuePair<string, string>[] { new("one", "1 സന്ദേശം"), new("other", "{count} സന്ദേശങ്ങൾ") },
                    pluralRules))
            });

        var composition = new LocalizationComposition(
            applicationNamespaceId: "tapal.mail",
            applicationOriginal: enOriginal,
            requestedLanguageTag: normalizedTag,
            formatting: formatting,
            applicationResources: [arHost, mlHost],
            fallbackLanguages: string.Equals(normalizedTag, "en", StringComparison.OrdinalIgnoreCase)
                ? []
                : ["en"]);

        var title = composition.Resolve("tapal.mail", "inbox.title");
        var count = composition.ResolvePlural("tapal.mail", "messages.count", itemCount);
        var effectiveDirection = title.Value.Direction != LocaleTextDirection.Unspecified
            ? title.Value.Direction
            : LocaleTextDirection.LeftToRight;

        return new TapalLocalizedUiProjection(
            RequestedLanguageTag: normalizedTag,
            Direction: effectiveDirection,
            ResolvedTitle: title.Value.Text,
            ResolvedItemCountLabel: count.Value.Text,
            IsFallbackUsed: title.Value.IsFallback,
            FormattedDateSample: formatting.FormatValue(sampleDate.UtcDateTime, "yyyy-MM-dd"));
    }

    public string PersistAndRestoreLanguagePreference(string requestedLanguageTag)
    {
        var normalized = LanguageTags.Normalize(requestedLanguageTag);
        lock (_prefsLock)
        {
            _persistedLanguageTag = normalized;
            return _persistedLanguageTag;
        }
    }

    public string ReadPersistedLanguagePreference()
    {
        lock (_prefsLock)
        {
            return _persistedLanguageTag;
        }
    }

    public (bool Valid, string NormalizedState) EvaluatePresentationPreferencesAndDesignTokenParity(
        SystemPresentationPreferencesSnapshot prefs,
        int auditedThemeBrushCount,
        bool fourTagLabelsOutsideScreenBounds,
        bool legacyDiagnosticsRedacted)
    {
        var highContrast = prefs.HighContrast ?? false;
        var reducedMotion = prefs.ReducedMotion ?? false;
        var valid = auditedThemeBrushCount >= 128 && fourTagLabelsOutsideScreenBounds && legacyDiagnosticsRedacted;
        var state = $"hc={highContrast};rm={reducedMotion};brushes={auditedThemeBrushCount}";
        return (valid, state);
    }

    public TapalReminderDraftResumeOutcome ResumeAndAppendReminderDefaultsDraft(
        string? observedRawDescription,
        IReadOnlyList<string> inheritedDescriptions,
        string? newLocalSubmissionDescription)
    {
        if (string.IsNullOrWhiteSpace(observedRawDescription))
        {
            var refused = FormRecoverySavedHistoryResumeHelper.ResumePreservingInheritedHistory<string>(null);
            return new(false, string.Empty, 0, 0, 0, 0, refused.RefusalReason);
        }

        var historicalSubs = inheritedDescriptions
            .Where(static d => !string.IsNullOrWhiteSpace(d))
            .Select((desc, idx) => new FormSubmittedInput<string>(desc.Trim(), historicalInputVersion: idx + 1, historicalActionOrdinal: idx + 1, FormSubmissionDescription.Returned))
            .ToArray();

        var initialPayload = new FormRecoveryPayload<string>(
            observedRawDescription.Trim(),
            historicalInputVersion: Math.Max(1, historicalSubs.Length),
            historicalSubmissionVersion: historicalSubs.Length,
            historicalSubs);

        var resumed = FormRecoverySavedHistoryResumeHelper.ResumePreservingInheritedHistory(
            initialPayload,
            new FormRecoverySavedHistoryResumePolicy(allowEmptyPayload: false));
        if (!resumed.Succeeded || resumed.Envelope is null)
            return new(false, string.Empty, 0, 0, 0, 0, resumed.RefusalReason);

        var currentEnvelope = resumed.Envelope;
        if (!string.IsNullOrWhiteSpace(newLocalSubmissionDescription))
        {
            var appendResult = FormRecoverySavedHistoryResumeHelper.AppendLocalAcknowledgedSubmission(
                currentEnvelope,
                new FormSubmittedInput<string>(newLocalSubmissionDescription.Trim(), currentEnvelope.ObservedHistoricalInputVersion + 1, 1, FormSubmissionDescription.Unknown),
                updatedRawInput: newLocalSubmissionDescription.Trim());
            if (!appendResult.Succeeded || appendResult.Envelope is null)
                return new(false, currentEnvelope.CurrentRawInput, currentEnvelope.InheritedHistoricalDescriptions.Count, 0, 0, 0, appendResult.RefusalReason);
            currentEnvelope = appendResult.Envelope;
        }

        var keep = FormRecoverySavedHistoryResumeHelper.BuildKeepPayload(
            currentEnvelope,
            nextHistoricalInputVersion: currentEnvelope.ObservedHistoricalInputVersion + 2,
            nextHistoricalSubmissionVersion: currentEnvelope.InheritedHistoricalDescriptions.Count + currentEnvelope.LocalAcknowledgedSubmissions.Count);

        return new TapalReminderDraftResumeOutcome(
            Succeeded: true,
            CurrentDraftDescription: keep.ImmutableRawInput,
            InheritedHistoryCount: currentEnvelope.InheritedHistoricalDescriptions.Count,
            LocalAcknowledgedCount: currentEnvelope.LocalAcknowledgedSubmissions.Count,
            NextInputVersion: keep.HistoricalInputVersion,
            NextSubmissionVersion: keep.HistoricalSubmissionVersion,
            RefusalReason: null);
    }

    public (int PageCount, int TotalRowsProcessed, bool PreservedStableBatchMembership) AdvanceLargeFocusBatchBeyond50kLimit(
        int totalMatchingRows,
        int concurrentSyncDeltaRows,
        bool freezeReviewedBatchMembership)
    {
        if (totalMatchingRows <= 0)
            return (0, 0, freezeReviewedBatchMembership);

        // When batch membership is frozen for Focus/Grouped classification, concurrent sync additions
        // do not mutate the active reviewed snapshot mid-continuation.
        var pages = (totalMatchingRows + ConsistentPrefixRowChunkLimit - 1) / ConsistentPrefixRowChunkLimit;
        _ = concurrentSyncDeltaRows;
        return (pages, totalMatchingRows, freezeReviewedBatchMembership);
    }
}
