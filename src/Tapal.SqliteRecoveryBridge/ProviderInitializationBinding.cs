// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using SQLitePCL;
using Tapal.Platform;

namespace Tapal.SqliteRecoveryBridge;

public static class ProviderInitializationBinding
{
    private static readonly object gate = new();
    public static void RunActual(ProfileRecoveryEngineInitialization actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        Binding real;
        lock (gate)
        {
            if (actual.ExistingObserver is { } old)
            {
                if (old is not Binding existing || !ReferenceEquals(existing.Owner, actual))
                    throw new InvalidOperationException();
                real = existing;
            }
            else
            {
                real = new Binding(actual);
                actual.RetainActualObserver(real); // Registered real receiver before probe effects.
            }
        }
        real.Run();
    }
    // Admission uses the candidate observed during the real original probe.
    // Existing frozen/foreign states are explicit Core refusals; no unfreeze,
    // reset, Batteries-delegate proxy or replacement provider is introduced.
    public static void AdmitObservedForRecovery(ProfileRecoveryEngineInitialization actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (actual.ExistingObserver is not Binding exact || !ReferenceEquals(exact.Owner, actual))
            throw new InvalidOperationException();
        exact.AdmitObserved();
    }
    private sealed class Binding : raw.IProviderProbeObserver
    {
        internal readonly ProfileRecoveryEngineInitialization Owner;
        private readonly object gate = new();
        private bool running;
        private raw.ProviderObservation? actualObservation;
        private ISQLite3Provider? returnedCandidate;
        private int returnedVersion;
        private Exception? returnedFailure;
        private bool returnedProbe;
        internal void AdmitObserved()
        {
            ISQLite3Provider exact; int version;
            lock (gate)
            {
                if (running || !returnedProbe || returnedFailure is not null || returnedVersion <= 0 ||
                    returnedCandidate is null || actualObservation?.Failure is not null) throw new InvalidOperationException();
                exact = returnedCandidate; version = returnedVersion;
            }
            Owner.RequireObservedProviderForRecovery(this, exact, version);
            raw.InstallAndFreezeProvider(exact);
            if (!ReferenceEquals(raw.RequireOwnedProviderForNativeBinding(), exact)) throw new InvalidOperationException();
            Owner.RequireObservedProviderForRecovery(this, exact, version);
        }
        internal Binding(ProfileRecoveryEngineInitialization owner) => Owner = owner;
        internal void Run()
        {
            lock (gate)
            {
                if (running) throw new InvalidOperationException();
                running = true;
            }
            try
            {
                actualObservation = raw.ObserveActualProviderInitialization(this);
                try { Owner.RunOriginalInitializer(this); }
                finally
                {
                    // Passive observation failure disqualifies recovery, while the
                    // genuine ordinary initializer preserves its success/retry behavior.
                    Owner.CompleteObservation(this, actualObservation.Failure);
                    actualObservation.Dispose();
                }
            }
            finally { lock (gate) running = false; }
        }
        void raw.IProviderProbeObserver.BeforeActualProbe(raw.ProviderProbeBorrow actual)
            => Owner.ObserveBeforeProbe(this, actual.ReadBeforeProbeCandidate());
        void raw.IProviderProbeObserver.AfterActualProbe(raw.ProviderProbeBorrow actual)
        {
            var provider = actual.ReadReturnedProbeCandidate(out var version, out var failure);
            lock (gate)
            {
                if (returnedProbe) throw new InvalidOperationException();
                returnedCandidate = provider; returnedVersion = version; returnedFailure = failure; returnedProbe = true;
            }
            Owner.ObserveReturnedProbe(this, provider, version, failure);
        }
    }
}
