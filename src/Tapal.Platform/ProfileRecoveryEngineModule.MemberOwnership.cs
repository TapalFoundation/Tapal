// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;

namespace Tapal.Platform;

internal sealed partial class ProfileRecoveryEngineModule
{
    private ProfileRecoveryEngineInitialization? observedInitialization;
    private object? actualProbedProvider;
    private bool actualProbeReturned;
    private int actualProbeVersion;
    private Exception? actualProbeFailure;
    private NativeExportReceiver? recoveryExports;

    internal ProfileRecoveryEngineInitialization ReserveObservedInitialization(Action actualInitializer)
    {
        ArgumentNullException.ThrowIfNull(actualInitializer);
        lock (producerGate)
        {
            if (observedInitialization is { } existing)
            {
                existing.RequireOriginal(this, actualInitializer);
                return existing;
            }
            if (initializerInFlight || initializer is not null && initializer != actualInitializer)
                throw UnavailableRecovery();
            var actual = new ProfileRecoveryEngineInitialization(this, actualInitializer);
            observedInitialization = actual; // Real receiver before any initializer/probe effects.
            return actual;
        }
    }
    internal void RequireInitializationOwner(ProfileRecoveryEngineInitialization actual)
    {
        lock (producerGate)
            if (!ReferenceEquals(observedInitialization, actual)) throw UnavailableRecovery();
    }
    internal void RequireObservedProviderForRecovery(ProfileRecoveryEngineInitialization actual, object provider, int version)
    {
        RequireInitializationOwner(actual);
        RequireExactRecoveryProvider(provider);
        lock (producerGate)
            if (version != actualProbeVersion || !actualProbeReturned || actualProbeFailure is not null)
                throw UnavailableRecovery();
    }
    internal void ObserveBeforeActualProbe(ProfileRecoveryEngineInitialization actual, object provider)
    {
        lock (producerGate)
        {
            RequireInitializationOwner(actual);
            if (!initializerInFlight || initializationThread != Environment.CurrentManagedThreadId ||
                provider.GetType().Assembly != providerAssembly || actualProbedProvider is not null)
                throw UnavailableRecovery();
            actualProbedProvider = provider;
        }
    }
    internal void ObserveReturnedActualProbe(ProfileRecoveryEngineInitialization actual,
        object provider, int version, Exception? failure)
    {
        lock (producerGate)
        {
            RequireInitializationOwner(actual);
            if (!initializerInFlight || initializationThread != Environment.CurrentManagedThreadId ||
                !ReferenceEquals(actualProbedProvider, provider) || actualProbeReturned)
                throw UnavailableRecovery();
            actualProbeVersion = version; actualProbeFailure = failure;
            actualProbeReturned = true;
        }
    }
    internal void RequireExactRecoveryProvider(object actualProvider)
    {
        lock (producerGate)
        {
            if (!initializationCompleted || initializerInFlight || captureFailure is not null ||
                !actualProbeReturned || actualProbeFailure is not null || actualProbeVersion <= 0 ||
                !ReferenceEquals(actualProbedProvider, actualProvider) ||
                observedInitialization is not { ObservationCompleted: true, ObservationFailure: null })
                throw UnavailableRecovery();
            if (hostKind == HostKind.StaticIos)
                (staticExports ?? throw UnavailableRecovery()).RequireActual(actualProbeVersion);
            else if (loadState != LoadState.Succeeded || nativeLibraryHandle == 0)
                throw UnavailableRecovery();
        }
    }
    internal NativeExportReceiver RequireActualRecoveryExports(object actualProvider)
    {
        RequireExactRecoveryProvider(actualProvider);
        lock (producerGate)
        {
            recoveryExports ??= new NativeExportReceiver(this); // Before every lookup output.
            recoveryExports.ProduceActual();
            return recoveryExports;
        }
    }
    private static InvalidOperationException UnavailableRecovery() =>
        new("The actual recovery engine/provider ownership is unavailable.");

    internal sealed class NativeExportReceiver
    {
        private readonly ProfileRecoveryEngineModule owner;
        private bool attempted, returned;
        private Exception? failure;
        private nint open, prepare, close, closeV2, finalize, createFunction, userData, resultError;
        internal NativeExportReceiver(ProfileRecoveryEngineModule actual) => owner = actual;
        internal void ProduceActual()
        {
            if (attempted)
            {
                if (failure is { } held) ExceptionDispatchInfo.Capture(held).Throw();
                if (!returned) throw UnavailableRecovery();
                return;
            }
            attempted = true;
            try
            {
                Read("sqlite3_open_v2", out open); Read("sqlite3_prepare_v3", out prepare);
                Read("sqlite3_close", out close); Read("sqlite3_close_v2", out closeV2);
                Read("sqlite3_finalize", out finalize); Read("sqlite3_create_function_v2", out createFunction);
                Read("sqlite3_user_data", out userData); Read("sqlite3_result_error", out resultError);
                returned = true;
            }
            catch (Exception error) { failure = error; throw; }
        }
        private void Read(string name, out nint output)
        {
            output = 0;
            owner.ReadActualRecoveryExport(name, ref output);
        }
        internal ulong Address(int slot)
        {
            if (!returned || failure is not null) throw UnavailableRecovery();
            nint value = slot switch
            {
                0 => open, 1 => prepare, 2 => close, 3 => closeV2, 4 => finalize,
                5 => createFunction, 6 => userData, 7 => resultError, _ => throw UnavailableRecovery()
            };
            return unchecked((ulong)(nuint)value);
        }
    }
}

/// <summary>Opaque original-initializer receiver. It issues no native/source/key capability.</summary>
public sealed class ProfileRecoveryEngineInitialization
{
    private readonly ProfileRecoveryEngineModule module;
    private readonly Action original;
    private readonly object gate = new();
    private object? observer;
    private bool observationCompleted;
    private Exception? observationFailure;
    internal bool ObservationCompleted { get { lock (gate) return observationCompleted; } }
    internal Exception? ObservationFailure { get { lock (gate) return observationFailure; } }
    internal ProfileRecoveryEngineInitialization(ProfileRecoveryEngineModule actual, Action initializer)
    { module = actual; original = initializer; }
    internal void RequireOriginal(ProfileRecoveryEngineModule actual, Action initializer)
    { if (!ReferenceEquals(module, actual) || original != initializer) throw new InvalidOperationException(); }
    internal object? ExistingObserver { get { lock (gate) return observer; } }
    internal void RetainActualObserver(object actual)
    {
        module.RequireInitializationOwner(this);
        lock (gate)
        {
            if (observer is not null && !ReferenceEquals(observer, actual)) throw new InvalidOperationException();
            observer = actual;
        }
    }
    internal void RunOriginalInitializer(object actualObserver)
    {
        module.RequireInitializationOwner(this);
        lock (gate) if (!ReferenceEquals(observer, actualObserver)) throw new InvalidOperationException();
        module.RunInitialization(original);
    }
    internal void ObserveBeforeProbe(object actualObserver, object provider)
    {
        lock (gate) if (!ReferenceEquals(observer, actualObserver)) throw new InvalidOperationException();
        module.ObserveBeforeActualProbe(this, provider);
    }
    internal void ObserveReturnedProbe(object actualObserver, object provider, int version, Exception? failure)
    {
        lock (gate) if (!ReferenceEquals(observer, actualObserver)) throw new InvalidOperationException();
        module.ObserveReturnedActualProbe(this, provider, version, failure);
    }
    internal void RequireObservedProviderForRecovery(object actualObserver, object provider, int version)
    {
        lock (gate)
            if (!ReferenceEquals(observer, actualObserver) || !observationCompleted || observationFailure is not null)
                throw new InvalidOperationException();
        module.RequireObservedProviderForRecovery(this, provider, version);
    }
    internal void CompleteObservation(object actualObserver, Exception? failure)
    {
        lock (gate)
        {
            if (!ReferenceEquals(observer, actualObserver)) throw new InvalidOperationException();
            observationFailure ??= failure;
            observationCompleted = true;
        }
    }
}
