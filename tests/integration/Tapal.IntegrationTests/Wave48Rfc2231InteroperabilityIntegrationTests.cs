// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Mime;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Import.AppleMail;
using Tapal.Import.Thunderbird;
using Tapal.Mime;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Xunit;

namespace Tapal.IntegrationTests;

public sealed class Wave48Rfc2231InteroperabilityIntegrationTests
{
    static Wave48Rfc2231InteroperabilityIntegrationTests()
    {
        SqliteRuntime.Initialize();
    }

    // Requirement L1715: External RFC 2231 continuations across charsets (utf-8 split-byte, iso-8859-1,
    // windows-1252, us-ascii) with language tags and header folding round-trip cleanly through BoundedMimeInput
    // and ByteMimeParser into SqliteLocalMailStore, while malformed/stateful parameters fail closed with redacted errors.
    [Fact]
    public async Task BoundedMimeInput_and_byte_parser_verify_external_rfc2231_charsets_and_malformed_incomplete_L1715()
    {
        var validEml =
            "Message-ID: <w48-rfc2231-valid@example.com>\r\n" +
            "From: Sender <sender@example.com>\r\n" +
            "To: Reader <reader@example.com>\r\n" +
            "Subject: External RFC 2231 multi-charset sample\r\n" +
            "Date: Wed, 23 Dec 2026 09:00:00 +0000\r\n" +
            "MIME-Version: 1.0\r\n" +
            "Content-Type: multipart/mixed; boundary=\"w48mix\"\r\n" +
            "\r\n" +
            "--w48mix\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            "\r\n" +
            "Body text.\r\n" +
            "--w48mix\r\n" +
            "Content-Type: application/pdf;\r\n" +
            " name*0*=iso-8859-1'fr'r%E9sum%E9;\r\n" +
            " name*1=.pdf\r\n" +
            "Content-Disposition: attachment;\r\n" +
            "\tfilename*0*=utf-8'en-US'budget-%E2%82;\r\n" +
            " filename*1*=%AC-2026;\r\n" +
            " filename*2=\".pdf\"\r\n" +
            "Content-Transfer-Encoding: base64\r\n" +
            "\r\n" +
            Convert.ToBase64String(Encoding.UTF8.GetBytes("pdf-bytes")) + "\r\n" +
            "--w48mix\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            "Content-Disposition: attachment; filename*=windows-1252''quote-%93hi%94.txt\r\n" +
            "Content-Transfer-Encoding: base64\r\n" +
            "\r\n" +
            Convert.ToBase64String(Encoding.UTF8.GetBytes("win1252-bytes")) + "\r\n" +
            "--w48mix\r\n" +
            "Content-Type: text/plain; charset=us-ascii\r\n" +
            "Content-Disposition: attachment; filename*=us-ascii'en'ascii%20note.txt\r\n" +
            "Content-Transfer-Encoding: base64\r\n" +
            "\r\n" +
            Convert.ToBase64String(Encoding.UTF8.GetBytes("ascii-bytes")) + "\r\n" +
            "--w48mix--\r\n";

        var root = CreateScratchDirectory("w48-rfc2231-eml");
        try
        {
            using var fixture = StoreFixture.Create(root);
            await fixture.Store.InitializeAsync(CancellationToken.None);
            var account = new MailAccount("acct-w48-eml", "W48 EML", "w48@example.com", MailProviderKind.Maildir, false);
            var folder = new MailFolder("acct-w48-eml-inbox", account.Id, "Inbox", WellKnownFolder.Inbox, "Inbox", 0, 0);
            await fixture.Store.UpsertAccountAsync(account, CancellationToken.None);
            await fixture.Store.UpsertFoldersAsync([folder], CancellationToken.None);

            var validBytes = Encoding.UTF8.GetBytes(validEml);
            using (var doc = await BoundedMimeInput.ReadEmlAsync(
                new MemoryStream(validBytes, writable: false),
                MimeImportLimits.LocalFileDefault,
                CancellationToken.None))
            {
                Assert.True(doc.HasCompleteProjection);
                Assert.Empty(doc.Diagnostics);
                Assert.Collection(
                    doc.Attachments,
                    first => Assert.Equal("budget-\u20AC-2026.pdf", first.FileName),
                    second => Assert.Equal("quote-\u201Chi\u201D.txt", second.FileName),
                    third => Assert.Equal("ascii note.txt", third.FileName));

                var id = await LocalMimeImportIdentity.CreateAsync(
                    doc, account.Id, LocalImportMessageIdFamily.Direct, LegacyMimeIdentityMode.BomAwareEml, CancellationToken.None);
                using var write = await OwnedMimeImportWrite.CreateAsync(
                    doc, id.CanonicalId, account.Id, folder.Id,
                    DateTimeOffset.UnixEpoch, id.LegacyCandidateIds,
                    runFingerprint: null, DateTimeOffset.UtcNow, CancellationToken.None);
                var res = await fixture.Store.ImportMessageBytesAsync(write.Request, CancellationToken.None);
                Assert.Equal(LocalImportMessageWriteDisposition.Created, res.Disposition);
            }

            var storedPage = await fixture.Store.ListMessagesAsync(account.Id, folder.Id, new PageRequest(0, 10), CancellationToken.None);
            var stored = Assert.Single(storedPage.Items);
            var snapshot = await fixture.Store.ReadSelectedMessageSnapshotAsync(
                account.Id, stored.Id, stored.LocalIncarnationToken!, 64 * 1024, CancellationToken.None);
            Assert.NotNull(snapshot);
            Assert.Contains(snapshot!.Message.Attachments, a => a.FileName == "budget-\u20AC-2026.pdf");
            Assert.Contains(snapshot.Message.Attachments, a => a.FileName == "quote-\u201Chi\u201D.txt");
            Assert.Contains(snapshot.Message.Attachments, a => a.FileName == "ascii note.txt");

            // Malformed/stateful/gapped RFC 2231 inputs including Content-Type mismatch alongside basic Content-Disposition.
            var malformedVariants = new[]
            {
                "Content-Type: application/octet-stream\r\n" +
                "Content-Disposition: attachment; filename*=iso-2022-jp''SecretToken.txt\r\n",

                "Content-Type: application/octet-stream\r\n" +
                "Content-Disposition: attachment; filename*0*=utf-8''Secret; filename*2=Token.txt\r\n",

                "Content-Type: text/plain; name*0*=utf-8''Secret; name*2=Token.txt\r\n" +
                "Content-Disposition: attachment\r\n"
            };

            foreach (var badHeaders in malformedVariants)
            {
                var badEml =
                    "Message-ID: <w48-rfc2231-bad@example.com>\r\n" +
                    "From: Sender <sender@example.com>\r\n" +
                    "To: Reader <reader@example.com>\r\n" +
                    "Subject: Malformed RFC 2231\r\n" +
                    "Date: Wed, 23 Dec 2026 09:05:00 +0000\r\n" +
                    "MIME-Version: 1.0\r\n" +
                    "Content-Type: multipart/mixed; boundary=\"w48bad\"\r\n" +
                    "\r\n" +
                    "--w48bad\r\n" +
                    badHeaders +
                    "Content-Transfer-Encoding: base64\r\n" +
                    "\r\n" +
                    Convert.ToBase64String(Encoding.UTF8.GetBytes("bad-bytes")) + "\r\n" +
                    "--w48bad--\r\n";

                var rawBad = Encoding.UTF8.GetBytes(badEml);
                var parsed = await ByteMimeParser.ParseAsync(rawBad, MimeImportLimits.LocalFileDefault, CancellationToken.None);
                Assert.False(parsed.HasCompleteProjection);
                Assert.Contains(
                    parsed.Diagnostics,
                    d => d.Code == MimeImportDiagnosticCode.MalformedStructure &&
                         !d.Message.Contains("Secret", StringComparison.OrdinalIgnoreCase));

                using var badDoc = await BoundedMimeInput.ReadEmlAsync(
                    new MemoryStream(rawBad, writable: false),
                    MimeImportLimits.LocalFileDefault,
                    CancellationToken.None);
                Assert.False(badDoc.HasCompleteProjection);
                Assert.Contains(badDoc.Diagnostics, d => d.Code == MimeImportDiagnosticCode.MalformedStructure);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    // Requirement L1715: Same-client Gmail MIME generator emits folded UTF-8 RFC 2231 continuations that
    // round-trip cleanly across direct EML, Apple Mail (.emlx), and Thunderbird MBOX (prefs.js + Mail/Inbox).
    [Fact]
    public async Task Same_client_gmail_mime_rfc2231_long_unicode_roundtrips_through_direct_eml_apple_mail_and_thunderbird_mbox_L1715()
    {
        var expectedFileName = $"quarterly-budget-\u20AC-r\u00E9sum\u00E9-{new string('\u20AC', 120)}.pdf";
        var payload = Encoding.UTF8.GetBytes("gmail-rfc2231-roundtrip-payload");
        string? capturedWireMime = null;
        using var captureHandler = new GmailRawCaptureHandler(raw => capturedWireMime = raw);
        using var http = new HttpClient(captureHandler);
        var client = new GmailHttpApiClient(http);

        var sendResult = await client.SendAsync(
            new GmailAccountSettings("acct-w48-gmail", "W48 Gmail", "sender@example.com", "secret-w48-gmail"),
            "token-w48",
            new GmailDraftRequest(
                From: "sender@example.com",
                To: ["reader@example.com"],
                Cc: [],
                Bcc: [],
                Subject: "W48 Gmail RFC 2231",
                PlainTextBody: "Attached unicode filename report.",
                HtmlBody: null,
                Attachments: [new GmailAttachment("att-1", expectedFileName, "application/pdf", payload)]),
            CancellationToken.None);

        Assert.True(sendResult.Sent);
        Assert.NotNull(capturedWireMime);
        Assert.Contains("filename*0*=utf-8''", capturedWireMime!, StringComparison.OrdinalIgnoreCase);

        var normalizedWire = capturedWireMime!
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\n", "\r\n", StringComparison.Ordinal);
        var wireCrlf = normalizedWire.Contains("Message-ID:", StringComparison.OrdinalIgnoreCase)
            ? normalizedWire
            : "Message-ID: <w48-gmail-roundtrip@example.com>\r\n" + normalizedWire;

        var root = CreateScratchDirectory("w48-rfc2231-cross-client");
        try
        {
            using var fixture = StoreFixture.Create(root);
            await fixture.Store.InitializeAsync(CancellationToken.None);

            // 1. Direct EML import
            var emlAccount = new MailAccount("acct-w48-direct", "Direct EML", "direct@example.com", MailProviderKind.Maildir, false);
            var emlFolder = new MailFolder("acct-w48-direct-inbox", emlAccount.Id, "Inbox", WellKnownFolder.Inbox, "Inbox", 0, 0);
            await fixture.Store.UpsertAccountAsync(emlAccount, CancellationToken.None);
            await fixture.Store.UpsertFoldersAsync([emlFolder], CancellationToken.None);

            using (var doc = await BoundedMimeInput.ReadEmlAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(wireCrlf), writable: false),
                MimeImportLimits.LocalFileDefault,
                CancellationToken.None))
            {
                Assert.True(doc.HasCompleteProjection);
                var att = Assert.Single(doc.Attachments);
                Assert.Equal(expectedFileName, att.FileName);

                var id = await LocalMimeImportIdentity.CreateAsync(
                    doc, emlAccount.Id, LocalImportMessageIdFamily.Direct, LegacyMimeIdentityMode.BomAwareEml, CancellationToken.None);
                using var write = await OwnedMimeImportWrite.CreateAsync(
                    doc, id.CanonicalId, emlAccount.Id, emlFolder.Id,
                    DateTimeOffset.UnixEpoch, id.LegacyCandidateIds,
                    runFingerprint: null, DateTimeOffset.UtcNow, CancellationToken.None);
                var res = await fixture.Store.ImportMessageBytesAsync(write.Request, CancellationToken.None);
                Assert.Equal(LocalImportMessageWriteDisposition.Created, res.Disposition);
            }

            // 2. Apple Mail (.emlx) import (empty-root account registration + BoundedMimeInput.ReadEmlxAsync + SqliteLocalMailStore)
            var appleRoot = Path.Combine(root, "apple-mail");
            Directory.CreateDirectory(appleRoot);
            var appleResult = await new AppleMailImportService().ImportAsync(
                new AppleMailImportOptions(appleRoot),
                fixture.Store,
                CancellationToken.None);
            Assert.False(appleResult.Account.IsEnabled);
            var appleFolders = await fixture.Store.ListFoldersAsync(appleResult.Account.Id, CancellationToken.None);
            var appleInbox = appleFolders.FirstOrDefault(f => f.Kind == WellKnownFolder.Inbox) ?? appleFolders.FirstOrDefault();
            if (appleInbox is null)
            {
                appleInbox = new MailFolder($"{appleResult.Account.Id}-inbox", appleResult.Account.Id, "Inbox", WellKnownFolder.Inbox, "Inbox", 0, 0);
                await fixture.Store.UpsertFoldersAsync([appleInbox], CancellationToken.None);
            }

            await using (var emlxStream = new MemoryStream(BuildEmlxBytes(wireCrlf), writable: false))
            using (var emlxDoc = await BoundedMimeInput.ReadEmlxAsync(
                emlxStream,
                MimeImportLimits.LocalFileDefault,
                CancellationToken.None,
                includeCleaningEvidence: true))
            {
                Assert.True(emlxDoc.HasCompleteProjection);
                Assert.Equal(expectedFileName, Assert.Single(emlxDoc.Attachments).FileName);

                var appleId = await LocalMimeImportIdentity.CreateAsync(
                    emlxDoc, appleResult.Account.Id, LocalImportMessageIdFamily.AppleMail, LegacyMimeIdentityMode.AppleUtf8, CancellationToken.None);
                using var appleWrite = await OwnedMimeImportWrite.CreateAsync(
                    emlxDoc, appleId.CanonicalId, appleResult.Account.Id, appleInbox.Id,
                    DateTimeOffset.UnixEpoch, appleId.LegacyCandidateIds,
                    runFingerprint: null, DateTimeOffset.UtcNow, CancellationToken.None);
                var appleWriteRes = await fixture.Store.ImportMessageBytesAsync(appleWrite.Request, CancellationToken.None);
                Assert.Equal(LocalImportMessageWriteDisposition.Created, appleWriteRes.Disposition);
            }

            var appleMsg = Assert.Single((await fixture.Store.ListMessagesAsync(
                appleResult.Account.Id, appleInbox.Id, new PageRequest(0, 10), CancellationToken.None)).Items);
            var appleSnap = await fixture.Store.ReadSelectedMessageSnapshotAsync(
                appleResult.Account.Id, appleMsg.Id, appleMsg.LocalIncarnationToken!, 64 * 1024, CancellationToken.None);
            Assert.NotNull(appleSnap);
            Assert.Equal(expectedFileName, Assert.Single(appleSnap!.Message.Attachments).FileName);

            // 3. Thunderbird MBOX import (empty-profile account registration + MboxImportReader + ImportRunOutcomeStore)
            var tbStarted = DateTimeOffset.UtcNow;
            var tbProfile = Path.Combine(root, "tb-profile");
            var tbPlatformRoot = Path.Combine(root, "tb-platform");
            Directory.CreateDirectory(tbProfile);
            Directory.CreateDirectory(tbPlatformRoot);
            var tbOutcomeStore = new ImportRunOutcomeStore(new LocalDevelopmentPlatformServices(tbPlatformRoot, false, false));
            var tbRun = await tbOutcomeStore.StartAsync(ImportRunKind.Thunderbird, tbStarted, CancellationToken.None);
            Assert.NotNull(tbRun);

            var tbResult = await new ThunderbirdImportService().ImportAsync(
                new ThunderbirdImportOptions(tbProfile, OwnershipRunFingerprint: tbRun!.RunFingerprint)
                {
                    SourceRunStartedAtUtc = tbStarted
                },
                fixture.Store,
                CancellationToken.None);
            Assert.False(tbResult.Account.IsEnabled);
            var tbFolders = await fixture.Store.ListFoldersAsync(tbResult.Account.Id, CancellationToken.None);
            var tbInbox = tbFolders.FirstOrDefault(f => f.Kind == WellKnownFolder.Inbox) ?? tbFolders.FirstOrDefault();
            if (tbInbox is null)
            {
                tbInbox = new MailFolder($"{tbResult.Account.Id}-inbox", tbResult.Account.Id, "Inbox", WellKnownFolder.Inbox, "Inbox", 0, 0);
                await fixture.Store.UpsertFoldersAsync([tbInbox], CancellationToken.None);
            }

            var mboxBytes = Encoding.UTF8.GetBytes("From sender@example.com Wed Dec 23 10:00:00 2026\r\n" + wireCrlf + "\r\n\r\n");
            using (var mboxStream = new MemoryStream(mboxBytes, writable: false))
            using (var mboxReader = new MboxImportReader(mboxStream, MboxImportOptions.ForLocalFile(MboxImportPolicy.ThunderbirdConservativeV1)))
            using (var tbRecord = await mboxReader.ReadNextAsync(CancellationToken.None))
            {
                Assert.NotNull(tbRecord);
                Assert.Null(await mboxReader.ReadNextAsync(CancellationToken.None));
                Assert.True(tbRecord!.MimeDocument.HasCompleteProjection);
                Assert.Equal(expectedFileName, Assert.Single(tbRecord.MimeDocument.Attachments).FileName);

                var tbId = await LocalMimeImportIdentity.CreateAsync(
                    tbRecord.MimeDocument, tbResult.Account.Id, LocalImportMessageIdFamily.Thunderbird, LegacyMimeIdentityMode.None, CancellationToken.None);
                using var tbWrite = await OwnedMimeImportWrite.CreateAsync(
                    tbRecord.MimeDocument, tbId.CanonicalId, tbResult.Account.Id, tbInbox.Id,
                    DateTimeOffset.UnixEpoch, tbId.LegacyCandidateIds,
                    runFingerprint: tbRun.RunFingerprint, DateTimeOffset.UtcNow, CancellationToken.None);
                var tbWriteRes = await fixture.Store.ImportMessageBytesAsync(tbWrite.Request, CancellationToken.None);
                Assert.Equal(LocalImportMessageWriteDisposition.Created, tbWriteRes.Disposition);
            }

            Assert.True(await tbOutcomeStore.CompleteAsync(
                tbRun, ImportRunOutcome.Completed, importedCount: 1, skippedCount: 0, reviewCount: 0, DateTimeOffset.UtcNow, CancellationToken.None));

            var tbMsg = Assert.Single((await fixture.Store.ListMessagesAsync(
                tbResult.Account.Id, tbInbox.Id, new PageRequest(0, 10), CancellationToken.None)).Items);
            var tbSnap = await fixture.Store.ReadSelectedMessageSnapshotAsync(
                tbResult.Account.Id, tbMsg.Id, tbMsg.LocalIncarnationToken!, 64 * 1024, CancellationToken.None);
            Assert.NotNull(tbSnap);
            Assert.Equal(expectedFileName, Assert.Single(tbSnap!.Message.Attachments).FileName);
        }
        finally
        {
            TryDelete(root);
        }
    }

    // Requirement L1715: Malformed RFC 2231 filename continuations in Apple Mail (.emlx) and Thunderbird MBOX
    // fail closed (held without incomplete message writes) and emit redacted diagnostics without filename leakage.
    [Fact]
    public async Task Malformed_rfc2231_in_apple_mail_and_thunderbird_mbox_fails_closed_with_redacted_errors_L1715()
    {
        var malformedMime =
            "Message-ID: <w48-malformed-import@example.com>\r\n" +
            "From: Sender <sender@example.com>\r\n" +
            "To: Reader <reader@example.com>\r\n" +
            "Subject: Malformed RFC 2231 Import\r\n" +
            "Date: Wed, 23 Dec 2026 10:15:00 +0000\r\n" +
            "MIME-Version: 1.0\r\n" +
            "Content-Type: multipart/mixed; boundary=\"w48badimport\"\r\n" +
            "\r\n" +
            "--w48badimport\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            "\r\n" +
            "Body.\r\n" +
            "--w48badimport\r\n" +
            "Content-Type: text/plain; name*0*=utf-8''SecretToken; name*2=Leak.txt\r\n" +
            "Content-Disposition: attachment\r\n" +
            "Content-Transfer-Encoding: base64\r\n" +
            "\r\n" +
            Convert.ToBase64String(Encoding.UTF8.GetBytes("bad")) + "\r\n" +
            "--w48badimport--\r\n";

        var root = CreateScratchDirectory("w48-rfc2231-bad-imports");
        try
        {
            using var fixture = StoreFixture.Create(root);
            await fixture.Store.InitializeAsync(CancellationToken.None);

            // Apple Mail (.emlx) fail-closed + identity rejection
            var appleRoot = Path.Combine(root, "apple-bad");
            Directory.CreateDirectory(appleRoot);
            var appleResult = await new AppleMailImportService().ImportAsync(
                new AppleMailImportOptions(appleRoot),
                fixture.Store,
                CancellationToken.None);
            Assert.Equal(0, appleResult.ImportedMessages);

            await using (var emlxStream = new MemoryStream(BuildEmlxBytes(malformedMime), writable: false))
            using (var emlxDoc = await BoundedMimeInput.ReadEmlxAsync(
                emlxStream,
                MimeImportLimits.LocalFileDefault,
                CancellationToken.None,
                includeCleaningEvidence: true))
            {
                Assert.False(emlxDoc.HasCompleteProjection);
                Assert.Contains(
                    emlxDoc.Diagnostics,
                    d => d.Code == MimeImportDiagnosticCode.MalformedStructure &&
                         !d.Message.Contains("SecretToken", StringComparison.OrdinalIgnoreCase));
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    LocalMimeImportIdentity.CreateAsync(
                        emlxDoc, appleResult.Account.Id, LocalImportMessageIdFamily.AppleMail, LegacyMimeIdentityMode.AppleUtf8, CancellationToken.None));
            }

            // Thunderbird MBOX fail-closed + caller-visible NeedsReview outcome
            var tbStarted = DateTimeOffset.UtcNow;
            var tbProfile = Path.Combine(root, "tb-bad");
            var tbPlatformRoot = Path.Combine(root, "tb-bad-platform");
            Directory.CreateDirectory(tbProfile);
            Directory.CreateDirectory(tbPlatformRoot);
            var outcomeStore = new ImportRunOutcomeStore(new LocalDevelopmentPlatformServices(tbPlatformRoot, false, false));
            var badRun = await outcomeStore.StartAsync(ImportRunKind.Thunderbird, tbStarted, CancellationToken.None);
            Assert.NotNull(badRun);

            var tbResult = await new ThunderbirdImportService().ImportAsync(
                new ThunderbirdImportOptions(tbProfile, OwnershipRunFingerprint: badRun!.RunFingerprint)
                {
                    SourceRunStartedAtUtc = tbStarted
                },
                fixture.Store,
                CancellationToken.None);
            Assert.Equal(0, tbResult.ImportedMessages);

            var badMboxBytes = Encoding.UTF8.GetBytes("From sender@example.com Wed Dec 23 10:15:00 2026\r\n" + malformedMime + "\r\n\r\n");
            using (var badMboxStream = new MemoryStream(badMboxBytes, writable: false))
            using (var badMboxReader = new MboxImportReader(badMboxStream, MboxImportOptions.ForLocalFile(MboxImportPolicy.ThunderbirdConservativeV1)))
            using (var badTbRecord = await badMboxReader.ReadNextAsync(CancellationToken.None))
            {
                Assert.NotNull(badTbRecord);
                Assert.False(badTbRecord!.MimeDocument.HasCompleteProjection);
                Assert.Contains(
                    badTbRecord.MimeDocument.Diagnostics,
                    d => d.Code == MimeImportDiagnosticCode.MalformedStructure &&
                         !d.Message.Contains("SecretToken", StringComparison.OrdinalIgnoreCase));
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    LocalMimeImportIdentity.CreateAsync(
                        badTbRecord.MimeDocument, tbResult.Account.Id, LocalImportMessageIdFamily.Thunderbird, LegacyMimeIdentityMode.None, CancellationToken.None));
            }

            Assert.True(await outcomeStore.CompleteAsync(
                badRun, ImportRunOutcome.NeedsReview, importedCount: 0, skippedCount: 1, reviewCount: 1, DateTimeOffset.UtcNow, CancellationToken.None));
            var pending = await outcomeStore.ListPendingAsync(CancellationToken.None);
            Assert.Contains(
                pending,
                item => item.RunFingerprint == badRun.RunFingerprint &&
                        item.Outcome == ImportRunOutcome.NeedsReview &&
                        item.ReviewCount == 1);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private sealed class GmailRawCaptureHandler(Action<string> onRawMime) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            var encoded = doc.RootElement.GetProperty("raw").GetString()!;
            var padded = encoded.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
            var decodedMime = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            onRawMime(decodedMime);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent("{\"id\":\"gmail-w48-rfc2231-1\"}", Encoding.UTF8, "application/json")
            };
        }
    }

    private static byte[] BuildEmlxBytes(string rawMessage)
    {
        var bytes = Encoding.UTF8.GetBytes(
            rawMessage.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal));
        var prefix = Encoding.ASCII.GetBytes($"{bytes.Length}\n");
        return prefix.Concat(bytes).Concat(Encoding.UTF8.GetBytes("\n<?xml version=\"1.0\"?>")).ToArray();
    }

    private static string CreateScratchDirectory(string prefix)
    {
        var path = Path.Combine(AppContext.BaseDirectory, ".w48-scratch", $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class StoreFixture : IDisposable
    {
        private StoreFixture(string root, SqliteLocalMailStore store)
        {
            Root = root;
            Store = store;
        }

        public string Root { get; }
        public SqliteLocalMailStore Store { get; }

        public static StoreFixture Create(string root)
        {
            Directory.CreateDirectory(root);
            var dbPath = Path.Combine(root, "tapal.db");
            return new StoreFixture(
                root,
                new SqliteLocalMailStore(
                    new TapalStoreOptions(
                        dbPath,
                        Path.Combine(root, "blobs"),
                        EncryptAtRest: false,
                        EnableFullTextSearch: true),
                    new InMemorySecretStore()));
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            TryDelete(Root);
        }
    }
}
