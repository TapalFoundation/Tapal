// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Innvt.Framework.Chat.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

public sealed class ContactMergeOriginalCommandEndTests
{
    [Fact]
    public async Task End01_Local_and_one_provider_survivor_merges_require_preview_continue_and_stage_zero_provider_writeback()
    {
        await ContactMergeFixture.RunAsync(async fixture =>
        {
            var localA = new Contact("c-local-1", "Alex Mercer", ["alex@example.com"], Notes: "Card one");
            var localB = new Contact("c-local-2", "Alex M.", ["alex@example.com", "alex.work@example.com"], Notes: "Card two");

            const string gmailAccountId = "gmail-merge-01";
            var incarnationId = await fixture.SeedVerifiedGmailAccountAsync(gmailAccountId, "work@gmail.com");
            var providerSurvivor = new Contact(
                "c-prov-1",
                "Jordan Lee",
                ["jordan@example.com"],
                ExternalUid: "people/jordan001",
                SourceAccountId: gmailAccountId)
            {
                ProviderPrincipalWitness = new ContactProviderPrincipalWitness(
                    "gmail", gmailAccountId, incarnationId, "https://accounts.google.com", "sub-jordan", "people/jordan001")
            };
            var localDup = new Contact("c-prov-local-dup", "Jordan Duplicate", ["jordan@example.com"]);

            await fixture.SeedContactsAsync(localA, localB, providerSurvivor, localDup);
            await fixture.OpenContactsAndWaitReadyAsync();

            // 1. Direct Merge or Preview-only must be refused; Preview -> Continue -> Merge commits local-only once.
            await fixture.OnActorAsync(() =>
            {
                var alexCandidate = fixture.FindCandidateByEmail("alex@example.com");
                fixture.ViewModel.SelectedContactMergeCandidate = alexCandidate;
                Assert.True(fixture.ViewModel.CanMergeSelectedContactDuplicate);
                Assert.False(fixture.ViewModel.HasContactMergeReview);
            });

            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.MergeSelectedContactDuplicateCommand.ExecuteAsync(null));
            Assert.Equal(0, fixture.ApplyMergeCallCount);

            await fixture.OnActorAsync(() =>
                fixture.ViewModel.PreviewSelectedContactDuplicateCommand.Execute(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.True(fixture.ViewModel.HasContactMergeReview);
                Assert.True(fixture.ViewModel.ContactMergeReview!.IsPreview);
                Assert.False(fixture.ViewModel.ContactMergeReview.IsConfirmation);
            });

            // Clicking Merge while still on Preview stage must be refused.
            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.MergeSelectedContactDuplicateCommand.ExecuteAsync(null));
            Assert.Equal(0, fixture.ApplyMergeCallCount);

            await fixture.OnActorAsync(() =>
                fixture.ViewModel.ContinueContactMergePreviewCommand.Execute(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.True(fixture.ViewModel.HasContactMergeReview);
                Assert.True(fixture.ViewModel.ContactMergeReview!.IsConfirmation);
                Assert.Equal("No change", fixture.ViewModel.ContactMergeReview.ProviderScope);
            });

            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.MergeSelectedContactDuplicateCommand.ExecuteAsync(null));
            Assert.Equal(1, fixture.ApplyMergeCallCount);

            await fixture.OnActorAsync(() =>
            {
                Assert.False(fixture.ViewModel.HasContactMergeReview);
                Assert.False(fixture.ViewModel.HasContactMergeResultReview);
                Assert.False(fixture.ViewModel.IsContactProviderWritebackConfirmationOpen);
            });

            // 2. One-provider-survivor merge commits locally with zero automatic provider writeback.
            await fixture.OnActorAsync(() =>
            {
                var jordanCandidate = fixture.FindCandidateByEmail("jordan@example.com");
                var providerOption = jordanCandidate.SurvivorOptions.Single(
                    opt => string.Equals(opt.Contact.Id, providerSurvivor.Id, StringComparison.Ordinal));
                jordanCandidate.SelectedSurvivor = providerOption;
                fixture.ViewModel.SelectedContactMergeCandidate = jordanCandidate;
                Assert.False(jordanCandidate.HasProviderConflict);
                Assert.True(jordanCandidate.CanMerge);
                fixture.ViewModel.PreviewSelectedContactDuplicateCommand.Execute(null);
                fixture.ViewModel.ContinueContactMergePreviewCommand.Execute(null);
            });

            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.MergeSelectedContactDuplicateCommand.ExecuteAsync(null));

            Assert.Equal(2, fixture.ApplyMergeCallCount);
            Assert.Equal(0, fixture.WritebackCallCount);
            await fixture.OnActorAsync(() => Assert.False(fixture.ViewModel.IsContactProviderWritebackConfirmationOpen));
        });
    }

    [Fact]
    public async Task End02_Cancel_reentrancy_during_preview_and_continue_leaves_review_closed_and_store_untouched()
    {
        await ContactMergeFixture.RunAsync(async fixture =>
        {
            await fixture.SeedContactsAsync(
                new Contact("c-reent-1", "Reentry One", ["reentry@example.com"]),
                new Contact("c-reent-2", "Reentry Two", ["reentry@example.com"]));
            await fixture.OpenContactsAndWaitReadyAsync();

            await fixture.OnActorAsync(() =>
            {
                fixture.ViewModel.SelectedContactMergeCandidate = fixture.FindCandidateByEmail("reentry@example.com");
            });

            // 1. Null -> Preview reentrant Cancel during PropertyChanging(ContactMergeReview).
            var cancelTriggered = false;
            void CancelOnReviewChanging(object? sender, PropertyChangingEventArgs e)
            {
                if (!cancelTriggered &&
                    e.PropertyName == nameof(MainWindowViewModel.ContactMergeReview))
                {
                    cancelTriggered = true;
                    fixture.ViewModel.CancelContactMergeReviewCommand.Execute(null);
                }
            }

            await fixture.OnActorAsync(() =>
            {
                fixture.ViewModel.PropertyChanging += CancelOnReviewChanging;
                fixture.ViewModel.PreviewSelectedContactDuplicateCommand.Execute(null);
                fixture.ViewModel.PropertyChanging -= CancelOnReviewChanging;
                Assert.False(fixture.ViewModel.HasContactMergeReview);
                Assert.Null(fixture.ViewModel.ContactMergeReview);
            });

            // 2. Preview -> Confirmation reentrant Cancel during ContinueContactMergePreviewCommand.
            cancelTriggered = false;
            await fixture.OnActorAsync(() =>
            {
                fixture.ViewModel.PreviewSelectedContactDuplicateCommand.Execute(null);
                Assert.True(fixture.ViewModel.ContactMergeReview!.IsPreview);

                fixture.ViewModel.PropertyChanging += CancelOnReviewChanging;
                fixture.ViewModel.ContinueContactMergePreviewCommand.Execute(null);
                fixture.ViewModel.PropertyChanging -= CancelOnReviewChanging;

                Assert.False(fixture.ViewModel.HasContactMergeReview);
            });

            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.MergeSelectedContactDuplicateCommand.ExecuteAsync(null));
            Assert.Equal(0, fixture.ApplyMergeCallCount);
        });
    }

    [Fact]
    public async Task End03_Survivor_source_scan_and_companion_ABA_and_callbacks_invalidate_merge_review()
    {
        await ContactMergeFixture.RunAsync(async fixture =>
        {
            await fixture.SeedContactsAsync(
                new Contact("c-aba-1", "ABA Primary", ["aba@example.com"]),
                new Contact("c-aba-2", "ABA Duplicate", ["aba@example.com"]),
                new Contact("c-other-1", "Other Contact", ["other@example.com"]),
                new Contact("c-groupb-1", "Group B One", ["groupb@example.com"]),
                new Contact("c-groupb-2", "Group B Two", ["groupb@example.com"]));
            await fixture.OpenContactsAndWaitReadyAsync();

            async Task OpenConfirmationForAbaAsync()
            {
                await fixture.OnActorAsync(() =>
                {
                    fixture.ViewModel.SelectedContactMergeCandidate = fixture.FindCandidateByEmail("aba@example.com");
                    fixture.ViewModel.PreviewSelectedContactDuplicateCommand.Execute(null);
                    fixture.ViewModel.ContinueContactMergePreviewCommand.Execute(null);
                    Assert.True(fixture.ViewModel.ContactMergeReview?.IsConfirmation == true);
                });
            }

            // 1. Survivor selection ABA (opt0 -> opt1 -> opt0) advances SurvivorSelectionRevision and invalidates confirmation.
            await OpenConfirmationForAbaAsync();
            await fixture.OnActorAsync(() =>
            {
                var candidate = fixture.ViewModel.SelectedContactMergeCandidate!;
                var first = candidate.SurvivorOptions[0];
                var second = candidate.SurvivorOptions[1];
                candidate.SelectedSurvivor = second;
                candidate.SelectedSurvivor = first;
                Assert.False(fixture.ViewModel.HasContactMergeReview);
            });

            // 2. SelectedContact source ABA invalidates open confirmation.
            await OpenConfirmationForAbaAsync();
            await fixture.OnActorAsync(() =>
            {
                var originalSelected = fixture.ViewModel.SelectedContact;
                var other = fixture.ViewModel.Contacts.First(c => c.PrimaryEmail == "other@example.com");
                fixture.ViewModel.SelectedContact = other;
                fixture.ViewModel.SelectedContact = originalSelected;
                Assert.False(fixture.ViewModel.HasContactMergeReview);
            });

            // 3. ContactSearchText ABA invalidates open confirmation.
            await OpenConfirmationForAbaAsync();
            await fixture.OnActorAsync(() =>
            {
                fixture.ViewModel.ContactSearchText = "ABA";
                fixture.ViewModel.ContactSearchText = string.Empty;
                Assert.False(fixture.ViewModel.HasContactMergeReview);
            });
            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.SearchContactsCommand.ExecuteAsync(null));
            await fixture.WaitForMergeCandidatesAsync(2);

            // 4. SelectedContactMergeCandidate switch ABA invalidates open confirmation.
            await OpenConfirmationForAbaAsync();
            await fixture.OnActorAsync(() =>
            {
                var aba = fixture.FindCandidateByEmail("aba@example.com");
                var groupB = fixture.FindCandidateByEmail("groupb@example.com");
                fixture.ViewModel.SelectedContactMergeCandidate = groupB;
                fixture.ViewModel.SelectedContactMergeCandidate = aba;
                Assert.False(fixture.ViewModel.HasContactMergeReview);
            });

            // 5. Companion rail switch ABA (Contacts -> Tasks -> Contacts) invalidates open confirmation.
            await OpenConfirmationForAbaAsync();
            await fixture.OnActorAsync(() => fixture.ViewModel.OpenTasksCompanionCommand.Execute(null));
            await fixture.OnActorAsync(() => fixture.ViewModel.OpenContactsCompanionCommand.Execute(null));
            await fixture.WaitForMergeCandidatesAsync(2);
            await fixture.OnActorAsync(() => Assert.False(fixture.ViewModel.HasContactMergeReview));

            // 6. Contact scan command advance invalidates confirmation before Merge can write.
            await OpenConfirmationForAbaAsync();
            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.SearchContactsCommand.ExecuteAsync(null));
            await fixture.WaitForMergeCandidatesAsync(2);
            await fixture.OnActorAsync(() => Assert.False(fixture.ViewModel.HasContactMergeReview));

            // 7. Reentrant PropertyChanging cancellation at Merge start revokes execution before ApplyContactMergeIfCurrentAsync.
            await OpenConfirmationForAbaAsync();
            var mutated = false;
            void MutateSurvivorOnReviewClear(object? sender, PropertyChangingEventArgs e)
            {
                if (!mutated && e.PropertyName == nameof(MainWindowViewModel.ContactMergeReview))
                {
                    mutated = true;
                    var candidate = fixture.ViewModel.SelectedContactMergeCandidate;
                    if (candidate is not null && candidate.SurvivorOptions.Count > 1)
                    {
                        var next = candidate.SurvivorOptions.First(opt => !ReferenceEquals(opt, candidate.SelectedSurvivor));
                        candidate.SelectedSurvivor = next;
                    }
                }
            }

            await fixture.OnActorAsync(() => fixture.ViewModel.PropertyChanging += MutateSurvivorOnReviewClear);
            try
            {
                await fixture.ExecuteCommandOnActorAsync(() =>
                    fixture.ViewModel.MergeSelectedContactDuplicateCommand.ExecuteAsync(null));
            }
            finally
            {
                await fixture.OnActorAsync(() => fixture.ViewModel.PropertyChanging -= MutateSurvivorOnReviewClear);
            }

            Assert.Equal(0, fixture.ApplyMergeCallCount);
        });
    }

    [Fact]
    public async Task End04_A_click_followed_by_B_confirmation_before_start_continuation_substitutes_neither()
    {
        await ContactMergeFixture.RunAsync(async fixture =>
        {
            await fixture.SeedContactsAsync(
                new Contact("c-sub-a1", "Alpha One", ["alpha@example.com"]),
                new Contact("c-sub-a2", "Alpha Two", ["alpha@example.com"]),
                new Contact("c-sub-b1", "Beta One", ["beta@example.com"]),
                new Contact("c-sub-b2", "Beta Two", ["beta@example.com"]));
            await fixture.OpenContactsAndWaitReadyAsync();

            Task? clickATask = null;
            await fixture.OnActorAsync(() =>
            {
                // Stage Confirmation A and invoke Merge WITHOUT yielding yet so Start.Task stays RunContinuationsAsynchronously queued.
                fixture.ViewModel.SelectedContactMergeCandidate = fixture.FindCandidateByEmail("alpha@example.com");
                fixture.ViewModel.PreviewSelectedContactDuplicateCommand.Execute(null);
                fixture.ViewModel.ContinueContactMergePreviewCommand.Execute(null);
                Assert.True(fixture.ViewModel.ContactMergeReview?.IsConfirmation == true);

                clickATask = fixture.ViewModel.MergeSelectedContactDuplicateCommand.ExecuteAsync(null);

                // Before the continuation executes RunContactMergeOriginalBodyAsync, switch to B and confirm B.
                fixture.ViewModel.SelectedContactMergeCandidate = fixture.FindCandidateByEmail("beta@example.com");
                fixture.ViewModel.PreviewSelectedContactDuplicateCommand.Execute(null);
                fixture.ViewModel.ContinueContactMergePreviewCommand.Execute(null);
                Assert.True(fixture.ViewModel.ContactMergeReview?.IsConfirmation == true);
                Assert.Contains("Beta", fixture.ViewModel.ContactMergeReview!.SurvivorName, StringComparison.Ordinal);
            });

            await clickATask!;

            Assert.Equal(0, fixture.ApplyMergeCallCount);
            var contacts = await fixture.ListAllContactsAsync();
            Assert.Equal(4, contacts.Count);
        });
    }

    [Fact]
    public async Task End05_Ordinary_close_reservation_checks_in_flight_work_selection_change_release_and_dispose_join()
    {
        await ContactMergeFixture.RunAsync(async fixture =>
        {
            await fixture.SeedContactsAsync(
                new Contact("c-cls-1", "Close One", ["close@example.com"]),
                new Contact("c-cls-2", "Close Two", ["close@example.com"]));
            await fixture.OpenContactsAndWaitReadyAsync();

            // 1. Open Preview or Confirmation holds ordinary desktop close.
            await fixture.OnActorAsync(async () =>
            {
                fixture.ViewModel.SelectedContactMergeCandidate = fixture.FindCandidateByEmail("close@example.com");
                fixture.ViewModel.PreviewSelectedContactDuplicateCommand.Execute(null);
                Assert.False(await fixture.ViewModel.PrepareContactMergeOrdinaryDesktopCloseAsync());

                fixture.ViewModel.CancelContactMergeReviewCommand.Execute(null);
                Assert.True(await fixture.ViewModel.PrepareContactMergeOrdinaryDesktopCloseAsync());
            });

            // 2. Untouched reservation survives real root awaits cleanly and releases back to open editing.
            await Task.Yield();
            await Task.Delay(20);
            await fixture.OnActorAsync(() =>
            {
                Assert.True(fixture.ViewModel.TryConsumeContactMergeOrdinaryDesktopClose());
                fixture.ViewModel.ReleaseContactMergeOrdinaryDesktopClose();
            });

            // 3. Raw/selection change after Prepare revokes TryConsumeContactMergeOrdinaryDesktopClose.
            await fixture.OnActorAsync(async () =>
            {
                Assert.True(await fixture.ViewModel.PrepareContactMergeOrdinaryDesktopCloseAsync());
                fixture.ViewModel.ContactSearchText = "changed";
                Assert.False(fixture.ViewModel.TryConsumeContactMergeOrdinaryDesktopClose());
                fixture.ViewModel.ReleaseContactMergeOrdinaryDesktopClose();
                fixture.ViewModel.ContactSearchText = string.Empty;
            });
            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.SearchContactsCommand.ExecuteAsync(null));
            await fixture.WaitForMergeCandidatesAsync(1);

            // 4. DisposeAsync joins an in-flight Full merge task before finishing background close.
            var enteredStore = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStore = new TaskCompletionSource<ContactMergeAdmissionDisposition?>(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.InterceptApplyMerge = async (_, inner) =>
            {
                enteredStore.TrySetResult();
                var overrideDisposition = await releaseStore.Task;
                return overrideDisposition ?? await inner();
            };

            await fixture.OnActorAsync(() =>
            {
                fixture.ViewModel.SelectedContactMergeCandidate = fixture.FindCandidateByEmail("close@example.com");
                fixture.ViewModel.PreviewSelectedContactDuplicateCommand.Execute(null);
                fixture.ViewModel.ContinueContactMergePreviewCommand.Execute(null);
            });

            try
            {
                var mergeTask = await fixture.StartCommandOnActorAsync(() =>
                    fixture.ViewModel.MergeSelectedContactDuplicateCommand.ExecuteAsync(null));
                await enteredStore.Task;

                // Cannot prepare ordinary close while merge Full task is in flight.
                await fixture.OnActorAsync(async () =>
                    Assert.False(await fixture.ViewModel.PrepareContactMergeOrdinaryDesktopCloseAsync()));

                var disposeTask = await fixture.StartDisposeOnActorAsync();
                await Task.Delay(30);
                Assert.False(disposeTask.IsCompleted);

                releaseStore.SetResult(null);
                await mergeTask;
                await disposeTask;
                Assert.Equal(1, fixture.ApplyMergeCallCount);
            }
            finally
            {
                releaseStore.TrySetResult(null);
            }
        });
    }

    [Fact]
    public async Task End06_Applied_plus_display_fault_retains_review_survives_done_fault_and_unlocks_retryable_close()
    {
        await ContactMergeFixture.RunAsync(async fixture =>
        {
            await fixture.SeedContactsAsync(
                new Contact("c-disp-1", "Display Fault One", ["disp@example.com"]),
                new Contact("c-disp-2", "Display Fault Two", ["disp@example.com"]));
            await fixture.OpenContactsAndWaitReadyAsync();

            await fixture.TriggerAppliedDisplayFaultAsync(fixture.FindCandidateByEmail("disp@example.com"));

            Assert.Equal(1, fixture.ApplyMergeCallCount);
            Assert.Equal(0, fixture.WritebackCallCount);

            await fixture.OnActorAsync(async () =>
            {
                Assert.True(fixture.ViewModel.HasContactMergeResultReview);
                Assert.False(string.IsNullOrWhiteSpace(fixture.ViewModel.ContactMergeResultReview?.Detail));
                Assert.False(fixture.ViewModel.HasContactMergeReview);
                Assert.False(fixture.ViewModel.CanMergeSelectedContactDuplicate);
                Assert.False(await fixture.ViewModel.PrepareContactMergeOrdinaryDesktopCloseAsync());
            });

            // DisposeAsync refuses while result review is unresolved, leaving cleanup retryable.
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.DisposeOnActorAsync());

            // A failing Done observer restores review cleanly without double-writing SQLite or staging writeback.
            var threwOnDone = false;
            void ThrowOnDone(object? sender, PropertyChangedEventArgs e)
            {
                if (!threwOnDone && e.PropertyName == nameof(MainWindowViewModel.ContactMergeResultReview))
                {
                    threwOnDone = true;
                    throw new InvalidOperationException("Simulated Done observer failure");
                }
            }

            await fixture.OnActorAsync(() =>
            {
                fixture.ViewModel.PropertyChanged += ThrowOnDone;
                try
                {
                    Assert.Throws<InvalidOperationException>(() =>
                        fixture.ViewModel.DoneContactMergeResultReviewCommand.Execute(null));
                }
                finally
                {
                    fixture.ViewModel.PropertyChanged -= ThrowOnDone;
                }
                Assert.True(fixture.ViewModel.HasContactMergeResultReview);
            });

            // Successful Done clears review without repeating SQL merge or writeback, then retryable close succeeds.
            await fixture.OnActorAsync(async () =>
            {
                fixture.ViewModel.DoneContactMergeResultReviewCommand.Execute(null);
                Assert.False(fixture.ViewModel.HasContactMergeResultReview);
                Assert.True(await fixture.ViewModel.PrepareContactMergeOrdinaryDesktopCloseAsync());
                Assert.True(fixture.ViewModel.TryConsumeContactMergeOrdinaryDesktopClose());
                fixture.ViewModel.ReleaseContactMergeOrdinaryDesktopClose();
            });

            Assert.Equal(1, fixture.ApplyMergeCallCount);
            Assert.Equal(0, fixture.WritebackCallCount);
            await fixture.DisposeOnActorAsync();
        });
    }

    [Fact]
    public async Task End07_Uncertain_store_unknown_disposition_reload_and_secondary_faults_refuse_without_done_clear()
    {
        // Case A: Stale & Held dispositions resolve cleanly without review debt or writeback.
        await ContactMergeFixture.RunAsync(async fixture =>
        {
            await fixture.SeedContactsAsync(
                new Contact("c-sh-1", "Stale Held One", ["staleheld@example.com"]),
                new Contact("c-sh-2", "Stale Held Two", ["staleheld@example.com"]));
            await fixture.OpenContactsAndWaitReadyAsync();

            foreach (var disposition in new[] { ContactMergeAdmissionDisposition.Stale, ContactMergeAdmissionDisposition.Held })
            {
                fixture.InterceptApplyMerge = (_, _) => Task.FromResult(disposition);
                await fixture.ConfirmAndMergeAsync(fixture.FindCandidateByEmail("staleheld@example.com"));
                await fixture.OnActorAsync(async () =>
                {
                    Assert.False(fixture.ViewModel.HasContactMergeResultReview);
                    Assert.False(fixture.ViewModel.HasContactMergeReview);
                    Assert.True(await fixture.ViewModel.PrepareContactMergeOrdinaryDesktopCloseAsync());
                    fixture.ViewModel.ReleaseContactMergeOrdinaryDesktopClose();
                });
            }

            Assert.Equal(0, fixture.WritebackCallCount);
        });

        // Case B: Uncertain store throw and secondary reporting fault retain un-clearable failure debt
        // (HasContactMergeResultReview remains false, Done cannot clear, ordinary close & DisposeAsync refuse).
        foreach (var faultMode in new[] { "StoreThrow", "SecondaryReportFault" })
        {
            await ContactMergeFixture.RunAsync(async fixture =>
            {
                await fixture.SeedContactsAsync(
                    new Contact("c-f-1", "Fault One", ["fault@example.com"]),
                    new Contact("c-f-2", "Fault Two", ["fault@example.com"]));
                await fixture.OpenContactsAndWaitReadyAsync();

                var throwSecondaryOnStatus = false;
                var heldReturned = false;
                void OnStatusChanged(object? s, PropertyChangedEventArgs e)
                {
                    if (heldReturned && throwSecondaryOnStatus && e.PropertyName == nameof(MainWindowViewModel.ContactMergeStatus))
                    {
                        throw new InvalidOperationException("Simulated secondary status reporting fault");
                    }
                }

                switch (faultMode)
                {
                    case "StoreThrow":
                        fixture.InterceptApplyMerge = (_, _) =>
                            Task.FromException<ContactMergeAdmissionDisposition>(new IOException("Uncertain store commit"));
                        break;
                    case "SecondaryReportFault":
                        fixture.InterceptApplyMerge = (_, _) =>
                        {
                            heldReturned = true;
                            return Task.FromResult(ContactMergeAdmissionDisposition.Held);
                        };
                        throwSecondaryOnStatus = true;
                        await fixture.OnActorAsync(() => fixture.ViewModel.PropertyChanged += OnStatusChanged);
                        break;
                }

                try
                {
                    if (faultMode == "StoreThrow")
                    {
                        await Assert.ThrowsAsync<IOException>(() =>
                            fixture.ConfirmAndMergeAsync(fixture.FindCandidateByEmail("fault@example.com")));
                    }
                    else
                    {
                        await Assert.ThrowsAsync<InvalidOperationException>(() =>
                            fixture.ConfirmAndMergeAsync(fixture.FindCandidateByEmail("fault@example.com")));
                    }
                }
                finally
                {
                    if (throwSecondaryOnStatus)
                    {
                        await fixture.OnActorAsync(() => fixture.ViewModel.PropertyChanged -= OnStatusChanged);
                    }
                }

                await fixture.OnActorAsync(async () =>
                {
                    Assert.False(fixture.ViewModel.HasContactMergeResultReview);
                    fixture.ViewModel.DoneContactMergeResultReviewCommand.Execute(null);
                    Assert.False(fixture.ViewModel.HasContactMergeResultReview);
                    Assert.False(fixture.ViewModel.CanMergeSelectedContactDuplicate);
                    Assert.False(await fixture.ViewModel.PrepareContactMergeOrdinaryDesktopCloseAsync());
                });

                await Assert.ThrowsAnyAsync<Exception>(() => fixture.DisposeOnActorAsync());
                Assert.Equal(0, fixture.WritebackCallCount);
            }, swallowDisposeFailureOnTeardown: true);
        }

        // Case C: Unknown store disposition and post-Applied ListContactsAsync reload fault report truthfully,
        // retain un-clearable failure debt (Done cannot clear; close/dispose refuse), and never stage provider writeback.
        foreach (var faultMode in new[] { "UnknownDisposition", "PostAppliedReloadFault" })
        {
            await ContactMergeFixture.RunAsync(async fixture =>
            {
                await fixture.SeedContactsAsync(
                    new Contact("c-g-1", "Graceful One", ["graceful@example.com"]),
                    new Contact("c-g-2", "Graceful Two", ["graceful@example.com"]));
                await fixture.OpenContactsAndWaitReadyAsync();

                if (faultMode == "UnknownDisposition")
                {
                    fixture.InterceptApplyMerge = (_, _) =>
                        Task.FromResult((ContactMergeAdmissionDisposition)999);
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        fixture.ConfirmAndMergeAsync(fixture.FindCandidateByEmail("graceful@example.com")));
                }
                else
                {
                    fixture.FailListContactsOnNextRead = true;
                    await Assert.ThrowsAsync<IOException>(() =>
                        fixture.ConfirmAndMergeAsync(fixture.FindCandidateByEmail("graceful@example.com")));
                }

                await fixture.OnActorAsync(async () =>
                {
                    Assert.False(fixture.ViewModel.HasContactMergeResultReview);
                    fixture.ViewModel.DoneContactMergeResultReviewCommand.Execute(null);
                    Assert.False(fixture.ViewModel.HasContactMergeResultReview);
                    Assert.False(fixture.ViewModel.CanMergeSelectedContactDuplicate);
                    if (faultMode == "UnknownDisposition")
                    {
                        Assert.Contains("unknown merge result", fixture.ViewModel.ContactMergeStatus, StringComparison.OrdinalIgnoreCase);
                        Assert.Equal(0, fixture.ApplyMergeCallCount);
                    }
                    else
                    {
                        Assert.Contains("could not be reloaded", fixture.ViewModel.ContactMergeStatus, StringComparison.OrdinalIgnoreCase);
                        Assert.Equal(1, fixture.ApplyMergeCallCount);
                    }

                    Assert.False(await fixture.ViewModel.PrepareContactMergeOrdinaryDesktopCloseAsync());
                });

                await Assert.ThrowsAnyAsync<Exception>(() => fixture.DisposeOnActorAsync());
                Assert.Equal(0, fixture.WritebackCallCount);
            }, swallowDisposeFailureOnTeardown: true);
        }
    }

    [Fact]
    public async Task End08_More_than_32_reviewed_display_faults_prune_cleanly_while_unresolved_debt_is_never_evicted()
    {
        await ContactMergeFixture.RunAsync(async fixture =>
        {
            const int totalPairs = 35;
            var contacts = new List<Contact>(totalPairs * 2);
            for (var i = 0; i < totalPairs; i++)
            {
                var email = $"bulk-fault-{i:00}@example.com";
                contacts.Add(new Contact($"c-b-{i:00}-1", $"Bulk {i:00} A", [email]));
                contacts.Add(new Contact($"c-b-{i:00}-2", $"Bulk {i:00} B", [email]));
            }

            await fixture.SeedContactsAsync(contacts.ToArray());
            await fixture.OpenContactsAndWaitReadyAsync();

            for (var i = 0; i < 34; i++)
            {
                var email = $"bulk-fault-{i:00}@example.com";
                await fixture.TriggerAppliedDisplayFaultAsync(fixture.FindCandidateByEmail(email));

                await fixture.OnActorAsync(() =>
                {
                    Assert.True(fixture.ViewModel.HasContactMergeResultReview);
                    fixture.ViewModel.DoneContactMergeResultReviewCommand.Execute(null);
                    Assert.False(fixture.ViewModel.HasContactMergeResultReview);
                    Assert.True(fixture.ViewModel.CanMergeSelectedContactDuplicate);
                });
            }

            Assert.Equal(34, fixture.ApplyMergeCallCount);
            Assert.Equal(0, fixture.WritebackCallCount);

            // Trigger 35th Applied + display fault and leave it UNREVIEWED; pruning must never evict unresolved debt.
            await fixture.TriggerAppliedDisplayFaultAsync(fixture.FindCandidateByEmail("bulk-fault-34@example.com"));

            await fixture.OnActorAsync(async () =>
            {
                Assert.True(fixture.ViewModel.HasContactMergeResultReview);
                Assert.False(fixture.ViewModel.CanMergeSelectedContactDuplicate);
                Assert.False(await fixture.ViewModel.PrepareContactMergeOrdinaryDesktopCloseAsync());

                // Direct invocation of PruneReviewedContactMergePresentationDebts preserves the unresolved attempt.
                var pruneMethod = typeof(MainWindowViewModel).GetMethod(
                    "PruneReviewedContactMergePresentationDebts",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(pruneMethod);
                pruneMethod!.Invoke(fixture.ViewModel, null);

                var debtsField = typeof(MainWindowViewModel).GetField(
                    "contactMergePresentationDebts",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                var debts = (System.Collections.ICollection)debtsField!.GetValue(fixture.ViewModel)!;
                Assert.Equal(1, debts.Count);
            });

            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.DisposeOnActorAsync());

            await fixture.OnActorAsync(() => fixture.ViewModel.DoneContactMergeResultReviewCommand.Execute(null));
            await fixture.DisposeOnActorAsync();
            Assert.Equal(35, fixture.ApplyMergeCallCount);
            Assert.Equal(0, fixture.WritebackCallCount);
        });
    }

    private sealed class ContactMergeFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;
        private readonly ContactMergeStoreRecorder storeRecorder;
        private readonly ContactWritebackRecorder writebackRecorder;
        private readonly bool swallowDisposeFailureOnTeardown;
        private bool disposedVm;

        private ContactMergeFixture(
            string rootDirectory,
            ServiceProvider services,
            MainWindowViewModel viewModel,
            ContactMergeStoreRecorder storeRecorder,
            ContactWritebackRecorder writebackRecorder,
            bool swallowDisposeFailureOnTeardown)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            ViewModel = viewModel;
            this.storeRecorder = storeRecorder;
            this.writebackRecorder = writebackRecorder;
            this.swallowDisposeFailureOnTeardown = swallowDisposeFailureOnTeardown;
        }

        public MainWindowViewModel ViewModel { get; }
        public int ApplyMergeCallCount => storeRecorder.ApplyMergeCallCount;
        public int WritebackCallCount => writebackRecorder.CallCount;

        public Func<ContactMergeAdmissionRequest, Func<Task<ContactMergeAdmissionDisposition>>, Task<ContactMergeAdmissionDisposition>>? InterceptApplyMerge
        {
            get => storeRecorder.InterceptApplyMerge;
            set => storeRecorder.InterceptApplyMerge = value;
        }

        public bool FailListContactsOnNextRead
        {
            get => storeRecorder.FailListContactsOnNextRead;
            set => storeRecorder.FailListContactsOnNextRead = value;
        }

        public static async Task RunAsync(Func<ContactMergeFixture, Task> body, bool swallowDisposeFailureOnTeardown = false)
        {
            var baseDir = Path.GetFullPath(Path.GetTempPath());
            if (OperatingSystem.IsMacOS())
            {
                if (baseDir.StartsWith("/var/", StringComparison.Ordinal)) baseDir = "/private" + baseDir;
                else if (baseDir.StartsWith("/tmp/", StringComparison.Ordinal)) baseDir = "/private" + baseDir;
            }
            var rootDirectory = Path.Combine(baseDir, $"tapal-merge-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            ServiceProvider? services = null;
            ContactMergeFixture? fixture = null;

            try
            {
                TestLiveUiDispatcher.EnsureInitialized();
                services = await TestLiveUiDispatcher.InvokeAsync(() =>
                    AppCompositionRoot.Build(
                        rootDirectory,
                        prefersReducedMotion: false,
                        prefersDarkTheme: false,
                        platformServices: platform,
                        liveUiPresentationActor: true));

                var innerStore = services.GetRequiredService<ILocalMailStore>();
                await innerStore.InitializeAsync(CancellationToken.None);

                var storeRecorder = ContactMergeStoreProxy.Wrap(innerStore);
                var writebackRecorder = new ContactWritebackRecorder();
                var actorBinding = services.GetRequiredService<StatusPresentationActorBinding>();

                var vm = await TestLiveUiDispatcher.InvokeAsync(() => new MainWindowViewModel(
                    services.GetRequiredService<IShellNavigationService>(),
                    services.GetRequiredService<IPlatformServices>(),
                    storeRecorder.Proxy,
                    services.GetRequiredService<LocalStoreRecoveryService>(),
                    storeRecorder.Proxy,
                    services.GetRequiredService<IMailCommandService>(),
                    storeRecorder.Proxy,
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
                    writebackRecorder,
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
                    attachmentMemoryService: services.GetRequiredService<IAttachmentMemoryService>(),
                    remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                    statusPresentationActor: actorBinding,
                    localTaskStore: services.GetRequiredService<ILocalTaskStore>()));

                fixture = new ContactMergeFixture(
                    rootDirectory, services, vm, storeRecorder, writebackRecorder, swallowDisposeFailureOnTeardown);
                await fixture.InitializeViewModelAsync();
                await body(fixture);
            }
            finally
            {
                if (fixture is not null)
                {
                    try { await fixture.DisposeAsync(); }
                    catch when (swallowDisposeFailureOnTeardown) { }
                }
                else
                {
                    if (services is not null)
                    {
                        try { await services.DisposeAsync(); }
                        catch { }
                    }

                    try
                    {
                        if (Directory.Exists(rootDirectory))
                        {
                            Directory.Delete(rootDirectory, recursive: true);
                        }
                    }
                    catch { }
                }
            }
        }

        private async Task InitializeViewModelAsync()
        {
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                await ViewModel.InitializeAsync();
                if (ViewModel.IsFirstRunOnboardingActive)
                {
                    await ViewModel.SkipOnboardingCommand.ExecuteAsync(null);
                }
            });
        }

        public async Task SeedContactsAsync(params Contact[] contacts)
        {
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.UpsertContactsAsync(contacts, CancellationToken.None);
        }

        public async Task<string> SeedVerifiedGmailAccountAsync(string accountId, string email)
        {
            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            var store = services.GetRequiredService<ILocalMailStore>();
            StoredImapSmtpAccount issued;
            await using (var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            {
                var draft = new StoredImapSmtpAccount(
                    AccountId: accountId,
                    DisplayName: "Gmail Work",
                    EmailAddress: email,
                    ProviderProfileId: "gmail",
                    ImapHost: "imap.gmail.com",
                    ImapPort: 993,
                    ImapSecurity: MailTransportSecurity.SslTls,
                    SmtpHost: "smtp.gmail.com",
                    SmtpPort: 465,
                    SmtpSecurity: MailTransportSecurity.SslTls,
                    AuthenticationKind: MailAuthenticationKind.OAuth2Bearer,
                    CredentialUserName: email,
                    SecretName: $"secret-{accountId}",
                    MaxMessagesPerFolder: 100,
                    DownloadBodies: true)
                {
                    GooglePrincipal = new GoogleOAuthPrincipal("https://accounts.google.com", "sub-jordan"),
                    SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
                };
                using var scope = await configuration.BeginGmailProvisioningAsync(draft, owner, CancellationToken.None);
                issued = scope.Account;
                await configuration.SaveAsync(issued, CancellationToken.None, owner);
            }

            await store.UpsertAccountAsync(
                new MailAccount(accountId, "Gmail Work", email, MailProviderKind.Gmail, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);
            return issued.AccountIncarnationId!;
        }

        public async Task OpenContactsAndWaitReadyAsync()
        {
            await OnActorAsync(() => ViewModel.OpenContactsCompanionCommand.Execute(null));
            await WaitForMergeCandidatesAsync(1);
        }

        public Task WaitForMergeCandidatesAsync(int minCount = 1) =>
            WaitUntilAsync(() => ViewModel.ContactsLoading.IsReady && ViewModel.ContactMergeCandidates.Count >= minCount);

        public ContactMergeCandidateViewModel FindCandidateByEmail(string email) =>
            ViewModel.ContactMergeCandidates.Single(c =>
                c.SurvivorOptions.Any(opt => opt.Contact.EmailAddresses.Any(
                    addr => string.Equals(addr, email, StringComparison.OrdinalIgnoreCase))));

        public async Task ConfirmAndMergeAsync(ContactMergeCandidateViewModel candidate)
        {
            await OnActorAsync(() =>
            {
                ViewModel.SelectedContactMergeCandidate = candidate;
                ViewModel.PreviewSelectedContactDuplicateCommand.Execute(null);
                ViewModel.ContinueContactMergePreviewCommand.Execute(null);
            });
            await ExecuteCommandOnActorAsync(() =>
                ViewModel.MergeSelectedContactDuplicateCommand.ExecuteAsync(null));
        }

        public async Task TriggerAppliedDisplayFaultAsync(ContactMergeCandidateViewModel candidate)
        {
            var previousApplies = storeRecorder.ApplyMergeCallCount;
            var faultThrown = false;
            void ThrowOnPostAppliedStatus(object? sender, PropertyChangedEventArgs e)
            {
                if (!faultThrown &&
                    e.PropertyName == nameof(MainWindowViewModel.StatusText) &&
                    storeRecorder.ApplyMergeCallCount > previousApplies)
                {
                    faultThrown = true;
                    throw new InvalidOperationException("Simulated post-Applied StatusText display fault");
                }
            }

            await OnActorAsync(() =>
            {
                ViewModel.StatusText = $"Ready for applied display fault {previousApplies}";
                ViewModel.PropertyChanged += ThrowOnPostAppliedStatus;
                ViewModel.SelectedContactMergeCandidate = candidate;
                ViewModel.PreviewSelectedContactDuplicateCommand.Execute(null);
                ViewModel.ContinueContactMergePreviewCommand.Execute(null);
            });

            try
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ExecuteCommandOnActorAsync(() =>
                        ViewModel.MergeSelectedContactDuplicateCommand.ExecuteAsync(null)));
            }
            finally
            {
                await OnActorAsync(() => ViewModel.PropertyChanged -= ThrowOnPostAppliedStatus);
            }

            Assert.True(faultThrown);
        }

        public async Task<IReadOnlyList<Contact>> ListAllContactsAsync()
        {
            var store = services.GetRequiredService<ILocalMailStore>();
            var page = await store.ListContactsAsync(new ContactQuery(string.Empty, 200), new PageRequest(0, 200), CancellationToken.None);
            return page.Items;
        }

        public Task OnActorAsync(Action action) =>
            TestLiveUiDispatcher.InvokeAsync(() => { action(); return true; });

        public Task OnActorAsync(Func<Task> action) =>
            TestLiveUiDispatcher.InvokeAsync(action);

        public Task<T> QueryActorAsync<T>(Func<T> func) =>
            TestLiveUiDispatcher.InvokeAsync(func);

        public async Task ExecuteCommandOnActorAsync(Func<Task> commandFactory)
        {
            Task? running = null;
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                running = commandFactory();
                return true;
            });
            await running!;
        }

        public async Task<Task> StartCommandOnActorAsync(Func<Task> commandFactory)
        {
            Task? started = null;
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                started = commandFactory();
                return true;
            });
            return started!;
        }

        public async Task DisposeOnActorAsync()
        {
            await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            disposedVm = true;
        }

        public async Task<Task> StartDisposeOnActorAsync()
        {
            Task? started = null;
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                started = TrackAsync();
                return true;
            });
            return started!;

            async Task TrackAsync()
            {
                await ViewModel.DisposeAsync();
                disposedVm = true;
            }
        }

        private async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 30000)
        {
            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (await QueryActorAsync(predicate)) return;
                await Task.Delay(15);
            }

            Assert.True(await QueryActorAsync(predicate));
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!disposedVm)
                {
                    try
                    {
                        await DisposeOnActorAsync();
                    }
                    catch when (swallowDisposeFailureOnTeardown) { }
                }
            }
            finally
            {
                await services.DisposeAsync();
                try
                {
                    if (Directory.Exists(rootDirectory))
                    {
                        Directory.Delete(rootDirectory, recursive: true);
                    }
                }
                catch { }
            }
        }
    }

    private sealed class ContactWritebackRecorder : IContactProviderWritebackService
    {
        private int callCount;
        public int CallCount => Volatile.Read(ref callCount);

        public Task<ContactProviderWritebackResult> UpsertContactAsync(
            Contact contact,
            StoredImapSmtpAccount account,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref callCount);
            return Task.FromResult(new ContactProviderWritebackResult(false, "Blocked", "Recorder blocked.", string.Empty, false));
        }

        public Task<ContactProviderImportResult> ImportMissingGmailContactsAsync(
            StoredImapSmtpAccount account,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref callCount);
            return Task.FromResult(new ContactProviderImportResult(false, 0, 0, "Blocked", "Recorder blocked."));
        }
    }

    public interface IContactMergeCompositeStore :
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

    public sealed class ContactMergeStoreRecorder
    {
        private int applyMergeCallCount;
        public ContactMergeStoreRecorder(IContactMergeCompositeStore proxy) => Proxy = proxy;
        public IContactMergeCompositeStore Proxy { get; }
        public int ApplyMergeCallCount => Volatile.Read(ref applyMergeCallCount);
        public Func<ContactMergeAdmissionRequest, Func<Task<ContactMergeAdmissionDisposition>>, Task<ContactMergeAdmissionDisposition>>? InterceptApplyMerge { get; set; }
        public bool FailListContactsOnNextRead { get; set; }
        public void IncrementApplyMerge() => Interlocked.Increment(ref applyMergeCallCount);
    }

    public class ContactMergeStoreProxy : DispatchProxy
    {
        private ILocalMailStore? inner;
        private ContactMergeStoreRecorder? recorder;

        public static ContactMergeStoreRecorder Wrap(ILocalMailStore inner)
        {
            var proxy = Create<IContactMergeCompositeStore, ContactMergeStoreProxy>();
            var wrapper = (ContactMergeStoreProxy)(object)proxy;
            wrapper.inner = inner;
            wrapper.recorder = new ContactMergeStoreRecorder(proxy);
            return wrapper.recorder;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ILocalMailStore.ApplyContactMergeIfCurrentAsync) &&
                args is { Length: >= 1 } && args[0] is ContactMergeAdmissionRequest request)
            {
                return InterceptApplyAsync(request, targetMethod, args);
            }

            if (targetMethod?.Name == nameof(ILocalMailStore.ListContactsAsync) &&
                recorder!.FailListContactsOnNextRead &&
                recorder.ApplyMergeCallCount > 0)
            {
                recorder.FailListContactsOnNextRead = false;
                return Task.FromException<PageResult<Contact>>(
                    new IOException("Simulated post-Applied ListContactsAsync reload failure"));
            }

            try
            {
                return targetMethod!.Invoke(inner, args);
            }
            catch (TargetInvocationException ex)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException ?? ex).Throw();
                throw;
            }
        }

        private async Task<ContactMergeAdmissionDisposition> InterceptApplyAsync(
            ContactMergeAdmissionRequest request,
            MethodInfo targetMethod,
            object?[] args)
        {
            Task<ContactMergeAdmissionDisposition> CallInner()
            {
                try
                {
                    return (Task<ContactMergeAdmissionDisposition>)targetMethod.Invoke(inner, args)!;
                }
                catch (TargetInvocationException ex)
                {
                    ExceptionDispatchInfo.Capture(ex.InnerException ?? ex).Throw();
                    throw;
                }
            }

            if (recorder!.InterceptApplyMerge is { } handler)
            {
                var disposition = await handler(request, CallInner);
                if (disposition == ContactMergeAdmissionDisposition.Applied)
                {
                    recorder.IncrementApplyMerge();
                }

                return disposition;
            }

            var result = await CallInner();
            recorder.IncrementApplyMerge();
            return result;
        }
    }
}
