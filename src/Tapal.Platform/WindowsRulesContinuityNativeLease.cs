using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

internal sealed class WindowsRulesContinuityNativeLease : RuleContinuityNativeLeaseOwner
{
    private const uint Generic = 1, LocalMachine = 2;
    private const int Missing = 1168;
    private static readonly UnicodeEncoding StrictUnicode = new(false, false, true);
    private readonly RulesContinuityDesktopExclusion exclusion;
    private string userSid = string.Empty;
    private readonly PlatformPhysicalResourceCustody nativeResources = new();
    internal WindowsRulesContinuityNativeLease(RuleContinuityProfileBinding binding,
        IRuleFreshProfileCreationIssuer? issuer, RulesContinuityDesktopExclusion exclusion) : base(binding, issuer)
    { this.exclusion = exclusion; }

    internal void InitializeNative() => userSid = ReadActualUserSid(allowMissing: false)!;
    protected override bool ExclusionIsHeld => exclusion.IsHeld;
    protected override void ValidateExclusion()
    {
        exclusion.Validate();
        if (ReadActualUserSid(allowMissing: true) != userSid) throw new InvalidOperationException("Rules Windows user identity changed.");
    }
    private string? ReadActualUserSid(bool allowMissing)
    {
        WindowsIdentity? identity = null;
        var identitySlot = nativeResources.Reserve();
        identitySlot.AdoptCleanup(() =>
        {
            if (identity is not null)
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                identity.Dispose(); identity = null;
            }
        });
        string? sid = null;
        Exception? first = null;
        try
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            identity = WindowsIdentity.GetCurrent();
            sid = identity.User?.Value;
            if (!allowMissing && sid is null) throw new InvalidOperationException("Rules Windows user identity is unavailable.");
        }
        catch (Exception error) { first = error; RecordNativeAcquisitionFailure(error); }
        try { identitySlot.DisposeSynchronous(); }
        catch (Exception cleanup) { RecordNativeRetirementFailure(cleanup); first ??= cleanup; }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        return sid;
    }
    private string Target(RuleContinuityNativeItem item) => NativeService + "/" + ItemName(item);
    protected override byte[]? ReadCore(RuleContinuityNativeItem item, RuleContinuityNativeCallFacts facts)
    {
        var native = IntPtr.Zero; byte[]? wire = null; byte[]? decoded = null;
        var nativeSlot = facts.ReserveHelper();
        nativeSlot.AdoptCleanup(() => { if (native != IntPtr.Zero) { CredFree(native); native = IntPtr.Zero; } });
        var wireSlot = facts.ReserveHelper();
        wireSlot.AdoptCleanup(() => { if (wire is not null) { CryptographicOperations.ZeroMemory(wire); wire = null; } });
        var decodedSlot = facts.ReserveHelper();
        decodedSlot.AdoptCleanup(() => { if (decoded is not null) { CryptographicOperations.ZeroMemory(decoded); decoded = null; } });
        try
        {
            if (!CredRead(Target(item), Generic, 0, out native))
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == Missing) return null;
                throw Failure("read", error);
            }
            if (native == IntPtr.Zero) throw new InvalidDataException("Rules credential read returned no native item.");
            var value = Marshal.PtrToStructure<Credential>(native);
            var maximum = item == RuleContinuityNativeItem.MarkerKey ? MarkerKeyBytes : RuleContinuityAnchorCodec.MaximumUtf16BlobBytes;
            if (value.Type != Generic || value.Persist != LocalMachine || value.UserName != userSid ||
                !string.Equals(value.TargetName, Target(item), StringComparison.OrdinalIgnoreCase) ||
                value.BlobSize == 0 || value.BlobSize > maximum ||
                item == RuleContinuityNativeItem.Anchor && value.BlobSize % 2 != 0 || value.Blob == IntPtr.Zero)
                throw new InvalidDataException("Rules credential has foreign metadata or an unsupported finite blob.");
            wire = new byte[checked((int)value.BlobSize)]; Marshal.Copy(value.Blob, wire, 0, wire.Length);
            if (item == RuleContinuityNativeItem.MarkerKey)
            {
                if (wire.Length != MarkerKeyBytes) throw new InvalidDataException("Rules credential key has invalid size.");
                facts.RetireHelper(nativeSlot);
                if (facts.FirstFailure is { } keyFailure) throw keyFailure;
                var key = wire; wire = null; return key;
            }
            var text = StrictUnicode.GetString(wire);
            if (item == RuleContinuityNativeItem.Anchor)
            {
                if (text.Any(c => c is < ' ' or > '~')) throw new InvalidDataException("Rules credential anchor is not canonical ASCII.");
                decoded = Encoding.ASCII.GetBytes(text);
                facts.RetireHelper(wireSlot); facts.RetireHelper(nativeSlot);
                if (facts.FirstFailure is { } anchorFailure) throw anchorFailure;
                var result = decoded; decoded = null; return result;
            }
            throw new InvalidDataException("Unknown Rules credential slot.");
        }
        catch (Exception error) { facts.Record(error); throw; }
        finally
        {
            facts.RetireHelper(decodedSlot);
            facts.RetireHelper(wireSlot);
            facts.RetireHelper(nativeSlot);
        }
    }
    protected override bool AddCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
    {
        // CredWrite has no add-if-absent/CAS primitive. The coordinator already
        // performed the existing-only read under the same fixed exclusion lease.
        // This protects cooperating Tapal writers only; no claim about raw writers.
        Write(item, candidate, facts); return true;
    }
    protected override void ReplaceCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts) =>
        Write(item, candidate, facts);
    private void Write(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
    {
        byte[]? wire = null;
        var blob = IntPtr.Zero;
        var wireSlot = facts.ReserveHelper();
        wireSlot.AdoptCleanup(() => { if (wire is not null) CryptographicOperations.ZeroMemory(wire); });
        var blobSlot = facts.ReserveHelper();
        blobSlot.AdoptCleanup(() =>
        {
            if (blob == IntPtr.Zero) return;
            // These are one dependent native buffer retirement: a failed zero
            // keeps the exact allocation held, rather than losing its pointer.
            wireSlot.DisposeSynchronous(); // one cached actual zero before native wipe
            if (wire is not null) Marshal.Copy(wire, 0, blob, wire.Length);
            Marshal.FreeCoTaskMem(blob);
            blob = IntPtr.Zero;
            wire = null;
        });
        try
        {
            wire = item == RuleContinuityNativeItem.Anchor
                ? StrictUnicode.GetBytes(Encoding.ASCII.GetString(candidate)) : (byte[])candidate.Clone();
            if (wire.Length > 2560 || wire.Length > 2 * RuleContinuityAnchorCodec.NativeTextBudgetCharacters)
                throw new InvalidDataException("Rules credential exceeds native finite capacity.");
            blob = Marshal.AllocCoTaskMem(wire.Length); Marshal.Copy(wire, 0, blob, wire.Length);
            var value = new Credential { Type = Generic, TargetName = Target(item), BlobSize = (uint)wire.Length,
                Blob = blob, Persist = LocalMachine, UserName = userSid };
            var accepted = CredWrite(ref value, 0);
            var error = accepted ? 0 : Marshal.GetLastPInvokeError();
            facts.WriteState = accepted ? RuleContinuityNativeWriteState.Accepted : RuleContinuityNativeWriteState.Refused;
            if (!accepted) throw Failure("write", error);
        }
        catch (Exception error) { facts.Record(error); throw; }
        finally
        {
            facts.RetireHelper(wireSlot);
            facts.RetireHelper(blobSlot);
        }
    }
    protected override async ValueTask ReleaseExclusionAsync(RuleContinuityNativeCallFacts facts)
    {
        await nativeResources.DisposeAsync().ConfigureAwait(false);
        await exclusion.DisposeAsync().ConfigureAwait(false);
    }
    private static InvalidOperationException Failure(string operation, int error) =>
        new($"Rules credential could not {operation} (Win32 {error}).");
    [DllImport("Advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CredRead(string target, uint type, uint flags, out IntPtr value);
    [DllImport("Advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CredWrite(ref Credential value, uint flags);
    [DllImport("Advapi32.dll")] private static extern void CredFree(IntPtr value);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct Credential
    {
        public uint Flags, Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias, UserName;
    }
}
