// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed partial class BackgroundSyncCoordinator
{
    // This only joins a reserved local receive turn. It never starts provider
    // sync, replays a queued operation, or changes account health.
    internal async Task<ProviderReplyWatchCheckResult> RunLocalReplyWatchTurnAsync(
        MailSourceLifetimeClaim source,
        Func<Task<ProviderReplyWatchCheckResult>> actualTurn,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(actualTurn);
        if (!MailReplyWatchInput.Claim(source)) return Held();
        cancellationToken.ThrowIfCancellationRequested();

        var gate = accountSyncGates.GetOrAdd(source.AccountId,
            _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return Held();
        Exception? first = null;
        ProviderReplyWatchCheckResult result = Held();
        ProviderAccountWriterLease? owner = null;
        IDisposable? operation = null;
        try
        {
            var beforeLease = (await configurationStore.ListAsync(cancellationToken)
                .ConfigureAwait(false)).FirstOrDefault(account =>
                    string.Equals(account.AccountId, source.AccountId, StringComparison.Ordinal));
            if (CanRunLocalTurn(beforeLease, source, null))
            {
                var originalGeneration = beforeLease!.WriterGeneration!;
                owner = configurationStore.TryAcquireAccountSyncLease(source.AccountId);
                if (owner is not null)
                {
                    // The first read is only a candidate. The writer lease and
                    // this second exact read own actual turn admission.
                    var underLease = (await configurationStore.ListAsync(cancellationToken)
                        .ConfigureAwait(false)).FirstOrDefault(account =>
                            string.Equals(account.AccountId, source.AccountId,
                                StringComparison.Ordinal));
                    if (CanRunLocalTurn(underLease, source, originalGeneration))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        operation = owner.RetainOperation(
                            configurationStore.Writer, source.AccountId);
                        var full = actualTurn() ?? throw new InvalidOperationException(
                            "The local reply-check producer returned no actual task.");
                        result = await full.ConfigureAwait(false);
                        result.Validate();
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

    private static bool CanRunLocalTurn(StoredImapSmtpAccount? account,
        MailSourceLifetimeClaim source, string? originalGeneration) =>
        account is not null &&
        string.Equals(account.AccountId, source.AccountId, StringComparison.Ordinal) &&
        string.Equals(account.AccountIncarnationId,
            source.AccountIncarnationId, StringComparison.Ordinal) &&
        MailReplyWatchInput.GuidN(account.WriterGeneration) &&
        (originalGeneration is null || string.Equals(account.WriterGeneration,
            originalGeneration, StringComparison.Ordinal)) &&
        account.PendingRemoval is null &&
        !AccountConfigurationStore.IsConnectionVerificationHeld(account) &&
        (account.SyncPolicy?.IsEnabled ?? true) &&
        account.Health?.State != SyncHealthState.Paused;

    private static ProviderReplyWatchCheckResult Held() =>
        new(ProviderReplyWatchCheckKind.Held, 0, 0);
}
