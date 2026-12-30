using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using MailKit.Net.Pop3;
using MailKit.Security;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.Providers.ImapSmtp.Protocol;

public sealed partial class MailKitPop3Gateway : IPop3RawMimeGateway
{
    public Task<IPop3RawMimeSession> OpenRawSessionAsync(ImapSmtpAccountSettings settings, string secret,
        Pop3RawSessionLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (settings.Pop3 is not { } endpoint) throw new InvalidOperationException("POP3 endpoint is not configured.");
        if (settings.Credential is not { } credential || !ValidPopText(settings.AccountId, 4096) ||
            !ValidPopText(endpoint.Host, 4096) || !ValidPopText(credential.UserName, 4096) ||
            endpoint.Port is <= 0 or > 65535 || !Enum.IsDefined(endpoint.Security) || !Enum.IsDefined(credential.Kind))
            throw new ArgumentException("The POP session configuration is unsupported.", nameof(settings));
        var scope = new Pop3RawSessionScope(settings.AccountId, endpoint.Host, endpoint.Port,
            endpoint.Security, credential.Kind, credential.UserName);
        return OpenRawSessionCoreAsync(scope, secret, limits with { }, cancellationToken);
    }

    private static async Task<IPop3RawMimeSession> OpenRawSessionCoreAsync(Pop3RawSessionScope scope,
        string secret, Pop3RawSessionLimits limits, CancellationToken ct)
    {
        Pop3Client? client = null;
        Exception? failure = null;
        try
        {
            client = new Pop3Client();
            await client.ConnectAsync(scope.Host, scope.Port, MailKitSecurityMapper.ToMailKit(scope.Security), ct).ConfigureAwait(false);
            MailKitSecurityMapper.RequireSecureConnection(client.IsSecure, client.IsEncrypted);
            if (scope.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer)
                await client.AuthenticateAsync(new SaslMechanismOAuth2(scope.Principal, secret), ct).ConfigureAwait(false);
            else
                await client.AuthenticateAsync(scope.Principal, secret, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var session = new Pop3RawSession(client, scope, limits);
            client = null;
            return session;
        }
        catch (Exception error) { failure = error; }
        finally
        {
            if (client is not null)
            {
                try { client.Dispose(); }
                catch (Exception error) { failure ??= error; }
            }
        }
        ExceptionDispatchInfo.Capture(failure!).Throw();
        throw new InvalidOperationException("The POP session could not be opened.");
    }

    private static bool ValidPopText(string? value, int maximumCharacters)
    {
        if (value is null || value.Length == 0 || value.Length > maximumCharacters || string.IsNullOrWhiteSpace(value)) return false;
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsControl(value[index])) return false;
            if (char.IsHighSurrogate(value[index]))
            { if (++index >= value.Length || !char.IsLowSurrogate(value[index])) return false; }
            else if (char.IsLowSurrogate(value[index])) return false;
        }
        return true;
    }

    private sealed class Pop3RawSession : IPop3RawMimeSession
    {
        private readonly Pop3Client client;
        private readonly Pop3RawSessionScope scope;
        private readonly Pop3RawSessionLimits limits;
        private readonly object identity = new();
        private readonly SemaphoreSlim gate = new(1, 1);
        private readonly CancellationTokenSource lifetime = new();
        private readonly TaskCompletionSource disposal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HashSet<int> fetched = [];
        private IReadOnlyList<Pop3RawTarget>? selected;
        private bool discoveryStarted;
        private bool faulted;
        private long returnedRawBytes;
        private int closing;

        internal Pop3RawSession(Pop3Client client, Pop3RawSessionScope scope, Pop3RawSessionLimits limits)
        { this.client = client; this.scope = scope; this.limits = limits; }

        public Pop3RawSessionScope Scope
        { get { ObjectDisposedException.ThrowIf(Volatile.Read(ref closing) != 0, this); return scope; } }

        private void Enter()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref closing) != 0, this);
            if (!gate.Wait(0)) throw new InvalidOperationException("A POP session operation is already active.");
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref closing) != 0, this);
                if (faulted) throw new InvalidOperationException("The POP session needs to be reopened and rediscovered.");
            }
            catch { gate.Release(); throw; }
        }

        public async Task<Pop3RawDiscovery> DiscoverAsync(CancellationToken cancellationToken)
        {
            Enter();
            try
            {
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
                var ct = operation.Token;
                ct.ThrowIfCancellationRequested();
                if (discoveryStarted) throw new InvalidOperationException("POP discovery has already been requested for this session.");
                discoveryStarted = true;
                if (!client.IsConnected || !client.IsAuthenticated) throw new IOException("The POP session is no longer connected.");
                var count = client.Count;
                if (count < 0) return Hold(Pop3RawDiscoveryKind.Invalid, null);
                if (count > limits.MaximumMaildropEntries) return Hold(Pop3RawDiscoveryKind.ResourceLimit, count);
                if (!client.SupportsUids) return Hold(Pop3RawDiscoveryKind.UidlUnsupported, count);
                // The library may buffer this response before returning it.
                // Count admission and checks below do not bound that buffering.
                IList<string> uidls;
                try { uidls = await client.GetMessageUidsAsync(ct).ConfigureAwait(false); }
                catch (NotSupportedException) { ct.ThrowIfCancellationRequested(); return Hold(Pop3RawDiscoveryKind.UidlUnsupported, count); }
                ct.ThrowIfCancellationRequested();
                if (uidls is null || uidls.Count != count) return Hold(Pop3RawDiscoveryKind.Invalid, count);
                var unique = new HashSet<string>(StringComparer.Ordinal);
                var retained = new string[count];
                var characters = 0;
                for (var index = 0; index < count; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    var uidl = uidls[index];
                    if (uidl is null) return Hold(Pop3RawDiscoveryKind.Invalid, count);
                    if (uidl.Length > limits.MaximumUidlCharacters)
                        return Hold(Pop3RawDiscoveryKind.ResourceLimit, count);
                    // Conservative opaque text policy, not an RFC grammar claim.
                    if (!ValidPopText(uidl, limits.MaximumUidlCharacters)) return Hold(Pop3RawDiscoveryKind.Invalid, count);
                    if (uidl.Length > limits.MaximumAggregateUidlCharacters - characters)
                        return Hold(Pop3RawDiscoveryKind.ResourceLimit, count);
                    characters += uidl.Length;
                    if (!unique.Add(uidl)) return Hold(Pop3RawDiscoveryKind.Invalid, count);
                    retained[index] = uidl;
                }
                if (uidls.Count != count) return Hold(Pop3RawDiscoveryKind.Invalid, count);
                var start = Math.Max(0, count - limits.MaximumSelectedTargets);
                var targets = new Pop3RawTarget[count - start];
                for (var index = start; index < count; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    targets[index - start] = new Pop3RawTarget(identity, scope, index, retained[index]);
                }
                ct.ThrowIfCancellationRequested();
                selected = Array.AsReadOnly(targets);
                return new(Pop3RawDiscoveryKind.Complete, count, selected);
            }
            catch { faulted = true; throw; }
            finally { gate.Release(); }
        }

        private Pop3RawDiscovery Hold(Pop3RawDiscoveryKind kind, int? count)
        {
            faulted = true;
            selected = null;
            return new(kind, count, Array.Empty<Pop3RawTarget>());
        }

        public async Task<Pop3RawMimeContent> FetchRawAsync(Pop3RawTarget target, CancellationToken cancellationToken)
        {
            Enter();
            byte[]? bytes = null;
            Stream? source = null;
            Exception? failure = null;
            try
            {
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
                var ct = operation.Token;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    ArgumentNullException.ThrowIfNull(target);
                    if (selected is null || !ReferenceEquals(target.Owner, identity) || target.Scope != scope ||
                        !selected.Any(item => ReferenceEquals(item, target)))
                        throw new InvalidOperationException("The POP target does not belong to this session's complete discovery.");
                    if (!fetched.Add(target.Index)) throw new InvalidOperationException("The POP target has already been requested in this session.");
                    if (!client.IsConnected || !client.IsAuthenticated) throw new IOException("The POP session is no longer connected.");
                    var remaining = limits.MaximumSessionRawBytes - returnedRawBytes;
                    if (remaining <= 0) throw new InvalidDataException("The POP session raw byte limit has been reached.");
                    // No repeated UID lookup is presented as a fresh wire check:
                    // the target belongs to this exact authenticated connection.
                    source = await client.GetStreamAsync(target.Index, headersOnly: false, cancellationToken: ct).ConfigureAwait(false);
                    bytes = await MailKitRawMessageCapture.ReadAsync(source, (int)Math.Min(limits.MaximumRawBytes, remaining), ct).ConfigureAwait(false);
                    var completedSource = source;
                    source = null;
                    await completedSource.DisposeAsync().ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }
                catch (Exception error) { failure = error; }
                finally
                {
                    if (source is not null)
                    {
                        try { await source.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception error) { failure ??= error; }
                    }
                }
                if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
                ct.ThrowIfCancellationRequested();
                if (bytes is null) throw new InvalidDataException("The POP raw stream was not captured.");
                var result = new Pop3RawMimeContent(target, bytes);
                returnedRawBytes += bytes.Length;
                bytes = null;
                return result;
            }
            catch { faulted = true; throw; }
            finally
            {
                if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
                gate.Release();
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref closing, 1) == 0) _ = DisposeCoreAsync();
            return new ValueTask(disposal.Task);
        }

        private async Task DisposeCoreAsync()
        {
            Exception? failure = null;
            try
            {
                try { lifetime.Cancel(); } catch (Exception error) { failure = error; }
                await gate.WaitAsync().ConfigureAwait(false);
                try { client.Dispose(); } catch (Exception error) { failure ??= error; }
                selected = null;
                fetched.Clear();
                try { lifetime.Dispose(); } catch (Exception error) { failure ??= error; }
                // Gate is retained in the disposed object. A concurrent Enter
                // that passed its first closing check still safely sees closing.
                gate.Release();
                if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
                disposal.TrySetResult();
            }
            catch (Exception error) { disposal.TrySetException(error); }
        }
    }
}
