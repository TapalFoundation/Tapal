using Tapal.Data.Store;

namespace Tapal.Providers.Gmail;

/// <summary>The selected encrypted account and its retained store writer authorize one PIM read.</summary>
public sealed class GmailSelectedPimSyncAdmission
{
    private readonly Func<CancellationToken, Task> requireSameCurrent;

    internal GmailSelectedPimSyncAdmission(
        IGmailSelectedPimSyncIssuer issuer,
        GmailAccountSettings settings,
        ProviderAccountWriterLease owner,
        ProviderAccountWriter writer,
        Func<CancellationToken, Task> requireSameCurrent)
    {
        Issuer = issuer;
        Settings = settings;
        Owner = owner;
        Writer = writer;
        this.requireSameCurrent = requireSameCurrent;
    }

    internal IGmailSelectedPimSyncIssuer Issuer { get; }
    internal GmailAccountSettings Settings { get; }
    internal ProviderAccountWriterLease Owner { get; }
    internal ProviderAccountWriter Writer { get; }

    internal async Task RequireSameCurrentAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            Owner.RequireRetainedOperation(Writer, Settings.AccountId);
            await requireSameCurrent(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw new GmailPimSelectionHoldException();
        }
    }
}

public interface IGmailSelectedPimSyncIssuer
{
    Task<GmailSelectedPimSyncAdmission> IssueSelectedGmailPimSyncAdmissionAsync(
        string accountId,
        ProviderAccountWriterLease owner,
        CancellationToken cancellationToken);
}

public sealed class GmailPimSelectionHoldException : InvalidOperationException
{
    public GmailPimSelectionHoldException()
        : base("The selected Gmail account, credential, or writer generation changed. Review the account before another Calendar and People sync.") { }
}
