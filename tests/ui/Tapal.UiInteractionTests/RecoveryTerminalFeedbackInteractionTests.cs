// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Core.Lifetime;
using Microsoft.Extensions.DependencyInjection;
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

public sealed class RecoveryTerminalFeedbackInteractionTests
{
    [AvaloniaFact]
    public async Task Recovery_check_reports_terminal_availability_after_the_command_notification_throws()
    {
        await using var fixture = await RecoveryFixture.CreateAsync();
        try { await VerifyToolkitNotificationFailureAsync(fixture); }
        catch (Exception body) { fixture.RecordCaseFailure(body); throw; }
    }

    private static async Task VerifyToolkitNotificationFailureAsync(RecoveryFixture fixture)
    {
        var viewModel = fixture.ViewModel;
        var command = viewModel.CheckPreservedComposerInputsCommand;
        var originalInput = ReadInput(viewModel);
        var busyNotifications = new List<bool>();
        var injected = new InvalidOperationException("fixture: command ExecutionTask receiver failed");
        var injectedCount = 0;
        PropertyChangedEventHandler presentation = (_, args) =>
        {
            if (args.PropertyName == nameof(viewModel.IsComposerPreservedInputRunning))
            {
                Assert.True(Dispatcher.UIThread.CheckAccess());
                busyNotifications.Add(viewModel.IsComposerPreservedInputRunning);
            }
        };
        PropertyChangedEventHandler toolkitReceiver = (_, args) =>
        {
            if (args.PropertyName == nameof(IAsyncRelayCommand.ExecutionTask) &&
                command.ExecutionTask is { IsCompleted: false } &&
                Interlocked.CompareExchange(ref injectedCount, 1, 0) == 0)
                throw injected;
        };
        viewModel.PropertyChanged += presentation;
        command.PropertyChanged += toolkitReceiver;
        try
        {
            Assert.True(viewModel.CanCheckPreservedComposerInputs);
            var thrown = Assert.Throws<InvalidOperationException>(() => { _ = command.ExecuteAsync(null); });
            Assert.Same(injected, thrown);
            // The toolkit has stored the SAME product task before calling the
            // throwing receiver. Its later monitor is deliberately not assumed.
            var actual = fixture.Track(Assert.IsAssignableFrom<Task>(command.ExecutionTask));
            var completion = fixture.ObserveOriginalCompletion(actual, command);
            Assert.True(viewModel.IsComposerPreservedInputRunning);
            Assert.False(viewModel.CanCheckPreservedComposerInputs);
            Assert.Equal(1, injectedCount);
            command.PropertyChanged -= toolkitReceiver;

            await fixture.JoinOriginalCompletionAsync(completion);

            Assert.Same(actual, command.ExecutionTask);
            Assert.True(actual.IsCompletedSuccessfully);
            Assert.False(viewModel.IsComposerPreservedInputRunning);
            Assert.True(viewModel.CanCheckPreservedComposerInputs);
            Assert.Contains(true, busyNotifications);
            Assert.False(busyNotifications[^1]);
            Assert.Equal(originalInput, ReadInput(viewModel));
        }
        finally
        {
            command.PropertyChanged -= toolkitReceiver;
            viewModel.PropertyChanged -= presentation;
        }
    }

    [AvaloniaFact]
    public async Task Terminal_callback_cannot_start_a_second_check_but_a_later_explicit_check_can()
    {
        await using var fixture = await RecoveryFixture.CreateAsync();
        try { await VerifyTerminalReentryAsync(fixture); }
        catch (Exception body) { fixture.RecordCaseFailure(body); throw; }
    }

    private static async Task VerifyTerminalReentryAsync(RecoveryFixture fixture)
    {
        var viewModel = fixture.ViewModel;
        var command = viewModel.CheckPreservedComposerInputsCommand;
        var originalInput = ReadInput(viewModel);
        OriginalCompletion? original = null;
        Task? reentrantReturn = null;
        object? frameAfterReentry = null;
        var entered = 0;
        PropertyChangedEventHandler presentation = (_, args) =>
        {
            if (args.PropertyName != nameof(viewModel.IsComposerPreservedInputRunning) ||
                viewModel.IsComposerPreservedInputRunning || original is null ||
                Interlocked.CompareExchange(ref entered, 1, 0) != 0) return;
            Assert.True(Dispatcher.UIThread.CheckAccess());
            Assert.True(original.Actual.IsCompleted);
            Assert.False(original.Reporter.IsCompleted);
            // ExecuteAsync intentionally bypasses CanExecute, as a reentrant
            // subscriber can. A refusal is not a recovery outcome or new ACK.
            reentrantReturn = fixture.Track(command.ExecuteAsync(null));
            frameAfterReentry = fixture.ObserveOriginalCompletion(original.Actual, command).Frame;
        };
        viewModel.PropertyChanged += presentation;
        try
        {
            var first = fixture.Track(command.ExecuteAsync(null));
            original = fixture.ObserveOriginalCompletion(first, command);
            await fixture.JoinOriginalCompletionAsync(original);

            Assert.Equal(1, entered);
            Assert.Same(original.Frame, frameAfterReentry);
            Assert.True(Assert.IsAssignableFrom<Task>(reentrantReturn).IsCompletedSuccessfully);
            Assert.False(viewModel.IsComposerPreservedInputRunning);
            Assert.True(viewModel.CanCheckPreservedComposerInputs);
            Assert.Equal(originalInput, ReadInput(viewModel));
        }
        finally { viewModel.PropertyChanged -= presentation; }

        // Awaiting the exact original reporter above, rather than its callback
        // or a dispatcher no-op, establishes the independent later entry turn.
        var firstCompletion = original ?? throw new XunitException("The original completion was not observed.");
        var later = fixture.Track(command.ExecuteAsync(null));
        var laterCompletion = fixture.ObserveOriginalCompletion(later, command);
        Assert.NotSame(firstCompletion.Actual, later);
        Assert.NotSame(firstCompletion.Frame, laterCompletion.Frame);
        await fixture.JoinOriginalCompletionAsync(laterCompletion);
        Assert.True(later.IsCompletedSuccessfully);
        Assert.True(viewModel.CanCheckPreservedComposerInputs);
        Assert.Equal(originalInput, ReadInput(viewModel));
    }

    // L2768 + L2771 (TAPAL-RECOVERY-TERMINAL-FEEDBACK-END-02): CapacityHeld on 4 distinct inputs stays
    // busy through CaptureRetirement (BorrowActualBytes held) and outer-finally capacity-help publication.
    [AvaloniaFact]
    public async Task CapacityHeld_ResumeBlockedWithFourDistinctInputs_StaysBusyThroughCaptureRetirementAndCapacityHelp_ThenAllowsLaterCheck()
    {
        await using var fixture = await RecoveryFixture.CreateAsync();
        var viewModel = fixture.ViewModel;

        await SetupFourDistinctManagedInputsConflictAsync(fixture, "capacity-held");
        await viewModel.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
        await fixture.JoinOriginalCompletionAsync(
            fixture.ObserveOriginalCompletion(
                Assert.IsAssignableFrom<Task>(ReadField(viewModel, "composerPreservedActualAction")),
                viewModel.CheckPreservedComposerInputsCommand));
        Assert.True(viewModel.HasManagedComposerCopies);
        Assert.Equal(2, viewModel.ComposerPreservedCopies.Count(item => item.IsActive));
        var copy = viewModel.ComposerPreservedCopies.First(item => item.IsActive);

        ComposerRecoveryAttachmentOutput.Use? heldUse = null;
        object? heldChoice = null;
        var sawBusyDuringInnerFinally = false;
        var sawCapacityHelpStatus = false;
        var capacityHelpText = viewModel.ShellLocalization["composer.preserved.capacity-help"].Text;

        void OnChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(viewModel.CanCheckPreservedComposerInputs) && heldUse is null)
            {
                var choice = ReadField(viewModel, "composerManagedChoice");
                if (choice is not null && ReadField(choice, "CapacityHeld") is true &&
                    ReadField(choice, "Capture") is ComposerRecoveryCodec.Captured capture &&
                    capture.Snapshot.Attachments.Count > 0)
                {
                    heldChoice = choice;
                    heldUse = ComposerRecoveryAttachmentOutput.BorrowActualBytes(capture.Snapshot);
                    sawBusyDuringInnerFinally = viewModel.IsComposerPreservedInputRunning;
                }
            }
            if (args.PropertyName == nameof(viewModel.ComposerPreservedInputStatus) &&
                viewModel.ComposerPreservedInputStatus == capacityHelpText)
                sawCapacityHelpStatus = true;
        }

        viewModel.PropertyChanged += OnChanged;
        try
        {
            var actual = copy.ResumeCommand.ExecuteAsync(null);
            var completion = fixture.ObserveOriginalCompletion(actual, copy.ResumeCommand);

            await WaitUntilAsync(
                () => heldUse is not null && ReadField(heldChoice!, "CaptureRetirement") is Task,
                "Expected CapacityHeld capture retirement to begin while BorrowActualBytes is held.");

            var retirementTask = Assert.IsAssignableFrom<Task>(ReadField(heldChoice!, "CaptureRetirement"));
            Assert.True(sawBusyDuringInnerFinally);
            Assert.False(retirementTask.IsCompleted);
            Assert.False(actual.IsCompleted);
            Assert.True(viewModel.IsComposerPreservedInputRunning);
            Assert.False(viewModel.CanCheckPreservedComposerInputs);
            Assert.False(sawCapacityHelpStatus);

            var reentrant = viewModel.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
            Assert.Same(actual, reentrant);

            heldUse!.Dispose();
            heldUse = null;

            await fixture.JoinOriginalCompletionAsync(completion);
            Assert.True(actual.IsCompletedSuccessfully);
            Assert.True(retirementTask.IsCompletedSuccessfully);
            Assert.True(sawCapacityHelpStatus);
            Assert.Equal(capacityHelpText, viewModel.ComposerPreservedInputStatus);
            Assert.False(viewModel.IsComposerPreservedInputRunning);
            Assert.True(viewModel.CanCheckPreservedComposerInputs);

            var laterCheck = viewModel.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
            var laterCompletion = fixture.ObserveOriginalCompletion(laterCheck, viewModel.CheckPreservedComposerInputsCommand);
            Assert.NotSame(actual, laterCheck);
            await fixture.JoinOriginalCompletionAsync(laterCompletion);
            Assert.True(laterCheck.IsCompletedSuccessfully);
        }
        finally
        {
            heldUse?.Dispose();
            viewModel.PropertyChanged -= OnChanged;
        }
    }

    // L2768 + L2774 (TAPAL-RECOVERY-TERMINAL-FEEDBACK-END-05): Independent close joins in-flight action
    // and observers/dispatch, and revokes late terminal UI ready publication across the close cut.
    [AvaloniaFact]
    public async Task IndependentClose_WaitsForInFlightActionAndRevokesLateDispatchWithoutStaleReady()
    {
        await using (var inFlightFixture = await RecoveryFixture.CreateAsync())
        {
            var vm = inFlightFixture.ViewModel;
            var pathLock = (SemaphoreSlim)ReadField(inFlightFixture.Services.GetRequiredService<ComposerRecoveryService>(), "pathLock")!;
            await pathLock.WaitAsync();
            var pathLockHeld = true;
            try
            {
                var actual = vm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
                var completion = inFlightFixture.ObserveOriginalCompletion(actual, vm.CheckPreservedComposerInputsCommand);

                await WaitUntilAsync(() => ReadField(vm, "composerPreservedCheck") is not null,
                    "Expected Check to enter StartAsync before independent close.");

                var closeTask = vm.DisposeAsync().AsTask();
                Assert.True((bool)ReadField(vm, "composerPreservedClosed")!);
                Assert.False(closeTask.IsCompleted);

                pathLockHeld = false;
                pathLock.Release();

                await closeTask;
                await completion.Actual;
                await completion.Observer;
                await completion.Reporter;
                if (completion.Dispatch is { } dispatch)
                    await dispatch;

                Assert.True(actual.IsCompletedSuccessfully);
                Assert.True(completion.Observer.IsCompletedSuccessfully);
                Assert.True(completion.Reporter.IsCompletedSuccessfully);
                Assert.False((bool)ReadField(completion.Frame, "HasUnreceivedReturn", isProperty: true)!);
            }
            finally
            {
                if (pathLockHeld) pathLock.Release();
            }
        }

        await using (var cutFixture = await RecoveryFixture.CreateAsync())
        {
            var vm = cutFixture.ViewModel;
            var readyAfterCloseEmitted = false;
            var actual = vm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
            var completion = cutFixture.ObserveOriginalCompletion(actual, vm.CheckPreservedComposerInputsCommand);

            // Schedule close ahead of Background-priority terminal UI dispatch once Actual finishes.
            _ = actual.ContinueWith(_ =>
                Dispatcher.UIThread.Post(new Action(() =>
                {
                    if ((bool)ReadField(vm, "composerPreservedClosed")!) return;
                    vm.PropertyChanged += (_, args) =>
                    {
                        if (args.PropertyName == nameof(vm.IsComposerPreservedInputRunning) &&
                            !vm.IsComposerPreservedInputRunning)
                            readyAfterCloseEmitted = true;
                    };
                    _ = vm.DisposeAsync().AsTask();
                }), DispatcherPriority.Send),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            await actual;
            await completion.Observer;
            await completion.Reporter;
            if (completion.Dispatch is { } lateDispatch)
                await lateDispatch;
            await vm.DisposeAsync();

            Assert.True((bool)ReadField(vm, "composerPreservedClosed")!);
            Assert.True((bool)ReadField(completion.Frame, "PublicationRevoked")!);
            Assert.False((bool)ReadField(completion.Frame, "PublicationReturnedNormally")!);
            Assert.False(readyAfterCloseEmitted);
        }
    }

    // L2768 + L2775 (TAPAL-RECOVERY-TERMINAL-FEEDBACK-END-06): Reentrant sync Dispose/DisposeAsync inside setup
    // NotifyActivity, setup catch status/NotifyActivity, and async catch status refuses without setting closed.
    [AvaloniaFact]
    public async Task SynchronousSetupAndCatchCallbacks_RefuseReentrantSelfOrAncestorClose_WithoutPoisoningOriginalReservation()
    {
        // Subcase A: Setup NotifyActivity callback refuses sync & async reentrant self-close.
        await using (var setupFixture = await RecoveryFixture.CreateAsync())
        {
            var vm = setupFixture.ViewModel;
            InvalidOperationException? syncCloseRefusal = null;
            InvalidOperationException? asyncCloseRefusal = null;
            var checkedOnce = false;

            void OnChanged(object? sender, PropertyChangedEventArgs args)
            {
                if (!checkedOnce && args.PropertyName == nameof(vm.IsComposerPreservedInputRunning) &&
                    vm.IsComposerPreservedInputRunning)
                {
                    checkedOnce = true;
                    syncCloseRefusal = Assert.Throws<InvalidOperationException>(() => vm.Dispose());
                    asyncCloseRefusal = Assert.Throws<InvalidOperationException>(() => _ = vm.DisposeAsync());
                }
            }

            vm.PropertyChanged += OnChanged;
            try
            {
                var actual = vm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
                var completion = setupFixture.ObserveOriginalCompletion(actual, vm.CheckPreservedComposerInputsCommand);
                await setupFixture.JoinOriginalCompletionAsync(completion);

                Assert.NotNull(syncCloseRefusal);
                Assert.NotNull(asyncCloseRefusal);
                Assert.False((bool)ReadField(vm, "composerPreservedClosed")!);
                Assert.False((bool)ReadField(vm, "backgroundOwnedWorkClosed")!);
                Assert.True(actual.IsCompletedSuccessfully);
            }
            finally
            {
                vm.PropertyChanged -= OnChanged;
            }
        }

        // Subcase B: Sync setup failure BEFORE BeginComposerPreservedCompletion enters catch under setupInvocation.
        await using (var syncCatchFixture = await RecoveryFixture.CreateAsync())
        {
            var vm = syncCatchFixture.ViewModel;
            await SeedSavedConflictAsync(syncCatchFixture, "sync-catch");

            // Overflow MaximumOrdinaryCharacters so BuildComposerRecoverySnapshot throws before BeginComposerPreservedCompletion.
            vm.Composer.Subject = new string('x', DraftRequestCapture.MaximumOrdinaryCharacters + 1);
            InvalidOperationException? catchSyncCloseRefusal = null;
            InvalidOperationException? catchAsyncCloseRefusal = null;
            var heldStatusText = vm.ShellLocalization["composer.preserved.held"].Text;

            void OnCatchChanged(object? sender, PropertyChangedEventArgs args)
            {
                if (catchSyncCloseRefusal is null &&
                    args.PropertyName == nameof(vm.ComposerPreservedInputStatus) &&
                    vm.ComposerPreservedInputStatus == heldStatusText)
                {
                    catchSyncCloseRefusal = Assert.Throws<InvalidOperationException>(() => vm.Dispose());
                    catchAsyncCloseRefusal = Assert.Throws<InvalidOperationException>(() => _ = vm.DisposeAsync());
                }
            }

            vm.PropertyChanged += OnCatchChanged;
            try
            {
                var actual = vm.KeepBothComposerInputsCommand.ExecuteAsync(null);
                var completion = syncCatchFixture.ObserveOriginalCompletion(actual, vm.KeepBothComposerInputsCommand);
                var fault = await Assert.ThrowsAsync<InvalidOperationException>(() => actual);
                await completion.Observer;
                await completion.Reporter;
                if (completion.Dispatch is { } dispatch)
                    await dispatch;

                Assert.NotNull(catchSyncCloseRefusal);
                Assert.NotNull(catchAsyncCloseRefusal);
                Assert.False((bool)ReadField(vm, "composerPreservedClosed")!);
                Assert.True((bool)ReadField(completion.Frame, "BindingConfirmed")!);
                Assert.Same(fault, ReadField(vm, "composerPreservedFailure"));
                Assert.Null(ReadField(vm, "composerPreservedRetirementFailure"));
                syncCatchFixture.AllowExpectedCloseFault(fault);
            }
            finally
            {
                vm.PropertyChanged -= OnCatchChanged;
            }
        }

        // Subcase C: Async body catch composer.preserved.held callback refuses reentrant self-close.
        await using (var asyncCatchFixture = await RecoveryFixture.CreateAsync())
        {
            var vm = asyncCatchFixture.ViewModel;
            await SeedSavedConflictAsync(asyncCatchFixture, "async-catch");

            // Advance revision on disk after capture so Keep's CAS fails asynchronously inside RunComposerPreservedActionAsync.
            var external = asyncCatchFixture.Services.GetRequiredService<ComposerRecoveryService>();
            var current = await external.ReadStateAsync(CancellationToken.None);
            Assert.NotNull(current);
            await external.CompareExchangeAsync(current!, current! with { Subject = "Racing-Conflict" }, CancellationToken.None);

            InvalidOperationException? asyncCatchSyncCloseRefusal = null;
            InvalidOperationException? asyncCatchAsyncCloseRefusal = null;
            var heldStatusText = vm.ShellLocalization["composer.preserved.held"].Text;

            void OnAsyncCatchChanged(object? sender, PropertyChangedEventArgs args)
            {
                if (asyncCatchSyncCloseRefusal is null &&
                    args.PropertyName == nameof(vm.ComposerPreservedInputStatus) &&
                    vm.ComposerPreservedInputStatus == heldStatusText)
                {
                    asyncCatchSyncCloseRefusal = Assert.Throws<InvalidOperationException>(() => vm.Dispose());
                    asyncCatchAsyncCloseRefusal = Assert.Throws<InvalidOperationException>(() => _ = vm.DisposeAsync());
                }
            }

            vm.PropertyChanged += OnAsyncCatchChanged;
            try
            {
                var actual = vm.KeepBothComposerInputsCommand.ExecuteAsync(null);
                var completion = asyncCatchFixture.ObserveOriginalCompletion(actual, vm.KeepBothComposerInputsCommand);
                var fault = await Assert.ThrowsAnyAsync<Exception>(() => actual);
                await completion.Observer;
                await completion.Reporter;
                if (completion.Dispatch is { } dispatch)
                    await dispatch;

                Assert.NotNull(asyncCatchSyncCloseRefusal);
                Assert.NotNull(asyncCatchAsyncCloseRefusal);
                Assert.False((bool)ReadField(vm, "composerPreservedClosed")!);
                Assert.Same(fault, ReadField(vm, "composerPreservedFailure"));
                asyncCatchFixture.AllowExpectedCloseFault(fault);
            }
            finally
            {
                vm.PropertyChanged -= OnAsyncCatchChanged;
            }
        }
    }

    // L2768 + L2776 (TAPAL-RECOVERY-TERMINAL-FEEDBACK-END-07): Outer-finally capacity-help status and notify
    // callbacks reuse the synchronous invocation marker to refuse self-close, and preserve fault custody on throw.
    [AvaloniaFact]
    public async Task CapacityHeldOuterFinallyPublication_RefusesReentrantSelfClose_AndRetainsBodyFaultsOnThrow()
    {
        // Subcase A: Outer-finally capacity-help callback refuses reentrant self/ancestor close.
        await using (var refusalFixture = await RecoveryFixture.CreateAsync())
        {
            var vm = refusalFixture.ViewModel;
            await SetupFourDistinctManagedInputsConflictAsync(refusalFixture, "end07-refusal");
            await vm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
            await refusalFixture.JoinOriginalCompletionAsync(
                refusalFixture.ObserveOriginalCompletion(
                    Assert.IsAssignableFrom<Task>(ReadField(vm, "composerPreservedActualAction")),
                    vm.CheckPreservedComposerInputsCommand));
            Assert.Equal(2, vm.ComposerPreservedCopies.Count(item => item.IsActive));
            var copy = vm.ComposerPreservedCopies.First(item => item.IsActive);

            InvalidOperationException? syncCloseRefusal = null;
            InvalidOperationException? asyncCloseRefusal = null;
            var capacityHelpText = vm.ShellLocalization["composer.preserved.capacity-help"].Text;

            void OnChanged(object? sender, PropertyChangedEventArgs args)
            {
                if (syncCloseRefusal is null &&
                    args.PropertyName == nameof(vm.ComposerPreservedInputStatus) &&
                    vm.ComposerPreservedInputStatus == capacityHelpText)
                {
                    syncCloseRefusal = Assert.Throws<InvalidOperationException>(() => vm.Dispose());
                    asyncCloseRefusal = Assert.Throws<InvalidOperationException>(() => _ = vm.DisposeAsync());
                }
            }

            vm.PropertyChanged += OnChanged;
            try
            {
                var actual = copy.ResumeCommand.ExecuteAsync(null);
                var completion = refusalFixture.ObserveOriginalCompletion(actual, copy.ResumeCommand);
                await refusalFixture.JoinOriginalCompletionAsync(completion);

                Assert.NotNull(syncCloseRefusal);
                Assert.NotNull(asyncCloseRefusal);
                Assert.False((bool)ReadField(vm, "composerPreservedClosed")!);
                Assert.Null(ReadField(vm, "composerPreservedRetirementFailure"));
            }
            finally
            {
                vm.PropertyChanged -= OnChanged;
            }
        }

        // Subcase B: Outer-finally capacity-help callback fault preserves error on actual & retirement without false clean close.
        await using (var faultFixture = await RecoveryFixture.CreateAsync())
        {
            var vm = faultFixture.ViewModel;
            await SetupFourDistinctManagedInputsConflictAsync(faultFixture, "end07-fault");
            await vm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
            await faultFixture.JoinOriginalCompletionAsync(
                faultFixture.ObserveOriginalCompletion(
                    Assert.IsAssignableFrom<Task>(ReadField(vm, "composerPreservedActualAction")),
                    vm.CheckPreservedComposerInputsCommand));
            Assert.Equal(2, vm.ComposerPreservedCopies.Count(item => item.IsActive));
            var copy = vm.ComposerPreservedCopies.First(item => item.IsActive);

            var capacityHelpText = vm.ShellLocalization["composer.preserved.capacity-help"].Text;
            var sentinel = new SentinelFeedbackException("outer-finally-capacity-help-fault");

            void OnFaultChanged(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(vm.ComposerPreservedInputStatus) &&
                    vm.ComposerPreservedInputStatus == capacityHelpText)
                    throw sentinel;
            }

            vm.PropertyChanged += OnFaultChanged;
            try
            {
                var actual = copy.ResumeCommand.ExecuteAsync(null);
                var completion = faultFixture.ObserveOriginalCompletion(actual, copy.ResumeCommand);
                var actualError = await Assert.ThrowsAsync<SentinelFeedbackException>(() => actual);
                Assert.Same(sentinel, actualError);

                await completion.Observer;
                await completion.Reporter;
                if (completion.Dispatch is { } dispatch)
                    await dispatch;

                Assert.True((bool)ReadField(completion.Frame, "BindingConfirmed")!);
                Assert.Same(sentinel, ReadField(vm, "composerPreservedRetirementFailure"));
                Assert.False(vm.IsComposerPreservedInputRunning);

                faultFixture.AllowExpectedCloseFault(sentinel);
                var closeError = await Assert.ThrowsAsync<SentinelFeedbackException>(() => vm.DisposeAsync().AsTask());
                Assert.Same(sentinel, closeError);
            }
            finally
            {
                vm.PropertyChanged -= OnFaultChanged;
            }
        }
    }

    // L2768 + L2777 (TAPAL-RECOVERY-TERMINAL-FEEDBACK-END-08): Changed locale/editor/wrong-thread/headless actor
    // preserves newer user edits & actor affinity without corrupting genuine task-running truth.
    [AvaloniaFact]
    public async Task ChangedEditorLocaleWrongThreadAndHeadlessActor_PreservesNewInput_AndRespectsAffinityAndCloseCut()
    {
        await using var fixture = await RecoveryFixture.CreateAsync();
        var viewModel = fixture.ViewModel;
        viewModel.ComposeNewCommand.Execute(null);
        var originalIdleStatus = viewModel.ComposerPreservedInputStatus;
        var pathLock = (SemaphoreSlim)ReadField(fixture.Services.GetRequiredService<ComposerRecoveryService>(), "pathLock")!;
        await pathLock.WaitAsync();
        var pathLockHeld = true;
        Task actual;
        OriginalCompletion completion;
        try
        {
            actual = viewModel.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
            completion = fixture.ObserveOriginalCompletion(actual, viewModel.CheckPreservedComposerInputsCommand);

            await WaitUntilAsync(() => ReadField(viewModel, "composerPreservedCheck") is not null,
                "Expected Check to enter StartAsync before mid-flight locale change.");

            // Mutate locale and raw composer text while operation is in flight.
            viewModel.UseEnglishInterfaceLanguageCommand.Execute(null);
            viewModel.Composer.Subject = "Newer User Draft After Check";
            viewModel.Composer.Body = "Preserved Raw Editor Text";
        }
        finally
        {
            if (pathLockHeld)
            {
                pathLockHeld = false;
                pathLock.Release();
            }
        }
        var expectedInput = ReadInput(viewModel);

        await fixture.JoinOriginalCompletionAsync(completion);

        Assert.Equal(expectedInput, ReadInput(viewModel));
        Assert.True(viewModel.ShellLocalization.UsesEnglish);
        Assert.False(viewModel.IsComposerPreservedInputRunning);
        Assert.True(viewModel.CanCheckPreservedComposerInputs);
        // Old-locale check status must not overwrite newer locale presentation.
        Assert.Equal(originalIdleStatus, viewModel.ComposerPreservedInputStatus);

        // Background thread call is refused without touching UI completion or input.
        Task? offThreadResult = null;
        var worker = new Thread(() =>
        {
            offThreadResult = viewModel.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
        });
        worker.Start();
        worker.Join();
        Assert.NotNull(offThreadResult);
        Assert.True(offThreadResult!.IsCompletedSuccessfully);
        Assert.Same(completion.Frame, ReadField(viewModel, "composerPreservedCompletion"));
        Assert.Equal(expectedInput, ReadInput(viewModel));

        // Separate headless-bound VM refuses live UI action affinity without starting.
        var headlessRoot = Path.Combine(Path.GetTempPath(), "tapal-recovery-headless-end08-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(headlessRoot);
        var headlessActor = new StatusPresentationHeadlessActor(pendingCapacity: 16);
        await using var headlessServices = AppCompositionRoot.Build(
            headlessRoot,
            liveUiPresentationActor: false,
            headlessPresentationActor: headlessActor.Binding,
            mcpPresentationHost: headlessActor);
        MainWindowViewModel? headlessVm = null;
        try
        {
            async Task<T> RunOnHeadlessAsync<T>(Func<T> action)
            {
                var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
                var submission = headlessActor.TrySubmitNormal(() =>
                {
                    try { tcs.SetResult(action()); }
                    catch (Exception error) { tcs.SetException(error); }
                });
                Assert.Equal(StatusActorAdmission.Accepted, submission.Admission);
                Assert.NotNull(submission.Receipt);
                Assert.Equal(StatusActorTurnOutcome.Completed, await submission.Receipt!.Settlement);
                return await tcs.Task;
            }

            headlessVm = await RunOnHeadlessAsync(() => headlessServices.GetRequiredService<MainWindowViewModel>());
            await await RunOnHeadlessAsync(headlessVm.InitializeAsync);
            Assert.False((bool)typeof(MainWindowViewModel).GetProperty("CanOwnComposerInputCloseContext", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(headlessVm)!);
            var affinityError = await Assert.ThrowsAnyAsync<Exception>(() =>
                (Task)typeof(MainWindowViewModel)
                    .GetMethod("InvokeBackgroundOwnedUiTaskAsync", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(Func<Task>)])!
                    .Invoke(headlessVm, [new Func<Task>(() => Task.CompletedTask)])!);
            Assert.Contains("StatusPresentation", affinityError.GetType().Name, StringComparison.Ordinal);
        }
        finally
        {
            if (headlessVm is not null)
                await headlessVm.DisposeAsync();
            await headlessActor.CloseAdmission();
            await headlessActor.Completion;
            try
            {
                if (headlessServices.GetService<IProfileMutationDomainLifetime>() is IComposerRecoveryAttachmentOutputLifetime attach)
                    await attach.CloseComposerRecoveryAttachmentOutputsAsync();
            }
            catch { }
            try
            {
                if (headlessServices.GetService<IProfileMutationDomainLifetime>() is { } dom)
                    await dom.CloseProfileMutationDomainAsync();
            }
            catch { }
            try
            {
                if (headlessServices.GetService<IProfileDocumentMutationBindingLifetime>() is { } doc)
                    await doc.CloseProfileDocumentBindingsAsync();
            }
            catch { }
        }
    }

    // L2768 + L2778 (TAPAL-RECOVERY-TERMINAL-FEEDBACK-END-09): Terminal reporting fault is captured in both
    // OriginalTaskAwaitReceipt and frame/retirement, blocks later actions, and propagates on DisposeAsync.
    [AvaloniaFact]
    public async Task TerminalReportingFailure_RetainedInReceiptAndFrame_BlocksLaterActionsAndPreservesDebtOnClose()
    {
        await using var fixture = await RecoveryFixture.CreateAsync();
        var viewModel = fixture.ViewModel;
        var reportingSentinel = new SentinelFeedbackException("terminal-reporting-throw");
        fixture.AllowExpectedCloseFault(reportingSentinel);
        Task? actualTask = null;

        void OnChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (actualTask is { IsCompletedSuccessfully: true } &&
                args.PropertyName == nameof(viewModel.IsComposerPreservedInputRunning) &&
                !viewModel.IsComposerPreservedInputRunning)
                throw reportingSentinel;
        }

        viewModel.PropertyChanged += OnChanged;
        try
        {
            actualTask = viewModel.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
            var completion = fixture.ObserveOriginalCompletion(actualTask, viewModel.CheckPreservedComposerInputsCommand);

            await completion.Actual;
            await completion.Observer;
            var reporterFault = await Assert.ThrowsAsync<SentinelFeedbackException>(() => completion.Reporter);
            Assert.Same(reportingSentinel, reporterFault);
            Assert.NotNull(completion.Dispatch);
            var dispatchFault = await Assert.ThrowsAsync<SentinelFeedbackException>(() => completion.Dispatch!);
            Assert.Same(reportingSentinel, dispatchFault);

            Assert.Same(reportingSentinel, ReadField(completion.Frame, "ReportingFailure"));
            Assert.Same(reportingSentinel, ReadField(viewModel, "composerPreservedRetirementFailure"));
            Assert.False((bool)ReadField(completion.Frame, "PublicationReturnedNormally")!);
            Assert.False((bool)ReadField(completion.Frame, "PublicationRevoked")!);
            Assert.False((bool)ReadField(completion.Frame, "ReportingFinished")!);

            var receipt = Assert.IsType<OriginalTaskAwaitReceipt>(ReadField(completion.Frame, "Receipt"));
            Assert.True(receipt.PhasesObserved);
            Assert.False(receipt.ReportingIncomplete);
            Assert.Equal(1, receipt.ReportingFailureCount);
            Assert.Same(reportingSentinel, receipt.GetReportingFailure(0));
            Assert.Same(ReadField(completion.Frame, "ReportingReceiver"), receipt.GetReportingFailureReceiver(0));

            Assert.False(viewModel.CanCheckPreservedComposerInputs);
            var blockedFollowUp = viewModel.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
            Assert.True(blockedFollowUp.IsCompletedSuccessfully);
            Assert.Same(completion.Frame, ReadField(viewModel, "composerPreservedCompletion"));

            fixture.AllowExpectedCloseFault(reportingSentinel);
            var closeError = await Assert.ThrowsAsync<SentinelFeedbackException>(() => viewModel.DisposeAsync().AsTask());
            Assert.Same(reportingSentinel, closeError);
        }
        finally
        {
            viewModel.PropertyChanged -= OnChanged;
        }
    }

    // L2768 + L2779 (TAPAL-RECOVERY-TERMINAL-FEEDBACK-END-10): Verifies confirmed-Bind sync setup throw behavior
    // and direct OriginalTaskAwait/OperationAdmission contracts. Note: Fault injection into internal
    // Reservation.Bind inside StartComposerPreservedAction holds without App/Framework source edits.
    [AvaloniaFact]
    public async Task OriginalTaskAwaitAndOperationAdmission_RetainRetentionFailureSeparately_AndSkipTerminalBindReplay()
    {
        // Part 1: Confirmed Bind before NotifyActivity throws -> catch preserves setup error without Bind replay.
        await using (var fixture = await RecoveryFixture.CreateAsync())
        {
            var vm = fixture.ViewModel;
            var notifySentinel = new SentinelFeedbackException("notify-activity-after-bind");
            fixture.AllowExpectedCloseFault(notifySentinel);
            var threw = false;

            void OnNotify(object? sender, PropertyChangedEventArgs args)
            {
                if (!threw && args.PropertyName == nameof(vm.IsComposerPreservedInputRunning) &&
                    vm.IsComposerPreservedInputRunning)
                {
                    threw = true;
                    throw notifySentinel;
                }
            }

            vm.PropertyChanged += OnNotify;
            try
            {
                var actual = vm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
                var completion = fixture.ObserveOriginalCompletion(actual, vm.CheckPreservedComposerInputsCommand);
                var thrown = await Assert.ThrowsAsync<SentinelFeedbackException>(() => actual);
                Assert.Same(notifySentinel, thrown);

                await completion.Observer;
                await completion.Reporter;
                if (completion.Dispatch is { } dispatch)
                    await dispatch;

                Assert.True((bool)ReadField(completion.Frame, "BindingConfirmed")!);
                Assert.Null(ReadField(vm, "composerPreservedUnconfirmedBinding"));
                Assert.Same(notifySentinel, ReadField(vm, "composerPreservedFailure"));

                var receipt = Assert.IsType<OriginalTaskAwaitReceipt>(ReadField(completion.Frame, "Receipt"));
                Assert.True(receipt.RetentionReturnedNormally);
                Assert.True(receipt.PhasesObserved);
                Assert.Same(notifySentinel, receipt.AwaitFailure);
                fixture.AllowExpectedCloseFault(notifySentinel);
            }
            finally
            {
                vm.PropertyChanged -= OnNotify;
            }
        }

        // Part 2: Direct OriginalTaskAwaitReceipt + OperationAdmission guarantees without test-only production hooks.
        var retentionError = new SentinelFeedbackException("retention-registration-fault");
        var bodyError = new SentinelFeedbackException("original-task-body-fault");
        var owner = new object();
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiptOnly = new OriginalTaskAwaitReceipt(owner, tcs.Task, _ => throw retentionError, laterReportingFailureCapacity: 1);
        var observeTask = OriginalTaskAwait.ObserveAsync(receiptOnly);
        Assert.True(receiptOnly.RetentionEntered);
        Assert.False(receiptOnly.RetentionReturnedNormally);
        Assert.Same(retentionError, receiptOnly.RetentionFailure);
        tcs.SetException(bodyError);
        await observeTask;
        Assert.True(receiptOnly.PhasesObserved);
        Assert.Same(bodyError, receiptOnly.AwaitFailure);
        Assert.Same(retentionError, receiptOnly.FirstFailure);

        var admission = new OperationAdmission(1);
        Assert.True(admission.TryReserve(out var reservation));
        Assert.NotNull(reservation);
        var workTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        reservation!.Bind(workTcs.Task);
        reservation.Bind(workTcs.Task);
        Assert.Throws<InvalidOperationException>(() => reservation.Bind(Task.CompletedTask));
        var drainTask = admission.CloseAdmission();
        Assert.False(drainTask.IsCompleted);
        workTcs.SetResult(true);
        await drainTask;

        var invAdmission = new OperationAdmission(1);
        Assert.True(invAdmission.TryReserveInvocationWithAccountingReceipts(out var invReservation));
        Assert.NotNull(invReservation);
        Assert.True(invReservation!.TryAbortBeforeInvoke(out var noEntry));
        Assert.NotNull(noEntry);
        Assert.True(invReservation.IsNoEntryProofFor(invAdmission, noEntry!));
    }

    private sealed class SentinelFeedbackException(string message) : Exception(message);

    private static async Task SeedSavedConflictAsync(RecoveryFixture fixture, string tag)
    {
        var vm = fixture.ViewModel;
        var profilePlatform = fixture.Services.GetRequiredService<IPlatformServices>();
        Directory.CreateDirectory(profilePlatform.Paths.CacheDirectory);
        var savedPath = Path.Combine(profilePlatform.Paths.CacheDirectory, $"{tag}-saved.txt");
        await File.WriteAllBytesAsync(savedPath, Encoding.UTF8.GetBytes($"saved-{tag}"));

        vm.ComposeNewCommand.Execute(null);
        vm.Composer.To = $"{tag}-b@example.com";
        vm.Composer.Subject = $"Saved B {tag}";
        vm.Composer.Body = $"Saved Body B {tag}";
        await vm.AddComposerAttachmentFilesAsync([savedPath]);
        await WaitUntilAsync(
            () => vm.HasComposerRecovery &&
                  ReadField(vm, "composerRecoveryState") is ComposerRecoverySnapshot s &&
                  !s.IsRetired &&
                  s.Subject == $"Saved B {tag}" &&
                  s.Body == $"Saved Body B {tag}" &&
                  s.Attachments.Count == 1 &&
                  ((SemaphoreSlim)ReadField(vm, "composerRecoveryGate")!).CurrentCount == 1,
            "Expected initial draft recovery snapshot to persist.");

        typeof(MainWindowViewModel).GetField("composerRecoveryConflict", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(vm, true);

        while (vm.Composer.Attachments.Count > 0)
            vm.Composer.Attachments[0].RemoveCommand.Execute(null);
        var attachPath = Path.Combine(profilePlatform.Paths.CacheDirectory, $"{tag}-raw.txt");
        await File.WriteAllBytesAsync(attachPath, Encoding.UTF8.GetBytes($"raw-attachment-{tag}"));
        vm.Composer.To = $"{tag}-c@example.com";
        vm.Composer.Subject = $"Raw C {tag}";
        vm.Composer.Body = $"Raw Body C {tag}";
        await vm.AddComposerAttachmentFilesAsync([attachPath]);
        await WaitUntilAsync(() => vm.CanKeepBothComposerInputs, "Expected conflict state allowing KeepBothComposerInputs.");
    }

    private static async Task SetupFourDistinctManagedInputsConflictAsync(RecoveryFixture fixture, string tag)
    {
        var vm = fixture.ViewModel;
        await SeedSavedConflictAsync(fixture, tag);

        // 1. Keep Legacy pair (Main=Saved B, Archive=(Saved B, Raw C))
        var keepTask = vm.KeepBothComposerInputsCommand.ExecuteAsync(null);
        await fixture.JoinOriginalCompletionAsync(fixture.ObserveOriginalCompletion(keepTask, vm.KeepBothComposerInputsCommand));

        // 2. Check -> Upgrade to Managed 2 slots (Slot0=Saved B, Slot1=Raw C, Main=Saved B)
        var checkTask = vm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
        await fixture.JoinOriginalCompletionAsync(fixture.ObserveOriginalCompletion(checkTask, vm.CheckPreservedComposerInputsCommand));
        Assert.True(vm.CanUpgradePreservedComposerInputs);
        var upgradeTask = vm.UpgradePreservedComposerInputsCommand.ExecuteAsync(null);
        await fixture.JoinOriginalCompletionAsync(fixture.ObserveOriginalCompletion(upgradeTask, vm.UpgradePreservedComposerInputsCommand));

        // 3. Check -> UseObservedMain to clear conflict hold, then update Main to M via Composer edit.
        var check2Task = vm.CheckPreservedComposerInputsCommand.ExecuteAsync(null);
        await fixture.JoinOriginalCompletionAsync(fixture.ObserveOriginalCompletion(check2Task, vm.CheckPreservedComposerInputsCommand));
        Assert.True(vm.CanUseObservedComposerRecovery);
        var useTask = vm.UseObservedComposerRecoveryCommand.ExecuteAsync(null);
        await fixture.JoinOriginalCompletionAsync(fixture.ObserveOriginalCompletion(useTask, vm.UseObservedComposerRecoveryCommand));

        vm.Composer.Subject = $"Main M {tag}";
        vm.Composer.Body = $"Body M {tag}";
        await WaitUntilAsync(
            () => ReadField(vm, "composerRecoveryState") is ComposerRecoverySnapshot m &&
                  m.Subject == $"Main M {tag}" &&
                  m.Body == $"Body M {tag}" &&
                  ((SemaphoreSlim)ReadField(vm, "composerRecoveryGate")!).CurrentCount == 1,
            "Expected Main M snapshot persisted while Managed slots remain intact.");

        // 4. External save M2 + raw editor edit D -> 4 distinct inputs (Main=M2, Slot0=B, Slot1=C, Editor=D).
        var profilePlatform = fixture.Services.GetRequiredService<IPlatformServices>();
        var external = fixture.Services.GetRequiredService<ComposerRecoveryService>();
        var latest = await external.ReadStateAsync(CancellationToken.None);
        Assert.NotNull(latest);
        await external.ReplaceUnpreparedDraftAsync(latest!, latest! with
        {
            Subject = $"Main M2 {tag}",
            Body = $"Body M2 {tag}",
            RecoveryId = Guid.NewGuid().ToString("N")
        }, CancellationToken.None);

        var attachD = Path.Combine(profilePlatform.Paths.CacheDirectory, $"{tag}-raw-d.txt");
        await File.WriteAllBytesAsync(attachD, Encoding.UTF8.GetBytes($"raw-d-{tag}"));
        vm.Composer.Subject = $"Editor D {tag}";
        vm.Composer.Body = $"Editor Body D {tag}";
        await vm.AddComposerAttachmentFilesAsync([attachD]);
        await WaitUntilAsync(
            () => (bool)ReadField(vm, "composerRecoveryConflict")! &&
                  ((SemaphoreSlim)ReadField(vm, "composerRecoveryGate")!).CurrentCount == 1,
            "Expected conflict on 4th distinct input before resuming slot.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string failureMessage)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            if (DateTime.UtcNow > deadline)
                throw new XunitException(failureMessage);
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static object? ReadField(object target, string name, bool isProperty = false)
    {
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        if (isProperty)
            return target.GetType().GetProperty(name, Flags)?.GetValue(target)
                ?? throw new XunitException("Property not found: " + name);
        return target.GetType().GetField(name, Flags)?.GetValue(target)
            ?? target.GetType().GetProperty(name, Flags)?.GetValue(target);
    }

    private static (string From, string To, string Cc, string Bcc, string Subject, string Body)
        ReadInput(MainWindowViewModel actual) => (actual.Composer.From, actual.Composer.To,
            actual.Composer.Cc, actual.Composer.Bcc, actual.Composer.Subject, actual.Composer.Body);

    // Observation only: no field writes, frame fabrication, synthetic business
    // task, receipt flags or test-only production guard bypass. Public behavior
    // supplies assertions; these original tasks supply the genuine full joins.
    private sealed record OriginalCompletion(object Frame, Task Actual, Task Observer, Task Reporter)
    {
        internal Task? Dispatch => Frame.GetType().GetField("Dispatch", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(Frame) as Task;
    }

    private sealed class RecoveryFixture : IAsyncDisposable
    {
        private static readonly object heldGate = new();
        private static readonly List<RecoveryFixture> heldFixtures = [];
        private readonly string root;
        private readonly LocalDevelopmentPlatformServices physicalPlatform;
        private readonly ExplicitProfileStartupSession startup;
        private readonly List<Task> operations = [];
        private ServiceProvider? services;
        private MainWindowViewModel? viewModel;
        private Task? initialize, viewModelClose, providerClose, startupClose, close;
        private Exception? firstBodyFailure, firstRetirementFailure, expectedCloseFault;
        private bool retainedAfterFailure;
        internal MainWindowViewModel ViewModel => viewModel ?? throw new XunitException("The actual fixture VM was not received.");
        internal ServiceProvider Services => services ?? throw new XunitException("The actual fixture services were not received.");
        internal IPlatformServices PhysicalPlatform => physicalPlatform;
        internal void AllowExpectedCloseFault(Exception actual) => expectedCloseFault ??= actual;

        private RecoveryFixture(string actualRoot)
        {
            root = actualRoot;
            // Explicit false preferences avoid native preference observers.
            // All App secrets use this original private file SecretStore.
            physicalPlatform = new(root, prefersReducedMotion: false, prefersDarkTheme: false);
            physicalPlatform.SetNetworkAvailableForTesting(false);
            // The real desktop native provider remains responsible for Rules
            // continuity. Its constructor is memory-only, with the exact real
            // creator passed by the retained original startup/catalog route.
            startup = new(physicalPlatform, physicalPlatform.Paths.DataDirectory,
                static creator => new DesktopRuleContinuityNativeBacking(creator));
        }

        internal static async Task<RecoveryFixture> CreateAsync()
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            Assert.True(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows(),
                "This genuine desktop-native fixture requires a supported desktop host.");
            var tempBase = Path.GetFullPath(Path.GetTempPath());
            if (OperatingSystem.IsMacOS())
            {
                if (tempBase.StartsWith("/var/", StringComparison.Ordinal))
                    tempBase = "/private" + tempBase;
                else if (tempBase.StartsWith("/tmp/", StringComparison.Ordinal))
                    tempBase = "/private" + tempBase;
            }
            var root = Path.Combine(tempBase, "tapal-recovery-terminal-interaction-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var fixture = new RecoveryFixture(root); // Retained before the first producer.
            try
            {
                Console.WriteLine("Retained recovery fixture namespace/evidence: " + fixture.root);
                var preparation = await fixture.startup.CreateDistinctAsync(CancellationToken.None);
                await fixture.startup.JoinAdmittedAsync();
                Assert.Equal(ExplicitProfileStartupDisposition.PreparedRouting, preparation.Disposition);
                var profileId = Assert.IsType<string>(preparation.ProfileId);
                fixture.services = await fixture.startup.CreateProviderAsync(preparation, CancellationToken.None);
                await fixture.startup.JoinAdmittedAsync();
                var actualPlatform = fixture.services.GetRequiredService<IPlatformServices>();
                Assert.Same(fixture.physicalPlatform.SecretStore, actualPlatform.SecretStore);
                Assert.Equal(Path.Combine(fixture.physicalPlatform.Paths.DataDirectory, "profiles-v1", profileId, "config"),
                    actualPlatform.Paths.ConfigDirectory);
                fixture.viewModel = fixture.services.GetRequiredService<MainWindowViewModel>();
                fixture.initialize = fixture.viewModel.InitializeAsync();
                await fixture.initialize;
                Assert.True(fixture.viewModel.IsStartupFoundationReady);
                Assert.True(fixture.viewModel.CanCheckPreservedComposerInputs);
                return fixture;
            }
            catch (Exception body)
            {
                fixture.firstBodyFailure ??= body;
                try { await fixture.DisposeAsync(); }
                catch { /* The exact failure/owners stay in the held fixture below. */ }
                fixture.RetainFailedFixture();
                ExceptionDispatchInfo.Capture(body).Throw(); throw;
            }
        }

        internal Task Track(Task actual)
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            operations.Add(actual);
            return actual;
        }

        internal void RecordCaseFailure(Exception actual) => firstBodyFailure ??= actual;

        internal OriginalCompletion ObserveOriginalCompletion(Task actual, IAsyncRelayCommand command)
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            var frame = ReadRequiredField(ViewModel, "composerPreservedCompletion");
            Assert.Same(ViewModel, ReadRequiredField(frame, "Owner"));
            Assert.Same(actual, ReadRequiredField(frame, "Actual"));
            Assert.Same(command, ReadRequiredField(frame, "Activity"));
            return new(frame, actual,
                Track(Assert.IsAssignableFrom<Task>(ReadRequiredField(frame, "Observer"))),
                Track(Assert.IsAssignableFrom<Task>(ReadRequiredField(frame, "Reporter"))));
        }

        private static object ReadRequiredField(object actual, string name) =>
            actual.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(actual)
            ?? throw new XunitException("The original recovery completion field was not received: " + name);

        internal async Task JoinOriginalCompletionAsync(OriginalCompletion actual)
        {
            await actual.Actual;
            await actual.Observer;
            await actual.Reporter;
            if (actual.Dispatch is { } dispatch)
                await dispatch;
            Assert.True(Dispatcher.UIThread.CheckAccess());
            Assert.True(actual.Observer.IsCompletedSuccessfully);
            Assert.True(actual.Reporter.IsCompletedSuccessfully);
        }

        public ValueTask DisposeAsync()
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            return new(close ??= CloseAsync());
        }

        private async Task CloseAsync()
        {
            // Independent caller only. No timeout, cancelled test signal or
            // completed result is substituted for an admitted original return.
            foreach (var actual in operations)
                try { await actual; }
                catch (Exception body) when (ReferenceEquals(body, expectedCloseFault)) { }
                catch (Exception body) { firstBodyFailure ??= body; }
            if (initialize is not null)
                try { await initialize; }
                catch (Exception body) when (ReferenceEquals(body, expectedCloseFault)) { }
                catch (Exception body) { firstBodyFailure ??= body; }
            if (viewModel is not null)
            {
                viewModelClose = viewModel.DisposeAsync().AsTask();
                try { await viewModelClose; }
                catch (Exception error) when (ReferenceEquals(error, expectedCloseFault)) { }
                catch (Exception retirement)
                {
                    firstRetirementFailure ??= retirement;
                    RetainFailedFixture();
                }
            }
            if (services is not null)
            {
                try
                {
                    if (services.GetService<IProfileMutationDomainLifetime>() is IComposerRecoveryAttachmentOutputLifetime attach)
                        await attach.CloseComposerRecoveryAttachmentOutputsAsync();
                }
                catch { }
                try
                {
                    if (services.GetService<IProfileMutationDomainLifetime>() is { } dom)
                        await dom.CloseProfileMutationDomainAsync();
                }
                catch { }
                try
                {
                    if (services.GetService<IProfileDocumentMutationBindingLifetime>() is { } doc)
                        await doc.CloseProfileDocumentBindingsAsync();
                }
                catch { }
                providerClose = services.DisposeAsync().AsTask();
                try { await providerClose; }
                catch (Exception error) when (ReferenceEquals(error, expectedCloseFault)) { }
                catch (Exception retirement)
                {
                    firstRetirementFailure ??= retirement;
                    RetainFailedFixture();
                }
            }
            startupClose = startup.DisposeAsync().AsTask();
            try { await startupClose; }
            catch (Exception retirement)
            {
                firstRetirementFailure ??= retirement;
                RetainFailedFixture();
            }
            // Keep the allocated filesystem evidence even on clean close.
            // The original native provider deliberately persists its isolated
            // Rules anchor/key and fixed namespaced lockfile; it exposes no
            // deletion route. Do not silently orphan that namespace or claim
            // that releasing handles deletes persistent native continuity.
            if ((firstBodyFailure ?? firstRetirementFailure) is { } failure)
            {
                RetainFailedFixture();
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }

        private void RetainFailedFixture()
        {
            lock (heldGate)
            {
                if (retainedAfterFailure) return;
                heldFixtures.Add(this);
                retainedAfterFailure = true;
            }
        }
    }
}
