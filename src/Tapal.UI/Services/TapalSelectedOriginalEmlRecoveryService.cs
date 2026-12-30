// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;

namespace Tapal.App.Services;

public sealed record SelectedOriginalEmlWitness(
    string AccountId,
    string MessageId,
    string MessageIncarnationToken0084,
    string RawMimeKey,
    bool IsLegacyPlaintext);

public sealed record SelectedOriginalEmlRecoveryResult(
    bool IsPublished,
    long BytesWritten,
    string? Sha256Hex,
    bool PreservedLegacyPlaintextCustody,
    string RedactedStatus);

public sealed record LoadedMboxRowWitness(
    string AccountId,
    string AccountIncarnationId,
    string MessageId,
    string MessageIncarnationToken0084,
    string RawSourceWitness,
    bool IsLoaded);

public sealed record LoadedResultsMboxCohortPlan(
    bool IsAdmitted,
    int FrozenLoadedCount,
    int UnloadedCount,
    bool PreservesLoadedResultsScopeOnly,
    string? UnloadedWarning,
    string? RefusalReason);

/// <summary>
/// Bounded selected-original EML recovery (<c>L1973</c>, <c>L3217</c>) and frozen loaded-results
/// MBOX cohort planner (<c>L3222</c>), enforcing owner-only 0600 atomic no-overwrite publication.
/// </summary>
public sealed class TapalSelectedOriginalEmlRecoveryService
{
    public const long DefaultRecoveryCeilingBytes = 64L * 1024L * 1024L;
    public const long HardMaxRecoveryCeilingBytes = 256L * 1024L * 1024L;

    public Task<SelectedOriginalEmlRecoveryResult> RecoverToPrivateFileAsync(
        SelectedOriginalEmlWitness capturedWitness,
        SelectedOriginalEmlWitness currentStoreWitness,
        Stream sourceRawStream,
        string destinationFilePath,
        long? configuredCeilingBytes,
        CancellationToken cancellationToken) =>
        RecoverToPrivateFileCoreAsync(
            capturedWitness,
            currentStoreWitness,
            sourceRawStream,
            destinationFilePath,
            configuredCeilingBytes,
            publicationGate: null,
            canPublish: null,
            beforeMove: null,
            afterMove: null,
            cancellationToken);

    public Task<SelectedOriginalEmlRecoveryResult> RecoverToPrivateFileGuardedAsync(
        SelectedOriginalEmlWitness capturedWitness,
        SelectedOriginalEmlWitness currentStoreWitness,
        Stream sourceRawStream,
        string destinationFilePath,
        long? configuredCeilingBytes,
        object publicationGate,
        Func<bool> canPublish,
        Action? beforeMove = null,
        Action? afterMove = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publicationGate);
        ArgumentNullException.ThrowIfNull(canPublish);
        return RecoverToPrivateFileCoreAsync(
            capturedWitness,
            currentStoreWitness,
            sourceRawStream,
            destinationFilePath,
            configuredCeilingBytes,
            publicationGate,
            canPublish,
            beforeMove,
            afterMove,
            cancellationToken);
    }

    private static async Task<SelectedOriginalEmlRecoveryResult> RecoverToPrivateFileCoreAsync(
        SelectedOriginalEmlWitness capturedWitness,
        SelectedOriginalEmlWitness currentStoreWitness,
        Stream sourceRawStream,
        string destinationFilePath,
        long? configuredCeilingBytes,
        object? publicationGate,
        Func<bool>? canPublish,
        Action? beforeMove,
        Action? afterMove,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(capturedWitness);
        ArgumentNullException.ThrowIfNull(currentStoreWitness);
        ArgumentNullException.ThrowIfNull(sourceRawStream);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFilePath);

        cancellationToken.ThrowIfCancellationRequested();

        // Refuse by-ID fallback: account, message, 0084 incarnation token, and raw key must all match.
        if (string.IsNullOrWhiteSpace(capturedWitness.AccountId) ||
            string.IsNullOrWhiteSpace(capturedWitness.MessageId) ||
            string.IsNullOrWhiteSpace(capturedWitness.MessageIncarnationToken0084) ||
            string.IsNullOrWhiteSpace(capturedWitness.RawMimeKey) ||
            !string.Equals(capturedWitness.AccountId, currentStoreWitness.AccountId, StringComparison.Ordinal) ||
            !string.Equals(capturedWitness.MessageId, currentStoreWitness.MessageId, StringComparison.Ordinal) ||
            !string.Equals(capturedWitness.MessageIncarnationToken0084, currentStoreWitness.MessageIncarnationToken0084, StringComparison.Ordinal) ||
            !string.Equals(capturedWitness.RawMimeKey, currentStoreWitness.RawMimeKey, StringComparison.Ordinal))
        {
            return new(false, 0, null, currentStoreWitness.IsLegacyPlaintext,
                "Original message witness changed or no longer matches the selected message.");
        }

        if (File.Exists(destinationFilePath))
        {
            return new(false, 0, null, currentStoreWitness.IsLegacyPlaintext,
                "Destination already exists; no-overwrite protection preserved the existing file.");
        }

        var ceiling = Math.Clamp(
            configuredCeilingBytes ?? DefaultRecoveryCeilingBytes,
            1L,
            HardMaxRecoveryCeilingBytes);

        var parentDir = Path.GetDirectoryName(Path.GetFullPath(destinationFilePath));
        if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
        {
            return new(false, 0, null, currentStoreWitness.IsLegacyPlaintext,
                "Export directory is unavailable.");
        }

        var tempPath = Path.Combine(parentDir, $".tapal-eml-{Guid.NewGuid():N}.tmp");
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            long total = 0;

            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true))
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                while (true)
                {
                    var read = await sourceRawStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                    if (total > ceiling)
                    {
                        return new(false, 0, null, currentStoreWitness.IsLegacyPlaintext,
                            "Message exceeds the bounded recovery size ceiling; no partial file was published.");
                    }

                    hasher.AppendData(buffer, 0, read);
                    await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }

                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (total == 0)
            {
                return new(false, 0, null, currentStoreWitness.IsLegacyPlaintext,
                    "Message source is empty; no partial file was published.");
            }

            if (publicationGate is not null)
            {
                lock (publicationGate)
                {
                    if (canPublish is not null && !canPublish())
                    {
                        return new(false, 0, null, currentStoreWitness.IsLegacyPlaintext,
                            "Original EML publication gate closed before commit; no partial file was published.");
                    }

                    if (File.Exists(destinationFilePath))
                    {
                        return new(false, 0, null, currentStoreWitness.IsLegacyPlaintext,
                            "Destination appeared concurrently; no-overwrite protection preserved it.");
                    }

                    beforeMove?.Invoke();
                    File.Move(tempPath, destinationFilePath, overwrite: false);
                    afterMove?.Invoke();
                }
            }
            else
            {
                if (File.Exists(destinationFilePath))
                {
                    return new(false, 0, null, currentStoreWitness.IsLegacyPlaintext,
                        "Destination appeared concurrently; no-overwrite protection preserved it.");
                }

                beforeMove?.Invoke();
                File.Move(tempPath, destinationFilePath, overwrite: false);
                afterMove?.Invoke();
            }

            var shaHex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            return new(true, total, shaHex, currentStoreWitness.IsLegacyPlaintext,
                "Original EML export completed privately.");
        }
        catch (OperationCanceledException)
        {
            return new(false, 0, null, currentStoreWitness.IsLegacyPlaintext,
                "Original EML export was canceled before publication; no partial file was published.");
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }
        }
    }

    public LoadedResultsMboxCohortPlan EvaluateLoadedResultsMboxCohortExport(
        IReadOnlyList<LoadedMboxRowWitness> rows,
        bool requestsFullAccountExport)
    {
        ArgumentNullException.ThrowIfNull(rows);

        if (requestsFullAccountExport)
        {
            return new(false, 0, 0, PreservesLoadedResultsScopeOnly: false, null,
                "complete_account_mbox_export_unapproved");
        }

        var loaded = rows.Where(r => r.IsLoaded).ToList();
        var unloadedCount = rows.Count - loaded.Count;
        if (loaded.Count == 0)
        {
            return new(false, 0, unloadedCount, true, null, "no_loaded_rows_available");
        }

        foreach (var row in loaded)
        {
            if (string.IsNullOrWhiteSpace(row.AccountId) ||
                string.IsNullOrWhiteSpace(row.AccountIncarnationId) ||
                string.IsNullOrWhiteSpace(row.MessageId) ||
                string.IsNullOrWhiteSpace(row.MessageIncarnationToken0084) ||
                string.IsNullOrWhiteSpace(row.RawSourceWitness))
            {
                return new(false, 0, unloadedCount, true, null, "missing_account_or_message_incarnation_witness");
            }
        }

        var warning = unloadedCount > 0
            ? $"{unloadedCount} unloaded message(s) excluded from current-view MBOX export."
            : null;
        return new(true, loaded.Count, unloadedCount, true, warning, null);
    }
}
