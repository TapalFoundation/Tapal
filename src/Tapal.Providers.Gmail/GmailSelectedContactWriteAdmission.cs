using Tapal.Data.Store;

namespace Tapal.Providers.Gmail;

/// <summary>
/// The current encrypted account selection must issue this under its writer.
/// External callers cannot construct or alter the selected connection.
/// </summary>
public sealed class GmailSelectedContactWriteAdmission
{
    private readonly Func<CancellationToken, Task> requireSameCurrent;

    internal GmailSelectedContactWriteAdmission(
        IGmailSelectedContactWriteIssuer issuer,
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

    internal IGmailSelectedContactWriteIssuer Issuer { get; }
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
            throw new GmailContactPreDispatchHoldException();
        }
    }
}

/// <summary>Issues a contact-write selection from authoritative current account configuration.</summary>
public interface IGmailSelectedContactWriteIssuer
{
    Task<GmailSelectedContactWriteAdmission> IssueSelectedGmailContactWriteAdmissionAsync(
        GmailAccountSettings reviewed,
        ProviderAccountWriterLease owner,
        CancellationToken cancellationToken);
}
