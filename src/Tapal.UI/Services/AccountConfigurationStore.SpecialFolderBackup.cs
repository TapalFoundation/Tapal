using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed partial class AccountConfigurationStore
{
    // Export holds the original account writer and the configuration process
    // lock while reading the exact SQL lifetime. A bare account ID never binds
    // another row's preference into a portable backup.
    internal Task<(StoredImapSmtpAccount Account, MailSpecialFolderViewPolicy Policy)>
        ReadSpecialFolderBackupChoiceAsync(string accountId, CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunAsync(this,
            () => ReadSpecialFolderBackupChoiceCoreAsync(accountId, token), token);

    private async Task<(StoredImapSmtpAccount Account, MailSpecialFolderViewPolicy Policy)>
        ReadSpecialFolderBackupChoiceCoreAsync(string accountId, CancellationToken token)
    {
        if (writerStore is not IAccountSpecialFolderPolicyStore policies)
            throw new InvalidOperationException("Account policy storage is unavailable for an exact backup.");
        await using var owner = await Writer.AcquireAsync(accountId, token);
        await mutationGate.WaitAsync(token);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(token);
            try
            {
                var document = await ReadDocumentUnlockedAsync(token);
                var matches = document.Accounts.Where(value => value.AccountId == accountId).Take(2).ToArray();
                if (matches.Length != 1)
                    throw new InvalidOperationException("The account changed during policy backup.");
                var account = matches[0];
                var snapshot = await policies.ReadAccountSpecialFolderPolicyAsync(accountId, token);
                var initial = account.InitialSpecialFolderChoice ?? account.SpecialFolderBaseline ??
                    MailSpecialFolderViewPolicy.ExistingInstall;
                if (snapshot is null) return (account, initial);
                var provider = account.ProviderProfileId switch
                {
                    "gmail" => MailProviderKind.Gmail,
                    "microsoft-graph" => MailProviderKind.MicrosoftGraph,
                    _ => MailProviderKind.ImapSmtp
                };
                if (snapshot.ProviderKind != provider ||
                    snapshot.AccountIncarnationId != account.AccountIncarnationId ||
                    snapshot.NewInstallBaseline !=
                        (account.SpecialFolderBaseline == MailSpecialFolderViewPolicy.NewInstall))
                    throw new InvalidOperationException(
                        "The account policy belongs to another or unverified local account lifetime.");
                return (account, snapshot.Policy);
            }
            catch (Exception error)
            { processLock.RecordBodyFailure(error); throw; }
        }
        finally { mutationGate.Release(); }
    }
}
