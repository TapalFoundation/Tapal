using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Contacts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    [RelayCommand]
    private Task ImportVCardContactsAsync() =>
        RunOwnedLocalImportAsync(ImportVCardContactsCoreAsync);

    private async Task ImportVCardContactsCoreAsync(LocalImportRun ownedRun)
    {
        var selectedFile = pendingImportFile;
        if (selectedFile is not null && selectedFile.Format != AcceptedImportFileFormat.VCard)
        {
            MailImportStatus = "The selected file is not a vCard source. Use its matching import action or choose a .vcf or .vcard file.";
            StatusText = "Choose a vCard file";
            return;
        }
        var sourcePath = MailImportPath.Trim();
        if (selectedFile is null && string.IsNullOrWhiteSpace(sourcePath))
        {
            MailImportStatus = "Enter a local .vcf or .vcard file path, or a folder containing vCard files, before importing contacts.";
            StatusText = "Enter a contacts import path";
            return;
        }
        var runSourceGeneration = Interlocked.Read(ref mailImportSourceGeneration);
        var headlineRefreshIntent = Interlocked.Read(ref explicitMailRefreshHeadlineIntentRevision);
        if (!TryBeginMailImport(out var importOperation, ownedRun)) return;
        if (selectedFile is not null &&
            Interlocked.Read(ref mailImportSourceGeneration) != runSourceGeneration)
        {
            EndMailImport(importOperation, ownedRun);
            return;
        }
        ActiveAcceptedImportFile? activeFile = null;
        if (selectedFile is not null &&
            !TryTakeAcceptedImportForRun(selectedFile, AcceptedImportFileFormat.VCard, out activeFile))
        {
            EndMailImport(importOperation, ownedRun);
            return;
        }

        var presentation = new MailImportRunPresentation(this, importOperation, runSourceGeneration, headlineRefreshIntent);
        AttachMailImportRunPresentation(presentation, ownedRun);

        CancellationToken cancellationToken = default;
        ImportRunHandle? importRun = null;
        var importedContacts = 0;
        var duplicates = 0;
        var conflicts = 0;
        var skippedFiles = 0;
        var processedFiles = 0;
        var runBudgetHolds = 0;
        long chargedInputCharacters = 0;
        long observedContacts = 0;
        const long maximumRunInputCharacters = 128L * 1024 * 1024;
        const long maximumRunContacts = 100_000;
        var contactWriteAttempted = false;
        var textLimits = new LocalSourceTextLimits(16 * 1024 * 1024, 16 * 1024 * 1024,
            1024 * 1024, 100_000);

        string Counts() => $"{importedContacts.ToString(CultureInfo.InvariantCulture)} acknowledged contact write(s), " +
            $"{duplicates.ToString(CultureInfo.InvariantCulture)} exact duplicate observation(s), " +
            $"{conflicts.ToString(CultureInfo.InvariantCulture)} held contact identity group(s), " +
            $"{skippedFiles.ToString(CultureInfo.InvariantCulture)} held source file(s), and {runBudgetHolds.ToString(CultureInfo.InvariantCulture)} held source remainder observation(s)";

        async Task CheckpointAsync(CancellationToken token)
        {
            activeMailImportProgress = new LocalImportProgress(processedFiles, importedContacts,
                duplicates, conflicts, checked(conflicts + skippedFiles + runBudgetHolds)) { SourceSkippedCount = skippedFiles };
            if (importRun is not null && !await importRunOutcomeStore.CheckpointAsync(importRun,
                    importedContacts, checked(duplicates + skippedFiles), checked(conflicts + skippedFiles + runBudgetHolds),
                    DateTimeOffset.UtcNow, token))
                throw new IOException("The durable contacts import checkpoint could not be saved.");
        }

        try
        {
            cancellationToken = importOperation.Token;
            ResetMailImportReview(presentation, "vCard");
            LocalImportPathSelection? selection = null;
            IReadOnlyList<string?> sources;
            if (activeFile is null)
            {
                presentation.SetStatus("Checking local vCard sources...");
                selection = await LocalImportPathDiscovery.DiscoverAsync(sourcePath,
                    IsVCardFile, cancellationToken);
                if (!selection.Discovery.IsComplete)
                {
                    ShowLocalSourceDiscoveryHold("vCard", selection.Discovery, presentation);
                    return;
                }
                sources = selection.Discovery.Files.Select(path => (string?)path).ToArray();
            }
            else sources = new string?[] { null };
            if (sources.Count == 0)
            {
                presentation.SetStatus("No .vcf or .vcard contact files found at that path. Export contacts as vCard, then choose the file or containing folder.");
                presentation.SetHeadline("No vCard files found");
                return;
            }
            cancellationToken.ThrowIfCancellationRequested();
            importRun = await BeginImportRunAsync(ImportRunKind.VCard, requireDurableState: true);
            if (importRun is null)
            {
                presentation.SetStatus("Contacts import stopped before contact writes because durable import state is unavailable. Check local storage and retry.");
                presentation.SetHeadline("Contacts import state unavailable");
                return;
            }
            presentation.SetStatus($"Importing contacts from {sources.Count.ToString(CultureInfo.InvariantCulture)} vCard file(s)...");
            presentation.SetHeadline("Importing contacts");
            foreach (var path in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (chargedInputCharacters >= maximumRunInputCharacters || observedContacts >= maximumRunContacts)
                {
                    runBudgetHolds = 1;
                    await CheckpointAsync(cancellationToken);
                    break;
                }
                IReadOnlyList<VCardImportCandidate> candidates;
                // Reserve the per-file allowance until a complete bounded read
                // supplies its exact text length. Failed reads retain that charge.
                var fileCharacters = textLimits.MaximumCharacters;
                var fileContacts = 0;
                try
                {
                    // Admission, bounded decoding, complete parsing and identity
                    // staging are the only operations inside this source catch.
                    // The native grant is opened on this caller context before
                    // the CPU/read worker borrows its stream.
                    var borrowedSource = activeFile is null
                        ? null : await activeFile.OpenReadOnceAsync(cancellationToken);
                    candidates = await Task.Run(async () =>
                    {
                        var raw = borrowedSource is null
                            ? await BoundedLocalTextReader.ReadAsync(path!, textLimits,
                                selection!.DirectoryLinks, cancellationToken).ConfigureAwait(false)
                            : await BoundedLocalTextReader.ReadAsync(borrowedSource, textLimits,
                                cancellationToken).ConfigureAwait(false);
                        fileCharacters = raw.Length;
                        if (fileCharacters > maximumRunInputCharacters - chargedInputCharacters)
                            throw new VCardRunBudgetException();
                        var contacts = VCardContactParser.Parse(raw, VCardParseLimits.LocalFileDefault,
                            cancellationToken);
                        fileContacts = contacts.Count;
                        if (fileContacts > maximumRunContacts - observedContacts)
                            throw new VCardRunBudgetException();
                        return StageVCardImportCandidates(contacts, cancellationToken);
                    }, cancellationToken);
                }
                catch (VCardRunBudgetException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // One observation covers this source and the unvisited
                    // selection; their remaining contact counts are unknown.
                    runBudgetHolds = 1;
                    processedFiles++;
                    await CheckpointAsync(cancellationToken);
                    break;
                }
                catch (Exception error) when (IsVCardSourceFailure(error) ||
                    (activeFile is not null && IsAcceptedImportFileSourceFailure(error)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    skippedFiles++;
                    processedFiles++;
                    await CheckpointAsync(cancellationToken);
                    continue;
                }
                finally
                {
                    // Charge decoded text even when parsing fails; a read that
                    // did not complete retains its conservative per-file reservation.
                    // The last attempted file can overshoot by one bounded file.
                    chargedInputCharacters += fileCharacters;
                    observedContacts += fileContacts;
                }

                if (candidates.Count == 0) skippedFiles++;
                foreach (var candidate in candidates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (candidate.HasConflictingContent)
                    {
                        conflicts++;
                        continue;
                    }
                    // These count exact copies inside this source, independently
                    // of whether its representative matches a current local row.
                    duplicates = checked(duplicates + candidate.CopyCount - 1);
                    var contact = candidate.Contact;
                    var existing = await localStore.ReadContactAsync(contact.Id, cancellationToken);
                    if (existing is not null)
                    {
                        if (string.Equals(LocalImportFingerprint.ForContact(existing), candidate.Fingerprint,
                                StringComparison.Ordinal)) duplicates++;
                        else conflicts++;
                        continue;
                    }

                    await localStore.RecordLocalImportOwnershipAsync(importRun.RunFingerprint,
                        LocalImportOwnedItemKind.Contact, contact.Id, candidate.Fingerprint,
                        LocalImportOwnedItemState.Planned, DateTimeOffset.UtcNow, cancellationToken);
                    // The store verifies the planned receipt and inserts only an
                    // absent contact, committing creation custody in one transaction.
                    // A throwing write has unknown commit status, never a source skip.
                    contactWriteAttempted = true;
                    if (await localStore.InsertOwnedImportContactAsync(importRun.RunFingerprint, contact,
                            candidate.Fingerprint, DateTimeOffset.UtcNow, cancellationToken))
                        importedContacts++; // Acknowledge before any subsequent await.
                    else
                        conflicts++; // Another writer claimed the ID after our observation.
                }
                processedFiles++;
                await CheckpointAsync(cancellationToken);
            }

            presentation.SetStatus($"vCard import finished with {Counts()}. Duplicate observations include identical copies within a source file and matching local contacts. Supported fields are name, email addresses, organization, notes and photo reference; other vCard fields are not copied. Original exports and provider address books were not changed.");
            AddSkippedImportReviewItem(presentation,"vCard duplicate contacts", duplicates, "observation(s)",
                "Identical source copies were coalesced and matching local contacts were not rewritten.");
            if (conflicts > 0)
                presentation.AddReviewItem("Conflict", "vCard contacts",
                    $"{conflicts.ToString(CultureInfo.InvariantCulture)} held contact identity group(s)",
                    "Different source contents share an identity, or the source differs from an existing contact. Those groups were not written.",
                    "Review the existing contact and source export before deciding which version to keep.");
            AddSkippedImportReviewItem(presentation,"vCard import", skippedFiles, "file(s)",
                "Empty, unsupported, malformed, over-limit or unreadable exports were held without importing a partial file.");
            if (runBudgetHolds > 0)
                presentation.AddReviewItem("Review", "vCard source selection", "Remaining sources held",
                    "The run's text or contact budget was reached. The current file and remaining selected sources were not imported; their contact count is unknown.",
                    "Choose a smaller batch of source files. Earlier acknowledged contact writes remain.");
            presentation.SetHeadline(conflicts > 0 || skippedFiles > 0 || runBudgetHolds > 0 ? "Contacts import needs review" :
                importedContacts > 0 ? "Contacts import complete" : "Contacts import already complete");
            AddAudit("User", "Local vCard contacts import completed", presentation.RunStatus!);
            await FinishImportRunAsync(importRun,
                conflicts > 0 || skippedFiles > 0 || runBudgetHolds > 0 ? ImportRunOutcome.NeedsReview : ImportRunOutcome.Completed,
                importedContacts, checked(duplicates + skippedFiles), checked(conflicts + skippedFiles + runBudgetHolds));
        }
        catch (OperationCanceledException)
        {
            presentation.SetStatus(importRun is null
                ? "Contacts import preparation stopped before any contact writes began."
                : $"Contacts import stopped with {Counts()}. A write that did not return may have committed; review local Contacts before retrying the source.");
            presentation.SetHeadline("Contacts import stopped");
            AddAudit("User", "Local vCard import stopped", "Acknowledged counts retained; private source details omitted");
            if (importRun is not null)
            {
                try { await CheckpointAsync(CancellationToken.None); }
                catch (Exception) { AddAudit("TAPAL", "vCard interruption counts unavailable", "Primary cancellation retained; private details omitted"); }
                try
                {
                    if (!await importRunOutcomeStore.InterruptAsync(importRun, DateTimeOffset.UtcNow, CancellationToken.None))
                        AddAudit("TAPAL", "vCard interruption state unavailable", "Stopped import may require recovery; private details omitted");
                }
                catch (Exception) { AddAudit("TAPAL", "vCard interruption state unavailable", "Primary cancellation retained; private details omitted"); }
                try
                {
                    await CheckImportRunOutcomeNotificationsAsync(CancellationToken.None);
                    await RefreshMailImportRollbackAsync(CancellationToken.None);
                }
                catch (Exception) { AddAudit("TAPAL", "vCard interruption presentation unavailable", "Primary cancellation retained; private details omitted"); }
            }
        }
        catch (Exception exception)
        {
            presentation.SetStatus(importRun is null
                ? "Contacts import preparation failed before any contact writes began. Check the selected source and local storage before retrying."
                : $"vCard import failed with {Counts()}. A write that did not return may have committed; review local Contacts before retrying.");
            presentation.AddReviewItem("Failed", "vCard import", "Import failed", DescribeStartupFailure(exception),
                importRun is null ? "Check local storage and source permissions before retrying. No contact writes began."
                    : "Check local storage and source permissions. Confirmed writes remain; a failed storage call does not prove no commit occurred.");
            presentation.SetHeadline("Contacts import failed");
            AddAudit("TAPAL", "Local vCard import failed", "Acknowledged counts retained; private error detail omitted");
            try
            {
                await FinishImportRunAsync(importRun, ImportRunOutcome.Failed, importedContacts,
                    checked(duplicates + skippedFiles), checked(conflicts + skippedFiles + runBudgetHolds + 1));
            }
            catch (Exception) { AddAudit("TAPAL", "vCard failure outcome unavailable", "Primary failure and acknowledged counts retained; private details omitted"); }
        }
        finally
        {
            try
            {
                if (contactWriteAttempted)
                {
                    try { await LoadContactsAsync(CancellationToken.None); }
                    catch (Exception) { AddAudit("TAPAL", "vCard contacts refresh unavailable", "Import status retained; refresh Contacts to inspect local state; private details omitted"); }
                    finally
                    {
                        presentation.RestoreAfterRefresh();
                    }
                }
            }
            finally
            {
                try
                {
                    if (activeFile is not null) await activeFile.DisposeAsync();
                }
                catch (Exception)
                {
                    AddAudit("TAPAL", "vCard import grant cleanup unavailable", "Import status and acknowledged writes retained; private details omitted");
                }
                finally { EndMailImport(importOperation, ownedRun); }
            }
        }
    }

    private sealed class VCardRunBudgetException : Exception { }

    private sealed record VCardImportCandidate(Contact Contact, string Fingerprint,
        int CopyCount, bool HasConflictingContent);

    private static IReadOnlyList<VCardImportCandidate> StageVCardImportCandidates(
        IReadOnlyList<Contact> contacts, CancellationToken cancellationToken)
    {
        var candidates = new List<VCardImportCandidate>(contacts.Count);
        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var parsed in contacts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var contact = parsed with { Id = $"local-vcard-{StableLocalImportId(parsed.Id)}" };
            var fingerprint = LocalImportFingerprint.ForContact(contact);
            if (indexById.TryGetValue(contact.Id, out var index))
            {
                var previous = candidates[index];
                candidates[index] = previous with
                {
                    CopyCount = checked(previous.CopyCount + 1),
                    HasConflictingContent = previous.HasConflictingContent ||
                        !string.Equals(previous.Fingerprint, fingerprint, StringComparison.Ordinal)
                };
            }
            else
            {
                indexById.Add(contact.Id, candidates.Count);
                candidates.Add(new(contact, fingerprint, 1, false));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return Array.AsReadOnly(candidates.ToArray());
    }

    private static bool IsVCardSourceFailure(Exception error) =>
        (error is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or ObjectDisposedException) &&
        error is not SourceAdmissionException { Reason: SourceAdmissionFailureReason.UnsupportedPlatform };
}
