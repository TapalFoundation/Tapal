using System.Runtime.CompilerServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Mime;
using Tapal.Data.Store;

namespace Tapal.Import.Thunderbird;

public sealed class ThunderbirdImportService
{
    private readonly ThunderbirdMboxParser parser;
    private readonly ThunderbirdAddressBookParser addressBookParser;
    private readonly ThunderbirdFilterRuleParser filterRuleParser;

    public ThunderbirdImportService()
        : this(new ThunderbirdMboxParser(), new ThunderbirdAddressBookParser(), new ThunderbirdFilterRuleParser())
    {
    }

    public ThunderbirdImportService(ThunderbirdMboxParser parser)
        : this(parser, new ThunderbirdAddressBookParser(), new ThunderbirdFilterRuleParser())
    {
    }

    public ThunderbirdImportService(
        ThunderbirdMboxParser parser,
        ThunderbirdAddressBookParser addressBookParser)
        : this(parser, addressBookParser, new ThunderbirdFilterRuleParser())
    {
    }

    public ThunderbirdImportService(
        ThunderbirdMboxParser parser,
        ThunderbirdAddressBookParser addressBookParser,
        ThunderbirdFilterRuleParser filterRuleParser)
    {
        this.parser = parser;
        this.addressBookParser = addressBookParser;
        this.filterRuleParser = filterRuleParser;
    }

    public async Task<ThunderbirdImportResult> ImportAsync(
        ThunderbirdImportOptions options,
        ILocalMailStore store,
        CancellationToken cancellationToken,
        Func<LocalImportProgress, CancellationToken, ValueTask>? progress = null)
    {
        await store.InitializeAsync(cancellationToken);
        var account = new MailAccount(
            $"thunderbird-{StableId(options.ProfileDirectory)}",
            options.AccountDisplayName,
            "thunderbird-import@local",
            MailProviderKind.ThunderbirdImport,
            true);
        await store.UpsertAccountAsync(account, cancellationToken);

        var candidateFiles = CandidateMessageFiles(options.ProfileDirectory)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(path => path, StringComparer.Ordinal)
            .ToArray();
        var folders = candidateFiles
            .Select(file => FolderNameFor(options.ProfileDirectory, file))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => new MailFolder(
                $"thunderbird-{StableId(options.ProfileDirectory)}-{StableId(name)}",
                account.Id,
                name,
                WellKnownFolderFor(name),
                name,
                0,
                0))
            .ToDictionary(folder => folder.Name, StringComparer.OrdinalIgnoreCase);
        if (folders.Count == 0)
        {
            folders["Imported"] = new MailFolder(
                $"thunderbird-{StableId(options.ProfileDirectory)}-imported",
                account.Id,
                "Imported",
                WellKnownFolder.Custom,
                "Imported",
                0,
                0);
        }

        await store.UpsertFoldersAsync(folders.Values.ToArray(), cancellationToken);

        var imported = 0;
        var duplicates = 0;
        var conflicts = 0;
        var verified = 0;
        var processed = 0;
        var remainingMessages = Math.Max(0, options.MaxMessages ?? int.MaxValue);
        var errors = new List<string>();
        foreach (var file in candidateFiles)
        {
            if (remainingMessages == 0)
            {
                break;
            }

            var folder = folders[FolderNameFor(options.ProfileDirectory, file)];
            try
            {
                await foreach (var parsed in EnumerateMessageFileAsync(
                                   file,
                                   account.Id,
                                   folder.Id,
                                   remainingMessages,
                                   cancellationToken))
                {
                    var contentFingerprint = LocalImportFingerprint.ForMessageRaw(parsed.RawMime);
                    var canonicalId = parsed.Message.Summary.Id;
                    var resolvedId = await store.ResolveLocalImportMessageIdAsync(
                        canonicalId,
                        LocalImportLegacyMessageIds.Create(
                            LocalImportMessageIdFamily.Thunderbird,
                            LocalImportLegacyMessageIds.SourceIdentity(parsed.Message.Summary, parsed.RawMime)),
                        account.Id,
                        folder.Id,
                        contentFingerprint,
                        DateTimeOffset.UtcNow,
                        cancellationToken) ?? canonicalId;
                    var resolved = string.Equals(resolvedId, canonicalId, StringComparison.Ordinal)
                        ? parsed
                        : parsed with { Message = WithLocalId(parsed.Message, resolvedId) };
                    var existing = await store.ReadMessageAsync(resolvedId, cancellationToken);
                    if (existing is not null)
                    {
                        var existingRaw = await store.ReadRawMimeAsync(resolvedId, cancellationToken);
                        if (HasSameContent(existing, existingRaw, resolved))
                        {
                            if (await VerifyImportedMessageAsync(
                                    store,
                                    resolvedId,
                                    resolved.Attachments.Count(attachment => attachment.Content.Length > 0),
                                    cancellationToken))
                            {
                                duplicates++;
                                processed++;
                                remainingMessages--;
                                await ReportProgressAsync(progress, processed, imported, duplicates, conflicts, errors.Count, cancellationToken);
                                continue;
                            }
                        }
                        else
                        {
                            conflicts++;
                            errors.Add($"{file}: message id {resolvedId} already exists with different content.");
                            processed++;
                            remainingMessages--;
                            await ReportProgressAsync(progress, processed, imported, duplicates, conflicts, errors.Count, cancellationToken);
                            continue;
                        }
                    }

                    if (existing is null)
                    {
                        await RecordOwnershipAsync(
                            store,
                            options.OwnershipRunFingerprint,
                            LocalImportOwnedItemKind.Message,
                            resolvedId,
                            contentFingerprint,
                            LocalImportOwnedItemState.Planned,
                            cancellationToken);
                    }

                    await store.UpsertMessageAsync(resolved.Message, $"thunderbird/raw/{Path.GetFileName(file)}", cancellationToken);
                    using var rawStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(resolved.RawMime));
                    await store.SaveRawMimeAsync(resolvedId, rawStream, cancellationToken);
                    await SaveAttachmentsAsync(store, resolvedId, resolved.Attachments, cancellationToken);
                    if (await VerifyImportedMessageAsync(
                            store,
                            resolvedId,
                            resolved.Attachments.Count(attachment => attachment.Content.Length > 0),
                            cancellationToken))
                    {
                        verified++;
                        if (existing is null)
                        {
                            await RecordOwnershipAsync(
                                store,
                                options.OwnershipRunFingerprint,
                                LocalImportOwnedItemKind.Message,
                                resolvedId,
                                contentFingerprint,
                                LocalImportOwnedItemState.Committed,
                                cancellationToken);
                        }
                    }
                    else
                    {
                        errors.Add($"{file}: imported message could not be verified after local write.");
                    }

                    imported++;
                    processed++;
                    remainingMessages--;
                    await ReportProgressAsync(progress, processed, imported, duplicates, conflicts, errors.Count, cancellationToken);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                errors.Add($"{file}: {exception.Message}");
                processed++;
                await ReportProgressAsync(progress, processed, imported, duplicates, conflicts, errors.Count, cancellationToken);
            }
        }

        var countedFolders = await CountFoldersAsync(store, folders.Values.ToArray(), cancellationToken);
        await store.UpsertFoldersAsync(countedFolders, cancellationToken);

        var addressBooks = AddressBookFiles(options.ProfileDirectory)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(path => path, StringComparer.Ordinal)
            .ToArray();
        var addressBookResult = await addressBookParser.ParseAsync(addressBooks, cancellationToken);
        var importedContacts = 0;
        foreach (var contact in addressBookResult.Contacts)
        {
            var fingerprint = LocalImportFingerprint.ForContact(contact);
            var existing = await store.ReadContactAsync(contact.Id, cancellationToken);
            if (existing is not null)
            {
                if (!string.Equals(
                        LocalImportFingerprint.ForContact(existing),
                        fingerprint,
                        StringComparison.Ordinal))
                {
                    errors.Add($"{contact.Id}: contact id already exists with different local content.");
                }

                continue;
            }

            await RecordOwnershipAsync(
                store,
                options.OwnershipRunFingerprint,
                LocalImportOwnedItemKind.Contact,
                contact.Id,
                fingerprint,
                LocalImportOwnedItemState.Planned,
                cancellationToken);
            await store.UpsertContactsAsync([contact], cancellationToken);
            await RecordOwnershipAsync(
                store,
                options.OwnershipRunFingerprint,
                LocalImportOwnedItemKind.Contact,
                contact.Id,
                fingerprint,
                LocalImportOwnedItemState.Committed,
                cancellationToken);
            importedContacts++;
        }

        var filterRuleFiles = FilterRuleFiles(options.ProfileDirectory).ToArray();
        var filterRuleResult = await filterRuleParser.ParseAsync(filterRuleFiles, cancellationToken);
        errors.AddRange(addressBookResult.Errors);
        errors.AddRange(filterRuleResult.Errors);
        var supportedFilterRules = filterRuleResult.Rules.Count(rule => rule.IsSupported);
        return new ThunderbirdImportResult(
            account,
            countedFolders,
            imported,
            duplicates,
            conflicts,
            verified,
            importedContacts,
            supportedFilterRules,
            filterRuleResult.Rules.Count - supportedFilterRules,
            addressBooks,
            filterRuleFiles,
            filterRuleResult.Rules,
            errors);
    }

    private static Task RecordOwnershipAsync(
        ILocalMailStore store,
        string? runFingerprint,
        LocalImportOwnedItemKind kind,
        string localId,
        string contentFingerprint,
        LocalImportOwnedItemState state,
        CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(runFingerprint)
            ? Task.CompletedTask
            : store.RecordLocalImportOwnershipAsync(
                runFingerprint,
                kind,
                localId,
                contentFingerprint,
                state,
                DateTimeOffset.UtcNow,
                cancellationToken);

    private static MailMessage WithLocalId(MailMessage message, string localId) =>
        message with { Summary = message.Summary with { Id = localId } };

    private async IAsyncEnumerable<ThunderbirdParsedMessage> EnumerateMessageFileAsync(
        string path,
        string accountId,
        string folderId,
        int maxMessages,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (IsMaildirMessage(path))
        {
            yield return await parser.ParseEmlEntryAsync(path, accountId, folderId, cancellationToken);
            yield break;
        }

        await foreach (var message in parser.EnumerateMboxEntriesAsync(
                           path,
                           accountId,
                           folderId,
                           maxMessages,
                           cancellationToken))
        {
            yield return message;
        }
    }

    private static async ValueTask ReportProgressAsync(
        Func<LocalImportProgress, CancellationToken, ValueTask>? progress,
        int processed,
        int imported,
        int duplicates,
        int conflicts,
        int reviewCount,
        CancellationToken cancellationToken)
    {
        if (progress is not null)
        {
            await progress(
                new LocalImportProgress(processed, imported, duplicates, conflicts, reviewCount),
                cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private static IEnumerable<string> CandidateMessageFiles(string profileDirectory)
    {
        if (!Directory.Exists(profileDirectory))
        {
            return [];
        }

        return Directory.EnumerateFiles(profileDirectory, "*", SearchOption.AllDirectories)
            .Where(file =>
                !file.EndsWith(".msf", StringComparison.OrdinalIgnoreCase) &&
                !file.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) &&
                !file.EndsWith(".mab", StringComparison.OrdinalIgnoreCase) &&
                !file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                !file.EndsWith(".dat", StringComparison.OrdinalIgnoreCase))
            .Where(file => IsMaildirMessage(file) || Path.GetExtension(file).Length == 0);
    }

    private static IEnumerable<string> AddressBookFiles(string profileDirectory)
    {
        if (!Directory.Exists(profileDirectory))
        {
            return [];
        }

        return Directory.EnumerateFiles(profileDirectory, "*", SearchOption.TopDirectoryOnly)
            .Where(file =>
                file.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith(".mab", StringComparison.OrdinalIgnoreCase))
            .Where(file => Path.GetFileName(file).Contains("abook", StringComparison.OrdinalIgnoreCase) ||
                           Path.GetFileName(file).Contains("history", StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> FilterRuleFiles(string profileDirectory)
    {
        if (!Directory.Exists(profileDirectory))
        {
            return [];
        }

        return Directory.EnumerateFiles(profileDirectory, "msgFilterRules.dat", SearchOption.AllDirectories)
            .Order(StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsMaildirMessage(string file)
    {
        var parent = Path.GetFileName(Path.GetDirectoryName(file) ?? string.Empty);
        return parent.Equals("cur", StringComparison.OrdinalIgnoreCase) ||
               parent.Equals("new", StringComparison.OrdinalIgnoreCase);
    }

    private static string FolderNameFor(string profileDirectory, string file)
    {
        var directory = Path.GetDirectoryName(file) ?? profileDirectory;
        var relative = Path.GetRelativePath(profileDirectory, directory);
        var name = IsMaildirMessage(file)
            ? Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(file) ?? string.Empty))
            : Path.GetFileName(file);
        if (!string.IsNullOrWhiteSpace(name))
        {
            return CleanFolderName(name);
        }

        var fallback = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .LastOrDefault(part => !string.IsNullOrWhiteSpace(part) && part != "." && part != "Mail" && part != "ImapMail");
        return CleanFolderName(fallback ?? "Imported");
    }

    private static string CleanFolderName(string value) =>
        value.EndsWith(".sbd", StringComparison.OrdinalIgnoreCase) ? value[..^".sbd".Length] : value;

    private static WellKnownFolder WellKnownFolderFor(string name)
    {
        var normalized = name.ToLowerInvariant();
        if (normalized.Contains("inbox", StringComparison.Ordinal))
        {
            return WellKnownFolder.Inbox;
        }

        if (normalized.Contains("sent", StringComparison.Ordinal))
        {
            return WellKnownFolder.Sent;
        }

        if (normalized.Contains("draft", StringComparison.Ordinal))
        {
            return WellKnownFolder.Drafts;
        }

        if (normalized.Contains("trash", StringComparison.Ordinal))
        {
            return WellKnownFolder.Trash;
        }

        if (normalized.Contains("junk", StringComparison.Ordinal) ||
            normalized.Contains("spam", StringComparison.Ordinal))
        {
            return WellKnownFolder.Junk;
        }

        if (normalized.Contains("archive", StringComparison.Ordinal))
        {
            return WellKnownFolder.Archive;
        }

        return WellKnownFolder.Custom;
    }

    private static string StableId(string value) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)))[..16].ToLowerInvariant();

    private static bool HasSameContent(
        MailMessage existing,
        string? existingRaw,
        ThunderbirdParsedMessage parsed)
    {
        if (!string.IsNullOrWhiteSpace(existingRaw))
        {
            return string.Equals(NormalizeRaw(existingRaw), NormalizeRaw(parsed.RawMime), StringComparison.Ordinal);
        }

        return string.Equals(existing.Summary.Subject, parsed.Message.Summary.Subject, StringComparison.Ordinal) &&
            string.Equals(existing.Summary.From, parsed.Message.Summary.From, StringComparison.Ordinal) &&
            string.Equals(existing.PlainTextBody, parsed.Message.PlainTextBody, StringComparison.Ordinal) &&
            existing.Summary.Date.ToUniversalTime() == parsed.Message.Summary.Date.ToUniversalTime();
    }

    private static string NormalizeRaw(string raw) =>
        raw.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimEnd('\n');

    private static async Task<bool> VerifyImportedMessageAsync(
        ILocalMailStore store,
        string messageId,
        int expectedAttachmentCount,
        CancellationToken cancellationToken)
    {
        var message = await store.ReadMessageAsync(messageId, cancellationToken);
        if (message is null)
        {
            return false;
        }

        var raw = await store.ReadRawMimeAsync(messageId, cancellationToken);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        if (message.Attachments.Count < expectedAttachmentCount)
        {
            return false;
        }

        foreach (var attachment in message.Attachments)
        {
            if (await store.ReadAttachmentAsync(attachment.Id, cancellationToken) is null)
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<IReadOnlyList<MailFolder>> CountFoldersAsync(
        ILocalMailStore store,
        IReadOnlyList<MailFolder> folders,
        CancellationToken cancellationToken)
    {
        var counted = new List<MailFolder>(folders.Count);
        foreach (var folder in folders)
        {
            var page = await store.ListMessagesAsync(
                folder.AccountId,
                folder.Id,
                new PageRequest(0, 1),
                cancellationToken);
            counted.Add(folder with { TotalCount = page.Total, UnreadCount = 0 });
        }

        return counted;
    }

    private static async Task SaveAttachmentsAsync(
        ILocalMailStore store,
        string messageId,
        IReadOnlyList<ParsedMimeAttachment> attachments,
        CancellationToken cancellationToken)
    {
        foreach (var attachment in attachments)
        {
            if (attachment.Content.Length == 0)
            {
                continue;
            }

            using var stream = new MemoryStream(attachment.Content);
            await store.SaveAttachmentAsync(
                messageId,
                attachment.FileName,
                attachment.ContentType,
                stream,
                cancellationToken);
        }
    }
}
