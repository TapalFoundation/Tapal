// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

internal sealed class MacRulesContinuityNativeLease : RuleContinuityNativeLeaseOwner
{
    private const int ErrSecSuccess = 0;
    private const int ErrSecDuplicateItem = -25299;
    private const int ErrSecItemNotFound = -25300;

    private readonly RulesContinuityDesktopExclusion exclusion;
    private readonly MacOSCodeSigningInspection signingInspection;
    private readonly string localCustodyRoot;
    private readonly IMacOSDataProtectionKeychainClient keychainClient;
    private readonly PlatformPhysicalResourceCustody nativeResources = new();
    private bool nativeInitialized;
    private int deniedStatus;

    internal MacRulesContinuityNativeLease(
        RuleContinuityProfileBinding binding,
        IRuleFreshProfileCreationIssuer? issuer,
        RulesContinuityDesktopExclusion exclusion)
        : this(binding, issuer, exclusion, null, null, null)
    {
    }

    internal MacRulesContinuityNativeLease(
        RuleContinuityProfileBinding binding,
        IRuleFreshProfileCreationIssuer? issuer,
        RulesContinuityDesktopExclusion? exclusion,
        MacOSCodeSigningInspection? signingOverride,
        string? localCustodyRootOverride,
        IMacOSDataProtectionKeychainClient? keychainClient)
        : base(binding, issuer)
    {
        this.exclusion = exclusion!;
        signingInspection = signingOverride ?? MacOSCodeSigningModeDetector.DetectCurrentProcess();
        localCustodyRoot = Path.GetFullPath(localCustodyRootOverride ??
            Path.Combine(
                DesktopPlatformServices.GetDefaultDataPaths(DesktopPlatformServices.DefaultAppName).ConfigDirectory,
                "rules-continuity"));
        this.keychainClient = keychainClient ?? MacOSDataProtectionKeychainKekClient.Instance;
    }

    internal MacRulesContinuityNativeLease(
        RuleContinuityProfileBinding binding,
        MacOSCodeSigningInspection signingOverride,
        string localCustodyRootOverride,
        IMacOSDataProtectionKeychainClient? keychainClient = null)
        : this(binding, null, null, signingOverride, localCustodyRootOverride, keychainClient)
    {
    }

    internal void InitializeNative()
    {
        var nativeSlot = nativeResources.Reserve();
        nativeSlot.AdoptCleanup(() => nativeInitialized = false);
        nativeInitialized = true;
    }

    internal byte[]? ReadForTesting(RuleContinuityNativeItem item, RuleContinuityNativeCallFacts facts) =>
        ReadCore(item, facts);

    internal bool AddForTesting(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts) =>
        AddCore(item, candidate, facts);

    internal void ReplaceForTesting(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts) =>
        ReplaceCore(item, candidate, facts);

    protected override bool ExclusionIsHeld => nativeInitialized && exclusion.IsHeld;

    protected override void ValidateExclusion() => exclusion.Validate();

    protected override byte[]? ReadCore(RuleContinuityNativeItem item, RuleContinuityNativeCallFacts facts)
    {
        var account = ItemName(item);
        if (signingInspection.CustodyMode == MacOSSecretCustodyMode.AdHocLocalEnvelope)
        {
            return ReadLocalCore(item, account, facts);
        }

        ThrowIfKeychainDenied();
        try
        {
            var result = keychainClient.ReadGenericItem(NativeService, account);
            if (MacOSDataProtectionKeychainKekClient.IsAccessDeniedOrCanceled(result.Status))
            {
                if (result.Data is not null) CryptographicOperations.ZeroMemory(result.Data);
                Interlocked.Exchange(ref deniedStatus, result.Status);
                throw new MacOSKeychainAccessDeniedException(result.Status);
            }

            if (result.Status == ErrSecItemNotFound)
            {
                return null;
            }

            if (result.Status != ErrSecSuccess || result.Data is null)
            {
                if (result.Data is not null) CryptographicOperations.ZeroMemory(result.Data);
                throw NativeFailure("read", result.Status);
            }

            if (result.Data.Length == 0 || result.Data.Length > MaximumItemBytes(item))
            {
                CryptographicOperations.ZeroMemory(result.Data);
                throw new InvalidDataException("Rules Data Protection Keychain data exceeds its finite slot.");
            }

            return result.Data;
        }
        catch (Exception error)
        {
            facts.Record(error);
            throw;
        }
    }

    protected override bool AddCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
    {
        var account = ItemName(item);
        if (signingInspection.CustodyMode == MacOSSecretCustodyMode.AdHocLocalEnvelope)
        {
            return AddLocalCore(account, candidate, facts);
        }

        ThrowIfKeychainDenied();
        try
        {
            var status = keychainClient.AddGenericItem(NativeService, account, candidate);
            if (MacOSDataProtectionKeychainKekClient.IsAccessDeniedOrCanceled(status))
            {
                facts.WriteState = RuleContinuityNativeWriteState.Refused;
                Interlocked.Exchange(ref deniedStatus, status);
                throw new MacOSKeychainAccessDeniedException(status);
            }

            if (status == ErrSecDuplicateItem)
            {
                facts.WriteState = RuleContinuityNativeWriteState.Refused;
                return false;
            }

            if (status != ErrSecSuccess)
            {
                facts.WriteState = RuleContinuityNativeWriteState.Refused;
                throw NativeFailure("add", status);
            }

            facts.WriteState = RuleContinuityNativeWriteState.Accepted;
            return true;
        }
        catch (Exception error)
        {
            facts.Record(error);
            throw;
        }
    }

    protected override void ReplaceCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
    {
        var account = ItemName(item);
        if (signingInspection.CustodyMode == MacOSSecretCustodyMode.AdHocLocalEnvelope)
        {
            ReplaceLocalCore(account, candidate, facts);
            return;
        }

        ThrowIfKeychainDenied();
        try
        {
            var status = keychainClient.UpdateGenericItem(NativeService, account, candidate);
            if (MacOSDataProtectionKeychainKekClient.IsAccessDeniedOrCanceled(status))
            {
                facts.WriteState = RuleContinuityNativeWriteState.Refused;
                Interlocked.Exchange(ref deniedStatus, status);
                throw new MacOSKeychainAccessDeniedException(status);
            }

            if (status != ErrSecSuccess)
            {
                facts.WriteState = RuleContinuityNativeWriteState.Refused;
                throw NativeFailure("update", status);
            }

            facts.WriteState = RuleContinuityNativeWriteState.Accepted;
        }
        catch (Exception error)
        {
            facts.Record(error);
            throw;
        }
    }

    protected override async ValueTask ReleaseExclusionAsync(RuleContinuityNativeCallFacts facts)
    {
        await nativeResources.DisposeAsync().ConfigureAwait(false);
        await exclusion.DisposeAsync().ConfigureAwait(false);
    }

    private byte[]? ReadLocalCore(RuleContinuityNativeItem item, string account, RuleContinuityNativeCallFacts facts)
    {
        var path = LocalPathFor(account);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var data = File.ReadAllBytes(path);
            if (data.Length == 0 || data.Length > MaximumItemBytes(item))
            {
                CryptographicOperations.ZeroMemory(data);
                throw new InvalidDataException("Rules local custody data exceeds its finite slot.");
            }

            return data;
        }
        catch (Exception error)
        {
            facts.Record(error);
            throw;
        }
    }

    private bool AddLocalCore(string account, byte[] candidate, RuleContinuityNativeCallFacts facts)
    {
        var path = LocalPathFor(account);
        try
        {
            EnsurePrivateDirectory();
            var options = CreatePrivateWriteOptions(FileMode.CreateNew);
            using var stream = new FileStream(path, options);
            stream.Write(candidate);
            stream.Flush(flushToDisk: true);
            facts.WriteState = RuleContinuityNativeWriteState.Accepted;
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            facts.WriteState = RuleContinuityNativeWriteState.Refused;
            return false;
        }
        catch (Exception error)
        {
            facts.WriteState = RuleContinuityNativeWriteState.Refused;
            facts.Record(error);
            throw;
        }
    }

    private void ReplaceLocalCore(string account, byte[] candidate, RuleContinuityNativeCallFacts facts)
    {
        var path = LocalPathFor(account);
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        var published = false;
        try
        {
            if (!File.Exists(path))
            {
                facts.WriteState = RuleContinuityNativeWriteState.Refused;
                throw NativeFailure("find existing", ErrSecItemNotFound);
            }

            EnsurePrivateDirectory();
            var options = CreatePrivateWriteOptions(FileMode.CreateNew);
            using (var stream = new FileStream(tempPath, options))
            {
                stream.Write(candidate);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, path, overwrite: true);
            published = true;
            facts.WriteState = RuleContinuityNativeWriteState.Accepted;
        }
        catch (Exception error)
        {
            facts.WriteState = RuleContinuityNativeWriteState.Refused;
            facts.Record(error);
            throw;
        }
        finally
        {
            if (!published)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private void ThrowIfKeychainDenied()
    {
        var denied = Volatile.Read(ref deniedStatus);
        if (denied != 0)
        {
            throw new MacOSKeychainAccessDeniedException(denied);
        }
    }

    private string LocalPathFor(string account)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{NativeService}\0{account}")));
        return Path.Combine(localCustodyRoot, $"{digest}.bin");
    }

    private void EnsurePrivateDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(localCustodyRoot);
            return;
        }

        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(localCustodyRoot, mode);
        File.SetUnixFileMode(localCustodyRoot, mode);
    }

    private static FileStreamOptions CreatePrivateWriteOptions(FileMode mode)
    {
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 4096,
            Options = FileOptions.WriteThrough
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return options;
    }

    private static InvalidOperationException NativeFailure(string operation, int status) =>
        new($"Rules Data Protection Keychain could not {operation} (OSStatus {status}).");
}
