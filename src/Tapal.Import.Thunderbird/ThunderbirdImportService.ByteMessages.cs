using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mime;
using Tapal.Platform;

namespace Tapal.Import.Thunderbird;

public sealed partial class ThunderbirdImportService
{
    private sealed partial class ImportExecution(
        ThunderbirdImportOptions options, string ancillaryProfileDirectory, LocalImportSourcePolicy policy, MailAccount account,
        ILocalMailStore store, ThunderbirdAddressBookParser addressBookParser,
        ThunderbirdFilterRuleParser filterRuleParser,
        Func<LocalImportProgress, CancellationToken, ValueTask>? progress,
        Func<ThunderbirdImportProgress, CancellationToken, ValueTask>? detailedProgress,
        CancellationToken cancellationToken)
    {
        private int created, duplicates, conflicts, heldRecords, heldRemainders, skippedFiles, warnings, preservedLegacy;
        private int processed, importedContacts, ancillaryReview, missingDates;
        private readonly List<string> errors = [];
        private bool diagnosticListTruncated;
        private int Remaining => Math.Max(0, (options.MaxMessages ?? int.MaxValue) - processed);
        private ThunderbirdMessageCounts Counts => new(created, duplicates, heldRecords, heldRemainders,
            skippedFiles, warnings, preservedLegacy);

        internal async Task<ThunderbirdImportResult> RunAsync()
        {
            // Discover before writes so unavailable native admission cannot create
            // a partial account merely because a required backend is missing.
            var discovery = await ThunderbirdConfiguredMailboxDiscovery.DiscoverAsync(
                options.ProfileDirectory, options.DiscoveryLimits, options.SelectedExternalRoots, cancellationToken);
            // An obsolete selection must fail before account, ownership or message
            // writes. A changed preference/store, alias or unavailable root cannot
            // silently turn a prior selection into permission for a different scan.
            foreach (var selection in options.SelectedExternalRoots)
                if (!discovery.Roots.Any(root => root.IsExternal &&
                    root.State == ThunderbirdRootState.Ready &&
                    string.Equals(root.StableKey, selection.RootKey, StringComparison.Ordinal) &&
                    string.Equals(root.PhysicalPath, selection.PhysicalPath, StringComparison.Ordinal)))
                    throw new InvalidDataException("A selected Thunderbird external root changed or is unavailable; rediscover and review it before importing.");
            foreach (var diagnostic in discovery.Diagnostics)
                if (diagnostic.RequiresReview)
                {
                    ancillaryReview = checked(ancillaryReview + 1);
                    AddError($"Thunderbird discovery needs review ({diagnostic.Code}).");
                }
            if (!discovery.IsComplete && ancillaryReview == 0)
            {
                ancillaryReview++;
                AddError("Thunderbird discovery is incomplete; undiscovered messages are not counted.");
            }
            await ReportAsync();
            await store.InitializeAsync(cancellationToken);
            await store.UpsertAccountAsync(account, cancellationToken);
            await store.RegisterLocalImportSourceRunAsync(new(options.OwnershipRunFingerprint!,
                LocalImportSourceRunKind.Thunderbird, account.Id, policy, options.SourceRunStartedAtUtc!.Value), cancellationToken);

            var folders = discovery.Mailboxes.ToDictionary(mailbox => mailbox.StableKey,
                mailbox => CreateFolder(mailbox), StringComparer.Ordinal);
            await store.UpsertLocalImportFoldersAsync(account.Id, folders.Values.ToArray(), cancellationToken);
            foreach (var mailbox in discovery.Mailboxes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var folder = folders[mailbox.StableKey];
                if (mailbox.StoreKind == ThunderbirdStoreKind.Berkeley)
                    await ImportMboxAsync(mailbox.PhysicalPath, mailbox.Length, mailbox.LastWriteTimeUtc, folder.Id);
                else if (mailbox.StoreKind == ThunderbirdStoreKind.ThunderbirdMaildir)
                    foreach (var file in mailbox.CompletedMaildirFiles)
                        await ImportEmlAsync(file.PhysicalPath, file.Length, file.LastWriteTimeUtc, folder.Id);
                else throw new InvalidDataException("Discovery returned an unsupported mailbox store.");
            }
            await store.UpsertLocalImportFoldersAsync(account.Id, folders.Values.ToArray(), cancellationToken);
            // Keep old collapsed folders visible. Never delete/reassign them to
            // make corrected hierarchy appear like a verified message migration.
            var visibleFolders = await store.ListFoldersAsync(account.Id, cancellationToken);
            var currentFolderIds = folders.Values.Select(folder => folder.Id).ToHashSet(StringComparer.Ordinal);
            // This snapshot is an import admission guard, not a durable fence
            // against later account/root growth in the local rule evaluator.
            var accountContainsOnlyCurrentFolders = currentFolderIds.Count > 0 && visibleFolders.All(folder =>
                string.Equals(folder.AccountId, account.Id, StringComparison.Ordinal) && currentFolderIds.Contains(folder.Id)) &&
                currentFolderIds.SetEquals(visibleFolders.Select(folder => folder.Id));
            await ImportAncillaryAsync(discovery.Roots, discovery.IsComplete, accountContainsOnlyCurrentFolders);
            // An incomplete/failed run leaves the new generation pending; only
            // a complete source walk with exact account-folder coverage may
            // authorize its newly imported filter rules.
            if (discovery.IsComplete && ancillarySourcesComplete && filterRuleSourcesComplete &&
                accountContainsOnlyCurrentFolders)
                await store.ActivateThunderbirdImportRunAsync(account.Id,
                    options.OwnershipRunFingerprint!, folders.Values.ToArray(), cancellationToken);
            return new ThunderbirdImportResult(account, visibleFolders, created, duplicates, conflicts,
                created, importedContacts, supportedRules, unsupportedRules, addressBooks, filterFiles,
                filterRules, Array.AsReadOnly(errors.ToArray()))
            {
                MessageCounts = Counts,
                DiscoveryDiagnostics = discovery.Diagnostics,
                DiscoveryIsComplete = discovery.IsComplete,
                AncillarySourcesComplete = ancillarySourcesComplete,
                ServerUriIdentities = discovery.ServerUriIdentities,
                FilterSourceRootIdentities = filterSourceRootIdentities,
                FolderSourceIdentities = Array.AsReadOnly(discovery.Mailboxes.Select(mailbox =>
                    new ThunderbirdFolderSourceIdentity(folders[mailbox.StableKey].Id, mailbox.DisplayName,
                        mailbox.RelativeMailboxPath, mailbox.RootKey)).ToArray()),
                AncillaryReviewCount = ancillaryReview,
                MissingDateImportedMessages = missingDates
            };
        }

        private MailFolder CreateFolder(ThunderbirdMailboxDiscovery mailbox)
        {
            var key = System.Text.Encoding.UTF8.GetBytes(account.Id + '\u001f' + mailbox.StableKey);
            var id = "thunderbird-folder-v1-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(key));
            // UI folders are flat: retain the full relative hierarchy plus a
            // configured root label, rather than showing indistinguishable leaves.
            var rootLabel = string.Join(",", mailbox.ServerKeys);
            if (string.IsNullOrEmpty(rootLabel)) rootLabel = mailbox.RootKey;
            var name = $"[{rootLabel}] {mailbox.RelativeMailboxPath}";
            return new(id, account.Id, name, WellKnownFolderFor(mailbox.DisplayName),
                mailbox.QualifiedProviderPath, 0, 0);
        }

        private async Task<string> RegisterSourceAsync(string path, string folderId, LocalImportSourceFileKind kind)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceId = Guid.NewGuid().ToString("N");
            await store.RegisterLocalImportSourceFileAsync(new(options.OwnershipRunFingerprint!, sourceId,
                kind, path, folderId, DateTimeOffset.UtcNow), cancellationToken);
            return sourceId;
        }

        private async Task HoldRemainderAsync(string sourceId, long offset, string detail)
        {
            await store.RecordLocalImportSourceObservationAsync(new(options.OwnershipRunFingerprint!,
                sourceId, LocalImportSourceObservationKind.HeldRemainder, offset, null, null, null, detail), cancellationToken);
            heldRemainders = checked(heldRemainders + 1);
            AddError($"A Thunderbird source remainder was held ({detail}); its unseen message count is unknown.");
            await ReportAsync();
        }

        private static void RequireDiscoverySnapshot(FileStream source, string path,
            long expectedLength, DateTimeOffset expectedWriteTimeUtc)
        {
            // This catches ordinary growth, replacement and edits between
            // discovery and the retained read. It is not a native file-ID or
            // immutable-content witness; equal metadata can conceal a change.
            if (source.Length != expectedLength ||
                File.GetLastWriteTimeUtc(path) != expectedWriteTimeUtc.UtcDateTime)
                throw new InvalidDataException("A Thunderbird source changed since mailbox discovery.");
        }

        private async Task ImportMboxAsync(string path, long? expectedLength,
            DateTimeOffset expectedWriteTimeUtc, string folderId)
        {
            var sourceId = await RegisterSourceAsync(path, folderId, LocalImportSourceFileKind.Mbox);
            if (expectedLength is null)
            {
                skippedFiles = checked(skippedFiles + 1);
                AddError("A configured Thunderbird MBOX source had no complete discovery snapshot; no records from it were written.");
                await ReportAsync();
                return;
            }
            if (Remaining == 0) { await HoldRemainderAsync(sourceId, 0, "message-limit"); return; }
            FileStream? source = null;
            MboxImportReader? reader = null;
            var primaryFailure = false;
            try
            {
                try
                {
                    source = RegularFileSource.OpenRead(path, null, cancellationToken, SourceDirectoryLinkPolicy.Reject);
                    RequireDiscoverySnapshot(source, path, expectedLength.Value, expectedWriteTimeUtc);
                    reader = new MboxImportReader(source, options.MessageOptions with { IncludeCleaningEvidence = true });
                }
                catch (Exception error) when (IsSourceFailure(error))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    skippedFiles = checked(skippedFiles + 1);
                    AddError("A configured Thunderbird MBOX source changed or could not be admitted; no records from it were written.");
                }
                if (reader is null) { await ReportAsync(); return; }
                var returnedAny = false;
                while (true)
                {
                    var offset = reader.NextRecordOffset;
                    OwnedMboxImportDocument? record = null;
                    Exception? readFailure = null;
                    try
                    {
                        RequireDiscoverySnapshot(source!, path, expectedLength.Value, expectedWriteTimeUtc);
                        record = await reader.ReadNextAsync(cancellationToken);
                        RequireDiscoverySnapshot(source!, path, expectedLength.Value, expectedWriteTimeUtc);
                    }
                    catch (Exception error) when (IsSourceFailure(error))
                    { cancellationToken.ThrowIfCancellationRequested(); readFailure = error; }
                    if (readFailure is not null)
                    {
                        // A post-read snapshot check can reject a fully
                        // materialized record. Release its owned MIME bytes
                        // before recording the held remainder.
                        record?.Dispose();
                        var detail = readFailure is ThunderbirdMboxHeldException held
                            ? $"thunderbird.{held.Reason}.at-{held.AmbiguityOffset.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                            : "source-read-or-parse-failure";
                        await HoldRemainderAsync(sourceId, offset, detail);
                        return;
                    }
                    if (record is null)
                    {
                        if (!returnedAny)
                        {
                            skippedFiles = checked(skippedFiles + 1);
                            AddError("A configured Thunderbird MBOX source was empty.");
                            await ReportAsync();
                        }
                        return;
                    }
                    using (record)
                    {
                        returnedAny = true;
                        var detail = record.Warnings.Count == 0 ? "record" :
                            "record." + string.Join('.', record.Warnings.Select(item => item.ToString()));
                        await ObserveAndImportAsync(record.MimeDocument, sourceId, folderId,
                            record.SourceOffset, record.EncodedLength, record.WireFingerprint,
                            record.Warnings.Count, detail, LegacyMimeIdentityMode.None);
                        if (Remaining == 0)
                        {
                            RequireDiscoverySnapshot(source!, path, expectedLength.Value, expectedWriteTimeUtc);
                            if (!record.EndedAtEndOfFile)
                                await HoldRemainderAsync(sourceId, reader.NextRecordOffset, "message-limit");
                            return;
                        }
                    }
                }
            }
            catch { primaryFailure = true; throw; }
            finally
            {
                try
                {
                    try { reader?.Dispose(); }
                    catch (Exception) when (primaryFailure) { }
                }
                finally
                {
                    try { if (source is not null) await source.DisposeAsync(); }
                    catch (Exception) when (primaryFailure) { }
                }
            }
        }

        private async Task ImportEmlAsync(string path, long expectedLength,
            DateTimeOffset expectedWriteTimeUtc, string folderId)
        {
            var sourceId = await RegisterSourceAsync(path, folderId, LocalImportSourceFileKind.Eml);
            if (Remaining == 0) { await HoldRemainderAsync(sourceId, 0, "message-limit"); return; }
            OwnedMimeImportDocument? document = null;
            try { document = await ReadEmlSourceAsync(path, expectedLength, expectedWriteTimeUtc); }
            catch (Exception error) when (IsSourceFailure(error))
            {
                cancellationToken.ThrowIfCancellationRequested();
                skippedFiles = checked(skippedFiles + 1);
                AddError("A completed Thunderbird maildir file changed or could not be read as bounded MIME; it was skipped.");
            }
            if (document is null) { await ReportAsync(); return; }
            using (document)
                await ObserveAndImportAsync(document, sourceId, folderId, 0, document.RawLength,
                    document.RawFingerprint, 0, "record", LegacyMimeIdentityMode.BomAwareEml);
        }

        private async Task<OwnedMimeImportDocument> ReadEmlSourceAsync(string path,
            long expectedLength, DateTimeOffset expectedWriteTimeUtc)
        {
            OwnedMimeImportDocument? document = null;
            try
            {
                var source = RegularFileSource.OpenRead(path, options.MessageOptions.MimeLimits.MaximumRawBytes,
                    cancellationToken, SourceDirectoryLinkPolicy.Reject);
                var primaryFailure = false;
                try
                {
                    RequireDiscoverySnapshot(source, path, expectedLength, expectedWriteTimeUtc);
                    document = await BoundedMimeInput.ReadEmlAsync(source, options.MessageOptions.MimeLimits, cancellationToken, includeCleaningEvidence: true);
                    RequireDiscoverySnapshot(source, path, expectedLength, expectedWriteTimeUtc);
                }
                catch { primaryFailure = true; throw; }
                finally
                {
                    try { await source.DisposeAsync(); }
                    catch (Exception) when (primaryFailure) { }
                }
                return document;
            }
            catch { document?.Dispose(); throw; }
        }

        private async Task ObserveAndImportAsync(OwnedMimeImportDocument document, string sourceId,
            string folderId, long offset, long length, string wireFingerprint, int warningCount,
            string detail, LegacyMimeIdentityMode identityMode)
        {
            await store.RecordLocalImportSourceObservationAsync(new(options.OwnershipRunFingerprint!, sourceId,
                LocalImportSourceObservationKind.Record, offset, length, wireFingerprint,
                document.RawFingerprint, detail), cancellationToken);
            warnings = checked(warnings + warningCount);
            if (warningCount > 0)
            {
                AddError("A Thunderbird MBOX record retained interpretation warnings; keep the original source.");
                // These source observations are already durable, even if the
                // following message store call fails or has an unknown commit.
                await ReportAsync();
            }
            if (!document.HasCompleteProjection)
            {
                heldRecords = checked(heldRecords + 1);
                AddError("A located Thunderbird record has an incomplete MIME projection and was held without a message write.");
            }
            else
            {
                var identity = await LocalMimeImportIdentity.CreateAsync(document, account.Id,
                    LocalImportMessageIdFamily.Thunderbird, identityMode, cancellationToken);
                using var write = await OwnedMimeImportWrite.CreateAsync(document, identity.CanonicalId,
                    account.Id, folderId, DateTimeOffset.UnixEpoch, identity.LegacyCandidateIds,
                    options.OwnershipRunFingerprint, DateTimeOffset.UtcNow, cancellationToken);
                // No source-read catch encloses provenance or persistence.
                var result = await store.ImportMessageBytesAsync(write.Request, cancellationToken);
                preservedLegacy = checked(preservedLegacy + result.PreservedLegacyCandidateCount);
                switch (result.Disposition)
                {
                    case LocalImportMessageWriteDisposition.Created:
                        created = checked(created + 1);
                        if (document.Projection.Date is null)
                        {
                            missingDates = checked(missingDates + 1);
                            ancillaryReview = checked(ancillaryReview + 1);
                            AddError("A Thunderbird message was imported without a Date header; its date remains unknown.");
                        }
                        break;
                    case LocalImportMessageWriteDisposition.Duplicate: duplicates = checked(duplicates + 1); break;
                    case LocalImportMessageWriteDisposition.Conflict:
                        conflicts = checked(conflicts + 1);
                        heldRecords = checked(heldRecords + 1);
                        AddError("A Thunderbird message conflicts with existing local content or folder placement; neither was changed.");
                        break;
                    case LocalImportMessageWriteDisposition.Ambiguous:
                    case LocalImportMessageWriteDisposition.ContentUnavailable:
                        heldRecords = checked(heldRecords + 1);
                        AddError($"A Thunderbird message was held ({result.Disposition}); existing content/folder placement was preserved.");
                        break;
                    default: throw new InvalidOperationException("Unsupported atomic import result.");
                }
                if (result.PreservedLegacyCandidateCount > 0)
                    AddError("Historical Thunderbird identity candidates were preserved; candidate observations are not distinct message counts.");
            }
            processed = checked(processed + 1);
            await ReportAsync();
        }

        private async ValueTask ReportAsync()
        {
            // Deliver acknowledged counts before a callback/checkpoint can fail.
            if (detailedProgress is not null)
                await detailedProgress(new(processed, Counts, importedContacts, ancillaryReview, missingDates), cancellationToken);
            if (progress is not null)
                await progress(new(processed, created, duplicates, conflicts,
                    checked(heldRecords + heldRemainders + skippedFiles + warnings + preservedLegacy + ancillaryReview))
                    { SourceSkippedCount = skippedFiles }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }

        private void AddError(string detail)
        {
            if (errors.Count < options.DiscoveryLimits.MaximumDiagnostics - 1) errors.Add(detail);
            else if (!diagnosticListTruncated)
            {
                errors.Add("Additional import details were omitted from this bounded list; exact progress counters are retained.");
                diagnosticListTruncated = true;
            }
        }

        private static bool IsSourceFailure(Exception error) =>
            (error is IOException or UnauthorizedAccessException or InvalidDataException or FormatException) &&
            error is not SourceAdmissionException { Reason: SourceAdmissionFailureReason.UnsupportedPlatform };

        private static WellKnownFolder WellKnownFolderFor(string name)
        {
            var normalized = name.ToLowerInvariant();
            if (normalized.Contains("inbox", StringComparison.Ordinal)) return WellKnownFolder.Inbox;
            if (normalized.Contains("sent", StringComparison.Ordinal)) return WellKnownFolder.Sent;
            if (normalized.Contains("draft", StringComparison.Ordinal)) return WellKnownFolder.Drafts;
            if (normalized.Contains("trash", StringComparison.Ordinal)) return WellKnownFolder.Trash;
            if (normalized.Contains("junk", StringComparison.Ordinal) || normalized.Contains("spam", StringComparison.Ordinal)) return WellKnownFolder.Junk;
            return normalized.Contains("archive", StringComparison.Ordinal) ? WellKnownFolder.Archive : WellKnownFolder.Custom;
        }
    }
}
