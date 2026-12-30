using Tapal.Data.Store;

namespace Tapal.Providers.Gmail;

/// <summary>Checks the selected Gmail connection under an already-owned account writer.</summary>
public interface IGmailSelectedReplayAdmission
{
    Task RequireSelectedCurrentAsync(
        GmailAccountSettings settings,
        ProviderAccountWriterLease owner,
        CancellationToken cancellationToken);
}
