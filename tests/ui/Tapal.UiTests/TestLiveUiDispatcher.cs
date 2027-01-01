// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Avalonia.Controls.Platform;
using Avalonia.Threading;

namespace Tapal.UiTests;

internal static class TestLiveUiDispatcher
{
    private static readonly object initGate = new();
    private static bool initialized;

    private static void EnsureAssetLoaderRegistered()
    {
        var avaloniaBase = typeof(Dispatcher).Assembly;
        var locatorType = avaloniaBase.GetType("Avalonia.AvaloniaLocator");
        if (locatorType is null)
            return;

        var current = locatorType
            .GetProperty("Current", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?.GetValue(null);
        var currentMutable = locatorType
            .GetProperty("CurrentMutable", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?.GetValue(null);
        if (current is null || currentMutable is null)
            return;

        var getService = current.GetType().GetMethod("GetService", [typeof(Type)]);
        var bindMethod = currentMutable.GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .SingleOrDefault(method => method.Name == "Bind" &&
                                       method.IsGenericMethodDefinition &&
                                       method.GetParameters().Length == 0);

        EnsureRegistered(
            current,
            currentMutable,
            getService,
            bindMethod,
            typeof(Avalonia.Platform.IAssetLoader),
            () =>
            {
                var assetLoader = new Avalonia.Platform.StandardAssetLoader((Assembly?)null);
                var registerParsers = typeof(Avalonia.Platform.AssetLoader).GetMethod(
                    "RegisterResUriParsers",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                registerParsers?.Invoke(null, null);
                return assetLoader;
            });

        EnsureRegistered(
            current,
            currentMutable,
            getService,
            bindMethod,
            typeof(Avalonia.Platform.ICursorFactory),
            static () => DispatchProxy.Create<Avalonia.Platform.ICursorFactory, NoopCursorFactoryProxy>());

        var globalClockType = typeof(Avalonia.Animation.Animatable).Assembly
            .GetType("Avalonia.Animation.IGlobalClock");
        if (globalClockType is not null)
        {
            EnsureRegistered(
                current,
                currentMutable,
                getService,
                bindMethod,
                globalClockType,
                () => DispatchProxy.Create(globalClockType, typeof(NoopGlobalClockProxy)));
        }
    }

    private static void EnsureRegistered<TService>(
        object current,
        object currentMutable,
        MethodInfo? getService,
        MethodInfo? bindMethod,
        Type serviceType,
        Func<TService> factory)
        where TService : class
    {
        if (getService?.Invoke(current, [serviceType]) is not null)
            return;

        var registration = bindMethod?
            .MakeGenericMethod(serviceType)
            .Invoke(currentMutable, null);
        var instance = factory();
        var toConstantMethod = registration?.GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .SingleOrDefault(method => method.Name == "ToConstant" &&
                                       method.IsGenericMethodDefinition &&
                                       method.GetParameters().Length == 1);
        toConstantMethod?
            .MakeGenericMethod(instance.GetType())
            .Invoke(registration, [instance]);
    }

    internal static void EnsureInitialized()
    {
        if (Volatile.Read(ref initialized))
            return;

        lock (initGate)
        {
            if (initialized)
                return;

            using var ready = new ManualResetEventSlim(false);
            Exception? startupFailure = null;
            var thread = new Thread(() =>
            {
                ManagedDispatcherImpl? impl = null;
                try
                {
                    var reset = typeof(Dispatcher).GetMethod(
                        "ResetBeforeUnitTests",
                        BindingFlags.NonPublic | BindingFlags.Static);
                    reset?.Invoke(null, null);

                    impl = new ManagedDispatcherImpl(new NoopInputProvider());
                    var dispatcherImplType = typeof(Dispatcher).Assembly.GetType(
                        "Avalonia.Threading.IDispatcherImpl",
                        throwOnError: true)!;
                    var initialize = typeof(Dispatcher).GetMethod(
                        "InitializeUIThreadDispatcher",
                        BindingFlags.Public | BindingFlags.Static,
                        binder: null,
                        types: [dispatcherImplType],
                        modifiers: null)
                        ?? throw new MissingMethodException(typeof(Dispatcher).FullName, "InitializeUIThreadDispatcher");
                    initialize.Invoke(null, [impl]);
                    SynchronizationContext.SetSynchronizationContext(
                        new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
                    EnsureAssetLoaderRegistered();
                }
                catch (Exception error)
                {
                    startupFailure = error;
                }
                finally
                {
                    ready.Set();
                }

                if (startupFailure is not null || impl is null)
                    return;

                while (true)
                {
                    try
                    {
                        impl.RunLoop(CancellationToken.None);
                    }
                    catch (Exception error)
                    {
                        Debug.WriteLine($"TapalUiTests live dispatcher loop error: {error}");
                    }
                }
            })
            {
                IsBackground = true,
                Name = "TapalUiTests-LiveUiDispatcher"
            };
            thread.Start();
            ready.Wait();
            if (startupFailure is not null)
                ExceptionDispatchInfo.Capture(startupFailure).Throw();
            initialized = true;
        }
    }

    internal static async Task<T> InvokeAsync<T>(Func<T> action)
    {
        EnsureInitialized();
        return await Dispatcher.UIThread.InvokeAsync(action);
    }

    internal static Task InvokeAsync(Func<Task> action)
    {
        EnsureInitialized();
        return Dispatcher.UIThread.InvokeAsync(action);
    }

    internal static Task<T> InvokeAsync<T>(Func<Task<T>> action)
    {
        EnsureInitialized();
        return Dispatcher.UIThread.InvokeAsync(action);
    }

    private class NoopCursorFactoryProxy : DispatchProxy
    {
        private static readonly object? SharedCursor = Create<Avalonia.Platform.ICursorImpl, NoopCursorImplProxy>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.ReturnType == typeof(Avalonia.Platform.ICursorImpl) ? SharedCursor : null;
    }

    private class NoopCursorImplProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }

    private class NoopGlobalClockProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var returnType = targetMethod?.ReturnType;
            if (returnType is null || returnType == typeof(void))
                return null;
            if (returnType == typeof(IDisposable))
                return NoopDisposable.Instance;
            if (returnType.IsValueType)
                return Activator.CreateInstance(returnType);
            return null;
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        internal static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class NoopInputProvider : ManagedDispatcherImpl.IManagedDispatcherInputProvider
    {
        public bool HasInput => false;

        public void DispatchNextInputEvent()
        {
        }
    }
}
