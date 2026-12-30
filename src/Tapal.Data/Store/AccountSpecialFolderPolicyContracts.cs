using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store;

// The SQL transaction can commit and read back before a retained connection or
// lease fails during cleanup. The caller retains this known lower fact even
// when the full returned Task faults; a missing fact remains unknown.
public sealed class AccountSpecialFolderPolicyWriteObservation
{
    public AccountSpecialFolderPolicySnapshot? KnownCommittedSnapshot { get; internal set; }
}

public interface IAccountSpecialFolderPolicyStore
{
    Task<IReadOnlyList<AccountSpecialFolderPolicySnapshot>> ListAccountSpecialFolderPoliciesAsync(
        CancellationToken cancellationToken);

    // Null means the account row is absent. An unreadable/partial policy faults.
    Task<AccountSpecialFolderPolicySnapshot?> ReadAccountSpecialFolderPolicyAsync(
        string accountId, CancellationToken cancellationToken);

    // A false result means the captured account lifetime or policy revision
    // changed before publication. The caller must reread and review.
    Task<AccountSpecialFolderPolicySnapshot?> TrySaveAccountSpecialFolderPolicyAsync(
        AccountSpecialFolderPolicySnapshot expected,
        MailSpecialFolderViewPolicy proposed,
        AccountSpecialFolderPolicyWriteObservation observation,
        CancellationToken cancellationToken);
}
