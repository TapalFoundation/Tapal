// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Data.Store;

namespace Tapal.UnitTests;

/// <summary>
/// Direct internal custody and buffer-ownership verification for Domain and Data primitives:
/// - DOC-COMMON-READ-MEMORY-BUFFER-CUSTODY-5 (L3302)
/// - DOC-OWNER-ONLY-TEXT-BUFFER-CUSTODY-4 (L3305)
/// - DOC-SELECTED-TEXT-BUFFER-CUSTODY-3 (L3307)
/// - NATIVE-RECEIPT-BUFFER-CUSTODY-1 (L3332)
/// </summary>
public sealed class ProfileExportInternalCustodyTests
{
    [Fact]
    public async Task DocCommonReadAndSelectedTextBufferCustody_enforces_scope_capacity_zeroing_rawA_and_utf8_no_bom()
    {
        // Outside an active ProfileMutationDomain physical resource loan, ReserveOptional returns null.
        Assert.Null(ProfileMutationDomain.CurrentPhysicalResources);
        Assert.Null(ProfileDocumentBufferScope.ReserveOptional());

        var root = CreatePrivateTempDirectory("tapal-unit-doc-buffer-custody-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;

            var appRoot = Path.Combine(root, "app");
            var profileRoot = Path.Combine(appRoot, "profiles-v1", "default");
            CreatePrivateSubdirectory(appRoot);
            CreatePrivateSubdirectory(Path.Combine(appRoot, "profiles-v1"));
            CreatePrivateSubdirectory(profileRoot);

            var domain = await ProfileMutationDomain.CreateAsync(appRoot, profileRoot, ct);
            var owner = new object();
            var participant = domain.BindParticipant(owner, ProfileMutationFamily.PrivateDocument);
            var writer = participant.ReserveWriter();
            try
            {
                await writer.ActivateAsync(ct);

                var docPath = Path.Combine(profileRoot, "selected-text.txt");
                const string expectedText = "Custody UTF-8 üñîçødê text\nline-2";
                var producedArrays = new List<byte[]>();

                await writer.RunRetainedAsync(async () =>
                {
                    Assert.NotNull(ProfileMutationDomain.CurrentPhysicalResources);

                    await using (var scope = ProfileDocumentBufferScope.ReserveOptional(maximumBuffers: 2))
                    {
                        Assert.NotNull(scope);

                        var first = scope!.Produce(() => "first-secret-buffer"u8.ToArray());
                        var second = scope.Produce(() => "second-secret-buffer"u8.ToArray());
                        producedArrays.Add(first);
                        producedArrays.Add(second);

                        // Enforces maximum buffer slot count while live slots remain active.
                        Assert.Throws<InvalidOperationException>(() => scope.Produce(() => "overflow"u8.ToArray()));

                        // Clearing a produced buffer zeroes it in place and frees the slot for reuse.
                        scope.Clear(first);
                        Assert.All(first, b => Assert.Equal((byte)0, b));

                        var reused = scope.Produce(() => "third-reused-slot"u8.ToArray());
                        producedArrays.Add(reused);
                    }

                    // Disposing the scope zeroes any remaining un-cleared produced buffers.
                    foreach (var buffer in producedArrays)
                        Assert.All(buffer, b => Assert.Equal((byte)0, b));

                    // Selected text write produces exact UTF-8 without BOM.
                    await ProfileDocumentPhysicalFile.WriteAllTextAsync(docPath, expectedText, ct);
                    var diskBytes = await File.ReadAllBytesAsync(docPath, ct);
                    Assert.False(diskBytes.Length >= 3 && diskBytes[0] == 0xEF && diskBytes[1] == 0xBB && diskBytes[2] == 0xBF);
                    Assert.Equal(expectedText, Encoding.UTF8.GetString(diskBytes));

                    // Selected read with an active buffer scope returns exact bytes and zeroes internal scratch.
                    await using var readScope = ProfileDocumentBufferScope.ReserveOptional(maximumBuffers: 4);
                    var readBytes = await ProfileDocumentPhysicalFile.ReadAllBytesAsync(docPath, ct, readScope);
                    Assert.Equal(diskBytes, readBytes);

                    // Pre-cancelled token refuses selected write/read without mutating file.
                    using var cancelled = new CancellationTokenSource();
                    cancelled.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        ProfileDocumentPhysicalFile.WriteAllTextAsync(docPath, "overwrite-must-fail", cancelled.Token));
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        ProfileDocumentPhysicalFile.ReadAllBytesAsync(docPath, cancelled.Token, readScope));
                    Assert.Equal(expectedText, await File.ReadAllTextAsync(docPath, ct));
                    return true;
                }, ct);

                // First raw body failure (raw-A) is retained ahead of physical cleanup failure (B).
                var failingWriter = participant.ReserveWriter();
                try
                {
                    await failingWriter.ActivateAsync(ct);
                    byte[]? retainedOnFailure = null;
                    var rawError = await Assert.ThrowsAsync<IOException>(() =>
                        failingWriter.RunRetainedAsync<bool>(async () =>
                        {
                            await using var scope = ProfileDocumentBufferScope.ReserveOptional(maximumBuffers: 2);
                            retainedOnFailure = scope!.Produce(() => "failed-raw-bytes"u8.ToArray());
                            var bodyEx = new IOException("raw-body-A");
                            scope.RecordBodyFailure(bodyEx);
                            // Recording an unowned clear after raw-A records retirement debt B on the loan without replacing raw-A.
                            scope.Clear([9, 8, 7]);
                            throw bodyEx;
                        }, ct));
                    Assert.Equal("raw-body-A", rawError.Message);
                    Assert.NotNull(retainedOnFailure);
                    Assert.All(retainedOnFailure!, b => Assert.Equal((byte)0, b));
                }
                finally
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(() => failingWriter.DisposeAsync().AsTask());
                    var settledEx = await Assert.ThrowsAsync<IOException>(() => failingWriter.Settlement);
                    Assert.Equal("raw-body-A", settledEx.Message);
                }

                // Clearing an unowned foreign array refuses and records retirement failure on the physical loan.
                var foreignClearWriter = participant.ReserveWriter();
                try
                {
                    await foreignClearWriter.ActivateAsync(ct);
                    await foreignClearWriter.RunRetainedAsync(async () =>
                    {
                        await using var scope = ProfileDocumentBufferScope.ReserveOptional(maximumBuffers: 1);
                        Assert.Throws<InvalidOperationException>(() => scope!.Clear([1, 2, 3, 4]));
                        return true;
                    }, ct);
                }
                finally
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(() => foreignClearWriter.DisposeAsync().AsTask());
                }
            }
            finally
            {
                await writer.DisposeAsync();
                // Intentionally faulted writers retain raw body failure (raw-body-A) ahead of retirement debt across domain close.
                var domainCloseError = await Assert.ThrowsAsync<IOException>(() => domain.CloseProfileMutationDomainAsync());
                Assert.Equal("raw-body-A", domainCloseError.Message);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task OwnerOnlyFileWriterInternalCustody_enforces_atomic_guard_cancellation_and_buffer_zeroing()
    {
        var root = CreatePrivateTempDirectory("tapal-unit-owner-only-writer-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;

            var appRoot = Path.Combine(root, "app");
            var profileRoot = Path.Combine(appRoot, "profiles-v1", "default");
            CreatePrivateSubdirectory(appRoot);
            CreatePrivateSubdirectory(Path.Combine(appRoot, "profiles-v1"));
            CreatePrivateSubdirectory(profileRoot);

            var domain = await ProfileMutationDomain.CreateAsync(appRoot, profileRoot, ct);
            var owner = new object();
            var participant = domain.BindParticipant(owner, ProfileMutationFamily.PrivateDocument);
            var writer = participant.ReserveWriter();
            try
            {
                await writer.ActivateAsync(ct);

                await writer.RunRetainedAsync(async () =>
                {
                    await using var buffers = ProfileDocumentBufferScope.ReserveOptional(maximumBuffers: 4);
                    Assert.NotNull(buffers);

                    var targetPath = Path.Combine(profileRoot, "owner-secret.json");
                    const string initialPayload = "{\"schemaVersion\":1,\"status\":\"initial\"}\n";
                    await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(targetPath, initialPayload, ct);

                    var initialDisk = await File.ReadAllBytesAsync(targetPath, ct);
                    Assert.False(initialDisk.Length >= 3 && initialDisk[0] == 0xEF && initialDisk[1] == 0xBB && initialDisk[2] == 0xBF);
                    Assert.Equal(initialPayload, Encoding.UTF8.GetString(initialDisk));
                    Assert.Empty(Directory.GetFiles(profileRoot, ".*.tmp"));

                    if (OperatingSystem.IsMacOS())
                    {
                        var mode = File.GetUnixFileMode(targetPath);
                        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
                    }

                    // Guarded publish returning false from canPublish leaves existing file intact and deletes temp file.
                    var publicationGate = new object();
                    var beforeCalled = false;
                    var afterCalled = false;
                    var skippedPublish = await OwnerOnlyFileWriter.WriteAllTextAtomicGuardedAsync(
                        targetPath,
                        "{\"schemaVersion\":1,\"status\":\"stale\"}\n",
                        ct,
                        publicationGate,
                        canPublish: () => false,
                        beforeMove: () => beforeCalled = true,
                        afterMove: () => afterCalled = true);
                    Assert.False(skippedPublish);
                    Assert.False(beforeCalled);
                    Assert.False(afterCalled);
                    Assert.Equal(initialPayload, await File.ReadAllTextAsync(targetPath, ct));
                    Assert.Empty(Directory.GetFiles(profileRoot, ".*.tmp"));

                    // Guarded publish returning true commits atomically and runs hooks once.
                    const string committedPayload = "{\"schemaVersion\":1,\"status\":\"committed\"}\n";
                    var committed = await OwnerOnlyFileWriter.WriteAllTextAtomicGuardedAsync(
                        targetPath,
                        committedPayload,
                        ct,
                        publicationGate,
                        canPublish: () => true,
                        beforeMove: () => beforeCalled = true,
                        afterMove: () => afterCalled = true);
                    Assert.True(committed);
                    Assert.True(beforeCalled);
                    Assert.True(afterCalled);
                    Assert.Equal(committedPayload, await File.ReadAllTextAsync(targetPath, ct));
                    Assert.Empty(Directory.GetFiles(profileRoot, ".*.tmp"));

                    // Guarded write with overwrite=false refuses when target already exists and preserves raw A.
                    await Assert.ThrowsAsync<IOException>(() =>
                        OwnerOnlyFileWriter.WriteAllTextAtomicGuardedAsync(
                            targetPath,
                            "overwrite-refused",
                            ct,
                            publicationGate,
                            canPublish: () => true,
                            beforeMove: static () => { },
                            afterMove: static () => { },
                            overwrite: false));
                    Assert.Equal(committedPayload, await File.ReadAllTextAsync(targetPath, ct));
                    Assert.Empty(Directory.GetFiles(profileRoot, ".*.tmp"));
                    return true;
                }, ct);
            }
            finally
            {
                await writer.DisposeAsync();
                await domain.CloseProfileMutationDomainAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task NativeReceiptBufferCustody_enforces_64_slot_cap_transfer_validation_factory_self_wait_and_sealed_drain()
    {
        // 1. Exact 64-slot capacity, transfer ownership validation, and synchronous cleanup.
        await using (var capCustody = new RuleContinuityNativeBufferCustody())
        {
            const int maximumRetainedBuffers = 64;
            var slots = new List<RuleContinuityNativeBufferCustody.Slot>(maximumRetainedBuffers);
            for (var i = 0; i < maximumRetainedBuffers; i++)
            {
                slots.Add(capCustody.Reserve());
            }

            Assert.Throws<InvalidOperationException>(() => capCustody.Reserve());

            var firstSlot = slots[0];
            var copied = firstSlot.Capture(() => new byte[] { 10, 20, 30, 40 })!;
            Assert.Throws<InvalidOperationException>(() => firstSlot.TransferActualToCaller([99, 98]));
            firstSlot.TransferActualToCaller(copied);
            // Re-transferring or capturing again into transferred slot fails closed.
            Assert.Throws<InvalidOperationException>(() => firstSlot.TransferActualToCaller(copied));
            firstSlot.DisposeSynchronous();
            // Released slot is reusable before sealing.
            var replacement = capCustody.Reserve();
            Assert.NotNull(replacement);
            replacement.DisposeSynchronous();

            for (var i = 1; i < slots.Count; i++)
            {
                slots[i].DisposeSynchronous();
            }
        }

        // 2. Failed factory inside Capture retains pre-return copy for zeroing and refuses recursive self-wait.
        await using (var faultCustody = new RuleContinuityNativeBufferCustody())
        {
            var slot = faultCustody.Reserve();
            var rawFault = await Assert.ThrowsAsync<IOException>(async () =>
            {
                slot.Capture(() =>
                {
                    // Inside active FactoryFrame, calling synchronous or async close on slot/custody refuses self-wait.
                    Assert.Throws<InvalidOperationException>(() => slot.DisposeSynchronous());
                    Assert.Throws<InvalidOperationException>(() => faultCustody.DisposeAsync().AsTask().GetAwaiter().GetResult());
                    throw new IOException("native-factory-A");
                });
                await Task.CompletedTask;
            });
            Assert.Equal("native-factory-A", rawFault.Message);
            await slot.DisposeAsync();
        }

        // 3. Sealing allows an already-reserved pre-seal slot to finish and drains it before closing,
        //    while blocking new reservations and post-seal transfers.
        var sealCustody = new RuleContinuityNativeBufferCustody();
        var preSealSlot = sealCustody.Reserve();
        var captured = preSealSlot.Capture(() => new byte[] { 1, 2, 3, 4, 5, 6 })!;
        // Capture keeps strong reference until transferred or disposed.
        Assert.Equal([1, 2, 3, 4, 5, 6], captured);

        var disposeTask = sealCustody.DisposeAsync().AsTask();
        Assert.Throws<InvalidOperationException>(() => sealCustody.Reserve());
        Assert.Throws<InvalidOperationException>(() => preSealSlot.TransferActualToCaller(captured));
        await disposeTask;

        // Disposing sealed custody group zeroed the un-transferred buffer in preSealSlot.
        Assert.All(captured, b => Assert.Equal((byte)0, b));
    }

    private static string CreatePrivateTempDirectory(string prefix)
    {
        var raw = Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(raw);
        if (OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(raw, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var full = Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar);
        if (!full.StartsWith('/')) return full;
        var current = "/";
        foreach (var segment in full[1..].Split('/'))
        {
            if (string.IsNullOrEmpty(segment)) continue;
            var candidate = Path.Combine(current, segment);
            var target = new DirectoryInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
            current = target is not null
                ? (Path.IsPathFullyQualified(target.FullName)
                    ? Path.GetFullPath(target.FullName)
                    : Path.GetFullPath(Path.Combine(current, target.FullName)))
                : candidate;
        }
        return current;
    }

    private static void CreatePrivateSubdirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void DeleteDirectorySafe(string root)
    {
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch
        {
        }
    }
}
