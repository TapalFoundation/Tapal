// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Platform;

public sealed partial class PlatformSecretReadOperation
{
    private PlatformHistoricalKeyInputBudget? mutableBudget;
    private MutableCharacters? mutableCharacters, mutableCandidate, mutablePrevious;
    private int mutableLength;
    private bool mutableCompleted, mutableMissing, mutableBorrowIssued, actualMutableCleanupProduced;
    private Exception? mutableRetirementFailure;
    private MutableOutputBorrow? outputBorrow;
    [ThreadStatic] private static MutableOutputBorrow? currentMutableOutputBorrow;

    private void InitializeMutableCompletion(PlatformHistoricalKeyInputBudget? actualBudget)
    {
        if (actualBudget is null) return;
        actualBudget.RequireActualOperationReservation();
        mutableBudget = actualBudget;
        outputBorrow = new(this); // Fixed actual receiver before any provider effects.
        mutableCharacters = new();
    }
    internal bool HasMutableCompletion => mutableBudget is not null;
    internal void ReserveMutableByteDestination(int length) => mutableBudget?.ReserveOwnedBytes(length);
    internal void ReserveMutableCharacterDestination(int length) => mutableBudget?.ReserveOwnedCharacters(length);
    internal void ReserveMutableControls(long bytes, int references) => mutableBudget?.ReserveKnownControls(bytes, references);
    internal Task ProduceMutableAsync(CancellationToken token)
    {
        if (mutableBudget is null) throw InvalidMutableInput();
        var actualResult = ReadAdmittedAsync(token);
        Task actualProducer;
        lock (gate) actualProducer = producer ?? throw InvalidMutableInput();
        return JoinMutableProductionAsync(actualProducer, actualResult);
    }
    private static async Task JoinMutableProductionAsync(Task actualProducer, Task<string?> actualResult)
    {
        await actualProducer.ConfigureAwait(false); // Exact actual read/frame producer.
        await actualResult.ConfigureAwait(false); // Carries the independently recorded A.
    }
    private void RequireMutableProducer()
    {
        if (mutableBudget is null || !OwnsActualProducerFrame() || mutableCompleted)
            throw InvalidMutableInput();
    }
    internal string? CompleteDecodedSecret(Encoding exactOrdinaryEncoding, ReadOnlySpan<byte> actualBytes)
    {
        if (mutableBudget is null) return exactOrdinaryEncoding.GetString(actualBytes);
        RequireMutableProducer();
        var count = exactOrdinaryEncoding.GetCharCount(actualBytes);
        var actual = mutableCharacters ?? throw InvalidMutableInput();
        if (actual.Value is not null || mutableLength != 0) throw InvalidMutableInput();
        mutableBudget.ReserveOwnedCharacters(count);
        actual.Value = new char[count];
        var written = exactOrdinaryEncoding.GetChars(actualBytes, actual.Value);
        if (written != count) throw InvalidMutableInput();
        mutableLength = count; mutableCompleted = true;
        return null; // Historical producer publishes no immutable key string.
    }
    internal void RequireMutableDecodedByteBound(Encoding exactEncoding, int maximum)
    {
        if (mutableBudget is null || !OwnsActualProducerFrame() || !mutableCompleted || maximum < 0)
            throw InvalidMutableInput();
        if (exactEncoding.GetByteCount((mutableCharacters?.Value).AsSpan(0, mutableLength)) > maximum) throw new InvalidDataException(
                "The fixed-name secret exceeds its existing provider text boundary.");
    }
    internal void AppendMutableSecretCharacters(ReadOnlySpan<char> actualCharacters)
    {
        RequireMutableProducer();
        if (actualCharacters.Length == 0) return;
        var required = checked(mutableLength + actualCharacters.Length);
        var actual = mutableCharacters ?? throw InvalidMutableInput();
        if (actual.Value is null || actual.Value.Length < required)
        {
            if (mutableCandidate is not null || mutablePrevious is not null) throw InvalidMutableInput();
            var capacity = actual.Value is null ? Math.Max(256, required)
                : checked((int)Math.Max(required, Math.Min((long)actual.Value.Length * 2, Array.MaxLength)));
            mutableBudget!.ReserveKnownControls(256, 8); // Before candidate control factory.
            mutableCandidate = new();
            mutableBudget.ReserveOwnedCharacters(capacity); // Old + replacement remain charged.
            mutableCandidate.Value = new char[capacity];
            actual.Value.AsSpan(0, mutableLength).CopyTo(mutableCandidate.Value);
            mutablePrevious = actual;
            mutableCharacters = mutableCandidate; mutableCandidate = null;
            try { mutablePrevious.Retire(); }
            catch (Exception failure) { mutableRetirementFailure ??= failure; throw; }
            mutablePrevious = null;
            actual = mutableCharacters;
        }
        actualCharacters.CopyTo(actual.Value.AsSpan(mutableLength));
        mutableLength = required;
    }
    internal string? CompleteCollectedMutableSecret()
    {
        RequireMutableProducer(); mutableCompleted = true; return null;
    }
    private void FinishMissingMutableOutputIfNeeded()
    {
        if (mutableCompleted) return;
        if (mutableLength != 0) throw InvalidMutableInput();
        mutableMissing = true; mutableCompleted = true;
    }
    internal MutableOutputBorrow BorrowCompletedMutableOutput()
    {
        lock (gate)
        {
            if (mutableBudget is null || !mutableCompleted || mutableBorrowIssued || physicalClose is not null ||
                result is not { IsCompletedSuccessfully: true } || producer is not { IsCompletedSuccessfully: true })
                throw InvalidMutableInput();
            var actual = outputBorrow ?? throw InvalidMutableInput();
            mutableBorrowIssued = true;
            actual.Admit(currentMutableOutputBorrow);
            currentMutableOutputBorrow = actual;
            return actual;
        }
    }
    private bool OwnsCurrentMutableOutputBorrow()
    {
        for (var actual = currentMutableOutputBorrow; actual is not null; actual = actual.Parent)
            if (actual.Live && ReferenceEquals(actual.Owner, this)) return true;
        return false;
    }
    private void RequireActualMutableBorrow(MutableOutputBorrow actual)
    {
        if (!ReferenceEquals(outputBorrow, actual) || !actual.Live ||
            !ReferenceEquals(currentMutableOutputBorrow, actual) ||
            actual.Thread != Environment.CurrentManagedThreadId) throw InvalidMutableInput();
    }
    private void LeaveActualMutableBorrow(MutableOutputBorrow actual)
    {
        lock (gate)
        {
            try { RequireActualMutableBorrow(actual); }
            catch (Exception failure) { mutableRetirementFailure ??= failure; throw; }
            currentMutableOutputBorrow = actual.Parent; actual.Live = false;
        }
        actual.Settlement.TrySetResult();
    }
    private async Task RetireActualMutableOutputAsync()
    {
        if (mutableBudget is null) return;
        MutableOutputBorrow? actual; bool issued;
        lock (gate) { actual = outputBorrow; issued = mutableBorrowIssued; }
        if (issued) await (actual ?? throw InvalidMutableInput()).Settlement.Task.ConfigureAwait(false);
        if (mutableRetirementFailure is { } held) ExceptionDispatchInfo.Capture(held).Throw();
        try
        {
            mutableCandidate?.Retire(); mutablePrevious?.Retire(); mutableCharacters?.Retire();
            mutableCandidate = null; mutablePrevious = null; mutableCharacters = null;
            mutableLength = 0;
            actualMutableCleanupProduced = true;
        }
        catch (Exception failure) { mutableRetirementFailure ??= failure; throw; }
    }
    internal void RequireActualProviderRetirement(Task exactCachedClose)
    {
        lock (gate)
        {
            if (!ReferenceEquals(physicalClose, exactCachedClose) || !actualPhysicalCleanupProduced)
                throw InvalidMutableInput();
            if (mutableBudget is not null &&
                (!actualMutableCleanupProduced || mutableRetirementFailure is not null))
                throw InvalidMutableInput();
        }
    }
    private static InvalidOperationException InvalidMutableInput() =>
        new("The actual mutable existing-key producer, output borrow or retirement is unavailable.");

    internal sealed class MutableOutputBorrow : IDisposable
    {
        internal readonly PlatformSecretReadOperation Owner;
        internal MutableOutputBorrow? Parent;
        internal bool Live;
        internal int Thread;
        internal readonly TaskCompletionSource Settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal MutableOutputBorrow(PlatformSecretReadOperation actual) => Owner = actual;
        internal void Admit(MutableOutputBorrow? actualParent)
        { Parent = actualParent; Thread = Environment.CurrentManagedThreadId; Live = true; }
        internal bool IsNullOrWhiteSpace()
        {
            Owner.RequireActualMutableBorrow(this);
            if (Owner.mutableMissing || Owner.mutableLength == 0) return true;
            var value = Owner.mutableCharacters?.Value ?? throw InvalidMutableInput();
            for (var i = 0; i < Owner.mutableLength; i++) if (!char.IsWhiteSpace(value[i])) return false;
            return true;
        }
        internal int GetCanonicalUtf8ByteCount()
        {
            Owner.RequireActualMutableBorrow(this);
            var value = Owner.mutableCharacters?.Value;
            return Encoding.UTF8.GetByteCount(value.AsSpan(0, Owner.mutableLength));
        }
        internal void CopyCanonicalUtf8To(byte[] actualOwnedDestination)
        {
            Owner.RequireActualMutableBorrow(this);
            var characters = Owner.mutableCharacters?.Value;
            var length = Encoding.UTF8.GetByteCount(characters.AsSpan(0, Owner.mutableLength));
            if (actualOwnedDestination.Length != length) throw InvalidMutableInput();
            if (Encoding.UTF8.GetBytes(characters.AsSpan(0, Owner.mutableLength), actualOwnedDestination) != length)
                throw InvalidMutableInput();
        }
        public void Dispose()
        { if (Live) Owner.LeaveActualMutableBorrow(this); }
    }
    private sealed class MutableCharacters
    {
        internal char[]? Value;
        private bool retirementAttempted;
        private Exception? retirementFailure;
        internal void Retire()
        {
            if (retirementAttempted)
            {
                if (retirementFailure is { } held) ExceptionDispatchInfo.Capture(held).Throw();
                return;
            }
            retirementAttempted = true;
            try
            {
                if (Value is { } actual) CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(actual.AsSpan()));
                Value = null;
            }
            catch (Exception failure) { retirementFailure = failure; throw; }
        }
    }
}
