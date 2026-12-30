using Foundation;
using Security;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.Platform.iOS;

/// <summary>
/// Primary com.tapal.app process only; no app-group/extension composition.
/// Dedicated non-synchronizing ThisDeviceOnly Keychain items. These source
/// settings are not executed proof of backup/rollback or native durability.
/// </summary>
public sealed class IosRuleContinuityNativeBacking : IRuleContinuityNativeBacking
{
    private static readonly SemaphoreSlim PrimaryGate = new(1, 1);
    private readonly IRuleFreshProfileCreationIssuer? trustedFreshIssuer;
    public IosRuleContinuityNativeBacking(IRuleFreshProfileCreationIssuer? trustedFreshIssuer) =>
        this.trustedFreshIssuer = trustedFreshIssuer;
    private static void RequirePrimary()
    {
        if (!OperatingSystem.IsIOS() || NSBundle.MainBundle.BundleIdentifier != "com.tapal.app")
            throw new PlatformNotSupportedException("Rules iOS continuity requires Tapal's primary application bundle.");
    }
    public async Task<RuleContinuityNativeLease> AcquireAsync(
        RuleContinuityProfileBinding expectedBinding, CancellationToken cancellationToken)
    {
        RuleContinuityNativeLeaseOwner.RequireBinding(expectedBinding); RequirePrimary();
        await PrimaryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested(); RequirePrimary();
            return new Lease(expectedBinding, trustedFreshIssuer);
        }
        catch { PrimaryGate.Release(); throw; }
    }
    private sealed class Lease : RuleContinuityNativeLeaseOwner
    {
        private int released;
        internal Lease(RuleContinuityProfileBinding binding, IRuleFreshProfileCreationIssuer? issuer) : base(binding, issuer) { }
        protected override bool ExclusionIsHeld => Volatile.Read(ref released) == 0;
        protected override void ValidateExclusion() { RequirePrimary(); if (!ExclusionIsHeld) throw new InvalidOperationException("Rules iOS ownership was released."); }
        private SecRecord Query(RuleContinuityNativeItem item) => new(SecKind.GenericPassword)
        { Service = NativeService, Account = ItemName(item), Synchronizable = false,
          Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly };
        protected override byte[]? ReadCore(RuleContinuityNativeItem item, RuleContinuityNativeCallFacts facts)
        {
            SecRecord? query = null; NSData? data = null; byte[]? copy = null;
            try
            {
                query = Query(item); data = SecKeyChain.QueryAsData(query, false, out var status);
                if (status == SecStatusCode.ItemNotFound) return null;
                if (status != SecStatusCode.Success || data is null) throw Failure("read", status);
                var length = data.Length;
                if (length == 0 || length > (nuint)MaximumItemBytes(item)) throw new InvalidDataException("Rules iOS native data exceeds its finite slot.");
                copy = data.ToArray();
                if ((nuint)copy.Length != length) throw new InvalidDataException("Rules iOS native data changed size.");
                var result = copy; copy = null; return result;
            }
            catch (Exception error) { facts.Record(error); throw; }
            finally
            {
                if (copy is not null) CryptographicOperations.ZeroMemory(copy);
                if (data is not null) facts.Cleanup(data.Dispose);
                if (query is not null) facts.Cleanup(query.Dispose);
            }
        }
        protected override bool AddCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
        {
            NSData? data = null; SecRecord? record = null;
            try
            {
                data = NSData.FromArray(candidate);
                record = Query(item); record.ValueData = data;
                record.Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly;
                var status = SecKeyChain.Add(record);
                facts.WriteState = status == SecStatusCode.Success ? RuleContinuityNativeWriteState.Accepted : RuleContinuityNativeWriteState.Refused;
                if (status == SecStatusCode.DuplicateItem) return false;
                if (status != SecStatusCode.Success) throw Failure("add", status);
                return true;
            }
            catch (Exception error) { facts.Record(error); throw; }
            finally
            { if (record is not null) facts.Cleanup(record.Dispose); if (data is not null) facts.Cleanup(data.Dispose); }
        }
        protected override void ReplaceCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
        {
            NSData? data = null; SecRecord? query = null; SecRecord? attributes = null;
            try
            {
                data = NSData.FromArray(candidate); query = Query(item);
                attributes = new SecRecord { ValueData = data, Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly, Synchronizable = false };
                var status = SecKeyChain.Update(query, attributes);
                facts.WriteState = status == SecStatusCode.Success ? RuleContinuityNativeWriteState.Accepted : RuleContinuityNativeWriteState.Refused;
                if (status != SecStatusCode.Success) throw Failure("update existing", status);
            }
            catch (Exception error) { facts.Record(error); throw; }
            finally
            { if (attributes is not null) facts.Cleanup(attributes.Dispose); if (query is not null) facts.Cleanup(query.Dispose); if (data is not null) facts.Cleanup(data.Dispose); }
        }
        protected override ValueTask ReleaseExclusionAsync(RuleContinuityNativeCallFacts facts)
        {
            if (Interlocked.Exchange(ref released, 1) == 0) facts.Cleanup(() => PrimaryGate.Release());
            return ValueTask.CompletedTask;
        }
        private static InvalidOperationException Failure(string operation, SecStatusCode status) =>
            new($"Rules iOS Keychain could not {operation} (OSStatus {(int)status}).");
    }
}
