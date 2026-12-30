// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.Input;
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
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

[CollectionDefinition("TapalSenderSettingsCallbackOwnershipEndSequential", DisableParallelization = true)]
public sealed class TapalSenderSettingsCallbackOwnershipEndCollectionDefinition
{
}

[Collection("TapalSenderSettingsCallbackOwnershipEndSequential")]
public sealed class SenderSettingsCallbackOwnershipEndTests
{
    private const string SenderPreferencesKeyName = "tapal.sender-preferences.key.v1";

    private static readonly string[] AllFailedReadFieldProperties =
    [
        nameof(MainWindowViewModel.SenderPreferences),
        nameof(MainWindowViewModel.SenderNotificationPreferences),
        nameof(MainWindowViewModel.SelectedSenderPreference),
        nameof(MainWindowViewModel.SelectedSenderNotificationPreference),
        nameof(MainWindowViewModel.SelectedSenderPreferenceKind),
        nameof(MainWindowViewModel.SenderPreferenceEmail),
        nameof(MainWindowViewModel.SenderPreferenceNote),
        nameof(MainWindowViewModel.SelectedSenderNotificationMode),
        nameof(MainWindowViewModel.SenderNotificationEmail),
        nameof(MainWindowViewModel.SenderNotificationNote),
        nameof(MainWindowViewModel.VacationReplyEnabled),
        nameof(MainWindowViewModel.VacationReplySubject),
        nameof(MainWindowViewModel.VacationReplyBody),
        nameof(MainWindowViewModel.VacationReplyStart),
        nameof(MainWindowViewModel.VacationReplyEnd)
    ];

    private static readonly string[] ReviewStatusProperties =
    [
        nameof(MainWindowViewModel.SenderPreferenceStatus),
        nameof(MainWindowViewModel.SenderNotificationStatus),
        nameof(MainWindowViewModel.SelectedSenderTrustStatus),
        nameof(MainWindowViewModel.VacationReplyStatus)
    ];

    private static readonly string[] MailSafetyNotificationProperties =
    [
        nameof(MainWindowViewModel.SelectedSenderFutureEffect),
        nameof(MainWindowViewModel.SelectedSenderCurrentEffect),
        nameof(MainWindowViewModel.MailSafetyOverview),
        nameof(MainWindowViewModel.SafetySettingsOverviewState),
        nameof(MainWindowViewModel.SafetySettingsSenderTrustStatus),
        nameof(MainWindowViewModel.SafetySettingsSavedSendersStatus),
        nameof(MainWindowViewModel.HasSenderPreferences),
        nameof(MainWindowViewModel.IsSenderPreferencesEmptyState),
        nameof(MainWindowViewModel.HasSenderNotificationPreferences),
        nameof(MainWindowViewModel.IsSenderNotificationPreferencesEmptyState),
        nameof(MainWindowViewModel.SafetySettingsSenderNotificationStatus),
        nameof(MainWindowViewModel.SafetySettingsSavedSenderNotificationsStatus),
        nameof(MainWindowViewModel.RemoteContentTrustedSenderSettingsStatus),
        nameof(MainWindowViewModel.ContactMergeLearningSettingsStatus),
        nameof(MainWindowViewModel.SafetySettingsBlockedCleanupStatus),
        nameof(MainWindowViewModel.BlockedSenderCleanupPreview),
        nameof(MainWindowViewModel.SettingsSectionOverviewTitle),
        nameof(MainWindowViewModel.SettingsSectionOverviewDetail),
        nameof(MainWindowViewModel.SettingsSectionOverviewState),
        nameof(MainWindowViewModel.SettingsSectionOverviewNextStep),
        nameof(MainWindowViewModel.SettingsSectionOverviewSafetyNote)
    ];

    private static readonly string[] RemoteMessageContentNotificationProperties =
    [
        nameof(MainWindowViewModel.HasRemoteMessageContent),
        nameof(MainWindowViewModel.IsSelectedSenderRemoteContentTrusted),
        nameof(MainWindowViewModel.CanLoadRemoteMessageContent),
        nameof(MainWindowViewModel.CanTrustSelectedRemoteContentSender),
        nameof(MainWindowViewModel.CanRemoveSelectedRemoteContentTrust),
        nameof(MainWindowViewModel.RemoteMessageContentCountLabel),
        nameof(MainWindowViewModel.RemoteMessageContentStatus),
        nameof(MainWindowViewModel.RemoteContentTrustedSenderSettingsStatus)
    ];

    public static TheoryData<string, bool> End01FailedReadFieldData()
    {
        var data = new TheoryData<string, bool>();
        foreach (var property in AllFailedReadFieldProperties)
        {
            data.Add(property, false);
            data.Add(property, true);
        }

        return data;
    }

    public static TheoryData<string> End03StatusAndDimensionData()
    {
        var data = new TheoryData<string>();
        foreach (var property in ReviewStatusProperties)
        {
            data.Add(property);
        }

        return data;
    }

    public static TheoryData<string, bool> End04ClearReviewData()
    {
        var data = new TheoryData<string, bool>();
        foreach (var property in ReviewStatusProperties)
        {
            data.Add(property, false);
            data.Add(property, true);
        }

        return data;
    }

    public static TheoryData<ActorMode> AllActorModesData() =>
        new() { ActorMode.Unbound, ActorMode.Headless, ActorMode.LiveUi };

    private static readonly (string Phase, string Property, Func<MainWindowViewModel, bool> PhasePredicate)[] End06SuccessReadThrowCases =
    [
        ("ProjectSenderSetting", nameof(MainWindowViewModel.SenderPreferenceStatus), vm => SenderSettingsProbe.GetProjectionOwner(vm) != 0 && SenderSettingsProbe.GetViewNeedsReview(vm)),
        ("ClearReview", nameof(MainWindowViewModel.SenderPreferenceStatus), vm => SenderSettingsProbe.GetProjectionOwner(vm) != 0 && !SenderSettingsProbe.GetViewNeedsReview(vm)),
        ("ClearReview", nameof(MainWindowViewModel.SenderNotificationStatus), vm => SenderSettingsProbe.GetProjectionOwner(vm) != 0 && !SenderSettingsProbe.GetViewNeedsReview(vm)),
        ("ClearReview", nameof(MainWindowViewModel.SelectedSenderTrustStatus), vm => SenderSettingsProbe.GetProjectionOwner(vm) != 0 && !SenderSettingsProbe.GetViewNeedsReview(vm) && SenderSettingsProbe.GetSnapshotTrustHeld(vm) == 1),
        ("ClearReview", nameof(MainWindowViewModel.VacationReplyStatus), vm => SenderSettingsProbe.GetProjectionOwner(vm) != 0 && !SenderSettingsProbe.GetViewNeedsReview(vm)),
        ("ProjectionField", nameof(MainWindowViewModel.SenderPreferences), vm => SenderSettingsProbe.GetProjectionOwner(vm) != 0),
        ("ProjectionField", nameof(MainWindowViewModel.SenderNotificationPreferences), vm => SenderSettingsProbe.GetProjectionOwner(vm) != 0),
        ("ProjectionField", nameof(MainWindowViewModel.SelectedSenderPreference), vm => SenderSettingsProbe.GetProjectionOwner(vm) != 0),
        ("ProjectionField", nameof(MainWindowViewModel.SelectedSenderNotificationPreference), vm => SenderSettingsProbe.GetProjectionOwner(vm) != 0),
        ("ProjectionField", nameof(MainWindowViewModel.SenderPreferenceEmail), vm => SenderSettingsProbe.GetProjectionOwner(vm) != 0),
        ("ProjectionField", nameof(MainWindowViewModel.SenderNotificationEmail), vm => SenderSettingsProbe.GetProjectionOwner(vm) != 0),
        ("ProjectionField", nameof(MainWindowViewModel.VacationReplySubject), vm => SenderSettingsProbe.GetProjectionOwner(vm) != 0),
        ("ProjectionField", nameof(MainWindowViewModel.SelectedSenderFutureEffect), vm => SenderSettingsProbe.GetProjectionOwner(vm) != 0),
        ("RemoteContent", nameof(MainWindowViewModel.RemoteContentTrustedSenderSettingsStatus), vm => SenderSettingsProbe.GetProjectionOwner(vm) != 0 && SenderSettingsProbe.GetSnapshotTrustHeld(vm) == 0),
        ("FinalStatus", nameof(MainWindowViewModel.SenderPreferenceStatus), vm => SenderSettingsProbe.GetProjectionOwner(vm) == 0 && SenderSettingsProbe.GetSnapshotTrustHeld(vm) == 0),
        ("FinalStatus", nameof(MainWindowViewModel.SenderNotificationStatus), vm => SenderSettingsProbe.GetProjectionOwner(vm) == 0 && SenderSettingsProbe.GetSnapshotTrustHeld(vm) == 0),
        ("FinalStatus", nameof(MainWindowViewModel.SelectedSenderTrustStatus), vm => SenderSettingsProbe.GetProjectionOwner(vm) == 0 && SenderSettingsProbe.GetSnapshotTrustHeld(vm) == 0),
        ("FinalStatus", nameof(MainWindowViewModel.VacationReplyStatus), vm => SenderSettingsProbe.GetProjectionOwner(vm) == 0 && SenderSettingsProbe.GetSnapshotTrustHeld(vm) == 0)
    ];

    public static TheoryData<string, bool> End06FailedReadThrowData()
    {
        var data = new TheoryData<string, bool>
        {
            { nameof(MainWindowViewModel.HasRemoteMessageContent), false },
            { nameof(MainWindowViewModel.SelectedSenderFutureEffect), true },
            { nameof(MainWindowViewModel.HasRemoteMessageContent), true }
        };
        foreach (var fieldProp in AllFailedReadFieldProperties)
        {
            data.Add(fieldProp, true);
        }

        return data;
    }

    public static TheoryData<string, string> End06SuccessReadThrowData()
    {
        var data = new TheoryData<string, string>();
        foreach (var (phase, property, _) in End06SuccessReadThrowCases)
        {
            data.Add(phase, property);
        }

        return data;
    }

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-01:
    // Each of fifteen direct failed-read field callbacks admits a later equal or distinct sender refresh.
    // The original read revision is invalid before the old publication resumes; no remaining old field,
    // safety, remote or failed-read audit tail follows.
    [Theory]
    [MemberData(nameof(End01FailedReadFieldData))]
    public async Task End01_DirectFailedReadFieldCallbacksAdmitEqualOrDistinctRefreshAndStopOldTail(
        string targetProperty,
        bool distinctRecoveredFollowup)
    {
        await using var fixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless);
        var viewModel = fixture.ViewModel;

        var targetIndex = Array.IndexOf(AllFailedReadFieldProperties, targetProperty);
        Assert.True(targetIndex >= 0);

        var secondReadEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readAttempt = 0;

        fixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
        {
            var attempt = Interlocked.Increment(ref readAttempt);
            if (attempt == 1)
            {
                throw new InvalidDataException("Simulated authentication failure on read #1.");
            }

            secondReadEntered.TrySetResult(true);
            await releaseSecondRead.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            if (!distinctRecoveredFollowup)
            {
                throw new InvalidDataException("Simulated equal failed refresh on read #2.");
            }

            return await inner(ct);
        });

        Task<bool>? followupTask = null;
        var callbackTriggered = false;
        long revisionBeforeFollowup = 0;
        long revisionInsideCallbackAfterFollowup = 0;
        var propertiesAfterFollowupBeforeSecondRelease = new List<string>();
        var auditAddedBeforeSecondRelease = false;

        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName is null)
            {
                return;
            }

            if (callbackTriggered && SenderSettingsProbe.GetProjectionOwner(viewModel) == revisionBeforeFollowup)
            {
                propertiesAfterFollowupBeforeSecondRelease.Add(args.PropertyName);
                return;
            }

            if (!callbackTriggered && args.PropertyName == targetProperty)
            {
                callbackTriggered = true;
                revisionBeforeFollowup = SenderSettingsProbe.GetReadRevision(viewModel);
                followupTask = SenderSettingsProbe.ReloadAsync(viewModel, CancellationToken.None);
                revisionInsideCallbackAfterFollowup = SenderSettingsProbe.GetReadRevision(viewModel);
            }
        };

        NotifyCollectionChangedEventHandler auditHandler = (_, _) =>
        {
            if (callbackTriggered && SenderSettingsProbe.GetProjectionOwner(viewModel) == revisionBeforeFollowup)
            {
                auditAddedBeforeSecondRelease = true;
            }
        };

        await fixture.OnActorAsync(() =>
        {
            viewModel.PropertyChanged += handler;
            ((INotifyCollectionChanged)viewModel.AuditLog).CollectionChanged += auditHandler;
        });

        bool firstResult;
        try
        {
            firstResult = await fixture.InvokeReloadAsync();
        }
        finally
        {
            await fixture.OnActorAsync(() =>
            {
                viewModel.PropertyChanged -= handler;
                ((INotifyCollectionChanged)viewModel.AuditLog).CollectionChanged -= auditHandler;
            });
        }

        Assert.False(firstResult);
        Assert.True(callbackTriggered);
        Assert.NotNull(followupTask);
        Assert.True(revisionInsideCallbackAfterFollowup > revisionBeforeFollowup);
        await secondReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Verify no remaining field callbacks, safety notifications, remote-content notifications,
        // or failed-read audit entries ran from the invalidated first failed read.
        for (var remaining = targetIndex + 1; remaining < AllFailedReadFieldProperties.Length; remaining++)
        {
            Assert.DoesNotContain(AllFailedReadFieldProperties[remaining], propertiesAfterFollowupBeforeSecondRelease);
        }

        foreach (var safetyProp in MailSafetyNotificationProperties)
        {
            Assert.DoesNotContain(safetyProp, propertiesAfterFollowupBeforeSecondRelease);
        }

        foreach (var remoteProp in RemoteMessageContentNotificationProperties)
        {
            Assert.DoesNotContain(remoteProp, propertiesAfterFollowupBeforeSecondRelease);
        }

        Assert.False(auditAddedBeforeSecondRelease);
        await fixture.OnActorAsync(() =>
        {
            Assert.DoesNotContain(viewModel.AuditLog, entry => entry.Action == "Sender preferences held");
            Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(viewModel));
            Assert.True(SenderSettingsProbe.GetViewNeedsReview(viewModel));
            Assert.True(SenderSettingsProbe.GetPrivateStorageHeld(viewModel));
        });

        releaseSecondRead.TrySetResult(true);
        var followupResult = await followupTask!.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.WaitUntilAsync(() =>
            SenderSettingsProbe.GetProjectionOwner(viewModel) == 0 &&
            viewModel.AuditLog.Any(entry => entry.Action == "Sender preferences held") == !distinctRecoveredFollowup);

        if (distinctRecoveredFollowup)
        {
            Assert.True(followupResult);
            await fixture.OnActorAsync(() =>
            {
                Assert.False(SenderSettingsProbe.GetViewNeedsReview(viewModel));
                Assert.False(SenderSettingsProbe.GetPrivateStorageHeld(viewModel));
                Assert.Equal(0, SenderSettingsProbe.GetSnapshotTrustHeld(viewModel));
                Assert.NotEmpty(viewModel.SenderPreferences);
            });
        }
        else
        {
            Assert.False(followupResult);
            await fixture.OnActorAsync(() =>
            {
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(viewModel));
                Assert.True(SenderSettingsProbe.GetPrivateStorageHeld(viewModel));
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(viewModel));
                Assert.Contains(viewModel.AuditLog, entry => entry.Action == "Sender preferences held");
            });
        }
    }

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-01 (Public RefreshSenderSettingsCommand path):
    // Verifies the public RelayCommand itself admits a follow-up refresh inside a failed-read callback.
    [Fact]
    public async Task End01_RefreshSenderSettingsCommandInsideFailedReadCallbackInvalidatesOldTail()
    {
        await using var fixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless);
        var viewModel = fixture.ViewModel;

        var secondEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = 0;
        fixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
        {
            if (Interlocked.Increment(ref attempt) == 1)
            {
                throw new InvalidDataException("Simulated failed read #1.");
            }

            secondEntered.TrySetResult(true);
            await releaseSecond.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            return await inner(ct);
        });

        Task? refreshCommandTask = null;
        var triggered = false;
        long read1Owner = 0;
        var postTriggerEvents = new List<string>();
        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName is null)
            {
                return;
            }

            if (triggered && SenderSettingsProbe.GetProjectionOwner(viewModel) == read1Owner)
            {
                postTriggerEvents.Add(args.PropertyName);
                return;
            }

            if (!triggered && args.PropertyName == nameof(MainWindowViewModel.SelectedSenderPreference))
            {
                triggered = true;
                read1Owner = SenderSettingsProbe.GetProjectionOwner(viewModel);
                refreshCommandTask = viewModel.RefreshSenderSettingsCommand.ExecuteAsync(null);
            }
        };

        await fixture.OnActorAsync(() => viewModel.PropertyChanged += handler);
        bool firstResult;
        try
        {
            firstResult = await fixture.InvokeReloadAsync();
        }
        finally
        {
            await fixture.OnActorAsync(() => viewModel.PropertyChanged -= handler);
        }

        Assert.True(triggered);
        Assert.False(firstResult);
        Assert.NotNull(refreshCommandTask);
        await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(nameof(MainWindowViewModel.VacationReplyEnd), postTriggerEvents);
        Assert.DoesNotContain(nameof(MainWindowViewModel.MailSafetyOverview), postTriggerEvents);
        await fixture.OnActorAsync(() =>
            Assert.DoesNotContain(viewModel.AuditLog, entry => entry.Action == "Sender preferences held"));

        releaseSecond.TrySetResult(true);
        await refreshCommandTask!.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.OnActorAsync(() =>
        {
            Assert.False(SenderSettingsProbe.GetViewNeedsReview(viewModel));
            Assert.Equal(0, SenderSettingsProbe.GetSnapshotTrustHeld(viewModel));
        });
    }

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-02:
    // Privacy cancellation during MarkReview admits a later read before the four status notifications.
    // Keep the fail-closed reservation but refuse the obsolete status tail after the callback.
    [Fact]
    public async Task End02_PrivacyCancellationDuringMarkReviewAdmitsLaterReadAndRefusesObsoleteStatusTail()
    {
        // Route A: Off-actor MarkReview in HoldSenderSettingsViewAsync(readOwner) triggers privacy
        // cancellation on the in-flight automatic remote image operation; the cancellation callback
        // admits a later authenticated read before the actor-queued MarkReview runs, so the fail-closed
        // hold and revocation are retained while the obsolete four-status tail is refused.
        await using var fixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: false,
            actorMode: ActorMode.Headless,
            seedTrustedRemoteSender: "brief@example.com");
        var viewModel = fixture.ViewModel;

        var imageLoadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseImageLoad = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationCallbackFired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? laterReadTask = null;
        var pauseLaterRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var laterReadEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        fixture.SetRemoteImageHandler(async (source, token) =>
        {
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var _ = token.Register(() =>
            {
                laterReadTask = SenderSettingsProbe.ReloadAsync(viewModel, CancellationToken.None);
                cancellationCallbackFired.TrySetResult(true);
                cancelled.TrySetCanceled(token);
            });
            imageLoadStarted.TrySetResult(true);
            await Task.WhenAny(releaseImageLoad.Task, cancelled.Task).WaitAsync(TimeSpan.FromSeconds(10));
            token.ThrowIfCancellationRequested();
            return new RemoteImageLoadResult(
                RemoteImageLoadOutcome.Loaded,
                SenderSettingsCallbackFixture.SamplePngBytes,
                "image/png",
                source.Host,
                "Loaded");
        });

        await fixture.SelectRemoteImageMessageAndAwaitImageStartAsync(imageLoadStarted);

        fixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
        {
            laterReadEntered.TrySetResult(true);
            await pauseLaterRead.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            return await inner(ct);
        });

        // Hold the headless actor occupied while HoldSenderSettingsViewAsync runs off-actor,
        // so RevokeCurrentAutomaticRemoteImagesForSenderSettings executes its cancellation callback
        // and admits the later read before MarkReview's actor turn runs the four status notifications.
        var actorGateEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseActorGate = new ManualResetEventSlim(false);
        var actorHoldSubmission = fixture.Actor!.TrySubmitNormal(() =>
        {
            actorGateEntered.TrySetResult(true);
            releaseActorGate.Wait(TimeSpan.FromSeconds(10));
        });
        Assert.Equal(StatusActorAdmission.Accepted, actorHoldSubmission.Admission);
        await actorGateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var statusNotificationsDuringHoldWindow = new ConcurrentQueue<string>();
        PropertyChangedEventHandler statusRecorder = (_, args) =>
        {
            if (args.PropertyName is not null && Array.IndexOf(ReviewStatusProperties, args.PropertyName) >= 0)
            {
                statusNotificationsDuringHoldWindow.Enqueue(args.PropertyName);
            }
        };
        viewModel.PropertyChanged += statusRecorder;

        Task holdTask;
        try
        {
            var capturedRead = await Task.Run(() => SenderSettingsProbe.GetReadRevision(viewModel));
            holdTask = SenderSettingsProbe.HoldAsync(viewModel, readOwner: capturedRead);

            await cancellationCallbackFired.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Fail-closed reservation, automatic image revocation, and later-read admission
            // must all be stored before the actor turn executes.
            Assert.True(SenderSettingsProbe.GetReadRevision(viewModel) > capturedRead);
            Assert.True(SenderSettingsProbe.GetViewNeedsReview(viewModel));
            Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(viewModel));
            Assert.Equal(-1, SenderSettingsProbe.GetTrustedServiceIntentRevision(viewModel));
            Assert.True(SenderSettingsProbe.IsAutomaticRemoteImageRevoked(viewModel));

            releaseActorGate.Set();
            await actorHoldSubmission.Receipt!.Settlement.WaitAsync(TimeSpan.FromSeconds(5));
            await holdTask.WaitAsync(TimeSpan.FromSeconds(5));
            await laterReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Obsolete MarkReview actor turn saw readOwner != senderSettingsReadRevision and refused
            // all four obsolete status notifications.
            Assert.Empty(statusNotificationsDuringHoldWindow);
        }
        finally
        {
            releaseActorGate.Set();
            viewModel.PropertyChanged -= statusRecorder;
            releaseImageLoad.TrySetResult(true);
        }

        pauseLaterRead.TrySetResult(true);
        Assert.NotNull(laterReadTask);
        Assert.True(await laterReadTask!.WaitAsync(TimeSpan.FromSeconds(10)));
        await fixture.WaitUntilAsync(() =>
            !SenderSettingsProbe.GetViewNeedsReview(viewModel) &&
            SenderSettingsProbe.GetSnapshotTrustHeld(viewModel) == 0 &&
            viewModel.SelectedMessageDetail.RemoteImages.All(img => !img.IsLoading));

        // Route B: Direct MarkReview via failed mutation while an automatic remote image flight
        // is active still sets fail-closed hold, revokes automatic images, and cancels the flight.
        var secondImageStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondImage = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTokenCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.SetRemoteImageHandler(async (source, token) =>
        {
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var _ = token.Register(() =>
            {
                secondTokenCancelled.TrySetResult(true);
                cancelled.TrySetCanceled(token);
            });
            secondImageStarted.TrySetResult(true);
            await Task.WhenAny(releaseSecondImage.Task, cancelled.Task).WaitAsync(TimeSpan.FromSeconds(10));
            token.ThrowIfCancellationRequested();
            return new RemoteImageLoadResult(RemoteImageLoadOutcome.Failed, null, string.Empty, source.Host, "Cancelled");
        });

        await fixture.SelectRemoteImageMessageAndAwaitImageStartAsync(secondImageStarted);
        fixture.SetSenderKeyReadInterceptor((_, _) => throw new InvalidDataException("Simulated write auth failure."));

        await fixture.OnActorAsync(() =>
        {
            viewModel.SenderPreferenceEmail = "blocked-during-image@example.com";
            viewModel.SelectedSenderPreferenceKind = SenderPreferenceKind.Blocked;
        });

        try
        {
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.SaveSenderPreferenceCommand.ExecuteAsync(null));
            await secondTokenCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await fixture.OnActorAsync(() =>
            {
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(viewModel));
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(viewModel));
                Assert.Equal(-1, SenderSettingsProbe.GetTrustedServiceIntentRevision(viewModel));
                Assert.False(viewModel.IsSelectedSenderRemoteContentTrusted);
            });
        }
        finally
        {
            releaseSecondImage.TrySetResult(true);
        }
    }

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-03:
    // Each of the four MarkReview status callbacks changes read/mutation/service intent, pane or close ownership.
    // Stop subsequent obsolete notifications without reopening trust or reholding a later authenticated read.
    [Theory]
    [MemberData(nameof(End03StatusAndDimensionData))]
    public async Task End03_MarkReviewStatusCallbacksChangeOwnershipAndStopTailWithoutReopeningOrReholdingLaterRead(
        string targetStatusProperty)
    {
        var statusIndex = Array.IndexOf(ReviewStatusProperties, targetStatusProperty);
        Assert.True(statusIndex >= 0);

        // 1. Read ownership change during each of the four MarkReview callbacks -> stops tail,
        // keeps trust held during old turn, and never re-holds the later authenticated read.
        await using (var readFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless))
        {
            var vm = readFixture.ViewModel;
            var pausedSecondRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondReadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            readFixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
            {
                secondReadStarted.TrySetResult(true);
                await pausedSecondRead.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return await inner(ct);
            });

            Task<bool>? laterRead = null;
            var firedAfterCallback = new List<string>();
            var triggered = false;

            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (args.PropertyName is null)
                {
                    return;
                }

                if (triggered)
                {
                    firedAfterCallback.Add(args.PropertyName);
                    return;
                }

                if (args.PropertyName == targetStatusProperty)
                {
                    triggered = true;
                    laterRead = SenderSettingsProbe.ReloadAsync(vm, CancellationToken.None);
                }
            };

            await readFixture.OnActorAsync(() =>
            {
                vm.PropertyChanged += handler;
                SenderSettingsProbe.MarkForReview(vm);
                vm.PropertyChanged -= handler;
            });

            Assert.True(triggered);
            Assert.NotNull(laterRead);
            for (var i = statusIndex + 1; i < ReviewStatusProperties.Length; i++)
            {
                Assert.DoesNotContain(ReviewStatusProperties[i], firedAfterCallback);
            }

            await readFixture.OnActorAsync(() =>
            {
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
            });

            await secondReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            pausedSecondRead.TrySetResult(true);
            Assert.True(await laterRead!.WaitAsync(TimeSpan.FromSeconds(10)));
            await readFixture.OnActorAsync(() =>
            {
                Assert.False(SenderSettingsProbe.GetViewNeedsReview(vm));
                Assert.Equal(0, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
            });
        }

        // 2. Mutation intent change (via ClearRemoteContentSenderTrustUnboundAsync allowDuringViewHold)
        // during each of the four MarkReview callbacks -> stops tail without reopening trust.
        await using (var mutationFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Unbound))
        {
            var vm = mutationFixture.ViewModel;
            var serviceBlock = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            mutationFixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
            {
                await serviceBlock.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return await inner(ct);
            });

            Task? mutationTask = null;
            var firedAfterCallback = new List<string>();
            var triggered = false;
            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (args.PropertyName is null)
                {
                    return;
                }

                if (triggered)
                {
                    firedAfterCallback.Add(args.PropertyName);
                    return;
                }

                if (args.PropertyName == targetStatusProperty)
                {
                    triggered = true;
                    mutationTask = vm.ClearRemoteContentSenderTrustCommand.ExecuteAsync(null);
                }
            };

            vm.PropertyChanged += handler;
            try
            {
                SenderSettingsProbe.MarkForReview(vm);
            }
            finally
            {
                vm.PropertyChanged -= handler;
            }

            Assert.True(triggered);
            Assert.NotNull(mutationTask);
            for (var i = statusIndex + 1; i < ReviewStatusProperties.Length; i++)
            {
                Assert.DoesNotContain(ReviewStatusProperties[i], firedAfterCallback);
            }

            Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
            serviceBlock.TrySetResult(true);
            await mutationTask!.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // 3. Service intent change directly on SenderPreferenceService during each callback -> stops tail.
        await using (var serviceFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless))
        {
            var vm = serviceFixture.ViewModel;
            var blockWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            serviceFixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
            {
                await blockWrite.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return await inner(ct);
            });

            Task? serviceWrite = null;
            var firedAfterCallback = new List<string>();
            var triggered = false;
            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (args.PropertyName is null)
                {
                    return;
                }

                if (triggered)
                {
                    firedAfterCallback.Add(args.PropertyName);
                    return;
                }

                if (args.PropertyName == targetStatusProperty)
                {
                    triggered = true;
                    serviceWrite = serviceFixture.SenderPreferenceService.SavePreferenceAsync(
                        "service-intent@example.com",
                        "Service Intent",
                        SenderPreferenceKind.Safe,
                        "note",
                        CancellationToken.None);
                }
            };

            await serviceFixture.OnActorAsync(() =>
            {
                vm.PropertyChanged += handler;
                SenderSettingsProbe.MarkForReview(vm);
                vm.PropertyChanged -= handler;
            });

            Assert.True(triggered);
            Assert.NotNull(serviceWrite);
            for (var i = statusIndex + 1; i < ReviewStatusProperties.Length; i++)
            {
                Assert.DoesNotContain(ReviewStatusProperties[i], firedAfterCallback);
            }

            await serviceFixture.OnActorAsync(() => Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm)));
            blockWrite.TrySetResult(true);
            await serviceWrite!.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // 4. Pane change during each callback -> stops tail without reopening trust.
        await using (var paneFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless))
        {
            var vm = paneFixture.ViewModel;
            var firedAfterCallback = new List<string>();
            var triggered = false;
            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (args.PropertyName is null)
                {
                    return;
                }

                if (triggered)
                {
                    firedAfterCallback.Add(args.PropertyName);
                    return;
                }

                if (args.PropertyName == targetStatusProperty)
                {
                    triggered = true;
                    vm.SelectedSettingsSection = "notifications";
                }
            };

            await paneFixture.OnActorAsync(() =>
            {
                vm.SelectedSettingsSection = "safety";
                vm.PropertyChanged += handler;
                SenderSettingsProbe.MarkForReview(vm);
                vm.PropertyChanged -= handler;
            });

            Assert.True(triggered);
            for (var i = statusIndex + 1; i < ReviewStatusProperties.Length; i++)
            {
                Assert.DoesNotContain(ReviewStatusProperties[i], firedAfterCallback);
            }

            await paneFixture.OnActorAsync(() =>
            {
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
            });
        }

        // 5. Close ownership during each callback -> stops tail without reopening trust.
        await using (var closeFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless))
        {
            var vm = closeFixture.ViewModel;
            Task? closeOwnershipTask = null;
            var firedAfterCallback = new List<string>();
            var triggered = false;
            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (args.PropertyName is null)
                {
                    return;
                }

                if (triggered)
                {
                    firedAfterCallback.Add(args.PropertyName);
                    return;
                }

                if (args.PropertyName == targetStatusProperty)
                {
                    triggered = true;
                    closeOwnershipTask = SenderSettingsProbe.CloseOwnership(vm);
                }
            };

            await closeFixture.OnActorAsync(() =>
            {
                vm.PropertyChanged += handler;
                SenderSettingsProbe.MarkForReview(vm);
                vm.PropertyChanged -= handler;
            });

            Assert.True(triggered);
            Assert.NotNull(closeOwnershipTask);
            for (var i = statusIndex + 1; i < ReviewStatusProperties.Length; i++)
            {
                Assert.DoesNotContain(ReviewStatusProperties[i], firedAfterCallback);
            }

            await closeOwnershipTask!.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
        }
    }

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-04:
    // Each of the four ClearReview callbacks, including the last, admits a newer read or changes service intent.
    // The original success path cannot continue old aggregate notifications or trust release;
    // no old callback tail is justified by an outer check only after the helper.
    [Theory]
    [MemberData(nameof(End04ClearReviewData))]
    public async Task End04_ClearReviewCallbacksIncludingLastAdmitNewerReadOrServiceIntentAndStopOldSuccessPath(
        string targetStatusProperty,
        bool changeServiceIntentInsteadOfRead)
    {
        await using var fixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless);
        var viewModel = fixture.ViewModel;

        // First put view into review hold via an initial failed read so ClearSenderSettingsViewReview
        // must actually clear the review flag and emit the four ClearReview status callbacks.
        fixture.SetSenderKeyReadInterceptor((_, _) => throw new InvalidDataException("Initial hold read failure."));
        Assert.False(await fixture.InvokeReloadAsync());
        await fixture.OnActorAsync(() => Assert.True(SenderSettingsProbe.GetViewNeedsReview(viewModel)));

        // Restore key for the reloaded read, pausing any follow-up read/write started inside ClearReview.
        var followupStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFollowup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        fixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
        {
            var count = Interlocked.Increment(ref callCount);
            if (count == 1)
            {
                return await inner(ct);
            }

            followupStarted.TrySetResult(true);
            await releaseFollowup.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            return await inner(ct);
        });

        var targetIndex = Array.IndexOf(ReviewStatusProperties, targetStatusProperty);
        Assert.True(targetIndex >= 0);

        var clearPhaseActive = false;
        var triggered = false;
        long read1Owner = 0;
        var beforeRelease = new List<string>();
        Task? followupTask = null;

        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName is null)
            {
                return;
            }

            if (triggered && SenderSettingsProbe.GetProjectionOwner(viewModel) == read1Owner)
            {
                beforeRelease.Add(args.PropertyName);
                return;
            }

            if (args.PropertyName == nameof(MainWindowViewModel.SenderPreferenceStatus) &&
                !clearPhaseActive &&
                !SenderSettingsProbe.GetViewNeedsReview(viewModel))
            {
                // Entering ClearSenderSettingsViewReview (SenderPreferenceStatus is first).
                clearPhaseActive = true;
            }

            if (clearPhaseActive && args.PropertyName == targetStatusProperty && !triggered)
            {
                triggered = true;
                read1Owner = SenderSettingsProbe.GetProjectionOwner(viewModel);
                followupTask = changeServiceIntentInsteadOfRead
                    ? fixture.SenderPreferenceService.SavePreferenceAsync(
                        "clear-review-intent@example.com",
                        "Clear Review",
                        SenderPreferenceKind.Safe,
                        "intent",
                        CancellationToken.None)
                    : SenderSettingsProbe.ReloadAsync(viewModel, CancellationToken.None);
            }
        };

        await fixture.OnActorAsync(() => viewModel.PropertyChanged += handler);
        bool firstReloadResult;
        try
        {
            firstReloadResult = await fixture.InvokeReloadAsync();
        }
        finally
        {
            await fixture.OnActorAsync(() => viewModel.PropertyChanged -= handler);
        }

        Assert.True(triggered);
        Assert.False(firstReloadResult);
        Assert.NotNull(followupTask);

        // No remaining ClearReview status callbacks, and NO aggregate collection/selection/safety/remote
        // notifications may follow after the ClearReview helper returns false.
        for (var i = targetIndex + 1; i < ReviewStatusProperties.Length; i++)
        {
            Assert.DoesNotContain(ReviewStatusProperties[i], beforeRelease);
        }

        Assert.DoesNotContain(nameof(MainWindowViewModel.SenderPreferences), beforeRelease);
        Assert.DoesNotContain(nameof(MainWindowViewModel.SenderNotificationPreferences), beforeRelease);
        Assert.DoesNotContain(nameof(MainWindowViewModel.SelectedSenderPreference), beforeRelease);
        Assert.DoesNotContain(nameof(MainWindowViewModel.SelectedSenderNotificationPreference), beforeRelease);
        foreach (var safetyProp in MailSafetyNotificationProperties)
        {
            Assert.DoesNotContain(safetyProp, beforeRelease);
        }

        foreach (var remoteProp in RemoteMessageContentNotificationProperties)
        {
            Assert.DoesNotContain(remoteProp, beforeRelease);
        }

        await fixture.OnActorAsync(() =>
        {
            Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(viewModel));
            Assert.Equal(-1, SenderSettingsProbe.GetTrustedServiceIntentRevision(viewModel));
            if (changeServiceIntentInsteadOfRead)
            {
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(viewModel));
            }
            else
            {
                Assert.True(SenderSettingsProbe.GetReadRevision(viewModel) > read1Owner);
            }
        });

        await followupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseFollowup.TrySetResult(true);
        await followupTask!.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-05:
    // A service mutation starts or commits during failed/successful publication callbacks.
    // Original pending count and service intent/committed snapshot checks continue to hold
    // automatic trust and current projection; no atomic cross-thread effect claim.
    [Fact]
    public async Task End05_ServiceMutationStartsOrCommitsDuringFailedAndSuccessfulCallbacksHoldTrust()
    {
        // Part 1: Service mutation starts during failed-read publication callbacks -> stops old tail
        // and keeps automatic trust held.
        await using (var failedFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless,
            seedTrustedRemoteSender: "brief@example.com"))
        {
            var vm = failedFixture.ViewModel;
            var writePaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var writeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callCount = 0;

            failedFixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    throw new InvalidDataException("Failed read before mutation start.");
                }

                writeEntered.TrySetResult(true);
                await writePaused.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return await inner(ct);
            });

            Task? startedMutation = null;
            var triggered = false;
            long read1Owner = 0;
            var observedAfter = new List<string>();
            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (args.PropertyName is null)
                {
                    return;
                }

                if (triggered && SenderSettingsProbe.GetProjectionOwner(vm) == read1Owner)
                {
                    observedAfter.Add(args.PropertyName);
                    return;
                }

                if (args.PropertyName == nameof(MainWindowViewModel.SenderPreferenceEmail))
                {
                    triggered = true;
                    read1Owner = SenderSettingsProbe.GetProjectionOwner(vm);
                    startedMutation = failedFixture.SenderPreferenceService.SavePreferenceAsync(
                        "mid-fail@example.com",
                        "Mid Fail",
                        SenderPreferenceKind.Blocked,
                        "note",
                        CancellationToken.None);
                }
            };

            await failedFixture.OnActorAsync(() => vm.PropertyChanged += handler);
            bool loaded;
            try
            {
                loaded = await failedFixture.InvokeReloadAsync();
            }
            finally
            {
                await failedFixture.OnActorAsync(() => vm.PropertyChanged -= handler);
            }

            Assert.False(loaded);
            Assert.True(triggered);
            Assert.NotNull(startedMutation);
            await writeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.DoesNotContain(nameof(MainWindowViewModel.VacationReplyEnd), observedAfter);
            await failedFixture.OnActorAsync(() =>
            {
                Assert.True(failedFixture.SenderPreferenceService.PendingMutationCount > 0);
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                Assert.False(SenderSettingsProbe.IsRemoteSenderTrustedForAutomaticImages(vm, "brief@example.com"));
                Assert.Contains("fresh authenticated sender-settings view", vm.RemoteContentTrustedSenderSettingsStatus, StringComparison.OrdinalIgnoreCase);
            });

            writePaused.TrySetResult(true);
            await startedMutation!.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // Part 2: Service mutation starts during successful projection (before trust release) ->
        // OwnsBase fails immediately, trust is never reopened, and view is held.
        await using (var successStartFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: false,
            actorMode: ActorMode.Headless,
            seedTrustedRemoteSender: "brief@example.com"))
        {
            var vm = successStartFixture.ViewModel;
            var writePaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var writeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var readCount = 0;

            successStartFixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
            {
                if (Interlocked.Increment(ref readCount) == 1)
                {
                    return await inner(ct);
                }

                writeEntered.TrySetResult(true);
                await writePaused.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return await inner(ct);
            });

            Task? startedMutation = null;
            var triggered = false;
            long read1Owner = 0;
            var observedAfter = new List<string>();
            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (args.PropertyName is null)
                {
                    return;
                }

                if (triggered && SenderSettingsProbe.GetProjectionOwner(vm) == read1Owner)
                {
                    observedAfter.Add(args.PropertyName);
                    return;
                }

                if (args.PropertyName == nameof(MainWindowViewModel.SenderPreferences))
                {
                    triggered = true;
                    read1Owner = SenderSettingsProbe.GetProjectionOwner(vm);
                    startedMutation = successStartFixture.SenderPreferenceService.SavePreferenceAsync(
                        "mid-success@example.com",
                        "Mid Success",
                        SenderPreferenceKind.Safe,
                        "note",
                        CancellationToken.None);
                }
            };

            await successStartFixture.OnActorAsync(() => vm.PropertyChanged += handler);
            bool loaded;
            try
            {
                loaded = await successStartFixture.InvokeReloadAsync();
            }
            finally
            {
                await successStartFixture.OnActorAsync(() => vm.PropertyChanged -= handler);
            }

            Assert.False(loaded);
            Assert.True(triggered);
            Assert.NotNull(startedMutation);
            await writeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.DoesNotContain(nameof(MainWindowViewModel.RemoteContentTrustedSenderSettingsStatus), observedAfter);
            await successStartFixture.OnActorAsync(() =>
            {
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
                Assert.False(SenderSettingsProbe.IsRemoteSenderTrustedForAutomaticImages(vm, "brief@example.com"));
            });

            writePaused.TrySetResult(true);
            await startedMutation!.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // Part 3: Service mutation starts AND commits during the post-trust-release final status
        // callback -> IsRemoteSenderTrustedForAutomaticImages immediately fails closed on intent/committed
        // mismatch, and ReloadSenderPreferencesCoreAsync re-holds trust and returns false.
        await using (var commitDuringFinalFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: false,
            actorMode: ActorMode.Headless,
            seedTrustedRemoteSender: "brief@example.com"))
        {
            var vm = commitDuringFinalFixture.ViewModel;
            var triggered = false;
            var trustAllowedInsideCallbackAfterCommit = true;
            var serviceCallCount = 0;
            Task? committedWrite = null;

            commitDuringFinalFixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
            {
                _ = Interlocked.Increment(ref serviceCallCount);
                return await inner(ct);
            });

            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (!triggered &&
                    args.PropertyName == nameof(MainWindowViewModel.RemoteContentTrustedSenderSettingsStatus) &&
                    SenderSettingsProbe.GetSnapshotTrustHeld(vm) == 0)
                {
                    triggered = true;
                    // Run and synchronously await commit on a background worker while inside callback
                    // so both MutationIntentRevision and CommittedRevision advance and PendingMutationCount returns to 0.
                    committedWrite = Task.Run(() => commitDuringFinalFixture.SenderPreferenceService.SavePreferenceAsync(
                        "committed-during-final@example.com",
                        "Committed",
                        SenderPreferenceKind.Safe,
                        "note",
                        CancellationToken.None));
                    committedWrite.GetAwaiter().GetResult();
                    trustAllowedInsideCallbackAfterCommit =
                        SenderSettingsProbe.IsRemoteSenderTrustedForAutomaticImages(vm, "brief@example.com");
                }
            };

            await commitDuringFinalFixture.OnActorAsync(() => vm.PropertyChanged += handler);
            bool loaded;
            try
            {
                loaded = await commitDuringFinalFixture.InvokeReloadAsync();
            }
            finally
            {
                await commitDuringFinalFixture.OnActorAsync(() => vm.PropertyChanged -= handler);
            }

            Assert.True(triggered);
            Assert.False(trustAllowedInsideCallbackAfterCommit);
            Assert.False(loaded);
            await commitDuringFinalFixture.OnActorAsync(() =>
            {
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
                Assert.False(SenderSettingsProbe.IsRemoteSenderTrustedForAutomaticImages(vm, "brief@example.com"));
            });
        }

        // Part 4: ReadSnapshotAsync observes MutationWasPending == true -> OwnsSenderSettingsRead refuses.
        await using (var pendingAtReadFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless,
            seedTrustedRemoteSender: "brief@example.com"))
        {
            var vm = pendingAtReadFixture.ViewModel;
            var readInsideSecret = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var interceptFirst = true;

            pendingAtReadFixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
            {
                if (interceptFirst)
                {
                    interceptFirst = false;
                    readInsideSecret.TrySetResult(true);
                    await releaseRead.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                }

                return await inner(ct);
            });

            var readTask = pendingAtReadFixture.InvokeReloadAsync();
            await readInsideSecret.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var pendingWrite = pendingAtReadFixture.SenderPreferenceService.SavePreferenceAsync(
                "pending-before-read@example.com",
                "Pending",
                SenderPreferenceKind.Safe,
                "note",
                CancellationToken.None);
            await pendingAtReadFixture.WaitUntilAsync(() =>
                pendingAtReadFixture.SenderPreferenceService.PendingMutationCount > 0);

            releaseRead.TrySetResult(true);
            var readResult = await readTask.WaitAsync(TimeSpan.FromSeconds(10));
            await pendingWrite.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(readResult);
            await pendingAtReadFixture.OnActorAsync(() =>
            {
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
            });
        }
    }

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-06:
    // Every notification or revocation callback throws. Preserve MarkReview fail-closed swallow policy
    // and ClearReview first exception identity/EDI; do not continue obsolete tails or turn failure
    // into confirmed loaded=true.
    [Fact]
    public async Task End06_MarkReviewSwallowClearReviewEdiAuditAndRevocationThrows()
    {
        // Part 1: Direct MarkSenderSettingsViewForReview swallows exceptions on all 4 status callbacks
        // while preserving fail-closed hold and trust revocation.
        await using (var markFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless))
        {
            var vm = markFixture.ViewModel;
            var thrownStatuses = new List<string>();
            PropertyChangedEventHandler throwOnAllStatuses = (_, args) =>
            {
                if (args.PropertyName is not null && Array.IndexOf(ReviewStatusProperties, args.PropertyName) >= 0)
                {
                    thrownStatuses.Add(args.PropertyName);
                    throw new InvalidOperationException($"MarkReview fault on {args.PropertyName}");
                }
            };

            await markFixture.OnActorAsync(() =>
            {
                vm.PropertyChanged += throwOnAllStatuses;
                try
                {
                    var recorded = Record.Exception(() => SenderSettingsProbe.MarkForReview(vm));
                    Assert.Null(recorded);
                    Assert.Equal(ReviewStatusProperties, thrownStatuses);
                    Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
                    Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                    Assert.Equal(-1, SenderSettingsProbe.GetTrustedServiceIntentRevision(vm));
                }
                finally
                {
                    vm.PropertyChanged -= throwOnAllStatuses;
                }
            });
        }

        // Part 2: Direct ClearSenderSettingsViewReview preserves the EXACT first exception identity & stack (EDI)
        // even when a subsequent ClearReview status callback AND MarkReview's recovery callbacks also throw.
        await using (var clearFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless))
        {
            var vm = clearFixture.ViewModel;
            Exception CreateOriginalFailureWithStack()
            {
                try
                {
                    throw new InvalidOperationException("Exact first ClearReview failure");
                }
                catch (InvalidOperationException ex)
                {
                    return ex;
                }
            }

            var firstException = CreateOriginalFailureWithStack();
            var secondException = new ArgumentException("Secondary ClearReview failure");
            var recoveryException = new InvalidDataException("MarkReview recovery failure");

            PropertyChangedEventHandler throwOnClearAndRecovery = (_, args) =>
            {
                var inRecovery = SenderSettingsProbe.GetViewNeedsReview(vm);
                if (!inRecovery && args.PropertyName == nameof(MainWindowViewModel.SenderPreferenceStatus))
                {
                    ExceptionDispatchInfo.Capture(firstException).Throw();
                }

                if (!inRecovery && args.PropertyName == nameof(MainWindowViewModel.SenderNotificationStatus))
                {
                    throw secondException;
                }

                if (inRecovery && args.PropertyName is not null &&
                    Array.IndexOf(ReviewStatusProperties, args.PropertyName) >= 0)
                {
                    throw recoveryException;
                }
            };

            await clearFixture.OnActorAsync(() =>
            {
                SenderSettingsProbe.MarkForReview(vm);
                var readOwner = SenderSettingsProbe.GetReadRevision(vm);
                vm.PropertyChanged += throwOnClearAndRecovery;
                try
                {
                    var caught = Assert.Throws<InvalidOperationException>(() =>
                        SenderSettingsProbe.ClearReview(vm, readOwner));
                    Assert.Same(firstException, caught);
                    Assert.Contains(nameof(CreateOriginalFailureWithStack), caught.StackTrace);
                    Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
                    Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                }
                finally
                {
                    vm.PropertyChanged -= throwOnClearAndRecovery;
                }
            });
        }

        // Part 3 (audit): Failed-read audit insertion throw also returns false and preserves hold.
        await using (var auditThrowFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless))
        {
            var vm = auditThrowFixture.ViewModel;
            auditThrowFixture.SetSenderKeyReadInterceptor((_, _) => throw new InvalidDataException("Failed read for audit throw."));
            var auditThrew = false;
            NotifyCollectionChangedEventHandler auditThrowHandler = (_, args) =>
            {
                if (!auditThrew && args.Action == NotifyCollectionChangedAction.Add)
                {
                    auditThrew = true;
                    throw new InvalidOperationException("Simulated AuditLog callback throw.");
                }
            };

            await auditThrowFixture.OnActorAsync(() => ((INotifyCollectionChanged)vm.AuditLog).CollectionChanged += auditThrowHandler);
            bool loaded;
            try
            {
                loaded = await auditThrowFixture.InvokeReloadAsync();
            }
            finally
            {
                await auditThrowFixture.OnActorAsync(() => ((INotifyCollectionChanged)vm.AuditLog).CollectionChanged -= auditThrowHandler);
            }

            Assert.True(auditThrew);
            Assert.False(loaded);
            await AssertFailClosedHoldAsync(auditThrowFixture);
        }

        // Part 5: Revocation CancellationToken callback throwing does not break fail-closed hold or confirm loaded=true.
        {
            var revokeThrowFixture = await SenderSettingsCallbackFixture.CreateAsync(
                seedDefaultPreferences: false,
                actorMode: ActorMode.Headless,
                seedTrustedRemoteSender: "brief@example.com");
            var releaseImage = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? automaticRetirementTask = null;
            try
            {
                var vm = revokeThrowFixture.ViewModel;
                var imageStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var revokeCallbackThrew = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                revokeThrowFixture.SetRemoteImageHandler(async (source, token) =>
                {
                    var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var _ = token.Register(() =>
                    {
                        revokeCallbackThrew.TrySetResult(true);
                        cancelled.TrySetCanceled(token);
                        throw new InvalidOperationException("Simulated revocation callback failure.");
                    });
                    imageStarted.TrySetResult(true);
                    await Task.WhenAny(releaseImage.Task, cancelled.Task).WaitAsync(TimeSpan.FromSeconds(10));
                    token.ThrowIfCancellationRequested();
                    return new RemoteImageLoadResult(RemoteImageLoadOutcome.Failed, null, string.Empty, source.Host, "Cancelled");
                });

                await revokeThrowFixture.SelectRemoteImageMessageAndAwaitImageStartAsync(imageStarted);
                automaticRetirementTask = SenderSettingsProbe.GetAutomaticRemoteImageRetirementTask(vm);
                revokeThrowFixture.SetSenderKeyReadInterceptor((_, _) => throw new InvalidDataException("Fail read during revocation."));

                var loaded = await revokeThrowFixture.InvokeReloadAsync();
                Assert.False(loaded);
                await revokeCallbackThrew.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var retirementFault = await Assert.ThrowsAsync<AggregateException>(
                    () => automaticRetirementTask.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Contains("Simulated revocation callback failure.", retirementFault.ToString());
                await AssertFailClosedHoldAsync(revokeThrowFixture);
            }
            finally
            {
                releaseImage.TrySetResult(true);
                if (automaticRetirementTask is not null)
                {
                    try { await automaticRetirementTask.WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch { }
                }

                await revokeThrowFixture.DisposeAsync();
            }
        }
    }

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-06 (Part 3):
    // Every failed-read notification callback throws (pre-read remote, 15 failed-read fields,
    // safety, and failed-read remote) -> never returns true, stops obsolete tail, keeps fail-closed hold.
    [Theory]
    [MemberData(nameof(End06FailedReadThrowData))]
    public async Task End06_FailedReadNotificationCallbackThrowNeverConfirmsLoaded(
        string throwProperty,
        bool requirePrivateHeld)
    {
        await using var failThrowFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless);
        var vm = failThrowFixture.ViewModel;
        failThrowFixture.SetSenderKeyReadInterceptor((_, _) => throw new InvalidDataException("Failed read for throw test."));

        var threw = false;
        long read1Owner = 0;
        var postThrowNotifications = new List<string>();
        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName is null)
            {
                return;
            }

            if (threw && SenderSettingsProbe.GetProjectionOwner(vm) == read1Owner)
            {
                postThrowNotifications.Add(args.PropertyName);
                return;
            }

            if (!threw &&
                args.PropertyName == throwProperty &&
                (!requirePrivateHeld || SenderSettingsProbe.GetPrivateStorageHeld(vm)))
            {
                threw = true;
                read1Owner = SenderSettingsProbe.GetProjectionOwner(vm);
                throw new InvalidOperationException($"Simulated throw on {throwProperty}");
            }
        };

        var loaded = await ReloadWithPropertyChangedHandlerAsync(failThrowFixture, handler);

        Assert.True(threw);
        Assert.False(loaded);
        await AssertFailClosedHoldAsync(
            failThrowFixture,
            assertViewNeedsReview: requirePrivateHeld,
            extraAssertions: heldVm =>
            {
                Assert.Equal(-1, SenderSettingsProbe.GetTrustedServiceIntentRevision(heldVm));
                Assert.DoesNotContain(nameof(MainWindowViewModel.BlockedSenderCleanupPreview), postThrowNotifications);
            });
    }

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-06 (Part 4):
    // Every successful-read notification phase (ProjectSenderSetting status, ClearReview 4 statuses,
    // collections/selections/fields, RefreshSelectedSenderTrustStatus, NotifyMailSafetyChanged,
    // TryNotifyRemoteMessageContentChanged, and all 4 final status callbacks) throws -> never confirms loaded=true.
    [Theory]
    [MemberData(nameof(End06SuccessReadThrowData))]
    public async Task End06_SuccessReadNotificationCallbackThrowNeverConfirmsLoaded(
        string phase,
        string throwProperty)
    {
        var (_, _, phasePredicate) = Assert.Single(
            End06SuccessReadThrowCases,
            entry => entry.Phase == phase && entry.Property == throwProperty);

        await using var successThrowFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: false,
            actorMode: ActorMode.Headless);
        var vm = successThrowFixture.ViewModel;

        // Seed distinct preferences on disk (including selected message sender maya@example.com)
        // while VM starts empty so every field & RefreshSelectedSenderTrustStatus setter notifies.
        await successThrowFixture.SeedStandardPreferencesAsync();
        await successThrowFixture.SenderPreferenceService.SavePreferenceAsync(
            "maya@example.com",
            "Maya",
            SenderPreferenceKind.Safe,
            "Selected message sender",
            CancellationToken.None);
        await successThrowFixture.OnActorAsync(() => SenderSettingsProbe.MarkForReview(vm));

        var threw = false;
        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (!threw && args.PropertyName == throwProperty && phasePredicate(vm))
            {
                threw = true;
                throw new InvalidOperationException($"Simulated success-path throw on {throwProperty}");
            }
        };

        var loaded = await ReloadWithPropertyChangedHandlerAsync(successThrowFixture, handler);

        Assert.True(threw);
        Assert.False(loaded);
        await AssertFailClosedHoldAsync(successThrowFixture);
    }

    private static async Task<bool> ReloadWithPropertyChangedHandlerAsync(
        SenderSettingsCallbackFixture fixture,
        PropertyChangedEventHandler handler)
    {
        var vm = fixture.ViewModel;
        await fixture.OnActorAsync(() => vm.PropertyChanged += handler);
        try
        {
            return await fixture.InvokeReloadAsync();
        }
        finally
        {
            await fixture.OnActorAsync(() => vm.PropertyChanged -= handler);
        }
    }

    private static Task AssertFailClosedHoldAsync(
        SenderSettingsCallbackFixture fixture,
        bool assertViewNeedsReview = true,
        Action<MainWindowViewModel>? extraAssertions = null) =>
        fixture.OnActorAsync(() =>
        {
            var vm = fixture.ViewModel;
            if (assertViewNeedsReview)
            {
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
            }

            Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
            extraAssertions?.Invoke(vm);
        });

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-07:
    // Headless/current actor refusal and owner close during publication stop old callbacks while
    // the original read, operation registration, publication gate and close join retain admitted physical work.
    [Fact]
    public async Task End07_HeadlessActorRefusalAndOwnerCloseDuringPublicationStopCallbacksAndJoinPhysicalWork()
    {
        // Part 1: Headless binding without mcpPresentationHost refuses admission cleanly.
        await using (var unboundHostFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.HeadlessMissingMcpHost))
        {
            var vm = unboundHostFixture.ViewModel;
            var readCalls = 0;
            unboundHostFixture.SetSenderKeyReadInterceptor((inner, ct) =>
            {
                Interlocked.Increment(ref readCalls);
                return inner(ct);
            });

            Assert.False(await unboundHostFixture.InvokeReloadAsync());
            await unboundHostFixture.ExecuteCommandOnActorAsync(() => vm.SaveSenderPreferenceCommand.ExecuteAsync(null));
            await unboundHostFixture.OnActorAsync(() =>
            {
                Assert.Equal("Sender settings need a bound headless actor host", vm.StatusText);
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
            });
            Assert.Equal(0, readCalls);
        }

        // Part 2: Bound headless refuses requiresLiveView mutations and off-actor calls refuse cleanly.
        await using (var refusalFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless))
        {
            var vm = refusalFixture.ViewModel;
            var writeAttempts = 0;
            refusalFixture.SetSenderKeyReadInterceptor((inner, ct) =>
            {
                Interlocked.Increment(ref writeAttempts);
                return inner(ct);
            });

            await refusalFixture.ExecuteCommandOnActorAsync(() => vm.SaveSenderNotificationPreferenceCommand.ExecuteAsync(null));
            await refusalFixture.OnActorAsync(() =>
                Assert.Equal("This sender action requires the live Tapal view", vm.StatusText));

            // Off-actor calls refuse without touching state or calling service.
            await Task.Run(async () =>
            {
                await vm.SaveSenderPreferenceCommand.ExecuteAsync(null);
                Assert.False(SenderSettingsProbe.ClearReview(vm, SenderSettingsProbe.GetReadRevision(vm)));
                SenderSettingsProbe.MarkForReview(vm);
            });
            Assert.Equal(0, writeAttempts);
        }

        // Part 3a: Owner close during paused physical ReadSnapshotAsync retains admitted physical read
        // until it finishes and prevents any publication callbacks afterward (Headless + LiveUi).
        foreach (var mode in new[] { ActorMode.Headless, ActorMode.LiveUi })
        {
            await using var physicalCloseFixture = await SenderSettingsCallbackFixture.CreateAsync(
                seedDefaultPreferences: true,
                actorMode: mode);
            var vm = physicalCloseFixture.ViewModel;

            var readEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var readCount = 0;
            physicalCloseFixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
            {
                Interlocked.Increment(ref readCount);
                readEntered.TrySetResult(true);
                await releaseRead.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return await inner(ct);
            });

            var postCloseCallbacks = new ConcurrentQueue<string>();
            PropertyChangedEventHandler recorder = (_, args) =>
            {
                if (args.PropertyName is not null)
                {
                    postCloseCallbacks.Enqueue(args.PropertyName);
                }
            };

            await physicalCloseFixture.OnActorAsync(() => vm.PropertyChanged += recorder);
            var reloadTask = physicalCloseFixture.InvokeReloadAsync();
            await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var disposeTask = mode == ActorMode.LiveUi
                ? TestLiveUiDispatcher.InvokeAsync(async () => await vm.DisposeAsync())
                : physicalCloseFixture.OnActorAsync<Task>(() => vm.DisposeAsync().AsTask()).Unwrap();

            await Task.Delay(50);
            Assert.False(disposeTask.IsCompleted);

            releaseRead.TrySetResult(true);
            Assert.False(await reloadTask.WaitAsync(TimeSpan.FromSeconds(10)));
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(10));
            vm.PropertyChanged -= recorder;
            physicalCloseFixture.MarkDisposed();

            Assert.DoesNotContain(nameof(MainWindowViewModel.SenderPreferences), postCloseCallbacks);
            Assert.DoesNotContain(nameof(MainWindowViewModel.MailSafetyOverview), postCloseCallbacks);
            var readsBeforePostClose = Volatile.Read(ref readCount);
            Assert.False(await SenderSettingsProbe.ReloadAsync(vm, CancellationToken.None));
            Assert.Equal(readsBeforePostClose, Volatile.Read(ref readCount));
        }

        // Part 3b: Owner close during publication callback holding senderSettingsPublicationGate stops
        // remaining old callbacks without waiting for a competing reload, while operation registration,
        // publication gate and close join retain admitted work and prevent queued reloads from executing.
        foreach (var mode in new[] { ActorMode.Headless, ActorMode.LiveUi })
        {
            await using var callbackCloseFixture = await SenderSettingsCallbackFixture.CreateAsync(
                seedDefaultPreferences: false,
                actorMode: mode);
            await callbackCloseFixture.SeedStandardPreferencesAsync();
            var vm = callbackCloseFixture.ViewModel;

            Task<bool>? queuedReloadTask = null;
            Task? closeOwnershipTask = null;
            var closeJoinWasIncompleteInsideCallback = false;
            var callbacksAfterClose = new List<string>();
            var closeTriggered = false;
            var read1Owner = 0L;

            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (args.PropertyName is null)
                {
                    return;
                }

                if (closeTriggered && SenderSettingsProbe.GetProjectionOwner(vm) == read1Owner)
                {
                    callbacksAfterClose.Add(args.PropertyName);
                    return;
                }

                if (!closeTriggered && args.PropertyName == nameof(MainWindowViewModel.SenderPreferenceEmail))
                {
                    closeTriggered = true;
                    read1Owner = SenderSettingsProbe.GetProjectionOwner(vm);
                    // Register a second reload waiting on senderSettingsPublicationGate, then close ownership
                    // synchronously while Read 1 still owns the actor turn and publication gate.
                    queuedReloadTask = SenderSettingsProbe.ReloadAsync(vm, CancellationToken.None);
                    closeOwnershipTask = SenderSettingsProbe.CloseOwnership(vm);
                    closeJoinWasIncompleteInsideCallback = !closeOwnershipTask.IsCompleted;
                }
            };

            await callbackCloseFixture.OnActorAsync(() => vm.PropertyChanged += handler);
            bool read1Result;
            try
            {
                read1Result = await callbackCloseFixture.InvokeReloadAsync();
            }
            finally
            {
                await callbackCloseFixture.OnActorAsync(() => vm.PropertyChanged -= handler);
            }

            Assert.True(closeTriggered);
            Assert.True(closeJoinWasIncompleteInsideCallback);
            Assert.False(read1Result);
            Assert.NotNull(queuedReloadTask);
            Assert.NotNull(closeOwnershipTask);

            Assert.DoesNotContain(nameof(MainWindowViewModel.VacationReplyEnd), callbacksAfterClose);
            Assert.DoesNotContain(nameof(MainWindowViewModel.MailSafetyOverview), callbacksAfterClose);

            Assert.False(await queuedReloadTask!.WaitAsync(TimeSpan.FromSeconds(10)));
            await closeOwnershipTask!.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-08:
    // Failed-read audit collection insertion or trimming reenters.
    // Reuse the original owned audit primitive so no stale insertion/trimming tail is fabricated;
    // durable sender write outcome audit policies remain separate.
    [Fact]
    public async Task End08_FailedReadAuditReentryOnInsertOrTrimStopsStaleTailWithSeparateWriteAudit()
    {
        // Part 1: Reentry on INSERTION stops trimming loop (Count remains 101, no RemoveAt tail).
        await using (var insertFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless))
        {
            var vm = insertFixture.ViewModel;
            await insertFixture.OnActorAsync(() =>
            {
                while (vm.AuditLog.Count < 100)
                {
                    vm.AuditLog.Add(new AuditLogEntryViewModel(
                        DateTimeOffset.UtcNow, "Seed", "Seed audit", vm.AuditLog.Count.ToString()));
                }

                Assert.Equal(100, vm.AuditLog.Count);
            });

            var secondEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSecond = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callCount = 0;
            insertFixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    throw new InvalidDataException("Fail read #1 for insert reentry.");
                }

                secondEntered.TrySetResult(true);
                await releaseSecond.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return await inner(ct);
            });

            Task<bool>? followup = null;
            var actionsAfterInsert = new List<NotifyCollectionChangedAction>();
            var triggered = false;
            long read1Owner = 0;
            NotifyCollectionChangedEventHandler auditHandler = (_, args) =>
            {
                if (triggered && SenderSettingsProbe.GetProjectionOwner(vm) == read1Owner)
                {
                    actionsAfterInsert.Add(args.Action);
                    return;
                }

                if (!triggered &&
                    args.Action == NotifyCollectionChangedAction.Add &&
                    args.NewItems is { Count: > 0 } &&
                    args.NewItems[0] is AuditLogEntryViewModel entry &&
                    entry.Action == "Sender preferences held")
                {
                    triggered = true;
                    read1Owner = SenderSettingsProbe.GetProjectionOwner(vm);
                    followup = SenderSettingsProbe.ReloadAsync(vm, CancellationToken.None);
                }
            };

            await insertFixture.OnActorAsync(() => ((INotifyCollectionChanged)vm.AuditLog).CollectionChanged += auditHandler);
            bool firstLoaded;
            try
            {
                firstLoaded = await insertFixture.InvokeReloadAsync();
            }
            finally
            {
                await insertFixture.OnActorAsync(() => ((INotifyCollectionChanged)vm.AuditLog).CollectionChanged -= auditHandler);
            }

            Assert.True(triggered);
            Assert.False(firstLoaded);
            await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.DoesNotContain(NotifyCollectionChangedAction.Remove, actionsAfterInsert);
            await insertFixture.OnActorAsync(() => Assert.Equal(101, vm.AuditLog.Count));

            releaseSecond.TrySetResult(true);
            Assert.True(await followup!.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        // Part 2: Reentry on TRIMMING (Count=101 -> insert makes 102 -> 1st RemoveAt makes 101)
        // stops remaining trimming loop so 2nd RemoveAt never runs.
        await using (var trimFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless))
        {
            var vm = trimFixture.ViewModel;
            await trimFixture.OnActorAsync(() =>
            {
                while (vm.AuditLog.Count < 101)
                {
                    vm.AuditLog.Add(new AuditLogEntryViewModel(
                        DateTimeOffset.UtcNow, "Seed", "Seed trim audit", vm.AuditLog.Count.ToString()));
                }

                Assert.Equal(101, vm.AuditLog.Count);
            });

            var secondEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSecond = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callCount = 0;
            trimFixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    throw new InvalidDataException("Fail read #1 for trim reentry.");
                }

                secondEntered.TrySetResult(true);
                await releaseSecond.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return await inner(ct);
            });

            Task<bool>? followup = null;
            var removeCount = 0;
            var triggered = false;
            long read1Owner = 0;
            NotifyCollectionChangedEventHandler auditHandler = (_, args) =>
            {
                if (args.Action == NotifyCollectionChangedAction.Remove &&
                    (!triggered || SenderSettingsProbe.GetProjectionOwner(vm) == read1Owner))
                {
                    removeCount++;
                    if (!triggered)
                    {
                        triggered = true;
                        read1Owner = SenderSettingsProbe.GetProjectionOwner(vm);
                        followup = SenderSettingsProbe.ReloadAsync(vm, CancellationToken.None);
                    }
                }
            };

            await trimFixture.OnActorAsync(() => ((INotifyCollectionChanged)vm.AuditLog).CollectionChanged += auditHandler);
            bool firstLoaded;
            try
            {
                firstLoaded = await trimFixture.InvokeReloadAsync();
            }
            finally
            {
                await trimFixture.OnActorAsync(() => ((INotifyCollectionChanged)vm.AuditLog).CollectionChanged -= auditHandler);
            }

            Assert.True(triggered);
            Assert.False(firstLoaded);
            await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, removeCount);
            await trimFixture.OnActorAsync(() => Assert.Equal(101, vm.AuditLog.Count));

            releaseSecond.TrySetResult(true);
            Assert.True(await followup!.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        // Part 3: Durable sender write outcome audit policies remain separate from failed-read AuditLog gating.
        await using (var writeAuditFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless))
        {
            var vm = writeAuditFixture.ViewModel;
            var keyReads = 0;
            writeAuditFixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
            {
                var current = Interlocked.Increment(ref keyReads);
                // Calls 1 & 2 are SavePreferenceAsync (LoadCore + WriteEncrypted); call 3 is follow-up Reload.
                if (current == 3)
                {
                    throw new InvalidDataException("Follow-up reload failed after durable write ACK.");
                }

                return await inner(ct);
            });

            await writeAuditFixture.OnActorAsync(() =>
            {
                vm.SenderPreferenceEmail = "durable-audit@example.com";
                vm.SelectedSenderPreferenceKind = SenderPreferenceKind.Safe;
                vm.SenderPreferenceNote = "Separate write audit";
            });

            await writeAuditFixture.ExecuteCommandOnActorAsync(() => vm.SaveSenderPreferenceCommand.ExecuteAsync(null));

            await writeAuditFixture.OnActorAsync(() =>
            {
                Assert.Contains(vm.AuditLog, entry => entry.Action == "Safe sender saved");
                Assert.Contains(vm.AuditLog, entry => entry.Action == "Sender preferences held");
            });

            // Clear hold via valid reload first, then fail the write itself.
            writeAuditFixture.SetSenderKeyReadInterceptor((inner, ct) => inner(ct));
            Assert.True(await writeAuditFixture.InvokeReloadAsync());

            writeAuditFixture.SetSenderKeyReadInterceptor((_, _) => throw new IOException("Write storage failed."));
            await writeAuditFixture.OnActorAsync(() =>
            {
                vm.SenderPreferenceEmail = "failed-write-audit@example.com";
            });
            await writeAuditFixture.ExecuteCommandOnActorAsync(() => vm.SaveSenderPreferenceCommand.ExecuteAsync(null));
            await writeAuditFixture.OnActorAsync(() =>
                Assert.Contains(vm.AuditLog, entry => entry.Action == "Sender preference outcome needs review"));
        }
    }

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-09:
    // Normal authenticated projection and original four final status callbacks remain in order and genuinely
    // confirm the same snapshot; the completed finite final-projection-confirmation child remains intact.
    // Additional Sender2 normal central-status and recovery coverage across default/live/headless routes.
    [Fact]
    public async Task End09_NormalProjectionFinalCallbacksAndSender2CentralStatusAndRecoveryRoutes()
    {
        // Part 1: Ordered 4 final status callbacks + plain collection auto-properties + final-confirmation fault/supersede.
        await using (var finalFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: false,
            actorMode: ActorMode.Headless))
        {
            var vm = finalFixture.ViewModel;
            await finalFixture.SeedStandardPreferencesAsync();

            var observedEvents = new List<(string Name, long ProjectionOwner, int TrustHeld)>();
            var changingSeenForCollections = new List<string>();
            PropertyChangingEventHandler changingHandler = (_, args) =>
            {
                if (args.PropertyName is nameof(MainWindowViewModel.SenderPreferences) or
                    nameof(MainWindowViewModel.SenderNotificationPreferences))
                {
                    changingSeenForCollections.Add(args.PropertyName);
                }
            };
            PropertyChangedEventHandler changedHandler = (_, args) =>
            {
                if (args.PropertyName is not null)
                {
                    observedEvents.Add((
                        args.PropertyName,
                        SenderSettingsProbe.GetProjectionOwner(vm),
                        SenderSettingsProbe.GetSnapshotTrustHeld(vm)));
                }
            };

            await finalFixture.OnActorAsync(() =>
            {
                vm.PropertyChanging += changingHandler;
                vm.PropertyChanged += changedHandler;
            });

            bool loaded;
            try
            {
                loaded = await finalFixture.InvokeReloadAsync();
            }
            finally
            {
                await finalFixture.OnActorAsync(() =>
                {
                    vm.PropertyChanging -= changingHandler;
                    vm.PropertyChanged -= changedHandler;
                });
            }

            Assert.True(loaded);
            Assert.Empty(changingSeenForCollections);
            // The last 4 PropertyChanged notifications must be the exact 4 final status properties in order,
            // with senderSettingsProjectionOwner already cleared to 0 and trust reopened (0).
            Assert.True(observedEvents.Count >= 4);
            var tail4 = observedEvents.Skip(observedEvents.Count - 4).ToArray();
            Assert.Equal(ReviewStatusProperties, tail4.Select(item => item.Name).ToArray());
            Assert.All(tail4, item =>
            {
                Assert.Equal(0, item.ProjectionOwner);
                Assert.Equal(0, item.TrustHeld);
            });

            // Faulting in the LAST final status callback keeps loaded=false and marks review.
            var faultLast = false;
            PropertyChangedEventHandler faultLastHandler = (_, args) =>
            {
                if (!faultLast && args.PropertyName == nameof(MainWindowViewModel.VacationReplyStatus) &&
                    SenderSettingsProbe.GetProjectionOwner(vm) == 0)
                {
                    faultLast = true;
                    throw new InvalidOperationException("Last final status fault.");
                }
            };
            await finalFixture.OnActorAsync(() => vm.PropertyChanged += faultLastHandler);
            bool faultResult;
            try
            {
                faultResult = await finalFixture.InvokeReloadAsync();
            }
            finally
            {
                await finalFixture.OnActorAsync(() => vm.PropertyChanged -= faultLastHandler);
            }

            Assert.True(faultLast);
            Assert.False(faultResult);
            await finalFixture.OnActorAsync(() =>
            {
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
            });
        }

        // Part 2: Sender2 normal central-status routes (unchanged no-message, sender-without-email,
        // no-saved-preference, matching-preference).
        await using (var centralFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: false,
            actorMode: ActorMode.Headless,
            seedCustomMessages:
            [
                ("msg-no-email", "No Email Display", "No email body"),
                ("msg-unknown-sender", "unknown@example.com", "Unknown sender body"),
                ("msg-matched-sender", "Matched <matched@example.com>", "Matched sender body")
            ]))
        {
            var vm = centralFixture.ViewModel;
            await centralFixture.SenderPreferenceService.SavePreferenceAsync(
                "matched@example.com",
                "Matched",
                SenderPreferenceKind.Safe,
                "Known safe",
                CancellationToken.None);

            // Route 1: No message selected (both initial and unchanged second reload).
            await centralFixture.SelectMessageAsync(null);
            Assert.True(await centralFixture.InvokeReloadAsync());
            await centralFixture.AssertCentralStatusRouteAsync("Select a message to inspect sender trust.");

            // Route 2: Selected sender without email.
            await centralFixture.SelectMessageAsync("msg-no-email");
            Assert.True(await centralFixture.InvokeReloadAsync());
            await centralFixture.AssertCentralStatusRouteAsync("Selected sender does not include an email address.");

            // Route 3: Selected sender with email and no saved preference.
            await centralFixture.SelectMessageAsync("msg-unknown-sender");
            Assert.True(await centralFixture.InvokeReloadAsync());
            await centralFixture.AssertCentralStatusRouteAsync("No preference saved for unknown@example.com.");

            // Route 4: Selected sender matching saved preference.
            await centralFixture.SelectMessageAsync("msg-matched-sender");
            Assert.True(await centralFixture.InvokeReloadAsync());
            await centralFixture.AssertCentralStatusRouteAsync("Safe sender: matched@example.com.");
        }

        // Part 3: Explicit refresh recovery after failed authentication, durable mutation, and remote
        // trust consent across ALL supported actor routes (Unbound/Default, LiveUi, Headless).
        foreach (var mode in new[] { ActorMode.Unbound, ActorMode.Headless, ActorMode.LiveUi })
        {
            await using var recoveryFixture = await SenderSettingsCallbackFixture.CreateAsync(
                seedDefaultPreferences: true,
                actorMode: mode,
                seedTrustedRemoteSender: "brief@example.com");
            var vm = recoveryFixture.ViewModel;

            // Fail authentication first -> resets editor & holds trust.
            recoveryFixture.SetSenderKeyReadInterceptor((_, _) => throw new InvalidDataException("Transient storage lock."));
            await recoveryFixture.ExecuteCommandOnActorAsync(() => vm.RefreshSenderSettingsCommand.ExecuteAsync(null));
            await recoveryFixture.OnActorAsync(() =>
            {
                Assert.Empty(vm.SenderPreferences);
                Assert.True(SenderSettingsProbe.GetPrivateStorageHeld(vm));
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
            });

            // Restore authentication -> explicit RefreshSenderSettingsCommand restores snapshot & reopens trust.
            recoveryFixture.SetSenderKeyReadInterceptor((inner, ct) => inner(ct));
            await recoveryFixture.ExecuteCommandOnActorAsync(() => vm.RefreshSenderSettingsCommand.ExecuteAsync(null));
            await recoveryFixture.OnActorAsync(() =>
            {
                Assert.False(SenderSettingsProbe.GetPrivateStorageHeld(vm));
                Assert.False(SenderSettingsProbe.GetViewNeedsReview(vm));
                Assert.Equal(0, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                Assert.NotEmpty(vm.SenderPreferences);
                Assert.NotEmpty(vm.SenderNotificationPreferences);
                Assert.True(vm.VacationReplyEnabled);
                Assert.True(SenderSettingsProbe.IsRemoteSenderTrustedForAutomaticImages(vm, "brief@example.com"));
            });

            // Remote trust consent: selecting remote-image message loads image automatically while trusted.
            var autoImageLoaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            recoveryFixture.SetRemoteImageHandler((source, _) =>
            {
                autoImageLoaded.TrySetResult(true);
                return Task.FromResult(new RemoteImageLoadResult(
                    RemoteImageLoadOutcome.Loaded,
                    SenderSettingsCallbackFixture.SamplePngBytes,
                    "image/png",
                    source.Host,
                    "Loaded"));
            });
            await recoveryFixture.SelectRemoteImageMessageAndAwaitImageStartAsync(autoImageLoaded);
            await autoImageLoaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await recoveryFixture.WaitUntilAsync(() =>
                vm.IsSelectedSenderRemoteContentTrusted &&
                vm.SelectedMessageDetail.RemoteImages.Any(img =>
                    string.Equals(img.Source.Host, "cdn.example.com", StringComparison.OrdinalIgnoreCase) &&
                    !img.IsLoading &&
                    !img.Status.Contains("blocked", StringComparison.OrdinalIgnoreCase)));

            // Durable sender mutation keeps working across all modes.
            await recoveryFixture.OnActorAsync(() =>
            {
                vm.SenderPreferenceEmail = "post-recovery@example.com";
                vm.SelectedSenderPreferenceKind = SenderPreferenceKind.Blocked;
                vm.SenderPreferenceNote = "Saved after recovery";
            });
            await recoveryFixture.ExecuteCommandOnActorAsync(() => vm.SaveSenderPreferenceCommand.ExecuteAsync(null));
            await recoveryFixture.OnActorAsync(() =>
            {
                Assert.Contains(vm.SenderPreferences, p => p.EmailAddress == "post-recovery@example.com");
            });
        }
    }

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-10:
    // Unqualified/default Hold callers and preserveLaterAuthenticatedRead mutation holds retain their
    // original privacy reservation and later authenticated-read protection; capturing notification
    // ownership must not skip required fail-closed storage.
    [Fact]
    public async Task End10_DefaultHoldAndPreserveLaterAuthenticatedReadProtection()
    {
        // Part 1: Unqualified/default HoldSenderSettingsViewAsync from off-actor while actor admission is closed
        // still retains fail-closed storage and privacy revocation before notification turns.
        await using (var defaultHoldFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: false,
            actorMode: ActorMode.Headless,
            seedTrustedRemoteSender: "brief@example.com"))
        {
            var vm = defaultHoldFixture.ViewModel;
            var imageStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseImage = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tokenCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            defaultHoldFixture.SetRemoteImageHandler(async (source, token) =>
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var _ = token.Register(() =>
                {
                    tokenCancelled.TrySetResult(true);
                    cancelled.TrySetCanceled(token);
                });
                imageStarted.TrySetResult(true);
                await Task.WhenAny(releaseImage.Task, cancelled.Task).WaitAsync(TimeSpan.FromSeconds(10));
                token.ThrowIfCancellationRequested();
                return new RemoteImageLoadResult(RemoteImageLoadOutcome.Failed, null, string.Empty, source.Host, "Cancelled");
            });

            await defaultHoldFixture.SelectRemoteImageMessageAndAwaitImageStartAsync(imageStarted);
            defaultHoldFixture.Actor!.StopNormalAdmission();

            try
            {
                await SenderSettingsProbe.HoldAsync(vm);
                await tokenCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                Assert.Equal(-1, SenderSettingsProbe.GetTrustedServiceIntentRevision(vm));
                Assert.True(SenderSettingsProbe.IsAutomaticRemoteImageRevoked(vm));
            }
            finally
            {
                releaseImage.TrySetResult(true);
            }
        }

        // Part 2: preserveLaterAuthenticatedRead = true preserves an already-settled later authenticated read.
        await using (var preserveFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless,
            seedTrustedRemoteSender: "brief@example.com"))
        {
            var vm = preserveFixture.ViewModel;
            var mutationOwner = SenderSettingsProbe.GetMutationRevision(vm);

            // Simulate a later authenticated read already settled for the current MutationIntentRevision.
            await preserveFixture.OnActorAsync(() =>
            {
                Assert.Equal(0, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                Assert.False(SenderSettingsProbe.GetViewNeedsReview(vm));
                Assert.Equal(
                    preserveFixture.SenderPreferenceService.MutationIntentRevision,
                    SenderSettingsProbe.GetTrustedServiceIntentRevision(vm));
            });

            // Delayed older mutation hold with preserveLaterAuthenticatedRead = true must NOT re-hold or revoke.
            await preserveFixture.OnActorAsync(() =>
                SenderSettingsProbe.MarkForReview(vm, mutationOwner: mutationOwner, preserveLaterAuthenticatedRead: true));
            await preserveFixture.OnActorAsync(() =>
            {
                Assert.False(SenderSettingsProbe.GetViewNeedsReview(vm));
                Assert.Equal(0, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                Assert.True(SenderSettingsProbe.IsRemoteSenderTrustedForAutomaticImages(vm, "brief@example.com"));
            });

            // Now advance service MutationIntentRevision without a newer authenticated reload (e.g. failed write).
            preserveFixture.SetSenderKeyReadInterceptor((_, _) => throw new IOException("Simulated failed write."));
            await preserveFixture.OnActorAsync(() =>
            {
                vm.SenderPreferenceEmail = "fail-hold@example.com";
            });
            await preserveFixture.ExecuteCommandOnActorAsync(() => vm.SaveSenderPreferenceCommand.ExecuteAsync(null));

            await preserveFixture.OnActorAsync(() =>
            {
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                Assert.Equal(-1, SenderSettingsProbe.GetTrustedServiceIntentRevision(vm));
                Assert.False(SenderSettingsProbe.IsRemoteSenderTrustedForAutomaticImages(vm, "brief@example.com"));
            });
        }
    }

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-11 (Main + Sender2 subcases 1, 2, 3, 5 + Equal-intent reentry):
    // Equal-value user intents and sender pane/selection/draft/vacation edits during read or callback
    // retain existing field-specific contracts; covers Sender2 reset subcases 1, 2, 3, and 5.
    [Fact]
    public async Task End11_EqualIntentsCallbackReentryAndSender2Subcases1_2_3_5()
    {
        // A: Equal-value user intents during PropertyChanging callback reentry stop old ProjectSenderSetting stores.
        await using (var reentryFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: false,
            actorMode: ActorMode.Headless))
        {
            var vm = reentryFixture.ViewModel;
            await reentryFixture.SeedStandardPreferencesAsync();

            var equalAssigned = false;
            PropertyChangingEventHandler handler = (_, args) =>
            {
                if (!equalAssigned && args.PropertyName == nameof(MainWindowViewModel.SenderPreferenceEmail))
                {
                    equalAssigned = true;
                    vm.SenderPreferenceEmail = vm.SenderPreferenceEmail;
                }
            };

            await reentryFixture.OnActorAsync(() => vm.PropertyChanging += handler);
            bool loaded;
            try
            {
                loaded = await reentryFixture.InvokeReloadAsync();
            }
            finally
            {
                await reentryFixture.OnActorAsync(() => vm.PropertyChanging -= handler);
            }

            Assert.True(equalAssigned);
            Assert.False(loaded);
            await reentryFixture.OnActorAsync(() =>
            {
                Assert.Equal(string.Empty, vm.SenderPreferenceEmail);
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
            });
        }

        // B: Sender2 Reset Subcase 1:
        // Failed authenticated read with unchanged pane/selection/draft/vacation tickets resets selected rows
        // and all 11 editor fields, clears cached saved policy sources, sets private hold, revokes automatic
        // images, retains encrypted file bytes on disk, and returns false.
        await using (var subcase1 = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless,
            seedTrustedRemoteSender: "brief@example.com"))
        {
            var vm = subcase1.ViewModel;
            var imageStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseImage = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tokenCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            subcase1.SetRemoteImageHandler(async (source, token) =>
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var _ = token.Register(() =>
                {
                    tokenCancelled.TrySetResult(true);
                    cancelled.TrySetCanceled(token);
                });
                imageStarted.TrySetResult(true);
                await Task.WhenAny(releaseImage.Task, cancelled.Task).WaitAsync(TimeSpan.FromSeconds(10));
                token.ThrowIfCancellationRequested();
                return new RemoteImageLoadResult(RemoteImageLoadOutcome.Failed, null, string.Empty, source.Host, "Cancelled");
            });
            await subcase1.SelectRemoteImageMessageAndAwaitImageStartAsync(imageStarted);

            var prefFilePath = subcase1.SenderPreferencesFilePath;
            var bytesBefore = await File.ReadAllBytesAsync(prefFilePath);

            subcase1.SetSenderKeyReadInterceptor((_, _) => throw new InvalidDataException("Subcase 1 auth failure."));
            try
            {
                Assert.False(await subcase1.InvokeReloadAsync());
                await tokenCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                releaseImage.TrySetResult(true);
            }

            var bytesAfter = await File.ReadAllBytesAsync(prefFilePath);
            Assert.Equal(bytesBefore, bytesAfter);

            await subcase1.OnActorAsync(() =>
            {
                Assert.Empty(vm.SenderPreferences);
                Assert.Empty(vm.SenderNotificationPreferences);
                Assert.Empty(SenderSettingsProbe.GetRemoteTrustedSenders(vm));
                Assert.Null(vm.SelectedSenderPreference);
                Assert.Null(vm.SelectedSenderNotificationPreference);
                Assert.Equal(SenderPreferenceKind.Blocked, vm.SelectedSenderPreferenceKind);
                Assert.Equal(string.Empty, vm.SenderPreferenceEmail);
                Assert.Equal(string.Empty, vm.SenderPreferenceNote);
                Assert.Equal(string.Empty, vm.SenderNotificationEmail);
                Assert.Equal(string.Empty, vm.SenderNotificationNote);
                Assert.Equal(string.Empty, vm.SelectedSenderNotificationMode);
                Assert.False(vm.VacationReplyEnabled);
                Assert.Equal(string.Empty, vm.VacationReplySubject);
                Assert.Equal(string.Empty, vm.VacationReplyBody);
                Assert.Equal(string.Empty, vm.VacationReplyStart);
                Assert.Equal(string.Empty, vm.VacationReplyEnd);
                Assert.True(SenderSettingsProbe.GetPrivateStorageHeld(vm));
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                Assert.False(SenderSettingsProbe.IsRemoteSenderTrustedForAutomaticImages(vm, "brief@example.com"));
            });
        }

        // C: Sender2 Reset Subcase 2 (both equal and distinct selection during pending private read):
        foreach (var distinctSelection in new[] { false, true })
        {
            await using var subcase2 = await SenderSettingsCallbackFixture.CreateAsync(
                seedDefaultPreferences: true,
                actorMode: ActorMode.Headless,
                seedSecondSenderRow: true,
                seedTrustedRemoteSender: "brief@example.com");
            var vm = subcase2.ViewModel;

            var readEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            subcase2.SetSenderKeyReadInterceptor(async (_, ct) =>
            {
                readEntered.TrySetResult(true);
                await releaseRead.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                throw new InvalidDataException("Subcase 2 pending auth failure.");
            });

            var reloadTask = subcase2.InvokeReloadAsync();
            await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            string expectedEmail = string.Empty;
            await subcase2.OnActorAsync(() =>
            {
                if (distinctSelection)
                {
                    var other = Assert.Single(
                        vm.SenderPreferences,
                        item => !ReferenceEquals(item, vm.SelectedSenderPreference));
                    vm.SelectedSenderPreference = other;
                    expectedEmail = other.EmailAddress;
                }
                else
                {
                    vm.SelectedSenderPreference = vm.SelectedSenderPreference;
                    vm.SelectedSenderNotificationPreference = vm.SelectedSenderNotificationPreference;
                    expectedEmail = vm.SelectedSenderPreference!.EmailAddress;
                }
            });

            releaseRead.TrySetResult(true);
            Assert.False(await reloadTask.WaitAsync(TimeSpan.FromSeconds(10)));

            await subcase2.OnActorAsync(() =>
            {
                Assert.Empty(vm.SenderPreferences);
                Assert.Empty(vm.SenderNotificationPreferences);
                Assert.Empty(SenderSettingsProbe.GetRemoteTrustedSenders(vm));
                Assert.NotNull(vm.SelectedSenderPreference);
                Assert.Equal(expectedEmail, vm.SelectedSenderPreference!.EmailAddress);
                Assert.Equal(expectedEmail, vm.SenderPreferenceEmail);
                Assert.True(SenderSettingsProbe.GetPrivateStorageHeld(vm));
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                Assert.False(SenderSettingsProbe.IsRemoteSenderTrustedForAutomaticImages(vm, "brief@example.com"));
            });

            // Surviving choice cannot admit writes while view is held.
            var writeCount = 0;
            subcase2.SetSenderKeyReadInterceptor((inner, ct) =>
            {
                Interlocked.Increment(ref writeCount);
                return inner(ct);
            });
            await subcase2.ExecuteCommandOnActorAsync(() => vm.SaveSenderPreferenceCommand.ExecuteAsync(null));
            Assert.Equal(0, writeCount);
        }

        // D: Sender2 Reset Subcase 3 (equal-value and A-to-B-to-A draft edits across all 6 draft fields):
        var draftFieldActions = new Action<MainWindowViewModel, bool>[]
        {
            (vm, aba) =>
            {
                if (!aba) { vm.SelectedSenderPreferenceKind = vm.SelectedSenderPreferenceKind; return; }
                var orig = vm.SelectedSenderPreferenceKind;
                vm.SelectedSenderPreferenceKind = orig == SenderPreferenceKind.Safe ? SenderPreferenceKind.Blocked : SenderPreferenceKind.Safe;
                vm.SelectedSenderPreferenceKind = orig;
            },
            (vm, aba) =>
            {
                if (!aba) { vm.SenderPreferenceEmail = vm.SenderPreferenceEmail; return; }
                var orig = vm.SenderPreferenceEmail;
                vm.SenderPreferenceEmail = "aba-temp@example.com";
                vm.SenderPreferenceEmail = orig;
            },
            (vm, aba) =>
            {
                if (!aba) { vm.SenderPreferenceNote = vm.SenderPreferenceNote; return; }
                var orig = vm.SenderPreferenceNote;
                vm.SenderPreferenceNote = "ABA temp note";
                vm.SenderPreferenceNote = orig;
            },
            (vm, aba) =>
            {
                if (!aba) { vm.SelectedSenderNotificationMode = vm.SelectedSenderNotificationMode; return; }
                var orig = vm.SelectedSenderNotificationMode;
                vm.SelectedSenderNotificationMode = orig == NotificationSenderPolicy.Quiet ? NotificationSenderPolicy.AlwaysAlert : NotificationSenderPolicy.Quiet;
                vm.SelectedSenderNotificationMode = orig;
            },
            (vm, aba) =>
            {
                if (!aba) { vm.SenderNotificationEmail = vm.SenderNotificationEmail; return; }
                var orig = vm.SenderNotificationEmail;
                vm.SenderNotificationEmail = "aba-notify@example.com";
                vm.SenderNotificationEmail = orig;
            },
            (vm, aba) =>
            {
                if (!aba) { vm.SenderNotificationNote = vm.SenderNotificationNote; return; }
                var orig = vm.SenderNotificationNote;
                vm.SenderNotificationNote = "ABA notify note";
                vm.SenderNotificationNote = orig;
            }
        };

        foreach (var aba in new[] { false, true })
        {
            foreach (var editAction in draftFieldActions)
            {
                await using var subcase3 = await SenderSettingsCallbackFixture.CreateAsync(
                    seedDefaultPreferences: true,
                    actorMode: ActorMode.Headless);
                var vm = subcase3.ViewModel;

                var readEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                subcase3.SetSenderKeyReadInterceptor(async (_, ct) =>
                {
                    readEntered.TrySetResult(true);
                    await releaseRead.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                    throw new InvalidDataException("Subcase 3 auth failure.");
                });

                var expectedKind = await subcase3.OnActorAsync(() => vm.SelectedSenderPreferenceKind);
                var expectedSenderEmail = await subcase3.OnActorAsync(() => vm.SenderPreferenceEmail);
                var expectedSenderNote = await subcase3.OnActorAsync(() => vm.SenderPreferenceNote);
                var expectedMode = await subcase3.OnActorAsync(() => vm.SelectedSenderNotificationMode);
                var expectedNotifyEmail = await subcase3.OnActorAsync(() => vm.SenderNotificationEmail);
                var expectedNotifyNote = await subcase3.OnActorAsync(() => vm.SenderNotificationNote);

                var reloadTask = subcase3.InvokeReloadAsync();
                await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await subcase3.OnActorAsync(() => editAction(vm, aba));
                releaseRead.TrySetResult(true);
                Assert.False(await reloadTask.WaitAsync(TimeSpan.FromSeconds(10)));

                await subcase3.OnActorAsync(() =>
                {
                    // Whole shared draft group survives.
                    Assert.Equal(expectedKind, vm.SelectedSenderPreferenceKind);
                    Assert.Equal(expectedSenderEmail, vm.SenderPreferenceEmail);
                    Assert.Equal(expectedSenderNote, vm.SenderPreferenceNote);
                    Assert.Equal(expectedMode, vm.SelectedSenderNotificationMode);
                    Assert.Equal(expectedNotifyEmail, vm.SenderNotificationEmail);
                    Assert.Equal(expectedNotifyNote, vm.SenderNotificationNote);
                    if (!aba)
                    {
                        Assert.Null(vm.SelectedSenderPreference);
                        Assert.Null(vm.SelectedSenderNotificationPreference);
                    }
                    Assert.True(SenderSettingsProbe.GetPrivateStorageHeld(vm));
                    Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
                });
            }
        }

        // E: Sender2 Reset Subcase 5:
        // Navigation or settings-pane replacement during pending private read preserves editor groups;
        // invalid saved-policy replacement, private hold, and privacy revocation are NOT skipped.
        foreach (var useNavigationInsteadOfSection in new[] { false, true })
        {
            await using var subcase5 = await SenderSettingsCallbackFixture.CreateAsync(
                seedDefaultPreferences: true,
                actorMode: ActorMode.Headless,
                seedTrustedRemoteSender: "brief@example.com");
            var vm = subcase5.ViewModel;

            var imageStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseImage = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tokenCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            subcase5.SetRemoteImageHandler(async (source, token) =>
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var _ = token.Register(() =>
                {
                    tokenCancelled.TrySetResult(true);
                    cancelled.TrySetCanceled(token);
                });
                imageStarted.TrySetResult(true);
                await Task.WhenAny(releaseImage.Task, cancelled.Task).WaitAsync(TimeSpan.FromSeconds(10));
                token.ThrowIfCancellationRequested();
                return new RemoteImageLoadResult(RemoteImageLoadOutcome.Failed, null, string.Empty, source.Host, "Cancelled");
            });
            await subcase5.SelectRemoteImageMessageAndAwaitImageStartAsync(imageStarted);

            var readEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            subcase5.SetSenderKeyReadInterceptor(async (_, ct) =>
            {
                readEntered.TrySetResult(true);
                await releaseRead.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                throw new InvalidDataException("Subcase 5 auth failure.");
            });

            var expectedEmail = await subcase5.OnActorAsync(() => vm.SenderPreferenceEmail);
            var expectedSubject = await subcase5.OnActorAsync(() => vm.VacationReplySubject);
            var reloadTask = subcase5.InvokeReloadAsync();
            await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await subcase5.OnActorAsync(() =>
            {
                if (useNavigationInsteadOfSection)
                {
                    vm.SelectedNavigationItem = vm.NavigationItems.First(item => item.Section == ShellSection.Audit);
                }
                else
                {
                    vm.SelectedSettingsSection = "notifications";
                }
            });

            releaseRead.TrySetResult(true);
            try
            {
                Assert.False(await reloadTask.WaitAsync(TimeSpan.FromSeconds(10)));
                await tokenCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(SenderSettingsProbe.IsAutomaticRemoteImageRevoked(vm));
            }
            finally
            {
                releaseImage.TrySetResult(true);
            }

            await subcase5.OnActorAsync(() =>
            {
                Assert.Empty(vm.SenderPreferences);
                Assert.Empty(vm.SenderNotificationPreferences);
                Assert.Empty(SenderSettingsProbe.GetRemoteTrustedSenders(vm));
                Assert.Equal(expectedEmail, vm.SenderPreferenceEmail);
                Assert.Equal(expectedSubject, vm.VacationReplySubject);
                Assert.True(SenderSettingsProbe.GetPrivateStorageHeld(vm));
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
            });
        }
    }

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-11 (Sender2 Reset Subcase 4 - Equal-value edits):
    // A newer equal-value vacation edit to each enabled/subject/body/start/end field preserves that whole
    // newer vacation group; unchanged sender/notification groups still reset normally and automatic trust remains held.
    [Fact]
    public async Task End11_Sender2Subcase4_EqualVacationEditPreservesVacationGroupAndResetsUnchangedSenderGroups()
    {
        var vacationEqualEdits = new Action<MainWindowViewModel>[]
        {
            vm => vm.VacationReplyEnabled = vm.VacationReplyEnabled,
            vm => vm.VacationReplySubject = vm.VacationReplySubject,
            vm => vm.VacationReplyBody = vm.VacationReplyBody,
            vm => vm.VacationReplyStart = vm.VacationReplyStart,
            vm => vm.VacationReplyEnd = vm.VacationReplyEnd
        };

        foreach (var editVacation in vacationEqualEdits)
        {
            await using var fixture = await SenderSettingsCallbackFixture.CreateAsync(
                seedDefaultPreferences: true,
                actorMode: ActorMode.Headless,
                seedTrustedRemoteSender: "brief@example.com");
            var vm = fixture.ViewModel;

            var readEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.SetSenderKeyReadInterceptor(async (_, ct) =>
            {
                readEntered.TrySetResult(true);
                await releaseRead.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                throw new InvalidDataException("Subcase 4 equal vacation failure.");
            });

            var expectedEnabled = await fixture.OnActorAsync(() => vm.VacationReplyEnabled);
            var expectedSubject = await fixture.OnActorAsync(() => vm.VacationReplySubject);
            var expectedBody = await fixture.OnActorAsync(() => vm.VacationReplyBody);
            var expectedStart = await fixture.OnActorAsync(() => vm.VacationReplyStart);
            var expectedEnd = await fixture.OnActorAsync(() => vm.VacationReplyEnd);

            var reloadTask = fixture.InvokeReloadAsync();
            await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await fixture.OnActorAsync(() => editVacation(vm));
            releaseRead.TrySetResult(true);
            Assert.False(await reloadTask.WaitAsync(TimeSpan.FromSeconds(10)));

            await fixture.OnActorAsync(() =>
            {
                // Whole vacation group preserved.
                Assert.Equal(expectedEnabled, vm.VacationReplyEnabled);
                Assert.Equal(expectedSubject, vm.VacationReplySubject);
                Assert.Equal(expectedBody, vm.VacationReplyBody);
                Assert.Equal(expectedStart, vm.VacationReplyStart);
                Assert.Equal(expectedEnd, vm.VacationReplyEnd);

                // Unchanged sender/notification groups reset normally.
                Assert.Null(vm.SelectedSenderPreference);
                Assert.Null(vm.SelectedSenderNotificationPreference);
                Assert.Equal(SenderPreferenceKind.Blocked, vm.SelectedSenderPreferenceKind);
                Assert.Equal(string.Empty, vm.SenderPreferenceEmail);
                Assert.Equal(string.Empty, vm.SenderPreferenceNote);
                Assert.Equal(string.Empty, vm.SenderNotificationEmail);
                Assert.Equal(string.Empty, vm.SenderNotificationNote);
                Assert.Equal(string.Empty, vm.SelectedSenderNotificationMode);
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                Assert.False(SenderSettingsProbe.IsRemoteSenderTrustedForAutomaticImages(vm, "brief@example.com"));
            });
        }
    }

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-11 (Sender2 Reset Subcase 4 - Distinct vacation edit):
    // Decision 2 holds MainWindowViewModel.SenderSettingsOwner.cs / SettingsSenderUnfinishedWorkRecovery.cs
    // unchanged; documents that global settingsSenderRawDirty preserves the edited vacation group and holds
    // automatic trust while keeping SelectedSenderPreference non-null (TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-11
    // stays honestly [ ] in the canonical checklist until settingsSenderRawDirty is split per editor group).
    [Fact]
    public async Task End11_Sender2Subcase4_DistinctVacationEditPreservesVacationGroupAndDocumentsDecision2GlobalRawDirtyHold()
    {
        await using var fixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless,
            seedTrustedRemoteSender: "brief@example.com");
        var vm = fixture.ViewModel;

        var readEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.SetSenderKeyReadInterceptor(async (_, ct) =>
        {
            readEntered.TrySetResult(true);
            await releaseRead.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            throw new InvalidDataException("Subcase 4 distinct vacation failure.");
        });

        var expectedEnabled = await fixture.OnActorAsync(() => vm.VacationReplyEnabled);
        var expectedBody = await fixture.OnActorAsync(() => vm.VacationReplyBody);
        var expectedStart = await fixture.OnActorAsync(() => vm.VacationReplyStart);
        var expectedEnd = await fixture.OnActorAsync(() => vm.VacationReplyEnd);

        var reloadTask = fixture.InvokeReloadAsync();
        await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.OnActorAsync(() => vm.VacationReplySubject = "Distinct Vacation Subject");
        releaseRead.TrySetResult(true);
        Assert.False(await reloadTask.WaitAsync(TimeSpan.FromSeconds(10)));

        await fixture.OnActorAsync(() =>
        {
            // Whole vacation group preserved with newer subject.
            Assert.Equal(expectedEnabled, vm.VacationReplyEnabled);
            Assert.Equal("Distinct Vacation Subject", vm.VacationReplySubject);
            Assert.Equal(expectedBody, vm.VacationReplyBody);
            Assert.Equal(expectedStart, vm.VacationReplyStart);
            Assert.Equal(expectedEnd, vm.VacationReplyEnd);

            // Global settingsSenderRawDirty hold under Decision 2 retains existing selection while holding trust.
            Assert.NotNull(vm.SelectedSenderPreference);
            Assert.True(SenderSettingsProbe.GetPrivateStorageHeld(vm));
            Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
            Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
            Assert.False(SenderSettingsProbe.IsRemoteSenderTrustedForAutomaticImages(vm, "brief@example.com"));
        });
    }

    // TAPAL-SENDER-SETTINGS-CALLBACK-OWNERSHIP-END-12:
    // Cancellation, failed encrypted read, saved-write ACK/unknown outcome and physical shutdown retain
    // original identities and first-failure policy; no source deletion, retry, durable ACK,
    // provider/device runtime or A2 activation is inferred.
    [Fact]
    public async Task End12_CancellationFailedReadWriteAckUnknownAndShutdownRetainOriginalPolicy()
    {
        // Part 1: Caller cancellation propagates exact OperationCanceledException + token with zero retry,
        // keeps trust held, and preserves the encrypted file.
        await using (var cancelFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless,
            seedTrustedRemoteSender: "brief@example.com"))
        {
            var vm = cancelFixture.ViewModel;
            var fileBefore = await File.ReadAllBytesAsync(cancelFixture.SenderPreferencesFilePath);
            var readAttempts = 0;
            var readEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cts = new CancellationTokenSource();

            cancelFixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
            {
                Interlocked.Increment(ref readAttempts);
                readEntered.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return await inner(ct);
            });

            var reloadTask = SenderSettingsProbe.ReloadAsync(vm, cts.Token);
            await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cts.CancelAsync();

            var oce = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reloadTask.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(cts.Token, oce.CancellationToken);
            Assert.Equal(1, Volatile.Read(ref readAttempts));
            Assert.Equal(fileBefore, await File.ReadAllBytesAsync(cancelFixture.SenderPreferencesFilePath));
            await cancelFixture.OnActorAsync(() =>
            {
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
                Assert.False(SenderSettingsProbe.IsRemoteSenderTrustedForAutomaticImages(vm, "brief@example.com"));
            });
        }

        // Part 2: Tampered encrypted file read fails once (no retry, original tampered bytes preserved, no deletion).
        await using (var tamperedFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless))
        {
            var vm = tamperedFixture.ViewModel;
            var path = tamperedFixture.SenderPreferencesFilePath;
            var envelope = JsonSerializer.Deserialize<EncryptedPrivateJsonDocument>(
                await File.ReadAllTextAsync(path),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.NotNull(envelope);
            var tampered = envelope! with
            {
                Ciphertext = (envelope.Ciphertext[0] == 'A' ? 'B' : 'A') + envelope.Ciphertext[1..]
            };
            var tamperedText = JsonSerializer.Serialize(tampered);
            await File.WriteAllTextAsync(path, tamperedText);

            var readAttempts = 0;
            tamperedFixture.SetSenderKeyReadInterceptor((inner, ct) =>
            {
                Interlocked.Increment(ref readAttempts);
                return inner(ct);
            });

            Assert.False(await tamperedFixture.InvokeReloadAsync());
            Assert.Equal(1, Volatile.Read(ref readAttempts));
            Assert.True(File.Exists(path));
            Assert.Equal(tamperedText, await File.ReadAllTextAsync(path));
            await tamperedFixture.OnActorAsync(() =>
            {
                Assert.True(SenderSettingsProbe.GetPrivateStorageHeld(vm));
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
            });
        }

        // Part 3: Saved-write ACK followed by failed read retains acknowledged disk write without retry;
        // unknown write failure retains original encrypted file bytes without retry or fabricated durable ACK.
        await using (var writeFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.Headless))
        {
            var vm = writeFixture.ViewModel;
            var path = writeFixture.SenderPreferencesFilePath;
            var keyReads = 0;
            writeFixture.SetSenderKeyReadInterceptor(async (inner, ct) =>
            {
                var current = Interlocked.Increment(ref keyReads);
                if (current == 3)
                {
                    throw new InvalidDataException("Post-ACK reload read failure.");
                }

                return await inner(ct);
            });

            await writeFixture.OnActorAsync(() =>
            {
                vm.SenderPreferenceEmail = "acked-write@example.com";
                vm.SelectedSenderPreferenceKind = SenderPreferenceKind.Safe;
                vm.SenderPreferenceNote = "Acked on disk";
            });
            await writeFixture.ExecuteCommandOnActorAsync(() => vm.SaveSenderPreferenceCommand.ExecuteAsync(null));
            Assert.Equal(3, Volatile.Read(ref keyReads));

            // Clear hold via valid reload and verify ACK'd preference persisted on disk.
            writeFixture.SetSenderKeyReadInterceptor((inner, ct) => inner(ct));
            Assert.True(await writeFixture.InvokeReloadAsync());
            await writeFixture.OnActorAsync(() =>
                Assert.Contains(vm.SenderPreferences, item => item.EmailAddress == "acked-write@example.com"));

            // Now fail the write itself (unknown outcome) -> original bytes untouched, no retry, held.
            var bytesBeforeFailedWrite = await File.ReadAllBytesAsync(path);
            var writeReadAttempts = 0;
            writeFixture.SetSenderKeyReadInterceptor((_, _) =>
            {
                Interlocked.Increment(ref writeReadAttempts);
                throw new IOException("Simulated write I/O failure.");
            });

            await writeFixture.OnActorAsync(() =>
            {
                vm.SenderPreferenceEmail = "unconfirmed-write@example.com";
                vm.SelectedSenderPreferenceKind = SenderPreferenceKind.Blocked;
            });
            await writeFixture.ExecuteCommandOnActorAsync(() => vm.SaveSenderPreferenceCommand.ExecuteAsync(null));
            Assert.Equal(1, Volatile.Read(ref writeReadAttempts));
            Assert.Equal(bytesBeforeFailedWrite, await File.ReadAllBytesAsync(path));
            await writeFixture.OnActorAsync(() =>
            {
                Assert.Equal("Sender choice outcome needs review", vm.StatusText);
                Assert.True(SenderSettingsProbe.GetViewNeedsReview(vm));
                Assert.Equal(1, SenderSettingsProbe.GetSnapshotTrustHeld(vm));
            });
        }

        // Part 4: Physical shutdown (LiveUi) retains original first-failure identity from
        // CompleteSenderSettingsReadPresentationAsync through CloseSenderSettingsOwnership / DisposeAsync.
        await using (var liveShutdownFixture = await SenderSettingsCallbackFixture.CreateAsync(
            seedDefaultPreferences: true,
            actorMode: ActorMode.LiveUi))
        {
            var vm = liveShutdownFixture.ViewModel;
            Exception CreateFirstCallbackFailure()
            {
                try
                {
                    throw new InvalidOperationException("First presentation join failure.");
                }
                catch (InvalidOperationException ex)
                {
                    return ex;
                }
            }

            var firstPresentationError = CreateFirstCallbackFailure();
            var presentationThrew = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            PropertyChangedEventHandler throwOnNativeVacation = (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.NativeVacationTitle))
                {
                    presentationThrew.TrySetResult(true);
                    ExceptionDispatchInfo.Capture(firstPresentationError).Throw();
                }
            };

            await liveShutdownFixture.OnActorAsync(() => vm.PropertyChanged += throwOnNativeVacation);
            try
            {
                Assert.True(await liveShutdownFixture.InvokeReloadAsync());
                await presentationThrew.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                await liveShutdownFixture.OnActorAsync(() => vm.PropertyChanged -= throwOnNativeVacation);
            }

            var disposalEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                TestLiveUiDispatcher.InvokeAsync(async () => await vm.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Same(firstPresentationError, disposalEx);
            liveShutdownFixture.MarkDisposed();
        }
    }

    public enum ActorMode
    {
        Unbound,
        Headless,
        HeadlessMissingMcpHost,
        LiveUi
    }

    private sealed class SenderSettingsCallbackFixture : IAsyncDisposable
    {
        private static readonly byte[] CachedPngBytes = LoadSamplePngBytes();

        public static byte[] SamplePngBytes => CachedPngBytes;

        private readonly string rootDirectory;
        private readonly ServiceProvider services;
        private readonly InterceptingSecretStore secretStore;
        private readonly ControlledRemoteMessageContentService remoteContentService;
        private readonly ActorMode actorMode;
        private bool viewModelDisposed;

        private SenderSettingsCallbackFixture(
            string rootDirectory,
            ServiceProvider services,
            StatusPresentationHeadlessActor? actor,
            MainWindowViewModel viewModel,
            SenderPreferenceService senderPreferenceService,
            InterceptingSecretStore secretStore,
            ControlledRemoteMessageContentService remoteContentService,
            ActorMode actorMode)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            Actor = actor;
            ViewModel = viewModel;
            SenderPreferenceService = senderPreferenceService;
            this.secretStore = secretStore;
            this.remoteContentService = remoteContentService;
            this.actorMode = actorMode;
        }

        public MainWindowViewModel ViewModel { get; }
        public SenderPreferenceService SenderPreferenceService { get; }
        public StatusPresentationHeadlessActor? Actor { get; }

        public string SenderPreferencesFilePath =>
            Path.Combine(rootDirectory, "config", "sender-preferences.json");

        public void MarkDisposed() => viewModelDisposed = true;

        public void SetSenderKeyReadInterceptor(
            Func<Func<CancellationToken, Task<string?>>, CancellationToken, Task<string?>>? interceptor) =>
            secretStore.SetReadInterceptor(interceptor);

        public void SetRemoteImageHandler(
            Func<RemoteMessageImageSource, CancellationToken, Task<RemoteImageLoadResult>>? handler) =>
            remoteContentService.SetHandler(handler);

        public static async Task<SenderSettingsCallbackFixture> CreateAsync(
            bool seedDefaultPreferences,
            ActorMode actorMode,
            bool seedSecondSenderRow = false,
            string? seedTrustedRemoteSender = null,
            (string Id, string From, string Body)[]? seedCustomMessages = null)
        {
            if (actorMode == ActorMode.LiveUi)
            {
                TestLiveUiDispatcher.EnsureInitialized();
            }

            var actor = actorMode is ActorMode.Headless or ActorMode.HeadlessMissingMcpHost
                ? new StatusPresentationHeadlessActor(32)
                : null;
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-sender-cb-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);

            var basePlatform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            var interceptingSecretStore = new InterceptingSecretStore(basePlatform.SecretStore, SenderPreferencesKeyName);
            var senderPlatform = new InterceptingPlatformServices(basePlatform, interceptingSecretStore);
            var senderService = new SenderPreferenceService(senderPlatform);
            var remoteContent = new ControlledRemoteMessageContentService();

            var services = actorMode == ActorMode.LiveUi
                ? await TestLiveUiDispatcher.InvokeAsync(() => AppCompositionRoot.Build(
                    rootDirectory,
                    prefersReducedMotion: false,
                    prefersDarkTheme: false,
                    platformServices: basePlatform,
                    liveUiPresentationActor: true))
                : AppCompositionRoot.Build(
                    rootDirectory,
                    prefersReducedMotion: false,
                    prefersDarkTheme: false,
                    platformServices: basePlatform,
                    liveUiPresentationActor: false,
                    headlessPresentationActor: actor?.Binding,
                    mcpPresentationHost: actorMode == ActorMode.Headless ? actor : null);

            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(
                    OnboardingStateStore.CurrentSchemaVersion,
                    "completed",
                    [],
                    [],
                    DateTimeOffset.UtcNow,
                    PersistedPrivacyChoices.Defaults),
                CancellationToken.None);

            var store = services.GetRequiredService<ILocalMailStore>();
            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            await SeedAccountAndMessagesAsync(configuration, store, seedTrustedRemoteSender, seedCustomMessages);

            if (seedDefaultPreferences)
            {
                await SeedPreferencesAsync(senderService, seedSecondSenderRow, seedTrustedRemoteSender);
            }
            else if (!string.IsNullOrWhiteSpace(seedTrustedRemoteSender))
            {
                await senderService.TrustRemoteContentSenderAsync(seedTrustedRemoteSender, CancellationToken.None);
            }

            var syncCoordinator = new ControlledBackgroundSyncCoordinator();
            MainWindowViewModel viewModel;
            if (actorMode == ActorMode.LiveUi)
            {
                var actorBinding = services.GetRequiredService<StatusPresentationActorBinding>();
                viewModel = await TestLiveUiDispatcher.InvokeAsync(() => CreateViewModel(
                    services, senderService, remoteContent, syncCoordinator, actorBinding, null));
                await TestLiveUiDispatcher.InvokeAsync(() => viewModel.InitializeAsync());
                if (await TestLiveUiDispatcher.InvokeAsync(() => viewModel.IsFirstRunOnboardingActive))
                {
                    await TestLiveUiDispatcher.InvokeAsync(() => viewModel.SkipOnboardingCommand.ExecuteAsync(null));
                }
            }
            else if (actor is not null)
            {
                var mcpHost = actorMode == ActorMode.Headless ? actor : null;
                viewModel = await ExecuteOnHeadlessActorAsync(actor, () => CreateViewModel(
                    services, senderService, remoteContent, syncCoordinator, actor.Binding, mcpHost));
                var initTask = await ExecuteOnHeadlessActorAsync(actor, () => viewModel.InitializeAsync());
                await initTask;
                if (await ExecuteOnHeadlessActorAsync(actor, () => viewModel.IsFirstRunOnboardingActive))
                {
                    var skipTask = await ExecuteOnHeadlessActorAsync(actor, () => viewModel.SkipOnboardingCommand.ExecuteAsync(null));
                    await skipTask;
                }
            }
            else
            {
                viewModel = CreateViewModel(services, senderService, remoteContent, syncCoordinator, null, null);
                await viewModel.InitializeAsync();
                if (viewModel.IsFirstRunOnboardingActive)
                {
                    await viewModel.SkipOnboardingCommand.ExecuteAsync(null);
                }
            }

            var fixture = new SenderSettingsCallbackFixture(
                rootDirectory,
                services,
                actor,
                viewModel,
                senderService,
                interceptingSecretStore,
                remoteContent,
                actorMode);
            if (actorMode != ActorMode.HeadlessMissingMcpHost)
            {
                await fixture.WaitUntilAsync(() => viewModel.MailLoading.IsReady);
            }

            return fixture;
        }

        public Task SeedStandardPreferencesAsync() =>
            SeedPreferencesAsync(SenderPreferenceService, seedSecondRow: false, trustedRemoteSender: null);

        private static async Task SeedPreferencesAsync(
            SenderPreferenceService service,
            bool seedSecondRow,
            string? trustedRemoteSender)
        {
            await service.SavePreferenceAsync(
                "alice@example.com",
                "Alice",
                SenderPreferenceKind.Safe,
                "Trusted colleague",
                CancellationToken.None);
            if (seedSecondRow)
            {
                await service.SavePreferenceAsync(
                    "second@example.com",
                    "Second Sender",
                    SenderPreferenceKind.Blocked,
                    "Second row note",
                    CancellationToken.None);
            }

            await service.SaveNotificationPreferenceAsync(
                "alert@example.com",
                "Alert Sender",
                NotificationSenderPolicy.AlwaysAlert,
                "Urgent",
                CancellationToken.None);
            await service.SaveVacationReplyAsync(
                new VacationReplySettings(
                    IsEnabled: true,
                    Subject: "Initial Vacation",
                    Body: "Away until Monday.",
                    StartsAtUtc: new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero),
                    EndsAtUtc: new DateTimeOffset(2026, 7, 5, 0, 0, 0, TimeSpan.Zero),
                    DraftOnly: true),
                CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(trustedRemoteSender))
            {
                await service.TrustRemoteContentSenderAsync(trustedRemoteSender, CancellationToken.None);
            }
        }

        public async Task<bool> InvokeReloadAsync(CancellationToken cancellationToken = default)
        {
            if (actorMode == ActorMode.LiveUi)
            {
                return await TestLiveUiDispatcher.InvokeAsync<bool>(() =>
                    SenderSettingsProbe.ReloadAsync(ViewModel, cancellationToken)).WaitAsync(TimeSpan.FromSeconds(10));
            }

            if (Actor is not null)
            {
                var task = await ExecuteOnHeadlessActorAsync(Actor, () =>
                    SenderSettingsProbe.ReloadAsync(ViewModel, cancellationToken));
                return await task.WaitAsync(TimeSpan.FromSeconds(10));
            }

            return await SenderSettingsProbe.ReloadAsync(ViewModel, cancellationToken).WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task SelectMessageAsync(string? messageId)
        {
            await OnActorAsync(() =>
            {
                ViewModel.SelectedMessage = messageId is null
                    ? null
                    : Assert.Single(ViewModel.Messages, item => item.Id == messageId);
            });
            if (messageId is null)
            {
                await WaitUntilAsync(() =>
                    ViewModel.SelectedMessage is null &&
                    string.IsNullOrEmpty(ViewModel.SelectedMessageDetail.MessageId) &&
                    ViewModel.MailLoading.IsReady &&
                    SenderSettingsProbe.HasSettledVerifiedReader(ViewModel));
            }
            else
            {
                await WaitUntilAsync(() =>
                    ViewModel.SelectedMessage?.Id == messageId &&
                    ViewModel.SelectedMessageDetail.MessageId == messageId &&
                    ViewModel.SelectedMessageDetail.HasUsableProjection &&
                    SenderSettingsProbe.HasSettledVerifiedReader(ViewModel));
            }
        }

        public async Task SelectRemoteImageMessageAndAwaitImageStartAsync(TaskCompletionSource<bool> imageStarted)
        {
            var needsReselect = await OnActorAsync(() => ViewModel.SelectedMessage?.Id == "fixture-remote");
            if (needsReselect)
            {
                await SelectMessageAsync("fixture-001");
            }

            await OnActorAsync(() =>
            {
                var row = Assert.Single(ViewModel.Messages, item => item.Id == "fixture-remote");
                ViewModel.SelectedMessage = row;
            });
            await imageStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task AssertCentralStatusRouteAsync(string expectedCopy)
        {
            long statusBefore = 0;
            var safetyNotifications = new List<string>();
            PropertyChangedEventHandler safetyRecorder = (_, args) =>
            {
                if (args.PropertyName is not null && Array.IndexOf(MailSafetyNotificationProperties, args.PropertyName) >= 0)
                {
                    safetyNotifications.Add(args.PropertyName);
                }
            };

            await OnActorAsync(() =>
            {
                Assert.Equal(expectedCopy, ViewModel.SelectedSenderTrustStatus);
                statusBefore = SenderSettingsProbe.GetStatusRevision(ViewModel);
                ViewModel.PropertyChanged += safetyRecorder;
            });

            bool secondReload;
            try
            {
                secondReload = await InvokeReloadAsync();
            }
            finally
            {
                await OnActorAsync(() => ViewModel.PropertyChanged -= safetyRecorder);
            }

            Assert.True(secondReload);
            await OnActorAsync(() =>
            {
                Assert.Equal(expectedCopy, ViewModel.SelectedSenderTrustStatus);
                Assert.Equal(statusBefore + 1, SenderSettingsProbe.GetStatusRevision(ViewModel));
                Assert.Contains(nameof(MainWindowViewModel.SelectedSenderFutureEffect), safetyNotifications);
                Assert.Contains(nameof(MainWindowViewModel.MailSafetyOverview), safetyNotifications);
            });
        }

        public Task OnActorAsync(Action action)
        {
            if (actorMode == ActorMode.LiveUi)
            {
                return TestLiveUiDispatcher.InvokeAsync<bool>(() => { action(); return true; });
            }

            if (Actor is not null)
            {
                return ExecuteOnHeadlessActorAsync(Actor, () => { action(); return true; });
            }

            action();
            return Task.CompletedTask;
        }

        public Task<T> OnActorAsync<T>(Func<T> action)
        {
            if (actorMode == ActorMode.LiveUi)
            {
                return TestLiveUiDispatcher.InvokeAsync(action);
            }

            if (Actor is not null)
            {
                return ExecuteOnHeadlessActorAsync(Actor, action);
            }

            return Task.FromResult(action());
        }

        public async Task ExecuteCommandOnActorAsync(Func<Task> commandFactory)
        {
            if (actorMode == ActorMode.LiveUi)
            {
                await TestLiveUiDispatcher.InvokeAsync(commandFactory).WaitAsync(TimeSpan.FromSeconds(10));
                return;
            }

            if (Actor is not null)
            {
                var actorTask = await ExecuteOnHeadlessActorAsync(Actor, commandFactory);
                await actorTask.WaitAsync(TimeSpan.FromSeconds(10));
                return;
            }

            await commandFactory().WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task WaitUntilAsync(Func<bool> predicate, int timeoutSeconds = 5)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (await OnActorAsync(predicate))
                {
                    return;
                }

                await Task.Delay(15);
            }

            Assert.True(await OnActorAsync(predicate));
        }

        private static async Task SeedAccountAndMessagesAsync(
            AccountConfigurationStore configuration,
            ILocalMailStore store,
            string? trustedRemoteSender,
            (string Id, string From, string Body)[]? customMessages)
        {
            const string accountId = "fixture-work";
            await using var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var draft = new StoredImapSmtpAccount(
                AccountId: accountId,
                DisplayName: "Work",
                EmailAddress: "work@example.com",
                ProviderProfileId: "custom-imap-smtp",
                ImapHost: "imap.example.com",
                ImapPort: 993,
                ImapSecurity: MailTransportSecurity.SslTls,
                SmtpHost: "smtp.example.com",
                SmtpPort: 587,
                SmtpSecurity: MailTransportSecurity.StartTls,
                AuthenticationKind: MailAuthenticationKind.AppPassword,
                CredentialUserName: "work@example.com",
                SecretName: "secret-fixture-work",
                MaxMessagesPerFolder: 250,
                DownloadBodies: true)
            {
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            using var provisioning = await configuration.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
            var issued = provisioning.Account;
            await configuration.SaveAsync(issued, CancellationToken.None, owner);

            await store.UpsertAccountAsync(
                new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("fixture-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 1),
                    new MailFolder("fixture-archive", issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                ],
                CancellationToken.None);

            var baseline = new MailMessage(
                Summary: new MailMessageSummary(
                    Id: "fixture-001",
                    AccountId: issued.AccountId,
                    FolderId: "fixture-inbox",
                    From: "maya@example.com",
                    To: ["work@example.com"],
                    Cc: [],
                    Subject: "Sender settings baseline",
                    BodyPreview: "Baseline body",
                    Date: DateTimeOffset.UtcNow.AddMinutes(-5),
                    IsRead: true,
                    IsFlagged: false,
                    HasAttachments: false,
                    ThreadId: "thread-fixture-001",
                    ProviderMessageId: "101"),
                PlainTextBody: "Baseline body",
                HtmlBody: "<p>Baseline body</p>",
                Parts: [new MimePart("text/plain", null, 13, "parts/fixture-001.txt")],
                Attachments: [],
                IsBodyTruncated: false);
            await store.UpsertMessageAsync(baseline, "raw/fixture-001.eml", CancellationToken.None);
            await store.SaveRawMimeAsync(
                "fixture-001",
                new System.IO.MemoryStream(Encoding.UTF8.GetBytes("From: maya@example.com\r\nTo: work@example.com\r\nSubject: Sender settings baseline\r\n\r\nBaseline body")),
                CancellationToken.None);

            if (!string.IsNullOrWhiteSpace(trustedRemoteSender))
            {
                var remoteMsg = new MailMessage(
                    Summary: new MailMessageSummary(
                        Id: "fixture-remote",
                        AccountId: issued.AccountId,
                        FolderId: "fixture-inbox",
                        From: $"Board Brief <{trustedRemoteSender}>",
                        To: ["work@example.com"],
                        Cc: [],
                        Subject: "Remote image test",
                        BodyPreview: "Remote image body",
                        Date: DateTimeOffset.UtcNow.AddMinutes(-20),
                        IsRead: true,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: "thread-fixture-remote",
                        ProviderMessageId: "102"),
                    PlainTextBody: "Remote image body",
                    HtmlBody: "<p>Remote image</p><img src=\"https://cdn.example.com/board.png\" alt=\"Board\" width=\"640\" height=\"360\">",
                    Parts: [new MimePart("text/plain", null, 17, "parts/fixture-remote.txt")],
                    Attachments: [],
                    IsBodyTruncated: false);
                await store.UpsertMessageAsync(remoteMsg, "raw/fixture-remote.eml", CancellationToken.None);
                await store.SaveRawMimeAsync(
                    "fixture-remote",
                    new System.IO.MemoryStream(Encoding.UTF8.GetBytes(
                        $"From: Board Brief <{trustedRemoteSender}>\r\nTo: work@example.com\r\nSubject: Remote image test\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<p>Remote image</p><img src=\"https://cdn.example.com/board.png\" alt=\"Board\" width=\"640\" height=\"360\">")),
                    CancellationToken.None);
            }

            if (customMessages is not null)
            {
                var offset = 10;
                foreach (var (id, from, body) in customMessages)
                {
                    offset++;
                    var custom = new MailMessage(
                        Summary: new MailMessageSummary(
                            Id: id,
                            AccountId: issued.AccountId,
                            FolderId: "fixture-inbox",
                            From: from,
                            To: ["work@example.com"],
                            Cc: [],
                            Subject: $"Subject {id}",
                            BodyPreview: body,
                            Date: DateTimeOffset.UtcNow.AddMinutes(-20 - offset),
                            IsRead: true,
                            IsFlagged: false,
                            HasAttachments: false,
                            ThreadId: $"thread-{id}",
                            ProviderMessageId: (200 + offset).ToString()),
                        PlainTextBody: body,
                        HtmlBody: $"<p>{body}</p>",
                        Parts: [new MimePart("text/plain", null, body.Length, $"parts/{id}.txt")],
                        Attachments: [],
                        IsBodyTruncated: false);
                    await store.UpsertMessageAsync(custom, $"raw/{id}.eml", CancellationToken.None);
                    await store.SaveRawMimeAsync(
                        id,
                        new System.IO.MemoryStream(Encoding.UTF8.GetBytes($"From: {from}\r\nTo: work@example.com\r\nSubject: Subject {id}\r\n\r\n{body}")),
                        CancellationToken.None);
                }
            }
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            SenderPreferenceService senderPreferenceService,
            IRemoteMessageContentService remoteContentService,
            IBackgroundSyncCoordinator syncCoordinator,
            StatusPresentationActorBinding? statusPresentationActor,
            StatusPresentationHeadlessActor? mcpPresentationHost) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                services.GetRequiredService<ILocalMailStore>(),
                services.GetRequiredService<LocalStoreRecoveryService>(),
                services.GetRequiredService<IMailQueryService>(),
                services.GetRequiredService<IMailCommandService>(),
                services.GetRequiredService<IPersonalInformationService>(),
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
                senderPreferenceService,
                services.GetRequiredService<ContactMergeResolutionStore>(),
                services.GetRequiredService<IcsCalendarService>(),
                services.GetRequiredService<IProviderSetupDiagnosticsService>(),
                syncCoordinator,
                services.GetRequiredService<StartupDataCleaner>(),
                services.GetRequiredService<OnboardingStateStore>(),
                services.GetRequiredService<IAgentAuditStore>(),
                services.GetRequiredService<LocalModelRuntimeService>(),
                remoteMessageContentService: remoteContentService,
                statusPresentationActor: statusPresentationActor,
                mcpPresentationHost: mcpPresentationHost);

        private static async Task<T> ExecuteOnHeadlessActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var submission = host.TrySubmitNormal(() =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
            {
                throw new InvalidOperationException($"Headless presentation actor refused turn: {submission.Admission}.");
            }

            var outcome = await submission.Receipt.Settlement;
            Assert.Equal(StatusActorTurnOutcome.Completed, outcome);
            return await tcs.Task;
        }

        private static byte[] LoadSamplePngBytes()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "src", "Tapal.UI", "Assets", "tapal-bird.png");
                if (File.Exists(candidate))
                {
                    return File.ReadAllBytes(candidate);
                }
            }

            // Minimal valid 1x1 transparent PNG fallback if asset path differs.
            return Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!viewModelDisposed)
                {
                    if (actorMode == ActorMode.LiveUi)
                    {
                        await TestLiveUiDispatcher.InvokeAsync(async () => await ViewModel.DisposeAsync());
                    }
                    else if (Actor is not null)
                    {
                        var tcs = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
                        var submitted = Actor.TrySubmitNormal(() =>
                        {
                            try { tcs.SetResult(ViewModel.DisposeAsync().AsTask()); }
                            catch (Exception ex) { tcs.SetException(ex); }
                        });
                        try
                        {
                            if (submitted.Admission == StatusActorAdmission.Accepted && submitted.Receipt is not null)
                            {
                                await submitted.Receipt.Settlement;
                                await await tcs.Task;
                            }
                            else
                            {
                                await ViewModel.DisposeAsync();
                            }
                        }
                        catch (StatusPresentationAffinityException) when (actorMode == ActorMode.HeadlessMissingMcpHost)
                        {
                        }
                    }
                    else
                    {
                        await ViewModel.DisposeAsync();
                    }
                }
            }
            finally
            {
                await services.DisposeAsync();
                if (Actor is not null)
                {
                    await Actor.CloseAdmission();
                }

                try
                {
                    if (Directory.Exists(rootDirectory))
                    {
                        Directory.Delete(rootDirectory, recursive: true);
                    }
                }
                catch
                {
                }
            }
        }
    }

    private sealed class InterceptingSecretStore(ISecretStore inner, string targetKeyName) : ISecretStore
    {
        private Func<Func<CancellationToken, Task<string?>>, CancellationToken, Task<string?>>? readInterceptor;

        public void SetReadInterceptor(
            Func<Func<CancellationToken, Task<string?>>, CancellationToken, Task<string?>>? interceptor) =>
            Volatile.Write(ref readInterceptor, interceptor);

        public Task SaveAsync(string name, string secret, CancellationToken cancellationToken) =>
            inner.SaveAsync(name, secret, cancellationToken);

        public Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
        {
            if (string.Equals(name, targetKeyName, StringComparison.Ordinal))
            {
                var current = Volatile.Read(ref readInterceptor);
                if (current is not null)
                {
                    return current(ct => inner.ReadAsync(name, ct), cancellationToken);
                }
            }

            return inner.ReadAsync(name, cancellationToken);
        }

        public Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken cancellationToken) =>
            inner.GetOrCreateAsync(name, candidate, cancellationToken);

        public Task DeleteAsync(string name, CancellationToken cancellationToken) =>
            inner.DeleteAsync(name, cancellationToken);
    }

    private sealed class InterceptingPlatformServices(IPlatformServices inner, ISecretStore secretStore)
        : IPlatformServices
    {
        public AppDataPaths Paths => inner.Paths;
        public ISecretStore SecretStore => secretStore;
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

        public Task<NotificationAuthorizationStatus> GetNotificationAuthorizationStatusAsync(CancellationToken cancellationToken) =>
            inner.GetNotificationAuthorizationStatusAsync(cancellationToken);

        public Task<NotificationAuthorizationStatus> RequestNotificationAuthorizationAsync(CancellationToken cancellationToken) =>
            inner.RequestNotificationAuthorizationAsync(cancellationToken);

        public Task<NotificationDeliveryResult> ShowNotificationAsync(NotificationRequest request, CancellationToken cancellationToken) =>
            inner.ShowNotificationAsync(request, cancellationToken);

        public Task<NotificationDeliveryResult> ScheduleNotificationAsync(ScheduledNotificationRequest request, CancellationToken cancellationToken) =>
            inner.ScheduleNotificationAsync(request, cancellationToken);

        public Task<NotificationDeliveryResult> CancelScheduledNotificationsAsync(string identifierPrefix, CancellationToken cancellationToken) =>
            inner.CancelScheduledNotificationsAsync(identifierPrefix, cancellationToken);

        public Task<NotificationScheduleStatus> ProbeScheduledNotificationAsync(string identifier, string? generation, CancellationToken cancellationToken) =>
            inner.ProbeScheduledNotificationAsync(identifier, generation, cancellationToken);

        public Task<NotificationSoundStatus> GetNotificationSoundStatusAsync(CancellationToken cancellationToken) =>
            inner.GetNotificationSoundStatusAsync(cancellationToken);

        public Task<bool> OpenNotificationSoundSettingsAsync(CancellationToken cancellationToken) =>
            inner.OpenNotificationSoundSettingsAsync(cancellationToken);

        public Task<NotificationSoundImportResult> ImportNotificationSoundAsync(Stream source, CancellationToken cancellationToken) =>
            inner.ImportNotificationSoundAsync(source, cancellationToken);

        public Task<NotificationDeliveryResult> SetBadgeCountAsync(int count, CancellationToken cancellationToken) =>
            inner.SetBadgeCountAsync(count, cancellationToken);

        public Task<ExternalUriLaunchResult> OpenExternalUriAsync(Uri uri, CancellationToken cancellationToken) =>
            inner.OpenExternalUriAsync(uri, cancellationToken);

        public Task<LocalFileLaunchResult> OpenLocalFileAsync(string path, CancellationToken cancellationToken) =>
            inner.OpenLocalFileAsync(path, cancellationToken);

        public Task<LocalFileShareResult> ShareExportedFileAsync(string stagedFilePath, string suggestedFileName, string mimeType, CancellationToken cancellationToken) =>
            inner.ShareExportedFileAsync(stagedFilePath, suggestedFileName, mimeType, cancellationToken);
    }

    private sealed class ControlledRemoteMessageContentService : IRemoteMessageContentService
    {
        private Func<RemoteMessageImageSource, CancellationToken, Task<RemoteImageLoadResult>>? handler;

        public void SetHandler(
            Func<RemoteMessageImageSource, CancellationToken, Task<RemoteImageLoadResult>>? nextHandler) =>
            Volatile.Write(ref handler, nextHandler);

        public Task<RemoteImageLoadResult> LoadImageAsync(
            RemoteMessageImageSource source,
            CancellationToken cancellationToken)
        {
            var current = Volatile.Read(ref handler);
            return current is not null
                ? current(source, cancellationToken)
                : Task.FromResult(RemoteImageLoadResult.Failed(source.Host, "Default stub."));
        }
    }

    private sealed class ControlledBackgroundSyncCoordinator : IBackgroundSyncCoordinator
    {
        public IReadOnlyDictionary<string, SyncHealth> AccountHealth { get; } =
            new ConcurrentDictionary<string, SyncHealth>();

        public Task<SyncHealth> SyncAccountAsync(string accountId, CancellationToken cancellationToken) =>
            Task.FromResult(new SyncHealth(SyncHealthState.Connected, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null));

        public Task<IReadOnlyDictionary<string, SyncHealth>> SyncAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, SyncHealth>>(new Dictionary<string, SyncHealth>());

        public Task QuiesceAccountAsync(string accountId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private static class SenderSettingsProbe
    {
        private static readonly BindingFlags NonPublicInstance = BindingFlags.Instance | BindingFlags.NonPublic;

        private static readonly FieldInfo ReadRevisionField = RequireField("senderSettingsReadRevision");
        private static readonly FieldInfo MutationRevisionField = RequireField("senderSettingsMutationRevision");
        private static readonly FieldInfo StatusRevisionField = RequireField("senderSettingsStatusRevision");
        private static readonly FieldInfo ViewNeedsReviewField = RequireField("senderSettingsViewNeedsReview");
        private static readonly FieldInfo PrivateStorageHeldField = RequireField("senderSettingsPrivateStorageHeld");
        private static readonly FieldInfo SnapshotTrustHeldField = RequireField("senderSettingsSnapshotTrustHeld");
        private static readonly FieldInfo TrustedServiceIntentField = RequireField("senderSettingsTrustedServiceIntentRevision");
        private static readonly FieldInfo ProjectionOwnerField = RequireField("senderSettingsProjectionOwner");
        private static readonly FieldInfo RemoteTrustedSendersField = RequireField("remoteContentTrustedSenders");
        private static readonly FieldInfo RemoteAutoImageOperationField = RequireField("remoteAutomaticImageOperation");
        private static readonly FieldInfo VerifiedMailReaderReceiptField = RequireField("verifiedMailReaderReceipt");

        private static readonly PropertyInfo HasVerifiedMailContentPresentationProperty =
            RequireProperty("HasVerifiedMailContentPresentation");

        private static readonly MethodInfo ReloadMethod = RequireMethod("ReloadSenderPreferencesAsync");
        private static readonly MethodInfo MarkReviewMethod = RequireMethod("MarkSenderSettingsViewForReview");
        private static readonly MethodInfo HoldAsyncMethod = RequireMethod("HoldSenderSettingsViewAsync");
        private static readonly MethodInfo ClearReviewMethod = RequireMethod("ClearSenderSettingsViewReview");
        private static readonly MethodInfo CloseOwnershipMethod = RequireMethod("CloseSenderSettingsOwnership");
        private static readonly MethodInfo IsTrustedAutoMethod = RequireMethod("IsRemoteSenderTrustedForAutomaticImages");

        private static FieldInfo RequireField(string name) =>
            typeof(MainWindowViewModel).GetField(name, NonPublicInstance)
            ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, name);

        private static PropertyInfo RequireProperty(string name) =>
            typeof(MainWindowViewModel).GetProperty(name, NonPublicInstance)
            ?? throw new MissingMemberException(typeof(MainWindowViewModel).FullName, name);

        private static MethodInfo RequireMethod(string name) =>
            typeof(MainWindowViewModel).GetMethod(name, NonPublicInstance)
            ?? throw new MissingMethodException(typeof(MainWindowViewModel).FullName, name);

        public static long GetReadRevision(MainWindowViewModel vm) => (long)ReadRevisionField.GetValue(vm)!;
        public static long GetMutationRevision(MainWindowViewModel vm) => (long)MutationRevisionField.GetValue(vm)!;
        public static long GetStatusRevision(MainWindowViewModel vm) => (long)StatusRevisionField.GetValue(vm)!;
        public static bool GetViewNeedsReview(MainWindowViewModel vm) => (bool)ViewNeedsReviewField.GetValue(vm)!;
        public static bool GetPrivateStorageHeld(MainWindowViewModel vm) => (bool)PrivateStorageHeldField.GetValue(vm)!;
        public static int GetSnapshotTrustHeld(MainWindowViewModel vm) => (int)SnapshotTrustHeldField.GetValue(vm)!;
        public static long GetTrustedServiceIntentRevision(MainWindowViewModel vm) => (long)TrustedServiceIntentField.GetValue(vm)!;
        public static long GetProjectionOwner(MainWindowViewModel vm) => (long)ProjectionOwnerField.GetValue(vm)!;
        public static bool HasVerifiedMailContentPresentation(MainWindowViewModel vm) =>
            (bool)HasVerifiedMailContentPresentationProperty.GetValue(vm)!;
        public static object? GetVerifiedMailReaderReceipt(MainWindowViewModel vm) =>
            VerifiedMailReaderReceiptField.GetValue(vm);
        public static bool HasSettledVerifiedReader(MainWindowViewModel vm) =>
            HasVerifiedMailContentPresentation(vm) && GetVerifiedMailReaderReceipt(vm) is not null;
        public static IReadOnlyCollection<string> GetRemoteTrustedSenders(MainWindowViewModel vm) =>
            ((HashSet<string>)RemoteTrustedSendersField.GetValue(vm)!).ToArray();

        public static bool IsAutomaticRemoteImageRevoked(MainWindowViewModel vm)
        {
            var operation = RemoteAutoImageOperationField.GetValue(vm);
            if (operation is null)
            {
                return true;
            }

            var revokedField = operation.GetType().GetField("SenderSettingsRevoked", NonPublicInstance)
                ?? throw new MissingFieldException(operation.GetType().FullName, "SenderSettingsRevoked");
            return (int)revokedField.GetValue(operation)! != 0;
        }

        public static Task GetAutomaticRemoteImageRetirementTask(MainWindowViewModel vm)
        {
            var operation = RemoteAutoImageOperationField.GetValue(vm)
                ?? throw new InvalidOperationException("Expected an active automatic remote image operation.");
            var flightProperty = operation.GetType().GetProperty("Flight", NonPublicInstance)
                ?? throw new MissingMemberException(operation.GetType().FullName, "Flight");
            var flight = flightProperty.GetValue(operation)
                ?? throw new InvalidOperationException("Expected an active automatic remote image flight.");
            var retirementProperty = flight.GetType().GetProperty("Retirement", NonPublicInstance)
                ?? throw new MissingMemberException(flight.GetType().FullName, "Retirement");
            var retirement = (TaskCompletionSource<bool>)retirementProperty.GetValue(flight)!;
            return retirement.Task;
        }

        public static bool IsRemoteSenderTrustedForAutomaticImages(MainWindowViewModel vm, string sender) =>
            (bool)IsTrustedAutoMethod.Invoke(vm, [sender])!;

        public static Task<bool> ReloadAsync(MainWindowViewModel vm, CancellationToken cancellationToken, long? expectedMutation = null)
        {
            try
            {
                return (Task<bool>)ReloadMethod.Invoke(vm, [cancellationToken, expectedMutation])!;
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        public static void MarkForReview(
            MainWindowViewModel vm,
            long? readOwner = null,
            long? mutationOwner = null,
            bool preserveLaterAuthenticatedRead = false,
            Func<bool>? continuation = null)
        {
            try
            {
                MarkReviewMethod.Invoke(vm, [readOwner, mutationOwner, preserveLaterAuthenticatedRead, continuation]);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        public static Task HoldAsync(
            MainWindowViewModel vm,
            long? readOwner = null,
            long? mutationOwner = null,
            bool preserveLaterAuthenticatedRead = false)
        {
            try
            {
                return (Task)HoldAsyncMethod.Invoke(vm, [readOwner, mutationOwner, preserveLaterAuthenticatedRead])!;
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        public static bool ClearReview(MainWindowViewModel vm, long readOwner, Func<bool>? continuation = null)
        {
            try
            {
                return (bool)ClearReviewMethod.Invoke(vm, [readOwner, continuation])!;
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        public static Task CloseOwnership(MainWindowViewModel vm)
        {
            try
            {
                return (Task)CloseOwnershipMethod.Invoke(vm, [])!;
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
