using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Mime;
using Tapal.Data.Store;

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
        await store.InitializeAsync(cancellationToken);
        var account = new MailAccount(
            $"apple-mail-{StableId(options.RootDirectory)}",
            options.AccountDisplayName,
            "apple-mail-import@local",
            MailProviderKind.AppleMailImport,
            true);
        await store.UpsertAccountAsync(account, cancellationToken);

        var emlxFiles = Directory.Exists(options.RootDirectory)
            ? Directory.EnumerateFiles(options.RootDirectory, "*.emlx", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(path => path, StringComparer.Ordinal)
                .Take(Math.Max(0, options.MaxMessages ?? int.MaxValue))
                .ToArray()
            : [];
        var foldersByName = emlxFiles
            .Select(FolderNameFor)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => new MailFolder(
                $"apple-mail-{StableId(options.RootDirectory)}-{StableId(name)}",
                account.Id,
                name,
                WellKnownFolderFor(name),
                name,
                0,
                0))
            .ToDictionary(folder => folder.Name, StringComparer.OrdinalIgnoreCase);
        if (foldersByName.Count == 0)
        {
            foldersByName["Imported"] = new MailFolder(
                $"apple-mail-{StableId(options.RootDirectory)}-imported",
                account.Id,
                "Imported",
                WellKnownFolder.Custom,
                "Imported",
                0,
                0);
        }

        await store.UpsertFoldersAsync(foldersByName.Values.ToArray(), cancellationToken);

        var imported = 0;
        var duplicates = 0;
        var conflicts = 0;
        var verified = 0;
        var processed = 0;
        var errors = new List<string>();
        foreach (var path in emlxFiles)
        {
            var folderName = FolderNameFor(path);
            var folder = foldersByName[folderName];
            try
            {
                var parsed = await parser.ParseAsync(path, account.Id, folder.Id, cancellationToken);
                var contentFingerprint = LocalImportFingerprint.ForMessageRaw(parsed.RawMime);
                var canonicalId = parsed.Message.Summary.Id;
                var resolvedId = await store.ResolveLocalImportMessageIdAsync(
                    canonicalId,
                    LocalImportLegacyMessageIds.Create(
                        LocalImportMessageIdFamily.AppleMail,
                        LocalImportLegacyMessageIds.SourceIdentity(parsed.Message.Summary, parsed.RawMime)),
                    account.Id,
                    folder.Id,
                    contentFingerprint,
                    DateTimeOffset.UtcNow,
                    cancellationToken) ?? canonicalId;
                if (!string.Equals(resolvedId, canonicalId, StringComparison.Ordinal))
                {
                    parsed = parsed with { Message = WithLocalId(parsed.Message, resolvedId) };
                }

                var existing = await store.ReadMessageAsync(resolvedId, cancellationToken);
                if (existing is not null)
                {
                    var existingRaw = await store.ReadRawMimeAsync(resolvedId, cancellationToken);
                    if (HasSameContent(existing, existingRaw, parsed))
                    {
                        if (await VerifyImportedMessageAsync(
                                store,
                                parsed.Message.Summary.Id,
                                parsed.Attachments.Count(attachment => attachment.Content.Length > 0),
                                cancellationToken))
                        {
                            duplicates++;
                            processed++;
                            await ReportProgressAsync(progress, processed, imported, duplicates, conflicts, errors.Count, cancellationToken);
                            continue;
                        }
                    }
                    else
                    {
                        conflicts++;
                        errors.Add($"{path}: message id {parsed.Message.Summary.Id} already exists with different content.");
                        processed++;
                        await ReportProgressAsync(progress, processed, imported, duplicates, conflicts, errors.Count, cancellationToken);
                        continue;
                    }
                }

                if (existing is null)
                {
                    await RecordOwnershipAsync(
                        store,
                        options.OwnershipRunFingerprint,
                        parsed.Message.Summary.Id,
                        contentFingerprint,
                        LocalImportOwnedItemState.Planned,
                        cancellationToken);
                }

                await store.UpsertMessageAsync(parsed.Message, $"apple-mail/raw/{Path.GetFileName(path)}", cancellationToken);
                using var rawStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(parsed.RawMime));
                await store.SaveRawMimeAsync(parsed.Message.Summary.Id, rawStream, cancellationToken);
                await SaveAttachmentsAsync(store, parsed.Message.Summary.Id, parsed.Attachments, cancellationToken);
                if (await VerifyImportedMessageAsync(
                        store,
                        parsed.Message.Summary.Id,
                        parsed.Attachments.Count(attachment => attachment.Content.Length > 0),
                        cancellationToken))
                {
                    verified++;
                    if (existing is null)
                    {
                        await RecordOwnershipAsync(
                            store,
                            options.OwnershipRunFingerprint,
                            parsed.Message.Summary.Id,
                            contentFingerprint,
                            LocalImportOwnedItemState.Committed,
                            cancellationToken);
                    }
                }
                else
                {
                    errors.Add($"{path}: imported message could not be verified after local write.");
                }

                imported++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                errors.Add($"{path}: {exception.Message}");
            }

            processed++;
            await ReportProgressAsync(progress, processed, imported, duplicates, conflicts, errors.Count, cancellationToken);
        }

        var folders = await CountFoldersAsync(store, foldersByName.Values.ToArray(), cancellationToken);
        await store.UpsertFoldersAsync(folders, cancellationToken);

        var ruleFiles = RuleFiles(options.RootDirectory)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(path => path, StringComparer.Ordinal)
            .ToArray();
        var ruleResult = await ruleParser.ParseAsync(ruleFiles, cancellationToken);
        errors.AddRange(ruleResult.Errors);
        var supportedRules = ruleResult.Rules.Count(rule => rule.IsSupported);
        var signatureFiles = SignatureFiles(options.RootDirectory)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(path => path, StringComparer.Ordinal)
            .ToArray();
        var signatureResult = await signatureParser.ParseAsync(signatureFiles, cancellationToken);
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
            errors);
    }

    private static Task RecordOwnershipAsync(
        ILocalMailStore store,
        string? runFingerprint,
        string localId,
        string contentFingerprint,
        LocalImportOwnedItemState state,
        CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(runFingerprint)
            ? Task.CompletedTask
            : store.RecordLocalImportOwnershipAsync(
                runFingerprint,
                LocalImportOwnedItemKind.Message,
                localId,
                contentFingerprint,
                state,
                DateTimeOffset.UtcNow,
                cancellationToken);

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

    private static IEnumerable<string> RuleFiles(string rootDirectory)
    {
        if (!Directory.Exists(rootDirectory))
        {
            yield break;
        }

        var mailData = Path.Combine(rootDirectory, "MailData");
        if (Directory.Exists(mailData))
        {
            var syncedRules = Path.Combine(mailData, "SyncedRules.plist");
            if (File.Exists(syncedRules))
            {
                yield return syncedRules;
            }
        }

        foreach (var file in Directory.EnumerateFiles(rootDirectory, "SyncedRules.plist", SearchOption.AllDirectories))
        {
            if (!file.StartsWith(mailData, StringComparison.OrdinalIgnoreCase))
            {
                yield return file;
            }
        }
    }

    private static IEnumerable<string> SignatureFiles(string rootDirectory)
    {
        if (!Directory.Exists(rootDirectory))
        {
            yield break;
        }

        var mailDataSignatures = Path.Combine(rootDirectory, "MailData", "Signatures");
        if (Directory.Exists(mailDataSignatures))
        {
            foreach (var file in Directory.EnumerateFiles(mailDataSignatures, "*.mailsignature", SearchOption.TopDirectoryOnly))
            {
                yield return file;
            }
        }

        foreach (var file in Directory.EnumerateFiles(rootDirectory, "*.mailsignature", SearchOption.AllDirectories))
        {
            if (!file.StartsWith(mailDataSignatures, StringComparison.OrdinalIgnoreCase))
            {
                yield return file;
            }
        }
    }

    private static string FolderNameFor(string emlxPath)
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(emlxPath) ?? string.Empty);
        while (directory is not null)
        {
            if (directory.Name.EndsWith(".mbox", StringComparison.OrdinalIgnoreCase))
            {
                return directory.Name[..^".mbox".Length];
            }

            directory = directory.Parent;
        }

        return "Imported";
    }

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

        if (normalized.Contains("trash", StringComparison.Ordinal) ||
            normalized.Contains("deleted", StringComparison.Ordinal))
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
        AppleMailParsedMessage parsed)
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

    private static MailMessage WithLocalId(MailMessage message, string localId) =>
        message with { Summary = message.Summary with { Id = localId } };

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
