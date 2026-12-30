using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

[assembly: InternalsVisibleTo("Tapal.Data")]
[assembly: InternalsVisibleTo("Tapal")]

namespace Tapal.Platform;

/// <summary>
/// Retains the real executable host's SQLite initializer and acquisition outputs.
/// This foundation is a process lifetime root, not a native recovery capability.
/// </summary>
internal sealed partial class ProfileRecoveryEngineModule
{
    private enum HostKind { Desktop, Android, StaticIos }
    private enum ResolverState { NotStarted, Installing, Installed, Unavailable }
    private enum LoadState { NotStarted, InFlight, Succeeded, Failed }
    private enum LookupState { NotStarted, InFlight, Settled }

    // A fixed roster retains all receivers before any loader/provider effects.
    // It deliberately has no unload, disposal, replacement, or acknowledgement.
    private static readonly object HostGate = new();
    private static ProfileRecoveryEngineModule? desktopHost;
    private static ProfileRecoveryEngineModule? androidHost;
    private static ProfileRecoveryEngineModule? staticIosHost;

    private readonly object producerGate = new();
    private readonly HostKind hostKind;
    private readonly Assembly providerAssembly;
    private readonly DllImportResolver? desktopResolver;
    private Action? initializer;
    private bool initializerInFlight;
    private bool initializationCompleted;
    private int initializationThread;
    private ResolverState resolverState;
    private LoadState loadState;
    private LookupState lookupState;
    private nint nativeLibraryHandle;
    private nint lastExportAddress;
    private bool lastExportSucceeded;
    private string? lastExportName;
    private Exception? firstInitializationFailure;
    private Exception? lastInitializationFailure;
    private Exception? captureFailure;
    private Exception? nativeLoadFailure;
    private Exception? exportLookupFailure;

    private ProfileRecoveryEngineModule(HostKind kind, Assembly assembly)
    {
        hostKind = kind;
        providerAssembly = assembly;
        // Construct the managed callback before SetDllImportResolver can publish it.
        if (kind == HostKind.Desktop) desktopResolver = ResolveDesktopImport;
    }

    internal static ProfileRecoveryEngineModule ReserveDesktop(Assembly assembly) =>
        ReserveHost(ref desktopHost, HostKind.Desktop, assembly);

    internal static ProfileRecoveryEngineModule ReserveAndroid(Assembly assembly) =>
        ReserveHost(ref androidHost, HostKind.Android, assembly);

    internal static ProfileRecoveryEngineModule ReserveStaticIos(Assembly assembly) =>
        ReserveHost(ref staticIosHost, HostKind.StaticIos, assembly);

    private static ProfileRecoveryEngineModule ReserveHost(
        ref ProfileRecoveryEngineModule? receiver, HostKind kind, Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        lock (HostGate)
        {
            if (receiver is null) receiver = new ProfileRecoveryEngineModule(kind, assembly);
            else if (!ReferenceEquals(receiver.providerAssembly, assembly))
                throw new InvalidOperationException("The executable host's SQLite module is already reserved.");
            return receiver;
        }
    }

    // Retaining a loader handle does not prove VFS/database/callback/heap quiescence,
    // genuine member registration, or ownership of the OS/runtime loader reference.
    internal bool NativeRootRetirementQualified => false;

    internal void RunInitialization(Action actualInitializer)
    {
        ArgumentNullException.ThrowIfNull(actualInitializer);
        lock (producerGate)
        {
            if (initializer is null) initializer = actualInitializer;
            else if (initializer != actualInitializer)
                throw new InvalidOperationException("A different SQLite initializer belongs to this module.");
            if (initializationCompleted) return;
            if (initializerInFlight)
                throw new InvalidOperationException("SQLite module initialization is already in flight.");
            if (firstInitializationFailure is not null && !UsesOrdinaryRetryPath())
                ExceptionDispatchInfo.Capture(firstInitializationFailure).Throw();

            initializerInFlight = true;
            initializationThread = Environment.CurrentManagedThreadId;
            try
            {
                if (hostKind == HostKind.Desktop) PrepareDesktopResolver();
                initializer!();
                initializationCompleted = true;
            }
            catch (Exception failure)
            {
                // Retain the raw producer output before diagnostics or rethrow.
                lastInitializationFailure = failure;
                firstInitializationFailure ??= lastInitializationFailure;
                throw;
            }
            finally
            {
                initializationThread = 0;
                initializerInFlight = false;
            }
        }
    }

    private bool UsesOrdinaryRetryPath() => hostKind == HostKind.StaticIos ||
        (hostKind == HostKind.Desktop && resolverState == ResolverState.Unavailable);

    private void PrepareDesktopResolver()
    {
        if (resolverState != ResolverState.NotStarted) return;
        resolverState = ResolverState.Installing;
        try
        {
            NativeLibrary.SetDllImportResolver(providerAssembly, desktopResolver!);
            resolverState = ResolverState.Installed;
        }
        catch (Exception failure)
        {
            // A prior resolver cannot be queried, replaced, or unregistered.
            // Preserve ordinary runtime resolution if another resolver already exists.
            captureFailure ??= failure;
            resolverState = ResolverState.Unavailable;
        }
    }

    private nint ResolveDesktopImport(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!ReferenceEquals(assembly, providerAssembly) ||
            !string.Equals(libraryName, "e_sqlcipher", StringComparison.Ordinal)) return nint.Zero;
        lock (producerGate)
        {
            if (loadState == LoadState.Succeeded) return nativeLibraryHandle;
            if (loadState == LoadState.Failed)
                ExceptionDispatchInfo.Capture(nativeLoadFailure!).Throw();
            if (!initializerInFlight || initializationThread != Environment.CurrentManagedThreadId ||
                resolverState != ResolverState.Installed)
            {
                // An unobserved/late default route remains unsupported for recovery.
                // Returning zero preserves the runtime's ordinary resolution path.
                return nint.Zero;
            }
            return LoadSelectedLibrary("e_sqlcipher", searchPath);
        }
    }

    internal void LoadAndroidLibrary()
    {
        lock (producerGate)
        {
            RequireAndroidInitializer();
            _ = LoadSelectedLibrary("e_sqlcipher", null);
        }
    }

    private nint LoadSelectedLibrary(string libraryName, DllImportSearchPath? searchPath)
    {
        if (loadState == LoadState.Succeeded) return nativeLibraryHandle;
        if (loadState == LoadState.Failed)
            ExceptionDispatchInfo.Capture(nativeLoadFailure!).Throw();
        if (loadState == LoadState.InFlight)
            throw new InvalidOperationException("SQLite native module acquisition is already in flight.");
        loadState = LoadState.InFlight;
        try
        {
            // This is the same high-level library/assembly/search route used by the
            // host. Its raw handle lands directly in the already-retained receiver.
            nativeLibraryHandle = NativeLibrary.Load(libraryName, providerAssembly, searchPath);
            if (nativeLibraryHandle == nint.Zero)
                throw new InvalidOperationException("SQLite native module acquisition returned no handle.");
            loadState = LoadState.Succeeded;
            return nativeLibraryHandle;
        }
        catch (Exception failure)
        {
            nativeLoadFailure ??= failure;
            captureFailure ??= failure;
            loadState = LoadState.Failed;
            throw;
        }
    }

    internal nint GetAndroidFunctionPointer(string name)
    {
        lock (producerGate)
        {
            RequireAndroidInitializer();
            if (loadState != LoadState.Succeeded)
                throw new InvalidOperationException("SQLite native module acquisition is not complete.");
            if (lookupState == LookupState.InFlight)
                throw new InvalidOperationException("SQLite native export lookup is already in flight.");
            lastExportName = name;
            lastExportAddress = nint.Zero;
            lastExportSucceeded = false;
            lookupState = LookupState.InFlight;
            try
            {
                lastExportSucceeded = NativeLibrary.TryGetExport(
                    nativeLibraryHandle, lastExportName!, out lastExportAddress);
                return lastExportSucceeded ? lastExportAddress : nint.Zero;
            }
            catch (Exception failure)
            {
                exportLookupFailure ??= failure;
                captureFailure ??= failure;
                throw;
            }
            finally { lookupState = LookupState.Settled; }
        }
    }

    private void RequireAndroidInitializer()
    {
        if (hostKind != HostKind.Android || !initializerInFlight ||
            initializationThread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("SQLite native setup requires the actual Android initializer.");
    }
}
