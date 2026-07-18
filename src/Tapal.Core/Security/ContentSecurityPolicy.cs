using System.Globalization;
using Tapal.Core.Domain;

namespace Tapal.Core.Security;

public enum RemoteContentDecision
{
    Allow,
    BlockRemoteNetwork,
    BlockLocalFile,
    BlockUnknownScheme
}

public enum AttachmentOpenDecision
{
    AllowWithConfirmation,
    BlockDangerousType,
    BlockOversized,
    BlockInvalidName
}

public sealed record RemoteContentPolicy(
    bool AllowRemoteNetworkContent,
    bool AllowDataUris)
{
    public static RemoteContentPolicy HighProfileDefault { get; } =
        new(AllowRemoteNetworkContent: false, AllowDataUris: false);

    public RemoteContentDecision Evaluate(Uri uri)
    {
        if (uri.IsFile)
        {
            return RemoteContentDecision.BlockLocalFile;
        }

        if (uri.Scheme is "cid" or "mailto")
        {
            return RemoteContentDecision.Allow;
        }

        if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        {
            return AllowRemoteNetworkContent
                ? RemoteContentDecision.Allow
                : RemoteContentDecision.BlockRemoteNetwork;
        }

        if (uri.Scheme == "data")
        {
            return AllowDataUris
                ? RemoteContentDecision.Allow
                : RemoteContentDecision.BlockUnknownScheme;
        }

        return RemoteContentDecision.BlockUnknownScheme;
    }
}

public sealed record AttachmentOpenPolicy(
    long MaxOpenWithoutReviewBytes,
    IReadOnlySet<string> BlockedExtensions,
    IReadOnlySet<string> BlockedContentTypes)
{
    public static AttachmentOpenPolicy HighProfileDefault { get; } =
        new(
            MaxOpenWithoutReviewBytes: 25L * 1024L * 1024L,
            BlockedExtensions: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".apk",
                ".app",
                ".appinstaller",
                ".bat",
                ".cmd",
                ".command",
                ".com",
                ".cpl",
                ".dmg",
                ".dll",
                ".docm",
                ".exe",
                ".hta",
                ".inf",
                ".ins",
                ".iso",
                ".jar",
                ".js",
                ".lnk",
                ".msi",
                ".pkg",
                ".pptm",
                ".ps1",
                ".reg",
                ".scpt",
                ".scr",
                ".sh",
                ".vb",
                ".vbs",
                ".vbe",
                ".workflow",
                ".wsf",
                ".xlam",
                ".xlsm",
                ".xll"
            },
            BlockedContentTypes: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "application/java-archive",
                "application/vnd.android.package-archive",
                "application/vnd.microsoft.portable-executable",
                "application/x-apple-diskimage",
                "application/x-csh",
                "application/x-dosexec",
                "application/x-iso9660-image",
                "application/x-java-archive",
                "application/x-ms-shortcut",
                "application/x-msdownload",
                "application/x-msdos-program",
                "application/x-msi",
                "application/x-sh",
                "text/x-shellscript"
            });

    public AttachmentOpenDecision Evaluate(AttachmentMetadata attachment)
    {
        if (attachment.SizeBytes < 0 ||
            string.IsNullOrWhiteSpace(attachment.FileName) ||
            !string.Equals(attachment.FileName, attachment.FileName.Trim(), StringComparison.Ordinal) ||
            attachment.FileName.EndsWith(".", StringComparison.Ordinal) ||
            attachment.FileName.Any(character =>
                char.IsControl(character) ||
                CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.Format) ||
            attachment.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            attachment.FileName != Path.GetFileName(attachment.FileName))
        {
            return AttachmentOpenDecision.BlockInvalidName;
        }

        if (attachment.SizeBytes > MaxOpenWithoutReviewBytes)
        {
            return AttachmentOpenDecision.BlockOversized;
        }

        var extension = Path.GetExtension(attachment.FileName);
        var contentType = (attachment.ContentType ?? string.Empty)
            .Split(';', 2, StringSplitOptions.TrimEntries)[0];
        return BlockedExtensions.Contains(extension) || BlockedContentTypes.Contains(contentType)
            ? AttachmentOpenDecision.BlockDangerousType
            : AttachmentOpenDecision.AllowWithConfirmation;
    }
}
