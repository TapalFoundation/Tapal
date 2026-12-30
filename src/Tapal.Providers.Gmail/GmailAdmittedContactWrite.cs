using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.Providers.Gmail;

/// <summary>
/// A contact write admitted by the retained local-store owner. This type and
/// its issuance path are unavailable to callers of the public HTTP API.
/// </summary>
public sealed class GmailAdmittedContactWrite
{
    private readonly ProviderAccountWriterLease owner;
    private readonly ProviderAccountWriter writer;
    private readonly Func<CancellationToken, Task> revalidateCustody;
    private readonly Action markProviderWriteStarted;

    private GmailAdmittedContactWrite(
        GmailAccountSettings settings,
        Contact contact,
        ProviderAccountWriterLease owner,
        ProviderAccountWriter writer,
        Func<CancellationToken, Task> revalidateCustody,
        Action markProviderWriteStarted)
    {
        this.owner = owner;
        this.writer = writer;
        AccountId = settings.AccountId;
        AccountIncarnationId = settings.AccountIncarnationId;
        WriterGeneration = settings.WriterGeneration;
        EmailAddress = settings.EmailAddress;
        Principal = settings.GooglePrincipal;
        Contact = contact with { EmailAddresses = contact.EmailAddresses.ToArray() };
        this.revalidateCustody = revalidateCustody;
        this.markProviderWriteStarted = markProviderWriteStarted;
    }

    internal string AccountId { get; }
    internal string? AccountIncarnationId { get; }
    internal string? WriterGeneration { get; }
    internal string EmailAddress { get; }
    internal GoogleOAuthPrincipal? Principal { get; }
    public Contact Contact { get; }

    internal static GmailAdmittedContactWrite IssueFromRetainedStore(
        GmailAccountSettings settings,
        Contact contact,
        ProviderAccountWriterLease owner,
        ProviderAccountWriter writer,
        Func<CancellationToken, Task> revalidateCustody,
        Action markProviderWriteStarted) =>
        new(settings, contact, owner, writer, revalidateCustody, markProviderWriteStarted);

    public async Task RequireCurrentCustodyAsync(
        GmailAccountSettings settings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            owner.RequireRetainedOperation(writer, AccountId);
        }
        catch (InvalidOperationException)
        {
            throw new GmailContactPreDispatchHoldException();
        }
        if (!string.Equals(AccountId, settings.AccountId, StringComparison.Ordinal) ||
            !string.Equals(AccountIncarnationId, settings.AccountIncarnationId, StringComparison.Ordinal) ||
            !string.Equals(WriterGeneration, settings.WriterGeneration, StringComparison.Ordinal) ||
            !string.Equals(EmailAddress, settings.EmailAddress, StringComparison.Ordinal) ||
            Principal != settings.GooglePrincipal)
            throw new GmailContactPreDispatchHoldException();
        await revalidateCustody(cancellationToken);
    }

    public void MarkProviderWriteStarted() => markProviderWriteStarted();
}

/// <summary>
/// Provider contact writers accept only a non-constructible admission issued
/// after the local store and retained account writer have been reviewed.
/// </summary>
public interface IGmailAdmittedContactWriteClient
{
    Task<string?> UpsertAdmittedContactAsync(
        GmailAccountSettings settings,
        string accessToken,
        GmailAdmittedContactWrite admission,
        CancellationToken cancellationToken);
}
