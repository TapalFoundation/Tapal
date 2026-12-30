// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Chat.Matrix;
using Innvt.Framework.Core.Lifetime;
using Innvt.Framework.Core.Transport;
using Innvt.Framework.Abstractions.Security;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Services;

/// <summary>One explicit UI consent, revoked before route/account/editor callbacks.</summary>
internal sealed class PeerMatrixConsent
{
    private int active = 1;
    public bool IsCurrent => Volatile.Read(ref active) != 0;
    public void Revoke() => Volatile.Write(ref active, 0);
    public void RequireCurrent()
    {
        if (!IsCurrent) throw new InvalidOperationException("The original peer account consent is no longer current.");
    }
}

/// <summary>Known native outcome followed by failed original physical or caller settlement.</summary>
internal sealed class PeerMatrixCredentialRetirementException(SecureStorageRemovalResult? actual, Exception failure)
    : IOException("The original credential outcome is known, but its cleanup or caller settlement needs review.", failure)
{
    public SecureStorageRemovalResult? ActualResult { get; } = actual;
}

/// <summary>
/// Product native-secret and transport composition. There is no background poller,
/// login, key rotation, name-only deletion, provider registration or crypto owner.
/// The caller's existing full local-action Task owns each complete operation.
/// Failed actual physical retirements stay in this factory and prevent dependency retirement.
/// </summary>
public sealed class PeerMatrixAccountSessions(ISecretStore secretStore, Func<HttpClient> createClient)
{
    private readonly object gate = new();
    private readonly HashSet<OperationLoan> physicalLoans = new(ReferenceEqualityComparer.Instance);
    public bool IsPhysicallyQuiescent { get { lock (gate) return physicalLoans.Count == 0; } }

    internal Task<T> WithCandidateAsync<T>(PeerChatAccountDraft account, string token, PeerMatrixConsent consent,
        Func<IMatrixAuthenticatedSessionOwner, Task<T>> operation, CancellationToken cancellationToken) =>
        WithSessionAsync(LocalPeerChatInput.Capture(account), CaptureToken(token), null, consent,
            new Dictionary<string, PeerChatEncryptionState>(StringComparer.Ordinal), allowPlaintextSend: false, operation, cancellationToken);

    internal Task<T> WithStoredAsync<T>(PeerChatAccountSnapshot account, PeerMatrixConsent consent,
        IReadOnlyDictionary<string, PeerChatEncryptionState> roomStates,
        Func<IMatrixAuthenticatedSessionOwner, Task<T>> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.RemovedAtUtc is not null) throw new InvalidOperationException("The original peer account was removed.");
        return WithSessionAsync(LocalPeerChatInput.Capture(account.Provider), null, CredentialName(account.Version.Source),
            consent, roomStates, allowPlaintextSend: false, operation, cancellationToken);
    }

    internal Task<T> WithStoredPlaintextSendAsync<T>(PeerChatAccountSnapshot account, PeerMatrixConsent consent,
        IReadOnlyDictionary<string, PeerChatEncryptionState> roomStates,
        Func<IMatrixAuthenticatedSessionOwner, Task<T>> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.RemovedAtUtc is not null) throw new InvalidOperationException("The original peer account was removed.");
        return WithSessionAsync(LocalPeerChatInput.Capture(account.Provider), null, CredentialName(account.Version.Source),
            consent, roomStates, allowPlaintextSend: true, operation, cancellationToken);
    }

    /// <summary>
    /// The existing local removal action owns this native-only operation. Its exact
    /// selected account and separate reviewed consent bind the name; the provider's
    /// actual read binds the entry. No HTTP session or name-only deletion is created.
    /// </summary>
    internal async Task<SecureStorageRemovalResult?> ForgetWithOriginalCredentialRetirementAsync(
        PeerChatAccountVersion expected, PeerMatrixConsent cleanupConsent,
        Func<Task<PeerChatMutationResult>> forgetOriginal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cleanupConsent);
        ArgumentNullException.ThrowIfNull(forgetOriginal);
        expected = LocalPeerChatInput.Capture(expected);
        var name = CredentialName(expected.Source);
        cleanupConsent.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
        var loan = RetainOperation(requireQuiescent: true); // Admission only; never test against our own loan.
        IConditionalSecureStorageRemoval? removal = null;
        string? originalValue = null;
        SecureStorageRemovalResult? actual = null; Exception? first = null;
        try
        {
            var read = PlatformSecretReadAccess.Reserve(secretStore, name);
            loan.Resources.Retain(read);
            originalValue = await read.ReadObservedAsync(cancellationToken).ConfigureAwait(false);
            cleanupConsent.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
            if (!read.CanObserveConditionalRemoval)
                throw new PlatformNotSupportedException("This device has no qualified original credential removal interval.");
            if (originalValue is not null)
            {
                removal = PlatformSecretReadAccess.ReserveRemoval(secretStore, read, name,
                    originalValue, cleanupConsent.RequireCurrent);
                loan.Resources.Retain(removal); // Unstarted child in original custody before local SQL.
            }
            // The host invokes this full Task on its original UI actor, preserves
            // its real SQL ACK before callbacks, and rechecks the captured choice.
            cleanupConsent.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
            var removed = await forgetOriginal().ConfigureAwait(false);
            if (removed.Disposition == PeerChatMutationDisposition.Acknowledged)
            {
                if (!IsOriginalRemovedAccountAcknowledgement(expected, removed))
                    throw new InvalidDataException("The original local account removal receipt is unavailable.");
                cleanupConsent.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
                actual = removal is null ? SecureStorageRemovalResult.Missing :
                    await removal.RemoveAsync(cancellationToken).ConfigureAwait(false);
            }
            // Changed/failed/uncertain local writes never start the native child.
        }
        catch (Exception error) { first = error; }
        finally
        {
            actual ??= removal?.ActualResult; // Genuine native ACK survives later physical failure.
            originalValue = null;
            try { await loan.CloseAsync().ConfigureAwait(false); }
            catch (Exception error) { first = Combine(first, error); }
        }
        if (first is not null)
        {
            if (actual is { } known) throw new PeerMatrixCredentialRetirementException(known, first);
            ExceptionDispatchInfo.Capture(first).Throw();
        }
        return actual; // Only after original actual producer and whole physical loan settle.
    }

    internal static bool IsOriginalRemovedAccountAcknowledgement(PeerChatAccountVersion expected,
        PeerChatMutationResult removed) => removed.Disposition == PeerChatMutationDisposition.Acknowledged &&
        removed.Store is { } store && store.OriginalStoreEpoch == expected.Source.OriginalStoreEpoch &&
        store.StoreNamespace == expected.Source.StoreNamespace && removed.Account is { RemovedAtUtc: not null } account &&
        account.Version.Source == expected.Source && account.Version.Revision == checked(expected.Revision + 1);

    private async Task<T> WithSessionAsync<T>(PeerChatAccountDraft account, string? candidate, string? keyName,
        PeerMatrixConsent consent, IReadOnlyDictionary<string, PeerChatEncryptionState> roomStates,
        bool allowPlaintextSend, Func<IMatrixAuthenticatedSessionOwner, Task<T>> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        consent.RequireCurrent();
        var loan = RetainOperation(); // Strong physical custody before secret/transport acquisition.
        Session? session = null;
        T result = default!; Exception? first = null;
        try
        {
            session = new Session(account, candidate, keyName, consent, roomStates, loan, secretStore, createClient, allowPlaintextSend);
            result = await operation(session).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested(); consent.RequireCurrent();
        }
        catch (Exception error) { first = error; }
        finally
        {
            if (session is not null)
                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first = Combine(first, error); }
            else
                try { await loan.CloseAsync().ConfigureAwait(false); }
                catch (Exception error) { first = Combine(first, error); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        cancellationToken.ThrowIfCancellationRequested(); consent.RequireCurrent();
        return result;
    }

    internal async Task RememberVerifiedCredentialAsync(PeerChatAccountReference original, string token,
        PeerMatrixConsent consent, CancellationToken cancellationToken)
    {
        var name = CredentialName(original); token = CaptureToken(token);
        consent.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
        var loan = RetainOperation(); Exception? first = null;
        try
        {
            // Create-only native owner: an existing winner is never overwritten or deleted.
            var creation = PlatformSecretCreationAccess.Reserve(secretStore, name);
            loan.Resources.Retain(creation);
            consent.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
            var stored = await creation.CreateAsync(token, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(stored, token, StringComparison.Ordinal))
                throw new InvalidOperationException("The original peer credential already has a different native value.");
            consent.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception error) { first = error; }
        finally
        {
            token = string.Empty;
            try { await loan.CloseAsync().ConfigureAwait(false); }
            catch (Exception error) { first = Combine(first, error); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        consent.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
    }

    private OperationLoan RetainOperation(bool requireQuiescent = false)
    {
        lock (gate)
        {
            if (requireQuiescent && physicalLoans.Count != 0)
                throw new InvalidOperationException("The original peer session resources have not retired.");
            var loan = new OperationLoan(this, ProfileMutationDomain.CurrentPhysicalResources);
            physicalLoans.Add(loan);
            return loan;
        }
    }
    private void ConfirmPhysicalRetirement(OperationLoan loan) { lock (gate) physicalLoans.Remove(loan); }
    private static string CredentialName(PeerChatAccountReference original)
    {
        original = LocalPeerChatInput.Capture(original);
        return $"tapal.peer.matrix.{original.OriginalStoreEpoch}.{original.StoreNamespace}.{original.AccountId}.{original.Incarnation}";
    }
    private static string CaptureToken(string token)
    {
        // HTTP bearer syntax and credential budget, distinct from shared display-text validation.
        if (token is not { Length: > 0 and <= 8192 } || token.Any(c => c is < '!' or > '~'))
            throw new ArgumentException("Supply the original Matrix session token without whitespace.", nameof(token));
        return token;
    }
    private static Exception Combine(Exception? first, Exception next) => first is null ? next :
        ReferenceEquals(first, next) ? first : new AggregateException("Peer account operation and cleanup did not settle cleanly.", first, next);

    private sealed class OperationLoan
    {
        private readonly PeerMatrixAccountSessions owner;
        private readonly ProfilePhysicalResourceLoan? parent;
        public ProfilePhysicalResourceLoan Resources { get; }
        public OperationLoan(PeerMatrixAccountSessions owner, ProfilePhysicalResourceLoan? parent)
        {
            this.owner = owner; this.parent = parent;
            Resources = new(_ => { });
            parent?.Retain(Resources); // Original incoming parent, when one actually exists.
        }
        public async Task CloseAsync()
        {
            if (parent is not null) await parent.RetireAsync(Resources).ConfigureAwait(false);
            else await Resources.DisposeAsync().ConfigureAwait(false);
            owner.ConfirmPhysicalRetirement(this); // Never reached on failed/unknown physical close.
        }
    }

    private sealed class ClientLoan(Func<HttpClient> factory) : IAsyncDisposable
    {
        private HttpClient? actual;
        public HttpClient Create() => actual = factory() ?? throw new InvalidOperationException("The original peer transport was not created.");
        public ValueTask DisposeAsync() { actual?.Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class Session : IMatrixAuthenticatedSessionOwner, IMatrixRequestScope
    {
        private static readonly AsyncLocal<InvocationMarker<Session>?> current = new();
        private readonly object gate = new();
        private readonly TaskCompletionSource binding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource unknownOperation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly OperationLoan loan;
        private readonly ISecretStore store;
        private readonly Func<HttpClient> createClient;
        private readonly PeerMatrixConsent consent;
        private readonly IReadOnlyDictionary<string, PeerChatEncryptionState> roomStates;
        private readonly string? keyName;
        private readonly Uri endpoint;
        private readonly bool allowPlaintextSend;
        private string? token;
        private HttpClient? client;
        private bool entered, closed;
        private Task? actual, close;
        public PeerChatAccountDraft OriginalAccount { get; }
        public object OriginalSessionScope { get; } = new();

        public Session(PeerChatAccountDraft account, string? candidate, string? keyName, PeerMatrixConsent consent,
            IReadOnlyDictionary<string, PeerChatEncryptionState> roomStates, OperationLoan loan, ISecretStore store, Func<HttpClient> createClient, bool allowPlaintextSend = false)
        {
            OriginalAccount = account; endpoint = new(account.Endpoint); token = candidate; this.keyName = keyName;
            this.consent = consent; this.loan = loan; this.store = store; this.createClient = createClient; this.allowPlaintextSend = allowPlaintextSend;
            // Copy only the bounded original UI publication; no callback query or inferred encryption state.
            if (roomStates.Count > LocalPeerChatInput.MaximumPageSize) throw new ArgumentException("The room-state publication is too large.");
            var copy = new Dictionary<string, PeerChatEncryptionState>(StringComparer.Ordinal);
            foreach (var item in roomStates)
            {
                if (copy.Count == LocalPeerChatInput.MaximumPageSize || !Enum.IsDefined(item.Value))
                    throw new ArgumentException("The original room-state publication is unavailable.");
                LocalPeerChatInput.Identity(item.Key); copy.Add(item.Key, item.Value);
            }
            this.roomStates = copy;
        }
        public Task<T> RunAsync<T>(PeerChatAccountDraft expectedAccount, object expectedSessionScope,
            Func<IMatrixRequestScope, CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(operation);
            lock (gate)
            {
                if (closed || entered || expectedAccount != OriginalAccount || !ReferenceEquals(expectedSessionScope, OriginalSessionScope))
                    throw new InvalidOperationException("The exact original peer session is closed, stale or already entered.");
                consent.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested(); entered = true;
            }
            try
            {
                var task = RunCoreAsync(operation, cancellationToken);
                lock (gate) actual = task;
                return task; // Exact full native-read/HTTP/response/marker Task, never an ExecutionTask proxy.
            }
            finally { binding.TrySetResult(); }
        }
        private async Task<T> RunCoreAsync<T>(Func<IMatrixRequestScope, CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
        {
            var prior = current.Value; var marker = new InvocationMarker<Session>(this);
            T result = default!; Exception? first = null;
            try
            {
                current.Value = marker;
                RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
                if (keyName is not null)
                {
                    var read = PlatformSecretReadAccess.Reserve(store, keyName);
                    loan.Resources.Retain(read);
                    token = CaptureToken(await read.ReadAsync(cancellationToken).ConfigureAwait(false) ??
                        throw new InvalidOperationException("The original peer session credential is unavailable."));
                }
                RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
                var transport = new ClientLoan(createClient); loan.Resources.Retain(transport);
                client = transport.Create();
                RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
                var child = operation(this, cancellationToken);
                if (child is null)
                {
                    // A missing declared Task cannot prove that callback-started work ended.
                    // The original full caller and physical loan remain held, without a substitute receipt.
                    await unknownOperation.Task.ConfigureAwait(false);
                    throw new InvalidOperationException("The original peer operation has no confirmed Task.");
                }
                result = await child.ConfigureAwait(false);
                RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception error) { first = error; }
            finally
            {
                marker.End();
                try { current.Value = prior; } catch (Exception error) { first = Combine(first, error); }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        public void RequireCurrent()
        {
            consent.RequireCurrent();
            lock (gate) if (closed) throw new InvalidOperationException("The original peer request scope is closed.");
        }
        public PeerChatEncryptionState ReadRoomEncryption(string providerRoomId)
        {
            RequireCurrent();
            return roomStates.TryGetValue(providerRoomId, out var state) ? state : PeerChatEncryptionState.Unknown;
        }
        public async Task<HttpResponseMessage> SendHeadersAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
            if (request.RequestUri is not { IsAbsoluteUri: true } uri ||
                uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
                !string.Equals(uri.IdnHost, endpoint.IdnHost, StringComparison.OrdinalIgnoreCase) || uri.Port != endpoint.Port ||
                !uri.AbsolutePath.StartsWith(endpoint.AbsolutePath.TrimEnd('/') + "/_matrix/client/", StringComparison.Ordinal))
                throw new InvalidOperationException("The peer bearer request does not target its original selected homeserver.");
            var isAllowedPut = allowPlaintextSend && request.Method == HttpMethod.Put &&
                uri.AbsolutePath.Contains("/_matrix/client/v3/rooms/", StringComparison.Ordinal) &&
                uri.AbsolutePath.Contains("/send/m.room.message/", StringComparison.Ordinal);
            if (request.Method != HttpMethod.Get && !isAllowedPut)
                throw new InvalidOperationException("The peer bearer request method is not permitted for this session scope.");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? throw new InvalidOperationException("The original peer credential is unavailable."));
            var response = await ObservedHttpResponseAdmission.SendHeadersAsync(client ?? throw new InvalidOperationException("The original peer transport is unavailable."), request, cancellationToken).ConfigureAwait(false);
            try { RequireCurrent(); cancellationToken.ThrowIfCancellationRequested(); return response; }
            catch (Exception original)
            {
                try { response.Dispose(); }
                catch (Exception cleanup) { throw Combine(original, cleanup); }
                throw;
            }
        }
        public ValueTask DisposeAsync()
        {
            if (current.Value?.IsActiveFor(this) == true) throw new InvalidOperationException("A peer request cannot join its own encompassing close.");
            lock (gate)
            {
                closed = true;
                if (!entered) binding.TrySetResult();
                return new(close ??= CloseAsync());
            }
        }
        private async Task CloseAsync()
        {
            Exception? first = null;
            try
            {
                await binding.Task.ConfigureAwait(false);
                Task? captured; lock (gate) captured = actual;
                if (captured is not null) try { await captured.ConfigureAwait(false); } catch (Exception error) { first = error; }
            }
            catch (Exception error) { first = error; }
            finally
            {
                token = null; client = null;
                try { await loan.CloseAsync().ConfigureAwait(false); }
                catch (Exception error) { first = Combine(first, error); }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }
}
