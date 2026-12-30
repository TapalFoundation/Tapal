using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private const int DraftCreationBindingVersion = 2;

    // Request-v1 hashes remain intact for historical journals. This separate
    // v2 digest binds every field of the provider-issued creation claim.
    private static string? ComputeDraftCreationIdentitySha256(
        QueuedMailOperation operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var identity = operation.CreationIdentity;
        if (identity is null) return null;
        RequireQueueCreationIdentityShape(identity, operation.AccountId);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var utf8 = new UTF8Encoding(false, true);
        Text("Tapal.DraftPublication.CreationIdentity.v2");
        Text(identity.AccountId);
        Text(identity.AccountIncarnationId);
        Text(identity.ProviderKind.ToString());
        Text(identity.PrimaryAddress);
        Text(identity.PrincipalIssuer);
        Text(identity.PrincipalSubject);
        Text(identity.PrincipalTenantId);
        Text(identity.ImapWriterGeneration);
        Text(identity.ImapAuthorityDigest);
        cancellationToken.ThrowIfCancellationRequested();
        var digest = hash.GetHashAndReset();
        try { return Convert.ToHexStringLower(digest); }
        finally { CryptographicOperations.ZeroMemory(digest); }

        void Text(string? value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Span<byte> size = stackalloc byte[4];
            if (value is null)
            {
                BinaryPrimitives.WriteInt32BigEndian(size, -1);
                hash.AppendData(size);
                return;
            }
            var bytes = utf8.GetBytes(value);
            try
            {
                BinaryPrimitives.WriteInt32BigEndian(size, bytes.Length);
                hash.AppendData(size);
                hash.AppendData(bytes);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    private static bool DraftCreationBindingMatches(int version, string? storedSha256,
        QueuedMailOperation operation, CancellationToken cancellationToken) =>
        version == DraftCreationBindingVersion && storedSha256 is not null &&
        string.Equals(storedSha256, ComputeDraftCreationIdentitySha256(operation, cancellationToken),
            StringComparison.Ordinal);

    private static async Task<bool> IsCurrentDraftCreationIdentityAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction,
        QueuedMailOperation operation, CancellationToken cancellationToken)
    {
        try
        {
            await RequireQueueCreationIdentityForInsertAsync(connection, transaction, operation, cancellationToken);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
