// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.Gmail;

namespace Tapal.App.Services;

public sealed partial class BackgroundSyncCoordinator
{
    // A local Sent check joins the existing account gate and writer lifetime.
    // It never starts provider sync, replays Send, or changes account health.
    internal async Task<bool> RunLocalPendingSentTurnAsync(QueueCreationIdentity source,
        Func<Func<Task<bool>>, Task<bool>> actualTurn, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(actualTurn);
        if (source.ProviderKind != MailProviderKind.Gmail ||
            !MailReplyWatchInput.Text(source.AccountId, 16_384) ||
            !MailReplyWatchInput.GuidN(source.AccountIncarnationId)) return false;
        cancellationToken.ThrowIfCancellationRequested();

        var gate = accountSyncGates.GetOrAdd(source.AccountId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return false;
        Exception? first = null;
        var result = false;
        ProviderAccountWriterLease? owner = null;
        IDisposable? operation = null;
        try
        {
            var beforeLease = (await configurationStore.ListAsync(cancellationToken)
                .ConfigureAwait(false)).FirstOrDefault(account =>
                    string.Equals(account.AccountId, source.AccountId, StringComparison.Ordinal));
            if (CanRunLocalPendingSent(beforeLease, source, null))
            {
                var generation = beforeLease!.WriterGeneration!;
                owner = configurationStore.TryAcquireAccountSyncLease(source.AccountId);
                if (owner is not null)
                {
                    var underLease = (await configurationStore.ListAsync(cancellationToken)
                        .ConfigureAwait(false)).FirstOrDefault(account =>
                            string.Equals(account.AccountId, source.AccountId, StringComparison.Ordinal));
                    if (CanRunLocalPendingSent(underLease, source, generation))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        operation = owner.RetainOperation(configurationStore.Writer, source.AccountId);
                        async Task<bool> AccountStillCurrent()
                        {
                            var current = (await configurationStore.ListAsync(cancellationToken)
                                .ConfigureAwait(false)).FirstOrDefault(account =>
                                    string.Equals(account.AccountId, source.AccountId, StringComparison.Ordinal));
                            return CanRunLocalPendingSent(current, source, generation);
                        }
                        var full = actualTurn(AccountStillCurrent) ?? throw new InvalidOperationException(
                            "The original Sent observer returned no actual task.");
                        result = await full.ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception error) { first = error; }
        finally
        {
            try { operation?.Dispose(); }
            catch (Exception error) { first ??= error; }
            if (owner is not null)
                try { await owner.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
            try { gate.Release(); }
            catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result;
    }

    private static bool CanRunLocalPendingSent(StoredImapSmtpAccount? account,
        QueueCreationIdentity source, string? originalGeneration) =>
        account is not null &&
        string.Equals(account.AccountId, source.AccountId, StringComparison.Ordinal) &&
        string.Equals(account.AccountIncarnationId, source.AccountIncarnationId, StringComparison.Ordinal) &&
        account.ProviderProfileId == GmailProvider.Descriptor.Id &&
        account.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer &&
        string.Equals(account.EmailAddress, source.PrimaryAddress, StringComparison.Ordinal) &&
        string.Equals(account.GooglePrincipal?.Issuer, source.PrincipalIssuer, StringComparison.Ordinal) &&
        string.Equals(account.GooglePrincipal?.Subject, source.PrincipalSubject, StringComparison.Ordinal) &&
        account.GooglePrincipal?.IsValid == true &&
        MailReplyWatchInput.GuidN(account.WriterGeneration) &&
        (originalGeneration is null || string.Equals(account.WriterGeneration,
            originalGeneration, StringComparison.Ordinal)) &&
        account.PendingRemoval is null &&
        !AccountConfigurationStore.IsConnectionVerificationHeld(account) &&
        (account.SyncPolicy?.IsEnabled ?? true) &&
        account.Health?.State != SyncHealthState.Paused;
}
