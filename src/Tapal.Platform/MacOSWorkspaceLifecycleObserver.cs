using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;

namespace Tapal.Platform;

internal sealed class MacOSWorkspaceLifecycleObserver : IDisposable
{
    private const string AppKitPath = "/System/Library/Frameworks/AppKit.framework/AppKit";
    private const string ObjectiveCRuntimePath = "/usr/lib/libobjc.A.dylib";
    private const string ObserverClassName = "TapalWorkspaceLifecycleObserver";
    private const string WillSleepNotificationSymbol = "NSWorkspaceWillSleepNotification";
    private const string DidWakeNotificationSymbol = "NSWorkspaceDidWakeNotification";
    private static readonly ConcurrentDictionary<IntPtr, WeakReference<MacOSWorkspaceLifecycleObserver>> Instances = [];
    private static readonly object ClassRegistrationLock = new();
    private static readonly NotificationCallback WillSleepCallback = HandleWillSleep;
    private static readonly NotificationCallback DidWakeCallback = HandleDidWake;
    private static readonly IntPtr WillSleepSelector = SelRegisterName("tapalWillSleep:");
    private static readonly IntPtr DidWakeSelector = SelRegisterName("tapalDidWake:");
    private static readonly IntPtr RemoveObserverSelector = SelRegisterName("removeObserver:");
    private static readonly IntPtr ReleaseSelector = SelRegisterName("release");
    private static IntPtr appKitHandle;
    private static IntPtr observerClass;
    private readonly IntPtr notificationCenter;
    private readonly IntPtr observer;
    private DateTimeOffset? suspendingAt;
    private int disposed;

    private MacOSWorkspaceLifecycleObserver(IntPtr notificationCenter, IntPtr observer)
    {
        this.notificationCenter = notificationCenter;
        this.observer = observer;
        Instances[observer] = new WeakReference<MacOSWorkspaceLifecycleObserver>(this);
    }

    public event EventHandler? SystemSuspending;

    public event EventHandler<SystemResumedEventArgs>? SystemResumed;

    public static MacOSWorkspaceLifecycleObserver? TryCreate()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return null;
        }

        IntPtr notificationCenter = IntPtr.Zero;
        IntPtr observer = IntPtr.Zero;
        var registered = false;
        try
        {
            EnsureAppKitLoaded();
            var workspaceClass = ObjcGetClass("NSWorkspace");
            var workspace = SendIntPtr(workspaceClass, SelRegisterName("sharedWorkspace"));
            notificationCenter = SendIntPtr(workspace, SelRegisterName("notificationCenter"));
            var registeredClass = EnsureObserverClass();
            observer = SendIntPtr(
                SendIntPtr(registeredClass, SelRegisterName("alloc")),
                SelRegisterName("init"));
            if (workspace == IntPtr.Zero ||
                notificationCenter == IntPtr.Zero ||
                observer == IntPtr.Zero)
            {
                return null;
            }

            var instance = new MacOSWorkspaceLifecycleObserver(notificationCenter, observer);
            var addObserverSelector = SelRegisterName("addObserver:selector:name:object:");
            SendAddObserver(
                notificationCenter,
                addObserverSelector,
                observer,
                WillSleepSelector,
                ReadAppKitNotificationName(WillSleepNotificationSymbol),
                workspace);
            SendAddObserver(
                notificationCenter,
                addObserverSelector,
                observer,
                DidWakeSelector,
                ReadAppKitNotificationName(DidWakeNotificationSymbol),
                workspace);
            registered = true;
            return instance;
        }
        catch (DllNotFoundException)
        {
            return null;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        finally
        {
            if (!registered && observer != IntPtr.Zero)
            {
                // A failed second registration can leave the first one installed.
                // Remove either registration before releasing the owned observer.
                Instances.TryRemove(observer, out _);
                try
                {
                    if (notificationCenter != IntPtr.Zero)
                    {
                        SendVoidWithObject(notificationCenter, RemoveObserverSelector, observer);
                    }
                }
                finally
                {
                    SendVoid(observer, ReleaseSelector);
                }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        Instances.TryRemove(observer, out _);
        try
        {
            SendVoidWithObject(notificationCenter, RemoveObserverSelector, observer);
        }
        finally
        {
            SendVoid(observer, ReleaseSelector);
        }
    }

    private static IntPtr EnsureObserverClass()
    {
        if (observerClass != IntPtr.Zero)
        {
            return observerClass;
        }

        lock (ClassRegistrationLock)
        {
            if (observerClass != IntPtr.Zero)
            {
                return observerClass;
            }

            observerClass = ObjcGetClass(ObserverClassName);
            if (observerClass != IntPtr.Zero)
            {
                return observerClass;
            }

            var nsObject = ObjcGetClass("NSObject");
            var allocatedClass = ObjcAllocateClassPair(nsObject, ObserverClassName, 0);
            if (allocatedClass == IntPtr.Zero)
            {
                throw new InvalidOperationException("Could not allocate the macOS workspace lifecycle observer class.");
            }

            if (
                !ClassAddMethod(
                    allocatedClass,
                    WillSleepSelector,
                    Marshal.GetFunctionPointerForDelegate(WillSleepCallback),
                    "v@:@") ||
                !ClassAddMethod(
                    allocatedClass,
                    DidWakeSelector,
                    Marshal.GetFunctionPointerForDelegate(DidWakeCallback),
                    "v@:@"))
            {
                ObjcDisposeClassPair(allocatedClass);
                throw new InvalidOperationException("Could not register the macOS workspace lifecycle observer.");
            }

            ObjcRegisterClassPair(allocatedClass);
            observerClass = allocatedClass;
            return observerClass;
        }
    }

    private static IntPtr ReadAppKitNotificationName(string symbolName)
    {
        EnsureAppKitLoaded();
        if (!NativeLibrary.TryGetExport(appKitHandle, symbolName, out var symbolAddress))
        {
            throw new InvalidOperationException($"AppKit did not export {symbolName}.");
        }

        var notificationName = Marshal.ReadIntPtr(symbolAddress);
        if (notificationName == IntPtr.Zero)
        {
            throw new InvalidOperationException($"AppKit returned an empty {symbolName} value.");
        }

        return notificationName;
    }

    private static void EnsureAppKitLoaded()
    {
        if (appKitHandle != IntPtr.Zero)
        {
            return;
        }

        lock (ClassRegistrationLock)
        {
            if (appKitHandle == IntPtr.Zero)
            {
                appKitHandle = NativeLibrary.Load(AppKitPath);
            }
        }
    }

    private static void HandleWillSleep(IntPtr observer, IntPtr selector, IntPtr notification)
    {
        try
        {
            if (TryGetInstance(observer, out var instance))
            {
                instance.suspendingAt = DateTimeOffset.UtcNow;
                instance.SystemSuspending?.Invoke(instance, EventArgs.Empty);
            }
        }
        catch
        {
            // Managed subscribers must never unwind through an Objective-C callback.
        }
    }

    private static void HandleDidWake(IntPtr observer, IntPtr selector, IntPtr notification)
    {
        try
        {
            if (!TryGetInstance(observer, out var instance))
            {
                return;
            }

            var resumedAt = DateTimeOffset.UtcNow;
            var estimatedSleep = instance.suspendingAt is { } suspendingAt
                ? resumedAt - suspendingAt
                : TimeSpan.Zero;
            instance.suspendingAt = null;
            instance.SystemResumed?.Invoke(
                instance,
                new SystemResumedEventArgs(estimatedSleep < TimeSpan.Zero ? TimeSpan.Zero : estimatedSleep));
        }
        catch
        {
            // Managed subscribers must never unwind through an Objective-C callback.
        }
    }

    private static bool TryGetInstance(
        IntPtr observer,
        out MacOSWorkspaceLifecycleObserver instance)
    {
        if (Instances.TryGetValue(observer, out var reference) &&
            reference.TryGetTarget(out var found) &&
            Volatile.Read(ref found.disposed) == 0)
        {
            instance = found;
            return true;
        }

        instance = null!;
        return false;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NotificationCallback(IntPtr observer, IntPtr selector, IntPtr notification);

    [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_getClass")]
    private static extern IntPtr ObjcGetClass(string name);

    [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_allocateClassPair")]
    private static extern IntPtr ObjcAllocateClassPair(IntPtr superclass, string name, nuint extraBytes);

    [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_registerClassPair")]
    private static extern void ObjcRegisterClassPair(IntPtr cls);

    [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_disposeClassPair")]
    private static extern void ObjcDisposeClassPair(IntPtr cls);

    [DllImport(ObjectiveCRuntimePath, EntryPoint = "class_addMethod")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool ClassAddMethod(IntPtr cls, IntPtr name, IntPtr implementation, string types);

    [DllImport(ObjectiveCRuntimePath, EntryPoint = "sel_registerName")]
    private static extern IntPtr SelRegisterName(string name);

    [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendIntPtr(IntPtr receiver, IntPtr selector);

    [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid(IntPtr receiver, IntPtr selector);

    [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_msgSend")]
    private static extern void SendVoidWithObject(IntPtr receiver, IntPtr selector, IntPtr value);

    [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_msgSend")]
    private static extern void SendAddObserver(
        IntPtr receiver,
        IntPtr selector,
        IntPtr observer,
        IntPtr notificationSelector,
        IntPtr notificationName,
        IntPtr notificationObject);
}
