using System.IO.Compression;
using Tapal.Core.Domain;
using Tapal.Core.Security;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class HighProfileSecurityTests
{
    [Fact]
    public void Production_desktop_services_never_use_file_secret_store()
    {
        var platform = new DesktopPlatformServices();

        Assert.IsNotType<FileDevelopmentSecretStore>(platform.SecretStore);
        Assert.IsNotType<InMemorySecretStore>(platform.SecretStore);
    }

    [Fact]
    public async Task Encrypted_store_fails_closed_without_secret_store()
    {
        var root = Directory.CreateTempSubdirectory("tapal-secure-store-").FullName;
        try
        {
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    DatabasePath: Path.Combine(root, "tapal.db"),
                    BlobRoot: Path.Combine(root, "blobs"),
                    EncryptAtRest: true,
                    EnableFullTextSearch: true));

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.InitializeAsync(CancellationToken.None));

            Assert.Contains("Encrypted Tapal store requires", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Development_file_secret_store_is_atomic_and_owner_only()
    {
        var root = Directory.CreateTempSubdirectory("tapal-development-secrets-").FullName;
        try
        {
            var store = new FileDevelopmentSecretStore(root);
            await store.SaveAsync("private-key", "first-secret", CancellationToken.None);
            await store.SaveAsync("private-key", "replacement-secret", CancellationToken.None);

            var path = Assert.Single(Directory.GetFiles(root, "*.secret"));
            Assert.Equal("replacement-secret", await store.ReadAsync("private-key", CancellationToken.None));
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(path));
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(root));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("https://tracker.example/pixel.gif", RemoteContentDecision.BlockRemoteNetwork)]
    [InlineData("http://tracker.example/pixel.gif", RemoteContentDecision.BlockRemoteNetwork)]
    [InlineData("file:///Users/jp/private.txt", RemoteContentDecision.BlockLocalFile)]
    [InlineData("cid:logo@example", RemoteContentDecision.Allow)]
    [InlineData("data:image/png;base64,AAAA", RemoteContentDecision.BlockUnknownScheme)]
    public void High_profile_remote_content_policy_blocks_tracking_and_local_files(
        string uri,
        RemoteContentDecision expected)
    {
        Assert.Equal(expected, RemoteContentPolicy.HighProfileDefault.Evaluate(new Uri(uri)));
    }

    [Theory]
    [InlineData("invoice.pdf", 1024, AttachmentOpenDecision.AllowWithConfirmation)]
    [InlineData("payload.dmg", 1024, AttachmentOpenDecision.BlockDangerousType)]
    [InlineData("script.sh", 1024, AttachmentOpenDecision.BlockDangerousType)]
    [InlineData("../secret.pdf", 1024, AttachmentOpenDecision.BlockInvalidName)]
    [InlineData("archive.zip", 31457280, AttachmentOpenDecision.BlockOversized)]
    public void High_profile_attachment_policy_blocks_dangerous_or_oversized_files(
        string fileName,
        long sizeBytes,
        AttachmentOpenDecision expected)
    {
        var attachment = new AttachmentMetadata(
            Id: "att-1",
            FileName: fileName,
            ContentType: "application/octet-stream",
            SizeBytes: sizeBytes,
            ContentHash: "hash",
            StorageKey: "attachments/att-1");

        Assert.Equal(expected, AttachmentOpenPolicy.HighProfileDefault.Evaluate(attachment));
    }

    [Theory]
    [InlineData("invoice.pdf", "application/pdf", 1024, AttachmentOpenDecision.AllowWithConfirmation)]
    [InlineData("invoice.pdf", "application/x-msdownload", 1024, AttachmentOpenDecision.BlockDangerousType)]
    [InlineData("quarterly.docm", "application/vnd.ms-word.document.macroEnabled.12", 1024, AttachmentOpenDecision.BlockDangerousType)]
    [InlineData("shortcut.lnk", "application/octet-stream", 1024, AttachmentOpenDecision.BlockDangerousType)]
    [InlineData("invoice.pdf ", "application/pdf", 1024, AttachmentOpenDecision.BlockInvalidName)]
    [InlineData("invoice.pdf.", "application/pdf", 1024, AttachmentOpenDecision.BlockInvalidName)]
    [InlineData("invoice\u202Efdp.exe", "application/pdf", 1024, AttachmentOpenDecision.BlockInvalidName)]
    [InlineData("invoice.pdf", "application/pdf", -1, AttachmentOpenDecision.BlockInvalidName)]
    public void High_profile_attachment_policy_blocks_disguised_or_invalid_metadata(
        string fileName,
        string contentType,
        long sizeBytes,
        AttachmentOpenDecision expected)
    {
        var attachment = new AttachmentMetadata(
            Id: "att-metadata",
            FileName: fileName,
            ContentType: contentType,
            SizeBytes: sizeBytes,
            ContentHash: "hash",
            StorageKey: "attachments/att-metadata");

        Assert.Equal(expected, AttachmentOpenPolicy.HighProfileDefault.Evaluate(attachment));
    }

    [Theory]
    [InlineData("4D5A9000", AttachmentContentSafetyDecision.BlockExecutableContent)]
    [InlineData("7F454C46", AttachmentContentSafetyDecision.BlockExecutableContent)]
    [InlineData("FEEDFACF", AttachmentContentSafetyDecision.BlockExecutableContent)]
    [InlineData("4C00000001140200", AttachmentContentSafetyDecision.BlockExecutableContent)]
    [InlineData("23212F62696E2F7368", AttachmentContentSafetyDecision.BlockExecutableContent)]
    [InlineData("EFBBBF23212F62696E2F7368", AttachmentContentSafetyDecision.BlockExecutableContent)]
    [InlineData("D0CF11E0A1B11AE1", AttachmentContentSafetyDecision.BlockActiveDocumentContent)]
    public void Attachment_content_inspector_blocks_executable_script_and_active_document_signatures(
        string contentHex,
        AttachmentContentSafetyDecision expected)
    {
        var result = AttachmentContentSafetyInspector.Inspect(Convert.FromHexString(contentHex));

        Assert.Equal(expected, result.Decision);
        Assert.False(result.IsAllowed);
        Assert.NotEmpty(result.Detail);
    }

    [Fact]
    public void Attachment_content_inspector_allows_safe_content_and_rejects_hostile_archives()
    {
        Assert.True(AttachmentContentSafetyInspector.Inspect("%PDF-1.7\nSafe test"u8.ToArray()).IsAllowed);
        Assert.True(AttachmentContentSafetyInspector.Inspect(
            CreateArchive(("notes/readme.txt", "safe archive"u8.ToArray()))).IsAllowed);

        Assert.Equal(
            AttachmentContentSafetyDecision.BlockExecutableContent,
            AttachmentContentSafetyInspector.Inspect(
                CreateArchive(("payload/installer.exe", [0x4D, 0x5A]))).Decision);
        Assert.Equal(
            AttachmentContentSafetyDecision.BlockActiveDocumentContent,
            AttachmentContentSafetyInspector.Inspect(
                CreateArchive(("word/vbaProject.bin", [1, 2, 3]))).Decision);
        Assert.Equal(
            AttachmentContentSafetyDecision.BlockSuspiciousArchive,
            AttachmentContentSafetyInspector.Inspect(
                CreateArchive(("../outside.txt", "unsafe path"u8.ToArray()))).Decision);
        Assert.Equal(
            AttachmentContentSafetyDecision.BlockSuspiciousArchive,
            AttachmentContentSafetyInspector.Inspect([0x50, 0x4B, 0x03, 0x04, 0x00]).Decision);
    }

    [Fact]
    public void Attachment_content_inspector_recurses_into_nested_archives_and_disguised_entries()
    {
        var safeNested = CreateArchive(("nested.zip", CreateArchive(("notes/readme.txt", "safe"u8.ToArray()))));
        var nestedExecutable = CreateArchive((
            "nested.zip",
            CreateArchive(("payload/readme.txt", [0x4D, 0x5A, 0x90, 0x00]))));
        var tooDeep = CreateArchive((
            "one.zip",
            CreateArchive((
                "two.zip",
                CreateArchive((
                    "three.zip",
                    CreateArchive(("notes/readme.txt", "safe"u8.ToArray()))))))));

        Assert.True(AttachmentContentSafetyInspector.Inspect(safeNested).IsAllowed);
        Assert.Equal(
            AttachmentContentSafetyDecision.BlockExecutableContent,
            AttachmentContentSafetyInspector.Inspect(nestedExecutable).Decision);
        Assert.Equal(
            AttachmentContentSafetyDecision.BlockSuspiciousArchive,
            AttachmentContentSafetyInspector.Inspect(tooDeep).Decision);
    }

    [Fact]
    public void Attachment_content_inspector_blocks_encrypted_and_extreme_expansion_archives()
    {
        var encrypted = MarkArchiveEncrypted(CreateArchive(("private.txt", "hidden"u8.ToArray())));
        var nestedEncrypted = CreateArchive(("nested.zip", encrypted));
        var expansionBomb = CreateArchive(("zeros.bin", new byte[2 * 1024 * 1024]));

        Assert.Equal(
            AttachmentContentSafetyDecision.BlockEncryptedArchive,
            AttachmentContentSafetyInspector.Inspect(encrypted).Decision);
        Assert.Equal(
            AttachmentContentSafetyDecision.BlockEncryptedArchive,
            AttachmentContentSafetyInspector.Inspect(nestedEncrypted).Decision);
        Assert.Equal(
            AttachmentContentSafetyDecision.BlockSuspiciousArchive,
            AttachmentContentSafetyInspector.Inspect(expansionBomb).Decision);
    }

    private static byte[] CreateArchive(params (string Name, byte[] Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var entryStream = entry.Open();
                entryStream.Write(content);
            }
        }

        return stream.ToArray();
    }

    private static byte[] MarkArchiveEncrypted(byte[] archive)
    {
        var localHeader = FindSignature(archive, [0x50, 0x4B, 0x03, 0x04]);
        var centralHeader = FindSignature(archive, [0x50, 0x4B, 0x01, 0x02]);
        Assert.True(localHeader >= 0);
        Assert.True(centralHeader >= 0);
        archive[localHeader + 6] |= 0x01;
        archive[centralHeader + 8] |= 0x01;
        return archive;
    }

    private static int FindSignature(byte[] source, byte[] signature)
    {
        for (var index = 0; index <= source.Length - signature.Length; index++)
        {
            if (source.AsSpan(index, signature.Length).SequenceEqual(signature))
            {
                return index;
            }
        }

        return -1;
    }
}
