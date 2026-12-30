using Tapal.Data.Store;

namespace Tapal.Providers.ImapSmtp.Configuration;

public interface IImapAccountWriterAdmission
{
    ProviderAccountWriter Writer { get; }
    Task AdmitAsync(ImapSmtpAccountSettings settings, ProviderAccountWriterLease owner, CancellationToken cancellationToken);
}
