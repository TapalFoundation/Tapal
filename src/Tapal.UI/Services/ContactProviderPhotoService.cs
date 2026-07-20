using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;

namespace Tapal.App.Services;

public interface IContactProviderPhotoService
{
    Task<ContactProviderPhotoResult> CacheProviderPhotoAsync(
        Contact contact,
        StoredImapSmtpAccount account,
        CancellationToken cancellationToken);

    bool IsCachedProviderPhotoUri(string? photoUri);

    Task<ContactProviderPhotoPruneResult> PruneExpiredCachedPhotosAsync(
        TimeSpan maxAge,
        CancellationToken cancellationToken);

    Task<ContactProviderPhotoPruneResult> PruneAccountCachedPhotosAsync(
        string accountId,
        CancellationToken cancellationToken);
}

public sealed record ContactProviderPhotoResult(
    bool Succeeded,
    string StatusText,
    string Detail,
    string RecoveryAction,
    string? CachedPhotoUri,
    bool CanRetry);

public sealed record ContactProviderPhotoPruneResult(
    int RemovedPhotos,
    int RemovedMetadataFiles);

public sealed class ContactProviderPhotoService : IContactProviderPhotoService
{
    private const int MaxPhotoBytes = 5 * 1024 * 1024;
    private const string CacheFolderName = "contact-photos";
    private static readonly TimeSpan DefaultPhotoCacheMaxAge = TimeSpan.FromDays(90);
    private static readonly JsonSerializerOptions CacheMetadataJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly IGmailContactPhotoClient gmailClient;
    private readonly IGraphContactPhotoClient graphClient;
    private readonly ISecretStore secretStore;
    private readonly IPlatformServices platformServices;
    private readonly IOAuthAccessTokenProvider? oauthAccessTokenProvider;

    public ContactProviderPhotoService(
        IGmailContactPhotoClient gmailClient,
        IGraphContactPhotoClient graphClient,
        ISecretStore secretStore,
        IPlatformServices platformServices,
        IOAuthAccessTokenProvider? oauthAccessTokenProvider = null)
    {
        this.gmailClient = gmailClient;
        this.graphClient = graphClient;
        this.secretStore = secretStore;
        this.platformServices = platformServices;
        this.oauthAccessTokenProvider = oauthAccessTokenProvider;
    }

    public bool IsCachedProviderPhotoUri(string? photoUri) =>
        TryNormalizePhotoPath(photoUri, out var path) &&
        IsUnderDirectory(path, CacheRoot());

    public async Task<ContactProviderPhotoResult> CacheProviderPhotoAsync(
        Contact contact,
        StoredImapSmtpAccount account,
        CancellationToken cancellationToken)
    {
        if (account.AuthenticationKind != MailAuthenticationKind.OAuth2Bearer)
        {
            return new ContactProviderPhotoResult(
                false,
                "Contact photo fetch blocked",
                $"{account.DisplayName} is not connected through native OAuth.",
                "Reconnect this account with native OAuth in Settings > Accounts, then fetch the photo again.",
                null,
                false);
        }

        string? token;
        try
        {
            token = oauthAccessTokenProvider is null
                ? await secretStore.ReadAsync(account.SecretName, cancellationToken)
                : await oauthAccessTokenProvider.GetAccessTokenAsync(
                    account.ProviderProfileId,
                    account.SecretName,
                    cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ContactProviderPhotoResult(
                false,
                "Contact photo fetch needs reconnect",
                "The saved provider session could not be refreshed.",
                "Reconnect this account in Settings > Accounts, then fetch the provider photo again.",
                null,
                false);
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return new ContactProviderPhotoResult(
                false,
                "Contact photo fetch needs reconnect",
                $"Missing OAuth token for {account.DisplayName}.",
                "Reconnect this account in Settings > Accounts, then fetch the provider photo again.",
                null,
                false);
        }

        try
        {
            await PruneExpiredCachedPhotosAsync(DefaultPhotoCacheMaxAge, cancellationToken);
            var download = account.ProviderProfileId == GmailProvider.Descriptor.Id
                ? await gmailClient.DownloadContactPhotoAsync(ToGmailSettings(account), token, contact, cancellationToken)
                : account.ProviderProfileId == GraphProvider.Descriptor.Id
                    ? await graphClient.DownloadContactPhotoAsync(ToGraphSettings(account), token, contact, cancellationToken)
                    : throw new InvalidOperationException($"{account.DisplayName} is not a native Gmail or Microsoft Graph account.");

            if (download.Bytes.Length == 0)
            {
                return new ContactProviderPhotoResult(
                    false,
                    "Contact photo unavailable",
                    "Provider returned an empty photo response.",
                    "Keep the initials avatar or refresh contacts before trying again.",
                    null,
                    true);
            }

            if (download.Bytes.Length > MaxPhotoBytes)
            {
                return new ContactProviderPhotoResult(
                    false,
                    "Contact photo too large",
                    $"Provider photo is {download.Bytes.Length.ToString("N0")} bytes; Tapal caches contact photos up to 5 MB.",
                    "Keep the initials avatar. Large provider photos are not cached locally.",
                    null,
                    false);
            }

            var cachedPath = await SavePhotoAsync(contact, account, download, cancellationToken);
            return new ContactProviderPhotoResult(
                true,
                "Contact photo cached",
                $"Cached provider photo for {contact.DisplayName} from {account.DisplayName}.",
                "The contact now uses a local cached photo. Provider address books and mail were not changed.",
                cachedPath,
                false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var recovery = ClassifyRecovery(exception.Message);
            return new ContactProviderPhotoResult(
                false,
                recovery.StatusText,
                SanitizeProviderError(exception.Message),
                recovery.RecoveryAction,
                null,
                recovery.CanRetry);
        }
    }

    public async Task<ContactProviderPhotoPruneResult> PruneExpiredCachedPhotosAsync(
        TimeSpan maxAge,
        CancellationToken cancellationToken)
    {
        var root = CacheRoot();
        if (!Directory.Exists(root))
        {
            return new ContactProviderPhotoPruneResult(0, 0);
        }

        var cutoffUtc = DateTimeOffset.UtcNow.Subtract(maxAge);
        var removedPhotos = 0;
        var removedMetadata = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var photoPath = file[..^".json".Length];
                if (!File.Exists(photoPath))
                {
                    if (TryDelete(file))
                    {
                        removedMetadata++;
                    }
                }

                continue;
            }

            var cachedAtUtc = await ReadCachedAtUtcAsync(file, cancellationToken) ??
                new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
            if (cachedAtUtc > cutoffUtc)
            {
                continue;
            }

            if (TryDelete(file))
            {
                removedPhotos++;
            }

            if (TryDelete(MetadataPath(file)))
            {
                removedMetadata++;
            }
        }

        await Task.CompletedTask;
        return new ContactProviderPhotoPruneResult(removedPhotos, removedMetadata);
    }

    public Task<ContactProviderPhotoPruneResult> PruneAccountCachedPhotosAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var removedPhotos = 0;
        var removedMetadata = 0;
        var accountDirectories = new[]
            {
                Path.Combine(CacheRoot(), AccountCacheSegment(accountId)),
                Path.Combine(CacheRoot(), SafeSegment(accountId))
            }
            .Distinct(StringComparer.Ordinal)
            .Where(Directory.Exists)
            .ToArray();
        foreach (var accountDirectory in accountDirectories)
        {
            foreach (var file in Directory.EnumerateFiles(accountDirectory, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryDelete(file))
                {
                    continue;
                }

                if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    removedMetadata++;
                }
                else
                {
                    removedPhotos++;
                }
            }

            Directory.Delete(accountDirectory, recursive: true);
        }

        return Task.FromResult(new ContactProviderPhotoPruneResult(removedPhotos, removedMetadata));
    }

    private async Task<string> SavePhotoAsync(
        Contact contact,
        StoredImapSmtpAccount account,
        ContactPhotoDownload download,
        CancellationToken cancellationToken)
    {
        var directory = Path.Combine(CacheRoot(), AccountCacheSegment(account.AccountId));
        Directory.CreateDirectory(directory);
        var stem = StableId(account.AccountId, contact.ExternalUid ?? contact.Id, contact.PrimaryEmail());
        DeleteExistingCacheVariants(directory, stem);
        var fileName = $"{stem}{ExtensionFor(download.ContentType)}";
        var path = Path.Combine(directory, fileName);
        await OwnerOnlyFileWriter.WriteAllBytesAtomicAsync(path, download.Bytes, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var metadata = new ContactProviderPhotoCacheMetadata(
            AccountId: account.AccountId,
            ProviderProfileId: account.ProviderProfileId,
            ContactId: contact.Id,
            ExternalUid: contact.ExternalUid,
            ContentType: download.ContentType,
            ByteLength: download.Bytes.Length,
            CachedAtUtc: now,
            ExpiresAtUtc: now.Add(DefaultPhotoCacheMaxAge));
        try
        {
            await MetadataStore(path).SaveAsync(
                metadata,
                AppJsonSerializer.TypeInfo<ContactProviderPhotoCacheMetadata>(CacheMetadataJsonOptions),
                cancellationToken);
        }
        catch
        {
            TryDelete(path);
            TryDelete(MetadataPath(path));
            throw;
        }

        return path;
    }

    private string CacheRoot() =>
        Path.Combine(platformServices.Paths.CacheDirectory, CacheFolderName);

    private static void DeleteExistingCacheVariants(string directory, string stem)
    {
        foreach (var existing in Directory.EnumerateFiles(directory, $"{stem}.*", SearchOption.TopDirectoryOnly))
        {
            TryDelete(existing);
        }
    }

    private static string MetadataPath(string photoPath) => $"{photoPath}.json";

    private async Task<DateTimeOffset?> ReadCachedAtUtcAsync(
        string photoPath,
        CancellationToken cancellationToken)
    {
        var metadataPath = MetadataPath(photoPath);
        if (!File.Exists(metadataPath))
        {
            return null;
        }

        try
        {
            var metadata = await MetadataStore(photoPath).LoadAsync<ContactProviderPhotoCacheMetadata>(
                AppJsonSerializer.TypeInfo<ContactProviderPhotoCacheMetadata>(CacheMetadataJsonOptions),
                IsValidCacheMetadata,
                cancellationToken);
            return metadata?.CachedAtUtc;
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException or CryptographicException)
        {
            return null;
        }
    }

    private EncryptedPrivateJsonFileStore MetadataStore(string photoPath)
    {
        var relativePath = Path.GetRelativePath(CacheRoot(), photoPath)
            .Replace('\\', '/');
        return new EncryptedPrivateJsonFileStore(
            platformServices,
            MetadataPath(photoPath),
            "tapal.contact-photo-cache-metadata.key.v1",
            $"tapal.contact-photo-cache-metadata.v1:{relativePath}");
    }

    private static bool IsValidCacheMetadata(ContactProviderPhotoCacheMetadata metadata) =>
        !string.IsNullOrWhiteSpace(metadata.AccountId) &&
        !string.IsNullOrWhiteSpace(metadata.ProviderProfileId) &&
        !string.IsNullOrWhiteSpace(metadata.ContactId) &&
        !string.IsNullOrWhiteSpace(metadata.ContentType) &&
        metadata.ByteLength is > 0 and <= MaxPhotoBytes &&
        metadata.ExpiresAtUtc >= metadata.CachedAtUtc;

    private static string AccountCacheSegment(string accountId) =>
        StableId("tapal-contact-photo-account", accountId, string.Empty);

    private static bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryNormalizePhotoPath(string? photoUri, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(photoUri))
        {
            return false;
        }

        if (Uri.TryCreate(photoUri, UriKind.Absolute, out var uri))
        {
            if (!uri.IsFile)
            {
                return false;
            }

            photoUri = uri.LocalPath;
        }

        try
        {
            path = Path.GetFullPath(photoUri);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsUnderDirectory(string path, string directory)
    {
        var normalizedPath = Path.GetFullPath(path);
        var normalizedDirectory = Path.GetFullPath(directory);
        if (!normalizedDirectory.EndsWith(Path.DirectorySeparatorChar))
        {
            normalizedDirectory += Path.DirectorySeparatorChar;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return normalizedPath.StartsWith(normalizedDirectory, comparison);
    }

    private static string ExtensionFor(string contentType) =>
        contentType.Trim().ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "image/bmp" => ".bmp",
            _ => ".jpg"
        };

    private static string SafeSegment(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(Path.GetInvalidFileNameChars().Contains(character) ? '-' : character);
        }

        return builder.Length == 0 ? "account" : builder.ToString();
    }

    private static string StableId(params string[] values)
    {
        var input = string.Join("|", values.Where(value => !string.IsNullOrWhiteSpace(value)));
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static ContactProviderPhotoRecovery ClassifyRecovery(string message)
    {
        var lower = message.ToLowerInvariant();
        if (lower.Contains("401", StringComparison.Ordinal) ||
            lower.Contains("403", StringComparison.Ordinal) ||
            lower.Contains("unauthorized", StringComparison.Ordinal) ||
            lower.Contains("consent", StringComparison.Ordinal))
        {
            return new ContactProviderPhotoRecovery(
                "Contact photo fetch needs reconnect",
                "Provider rejected the saved credential or contact-photo permission. Reconnect the account, then fetch the photo again.",
                false);
        }

        if (lower.Contains("404", StringComparison.Ordinal) ||
            lower.Contains("not found", StringComparison.Ordinal) ||
            lower.Contains("no gmail contact photo url", StringComparison.Ordinal))
        {
            return new ContactProviderPhotoRecovery(
                "Contact photo unavailable",
                "Provider did not return a contact photo for this card. Tapal will keep the initials avatar.",
                false);
        }

        if (lower.Contains("429", StringComparison.Ordinal) ||
            lower.Contains("rate limit", StringComparison.Ordinal) ||
            lower.Contains("quota", StringComparison.Ordinal) ||
            lower.Contains("throttle", StringComparison.Ordinal))
        {
            return new ContactProviderPhotoRecovery(
                "Contact photo fetch paused by provider",
                "Provider throttled contact-photo fetches. Wait for the provider retry window, then fetch again.",
                true);
        }

        return new ContactProviderPhotoRecovery(
            "Contact photo fetch failed",
            "Tapal kept the existing avatar. If this looks transient, try fetching the photo again.",
            true);
    }

    private static string SanitizeProviderError(string message)
    {
        var trimmed = message.Trim();
        return trimmed.Length <= 240 ? trimmed : trimmed[..240] + "...";
    }

    private static GmailAccountSettings ToGmailSettings(StoredImapSmtpAccount account) =>
        new(
            AccountId: account.AccountId,
            DisplayName: account.DisplayName,
            EmailAddress: account.EmailAddress,
            CredentialSecretName: account.SecretName,
            MaxMessagesPerLabel: Math.Clamp(account.MaxMessagesPerFolder, 25, 1000));

    private static GraphAccountSettings ToGraphSettings(StoredImapSmtpAccount account) =>
        new(
            AccountId: account.AccountId,
            DisplayName: account.DisplayName,
            EmailAddress: account.EmailAddress,
            CredentialSecretName: account.SecretName,
            MaxMessagesPerFolder: Math.Clamp(account.MaxMessagesPerFolder, 25, 1000),
            ContactFolderId: account.ContactFolderSelection?.IsSpecificFolder == true
                ? account.ContactFolderSelection.FolderId
                : null);
}

public sealed record ContactProviderPhotoRecovery(
    string StatusText,
    string RecoveryAction,
    bool CanRetry);

public sealed record ContactProviderPhotoCacheMetadata(
    string AccountId,
    string ProviderProfileId,
    string ContactId,
    string? ExternalUid,
    string ContentType,
    int ByteLength,
    DateTimeOffset CachedAtUtc,
    DateTimeOffset ExpiresAtUtc);

internal static class ContactProviderPhotoContactExtensions
{
    public static string PrimaryEmail(this Contact contact) =>
        contact.EmailAddresses.FirstOrDefault() ?? string.Empty;
}
