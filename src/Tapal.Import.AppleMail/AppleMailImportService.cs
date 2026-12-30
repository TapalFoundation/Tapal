using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mime;
using Tapal.Platform;

namespace Tapal.Import.AppleMail;

public sealed class AppleMailImportService
{
    private readonly AppleEmlxParser parser;
    private readonly AppleMailRuleParser ruleParser;
    private readonly AppleMailSignatureParser signatureParser;

    public AppleMailImportService()
        : this(new AppleEmlxParser(), new AppleMailRuleParser(), new AppleMailSignatureParser())
    {
    }

    public AppleMailImportService(AppleEmlxParser parser)
        : this(parser, new AppleMailRuleParser(), new AppleMailSignatureParser())
    {
    }

    public AppleMailImportService(
        AppleEmlxParser parser,
        AppleMailRuleParser ruleParser)
        : this(parser, ruleParser, new AppleMailSignatureParser())
    {
    }

    public AppleMailImportService(
        AppleEmlxParser parser,
        AppleMailRuleParser ruleParser,
        AppleMailSignatureParser signatureParser)
    {
        this.parser = parser;
        this.ruleParser = ruleParser;
        this.signatureParser = signatureParser;
    }

    public async Task<AppleMailImportResult> ImportAsync(
        AppleMailImportOptions options,
        ILocalMailStore store,
        CancellationToken cancellationToken,
        Func<LocalImportProgress, CancellationToken, ValueTask>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options.MimeLimits);
        options.MimeLimits.RequireLocalStoreCompatibility();
        ArgumentException.ThrowIfNullOrWhiteSpace(options.RootDirectory);
        ArgumentNullException.ThrowIfNull(options.DiscoveryLimits);
        options.DiscoveryLimits.Validate();
        if (options.MaxMessages is < 0) throw new ArgumentOutOfRangeException(nameof(options.MaxMessages));
        if (options.MaximumEmlxTrailerBytes is < 0 or > 64 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(options.MaximumEmlxTrailerBytes));
        cancellationToken.ThrowIfCancellationRequested();
        if (options.OwnershipRunFingerprint is not null)
        {
            var fingerprint = options.OwnershipRunFingerprint;
            if (fingerprint.Length != 24 || fingerprint.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                throw new ArgumentException("The Apple Mail import run fingerprint must be 24 lowercase hex characters.",
                    nameof(options.OwnershipRunFingerprint));
        }
        var discoveryCurrentDirectory = Environment.CurrentDirectory;
        var discovery = await AppleMailSourceDiscovery.DiscoverAsync(options.RootDirectory,
            options.DiscoveryLimits, discoveryCurrentDirectory, cancellationToken);
        var account = new MailAccount(
            $"apple-mail-{StableId(options.RootDirectory)}",
            options.AccountDisplayName,
            "apple-mail-import@local",
            MailProviderKind.AppleMailImport,
            false);
        if (!discovery.IsComplete)
        {
            var observations = Math.Max(1, discovery.Traversal.ReviewCount);
            await ReportProgressAsync(progress, 0, 0, 0, 0, observations, 0, cancellationToken);
            return new AppleMailImportResult(account, [], 0, 0, 0, 0, 0, 0, [], [], 0, [], [],
                [discovery.RootMissing ? "Apple Mail source root is missing; no import items were written."
                    : "Apple Mail source discovery is incomplete; no import items were written."])
            {
                SourceDiscoveryComplete = false,
                SourceRootMissing = discovery.RootMissing,
                DiscoveryReviewCount = observations,
                DiscoveryLimitObservationCount = discovery.Traversal.LimitObservationCount,
                DiscoveryDiagnostics = discovery.Traversal.Diagnostics,
                ReviewObservationCount = observations,
                RuleSourcesComplete = false,
                SignatureSourcesComplete = false
            };
        }
        // Retain the exact selected-root spelling and the absolute lexical path
        // used by this completed walk. A V-number leaf is a hint only: it does
        // not establish Mail's private rule-target or mailbox metadata grammar.
        var accessRoot = Path.IsPathFullyQualified(options.RootDirectory)
            ? options.RootDirectory : Path.Combine(discoveryCurrentDirectory, options.RootDirectory);
        var rootLeaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(accessRoot));
        var versionDirectoryCandidate = rootLeaf.Length > 1 && rootLeaf[0] == 'V' &&
            int.TryParse(rootLeaf.AsSpan(1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out _)
            ? rootLeaf : null;
        var librarySelection = new AppleMailLibrarySelectionObservation(
            options.RootDirectory, accessRoot, versionDirectoryCandidate);
        var emlxFiles = discovery.EmlxFiles.Take(options.MaxMessages ?? int.MaxValue).ToArray();
        var intentionallyUnselected = discovery.EmlxFiles.Count - emlxFiles.Length;
        // Map only the selected candidates from the complete discovery. This is
        // lexical hierarchy mapping, with no second filesystem enumeration.
        var hierarchy = await Task.Run(() => AppleMailFolderHierarchy.Create(account.Id, options.RootDirectory,
            discoveryCurrentDirectory, emlxFiles, cancellationToken), cancellationToken);
        await store.InitializeAsync(cancellationToken);
        await store.UpsertAccountAsync(account, cancellationToken);

        // Derive counts under the same transaction as folder discovery so a
        // concurrent local change cannot be overwritten by a stale recount.
        await store.UpsertLocalImportFoldersAsync(
            account.Id, hierarchy.Folders, cancellationToken);

        var imported = 0;
        var duplicates = 0;
        var conflicts = 0;
        var verified = 0;
        var skipped = 0;
        var unavailable = 0;
        var ambiguous = 0;
        var preservedLegacyCandidates = 0;
        var missingDateImported = 0;
        var observedEmlxContainers = 0;
        var processed = 0;
        var errors = new List<string>();
        foreach (var path in emlxFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = hierarchy.FolderFor(path);
            var sourceLabel = Path.GetFileName(path);
            OwnedAppleEmlxSource parsed;
            string sourceAccessPath;
            try
            {
                // Discovery and hierarchy retain the lexical relative source
                // identity. Resolve access against the cwd captured before the
                // asynchronous walk, then use that exact path for provenance.
                sourceAccessPath = PrepareSourceAccessPath(Path.IsPathFullyQualified(path)
                    ? path : Path.Combine(discoveryCurrentDirectory, path));
                parsed = await parser.ParseWithContainerEvidenceAsync(sourceAccessPath, options.MimeLimits,
                    options.MaximumEmlxTrailerBytes, SourceDirectoryLinkPolicy.Reject, cancellationToken);
            }
            catch (Exception exception) when (
                (exception is IOException or UnauthorizedAccessException or InvalidDataException or FormatException) &&
                exception is not SourceAdmissionException { Reason: SourceAdmissionFailureReason.UnsupportedPlatform })
            {
                cancellationToken.ThrowIfCancellationRequested();
                skipped++;
                errors.Add($"{sourceLabel}: source message was not imported; review the selected source.");
                processed++;
                await ReportProgressAsync(progress, processed, imported, duplicates, conflicts, errors.Count, skipped, cancellationToken);
                continue;
            }

            using (parsed)
            {
                string? emlxSourceId = null;
                if (options.OwnershipRunFingerprint is { } runFingerprint)
                {
                    // A source observation precedes every message write. It says
                    // exactly what was read, never that an import committed.
                    var evidence = parsed.Evidence;
                    var limits = options.MimeLimits;
                    emlxSourceId = Guid.NewGuid().ToString("N");
                    await store.RegisterLocalImportEmlxSourceAsync(new LocalImportEmlxSourceObservation(
                        runFingerprint, emlxSourceId, account.Id, folder.Id,
                        sourceAccessPath, 1,
                        limits.MaximumRawBytes, options.MaximumEmlxTrailerBytes,
                        limits.MaximumMimeDepth, limits.MaximumEntities,
                        limits.MaximumDecodedAttachmentBytes, limits.MaximumAggregateDecodedBytes,
                        limits.MaximumProjectedTextCharacters,
                        evidence.EnvelopeLength, evidence.MimeOffset, evidence.MimeLength,
                        evidence.TrailerOffset, evidence.TrailerLength, evidence.ContainerLength,
                        evidence.EnvelopeFingerprint, evidence.MimeFingerprint,
                        evidence.TrailerFingerprint, evidence.ContainerFingerprint,
                        DateTimeOffset.UtcNow), cancellationToken);
                    observedEmlxContainers++;
                }
                OwnedMimeImportDocument document;
                try
                {
                    // Projection happens only after the entire original source
                    // stream has durable byte/range evidence. A MIME resource or
                    // syntax failure cannot erase the complete-container receipt.
                    document = await parsed.ParseMimeAsync(options.MimeLimits, cancellationToken, includeCleaningEvidence: true);
                }
                catch (Exception exception) when (
                    exception is IOException or InvalidDataException or FormatException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    skipped++;
                    errors.Add($"{sourceLabel}: source message was not imported; review the selected source.");
                    processed++;
                    await ReportProgressAsync(progress, processed, imported, duplicates,
                        conflicts, errors.Count, skipped, cancellationToken);
                    continue;
                }
                using var documentLease = document;
                if (!document.HasCompleteProjection)
                {
                    skipped++;
                    errors.Add($"{sourceLabel}: source message was not imported because its MIME projection is incomplete ({string.Join(", ", document.Diagnostics.Select(item => item.Code).Distinct())}).");
                }
                else
                {
                    var identity = await LocalMimeImportIdentity.CreateAsync(document, account.Id,
                        LocalImportMessageIdFamily.AppleMail, LegacyMimeIdentityMode.AppleUtf8, cancellationToken);
                    using var write = await OwnedMimeImportWrite.CreateAsync(document, identity.CanonicalId,
                        account.Id, folder.Id, DateTimeOffset.UnixEpoch, identity.LegacyCandidateIds,
                        options.OwnershipRunFingerprint, DateTimeOffset.UtcNow, cancellationToken);
                    // This is outside the source-read catch. Store/publication or
                    // uncertain-commit failures must stop the run, not become skips.
                    var result = await store.ImportMessageBytesAsync(
                        write.Request with { EmlxSourceId = emlxSourceId }, cancellationToken);
                    switch (result.Disposition)
                    {
                        case LocalImportMessageWriteDisposition.Created:
                            imported++;
                            verified++;
                            if (document.Projection.Date is null)
                            {
                                missingDateImported++;
                                errors.Add($"{sourceLabel}: imported without a Date header; its date remains unknown.");
                            }
                            break;
                        case LocalImportMessageWriteDisposition.Duplicate:
                            duplicates++;
                            break;
                        case LocalImportMessageWriteDisposition.Conflict:
                            conflicts++;
                            errors.Add($"{sourceLabel}: conflicting local identity, folder or content was preserved; no message was moved or overwritten.");
                            break;
                        case LocalImportMessageWriteDisposition.ContentUnavailable:
                            unavailable++;
                            errors.Add($"{sourceLabel}: existing local content could not be verified; it was preserved without repair or overwrite.");
                            break;
                        case LocalImportMessageWriteDisposition.Ambiguous:
                            ambiguous++;
                            errors.Add($"{sourceLabel}: more than one exact legacy candidate exists; all candidates were preserved.");
                            break;
                        default:
                            throw new InvalidOperationException("The store returned an unsupported byte-import result.");
                    }
                    preservedLegacyCandidates += result.PreservedLegacyCandidateCount;
                    if (result.PreservedLegacyCandidateCount > 0)
                        errors.Add($"{sourceLabel}: preserved {result.PreservedLegacyCandidateCount} historical candidate(s) without treating lossy text equality as byte identity.");
                }
            }

            processed++;
            await ReportProgressAsync(progress, processed, imported, duplicates, conflicts, errors.Count, skipped, cancellationToken);
        }

        await store.UpsertLocalImportFoldersAsync(
            account.Id, hierarchy.Folders, cancellationToken);
        // Old collapsed folders and their messages remain visible; new hierarchy
        // IDs never reparent or bulk-migrate historical content.
        var folders = await store.ListFoldersAsync(account.Id, cancellationToken);

        var ruleFiles = discovery.RuleFiles;
        var ruleResult = await ruleParser.ParseAsync(ruleFiles, cancellationToken);
        var reviewObservations = checked(errors.Count + ruleResult.ReviewCount);
        if (!ruleResult.IsComplete && ruleResult.ReviewCount == 0)
            reviewObservations = checked(reviewObservations + 1);
        errors.AddRange(ruleResult.Errors);
        var supportedRules = ruleResult.Rules.Count(rule => rule.IsSupported);
        // Preserve exact parser observations before another ancillary source can
        // fail; the bounded display list is not the authoritative count.
        await ReportProgressAsync(progress, processed, imported, duplicates, conflicts,
            checked(reviewObservations + ruleResult.Rules.Count - supportedRules), skipped, cancellationToken);
        var signatureFiles = discovery.SignatureFiles;
        var signatureResult = await signatureParser.ParseAsync(signatureFiles, cancellationToken);
        reviewObservations = checked(reviewObservations + signatureResult.ReviewCount);
        if (!signatureResult.IsComplete && signatureResult.ReviewCount == 0)
            reviewObservations = checked(reviewObservations + 1);
        errors.AddRange(signatureResult.Errors);

        return new AppleMailImportResult(
            account,
            folders,
            imported,
            duplicates,
            conflicts,
            verified,
            supportedRules,
            ruleResult.Rules.Count - supportedRules,
            ruleFiles,
            ruleResult.Rules,
            signatureResult.Signatures.Count,
            signatureFiles,
            signatureResult.Signatures,
            errors)
        {
            SkippedMessages = skipped,
            UnavailableMessages = unavailable,
            AmbiguousMessages = ambiguous,
            PreservedLegacyCandidateCount = preservedLegacyCandidates,
            MissingDateImportedMessages = missingDateImported,
            ReviewObservationCount = reviewObservations,
            SignatureSourcesComplete = signatureResult.IsComplete,
            RuleSourcesComplete = ruleResult.IsComplete,
            SourceDiscoveryComplete = true,
            DiscoveredMessageCount = discovery.EmlxFiles.Count,
            IntentionallyUnselectedMessageCount = intentionallyUnselected,
            FolderSourceIdentities = hierarchy.SourceIdentities,
            CandidateMailboxDirectories = discovery.CandidateMailboxDirectories,
            LibrarySelection = librarySelection,
            RuleSourceObservations = ruleResult.SourceObservations,
            CompleteEmlxSourceProvenance = options.OwnershipRunFingerprint is not null &&
                observedEmlxContainers == emlxFiles.Length
        };
    }

    private static string PrepareSourceAccessPath(string absolutePath)
    {
        if (!Path.IsPathFullyQualified(absolutePath))
            throw new InvalidDataException("Apple Mail discovery returned a source without an absolute access path.");
        var root = Path.GetPathRoot(absolutePath);
        if (string.IsNullOrEmpty(root))
            throw new InvalidDataException("Apple Mail source path has no filesystem root.");
        var components = absolutePath[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.None);
        if (components.Any(component => component == ".."))
            throw new InvalidDataException("Apple Mail source path contains an unsupported parent component.");
        // A plain '.' means the same checked directory and is the only lexical
        // component normalized for the native reader. Empty components remain
        // for native rejection, and source identity stays the original path.
        return root + string.Join(Path.DirectorySeparatorChar.ToString(),
            components.Where(component => component != "."));
    }

    private static async ValueTask ReportProgressAsync(
        Func<LocalImportProgress, CancellationToken, ValueTask>? progress,
        int processed,
        int imported,
        int duplicates,
        int conflicts,
        int reviewCount,
        int sourceSkippedCount,
        CancellationToken cancellationToken)
    {
        if (progress is not null)
        {
            await progress(
                new LocalImportProgress(processed, imported, duplicates, conflicts, reviewCount)
                {
                    SourceSkippedCount = sourceSkippedCount
                },
                cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private static string StableId(string value) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)))[..16].ToLowerInvariant();

}
