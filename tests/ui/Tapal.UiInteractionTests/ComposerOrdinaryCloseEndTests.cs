// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Innvt.Framework.Abstractions.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;
using Xunit;
using Xunit.Sdk;

namespace Tapal.UiInteractionTests;

// L2765 (TAPAL-COMPOSER-PRESERVED-INPUT-ORDINARY-CLOSE-COVERAGE-END-1):
// End-to-end ordinary desktop window/quit close coverage against App.axaml.cs
// RunJournalDesktopClosePreflightAsync/TryConsumeOrdinaryDesktopClose and
// MainWindowViewModel.ComposerOrdinaryClose + ProfileExportCoordinator/ProfileDocumentCapture.
public sealed class ComposerOrdinaryCloseEndTests
{
    private const BindingFlags AllInstanceFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    // 1. Unkept conflict refuses ordinary close with Keep/disposition path, keeps editor usable,
    //    then Keep -> retry closes cleanly, persists both A + C + attachments across restart without send replay.
    [AvaloniaFact]
    public async Task UnkeptConflict_RefusesOrdinaryCloseWithKeepHeldNotice_ThenKeepClosesCleanly_AndRestoresAfterRestartWithoutSendReplay()
    {
        var root = CreateCanonicalTempDirectory("tapal-close-unkept-restart-");
        var physicalPlatform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
        physicalPlatform.SetNetworkAvailableForTesting(false);
        string profileId;
        var rawAttachmentBytes = Encoding.UTF8.GetBytes("raw-c-attachment-bytes");

        await using (var firstHost = await OrdinaryCloseAppHost.CreateNewProfileAsync(root, physicalPlatform))
        {
            profileId = firstHost.ProfileId;
            var vm = firstHost.ViewModel;

            // Create Draft A on disk with attachment a.txt, replace via external instance with Saved A,
            // then edit raw C with attachment c.txt so composerRecoveryConflict is true with unkept C.
            var savedAttachmentBytes = Encoding.UTF8.GetBytes("saved-a-attachment-bytes");
            var recoveryService = firstHost.Services.GetRequiredService<ComposerRecoveryService>();
            await SeedConflictWithAttachmentsAsync(firstHost.ProfilePlatform, recoveryService, vm,
                "Saved Draft A", "Body of Saved A", "a.txt", savedAttachmentBytes,
                "Unkept Raw C", "Body of Raw C", "c.txt", rawAttachmentBytes);

            Assert.True(vm.CanKeepBothComposerInputs);

            // Attempt ordinary Window.Close while raw C is unkept: preflight refuses close without sealing.
            firstHost.MainWindow.Close();
            var preflight = await WaitForPreflightToFinishAsync(firstHost.App);
            await WaitUntilAsync(
                () => vm.StatusText == vm.ShellLocalization["composer.preserved.close-held"].Text,
                "Expected held close status text after unkept composer close refusal.");

            Assert.NotNull(preflight);
            Assert.False(vm.Composer.IsOrdinaryCloseInputSealed);
            Assert.Equal(0, firstHost.DesktopProxy.ShutdownCallCount);
            Assert.Null(ReadField(firstHost.App, "shutdownTask"));
            Assert.Equal("Unkept Raw C", vm.Composer.Subject);
            Assert.Equal("Body of Raw C", vm.Composer.Body);
            Assert.Single(vm.Composer.Attachments);
            Assert.Equal(rawAttachmentBytes, vm.Composer.Attachments[0].Content);
            Assert.Empty(vm.UndoSendItems);

            // Refusal -> Keep recovery on the exact same live editor -> retry ordinary close succeeds.
            await vm.KeepBothComposerInputsCommand.ExecuteAsync(null);
            await WaitForPreservedCompletionAsync(vm);
            Assert.True(vm.ComposerPreservedInputStatus == vm.ShellLocalization["composer.preserved.kept"].Text);

            firstHost.DesktopProxy.RaiseShutdownRequested();
            await WaitForSharedShutdownAndDesktopExitAsync(firstHost);

            Assert.Equal(1, firstHost.DesktopProxy.ShutdownCallCount);
            Assert.Equal([0], firstHost.DesktopProxy.ExitCodes);
        }

        // Restart into the exact same profile ID and verify both inputs + attachments without send replay.
        await using var restartHost = await OrdinaryCloseAppHost.ReopenExistingProfileAsync(root, physicalPlatform, profileId);
        var restartedVm = restartHost.ViewModel;
        Assert.True(restartedVm.HasComposerRecovery);
        Assert.True(restartedVm.CanCheckPreservedComposerInputs);
        Assert.Empty(restartedVm.UndoSendItems);

        await restartedVm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
        await WaitForPreservedCompletionAsync(restartedVm);
        Assert.True(restartedVm.CanUpgradePreservedComposerInputs);

        await restartedVm.UpgradePreservedComposerInputsCommand.ExecuteAsync(null);
        await WaitForPreservedCompletionAsync(restartedVm);
        await restartedVm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
        await WaitForPreservedCompletionAsync(restartedVm);

        Assert.Equal(2, restartedVm.ComposerPreservedCopies.Count);
        var restoredSlotA = Assert.Single(restartedVm.ComposerPreservedCopies, c => c.Subject == "Saved Draft A");
        var restoredSlotC = Assert.Single(restartedVm.ComposerPreservedCopies, c => c.Subject == "Unkept Raw C");
        Assert.Contains("a.txt", restoredSlotA.Attachments, StringComparison.Ordinal);
        Assert.Contains("c.txt", restoredSlotC.Attachments, StringComparison.Ordinal);

        await restoredSlotC.ResumeCommand.ExecuteAsync(null);
        await WaitForPreservedCompletionAsync(restartedVm);
        Assert.Equal("Unkept Raw C", restartedVm.Composer.Subject);
        Assert.Equal("Body of Raw C", restartedVm.Composer.Body);
        Assert.Single(restartedVm.Composer.Attachments);
        Assert.Equal(rawAttachmentBytes, restartedVm.Composer.Attachments[0].Content);
        Assert.Empty(restartedVm.UndoSendItems);
    }

    // 2. Staged Continue preserves newer rawC2 + attachments; covered staged close succeeds before Continue,
    //    uncovered edited rawC2 refuses close until kept/archived.
    [AvaloniaFact]
    public async Task StagedTransition_AllowsOrdinaryCloseWhenCovered_AndExplicitContinueAfterRestartPreservesNewerRawC2AndAttachments()
    {
        var root = CreateCanonicalTempDirectory("tapal-close-staged-");
        var physicalPlatform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
        physicalPlatform.SetNetworkAvailableForTesting(false);
        string profileId;
        var attachBytesA = Encoding.UTF8.GetBytes("staged-attach-a");
        var attachBytesC2 = Encoding.UTF8.GetBytes("staged-attach-c2");

        await using (var host = await OrdinaryCloseAppHost.CreateNewProfileAsync(root, physicalPlatform))
        {
            profileId = host.ProfileId;
            var vm = host.ViewModel;

            // First establish a Legacy pair (A, B), then stage Managed transition or direct Staged state in main.
            var recoveryService = host.Services.GetRequiredService<ComposerRecoveryService>();
            await SeedConflictWithAttachmentsAsync(host.ProfilePlatform, recoveryService, vm,
                "Staged Original A", "Body A", "staged-a.txt", attachBytesA,
                "Staged Pending B", "Body B", "staged-b.txt", Encoding.UTF8.GetBytes("staged-b"));

            var originalOnDisk = await recoveryService.ReadStateAsync(CancellationToken.None);
            Assert.NotNull(originalOnDisk);

            // Stage a genuine Legacy Staged transition in composer-recovery.json before archive publication
            // (preserving B as staged PendingCurrent) while editor holds rawC2 != PendingCurrent first.
            var rawPending = new ComposerRecoverySnapshot(
                ComposerRecoveryService.CurrentSchemaVersion,
                DateTimeOffset.UtcNow,
                vm.Composer.From,
                "pending-b@example.com",
                string.Empty,
                string.Empty,
                "Staged Pending B",
                "Body B",
                [new ComposerRecoveryAttachment("staged-b.txt", "text/plain", Encoding.UTF8.GetBytes("staged-b"))],
                RecoveryId: originalOnDisk!.RecoveryId)
            {
                RecipientDefaults = ComposerRecipientDefaultsState.Unproven(string.Empty, string.Empty)
            };
            await StageLegacyTransitionAsync(host.ProfilePlatform, recoveryService, originalOnDisk, rawPending);

            // Refresh VM state via Load/Read so RequiresComposerInputCloseCoverage sees Staged.
            await vm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
            await WaitForPreservedCompletionAsync(vm);
            Assert.True(vm.CanContinuePreservedComposerAction);

            // Subcase 2a: Editor holds newer edited rawC2 != PendingCurrent -> ordinary close MUST refuse!
            var c2Path = Path.Combine(host.ProfilePlatform.Paths.CacheDirectory, "raw-c2.txt");
            Directory.CreateDirectory(host.ProfilePlatform.Paths.CacheDirectory);
            await File.WriteAllBytesAsync(c2Path, attachBytesC2);
            vm.Composer.Subject = "Newer Raw C2";
            vm.Composer.Body = "Newer Body C2";
            await vm.AddComposerAttachmentFilesAsync([c2Path]);
            while (vm.Composer.Attachments.Count > 1)
                vm.Composer.Attachments[0].RemoveCommand.Execute(null);

            host.MainWindow.Close();
            await WaitForPreflightToFinishAsync(host.App);
            Assert.Equal(0, host.DesktopProxy.ShutdownCallCount);
            Assert.False(vm.Composer.IsOrdinaryCloseInputSealed);
            Assert.Equal("Newer Raw C2", vm.Composer.Subject);
            Assert.Single(vm.Composer.Attachments);
            Assert.Equal(attachBytesC2, vm.Composer.Attachments[0].Content);

            // Explicit Continue while editing rawC2 publishes staged (A, B) WITHOUT discarding rawC2 or attachment!
            await vm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
            await WaitForPreservedCompletionAsync(vm);
            Assert.True(vm.CanContinuePreservedComposerAction);
            await vm.ContinuePreservedComposerActionCommand.ExecuteAsync(null);
            await WaitForPreservedCompletionAsync(vm);

            Assert.Equal("Newer Raw C2", vm.Composer.Subject);
            Assert.Equal("Newer Body C2", vm.Composer.Body);
            Assert.Single(vm.Composer.Attachments);
            Assert.Equal("raw-c2.txt", vm.Composer.Attachments[0].FileName);
            Assert.Equal(attachBytesC2, vm.Composer.Attachments[0].Content);

            // Now upgrade to Managed 2 slots, check, keep rawC2 into a free/retired slot or close when matching A.
            // Reset staged on a clean check: since Archive now has Legacy(A, B), Editor still holds rawC2.
            await vm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
            await WaitForPreservedCompletionAsync(vm);
            await vm.UpgradePreservedComposerInputsCommand.ExecuteAsync(null);
            await WaitForPreservedCompletionAsync(vm);

            // Retire Slot 1 (Pending B), then KeepCurrent rawC2 so rawC2 is durably covered alongside Staged Original A.
            await vm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
            await WaitForPreservedCompletionAsync(vm);
            var slotB = Assert.Single(vm.ComposerPreservedCopies, c => c.Subject == "Staged Pending B");
            slotB.ReviewDiscardCommand.Execute(null);
            await slotB.ConfirmDiscardCommand.ExecuteAsync(null);
            await WaitForPreservedCompletionAsync(vm);

            await vm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
            await WaitForPreservedCompletionAsync(vm);
            var emptySlot = Assert.Single(vm.ComposerPreservedCopies, c => !c.IsActive);
            await emptySlot.KeepCommand.ExecuteAsync(null);
            await WaitForPreservedCompletionAsync(vm);

            // Retry ordinary close now that rawC2 + attachBytesC2 is durably covered: closes cleanly!
            host.MainWindow.Close();
            await WaitForSharedShutdownAndDesktopExitAsync(host);
            Assert.Equal(1, host.DesktopProxy.ShutdownCallCount);
            Assert.Equal([0], host.DesktopProxy.ExitCodes);
        }

        // Reopen and verify rawC2 + attachment + A survived cleanly without send replay.
        await using var reopened = await OrdinaryCloseAppHost.ReopenExistingProfileAsync(root, physicalPlatform, profileId);
        await reopened.ViewModel.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
        await WaitForPreservedCompletionAsync(reopened.ViewModel);
        var slotC2 = Assert.Single(reopened.ViewModel.ComposerPreservedCopies, c => c.Subject == "Newer Raw C2");
        Assert.Contains("raw-c2.txt", slotC2.Attachments, StringComparison.Ordinal);
        await slotC2.ResumeCommand.ExecuteAsync(null);
        await WaitForPreservedCompletionAsync(reopened.ViewModel);
        Assert.Single(reopened.ViewModel.Composer.Attachments);
        Assert.Equal(attachBytesC2, reopened.ViewModel.Composer.Attachments[0].Content);
        Assert.Empty(reopened.ViewModel.UndoSendItems);
    }

    // 3. Same/Equal/ABA input, late callback edits during preflight/form consumption (TrySealOrdinaryCloseInput),
    //    attachment input in flight, context/locale/debt changes, and Managed covered vs uncovered slots.
    [AvaloniaFact]
    public async Task SameEqualAndAbaInputs_WithLateCallbackEdits_AndContextChanges_EnforceExactCloseSealAndCleanRelease()
    {
        var root = CreateCanonicalTempDirectory("tapal-close-invariants-");
        var physicalPlatform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
        physicalPlatform.SetNetworkAvailableForTesting(false);

        await using var host = await OrdinaryCloseAppHost.CreateNewProfileAsync(root, physicalPlatform);
        var vm = host.ViewModel;
        var attachBytes = Encoding.UTF8.GetBytes("aba-attachment-payload");
        var external = host.Services.GetRequiredService<ComposerRecoveryService>();
        await SeedConflictWithAttachmentsAsync(host.ProfilePlatform, external, vm,
            "Original A", "Body A", "a.txt", attachBytes,
            "Conflicted C", "Body C", "c.txt", Encoding.UTF8.GetBytes("c-payload"));

        // Keep legacy pair (Original A, Conflicted C), then upgrade -> Managed (Slot0 = Original A, Slot1 = Conflicted C).
        await vm.KeepBothComposerInputsCommand.ExecuteAsync(null);
        await WaitForPreservedCompletionAsync(vm);
        await vm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
        await WaitForPreservedCompletionAsync(vm);
        await vm.UpgradePreservedComposerInputsCommand.ExecuteAsync(null);
        await WaitForPreservedCompletionAsync(vm);

        // Resume Slot1 (Conflicted C) -> clears conflict, then apply ABA edits matching Slot0 (Original A) with same RecoveryId.
        // Note: Equal-after-ABA against a Managed Slot requires SameEditorPayload (including attachments!).
        await vm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
        await WaitForPreservedCompletionAsync(vm);
        var slotA = vm.ComposerPreservedCopies.Single(c => c.Subject == "Original A");
        var slotC = vm.ComposerPreservedCopies.Single(c => c.Subject == "Conflicted C");
        Assert.True(slotA.IsActive);
        Assert.True(slotC.IsActive);

        // Make Editor equal to Original A first, save, change to Temp B (without keeping), then ABA back to Original A
        // WITH modified attachment bytes -> MUST NOT be treated as covered!
        await slotC.ResumeCommand.ExecuteAsync(null);
        await WaitForPreservedCompletionAsync(vm);
        vm.Composer.Subject = "Original A Edited";
        await WaitUntilAsync(
            () => ReadField(vm, "composerRecoveryState") is ComposerRecoverySnapshot s && s.Subject == "Original A Edited",
            "Expected Main saved as Original A Edited.");

        // Genuine external conflict (without direct conflict field write) forces close coverage check.
        var latestMain = await external.ReadStateAsync(CancellationToken.None);
        Assert.NotNull(latestMain);
        await external.ReplaceUnpreparedDraftAsync(latestMain!, latestMain! with
        {
            Subject = "External Main Conflict",
            RecoveryId = Guid.NewGuid().ToString("N")
        }, CancellationToken.None);

        // Restore Original A text (ABA on text), swap attachment to different bytes, trigger conflict so coverage checks bytes.
        vm.Composer.Subject = "Original A";
        vm.Composer.Body = "Body A";
        vm.Composer.To = slotA.To;
        vm.Composer.Attachments[0].RemoveCommand.Execute(null);
        var wrongAttach = Path.Combine(host.ProfilePlatform.Paths.CacheDirectory, "a.txt");
        Directory.CreateDirectory(host.ProfilePlatform.Paths.CacheDirectory);
        await File.WriteAllBytesAsync(wrongAttach, Encoding.UTF8.GetBytes("modified-a-bytes"));
        await vm.AddComposerAttachmentFilesAsync([wrongAttach]);
        await WaitUntilAsync(
            () => (bool)ReadField(vm, "composerRecoveryConflict")! && ((SemaphoreSlim)ReadField(vm, "composerRecoveryGate")!).CurrentCount == 1,
            "Expected genuine composerRecoveryConflict.");

        // Attachment bytes differ -> uncovered -> PrepareComposerInputOrdinaryDesktopCloseAsync returns false!
        Assert.False(await InvokePrepareComposerCloseAsync(vm));
        await InvokeReleaseComposerCloseAsync(vm, shutdown: false);
        Assert.False(vm.Composer.IsOrdinaryCloseInputSealed);

        // Put back exact Slot0 bytes ("aba-attachment-payload") (true ABA match -> covered!).
        vm.Composer.Attachments[0].RemoveCommand.Execute(null);
        await File.WriteAllBytesAsync(wrongAttach, attachBytes);
        await vm.AddComposerAttachmentFilesAsync([wrongAttach]);
        vm.Composer.Subject = "Temp B";
        vm.Composer.Subject = "Original A";

        // Test attachment intake in flight blocks CanBeginComposerInputOrdinaryDesktopClose & Prepare.
        using (var inFlight = vm.Composer.TryBeginAttachmentInput())
        {
            Assert.NotNull(inFlight);
            Assert.True(vm.Composer.HasAcceptedInputInFlight);
            Assert.False(InvokeCanBeginComposerClose(vm));
            Assert.False(await InvokePrepareComposerCloseAsync(vm));
        }

        // Test late scalar edit BETWEEN Prepare and TryConsume revokes seal!
        Assert.True(await InvokePrepareComposerCloseAsync(vm));
        Assert.True(vm.IsComposerEditable);
        vm.Composer.Body = "Late Callback Edit Before Consume";
        Assert.False(InvokeTryConsumeComposerClose(vm));
        Assert.False(vm.Composer.IsOrdinaryCloseInputSealed);
        await InvokeReleaseComposerCloseAsync(vm, shutdown: false);
        Assert.False(vm.Composer.IsOrdinaryCloseInputSealed);
        Assert.Equal("Late Callback Edit Before Consume", vm.Composer.Body);

        // Test late locale change while Prepare is held revokes consumption!
        vm.Composer.Body = "Body A";
        Assert.True(await InvokePrepareComposerCloseAsync(vm));
        vm.UseEnglishInterfaceLanguageCommand.Execute(null);
        Assert.False(InvokeTryConsumeComposerClose(vm));
        await InvokeReleaseComposerCloseAsync(vm, shutdown: false);

        // Re-verify clean close when editor matches Slot0 / Original A and no late edit intervenes.
        Assert.True(await InvokePrepareComposerCloseAsync(vm));
        Assert.True(InvokeTryConsumeComposerClose(vm));
        Assert.True(vm.Composer.IsOrdinaryCloseInputSealed);
        await InvokeReleaseComposerCloseAsync(vm, shutdown: true);
    }

    private static bool InvokeCanBeginComposerClose(MainWindowViewModel vm) =>
        (bool)typeof(MainWindowViewModel).GetMethod("CanBeginComposerInputOrdinaryDesktopClose", AllInstanceFlags)!.Invoke(vm, null)!;

    private static Task<bool> InvokePrepareComposerCloseAsync(MainWindowViewModel vm) =>
        (Task<bool>)typeof(MainWindowViewModel).GetMethod("PrepareComposerInputOrdinaryDesktopCloseAsync", AllInstanceFlags)!.Invoke(vm, null)!;

    private static bool InvokeTryConsumeComposerClose(MainWindowViewModel vm) =>
        (bool)typeof(MainWindowViewModel).GetMethod("TryConsumeComposerInputOrdinaryDesktopClose", AllInstanceFlags)!.Invoke(vm, null)!;

    private static Task InvokeReleaseComposerCloseAsync(MainWindowViewModel vm, bool shutdown) =>
        (Task)typeof(MainWindowViewModel).GetMethod("ReleaseComposerInputOrdinaryDesktopCloseAsync", AllInstanceFlags)!.Invoke(vm, [shutdown])!;

    private static async Task SeedConflictWithAttachmentsAsync(
        IPlatformServices profilePlatform,
        ComposerRecoveryService external,
        MainWindowViewModel vm,
        string savedSubject,
        string savedBody,
        string savedFileName,
        byte[] savedBytes,
        string rawSubject,
        string rawBody,
        string rawFileName,
        byte[] rawBytes)
    {
        var attachDir = profilePlatform.Paths.CacheDirectory;
        Directory.CreateDirectory(attachDir);
        var savedPath = Path.Combine(attachDir, savedFileName);
        await File.WriteAllBytesAsync(savedPath, savedBytes);

        vm.ComposeNewCommand.Execute(null);
        vm.Composer.To = "saved@example.com";
        vm.Composer.Subject = savedSubject;
        vm.Composer.Body = savedBody;
        await vm.AddComposerAttachmentFilesAsync([savedPath]);
        await WaitUntilAsync(
            () => vm.HasComposerRecovery &&
                  ReadSnapshot(vm, "composerRecoveryState") is { IsRetired: false } s &&
                  s.Subject == savedSubject &&
                  s.Body == savedBody &&
                  s.Attachments.Count == 1 &&
                  ((SemaphoreSlim)ReadField(vm, "composerRecoveryGate")!).CurrentCount == 1,
            "Expected initial draft persisted on disk.");

        // Suppress further autosaves cleanly while leaving vm.composerRecoveryState aligned with disk.
        typeof(MainWindowViewModel).GetField("composerRecoveryConflict", AllInstanceFlags)!.SetValue(vm, true);

        while (vm.Composer.Attachments.Count > 0)
            vm.Composer.Attachments[0].RemoveCommand.Execute(null);
        var rawPath = Path.Combine(attachDir, rawFileName);
        await File.WriteAllBytesAsync(rawPath, rawBytes);
        vm.Composer.To = "raw@example.com";
        vm.Composer.Subject = rawSubject;
        vm.Composer.Body = rawBody;
        await vm.AddComposerAttachmentFilesAsync([rawPath]);
        await WaitUntilAsync(() => vm.CanKeepBothComposerInputs, "Expected conflict allowing KeepBothComposerInputs.");
    }

    private static async Task StageLegacyTransitionAsync(
        IPlatformServices profilePlatform,
        ComposerRecoveryService service,
        ComposerRecoverySnapshot currentOnDisk,
        ComposerRecoverySnapshot rawB)
    {
        var operation = service.ReservePreservedInputs(currentOnDisk, rawB, CancellationToken.None);
        // Wrap or invoke guard only? Use internal ReservePreservedInputs -> GuardTask via reflection or invoke Keep stage?
        // Instead, construct genuine Guard commit through CompareExchangeCoreAsync equivalent: invoke StartCoreAsync Guard only
        // OR swap preservedInputDocument Store to fail ReserveReplace cleanly so Guard commits Staged in main!
        var preservedField = typeof(ComposerRecoveryService).GetField("preservedInputDocument", AllInstanceFlags)!;
        var preservedDoc = preservedField.GetValue(service)!;
        var storeProp = preservedDoc.GetType().GetProperty("Store", AllInstanceFlags)!;
        var realStore = (IConditionalDocumentStore<ComposerPreservedInputArchive>)storeProp.GetValue(preservedDoc)!;
        var storeField = preservedDoc.GetType().GetField("configured", AllInstanceFlags)!;

        var proxy = DispatchProxy.Create<IConditionalDocumentStore<ComposerPreservedInputArchive>, FailArchiveReplaceProxy>();
        ((FailArchiveReplaceProxy)(object)proxy).Inner = realStore;
        storeField.SetValue(preservedDoc, proxy);
        try
        {
            var opType = typeof(ComposerRecoveryService).GetNestedType("PreservedInputOperation", AllInstanceFlags)!;
            var start = (Task)opType.GetMethod("StartAsync", AllInstanceFlags)!.Invoke(operation, [CancellationToken.None])!;
            await Assert.ThrowsAnyAsync<Exception>(() => start);
        }
        finally
        {
            storeField.SetValue(preservedDoc, realStore);
            try { await operation.DisposeAsync(); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Simulated interruption", StringComparison.Ordinal)) { }
        }
    }

    public class FailArchiveReplaceProxy : DispatchProxy
    {
        public IConditionalDocumentStore<ComposerPreservedInputArchive> Inner { get; set; } = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IConditionalDocumentStore<ComposerPreservedInputArchive>.ReserveReplace))
                throw new InvalidOperationException("Simulated interruption after Main Staged guard commit.");
            return targetMethod!.Invoke(Inner, args);
        }
    }

    private static async Task WaitForPreservedCompletionAsync(MainWindowViewModel vm)
    {
        await WaitUntilAsync(
            () => !vm.IsComposerPreservedInputRunning &&
                  (ReadField(vm, "composerPreservedCompletion") is not { } frame ||
                   (ReadField(frame, "Reporter") is Task r && r.IsCompleted &&
                    (ReadField(frame, "Dispatch") is not Task d || d.IsCompleted))),
            "Expected preserved action terminal observer and reporter to complete.");
    }

    private static async Task<Task?> WaitForPreflightToFinishAsync(Tapal.App.App app)
    {
        Task? preflight = null;
        await WaitUntilAsync(() =>
        {
            preflight = ReadField(app, "journalDesktopClosePreflight") as Task;
            return preflight is { IsCompleted: true } &&
                   ReadField(app, "journalDesktopClosePreflightOwner") is null;
        }, "Expected App ordinary close preflight to complete.");
        return preflight;
    }

    private static async Task WaitForSharedShutdownAndDesktopExitAsync(OrdinaryCloseAppHost host)
    {
        Task<bool>? shutdown = null;
        await WaitUntilAsync(() =>
        {
            shutdown = ReadField(host.App, "shutdownTask") as Task<bool>;
            return shutdown is { IsCompleted: true } && host.DesktopProxy.ShutdownCallCount > 0;
        }, "Expected App shared shutdown and desktop lifetime Shutdown completion.");
        Assert.True(await shutdown!);
    }

    private static ComposerRecoverySnapshot? ReadSnapshot(object target, string field) =>
        ReadField(target, field) as ComposerRecoverySnapshot;

    private static object? ReadField(object target, string name) =>
        target.GetType().GetField(name, AllInstanceFlags)?.GetValue(target) ??
        target.GetType().GetProperty(name, AllInstanceFlags)?.GetValue(target);

    private static async Task WaitUntilAsync(Func<bool> condition, string failureMessage)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            if (DateTime.UtcNow > deadline) throw new XunitException(failureMessage);
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static string CreateCanonicalTempDirectory(string prefix)
    {
        var baseDir = Path.GetFullPath(Path.GetTempPath());
        if (OperatingSystem.IsMacOS())
        {
            if (baseDir.StartsWith("/var/", StringComparison.Ordinal)) baseDir = "/private" + baseDir;
            else if (baseDir.StartsWith("/tmp/", StringComparison.Ordinal)) baseDir = "/private" + baseDir;
        }
        var path = Path.Combine(baseDir, prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public class DesktopLifetimeProxy : DispatchProxy
    {
        private readonly List<Window> windows = [];
        private EventHandler<ShutdownRequestedEventArgs>? shutdownRequested;
        private EventHandler<ControlledApplicationLifetimeExitEventArgs>? exit;
        private EventHandler<ControlledApplicationLifetimeStartupEventArgs>? startup;
        private Window? mainWindow;
        private ShutdownMode shutdownMode;

        public int ShutdownCallCount { get; private set; }
        public List<int> ExitCodes { get; } = [];
        public bool RaiseExitOnShutdown { get; set; } = true;
        public Exception? ShutdownExceptionToThrow { get; set; }

        public void RaiseShutdownRequested() =>
            shutdownRequested?.Invoke(this, new ShutdownRequestedEventArgs());

        public void RaiseShutdownRequested(ShutdownRequestedEventArgs args) =>
            shutdownRequested?.Invoke(this, args);

        public void RaiseExit(int exitCode) =>
            exit?.Invoke(this, new ControlledApplicationLifetimeExitEventArgs(exitCode));

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case "get_MainWindow": return mainWindow;
                case "set_MainWindow":
                    mainWindow = args![0] as Window;
                    if (mainWindow is not null && !windows.Contains(mainWindow)) windows.Add(mainWindow);
                    return null;
                case "get_ShutdownMode": return shutdownMode;
                case "set_ShutdownMode": shutdownMode = (ShutdownMode)args![0]!; return null;
                case "get_Args": return Array.Empty<string>();
                case "get_Windows": return windows;
                case "add_ShutdownRequested": shutdownRequested += (EventHandler<ShutdownRequestedEventArgs>)args![0]!; return null;
                case "remove_ShutdownRequested": shutdownRequested -= (EventHandler<ShutdownRequestedEventArgs>)args![0]!; return null;
                case "add_Exit": exit += (EventHandler<ControlledApplicationLifetimeExitEventArgs>)args![0]!; return null;
                case "remove_Exit": exit -= (EventHandler<ControlledApplicationLifetimeExitEventArgs>)args![0]!; return null;
                case "add_Startup": startup += (EventHandler<ControlledApplicationLifetimeStartupEventArgs>)args![0]!; return null;
                case "remove_Startup": startup -= (EventHandler<ControlledApplicationLifetimeStartupEventArgs>)args![0]!; return null;
                case "Shutdown":
                    var code = (int)args![0]!;
                    ShutdownCallCount++;
                    ExitCodes.Add(code);
                    if (ShutdownExceptionToThrow is { } shutdownEx)
                        throw shutdownEx;
                    if (RaiseExitOnShutdown)
                        exit?.Invoke(this, new ControlledApplicationLifetimeExitEventArgs(code));
                    return null;
                case "TryShutdown":
                    var tryCode = args is { Length: > 0 } ? (int)args[0]! : 0;
                    ShutdownCallCount++;
                    ExitCodes.Add(tryCode);
                    if (ShutdownExceptionToThrow is { } tryShutdownEx)
                        throw tryShutdownEx;
                    if (RaiseExitOnShutdown)
                        exit?.Invoke(this, new ControlledApplicationLifetimeExitEventArgs(tryCode));
                    return true;
                default:
                    return targetMethod?.ReturnType.IsValueType == true ? Activator.CreateInstance(targetMethod.ReturnType) : null;
            }
        }
    }

    internal static (IDisposable Scope, Tapal.App.App App) EnterAvaloniaAppScope()
    {
        var locatorType = typeof(Dispatcher).Assembly.GetType("Avalonia.AvaloniaLocator", throwOnError: true)!;
        var enterScope = locatorType.GetMethod("EnterScope", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        var scope = (IDisposable)enterScope.Invoke(null, null)!;
        try
        {
            var app = new Tapal.App.App();
            var currentMutable = locatorType
                .GetProperty("CurrentMutable", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!
                .GetValue(null)!;
            var bindMethod = currentMutable.GetType()
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Single(m => m.Name == "Bind" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
            var registration = bindMethod
                .MakeGenericMethod(typeof(global::Avalonia.Application))
                .Invoke(currentMutable, null)!;
            var toConstantMethod = registration.GetType()
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Single(m => m.Name == "ToConstant" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);
            toConstantMethod
                .MakeGenericMethod(typeof(Tapal.App.App))
                .Invoke(registration, [app]);
            return (scope, app);
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    private sealed class OrdinaryCloseAppHost : IAsyncDisposable
    {
        private readonly IDisposable locatorScope;
        private readonly Func<string?, ServiceProvider>? previousServiceFactory;
        private readonly Func<string?, IExplicitProfileStartupSession?>? previousStartupFactory;
        private readonly string? previousTapalHome;
        private readonly ExplicitProfileStartupSession startupSession;

        public string ProfileId { get; }
        public Tapal.App.App App { get; }
        public DesktopLifetimeProxy DesktopProxy { get; }
        public ServiceProvider Services { get; }
        public IPlatformServices ProfilePlatform { get; }
        public MainWindowViewModel ViewModel { get; }
        public Window MainWindow { get; }

        private OrdinaryCloseAppHost(
            IDisposable locatorScope,
            Func<string?, ServiceProvider>? previousServiceFactory,
            Func<string?, IExplicitProfileStartupSession?>? previousStartupFactory,
            string? previousTapalHome,
            ExplicitProfileStartupSession startupSession,
            string profileId,
            Tapal.App.App app,
            DesktopLifetimeProxy desktopProxy,
            ServiceProvider services,
            MainWindowViewModel viewModel,
            Window mainWindow)
        {
            this.locatorScope = locatorScope;
            this.previousServiceFactory = previousServiceFactory;
            this.previousStartupFactory = previousStartupFactory;
            this.previousTapalHome = previousTapalHome;
            this.startupSession = startupSession;
            ProfileId = profileId;
            App = app;
            DesktopProxy = desktopProxy;
            Services = services;
            ProfilePlatform = services.GetRequiredService<IPlatformServices>();
            ViewModel = viewModel;
            MainWindow = mainWindow;
        }

        public static Task<OrdinaryCloseAppHost> CreateNewProfileAsync(string root, LocalDevelopmentPlatformServices physicalPlatform) =>
            OpenAsync(root, physicalPlatform, existingProfileId: null);

        public static Task<OrdinaryCloseAppHost> ReopenExistingProfileAsync(string root, LocalDevelopmentPlatformServices physicalPlatform, string profileId) =>
            OpenAsync(root, physicalPlatform, existingProfileId: profileId);

        private static async Task<OrdinaryCloseAppHost> OpenAsync(
            string root,
            LocalDevelopmentPlatformServices physicalPlatform,
            string? existingProfileId)
        {
            var startupSession = new ExplicitProfileStartupSession(physicalPlatform, physicalPlatform.Paths.DataDirectory,
                static creator => new DesktopRuleContinuityNativeBacking(creator));
            var prep = existingProfileId is null
                ? await startupSession.CreateDistinctAsync(CancellationToken.None)
                : await startupSession.SelectExistingAsync(existingProfileId, CancellationToken.None);
            await startupSession.JoinAdmittedAsync();
            Assert.Equal(ExplicitProfileStartupDisposition.PreparedRouting, prep.Disposition);
            var profileId = Assert.IsType<string>(prep.ProfileId);
            var services = await startupSession.CreateProviderAsync(prep, CancellationToken.None);
            await startupSession.JoinAdmittedAsync();

            var (scope, app) = EnterAvaloniaAppScope();
            var prevService = Tapal.App.App.ServiceProviderFactory;
            var prevStartup = Tapal.App.App.ProfileStartupFactory;
            var prevHome = Environment.GetEnvironmentVariable("TAPAL_HOME");

            try
            {
                app.Initialize();

                var lifetime = DispatchProxy.Create<IClassicDesktopStyleApplicationLifetime, DesktopLifetimeProxy>();
                var proxy = (DesktopLifetimeProxy)(object)lifetime;
                app.ApplicationLifetime = lifetime;

                Tapal.App.App.ProfileStartupFactory = null;
                Tapal.App.App.ServiceProviderFactory = _ => services;
                Environment.SetEnvironmentVariable("TAPAL_HOME", root);

                app.OnFrameworkInitializationCompleted();

                var vm = services.GetRequiredService<MainWindowViewModel>();
                await vm.InitializeAsync();
                await WaitUntilAsync(
                    () => vm.IsStartupFoundationReady &&
                          vm.CanCheckPreservedComposerInputs &&
                          typeof(MainWindowViewModel).GetProperty("PrivacyChoicesConfirmed", AllInstanceFlags)?.GetValue(vm) is true,
                    "Expected App-hosted MainWindowViewModel startup readiness.");

                var window = Assert.IsType<Window>(lifetime.MainWindow);
                return new OrdinaryCloseAppHost(scope, prevService, prevStartup, prevHome,
                    startupSession, profileId, app, proxy, services, vm, window);
            }
            catch
            {
                Tapal.App.App.ServiceProviderFactory = prevService;
                Tapal.App.App.ProfileStartupFactory = prevStartup;
                Environment.SetEnvironmentVariable("TAPAL_HOME", prevHome);
                scope.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Exception? firstUnexpected = null;
            try
            {
                if (ReadField(App, "shutdownTask") is Task<bool> running)
                    try { await running; } catch (Exception error) { firstUnexpected ??= error; }
                if (ReadField(App, "mainViewModel") is MainWindowViewModel vm)
                    try { await vm.DisposeAsync(); } catch (Exception error) { firstUnexpected ??= error; }
                if (ReadField(App, "services") is ServiceProvider svc)
                {
                    try
                    {
                        if (svc.GetService<IProfileMutationDomainLifetime>() is IComposerRecoveryAttachmentOutputLifetime attach)
                            await attach.CloseComposerRecoveryAttachmentOutputsAsync();
                    }
                    catch { }
                    try
                    {
                        if (svc.GetService<IProfileMutationDomainLifetime>() is { } dom)
                            await dom.CloseProfileMutationDomainAsync();
                    }
                    catch { }
                    try
                    {
                        if (svc.GetService<IProfileDocumentMutationBindingLifetime>() is { } doc)
                            await doc.CloseProfileDocumentBindingsAsync();
                    }
                    catch { }
                    try { await svc.DisposeAsync(); } catch (Exception error) { firstUnexpected ??= error; }
                }
                try { await startupSession.DisposeAsync(); } catch (Exception error) { firstUnexpected ??= error; }
            }
            finally
            {
                Tapal.App.App.ServiceProviderFactory = previousServiceFactory;
                Tapal.App.App.ProfileStartupFactory = previousStartupFactory;
                Environment.SetEnvironmentVariable("TAPAL_HOME", previousTapalHome);
                locatorScope.Dispose();
            }
            if (firstUnexpected is not null)
                ExceptionDispatchInfo.Capture(firstUnexpected).Throw();
        }
    }
}
