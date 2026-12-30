// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Core.Recovery;
using Innvt.Framework.Chat.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

[Collection("TapalGlobalTodoAndCalendarDayEndSequential")]
public sealed class JournalLogicalRefusalEndTests
{
    private const BindingFlags AllInstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Type CoalescerType = typeof(OriginalCheckpointCoalescer<,,>);

    [Fact]
    public async Task Tapal_journal_logical_refusal_end_01_foreign_active_read_resolves_only_via_manual_save_ack_or_exact_discard_and_stays_held_on_raw_nullable_failed_reads()
    {
        // Part 1: Real same-profile foreign Active observed read -> full writer return, zero publication ->
        // manual Save ACK resolves exact source-assigned refused Run/capture/ordinal after same actual inner Full.
        {
            var createCalls = 0;
            await using var fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign Active Title", "Foreign Active Body"),
                onCreateJournalIfCurrent: (store, epoch, opId, draft, ct) =>
                {
                    createCalls++;
                    return store.CreateJournalEntryIfProfileCurrentAsync(epoch, opId, draft, ct);
                });

            object? reader1 = null;
            object? logicalRun1 = null;
            object? logicalCapture1 = null;
            long logicalOrdinal1 = 0;

            await fixture.OnActorAsync(async () =>
            {
                fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                fixture.ViewModel.NewJournalCommand.Execute(null);
                fixture.ViewModel.JournalDraftTitle = "Local Save Draft";
                fixture.ViewModel.JournalDraftBody = "Local Save Body";

                await WaitUntilAsync(() =>
                {
                    reader1 = Reflect.Field(fixture.ViewModel, "journalAutoReader");
                    return reader1 is not null && Reflect.Field<bool>(reader1, "Returned");
                });

                var prep = Reflect.Field(reader1!, "Preparation")!;
                logicalRun1 = Reflect.Field(reader1!, "LogicalRun");
                logicalCapture1 = Reflect.Field(reader1!, "LogicalCapture");
                logicalOrdinal1 = Reflect.Field<long>(reader1!, "LogicalOfferVersion");

                Assert.NotNull(logicalRun1);
                Assert.NotNull(logicalCapture1);
                Assert.True(logicalOrdinal1 >= 1);
                Assert.True(fixture.KeyReadCount >= 1);

                var readSettlement = (ProfileDocumentMutationOwnership.MutationSettlement)Reflect.Field(prep, "ReadSettlement")!;
                Assert.True(readSettlement.ManagedWriterRetirementConfirmed);

                var readOutcome = Assert.IsType<DocumentReadOutcome<JournalUnfinishedWorkPayload>>(Reflect.Field(prep, "ReadOutcome"));
                Assert.Equal(DocumentReadDisposition.Observed, readOutcome.Disposition);
                Assert.Equal(VersionedDocumentState.Active, readOutcome.Observation!.Record.State);

                // Zero publication occurred on the automatic writer.
                Assert.False(Reflect.Field<bool>(logicalCapture1!, "PublishEntered"));
                Assert.Null(Reflect.Field(logicalCapture1!, "PublishTask"));
                Assert.Null(Reflect.Field(logicalCapture1!, "PublishOutcome"));
                Assert.False(Reflect.Field<bool>(logicalCapture1!, "MemoryResolved"));

                Assert.True(Reflect.TypedRunRefused(logicalRun1!));
                Assert.False(Reflect.TypedRunRefusalResolved(logicalRun1!));
                Assert.False(fixture.IsCoalescerHeld());
                Assert.True(Reflect.Prop<bool>(fixture.ViewModel, "HasUnresolvedJournalLogicalPreparation"));
                Assert.True(Reflect.Prop<bool>(fixture.ViewModel, "HasJournalAutomaticRecoveryPending"));

                // Close is held while logical refusal remains unresolved.
                Assert.False(await fixture.ViewModel.PrepareJournalOrdinaryDesktopCloseAsync());
                Assert.Equal(fixture.ViewModel.ShellLocalization["journal.recovery-close-held"].Text, fixture.ViewModel.JournalRecoveryStatus);
                fixture.ViewModel.ReleaseJournalOrdinaryDesktopClose();

                Assert.True(fixture.ViewModel.CanSaveJournal);
                await fixture.ViewModel.SaveJournalCommand.ExecuteAsync(null);
            });

            Assert.Equal(1, createCalls);
            Assert.Equal(fixture.ViewModel.ShellLocalization["journal.saved"].Text, fixture.ViewModel.Journal.Status);
            Assert.True(Reflect.Field<bool>(reader1!, "LogicalResolutionReturned"));
            Assert.True(Reflect.TypedRunRefusalResolved(logicalRun1!));
            Assert.True(Reflect.Field<bool>(logicalCapture1!, "MemoryResolved"));
            Assert.False(Reflect.Prop<bool>(fixture.ViewModel, "HasUnresolvedJournalLogicalPreparation"));
            Assert.False(Reflect.Prop<bool>(fixture.ViewModel, "HasJournalAutomaticRecoveryPending"));

            await fixture.OnActorAsync(async () =>
            {
                Assert.True(await fixture.ViewModel.PrepareJournalOrdinaryDesktopCloseAsync());
                fixture.ViewModel.ReleaseJournalOrdinaryDesktopClose();

                // Foreign checkpoint on disk must still be untouched ("Foreign Active Title").
                await fixture.ViewModel.CheckKeptJournalCommand.ExecuteAsync(null);
                Assert.True(fixture.ViewModel.HasKeptJournal);
                var obs = (IObservedDocumentState<JournalUnfinishedWorkPayload>?)Reflect.Field(fixture.ViewModel, "journalRecoveryObservation");
                Assert.Equal("Foreign Active Title", obs?.Record.ImmutablePayload?.Editor.Title);
            });
        }

        // Part 2: Exact Discard resolves only the source-assigned refused Run/capture/ordinal with zero publication.
        {
            await using var fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign Discard Intact", "Untouched body"));

            object? reader = null;
            object? run = null;
            object? capture = null;

            await fixture.OnActorAsync(async () =>
            {
                fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                fixture.ViewModel.NewJournalCommand.Execute(null);
                fixture.ViewModel.JournalDraftTitle = "Local Discard Draft";

                await WaitUntilAsync(() =>
                {
                    reader = Reflect.Field(fixture.ViewModel, "journalAutoReader");
                    return reader is not null && Reflect.Field<bool>(reader, "Returned");
                });

                run = Reflect.Field(reader!, "LogicalRun")!;
                capture = Reflect.Field(reader!, "LogicalCapture")!;
                Assert.False(Reflect.Field<bool>(capture, "PublishEntered"));
                Assert.True(Reflect.TypedRunRefused(run));
                Assert.False(Reflect.TypedRunRefusalResolved(run));

                await fixture.ViewModel.DiscardJournalCommand.ExecuteAsync(null);
                Assert.False(fixture.ViewModel.Journal.EditorOpen);
            });

            Assert.True(Reflect.Field<bool>(reader!, "LogicalResolutionReturned"));
            Assert.True(Reflect.TypedRunRefusalResolved(run!));
            Assert.True(Reflect.Field<bool>(capture!, "MemoryResolved"));
            Assert.False(Reflect.Prop<bool>(fixture.ViewModel, "HasUnresolvedJournalLogicalPreparation"));
            Assert.False(Reflect.Prop<bool>(fixture.ViewModel, "HasJournalAutomaticRecoveryPending"));

            await fixture.OnActorAsync(async () =>
            {
                await fixture.ViewModel.CheckKeptJournalCommand.ExecuteAsync(null);
                Assert.True(fixture.ViewModel.HasKeptJournal);
                var obs = (IObservedDocumentState<JournalUnfinishedWorkPayload>?)Reflect.Field(fixture.ViewModel, "journalRecoveryObservation");
                Assert.Equal("Foreign Discard Intact", obs?.Record.ImmutablePayload?.Editor.Title);
            });
        }

        // Part 3a: Nullable preparation (unpaired UTF-16 surrogate) stays held.
        {
            var fixture = await JournalLogicalFixture.CreateAsync();
            try
            {
                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);
                    fixture.ViewModel.JournalDraftBody = new string((char)0xd800, 1);

                    await WaitUntilAsync(() => fixture.IsCoalescerHeld());
                });

                var reader = Reflect.Field(fixture.ViewModel, "journalAutoReader")!;
                var prep = Reflect.Field(reader, "Preparation")!;
                var run = Reflect.Field(prep, "Run")!;
                var offer = Reflect.Field(prep, "Offer")!;

                Assert.Null(Reflect.Field(offer, "Payload"));
                Assert.True(fixture.IsCoalescerHeld());
                Assert.False(Reflect.TypedRunRefused(run));
                Assert.False(Reflect.TypedRunRefusalResolved(run));
                Assert.False(Reflect.Prop<bool>(fixture.ViewModel, "HasUnresolvedJournalLogicalPreparation"));
                Assert.Equal(fixture.ViewModel.ShellLocalization["journal.recovery-held"].Text, fixture.ViewModel.JournalRecoveryStatus);

                await AssertThrowsHeldOrRunFailureAsync(() =>
                    fixture.OnActorAsync(() => fixture.ViewModel.PrepareJournalOrdinaryDesktopCloseAsync()));
                await AssertThrowsHeldOrRunFailureAsync(() => fixture.DisposeAsync().AsTask());
            }
            catch
            {
                await fixture.ForceCleanupAsync();
                throw;
            }
            await fixture.ForceCleanupAsync();
        }

        // Part 3b: Failed read (key read throws) stays held.
        {
            var fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign For Failed Read", "Body"),
                onReadJournalKey: (_, _, _) => Task.FromException<string?>(new IOException("Simulated keychain read fault.")));
            try
            {
                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);
                    fixture.ViewModel.JournalDraftTitle = "Failed Key Read Draft";

                    await WaitUntilAsync(() => fixture.IsCoalescerHeld());
                });

                var reader = Reflect.Field(fixture.ViewModel, "journalAutoReader")!;
                var prep = Reflect.Field(reader, "Preparation")!;
                var run = Reflect.Field(prep, "Run")!;
                Assert.True(fixture.IsCoalescerHeld());
                Assert.False(Reflect.TypedRunRefused(run));
                Assert.False(Reflect.TypedRunRefusalResolved(run));
                Assert.False(Reflect.Prop<bool>(fixture.ViewModel, "HasUnresolvedJournalLogicalPreparation"));
                Assert.Equal(fixture.ViewModel.ShellLocalization["journal.recovery-held"].Text, fixture.ViewModel.JournalRecoveryStatus);

                await AssertThrowsHeldOrRunFailureAsync(() => fixture.DisposeAsync().AsTask());
            }
            catch
            {
                await fixture.ForceCleanupAsync();
                throw;
            }
            await fixture.ForceCleanupAsync();
        }

        // Part 3c: Raw / malformed encrypted bytes on disk & binding-refused read stay held.
        {
            var fixture = await JournalLogicalFixture.CreateAsync(
                corruptRawCheckpointBytes: Encoding.UTF8.GetBytes("{malformed-raw-json"));
            try
            {
                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);
                    fixture.ViewModel.JournalDraftTitle = "Raw Corrupt Read Draft";

                    await WaitUntilAsync(() => fixture.IsCoalescerHeld());
                });

                var reader = Reflect.Field(fixture.ViewModel, "journalAutoReader")!;
                var prep = Reflect.Field(reader, "Preparation")!;
                var run = Reflect.Field(prep, "Run")!;
                var readOutcome = Reflect.Field(prep, "ReadOutcome") as DocumentReadOutcome<JournalUnfinishedWorkPayload>;
                var firstFailure = Reflect.Field(prep, "FirstFailure") as Exception;

                Assert.True(firstFailure is not null || readOutcome is { Disposition: not DocumentReadDisposition.Observed });
                Assert.True(fixture.IsCoalescerHeld());
                Assert.False(Reflect.TypedRunRefused(run));
                Assert.False(Reflect.TypedRunRefusalResolved(run));
                Assert.False(Reflect.Prop<bool>(fixture.ViewModel, "HasUnresolvedJournalLogicalPreparation"));
                Assert.Equal(fixture.ViewModel.ShellLocalization["journal.recovery-held"].Text, fixture.ViewModel.JournalRecoveryStatus);

                await AssertThrowsHeldOrRunFailureAsync(() => fixture.DisposeAsync().AsTask());
            }
            catch
            {
                await fixture.ForceCleanupAsync();
                throw;
            }
            await fixture.ForceCleanupAsync();
        }

        // Part 3d: Binding closed synchronously after queueing causes PrepareJournalAutoAsync currentness refusal (null return) -> stays held.
        {
            var fixture = await JournalLogicalFixture.CreateAsync();
            try
            {
                Task? closeBindingsTask = null;
                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);
                    fixture.ViewModel.JournalDraftTitle = "Refused Binding Read Draft";
                    closeBindingsTask = fixture.Services.GetRequiredService<IProfileDocumentMutationBindingLifetime>()
                        .CloseProfileDocumentBindingsAsync();
                });

                await closeBindingsTask!.WaitAsync(TimeSpan.FromSeconds(5));
                await WaitUntilAsync(() => fixture.IsCoalescerHeld());

                var reader = Reflect.Field(fixture.ViewModel, "journalAutoReader")!;
                var prep = Reflect.Field(reader, "Preparation");
                var run = prep is not null
                    ? Reflect.Field(prep, "Run")!
                    : Reflect.Field(Reflect.Field(fixture.ViewModel, "journalAutoParent")!, "Run")!;

                if (prep is not null)
                {
                    Assert.Null(Reflect.Field(prep, "ReadOutcome"));
                }
                Assert.True(fixture.IsCoalescerHeld());
                Assert.False(Reflect.TypedRunRefused(run));
                Assert.False(Reflect.TypedRunRefusalResolved(run));
                Assert.Equal(fixture.ViewModel.ShellLocalization["journal.recovery-held"].Text, fixture.ViewModel.JournalRecoveryStatus);

                await AssertThrowsHeldOrRunFailureAsync(() => fixture.DisposeAsync().AsTask());
            }
            catch
            {
                await fixture.ForceCleanupAsync();
                throw;
            }
            await fixture.ForceCleanupAsync();
        }
    }

    [Fact]
    public async Task Tapal_journal_logical_refusal_end_02_retains_typed_task_result_and_scopes_getters_to_pre_cut_reader()
    {
        var readEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var interceptOnce = true;

        await using var fixture = await JournalLogicalFixture.CreateAsync(
            seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign For Typed Retention", "Foreign body"),
            onReadJournalKey: async (_, _, readActual) =>
            {
                if (interceptOnce)
                {
                    interceptOnce = false;
                    readEntered.TrySetResult(true);
                    await releaseRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                return await readActual();
            });

        var sawDrainCallback = false;
        object? callbackTypedTask = null;
        object? callbackTypedOutcome = null;
        bool callbackClassificationFinal = false;
        bool callbackPublishEntered = false;

        await fixture.OnActorAsync(async () =>
        {
            fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
            await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
            fixture.ViewModel.NewJournalCommand.Execute(null);
            fixture.ViewModel.JournalDraftTitle = "Draft Before Cut";
        });

        await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var coalescer = fixture.GetCoalescer();
        var activeOffer = Reflect.Field(fixture.ViewModel, "journalAutoAccepted")!;
        var activeParent = Reflect.Field(fixture.ViewModel, "journalAutoParent")!;
        var activeRun = Reflect.Field(activeParent, "Run")!;

        // Pre-cut Reader acquires valid getters ONLY inside its ambient invocation, and refuses after return or off-context.
        object? capturedPreCutUse = null;
        await RunPreCutReaderScopeAsync(coalescer, preCutUse =>
        {
            capturedPreCutUse = preCutUse;
            Assert.Same(activeRun, Reflect.Prop(preCutUse, "CurrentRun"));
            Assert.Same(activeOffer, Reflect.Prop(preCutUse, "PendingCapture"));
            Assert.Equal(1L, Reflect.Prop<long?>(preCutUse, "PendingOfferVersion"));
        });

        // Returned source use refuses getters.
        Assert.Throws<InvalidOperationException>(() => InvokeSourceGetter(capturedPreCutUse!, "CurrentRun"));
        Assert.Throws<InvalidOperationException>(() => InvokeSourceGetter(capturedPreCutUse!, "PendingCapture"));
        Assert.Throws<InvalidOperationException>(() => InvokeSourceGetter(capturedPreCutUse!, "PendingOfferVersion"));

        // Observe typed Task/outcome retention at drain callback boundary and before any body/start.
        fixture.ViewModel.PropertyChanged += (_, _) =>
        {
            if (Reflect.Field<bool>(activeRun, "ClassificationFinal") && !sawDrainCallback)
            {
                sawDrainCallback = true;
                callbackTypedTask = Reflect.TypedRunPreparationTask(activeRun);
                callbackTypedOutcome = Reflect.TypedRunPreparationOutcome(activeRun);
                callbackClassificationFinal = Reflect.Field<bool>(activeRun, "ClassificationFinal");
                callbackPublishEntered = Reflect.Field<bool>(activeOffer, "PublishEntered");
            }
        };

        releaseRead.TrySetResult(true);

        object? reader = null;
        await WaitUntilAsync(() =>
        {
            reader = Reflect.Field(fixture.ViewModel, "journalAutoReader");
            return reader is not null && Reflect.Field<bool>(reader, "Returned");
        });

        var preparation = Reflect.Field(reader!, "Preparation")!;
        var prepTask = (Task)Reflect.Field(preparation, "FullTask")!;
        var prepOutcome = Reflect.Field(preparation, "Outcome")!;

        Assert.True(sawDrainCallback);
        Assert.Same(prepTask, callbackTypedTask);
        Assert.True(prepTask.IsCompletedSuccessfully);
        Assert.Same(prepOutcome, callbackTypedOutcome);
        Assert.True(callbackClassificationFinal);
        Assert.False(callbackPublishEntered);

        // Once classified RefusedBeforePublication, input is closed -> a new Reader is refused.
        Assert.Throws<InvalidOperationException>(() =>
            Reflect.Invoke(coalescer, "AcquireOriginalCohortReader", new object()));

        // Independent raw copied aliases do not authorize getters or resolution.
        var originalCapture = Reflect.Field(activeOffer, "Capture")!;
        var aliasCapture = CloneCaptureAlias(originalCapture);
        var aliasOffer = CreateOfferAlias(activeOffer, aliasCapture);

        await RunPendingResolutionScopeAsync(coalescer, resUse =>
        {
            var aliasResolved = Reflect.Invoke<bool>(
                resUse,
                "ResolvePreparationRefusalExact",
                activeRun,
                aliasOffer,
                1L);
            Assert.False(aliasResolved);

            var state = Reflect.Invoke(resUse, "ReadPendingResolutionState")!;
            Assert.False(Reflect.Prop<bool>(state, "LogicalRefusalResolved"));
        });

        // Standalone raw ErrorReceipt refuses failure views.
        var errorReceiptType = CoalescerType.GetNestedType("ErrorReceipt", BindingFlags.Public | BindingFlags.NonPublic)!
            .MakeGenericType(coalescer.GetType().GetGenericArguments());
        var standaloneErrorReceipt = Activator.CreateInstance(errorReceiptType)!;
        Assert.Null(Reflect.Prop(standaloneErrorReceipt, "Receiver"));
        Assert.False(Reflect.TypedRunRefusalResolved(activeRun));
        Assert.True(Reflect.Prop<bool>(fixture.ViewModel, "HasUnresolvedJournalLogicalPreparation"));

        // Exact Discard still cleanly resolves the real refusal.
        await fixture.OnActorAsync(() => fixture.ViewModel.DiscardJournalCommand.ExecuteAsync(null));
        Assert.True(Reflect.TypedRunRefusalResolved(activeRun));
        Assert.False(Reflect.Prop<bool>(fixture.ViewModel, "HasUnresolvedJournalLogicalPreparation"));
    }

    [Fact]
    public async Task Tapal_journal_logical_refusal_end_03_newer_b_equal_aba_keep_own_ordinal_and_context_changes_refuse_resolution()
    {
        // Part 1: B and ABA equal during paused read retain ordinal 3 without memory resolution or storage ACK.
        {
            var readEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var interceptOnce = true;

            var fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign ABA", "Body"),
                onReadJournalKey: async (_, _, readActual) =>
                {
                    if (interceptOnce)
                    {
                        interceptOnce = false;
                        readEntered.TrySetResult(true);
                        await releaseRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    return await readActual();
                });

            try
            {
                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);
                    fixture.ViewModel.JournalDraftTitle = "Title A";
                });

                await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var offerA = Reflect.Field(fixture.ViewModel, "journalAutoAccepted")!;
                Assert.Equal(1L, Reflect.Field<long?>(offerA, "Version"));

                // Edit to B (ordinal 2) then back to A (ABA equal text, ordinal 3) while read 1 is paused.
                await fixture.OnActorAsync(() =>
                {
                    fixture.ViewModel.JournalDraftTitle = "Title B";
                    fixture.ViewModel.JournalDraftTitle = "Title A";
                    return Task.CompletedTask;
                });

                var offerAba = Reflect.Field(fixture.ViewModel, "journalAutoAccepted")!;
                Assert.NotSame(offerA, offerAba);
                Assert.Equal(3L, Reflect.Field<long?>(offerAba, "Version"));

                releaseRead.TrySetResult(true);

                await WaitUntilAsync(() =>
                {
                    var r = Reflect.Field(fixture.ViewModel, "journalAutoReader");
                    return r is not null && Reflect.Field<bool>(r, "Returned");
                });

                var reader = Reflect.Field(fixture.ViewModel, "journalAutoReader")!;
                Assert.Same(offerA, Reflect.Field(reader, "LogicalCapture"));
                Assert.Equal(1L, Reflect.Field<long>(reader, "LogicalOfferVersion"));
                Assert.False(Reflect.Field<bool>(offerAba, "MemoryResolved"));

                var mailStore = (ILocalJournalStore)fixture.Services.GetRequiredService<ILocalMailStore>();
                var page = await mailStore.SearchJournalAsync(new JournalQuery(), new PageRequest(0, 10), CancellationToken.None);
                Assert.Empty(page.Items);

                // Edit revision mismatch prevents ABA from resolving A1 (`SameJournalAutoInput` false), confirming no false resolution.
                await fixture.OnActorAsync(() => fixture.ViewModel.DiscardJournalCommand.ExecuteAsync(null));
                Assert.False(Reflect.TypedRunRefusalResolved(Reflect.Field(reader, "LogicalRun")!));
                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.DisposeAsync().AsTask());
            }
            finally
            {
                releaseRead.TrySetResult(true);
                await fixture.ForceCleanupAsync();
            }
        }

        // Part 2: New B during manual Save ACK of A -> A resolves ONLY its own ordinal; B remains pending with its own ordinal and zero ACK.
        {
            var cohort2Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCohort2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var readCount = 0;
            var injectBOnSaveAck = false;
            JournalLogicalFixture? fixture = null;

            fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign B Pending", "Body"),
                onReadJournalKey: async (_, _, readActual) =>
                {
                    if (Interlocked.Increment(ref readCount) == 2)
                    {
                        cohort2Entered.TrySetResult(true);
                        await releaseCohort2.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    return await readActual();
                },
                onCreateJournalIfCurrent: async (store, epoch, opId, draft, ct) =>
                {
                    var result = await store.CreateJournalEntryIfProfileCurrentAsync(epoch, opId, draft, ct);
                    if (injectBOnSaveAck)
                    {
                        injectBOnSaveAck = false;
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            fixture!.ViewModel.JournalDraftTitle = "Pending B";
                        });
                    }
                    return result;
                });
            try
            {
                object? readerA = null;
                object? offerA = null;
                object? runA = null;

                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);
                    fixture.ViewModel.JournalDraftTitle = "Manual A";

                    await WaitUntilAsync(() =>
                    {
                        readerA = Reflect.Field(fixture.ViewModel, "journalAutoReader");
                        return readerA is not null && Reflect.Field<bool>(readerA, "Returned");
                    });

                    offerA = Reflect.Field(readerA!, "LogicalCapture")!;
                    runA = Reflect.Field(readerA!, "LogicalRun")!;

                    injectBOnSaveAck = true;
                    await fixture.ViewModel.SaveJournalCommand.ExecuteAsync(null);
                });

                await cohort2Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var offerB = Reflect.Field(fixture.ViewModel, "journalAutoAccepted")!;
                var ordinalB = Reflect.Field<long?>(offerB, "Version")!.Value;
                Assert.NotSame(offerA, offerB);
                Assert.True(ordinalB > 1L);
                Assert.True(Reflect.TypedRunRefusalResolved(runA!));
                Assert.True(Reflect.Field<bool>(offerA!, "MemoryResolved"));
                Assert.False(Reflect.Field<bool>(offerB, "MemoryResolved"));

                var mailStore = (ILocalJournalStore)fixture.Services.GetRequiredService<ILocalMailStore>();
                var savedEntries = await mailStore.SearchJournalAsync(new JournalQuery(), new PageRequest(0, 10), CancellationToken.None);
                var onlySaved = Assert.Single(savedEntries.Items);
                Assert.Equal("Manual A", onlySaved.Entry.Title);

                releaseCohort2.TrySetResult(true);
                await WaitUntilAsync(() =>
                {
                    var r = Reflect.Field(fixture.ViewModel, "journalAutoReader");
                    return r is not null && !ReferenceEquals(r, readerA) && Reflect.Field<bool>(r, "Returned");
                });

                var readerB = Reflect.Field(fixture.ViewModel, "journalAutoReader")!;
                Assert.Equal(ordinalB, Reflect.Field<long>(readerB, "LogicalOfferVersion"));
                Assert.False(Reflect.Field<bool>(offerB, "MemoryResolved"));

                await fixture.OnActorAsync(() => fixture.ViewModel.DiscardJournalCommand.ExecuteAsync(null));
                await fixture.DisposeAsync();
            }
            catch
            {
                await fixture.ForceCleanupAsync();
                throw;
            }
        }

        // Part 3: Context changes (route / setup-close) refuse logical resolution.
        {
            // 3a: Route change during manual Save ACK
            var switchRoute = false;
            JournalLogicalFixture? fixture = null;
            fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign Route", "Body"),
                onCreateJournalIfCurrent: async (store, epoch, opId, draft, ct) =>
                {
                    var result = await store.CreateJournalEntryIfProfileCurrentAsync(epoch, opId, draft, ct);
                    if (switchRoute)
                    {
                        switchRoute = false;
                        await fixture!.OnActorAsync(() =>
                        {
                            var vm = fixture.ViewModel;
                            vm.SelectedNavigationItem = vm.NavigationItems.First(i => i.Section == ShellSection.Inbox);
                            return Task.CompletedTask;
                        });
                    }
                    return result;
                });
            try
            {
                object? reader = null;
                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);
                    fixture.ViewModel.JournalDraftTitle = "Route Change Draft";

                    await WaitUntilAsync(() =>
                    {
                        reader = Reflect.Field(fixture.ViewModel, "journalAutoReader");
                        return reader is not null && Reflect.Field<bool>(reader, "Returned");
                    });

                    switchRoute = true;
                    await fixture.ViewModel.SaveJournalCommand.ExecuteAsync(null);
                });

                var run = Reflect.Field(reader!, "LogicalRun")!;
                Assert.False(Reflect.Field<bool>(reader!, "LogicalResolutionReturned"));
                Assert.False(Reflect.TypedRunRefusalResolved(run));
                Assert.True(Reflect.Prop<bool>(fixture.ViewModel, "HasUnresolvedJournalLogicalPreparation"));
                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.DisposeAsync().AsTask());
            }
            finally
            {
                await fixture.ForceCleanupAsync();
            }

            // 3b: Setup / close ownership change during manual Save ACK refuses resolution.
            var closeOwnershipDuringSave = false;
            JournalLogicalFixture? setupFixture = null;
            setupFixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign Setup", "Body"),
                onCreateJournalIfCurrent: async (store, epoch, opId, draft, ct) =>
                {
                    var result = await store.CreateJournalEntryIfProfileCurrentAsync(epoch, opId, draft, ct);
                    if (closeOwnershipDuringSave)
                    {
                        closeOwnershipDuringSave = false;
                        static Task RunWithoutExecutionFlowAsync(Func<Task> work)
                        {
                            using (System.Threading.ExecutionContext.SuppressFlow())
                            {
                                return Task.Run(work);
                            }
                        }

                        await RunWithoutExecutionFlowAsync(() => setupFixture!.OnActorAsync(() =>
                        {
                            _ = Reflect.Invoke(setupFixture.ViewModel, "CloseCalendarEditMutationOwnershipAsync");
                            return Task.CompletedTask;
                        }));
                    }
                    return result;
                });
            try
            {
                object? reader = null;
                await setupFixture.OnActorAsync(async () =>
                {
                    setupFixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !setupFixture.ViewModel.Journal.IsBusy && setupFixture.ViewModel.CanNewJournal);
                    setupFixture.ViewModel.NewJournalCommand.Execute(null);
                    setupFixture.ViewModel.JournalDraftTitle = "Setup Close Draft";

                    await WaitUntilAsync(() =>
                    {
                        reader = Reflect.Field(setupFixture.ViewModel, "journalAutoReader");
                        return reader is not null && Reflect.Field<bool>(reader, "Returned");
                    });

                    closeOwnershipDuringSave = true;
                    await setupFixture.ViewModel.SaveJournalCommand.ExecuteAsync(null);
                });

                var run = Reflect.Field(reader!, "LogicalRun")!;
                Assert.False(Reflect.Field<bool>(reader!, "LogicalResolutionReturned"));
                Assert.False(Reflect.TypedRunRefusalResolved(run));
                await Assert.ThrowsAsync<InvalidOperationException>(() => setupFixture.DisposeAsync().AsTask());
            }
            finally
            {
                await setupFixture.ForceCleanupAsync();
            }
        }
    }

    [Fact]
    public async Task Tapal_journal_logical_refusal_end_04_save_uncertainty_notification_faults_debt_pending_parent_and_errors_stay_held()
    {
        // Part 1: JournalCommitUncertainException preserves held state and raw input.
        {
            var fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign Uncertain", "Body"),
                onCreateJournalIfCurrent: (_, _, _, _, _) =>
                    Task.FromException<JournalMutationResult>(
                        new JournalCommitUncertainException(new TimeoutException("Simulated SQLite commit uncertainty."))));
            try
            {
                object? reader = null;
                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);
                    fixture.ViewModel.JournalDraftTitle = "Uncertain Save Title";
                    fixture.ViewModel.JournalDraftBody = "Uncertain Save Body";

                    await WaitUntilAsync(() =>
                    {
                        reader = Reflect.Field(fixture.ViewModel, "journalAutoReader");
                        return reader is not null && Reflect.Field<bool>(reader, "Returned");
                    });

                    await Assert.ThrowsAsync<JournalCommitUncertainException>(
                        () => fixture.ViewModel.SaveJournalCommand.ExecuteAsync(null));
                    Assert.False(await fixture.ViewModel.PrepareJournalOrdinaryDesktopCloseAsync());
                });

                var run = Reflect.Field(reader!, "LogicalRun")!;
                Assert.Equal("Uncertain Save Title", fixture.ViewModel.JournalDraftTitle);
                Assert.Equal("Uncertain Save Body", fixture.ViewModel.JournalDraftBody);
                Assert.True(Reflect.Field<bool>(fixture.ViewModel, "journalWriteUncertain"));
                Assert.Equal(fixture.ViewModel.ShellLocalization["journal.held"].Text, fixture.ViewModel.Journal.Status);
                Assert.Equal(fixture.ViewModel.ShellLocalization["journal.recovery-close-held"].Text, fixture.ViewModel.JournalRecoveryStatus);
                Assert.False(Reflect.Field<bool>(reader!, "LogicalResolutionReturned"));
                Assert.False(Reflect.TypedRunRefusalResolved(run));
                Assert.True(Reflect.Prop<bool>(fixture.ViewModel, "HasUnresolvedJournalLogicalPreparation"));
                await Assert.ThrowsAsync<JournalCommitUncertainException>(() => fixture.DisposeAsync().AsTask());
            }
            finally
            {
                await fixture.ForceCleanupAsync();
            }
        }

        // Part 2: JournalAcknowledgedCleanupException preserves held state and raw input.
        {
            var fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign Cleanup Fault", "Body"),
                onCreateJournalIfCurrent: async (store, epoch, opId, draft, ct) =>
                {
                    var ack = await store.CreateJournalEntryIfProfileCurrentAsync(epoch, opId, draft, ct);
                    throw new JournalAcknowledgedCleanupException(ack, new IOException("Simulated cleanup fault."));
                });
            try
            {
                object? reader = null;
                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);
                    fixture.ViewModel.JournalDraftTitle = "Cleanup Fault Title";
                    fixture.ViewModel.JournalDraftBody = "Cleanup Fault Body";

                    await WaitUntilAsync(() =>
                    {
                        reader = Reflect.Field(fixture.ViewModel, "journalAutoReader");
                        return reader is not null && Reflect.Field<bool>(reader, "Returned");
                    });

                    await Assert.ThrowsAsync<JournalAcknowledgedCleanupException>(
                        () => fixture.ViewModel.SaveJournalCommand.ExecuteAsync(null));
                });

                var run = Reflect.Field(reader!, "LogicalRun")!;
                Assert.Equal("Cleanup Fault Title", fixture.ViewModel.JournalDraftTitle);
                Assert.Equal("Cleanup Fault Body", fixture.ViewModel.JournalDraftBody);
                Assert.True(Reflect.Field<bool>(fixture.ViewModel, "journalWriteUncertain"));
                Assert.Equal(fixture.ViewModel.ShellLocalization["journal.held"].Text, fixture.ViewModel.Journal.Status);
                Assert.False(Reflect.Field<bool>(reader!, "LogicalResolutionReturned"));
                Assert.False(Reflect.TypedRunRefusalResolved(run));
                Assert.False(fixture.ViewModel.CanSaveJournal);
                await Assert.ThrowsAsync<JournalAcknowledgedCleanupException>(() => fixture.DisposeAsync().AsTask());
            }
            finally
            {
                await fixture.ForceCleanupAsync();
            }
        }

        // Part 3: Callback/notification E1/E2 faults preserve held state, notification debt, and raw input.
        {
            var fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign E1 E2", "Body"));
            try
            {
                object? reader = null;
                var notificationThrows = 0;

                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);
                    fixture.ViewModel.JournalDraftTitle = "E1 E2 Title";
                    fixture.ViewModel.JournalDraftBody = "E1 E2 Body";

                    await WaitUntilAsync(() =>
                    {
                        reader = Reflect.Field(fixture.ViewModel, "journalAutoReader");
                        return reader is not null && Reflect.Field<bool>(reader, "Returned");
                    });

                    fixture.ViewModel.PropertyChanged += (_, _) =>
                    {
                        var count = Interlocked.Increment(ref notificationThrows);
                        if (count == 1) throw new InvalidOperationException("Simulated E1 notification fault.");
                        throw new IOException("Simulated E2 later notification fault.");
                    };

                    var ex = await Assert.ThrowsAnyAsync<Exception>(
                        () => fixture.ViewModel.SaveJournalCommand.ExecuteAsync(null));
                    Assert.NotNull(ex);
                });

                var run = Reflect.Field(reader!, "LogicalRun")!;
                Assert.True(Reflect.Field<bool>(fixture.ViewModel, "journalNotificationDebt"));
                Assert.Equal("E1 E2 Title", fixture.ViewModel.JournalDraftTitle);
                Assert.Equal("E1 E2 Body", fixture.ViewModel.JournalDraftBody);
                Assert.False(fixture.ViewModel.CanSaveJournal);
                Assert.False(Reflect.Field<bool>(reader!, "LogicalResolutionReturned"));
                Assert.False(Reflect.TypedRunRefusalResolved(run));
                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.DisposeAsync().AsTask());
            }
            finally
            {
                await fixture.ForceCleanupAsync();
            }
        }

        // Part 4: OperationCanceledException during read is NEVER classified healthy; stays held.
        {
            var fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign Cancelled", "Body"),
                onReadJournalKey: (_, _, _) => Task.FromCanceled<string?>(new CancellationToken(canceled: true)));
            try
            {
                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);
                    fixture.ViewModel.JournalDraftTitle = "Canceled Error Title";

                    await WaitUntilAsync(() => fixture.IsCoalescerHeld());
                });

                var reader = Reflect.Field(fixture.ViewModel, "journalAutoReader")!;
                var prep = Reflect.Field(reader, "Preparation")!;
                var run = Reflect.Field(prep, "Run")!;
                Assert.True(fixture.IsCoalescerHeld());
                Assert.False(Reflect.TypedRunRefused(run));
                Assert.False(Reflect.TypedRunRefusalResolved(run));
                Assert.Equal("Canceled Error Title", fixture.ViewModel.JournalDraftTitle);
                await AssertThrowsHeldOrRunFailureAsync(() => fixture.DisposeAsync().AsTask());
            }
            finally
            {
                await fixture.ForceCleanupAsync();
            }
        }

        // Part 5a: Direct coalescer proof — pending parent keeps held state even when run.OriginalBodyTask reaches terminal IsCompletedSuccessfully.
        {
            static Task RunWithoutExecutionFlowAsync(Func<Task> work)
            {
                using (ExecutionContext.SuppressFlow())
                {
                    return Task.Run(work);
                }
            }

            var owner = new object();
            var callbacksReceiver = new object();
            var parentReceiver = new object();
            var readerReceiver = new object();
            var prepReceiver = new object();
            var bodyCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseParent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            OriginalCheckpointCoalescer<string, string, string>.Run? capturedRun = null;
            Task<OriginalCheckpointCoalescer<string, string, string>.OriginalParentAdmissionOutcome>? capturedParentTask = null;

            var plan = new OriginalCheckpointCoalescer<string, string, string>.OriginalTypedPreparationCohortPlan(
                2, 32, 16, 16, 343, 2132, 2, 32,
                (_, _) => Task.FromResult<OriginalCheckpointCoalescer<string, string, string>.OriginalPreparationOutcome?>(
                    new OriginalCheckpointCoalescer<string, string, string>.OriginalPreparationOutcome(
                        callbacksReceiver,
                        OriginalCheckpointCoalescer<string, string, string>.OriginalPreparationDisposition.RefusedBeforePublication,
                        null,
                        prepReceiver)));

            var coalescer = new OriginalCheckpointCoalescer<string, string, string>(
                owner,
                callbacksReceiver,
                parentReceiver,
                (run, body) =>
                {
                    capturedRun = run;
                    var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    async Task<OriginalCheckpointCoalescer<string, string, string>.OriginalParentAdmissionOutcome> ParentAsync()
                    {
                        await start.Task;
                        await body();
                        bodyCompleted.TrySetResult(true);
                        await releaseParent.Task.WaitAsync(TimeSpan.FromSeconds(10));
                        return new OriginalCheckpointCoalescer<string, string, string>.OriginalParentAdmissionOutcome(
                            parentReceiver,
                            OriginalCheckpointCoalescer<string, string, string>.OriginalParentAdmissionDisposition.CheckpointBodyCompleted,
                            parentReceiver);
                    }

                    capturedParentTask = ParentAsync();
                    start.TrySetResult();
                    return capturedParentTask;
                },
                _ => true,
                (_, _, _) => Task.FromResult("published"),
                (_, _, _, _) => null,
                null,
                _ => { },
                long.MaxValue,
                plan);

            try
            {
                Assert.Equal(1L, coalescer.Accept("capture-1"));
                var readerUse = coalescer.AcquireOriginalCohortReader(readerReceiver);
                var parentTaskFromStart = coalescer.StartPending(readerUse);

                await bodyCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.NotNull(capturedRun);
                Assert.NotNull(capturedParentTask);
                Assert.True(((Task)Reflect.Prop(capturedRun!, "OriginalBodyTask")!).IsCompletedSuccessfully);
                Assert.False(capturedParentTask!.IsCompleted);

                await RunWithoutExecutionFlowAsync(() => Task.Run(() =>
                {
                    var pendingUse = coalescer.AcquireOriginalPendingResolutionUse(new object());
                    try
                    {
                        pendingUse.ReceiveOriginalTask(Task.CompletedTask);
                        pendingUse.ReceiveOriginalResult(new object());
                        Assert.Throws<InvalidOperationException>(() =>
                            pendingUse.ResolvePreparationRefusalExact(capturedRun!, "capture-1", 1L));
                    }
                    finally
                    {
                        try { pendingUse.ReturnSourceUseOnce(); }
                        catch (InvalidOperationException) { }
                    }
                }));

                releaseParent.TrySetResult(true);
                if (parentTaskFromStart is not null)
                {
                    readerUse.ReceiveOriginalTask(parentTaskFromStart);
                    await parentTaskFromStart;
                }
                try { await coalescer.JoinPendingAsync(readerUse); }
                catch (InvalidOperationException) { }
                try { readerUse.ReturnSourceUseOnce(); }
                catch (InvalidOperationException) { }
                try { coalescer.CloseCurrentCohortInput(); }
                catch (InvalidOperationException) { }

                Assert.True(Reflect.TypedRunRefused(capturedRun!));
                Assert.False(Reflect.TypedRunRefusalResolved(capturedRun!));
                await AssertThrowsHeldOrRunFailureAsync(() => coalescer.RetireCurrentCohortAsync());
            }
            finally
            {
                releaseParent.TrySetResult(true);
            }
        }

        // Part 5b: Pending parent keeps held state on real JournalLogicalFixture.
        {
            var readEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var interceptOnce = true;

            var fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign Pending Parent", "Body"),
                onReadJournalKey: async (_, _, readActual) =>
                {
                    if (interceptOnce)
                    {
                        interceptOnce = false;
                        readEntered.TrySetResult(true);
                        await releaseRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    return await readActual();
                });
            try
            {
                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);
                    fixture.ViewModel.JournalDraftTitle = "Terminal Body Pending Parent";
                });

                await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var parent = Reflect.Field(fixture.ViewModel, "journalAutoParent")!;
                var parentFullTask = (Task)Reflect.Field(parent, "FullTask")!;
                var run = Reflect.Field(parent, "Run")!;
                var coalescer = fixture.GetCoalescer();

                Assert.False(parentFullTask.IsCompleted);
                object? pendingUse = null;
                try
                {
                    pendingUse = Reflect.Invoke(coalescer, "AcquireOriginalPendingResolutionUse", new object())!;
                    Reflect.Invoke(pendingUse, "ReceiveOriginalTask", Task.CompletedTask);
                    Reflect.Invoke(pendingUse, "ReceiveOriginalResult", new object());
                    Assert.False((bool)Reflect.Invoke(pendingUse, "ResolvePreparationRefusalExact",
                        run, Reflect.Field(fixture.ViewModel, "journalAutoAccepted")!, 1L)!);
                }
                finally
                {
                    if (pendingUse is not null)
                    {
                        try { Reflect.Invoke(pendingUse, "ReturnSourceUseOnce"); }
                        catch { }
                    }
                }

                releaseRead.TrySetResult(true);

                try
                {
                    await parentFullTask.WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (InvalidOperationException)
                {
                }
                catch (Exception ex) when (ex.GetType().Name.StartsWith("RunFailureException", StringComparison.Ordinal))
                {
                }
                Assert.False(Reflect.TypedRunRefusalResolved(run));
                Assert.Equal("Terminal Body Pending Parent", fixture.ViewModel.JournalDraftTitle);

                await AssertThrowsHeldOrRunFailureAsync(() => fixture.DisposeAsync().AsTask());
            }
            finally
            {
                releaseRead.TrySetResult(true);
                await fixture.ForceCleanupAsync();
            }
        }
    }

    [Fact]
    public async Task Tapal_journal_logical_refusal_end_05_manual_inner_outer_full_and_markers_prevent_self_join_without_fake_tasks_or_latest_exclusion()
    {
        // Part 1: Self-join prevention during parent read + latest pointer advancement never excludes A's preparation.
        {
            var readEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var interceptFirstRead = true;
            var selfJoinRejected = false;
            JournalLogicalFixture? fixture = null;

            fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign End05", "Body"),
                onReadJournalKey: async (_, _, readActual) =>
                {
                    if (interceptFirstRead)
                    {
                        interceptFirstRead = false;
                        // Attempting self-join inside active JournalAutoParent scope MUST refuse.
                        Assert.Throws<InvalidOperationException>(() =>
                            Reflect.Invoke(fixture!.ViewModel, "CloseJournalAutomaticCheckpointAsync"));
                        selfJoinRejected = true;
                        readEntered.TrySetResult(true);
                        await releaseRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    return await readActual();
                });
            try
            {
                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);
                    fixture.ViewModel.JournalDraftTitle = "Refusal A";
                });

                await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(selfJoinRejected);

                var offerA = Reflect.Field(fixture.ViewModel, "journalAutoAccepted")!;
                var parentA = Reflect.Field(fixture.ViewModel, "journalAutoParent")!;
                Assert.NotNull(Reflect.Field(parentA, "Invocation"));

                // Advance latest pointer ("Latest B") while offerA is mid-preparation; A must NOT be excluded.
                await fixture.OnActorAsync(() =>
                {
                    fixture.ViewModel.JournalDraftTitle = "Latest B";
                    return Task.CompletedTask;
                });
                releaseRead.TrySetResult(true);

                object? reader = null;
                await WaitUntilAsync(() =>
                {
                    reader = Reflect.Field(fixture.ViewModel, "journalAutoReader");
                    return reader is not null && Reflect.Field<bool>(reader, "Returned");
                });

                var runA = Reflect.Field(reader!, "LogicalRun")!;
                var latestOffer = Reflect.Field(fixture.ViewModel, "journalAutoAccepted")!;
                Assert.NotSame(offerA, latestOffer);
                Assert.NotNull(Reflect.Field(reader!, "LogicalTask"));
                Assert.NotSame(Task.CompletedTask, Reflect.Field(reader!, "LogicalTask"));
                Assert.Same(offerA, Reflect.Field(reader!, "LogicalCapture"));
                Assert.Null(Reflect.Field(fixture.ViewModel, "journalAutoRetirement"));

                await fixture.OnActorAsync(() => fixture.ViewModel.DiscardJournalCommand.ExecuteAsync(null));
                Assert.False(Reflect.TypedRunRefusalResolved(runA));
                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.DisposeAsync().AsTask());
            }
            finally
            {
                releaseRead.TrySetResult(true);
                await fixture.ForceCleanupAsync();
            }
        }

        // Part 2: Exact original manual inner+outer Full + close/startup markers retain original action and later resolution.
        {
            var manualSaveEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseManualSave = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var interceptManualSave = true;

            await using var fullFixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign InnerOuter", "Body"),
                onCreateJournalIfCurrent: async (store, epoch, opId, draft, ct) =>
                {
                    if (interceptManualSave)
                    {
                        interceptManualSave = false;
                        manualSaveEntered.TrySetResult(true);
                        await releaseManualSave.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    return await store.CreateJournalEntryIfProfileCurrentAsync(epoch, opId, draft, ct);
                });

            object? fReader = null;
            Task? outerSaveTask = null;

            await fullFixture.OnActorAsync(async () =>
            {
                fullFixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                await WaitUntilAsync(() => !fullFixture.ViewModel.Journal.IsBusy && fullFixture.ViewModel.CanNewJournal);
                fullFixture.ViewModel.NewJournalCommand.Execute(null);
                fullFixture.ViewModel.JournalDraftTitle = "Inner Outer Exact";

                await WaitUntilAsync(() =>
                {
                    fReader = Reflect.Field(fullFixture.ViewModel, "journalAutoReader");
                    return fReader is not null && Reflect.Field<bool>(fReader, "Returned");
                });

                Assert.False(await fullFixture.ViewModel.PrepareJournalOrdinaryDesktopCloseAsync());
                Assert.True(Reflect.Field<bool>(fullFixture.ViewModel, "journalOrdinaryCloseRefused"));
                fullFixture.ViewModel.ReleaseJournalOrdinaryDesktopClose();

                outerSaveTask = fullFixture.ViewModel.SaveJournalCommand.ExecuteAsync(null);
            });

            try
            {
                await manualSaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.NotNull(outerSaveTask);
                Assert.False(outerSaveTask!.IsCompleted);

                // Ordinary desktop close refuses while manual save & unresolved refusal are active.
                await fullFixture.OnActorAsync(async () =>
                {
                    Assert.False(await fullFixture.ViewModel.PrepareJournalOrdinaryDesktopCloseAsync());
                    fullFixture.ViewModel.ReleaseJournalOrdinaryDesktopClose();
                });

                releaseManualSave.TrySetResult(true);
                await outerSaveTask.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                releaseManualSave.TrySetResult(true);
            }

            var resolvedRun = Reflect.Field(fReader!, "LogicalRun")!;
            Assert.True(Reflect.Field<bool>(fReader!, "LogicalResolutionReturned"));
            Assert.True(Reflect.TypedRunRefusalResolved(resolvedRun));

            await fullFixture.OnActorAsync(async () =>
            {
                fullFixture.ViewModel.PreventStartupWorkRestart();
                Assert.True(await fullFixture.ViewModel.PrepareJournalOrdinaryDesktopCloseAsync());
                fullFixture.ViewModel.ReleaseJournalOrdinaryDesktopClose();
            });
        }
    }

    [Fact]
    public async Task Tapal_journal_logical_refusal_end_06_pre_body_parent_refusal_and_partial_debt_never_auto_retry_or_reset()
    {
        // Part 1: Pre-body parent refusal has no fake typed preparation/task/read/outcome and never auto-retries or resets.
        {
            var fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign PreBody", "Body"));
            try
            {
                Task? ownershipCloseTask = null;
                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);

                    // Synchronously close ownership on the same turn after queuing StartPendingJournalAutoCheckpoint
                    // so StartJournalActionOwned returns without entering the checkpoint body.
                    fixture.ViewModel.JournalDraftTitle = "PreBody Refusal Title";
                    ownershipCloseTask = (Task)Reflect.Invoke(fixture.ViewModel, "CloseCalendarEditMutationOwnershipAsync")!;
                });

                await ownershipCloseTask!.WaitAsync(TimeSpan.FromSeconds(5));
                await WaitUntilAsync(() =>
                {
                    var p = Reflect.Field(fixture.ViewModel, "journalAutoParent");
                    return p is not null && Reflect.Field<bool>(p, "FullReturned");
                });

                var offer = Reflect.Field(fixture.ViewModel, "journalAutoAccepted")!;
                var parent = Reflect.Field(fixture.ViewModel, "journalAutoParent")!;
                var reader = Reflect.Field(fixture.ViewModel, "journalAutoReader")!;
                var run = Reflect.Field(parent, "Run")!;

                Assert.Equal(0, fixture.KeyReadCount);
                Assert.True(Reflect.Field<bool>(offer, "KnownPreBodyRefusal"));
                Assert.False(Reflect.Field<bool>(parent, "BodyEntered"));
                Assert.Null(Reflect.Field(parent, "Preparation"));
                Assert.Null(Reflect.TypedRunPreparationTask(run));
                Assert.Null(Reflect.TypedRunPreparationOutcome(run));
                Assert.False(Reflect.TypedRunRefused(run));
                Assert.False(Reflect.TypedRunRefusalResolved(run));
                Assert.Null(Reflect.Field(reader, "LogicalRun"));
                Assert.Null(Reflect.Field(reader, "LogicalTask"));
                Assert.Null(Reflect.Field(reader, "LogicalOutcome"));
                Assert.True(Reflect.Field<bool>(fixture.ViewModel, "journalAutoHeld"));
                Assert.Equal(fixture.ViewModel.ShellLocalization["journal.recovery-held"].Text, fixture.ViewModel.JournalRecoveryStatus);

                // Further edits / StartPending calls cannot auto-retry or reset pre-body refusal.
                await fixture.OnActorAsync(() =>
                {
                    fixture.ViewModel.JournalDraftTitle = "Retry PreBody Attempt";
                    Reflect.Invoke(fixture.ViewModel, "StartPendingJournalAutoCheckpoint");
                    return Task.CompletedTask;
                });

                Assert.Equal(0, fixture.KeyReadCount);
                Assert.True(Reflect.Field<bool>(fixture.ViewModel, "journalAutoHeld"));
                await AssertThrowsHeldOrRunFailureAsync(() => fixture.DisposeAsync().AsTask());
            }
            finally
            {
                await fixture.ForceCleanupAsync();
            }
        }

        // Part 2: Read debt / provider debt cannot auto-retry or reset even after read supplier recovers.
        {
            var failRead = true;
            var fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign ReadDebt", "Body"),
                onReadJournalKey: (_, _, readActual) =>
                    failRead
                        ? Task.FromException<string?>(new IOException("Transient read fault"))
                        : readActual());
            try
            {
                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);
                    fixture.ViewModel.JournalDraftTitle = "Read Debt Draft";

                    await WaitUntilAsync(() => fixture.IsCoalescerHeld());
                });

                var readsAfterFault = fixture.KeyReadCount;
                Assert.True(readsAfterFault >= 1);

                // Even after key store recovers, further edits cannot auto-retry or reset held state.
                failRead = false;
                await fixture.OnActorAsync(() =>
                {
                    fixture.ViewModel.JournalDraftTitle = "Edit After Recovery";
                    Reflect.Invoke(fixture.ViewModel, "StartPendingJournalAutoCheckpoint");
                    return Task.CompletedTask;
                });

                Assert.Equal(readsAfterFault, fixture.KeyReadCount);
                Assert.True(fixture.IsCoalescerHeld());
                await AssertThrowsHeldOrRunFailureAsync(() => fixture.DisposeAsync().AsTask());
            }
            finally
            {
                await fixture.ForceCleanupAsync();
            }
        }

        // Part 3: Partial constructor debt cannot auto-retry or reset.
        {
            var fixture = await JournalLogicalFixture.CreateAsync();
            try
            {
                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);

                    // Simulate partial prior constructor entry without completed coalescer assignment.
                    var enteredField = typeof(MainWindowViewModel).GetField("journalAutoConstructionEntered", AllInstanceFlags)!;
                    enteredField.SetValue(fixture.ViewModel, true);

                    fixture.ViewModel.JournalDraftTitle = "After Constructor Debt";
                    Reflect.Invoke(fixture.ViewModel, "StartPendingJournalAutoCheckpoint");
                });

                Assert.Null(Reflect.Field(fixture.ViewModel, "journalAutoCheckpoint"));
                Assert.True(Reflect.Field<bool>(fixture.ViewModel, "journalAutoHeld"));
                Assert.Equal(fixture.ViewModel.ShellLocalization["journal.recovery-held"].Text, fixture.ViewModel.JournalRecoveryStatus);
                Assert.Equal(0, fixture.KeyReadCount);

                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.DisposeAsync().AsTask());
            }
            finally
            {
                await fixture.ForceCleanupAsync();
            }
        }
    }

    [Fact]
    public async Task Tapal_journal_logical_refusal_end_07_cohort_retirement_precedes_prepare_once_and_new_b_start_and_manual_policies_stay_strict()
    {
        // Part 1: Full role returns & clean Cohort 1 retirement precede PrepareNextCohortOnce and Cohort 2 B Start.
        {
            var cohort2ReadEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCohort2Read = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var readCount = 0;
            var injectOrderB = false;
            JournalLogicalFixture? fixture = null;

            fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Foreign Cohort Order", "Body"),
                onReadJournalKey: async (_, _, readActual) =>
                {
                    if (Interlocked.Increment(ref readCount) == 2)
                    {
                        cohort2ReadEntered.TrySetResult(true);
                        await releaseCohort2Read.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    return await readActual();
                },
                onCreateJournalIfCurrent: async (store, epoch, opId, draft, ct) =>
                {
                    var result = await store.CreateJournalEntryIfProfileCurrentAsync(epoch, opId, draft, ct);
                    if (injectOrderB)
                    {
                        injectOrderB = false;
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            fixture!.ViewModel.JournalDraftTitle = "Order B";
                        });
                    }
                    return result;
                });

            try
            {
                object? reader1 = null;
                object? parent1 = null;
                object? cohort1 = null;

                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                    fixture.ViewModel.NewJournalCommand.Execute(null);
                    fixture.ViewModel.JournalDraftTitle = "Order A";

                    await WaitUntilAsync(() =>
                    {
                        reader1 = Reflect.Field(fixture.ViewModel, "journalAutoReader");
                        return reader1 is not null && Reflect.Field<bool>(reader1, "Returned");
                    });

                    parent1 = Reflect.Field(fixture.ViewModel, "journalAutoParent")!;
                    cohort1 = Reflect.Field(fixture.GetCoalescer(), "sourceCohort")!;

                    injectOrderB = true;
                    await fixture.ViewModel.SaveJournalCommand.ExecuteAsync(null);
                });

                await cohort2ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // Every Cohort 1 role return and full clean Cohort 1 retirement completed BEFORE Cohort 2 prepared/started B.
                var parent1ReaderUse = Reflect.Field(parent1!, "Reader")!;
                var parent1CleanupUse = Reflect.Field(parent1!, "Cleanup")!;
                var parent1PresUse = Reflect.Field(parent1!, "Presentation")!;
                var reader1Use = Reflect.Field(reader1!, "Use")!;

                Assert.True(Reflect.Field<bool>(parent1ReaderUse, "Returned"));
                Assert.True(Reflect.Field<bool>(parent1CleanupUse, "Returned"));
                Assert.True(Reflect.Field<bool>(parent1PresUse, "Returned"));
                Assert.True(Reflect.Field<bool>(reader1Use, "Returned"));
                Assert.True(Reflect.Field<bool>(reader1!, "LogicalResolutionReturned"));

                Assert.True(Reflect.Field<bool>(cohort1!, "Sealed"));
                Assert.True(Reflect.Field<bool>(cohort1!, "RetireClaimed"));
                Assert.Equal(0, Reflect.Field<int>(cohort1!, "ActiveUses"));
                var cohort1RetirementTask = (Task)Reflect.Field(cohort1!, "RetirementTask")!;
                Assert.True(cohort1RetirementTask.IsCompletedSuccessfully);

                var cohort2 = Reflect.Field(fixture.GetCoalescer(), "sourceCohort")!;
                Assert.NotSame(cohort1, cohort2);
                Assert.True(Reflect.Field<bool>(cohort2, "Sealed"));
                Assert.False(fixture.IsCoalescerHeld());

                var offerB = Reflect.Field(fixture.ViewModel, "journalAutoAccepted")!;
                var ordinalB = Reflect.Field<long?>(offerB, "Version")!.Value;
                Assert.True(ordinalB > 1L);

                releaseCohort2Read.TrySetResult(true);
                await WaitUntilAsync(() =>
                {
                    var r2 = Reflect.Field(fixture.ViewModel, "journalAutoReader");
                    return r2 is not null && !ReferenceEquals(r2, reader1) && Reflect.Field<bool>(r2, "Returned");
                });

                var reader2 = Reflect.Field(fixture.ViewModel, "journalAutoReader")!;
                Assert.Equal(ordinalB, Reflect.Field<long>(reader2, "LogicalOfferVersion"));
                await fixture.OnActorAsync(() => fixture.ViewModel.DiscardJournalCommand.ExecuteAsync(null));
                await fixture.DisposeAsync();
            }
            catch
            {
                releaseCohort2Read.TrySetResult(true);
                await fixture.ForceCleanupAsync();
                throw;
            }
        }

        // Part 2: Ordinary close / manual Keep / Check / Resume / DiscardKept original policies stay strict.
        {
            await using var fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Kept Draft Strict", "Kept body text"));

            await fixture.OnActorAsync(async () =>
            {
                fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanNewJournal);
                fixture.ViewModel.NewJournalCommand.Execute(null);
                fixture.ViewModel.JournalDraftTitle = "Local Draft Before Strict Checks";

                await WaitUntilAsync(() =>
                {
                    var r = Reflect.Field(fixture.ViewModel, "journalAutoReader");
                    return r is not null && Reflect.Field<bool>(r, "Returned");
                });

                // 1) Ordinary close strictly refused.
                Assert.False(await fixture.ViewModel.PrepareJournalOrdinaryDesktopCloseAsync());
                Assert.Equal(fixture.ViewModel.ShellLocalization["journal.recovery-close-held"].Text, fixture.ViewModel.JournalRecoveryStatus);
                fixture.ViewModel.ReleaseJournalOrdinaryDesktopClose();

                // 2) Manual Keep sees foreign Active checkpoint, sets recovery-other-note, does not overwrite or resolve.
                Assert.True(fixture.ViewModel.CanKeepJournal);
                await fixture.ViewModel.KeepJournalCommand.ExecuteAsync(null);
                Assert.Equal(fixture.ViewModel.ShellLocalization["journal.recovery-other-note"].Text, fixture.ViewModel.JournalRecoveryStatus);
                Assert.True(Reflect.Prop<bool>(fixture.ViewModel, "HasUnresolvedJournalLogicalPreparation"));

                // 3) CheckKept finds kept draft, while Resume/DiscardKept stay disabled while editor is open.
                Assert.True(fixture.ViewModel.CanCheckKeptJournal);
                await fixture.ViewModel.CheckKeptJournalCommand.ExecuteAsync(null);
                Assert.True(fixture.ViewModel.HasKeptJournal);
                Assert.False(fixture.ViewModel.CanResumeKeptJournal);
                Assert.False(fixture.ViewModel.CanDiscardKeptJournal);

                // 4) Resolve automatic refusal cleanly via Discard -> ordinary close opens cleanly, Check/Resume/DiscardKept work strictly.
                await fixture.ViewModel.DiscardJournalCommand.ExecuteAsync(null);
                Assert.True(await fixture.ViewModel.PrepareJournalOrdinaryDesktopCloseAsync());
                fixture.ViewModel.ReleaseJournalOrdinaryDesktopClose();

                await fixture.ViewModel.CheckKeptJournalCommand.ExecuteAsync(null);
                Assert.True(fixture.ViewModel.HasKeptJournal);
                Assert.True(fixture.ViewModel.CanResumeKeptJournal);
                Assert.True(fixture.ViewModel.CanDiscardKeptJournal);

                await fixture.ViewModel.ResumeKeptJournalCommand.ExecuteAsync(null);
                Assert.True(fixture.ViewModel.Journal.EditorOpen);
                Assert.Equal("Kept Draft Strict", fixture.ViewModel.JournalDraftTitle);
                Assert.Equal(fixture.ViewModel.ShellLocalization["journal.recovery-resumed"].Text, fixture.ViewModel.JournalRecoveryStatus);
                Assert.False(fixture.ViewModel.CanDiscardKeptJournal);

                // Discard the resumed editor cleanly; bound kept checkpoint retires strictly with it.
                await fixture.ViewModel.DiscardJournalCommand.ExecuteAsync(null);
                Assert.False(fixture.ViewModel.HasKeptJournal);
                Assert.Equal(fixture.ViewModel.ShellLocalization["journal.recovery-retired"].Text, fixture.ViewModel.JournalRecoveryStatus);
            });
        }

        // Part 2b: Standalone DiscardKeptJournalCommand strictly retires kept checkpoint on closed editor.
        {
            await using var fixture = await JournalLogicalFixture.CreateAsync(
                seedForeignActiveCheckpoint: epoch => CreateForeignDraftPayload(epoch, "Kept Draft Closed Retire", "Body text"));

            await fixture.OnActorAsync(async () =>
            {
                fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanCheckKeptJournal);

                await fixture.ViewModel.CheckKeptJournalCommand.ExecuteAsync(null);
                Assert.True(fixture.ViewModel.HasKeptJournal);
                Assert.True(fixture.ViewModel.CanDiscardKeptJournal);

                await fixture.ViewModel.DiscardKeptJournalCommand.ExecuteAsync(null);
                Assert.False(fixture.ViewModel.HasKeptJournal);
                Assert.Equal(fixture.ViewModel.ShellLocalization["journal.recovery-retired"].Text, fixture.ViewModel.JournalRecoveryStatus);
            });
        }

        // Part 3: ResumeKeptJournal refuses original entry mismatch ("recovery-original-changed").
        {
            JournalEntrySnapshot? initialSaved = null;
            await using var fixture = await JournalLogicalFixture.CreateAsync(
                seedSavedEntryAndForeignCheckpoint: async mailStore =>
                {
                    var created = await mailStore.CreateJournalEntryAsync(
                        Guid.NewGuid().ToString("N"),
                        new JournalEntryDraft(DateOnly.FromDateTime(DateTime.Today), "Original V0", "Body V0"),
                        CancellationToken.None);
                    initialSaved = created.Entry!;
                    var edited = await mailStore.EditJournalEntryAsync(
                        initialSaved.Version,
                        new JournalEntryDraft(DateOnly.FromDateTime(DateTime.Today), "External V1", "Edited externally"),
                        CancellationToken.None);
                    Assert.Equal(JournalMutationDisposition.Acknowledged, edited.Disposition);
                    return new JournalUnfinishedWorkPayload(
                        JournalUnfinishedWorkContract.CurrentSchemaVersion,
                        new JournalUnfinishedEditor(
                            new JournalUnfinishedOrigin(initialSaved.Version.DatabaseEpoch, null, initialSaved.Version),
                            "Kept Stale Edit",
                            "Kept stale body",
                            DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            WasDirty: true,
                            OriginalNeedsReview: false),
                        LastExplicitSave: null,
                        WriteUncertain: false,
                        WriteUncertaintyBelongsToLastExplicitSave: false);
                });

            await fixture.OnActorAsync(async () =>
            {
                fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanCheckKeptJournal);

                await fixture.ViewModel.CheckKeptJournalCommand.ExecuteAsync(null);
                Assert.True(fixture.ViewModel.HasKeptJournal);
                Assert.True(fixture.ViewModel.CanResumeKeptJournal);

                await fixture.ViewModel.ResumeKeptJournalCommand.ExecuteAsync(null);
                Assert.False(fixture.ViewModel.Journal.EditorOpen);
                Assert.Equal(fixture.ViewModel.ShellLocalization["journal.recovery-original-changed"].Text, fixture.ViewModel.JournalRecoveryStatus);
            });
        }
    }

    private static JournalUnfinishedWorkPayload CreateForeignDraftPayload(string epoch, string title, string body) =>
        new(
            JournalUnfinishedWorkContract.CurrentSchemaVersion,
            new JournalUnfinishedEditor(
                new JournalUnfinishedOrigin(epoch, Guid.NewGuid().ToString("N"), null),
                title,
                body,
                DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                WasDirty: true,
                OriginalNeedsReview: false),
            LastExplicitSave: null,
            WriteUncertain: false,
            WriteUncertaintyBelongsToLastExplicitSave: false);

    private static async Task RunPreCutReaderScopeAsync(object coalescer, Action<object> inspect)
    {
        await Task.Yield();
        var use = Reflect.Invoke(coalescer, "AcquireOriginalCohortReader", new object())!;
        try
        {
            inspect(use);
        }
        finally
        {
            Reflect.Invoke(use, "ReturnSourceUseOnce");
        }
    }

    private static async Task RunPendingResolutionScopeAsync(object coalescer, Action<object> act)
    {
        await Task.Yield();
        var use = Reflect.Invoke(coalescer, "AcquireOriginalPendingResolutionUse", new object())!;
        try
        {
            act(use);
        }
        finally
        {
            Reflect.Invoke(use, "ReturnSourceUseOnce");
        }
    }

    private static object? InvokeSourceGetter(object use, string propertyName)
    {
        try
        {
            return use.GetType().GetProperty(propertyName, AllInstanceFlags)!.GetValue(use);
        }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            throw;
        }
    }

    private static object CloneCaptureAlias(object originalCapture)
    {
        var type = originalCapture.GetType();
        var cloneMethod = type.GetMethod("<Clone>$", AllInstanceFlags)!;
        var cloned = cloneMethod.Invoke(originalCapture, null)!;
        var editorProp = type.GetProperty("Editor", AllInstanceFlags)!;
        var origEditor = (JournalUnfinishedEditor)editorProp.GetValue(originalCapture)!;
        editorProp.SetValue(cloned, origEditor with { });
        return cloned;
    }

    private static object CreateOfferAlias(object originalOffer, object aliasCapture)
    {
        var offerType = originalOffer.GetType();
        var service = Reflect.Field(originalOffer, "Service");
        var payload = Reflect.Field(originalOffer, "Payload");
        var boundAtOffer = Reflect.Field(originalOffer, "BoundAtOffer");
        var ctor = offerType.GetConstructors(AllInstanceFlags).Single();
        var alias = ctor.Invoke([aliasCapture, service, payload, boundAtOffer]);
        offerType.GetField("Version", AllInstanceFlags)!.SetValue(alias, Reflect.Field(originalOffer, "Version"));
        offerType.GetField("Accepted", AllInstanceFlags)!.SetValue(alias, Reflect.Field(originalOffer, "Accepted"));
        return alias;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(15);
        }

        Assert.True(condition(), "Timed out waiting for expected Journal logical refusal state.");
    }

    private static async Task AssertThrowsHeldOrRunFailureAsync(Func<Task> action)
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(action);
        Assert.True(
            ex is InvalidOperationException ||
            ex.GetType().Name.StartsWith("RunFailureException", StringComparison.Ordinal),
            $"Expected InvalidOperationException or RunFailureException, got {ex.GetType().FullName}: {ex.Message}");
    }

    private static DirectoryInfo CreateCanonicalTempDirectory(string prefix)
    {
        var directory = Directory.CreateTempSubdirectory(prefix);
        if (!OperatingSystem.IsMacOS())
        {
            return directory;
        }

        var fullPath = directory.FullName;
        if (fullPath.StartsWith("/var/", StringComparison.Ordinal) ||
            fullPath.StartsWith("/tmp/", StringComparison.Ordinal))
        {
            return new DirectoryInfo("/private" + fullPath);
        }

        return directory;
    }

    private static class Reflect
    {
        internal static object? Field(object target, string name) =>
            FindField(target.GetType(), name).GetValue(target);

        internal static T Field<T>(object target, string name) =>
            (T)FindField(target.GetType(), name).GetValue(target)!;

        internal static object? Prop(object target, string name) =>
            FindProperty(target.GetType(), name).GetValue(target);

        internal static T Prop<T>(object target, string name) =>
            (T)FindProperty(target.GetType(), name).GetValue(target)!;

        internal static bool TypedRunRefused(object run) => Field<bool>(run, "KnownRefusal");
        internal static bool TypedRunRefusalResolved(object run) => Field<bool>(run, "RefusalResolved");
        internal static Task? TypedRunPreparationTask(object run) => (Task?)Field(run, "TypedTask");
        internal static object? TypedRunPreparationOutcome(object run) => Field(run, "Outcome");

        internal static object? Invoke(object target, string name, params object?[] args)
        {
            var method = FindMethod(target.GetType(), name, args.Length);
            try
            {
                return method.Invoke(target, args);
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                throw;
            }
        }

        internal static T Invoke<T>(object target, string name, params object?[] args) =>
            (T)Invoke(target, name, args)!;

        private static FieldInfo FindField(Type type, string name)
        {
            for (var t = type; t is not null; t = t.BaseType)
            {
                if (t.GetField(name, AllInstanceFlags) is { } field) return field;
            }
            throw new MissingFieldException(type.FullName, name);
        }

        private static PropertyInfo FindProperty(Type type, string name)
        {
            for (var t = type; t is not null; t = t.BaseType)
            {
                if (t.GetProperty(name, AllInstanceFlags) is { } prop) return prop;
            }
            throw new MissingMemberException(type.FullName, name);
        }

        private static MethodInfo FindMethod(Type type, string name, int paramCount)
        {
            for (var t = type; t is not null; t = t.BaseType)
            {
                var found = t.GetMethods(AllInstanceFlags)
                    .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == paramCount);
                if (found is not null) return found;
            }
            throw new MissingMethodException(type.FullName, name);
        }
    }

    private sealed class InterceptingSecretStore(ISecretStore inner) : ISecretStore
    {
        internal Func<string, CancellationToken, Func<Task<string?>>, Task<string?>>? OnReadJournalKeyAsync;
        internal int KeyReadCount;

        public Task SaveAsync(string name, string secret, CancellationToken cancellationToken) =>
            inner.SaveAsync(name, secret, cancellationToken);

        public Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
        {
            if (name == JournalUnfinishedWorkContract.EncryptionKeyName)
            {
                Interlocked.Increment(ref KeyReadCount);
                if (OnReadJournalKeyAsync is { } interceptor)
                {
                    return interceptor(name, cancellationToken, () => inner.ReadAsync(name, cancellationToken));
                }
            }
            return inner.ReadAsync(name, cancellationToken);
        }

        public Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken cancellationToken) =>
            inner.GetOrCreateAsync(name, candidate, cancellationToken);

        public Task DeleteAsync(string name, CancellationToken cancellationToken) =>
            inner.DeleteAsync(name, cancellationToken);
    }

    private sealed class JournalLogicalPlatformServices(
        IPlatformServices inner,
        AppDataPaths paths,
        ISecretStore secretStore) : IPlatformServices
    {
        public AppDataPaths Paths { get; } = paths;
        public ISecretStore SecretStore { get; } = secretStore;
        public bool PrefersReducedMotion => inner.PrefersReducedMotion;
        public bool PrefersDarkTheme => inner.PrefersDarkTheme;
        public bool IsNetworkAvailable => inner.IsNetworkAvailable;

        public event EventHandler<ReducedMotionPreferenceChangedEventArgs>? ReducedMotionPreferenceChanged
        {
            add => inner.ReducedMotionPreferenceChanged += value;
            remove => inner.ReducedMotionPreferenceChanged -= value;
        }

        public event EventHandler<DarkThemePreferenceChangedEventArgs>? DarkThemePreferenceChanged
        {
            add => inner.DarkThemePreferenceChanged += value;
            remove => inner.DarkThemePreferenceChanged -= value;
        }

        public event EventHandler<NetworkAvailabilityChangedEventArgs>? NetworkAvailabilityChanged
        {
            add => inner.NetworkAvailabilityChanged += value;
            remove => inner.NetworkAvailabilityChanged -= value;
        }

        public event EventHandler? SystemSuspending
        {
            add => inner.SystemSuspending += value;
            remove => inner.SystemSuspending -= value;
        }

        public event EventHandler<SystemResumedEventArgs>? SystemResumed
        {
            add => inner.SystemResumed += value;
            remove => inner.SystemResumed -= value;
        }

        public event EventHandler<NotificationActivatedEventArgs>? NotificationActivated
        {
            add => inner.NotificationActivated += value;
            remove => inner.NotificationActivated -= value;
        }

        public NotificationActivationTarget? TakePendingNotificationActivation() =>
            inner.TakePendingNotificationActivation();

        public Task<NotificationAuthorizationStatus> GetNotificationAuthorizationStatusAsync(CancellationToken ct) =>
            inner.GetNotificationAuthorizationStatusAsync(ct);

        public Task<NotificationAuthorizationStatus> RequestNotificationAuthorizationAsync(CancellationToken ct) =>
            inner.RequestNotificationAuthorizationAsync(ct);

        public Task<NotificationDeliveryResult> ShowNotificationAsync(NotificationRequest request, CancellationToken ct) =>
            inner.ShowNotificationAsync(request, ct);

        public Task<NotificationDeliveryResult> ScheduleNotificationAsync(ScheduledNotificationRequest request, CancellationToken ct) =>
            inner.ScheduleNotificationAsync(request, ct);

        public Task<NotificationDeliveryResult> CancelScheduledNotificationsAsync(string prefix, CancellationToken ct) =>
            inner.CancelScheduledNotificationsAsync(prefix, ct);

        public Task<NotificationScheduleStatus> ProbeScheduledNotificationAsync(string identifier, string? generation, CancellationToken ct) =>
            inner.ProbeScheduledNotificationAsync(identifier, generation, ct);

        public Task<NotificationSoundStatus> GetNotificationSoundStatusAsync(CancellationToken ct) =>
            inner.GetNotificationSoundStatusAsync(ct);

        public Task<bool> OpenNotificationSoundSettingsAsync(CancellationToken ct) =>
            inner.OpenNotificationSoundSettingsAsync(ct);

        public Task<NotificationSoundImportResult> ImportNotificationSoundAsync(Stream source, CancellationToken ct) =>
            inner.ImportNotificationSoundAsync(source, ct);

        public Task<NotificationDeliveryResult> SetBadgeCountAsync(int count, CancellationToken ct) =>
            inner.SetBadgeCountAsync(count, ct);

        public Task<ExternalUriLaunchResult> OpenExternalUriAsync(Uri uri, CancellationToken ct) =>
            inner.OpenExternalUriAsync(uri, ct);

        public Task<LocalFileLaunchResult> OpenLocalFileAsync(string path, CancellationToken ct) =>
            inner.OpenLocalFileAsync(path, ct);
    }

    public interface IJournalLogicalCompositeStore :
        ILocalMailStore,
        IMailQueryService,
        IMailQueryWindowService,
        IMailCommandService,
        IPersonalInformationService,
        IAccountSpecialFolderPolicyStore,
        INotificationBadgeStore,
        IAttachmentMemoryService,
        IAttachmentMemoryWindowService,
        IMailSourceLifetimeVerificationService,
        IFolderMetadataWriteStore,
        IAgentAuditStore,
        IProviderMessageIdentityStore,
        IHistoricalMailOwnershipObserver,
        ILocalJournalStore,
        IPeerChatHistoryStore,
        IImapHistoricalHeaderStore,
        IAttachmentSourceVerificationService,
        IMailSubscriptionCatalogueStore,
        IOriginalMailingListFrozenCohortStore,
        IOriginalMailSubscriptionCurrentActionsStore,
        IMailFutureRoutingLedgerStore,
        ITrackedSendHistoryRemovalStore,
        IRestoredAccountReservationStore,
        IAccountRemovalSqlIntentStore,
        IAccountRemovalSqlEvidenceStore,
        IProviderContentFetchStore,
        IProviderCommittedInboxPublicationStore,
        IProviderContentPublicationRecoveryStore,
        IProviderContentAbandonmentStore,
        IProviderCommittedOriginalVerificationStore,
        ILocalJournalInitialMailSourceStore,
        IAccountRemovalGenerationStore,
        IProviderAccountWriterStore,
        IRuleOriginalContinuityCompositionWitness
    {
    }

    public class JournalLogicalStoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<ILocalJournalStore, string, string, JournalEntryDraft, CancellationToken, Task<JournalMutationResult>>? onCreateJournalIfCurrent;

        public static IJournalLogicalCompositeStore Wrap(
            ILocalMailStore inner,
            Func<ILocalJournalStore, string, string, JournalEntryDraft, CancellationToken, Task<JournalMutationResult>>? onCreateJournalIfCurrent)
        {
            var wrapped = Create<IJournalLogicalCompositeStore, JournalLogicalStoreProxy>();
            var proxy = (JournalLogicalStoreProxy)(object)wrapped;
            proxy.inner = inner;
            proxy.onCreateJournalIfCurrent = onCreateJournalIfCurrent;
            return wrapped;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(ILocalJournalStore.CreateJournalEntryIfProfileCurrentAsync) &&
                onCreateJournalIfCurrent is not null &&
                args is [string epoch, string opId, JournalEntryDraft draft, CancellationToken ct])
            {
                return onCreateJournalIfCurrent((ILocalJournalStore)inner, epoch, opId, draft, ct);
            }

            try
            {
                return targetMethod.Invoke(inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }

    private sealed class InterceptingConditionalDocumentStore(
        IConditionalDocumentStore<JournalUnfinishedWorkPayload> inner,
        InterceptingSecretStore secretStore) : IConditionalDocumentStore<JournalUnfinishedWorkPayload>
    {
        public IOriginalDocumentOperation<DocumentReadOutcome<JournalUnfinishedWorkPayload>> ReserveRead() =>
            new InterceptingReadOperation(inner.ReserveRead(), secretStore);

        public IOriginalDocumentOperation<DocumentChangeOutcome<JournalUnfinishedWorkPayload>> ReserveReplace(
            IObservedDocumentState<JournalUnfinishedWorkPayload> expected,
            string recordIdentity,
            JournalUnfinishedWorkPayload borrowedPayload) =>
            inner.ReserveReplace(expected, recordIdentity, borrowedPayload);

        public IOriginalDocumentOperation<DocumentChangeOutcome<JournalUnfinishedWorkPayload>> ReserveRetire(
            IObservedDocumentState<JournalUnfinishedWorkPayload> expected) =>
            inner.ReserveRetire(expected);

        private sealed class InterceptingReadOperation(
            IOriginalDocumentOperation<DocumentReadOutcome<JournalUnfinishedWorkPayload>> innerOp,
            InterceptingSecretStore secretStore) : IOriginalDocumentOperation<DocumentReadOutcome<JournalUnfinishedWorkPayload>>
        {
            public DocumentReadOutcome<JournalUnfinishedWorkPayload>? ActualOutcome => innerOp.ActualOutcome;
            public DocumentOperationEvidence Evidence => innerOp.Evidence;

            public async Task<DocumentReadOutcome<JournalUnfinishedWorkPayload>> StartAsync(CancellationToken admissionCancellation = default)
            {
                Interlocked.Increment(ref secretStore.KeyReadCount);
                if (secretStore.OnReadJournalKeyAsync is { } interceptor)
                {
                    DocumentReadOutcome<JournalUnfinishedWorkPayload>? outcome = null;
                    await interceptor(
                        JournalUnfinishedWorkContract.EncryptionKeyName,
                        admissionCancellation,
                        async () =>
                        {
                            outcome = await innerOp.StartAsync(admissionCancellation).ConfigureAwait(false);
                            return null;
                        }).ConfigureAwait(false);
                    return outcome ?? await innerOp.StartAsync(admissionCancellation).ConfigureAwait(false);
                }

                return await innerOp.StartAsync(admissionCancellation).ConfigureAwait(false);
            }

            public ValueTask DisposeAsync() => innerOp.DisposeAsync();
        }
    }

    private sealed class JournalLogicalFixture : IAsyncDisposable
    {
        private readonly DirectoryInfo rootDirectory;
        private readonly SemaphoreSlim rulesNativeGate;
        private readonly InterceptingSecretStore secretStore;
        private bool cleanedUp;

        private JournalLogicalFixture(
            DirectoryInfo rootDirectory,
            SemaphoreSlim rulesNativeGate,
            InterceptingSecretStore secretStore,
            ServiceProvider services,
            MainWindowViewModel viewModel)
        {
            this.rootDirectory = rootDirectory;
            this.rulesNativeGate = rulesNativeGate;
            this.secretStore = secretStore;
            Services = services;
            ViewModel = viewModel;
        }

        internal ServiceProvider Services { get; }
        internal MainWindowViewModel ViewModel { get; }
        internal int KeyReadCount => Volatile.Read(ref secretStore.KeyReadCount);

        internal object GetCoalescer() => Reflect.Field(ViewModel, "journalAutoCheckpoint")!;
        internal bool IsCoalescerHeld() => Reflect.Prop<bool>(GetCoalescer(), "Held");

        internal Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);

        internal static async Task<JournalLogicalFixture> CreateAsync(
            Func<string, JournalUnfinishedWorkPayload>? seedForeignActiveCheckpoint = null,
            Func<ILocalJournalStore, Task<JournalUnfinishedWorkPayload>>? seedSavedEntryAndForeignCheckpoint = null,
            byte[]? corruptRawCheckpointBytes = null,
            Func<string, CancellationToken, Func<Task<string?>>, Task<string?>>? onReadJournalKey = null,
            Func<ILocalJournalStore, string, string, JournalEntryDraft, CancellationToken, Task<JournalMutationResult>>? onCreateJournalIfCurrent = null)
        {
            var rootDirectory = CreateCanonicalTempDirectory("tapal-journal-logical-refusal-");
            var basePlatform = new LocalDevelopmentPlatformServices(rootDirectory.FullName, prefersReducedMotion: false, prefersDarkTheme: false);
            var rulesNativeStore = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
            var rulesNativeGate = new SemaphoreSlim(1, 1);

            var selectedProfile = await RuleDesktopProfileCatalog.CreateEnrolledDistinctOnConfiguredPlatformAsync(
                basePlatform.Paths.DataDirectory,
                basePlatform.SecretStore,
                issuer => new TestRuleContinuityNativeBacking(rulesNativeStore, rulesNativeGate, issuer),
                CancellationToken.None);

            await basePlatform.SecretStore.SaveAsync(
                JournalUnfinishedWorkContract.EncryptionKeyName,
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                CancellationToken.None);

            var selectedPaths = new AppDataPaths(
                Path.Combine(selectedProfile.ProfileDirectory, "config"),
                Path.GetDirectoryName(selectedProfile.Options.DatabasePath)!,
                Path.Combine(selectedProfile.ProfileDirectory, "cache"),
                Path.Combine(selectedProfile.ProfileDirectory, "logs"));

            if (seedForeignActiveCheckpoint is not null || seedSavedEntryAndForeignCheckpoint is not null)
            {
                var foreignPlatform = new JournalLogicalPlatformServices(basePlatform, selectedPaths, basePlatform.SecretStore);
                var foreignServices = await TestLiveUiDispatcher.InvokeAsync(() =>
                    AppCompositionRoot.BuildForSelectedProfileAsync(
                        selectedProfile,
                        foreignPlatform,
                        issuer => new TestRuleContinuityNativeBacking(rulesNativeStore, rulesNativeGate, issuer),
                        CancellationToken.None,
                        liveUiPresentationActor: true));
                try
                {
                    var foreignMailStore = foreignServices.GetRequiredService<ILocalMailStore>();
                    await foreignMailStore.InitializeAsync(CancellationToken.None);

                    var foreignPayload = seedSavedEntryAndForeignCheckpoint is not null
                        ? await seedSavedEntryAndForeignCheckpoint((ILocalJournalStore)foreignMailStore)
                        : seedForeignActiveCheckpoint!(selectedProfile.Binding.DatabaseEpoch);

                    var foreignJournalRecovery = foreignServices.GetRequiredService<JournalUnfinishedWorkService>();
                    await using var readOp = foreignJournalRecovery.Store.ReserveRead();
                    var readOutcome = await readOp.StartAsync(CancellationToken.None);
                    Assert.Equal(DocumentReadDisposition.Observed, readOutcome.Disposition);

                    await using var replaceOp = foreignJournalRecovery.Store.ReserveReplace(
                        readOutcome.Observation!,
                        Guid.NewGuid().ToString("N"),
                        foreignPayload);
                    var replaceOutcome = await replaceOp.StartAsync(CancellationToken.None);
                    Assert.Equal(DocumentChangeDisposition.ReplacedVerified, replaceOutcome.Disposition);
                }
                finally
                {
                    await CloseCompositionLifetimesAsync(foreignServices);
                    await foreignServices.DisposeAsync();
                }
            }

            if (corruptRawCheckpointBytes is not null)
            {
                Directory.CreateDirectory(selectedPaths.ConfigDirectory);
                var docPath = Path.Combine(selectedPaths.ConfigDirectory, JournalUnfinishedWorkContract.FileName);
                await File.WriteAllBytesAsync(docPath, corruptRawCheckpointBytes, CancellationToken.None);
            }

            var interceptingSecrets = new InterceptingSecretStore(basePlatform.SecretStore)
            {
                OnReadJournalKeyAsync = onReadJournalKey
            };
            var livePlatform = new JournalLogicalPlatformServices(basePlatform, selectedPaths, basePlatform.SecretStore);

            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.BuildForSelectedProfileAsync(
                    selectedProfile,
                    livePlatform,
                    issuer => new TestRuleContinuityNativeBacking(rulesNativeStore, rulesNativeGate, issuer),
                    CancellationToken.None,
                    liveUiPresentationActor: true));

            MainWindowViewModel viewModel = null!;
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                var innerMailStore = services.GetRequiredService<ILocalMailStore>();
                await innerMailStore.InitializeAsync(CancellationToken.None);
                var wrappedStore = JournalLogicalStoreProxy.Wrap(innerMailStore, onCreateJournalIfCurrent);
                var journalService = services.GetRequiredService<JournalUnfinishedWorkService>();
                var conditionalObj = typeof(JournalUnfinishedWorkService).GetField("conditional", AllInstanceFlags)!.GetValue(journalService)!;
                var configuredField = conditionalObj.GetType().GetField("configured", AllInstanceFlags)!;
                var innerDocStore = (IConditionalDocumentStore<JournalUnfinishedWorkPayload>)configuredField.GetValue(conditionalObj)!;
                configuredField.SetValue(conditionalObj, new InterceptingConditionalDocumentStore(innerDocStore, interceptingSecrets));
                viewModel = CreateViewModel(services, wrappedStore, journalService);
                await viewModel.InitializeAsync();
                if (viewModel.IsFirstRunOnboardingActive)
                {
                    await viewModel.SkipOnboardingCommand.ExecuteAsync(null);
                }
            });

            return new JournalLogicalFixture(rootDirectory, rulesNativeGate, interceptingSecrets, services, viewModel);
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            IJournalLogicalCompositeStore mailStore,
            JournalUnfinishedWorkService journalService) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                mailStore,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                mailStore,
                mailStore,
                mailStore,
                services.GetRequiredService<IMcpClientRegistry>(),
                services.GetRequiredService<HelperAccessCoordinator>(),
                services.GetRequiredService<McpConfigGenerator>(),
                services.GetRequiredService<McpConfigInstaller>(),
                services.GetRequiredService<IMcpAuditSink>(),
                services.GetRequiredService<IAiMailboxIntelligenceService>(),
                services.GetRequiredService<ICleaningAssistantService>(),
                services.GetRequiredService<CleaningOperationBatchStore>(),
                services.GetRequiredService<CleaningPreferenceService>(),
                services.GetRequiredService<ICleaningUnsubscribeService>(),
                services.GetRequiredService<CleaningUnsubscribeHistoryStore>(),
                services.GetRequiredService<AccountConfigurationStore>(),
                services.GetRequiredService<LocalIdentityStore>(),
                services.GetRequiredService<IContactProviderWritebackService>(),
                services.GetRequiredService<IContactProviderPhotoService>(),
                services.GetRequiredService<IContactProviderFolderService>(),
                services.GetRequiredService<AccountSetupService>(),
                services.GetRequiredService<AccountSettingsBackupService>(),
                services.GetRequiredService<DiagnosticsBundleService>(),
                services.GetRequiredService<MailRuleService>(),
                services.GetRequiredService<SavedSearchStore>(),
                services.GetRequiredService<AppearancePreferenceService>(),
                services.GetRequiredService<ShellLayoutPreferenceService>(),
                services.GetRequiredService<ComposerTemplateService>(),
                services.GetRequiredService<ComposerRecoveryService>(),
                services.GetRequiredService<MailReminderService>(),
                services.GetRequiredService<MailReminderPreferenceService>(),
                services.GetRequiredService<CalendarReminderNotificationService>(),
                services.GetRequiredService<MailViewingPreferenceService>(),
                services.GetRequiredService<NotificationPreferenceService>(),
                services.GetRequiredService<SenderPreferenceService>(),
                services.GetRequiredService<ContactMergeResolutionStore>(),
                services.GetRequiredService<IcsCalendarService>(),
                services.GetRequiredService<IProviderSetupDiagnosticsService>(),
                services.GetRequiredService<IBackgroundSyncCoordinator>(),
                services.GetRequiredService<StartupDataCleaner>(),
                services.GetRequiredService<OnboardingStateStore>(),
                services.GetRequiredService<IAgentAuditStore>(),
                services.GetRequiredService<LocalModelRuntimeService>(),
                notificationBadgeService: services.GetRequiredService<NotificationBadgeService>(),
                notificationReceiptStore: services.GetRequiredService<NotificationReceiptStore>(),
                accountHealthNotificationStateStore: services.GetRequiredService<AccountHealthNotificationStateStore>(),
                sendDraftAttentionNotificationStateStore: services.GetRequiredService<SendDraftAttentionNotificationStateStore>(),
                priorityPersonNotificationStateStore: services.GetRequiredService<PriorityPersonNotificationStateStore>(),
                cleanupOutcomeNotificationStateStore: services.GetRequiredService<CleanupOutcomeNotificationStateStore>(),
                importRunOutcomeStore: services.GetRequiredService<ImportRunOutcomeStore>(),
                localImportRollbackService: services.GetRequiredService<LocalImportRollbackService>(),
                securityAttentionNotificationStateStore: services.GetRequiredService<SecurityAttentionNotificationStateStore>(),
                dailyBriefNotificationStateStore: services.GetRequiredService<DailyBriefNotificationStateStore>(),
                dailyBriefPreferenceService: services.GetRequiredService<DailyBriefPreferenceService>(),
                mailReminderNotificationScheduler: services.GetRequiredService<MailReminderNotificationScheduler>(),
                localTaskStore: services.GetRequiredService<ILocalTaskStore>(),
                attachmentMemoryService: mailStore,
                taskReminderNotificationScheduler: null,
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: services.GetService<StatusPresentationActorBinding>(),
                mcpPresentationHost: services.GetService<StatusPresentationHeadlessActor>(),
                originalRulesContinuityIssuer: services.GetService<IRuleOriginalContinuityStoreIssuer>(),
                peerMatrixSessions: services.GetRequiredService<PeerMatrixAccountSessions>(),
                profileExportCoordinator: services.GetService<ProfileExportCoordinator>(),
                journalUnfinishedWorkService: journalService,
                taskUnfinishedWorkService: services.GetRequiredService<TaskUnfinishedWorkService>(),
                calendarUnfinishedWorkService: services.GetRequiredService<CalendarUnfinishedWorkService>(),
                applicationExtent: services.GetRequiredService<TapalApplicationExtent>(),
                settingsIdentityUnfinishedWorkService: services.GetRequiredService<SettingsIdentityUnfinishedWorkService>(),
                settingsSenderUnfinishedWorkService: services.GetRequiredService<SettingsSenderUnfinishedWorkService>(),
                undoSendWindowUnfinishedWorkService: services.GetRequiredService<UndoSendWindowUnfinishedWorkService>(),
                settingsNotificationUnfinishedWorkService: services.GetRequiredService<SettingsNotificationUnfinishedWorkService>(),
                mailReminderDefaultsUnfinishedWorkService: services.GetRequiredService<MailReminderDefaultsUnfinishedWorkService>(),
                mailRulesEditorUnfinishedWorkService: services.GetRequiredService<MailRulesEditorUnfinishedWorkService>(),
                composerTemplateMetadataUnfinishedWorkService: services.GetRequiredService<ComposerTemplateMetadataUnfinishedWorkService>(),
                accountSetupUnfinishedWorkService: services.GetRequiredService<AccountSetupUnfinishedWorkService>(),
                replyDeadlineUnfinishedWorkService: services.GetRequiredService<ReplyDeadlineUnfinishedWorkService>());

        private static async Task CloseCompositionLifetimesAsync(ServiceProvider provider)
        {
            async Task TryClose(Task? t)
            {
                if (t is null) return;
                try { await t; }
                catch { }
            }

            var domainLifetime = provider.GetService<IProfileMutationDomainLifetime>();
            var attachmentLifetime = domainLifetime as IComposerRecoveryAttachmentOutputLifetime;
            var documentBindingLifetime = provider.GetService<IProfileDocumentMutationBindingLifetime>();
            var sourceLifetime = provider.GetService<IRuleOriginalSourceStoreLifetime>();
            var completionLifetime = provider.GetService<IClaimedProviderCompletionLifetime>();
            await TryClose(domainLifetime?.CloseProfileMutationDomainAsync());
            await TryClose(documentBindingLifetime?.CloseProfileDocumentBindingsAsync());
            await TryClose(sourceLifetime?.CloseSourceStoreLifetimeAsync());
            await TryClose(completionLifetime?.CloseClaimedProviderCompletionsAsync());
            await TryClose(attachmentLifetime?.CloseComposerRecoveryAttachmentOutputsAsync());
        }

        public async ValueTask DisposeAsync()
        {
            if (cleanedUp) return;
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            }
            finally
            {
                await ForceCleanupAsync();
            }
        }

        internal async Task ForceCleanupAsync()
        {
            if (cleanedUp) return;
            cleanedUp = true;
            try
            {
                await CloseCompositionLifetimesAsync(Services);
            }
            finally
            {
                try { await Services.DisposeAsync(); }
                catch { }
                rulesNativeGate.Dispose();
                try
                {
                    if (rootDirectory.Exists) rootDirectory.Delete(recursive: true);
                }
                catch
                {
                }
            }
        }
    }
}
