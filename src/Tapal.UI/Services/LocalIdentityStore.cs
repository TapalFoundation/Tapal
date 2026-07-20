using System.Text.Json;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record LocalIdentityProfile(
    string AccountId,
    IReadOnlyList<MailIdentity> Identities);

public sealed class LocalIdentityStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly EncryptedPrivateJsonFileStore fileStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public LocalIdentityStore(IPlatformServices platformServices)
    {
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            Path.Combine(platformServices.Paths.ConfigDirectory, "local-identities.json"),
            "tapal.local-identities.key.v1",
            "Tapal.LocalIdentities.v1");
    }

    public async Task<IReadOnlyList<LocalIdentityProfile>> ListAsync(CancellationToken cancellationToken)
    {
        return await fileStore.LoadAsync<LocalIdentityProfile[]>(
                   AppJsonSerializer.TypeInfo<LocalIdentityProfile[]>(JsonOptions),
                   profiles => profiles.All(profile =>
                       !string.IsNullOrWhiteSpace(profile.AccountId) && profile.Identities is not null),
                   cancellationToken) ?? [];
    }

    public async Task SaveAsync(LocalIdentityProfile profile, CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var profiles = (await ListAsync(cancellationToken)).ToList();
            var index = profiles.FindIndex(item => item.AccountId == profile.AccountId);
            if (index >= 0)
            {
                profiles[index] = profile;
            }
            else
            {
                profiles.Add(profile);
            }

            await fileStore.SaveAsync(
                profiles.OrderBy(item => item.AccountId).ToArray(),
                AppJsonSerializer.TypeInfo<LocalIdentityProfile[]>(JsonOptions),
                cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }
}
