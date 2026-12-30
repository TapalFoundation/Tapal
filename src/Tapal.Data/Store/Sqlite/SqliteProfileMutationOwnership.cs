using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private readonly object profileMutationBindingGate = new();
    private IProfileMutationParticipant? profileMutationParticipant;

    // Configuration occurs eagerly, before any physical store/provider/blob
    // operation. Constructor bodies only retain options and memory owners.
    public void BindProfileMutationDomain(ProfileMutationDomain actualDomain)
    {
        ArgumentNullException.ThrowIfNull(actualDomain);
        lock (profileMutationBindingGate)
        {
            if (profileMutationParticipant is not null || initializedBacking)
                throw new InvalidOperationException("The mail profile ownership is already configured or started.");
            var participant = actualDomain.BindParticipant(this, ProfileMutationFamily.MailDatabase);
            ProfileMutationDomain.RequireConfiguredParticipant(participant, this);
            AccountWriter.BindProfileMutationParticipant(actualDomain.BindParticipant(AccountWriter, ProfileMutationFamily.AccountConfiguration));
            blobStore.BindProfileMutationParticipant(actualDomain.BindParticipant(blobStore, ProfileMutationFamily.Blob));
            profileMutationParticipant = participant;
        }
    }

    public ProfileMutationReadLease RetainProfileCaptureRead(ProfileMutationDomain actualDomain,
        IProfileMutationPause actualPause)
    {
        IProfileMutationParticipant participant;
        lock (profileMutationBindingGate)
            participant = profileMutationParticipant ?? throw new InvalidOperationException("The mail profile is not configured for capture.");
        return actualDomain.RetainCaptureRead(actualPause, participant, this);
    }

    private IProfileMutationParticipant? ProfileMutationParticipant
    { get { lock (profileMutationBindingGate) return profileMutationParticipant; } }
}
