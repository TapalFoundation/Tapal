using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

internal sealed class WindowsRegistrySetupConflictException : InvalidOperationException
{
    internal WindowsRegistrySetupConflictException()
        : base("Helper access state already exists. Review its current state before continuing setup.") { }
}

internal sealed class WindowsRegistrySetupIndeterminateException : InvalidOperationException
{
    internal WindowsRegistrySetupIndeterminateException()
        : base("Helper access setup was not confirmed and may have left protected state. Review it before continuing.") { }
}

public sealed partial class WindowsCredentialManagerSecretStore
{
    // Explicit setup only. This internal candidate has no production callers until
    // namespace durability, native compatibility and coordinated UI are accepted.
    [SupportedOSPlatform("windows")]
    internal static Task<NativeSecretRegistryRecoveryObservation> ProvisionRegistryAsync(CancellationToken cancellationToken) =>
        WindowsRegistryOwnershipDomain.ProvisionAsync(cancellationToken);

    private sealed partial class WindowsRegistryOwnershipDomain
    {
        internal static async Task<NativeSecretRegistryRecoveryObservation> ProvisionAsync(CancellationToken cancellationToken)
        {
            var domain = new WindowsRegistryOwnershipDomain();
            FileStream? stream = null;
            var creationAdmitted = false;
            try
            {
                if (!OperatingSystem.IsWindows()) throw Unavailable();
                cancellationToken.ThrowIfCancellationRequested();
                // Every profile/OS ancestor must already exist. Only our three fixed
                // private names below can be created by this explicit operation.
                domain.AcquireAncestry(cancellationToken, writableLocalAppData: true);
                var descriptor = domain.CreatePrivateDescriptor();
                domain.ValidateCore();
                cancellationToken.ThrowIfCancellationRequested();
                creationAdmitted = true;

                // After the first admitted create, settle without cancellation. Even
                // a failed native response can leave state; never roll it back by unlink.
                var privateRoot = domain.CreateOrInspectWinner(domain.nodes[^1].Handle,
                    PrivateDirectory, directory: true, descriptor);
                domain.AddNode(privateRoot, directory: true, privateNode: true);
                var parent = domain.nodes[^1].Handle;
                var started = Stopwatch.GetTimestamp();
                while (true)
                {
                    domain.ValidateCore();
                    try
                    {
                        var gate = domain.CreateOrInspectWinner(parent, LockName, directory: false, descriptor);
                        domain.AddNode(gate, directory: false, privateNode: true);
                        break;
                    }
                    catch (ContendedException)
                    {
                        if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(30)) throw Unavailable();
                        await Task.Delay(25, CancellationToken.None).ConfigureAwait(false);
                    }
                }

                domain.ValidateCore();
                var state = OpenRelativeChild(parent, StateName, directory: false, exclusive: true,
                    writable: true, creationDescriptor: descriptor);
                // No automatic reset of an existing or racing winner, even if empty.
                if (state is null) throw new WindowsRegistrySetupConflictException();
                domain.AddNode(state, directory: false, privateNode: true);
                stream = new FileStream(state, FileAccess.ReadWrite, 1, isAsync: false);
                if (stream.Length != 0) throw Unavailable();

                // State remains empty and inadmissible until the entire candidate
                // namespace barrier succeeds. Never write Clean before this point.
                domain.FlushNamespaceCandidate();
                if (stream.Length != 0) throw Unavailable();
                var fresh = NativeSecretRegistryRecord.CreateFreshBinding();
                var bytes = fresh.Encode();
                domain.ValidateCore();
                stream.Position = 0;
                await stream.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
                await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
                domain.ValidateCore();
                if (stream.Length != NativeSecretRegistryRecord.Length) throw Unavailable();
                var actual = new byte[NativeSecretRegistryRecord.Length];
                stream.Position = 0;
                await stream.ReadExactlyAsync(actual, CancellationToken.None).ConfigureAwait(false);
                if (stream.Length != NativeSecretRegistryRecord.Length ||
                    NativeSecretRegistryRecord.Decode(actual) != fresh) throw Unavailable();
                return new NativeSecretRegistryRecoveryObservation(actual, domain.CaptureAuthorityFingerprint());
            }
            catch (WindowsRegistrySetupConflictException) { throw; }
            catch (OperationCanceledException) when (!creationAdmitted && cancellationToken.IsCancellationRequested) { throw; }
            catch
            {
                if (creationAdmitted) throw new WindowsRegistrySetupIndeterminateException();
                throw Unavailable();
            }
            finally
            {
                try
                {
                    try { if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false); }
                    finally { await domain.DisposeAsync().ConfigureAwait(false); }
                }
                catch
                {
                    if (creationAdmitted) throw new WindowsRegistrySetupIndeterminateException();
                    throw Unavailable();
                }
            }
        }

        private SafeFileHandle CreateOrInspectWinner(SafeFileHandle parent, string name,
            bool directory, byte[] descriptor) =>
            OpenRelativeChild(parent, name, directory, exclusive: !directory, writable: true,
                creationDescriptor: descriptor)
            ?? OpenChild(parent, name, directory, exclusive: !directory, writable: true);

        private byte[] CreatePrivateDescriptor()
        {
            var owner = new SecurityIdentifier(userSid);
            var acl = new RawAcl(2, 1);
            // Explicit current-user access only, protected from inherited grants at
            // creation. Every result is inspected; existing ACLs are never changed.
            acl.InsertAce(0, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed,
                0x001f01ff, owner, isCallback: false, opaque: null));
            var descriptor = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent |
                ControlFlags.DiscretionaryAclProtected | ControlFlags.SelfRelative, owner, owner, null, acl);
            WindowsRegistrySecurityPolicy.Validate(descriptor, userSid, privateNode: true);
            var bytes = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(bytes, 0);
            return bytes;
        }

        // Concrete strict NTFS candidate, not a pluggable success/no-op hook. It is
        // deliberately unselected until this retained-directory access/flush shape
        // is accepted on supported Windows under the stated persistence model.
        // Required order: state, gate, private directory, then LocalAppData entry.
        // The Windows reset adapter also calls this to handle interrupted setup.
        private void FlushNamespaceCandidate()
        {
            lock (lifetime)
            {
                if (disposed || nodes.Count < 5 || nodes[^1].Directory || nodes[^2].Directory ||
                    !nodes[^3].Directory || !nodes[^3].Private || !nodes[^4].Directory || nodes[^4].Private)
                    throw Unavailable();
                for (var index = nodes.Count - 1; index >= nodes.Count - 4; index--)
                {
                    ValidateCore();
                    // Documented synchronous full flush: data AND metadata AND
                    // underlying storage cache, not DATA_ONLY/NO_SYNC variants.
                    // Do not treat a nonzero return as success based on IOSB contents.
                    var status = NtFlushBuffersFileEx(nodes[index].Handle, 0, IntPtr.Zero, 0, out _);
                    if (status != 0) throw Unavailable();
                    ValidateCore();
                }
            }
        }

        [DllImport("ntdll.dll")]
        private static extern int NtFlushBuffersFileEx(SafeFileHandle handle, uint flags,
            IntPtr parameters, uint parametersSize, out IoStatusBlock ioStatus);
    }
}
