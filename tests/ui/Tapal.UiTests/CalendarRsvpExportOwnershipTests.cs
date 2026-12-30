// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Collections.Specialized;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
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

public sealed class CalendarRsvpExportOwnershipTests
{
    [Fact]
    public async Task Exported_rsvp_replies_create_unique_owner_only_files_across_responses_without_overwriting_or_sending()
    {
        var today = DateTimeOffset.UtcNow;
        var baseStart = new DateTimeOffset(today.Year, today.Month, today.Day, 15, 30, 0, TimeSpan.Zero);
        await CalendarRsvpFixture.RunAsync(async fixture =>
        {
            var startsAt = baseStart;
            var endsAt = startsAt.AddHours(1);
            var invite = new CalendarEvent(
                Id: "evt-rsvp-01",
                ExternalUid: "uid-rsvp-01@example.com",
                Summary: "Architecture Review",
                StartsAt: startsAt,
                EndsAt: endsAt,
                Location: "Studio B",
                OrganizerEmail: "organizer@example.com",
                AttendeeEmails: ["maya@example.com", "alt@example.com"]);

            await fixture.SeedCalendarEventAndAccountAsync(invite);
            await fixture.OpenCalendarAndSelectEventAsync(invite.Id);

            await fixture.OnActorAsync(() =>
            {
                fixture.ViewModel.CalendarRsvpAttendeeEmail = "maya@example.com";
                Assert.True(fixture.ViewModel.CanExportCalendarRsvpReply);
                Assert.True(fixture.ViewModel.CanPrepareCalendarRsvpMailDraft);
            });

            // 1. Accept reply creates the initial owner-only .ics file with complete METHOD:REPLY payload.
            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.ExportSelectedCalendarAcceptReplyCommand.ExecuteAsync(null));

            var exportedFiles = fixture.GetExportedRsvpFiles();
            var firstFile = Assert.Single(exportedFiles);
            Assert.EndsWith("-reply.ics", firstFile, StringComparison.Ordinal);
            Assert.False(firstFile.EndsWith("-reply-2.ics", StringComparison.Ordinal));
            AssertOwnerOnlyUnixPermissions(firstFile);

            var acceptContent = await File.ReadAllTextAsync(firstFile, Encoding.UTF8);
            AssertCompleteReplyIcs(acceptContent, "uid-rsvp-01@example.com", "Architecture Review",
                "organizer@example.com", "maya@example.com", "ACCEPTED");

            // Seed explicit collision sentinel at -reply-2.ics so the next export must create -reply-3.ics
            // without touching either the first export or the pre-existing sentinel file.
            var collisionTwoPath = firstFile[..^4] + "-2.ics";
            const string sentinelMarker = "EXISTING-COLLISION-MARKER-DO-NOT-OVERWRITE";
            await File.WriteAllTextAsync(collisionTwoPath, sentinelMarker, Encoding.UTF8);

            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.ExportSelectedCalendarAcceptReplyCommand.ExecuteAsync(null));

            var filesAfterSecondAccept = fixture.GetExportedRsvpFiles();
            Assert.Equal(3, filesAfterSecondAccept.Length);
            var collisionThreePath = filesAfterSecondAccept.Single(
                path => !string.Equals(path, firstFile, StringComparison.Ordinal) &&
                        !string.Equals(path, collisionTwoPath, StringComparison.Ordinal));
            Assert.EndsWith("-reply-3.ics", collisionThreePath, StringComparison.Ordinal);
            Assert.Equal(acceptContent, await File.ReadAllTextAsync(firstFile, Encoding.UTF8));
            Assert.Equal(sentinelMarker, await File.ReadAllTextAsync(collisionTwoPath, Encoding.UTF8));
            AssertOwnerOnlyUnixPermissions(collisionThreePath);

            // Direct OwnerOnlyFileWriter create-new guard must also reject direct overwrite collisions.
            await Assert.ThrowsAnyAsync<IOException>(() =>
                OwnerOnlyFileWriter.WriteAtomicAsync(
                    collisionTwoPath,
                    static (stream, ct) => stream.WriteAsync("OVERWRITE-ATTEMPT"u8.ToArray(), ct).AsTask(),
                    CancellationToken.None,
                    overwrite: false));
            Assert.Equal(sentinelMarker, await File.ReadAllTextAsync(collisionTwoPath, Encoding.UTF8));

            // 2. Tentative and Decline replies generate complete METHOD:REPLY payloads and zero automatic sends.
            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.ExportSelectedCalendarTentativeReplyCommand.ExecuteAsync(null));
            var tentativeFile = Assert.Single(
                fixture.GetExportedRsvpFiles().Except(filesAfterSecondAccept, StringComparer.Ordinal));
            AssertOwnerOnlyUnixPermissions(tentativeFile);
            AssertCompleteReplyIcs(await File.ReadAllTextAsync(tentativeFile, Encoding.UTF8),
                "uid-rsvp-01@example.com", "Architecture Review",
                "organizer@example.com", "maya@example.com", "TENTATIVE");

            var beforeDecline = fixture.GetExportedRsvpFiles();
            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.ExportSelectedCalendarDeclineReplyCommand.ExecuteAsync(null));
            var declineFile = Assert.Single(
                fixture.GetExportedRsvpFiles().Except(beforeDecline, StringComparer.Ordinal));
            AssertOwnerOnlyUnixPermissions(declineFile);
            AssertCompleteReplyIcs(await File.ReadAllTextAsync(declineFile, Encoding.UTF8),
                "uid-rsvp-01@example.com", "Architecture Review",
                "organizer@example.com", "maya@example.com", "DECLINED");

            await fixture.AssertZeroAutomaticSendAsync();
        });
    }

    [Fact]
    public async Task Exported_rsvp_reply_enforces_finite_byte_limits_refuses_invalid_inputs_and_disposes_cleanly()
    {
        var icsService = new IcsCalendarService();
        var today = DateTimeOffset.UtcNow;
        var startFinite = new DateTimeOffset(today.Year, today.Month, today.Day, 9, 0, 0, TimeSpan.Zero);
        var validInvite = new CalendarEvent(
            Id: "evt-finite-01",
            ExternalUid: "uid-finite-01@example.com",
            Summary: "Budget Boundary",
            StartsAt: startFinite,
            EndsAt: startFinite.AddHours(1),
            Location: null,
            OrganizerEmail: "organizer@example.com",
            AttendeeEmails: ["maya@example.com"]);
        var parsedInvite = new ParsedCalendarInvite(validInvite, "REQUEST", "CONFIRMED", "BEGIN:VCALENDAR\r\nEND:VCALENDAR");
        var validReply = icsService.GenerateReply(
            parsedInvite, "maya@example.com", CalendarInviteResponse.Accept,
            IcsCalendarService.MaximumReplyUtf8Bytes, CancellationToken.None);

        // Tight finite UTF-8 reply limit must refuse oversized replies cleanly.
        Assert.ThrowsAny<Exception>(() => icsService.GenerateReply(
            parsedInvite, "maya@example.com", CalendarInviteResponse.Accept, 128, CancellationToken.None));
        Assert.Throws<ArgumentOutOfRangeException>(() => icsService.GenerateReply(
            parsedInvite, "maya@example.com", CalendarInviteResponse.Accept,
            IcsCalendarService.MaximumReplyUtf8Bytes + 1, CancellationToken.None));

        var validOpId = Guid.NewGuid().ToString("N");
        // Document wrapper enforces exact kind byte ceilings, non-empty 32-hex metadata, stream matching and Dispose.
        using (var doc = CalendarExportDocument.Create(
            validReply, "reply.ics", CalendarExportDocumentKind.Reply, validOpId))
        {
            Assert.Equal("reply.ics", doc.SuggestedFileName);
            Assert.Equal(CalendarExportDocumentKind.Reply, doc.Kind);
            Assert.Equal(validOpId, doc.SourceOperationId);

            await using var stream = new MemoryStream();
            await doc.WriteAsync(stream, CancellationToken.None);
            stream.Position = 0;
            Assert.True(await doc.MatchesAsync(stream, CancellationToken.None));

            await using var tampered = new MemoryStream(Encoding.UTF8.GetBytes(validReply + "\n"));
            Assert.False(await doc.MatchesAsync(tampered, CancellationToken.None));

            doc.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                doc.WriteAsync(new MemoryStream(), CancellationToken.None));
            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                doc.MatchesAsync(new MemoryStream(), CancellationToken.None));
        }

        Assert.Throws<ArgumentException>(() => { _ = CalendarExportDocument.Create(
            validReply, "reply.ics", CalendarExportDocumentKind.Reply, "op-finite-01"); });
        Assert.ThrowsAny<Exception>(() => { _ = CalendarExportDocument.Create(
            new string('A', IcsCalendarService.MaximumReplyUtf8Bytes + 1),
            "too-large.ics", CalendarExportDocumentKind.Reply, Guid.NewGuid().ToString("N")); });
        Assert.ThrowsAny<Exception>(() => { _ = CalendarExportDocument.Create(
            new string('A', IcsCalendarService.MaximumPublishUtf8Bytes + 1),
            "too-large-publish.ics", CalendarExportDocumentKind.Publish, Guid.NewGuid().ToString("N")); });
        Assert.Throws<ArgumentNullException>(() => { _ = CalendarExportDocument.Create(
            null!, "empty.ics", CalendarExportDocumentKind.Reply, Guid.NewGuid().ToString("N")); });
        Assert.Throws<ArgumentException>(() => { _ = CalendarExportDocument.Create(
            validReply, "../bad.ics", CalendarExportDocumentKind.Reply, Guid.NewGuid().ToString("N")); });
        Assert.ThrowsAny<Exception>(() => { _ = CalendarExportDocument.Create(
            validReply, "bad.ics", CalendarExportDocumentKind.Reply, string.Empty); });

        await CalendarRsvpFixture.RunAsync(async fixture =>
        {
            var oversizedInvite = validInvite with
            {
                Id = "evt-oversized-summary",
                Summary = new string('S', 70_000)
            };
            var invalidOrganizerInvite = validInvite with
            {
                Id = "evt-invalid-organizer",
                OrganizerEmail = "organizer\r\n@example.com"
            };
            var validForMalformedAttendee = validInvite with { Id = "evt-bad-attendee" };

            await fixture.SeedCalendarEventAndAccountAsync(invalidOrganizerInvite, validForMalformedAttendee);

            await fixture.OpenCalendarAndSelectEventAsync(invalidOrganizerInvite.Id);
            await fixture.OnActorAsync(() => fixture.ViewModel.CalendarRsvpAttendeeEmail = "maya@example.com");
            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.ExportSelectedCalendarAcceptReplyCommand.ExecuteAsync(null));
            Assert.Empty(fixture.GetExportedRsvpFiles());

            await fixture.OpenCalendarAndSelectEventAsync(validForMalformedAttendee.Id);
            await fixture.OnActorAsync(() => fixture.ViewModel.CalendarRsvpAttendeeEmail = "maya\r\n@example.com");
            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.ExportSelectedCalendarAcceptReplyCommand.ExecuteAsync(null));
            Assert.Empty(fixture.GetExportedRsvpFiles());

            var oversizedException = Assert.Throws<IcsGenerationException>(() => icsService.GenerateReply(
                new ParsedCalendarInvite(oversizedInvite, "REQUEST", "CONFIRMED", "BEGIN:VCALENDAR\r\nEND:VCALENDAR"),
                "maya@example.com",
                CalendarInviteResponse.Accept,
                65_536,
                CancellationToken.None));
            Assert.Equal(IcsGenerationFailureReason.OutputLimitExceeded, oversizedException.Reason);

            await fixture.OnActorAsync(() =>
            {
                fixture.ViewModel.SelectedCalendarEvent = null;
                fixture.ViewModel.CalendarRsvpAttendeeEmail = "maya@example.com";
            });
            await fixture.SeedCalendarEventAndAccountAsync(oversizedInvite);
            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.UseCalendarDayCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
                Assert.DoesNotContain(fixture.ViewModel.CalendarEvents, ev => string.Equals(ev.Id, oversizedInvite.Id, StringComparison.Ordinal)));
            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.ExportSelectedCalendarAcceptReplyCommand.ExecuteAsync(null));
            Assert.Empty(fixture.GetExportedRsvpFiles());

            await fixture.AssertZeroAutomaticSendAsync();
        });
    }

    [Fact]
    public async Task Export_preserves_audit_before_status_order_path_free_copy_observer_isolation_and_selection_ownership()
    {
        await CalendarRsvpFixture.RunAsync(async fixture =>
        {
            var todayStart = DateTimeOffset.UtcNow.Date;
            var firstStart = new DateTimeOffset(todayStart.Year, todayStart.Month, todayStart.Day, 10, 0, 0, TimeSpan.Zero);
            var secondStart = firstStart.AddHours(2);
            var firstEvent = new CalendarEvent(
                Id: "evt-own-01",
                ExternalUid: "uid-own-01@example.com",
                Summary: "First Event",
                StartsAt: firstStart,
                EndsAt: firstStart.AddHours(1),
                Location: null,
                OrganizerEmail: "organizer@example.com",
                AttendeeEmails: ["maya@example.com"]);
            var secondEvent = new CalendarEvent(
                Id: "evt-own-02",
                ExternalUid: "uid-own-02@example.com",
                Summary: "Second Event",
                StartsAt: secondStart,
                EndsAt: secondStart.AddHours(1),
                Location: null,
                OrganizerEmail: "organizer@example.com",
                AttendeeEmails: ["other@example.com"]);

            await fixture.SeedCalendarEventAndAccountAsync(firstEvent, secondEvent);
            await fixture.OpenCalendarAndSelectEventAsync(firstEvent.Id);
            await fixture.OnActorAsync(() => fixture.ViewModel.CalendarRsvpAttendeeEmail = "maya@example.com");

            // 1. Audit entry precedes CalendarRsvpStatus & StatusText updates, and observer failures are contained.
            var trace = new List<string>();
            void OnAuditChanged(object? sender, NotifyCollectionChangedEventArgs e)
            {
                if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is { Count: > 0 })
                {
                    trace.Add("audit");
                    throw new InvalidOperationException("Simulated audit observer failure");
                }
            }
            void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
            {
                if (e.PropertyName is nameof(MainWindowViewModel.CalendarRsvpStatus) or nameof(MainWindowViewModel.StatusText))
                {
                    trace.Add(e.PropertyName);
                    if (e.PropertyName == nameof(MainWindowViewModel.CalendarRsvpStatus))
                    {
                        throw new InvalidOperationException("Simulated status observer failure");
                    }
                }
            }

            await fixture.OnActorAsync(() =>
            {
                fixture.ViewModel.AuditLog.CollectionChanged += OnAuditChanged;
                fixture.ViewModel.PropertyChanged += OnPropertyChanged;
            });
            try
            {
                await fixture.ExecuteCommandOnActorAsync(() =>
                    fixture.ViewModel.ExportSelectedCalendarAcceptReplyCommand.ExecuteAsync(null));
            }
            finally
            {
                await fixture.OnActorAsync(() =>
                {
                    fixture.ViewModel.AuditLog.CollectionChanged -= OnAuditChanged;
                    fixture.ViewModel.PropertyChanged -= OnPropertyChanged;
                });
            }

            Assert.True(trace.Count >= 2);
            Assert.Equal("audit", trace[0]);
            var exported = Assert.Single(fixture.GetExportedRsvpFiles());

            await fixture.OnActorAsync(() =>
            {
                var status = fixture.ViewModel.CalendarRsvpStatus;
                var globalStatus = fixture.ViewModel.StatusText;
                var detail = fixture.ViewModel.CalendarRsvpReplyDetail;
                var label = fixture.ViewModel.CalendarRsvpAccessibilityLabel;
                var latestAudit = fixture.ViewModel.AuditLog.First();

                Assert.Equal("Calendar RSVP reply exported", latestAudit.Action);
                Assert.Contains("not", status, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("sent", status, StringComparison.OrdinalIgnoreCase);
                AssertPathFree(fixture, exported, status, globalStatus, detail, label,
                    latestAudit.DisplayTarget, latestAudit.AccessibilityLabel);
            });

            // 2. Switching selection during AuditLog notification suppresses stale post-audit status overwrite.
            await fixture.OnActorAsync(() => fixture.ViewModel.CalendarRsvpStatus = "Original baseline");
            var switchedDuringAudit = false;
            void SwitchSelectionOnAudit(object? sender, NotifyCollectionChangedEventArgs e)
            {
                if (switchedDuringAudit || e.Action != NotifyCollectionChangedAction.Add) return;
                switchedDuringAudit = true;
                var secondVm = fixture.ViewModel.CalendarEvents.Single(ev => ev.Id == secondEvent.Id);
                fixture.ViewModel.SelectedCalendarEvent = secondVm;
                fixture.ViewModel.CalendarRsvpStatus = "Second review preserved";
                fixture.ViewModel.StatusText = "Second global status preserved";
            }

            await fixture.OnActorAsync(() => fixture.ViewModel.AuditLog.CollectionChanged += SwitchSelectionOnAudit);
            try
            {
                await fixture.ExecuteCommandOnActorAsync(() =>
                    fixture.ViewModel.ExportSelectedCalendarAcceptReplyCommand.ExecuteAsync(null));
            }
            finally
            {
                await fixture.OnActorAsync(() => fixture.ViewModel.AuditLog.CollectionChanged -= SwitchSelectionOnAudit);
            }

            Assert.True(switchedDuringAudit);
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(secondEvent.Id, fixture.ViewModel.SelectedCalendarEvent?.Id);
                Assert.Equal("Second review preserved", fixture.ViewModel.CalendarRsvpStatus);
                Assert.Equal("Second global status preserved", fixture.ViewModel.StatusText);
            });

            await fixture.AssertZeroAutomaticSendAsync();
        });
    }

    [Fact]
    public async Task Calendar_save_document_capture_and_outcome_reporting_enforce_one_shot_operation_id_and_order()
    {
        await CalendarRsvpFixture.RunAsync(async fixture =>
        {
            var todayStart = DateTimeOffset.UtcNow.Date;
            var saveStart = new DateTimeOffset(todayStart.Year, todayStart.Month, todayStart.Day, 12, 0, 0, TimeSpan.Zero);
            var invite = new CalendarEvent(
                Id: "evt-save-01",
                ExternalUid: "uid-save-01@example.com",
                Summary: "Document Save Contract",
                StartsAt: saveStart,
                EndsAt: saveStart.AddHours(1),
                Location: null,
                OrganizerEmail: "organizer@example.com",
                AttendeeEmails: ["maya@example.com"]);

            await fixture.SeedCalendarEventAndAccountAsync(invite);
            await fixture.OpenCalendarAndSelectEventAsync(invite.Id);

            // Publish copy capture + Saved outcome reporting.
            CalendarExportDocument? publishDoc = null;
            await fixture.OnActorAsync(async () =>
            {
                publishDoc = await fixture.ViewModel.CaptureCalendarSaveDocumentAsync(
                    CalendarExportDocumentKind.Publish, CalendarInviteResponse.Accept, CancellationToken.None);
            });
            Assert.NotNull(publishDoc);
            using (publishDoc!)
            {
                Assert.Equal(CalendarExportDocumentKind.Publish, publishDoc.Kind);
                await using var ms = new MemoryStream();
                await publishDoc.WriteAsync(ms, CancellationToken.None);
                ms.Position = 0;
                Assert.True(await publishDoc.MatchesAsync(ms, CancellationToken.None));

                var trace = new List<string>();
                void OnAudit(object? s, NotifyCollectionChangedEventArgs e)
                {
                    if (e.Action == NotifyCollectionChangedAction.Add)
                    {
                        trace.Add("audit");
                        throw new InvalidOperationException("Simulated audit error during save report");
                    }
                }
                void OnChanged(object? s, PropertyChangedEventArgs e)
                {
                    if (e.PropertyName is nameof(MainWindowViewModel.CalendarSaveStatus) or nameof(MainWindowViewModel.StatusText))
                    {
                        trace.Add(e.PropertyName);
                        if (e.PropertyName == nameof(MainWindowViewModel.CalendarSaveStatus))
                        {
                            throw new InvalidOperationException("Simulated CalendarSaveStatus observer error");
                        }
                    }
                }

                await fixture.OnActorAsync(() =>
                {
                    fixture.ViewModel.AuditLog.CollectionChanged += OnAudit;
                    fixture.ViewModel.PropertyChanged += OnChanged;
                    fixture.ViewModel.ReportCalendarSaveResult(CalendarSaveOutcome.Saved, publishDoc.SourceOperationId);
                    fixture.ViewModel.AuditLog.CollectionChanged -= OnAudit;
                    fixture.ViewModel.PropertyChanged -= OnChanged;
                });

                Assert.Equal(["audit", nameof(MainWindowViewModel.CalendarSaveStatus), nameof(MainWindowViewModel.StatusText)], trace);
                await fixture.OnActorAsync(() =>
                {
                    Assert.Contains("No invitation or reply was sent", fixture.ViewModel.CalendarSaveStatus, StringComparison.Ordinal);
                    Assert.Contains("No invitation or reply was sent", fixture.ViewModel.StatusText, StringComparison.Ordinal);

                    // Second report with same operation ID or wrong operation ID must be ignored (one-shot token).
                    var savedStatusBeforeReplay = fixture.ViewModel.CalendarSaveStatus;
                    fixture.ViewModel.ReportCalendarSaveResult(CalendarSaveOutcome.Failed, publishDoc.SourceOperationId);
                    fixture.ViewModel.ReportCalendarSaveResult(CalendarSaveOutcome.Cancelled, "mismatched-operation-id");
                    Assert.Equal(savedStatusBeforeReplay, fixture.ViewModel.CalendarSaveStatus);
                });
            }

            // Reply copy capture + Cancelled / Unavailable / Failed reporting.
            await fixture.OnActorAsync(() => fixture.ViewModel.CalendarRsvpAttendeeEmail = "maya@example.com");
            foreach (var outcome in new[] { CalendarSaveOutcome.Cancelled, CalendarSaveOutcome.Unavailable, CalendarSaveOutcome.Failed })
            {
                CalendarExportDocument? replyDoc = null;
                await fixture.OnActorAsync(async () =>
                {
                    replyDoc = await fixture.ViewModel.CaptureCalendarSaveDocumentAsync(
                        CalendarExportDocumentKind.Reply, CalendarInviteResponse.Tentative, CancellationToken.None);
                });
                Assert.NotNull(replyDoc);
                using (replyDoc!)
                {
                    Assert.Equal(CalendarExportDocumentKind.Reply, replyDoc.Kind);
                    await fixture.OnActorAsync(() =>
                    {
                        fixture.ViewModel.ReportCalendarSaveResult(outcome, replyDoc.SourceOperationId);
                        Assert.False(string.IsNullOrWhiteSpace(fixture.ViewModel.CalendarSaveStatus));
                        AssertPathFree(fixture, fixture.DataDirectory, fixture.ViewModel.CalendarSaveStatus, fixture.ViewModel.StatusText);
                    });
                }
            }

            // Cancelled token before capture returns null and sets no active operation.
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await fixture.OnActorAsync(async () =>
            {
                var doc = await fixture.ViewModel.CaptureCalendarSaveDocumentAsync(
                    CalendarExportDocumentKind.Reply, CalendarInviteResponse.Decline, cancelled.Token);
                Assert.Null(doc);
            });

            await fixture.AssertZeroAutomaticSendAsync();
        });
    }

    private static void AssertCompleteReplyIcs(
        string ics,
        string expectedUid,
        string expectedSummary,
        string expectedOrganizer,
        string expectedAttendee,
        string expectedPartStat)
    {
        Assert.Contains("BEGIN:VCALENDAR", ics, StringComparison.Ordinal);
        Assert.Contains("METHOD:REPLY", ics, StringComparison.Ordinal);
        Assert.Contains("BEGIN:VEVENT", ics, StringComparison.Ordinal);
        Assert.Contains($"UID:{expectedUid}", ics, StringComparison.Ordinal);
        Assert.Contains($"PARTSTAT={expectedPartStat}", ics, StringComparison.Ordinal);
        Assert.Contains(expectedOrganizer, ics, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedAttendee, ics, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedSummary, ics, StringComparison.Ordinal);
        Assert.Contains("END:VEVENT", ics, StringComparison.Ordinal);
        Assert.Contains("END:VCALENDAR", ics, StringComparison.Ordinal);
    }

    private static void AssertOwnerOnlyUnixPermissions(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            var mode = File.GetUnixFileMode(path);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }
    }

    private static void AssertPathFree(CalendarRsvpFixture fixture, string exportedOrRootPath, params string[] texts)
    {
        var exportFileName = Path.GetFileName(exportedOrRootPath);
        foreach (var text in texts)
        {
            Assert.DoesNotContain(fixture.DataDirectory, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(fixture.RsvpExportDirectory, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(exportedOrRootPath, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("calendar-rsvp", text, StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(exportFileName) && exportFileName.EndsWith(".ics", StringComparison.OrdinalIgnoreCase))
            {
                Assert.DoesNotContain(exportFileName, text, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private sealed class CalendarRsvpFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;
        private readonly RecordingSyncProxy syncProxy;

        private CalendarRsvpFixture(
            string rootDirectory,
            string dataDirectory,
            ServiceProvider services,
            MainWindowViewModel viewModel,
            RecordingSyncProxy syncProxy)
        {
            this.rootDirectory = rootDirectory;
            DataDirectory = dataDirectory;
            this.services = services;
            ViewModel = viewModel;
            this.syncProxy = syncProxy;
        }

        public string DataDirectory { get; }
        public string RsvpExportDirectory => Path.Combine(DataDirectory, "exports", "calendar-rsvp");
        public MainWindowViewModel ViewModel { get; }

        public static async Task RunAsync(Func<CalendarRsvpFixture, Task> body)
        {
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-cal-rsvp-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            ServiceProvider? services = null;
            CalendarRsvpFixture? fixture = null;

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

                var store = services.GetRequiredService<ILocalMailStore>();
                await store.InitializeAsync(CancellationToken.None);

                var syncProxy = SyncRecorderProxy.Wrap(services.GetRequiredService<IBackgroundSyncCoordinator>());
                var actorBinding = services.GetRequiredService<StatusPresentationActorBinding>();

                var vm = await TestLiveUiDispatcher.InvokeAsync(() => new MainWindowViewModel(
                    services.GetRequiredService<IShellNavigationService>(),
                    services.GetRequiredService<IPlatformServices>(),
                    store,
                    services.GetRequiredService<LocalStoreRecoveryService>(),
                    store,
                    services.GetRequiredService<IMailCommandService>(),
                    store,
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
                    syncProxy.Proxy,
                    services.GetRequiredService<StartupDataCleaner>(),
                    services.GetRequiredService<OnboardingStateStore>(),
                    services.GetRequiredService<IAgentAuditStore>(),
                    services.GetRequiredService<LocalModelRuntimeService>(),
                    attachmentMemoryService: services.GetRequiredService<IAttachmentMemoryService>(),
                    remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                    statusPresentationActor: actorBinding,
                    localTaskStore: services.GetRequiredService<ILocalTaskStore>()));

                fixture = new CalendarRsvpFixture(rootDirectory, platform.Paths.DataDirectory, services, vm, syncProxy);
                await fixture.InitializeViewModelAsync();
                await body(fixture);
            }
            finally
            {
                if (fixture is not null)
                {
                    try { await fixture.DisposeAsync(); }
                    catch { }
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

        public async Task SeedCalendarEventAndAccountAsync(params CalendarEvent[] events)
        {
            var store = services.GetRequiredService<ILocalMailStore>();
            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            const string accountId = "rsvp-account-01";
            var existingAccounts = await configuration.ListAsync(CancellationToken.None);
            if (!existingAccounts.Any(a => a.AccountId == accountId))
            {
                await using var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
                var draft = new StoredImapSmtpAccount(
                    AccountId: accountId,
                    DisplayName: "Primary Mail",
                    EmailAddress: "maya@example.com",
                    ProviderProfileId: "custom-imap-smtp",
                    ImapHost: "imap.example.com",
                    ImapPort: 993,
                    ImapSecurity: MailTransportSecurity.SslTls,
                    SmtpHost: "smtp.example.com",
                    SmtpPort: 587,
                    SmtpSecurity: MailTransportSecurity.StartTls,
                    AuthenticationKind: MailAuthenticationKind.AppPassword,
                    CredentialUserName: "maya@example.com",
                    SecretName: "secret-rsvp-01",
                    MaxMessagesPerFolder: 100,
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
            }

            await store.UpsertCalendarEventsAsync(events, CancellationToken.None);
        }

        public async Task OpenCalendarAndSelectEventAsync(string eventId)
        {
            await OnActorAsync(() => ViewModel.OpenCalendarCompanionCommand.Execute(null));
            await WaitUntilAsync(() =>
                ViewModel.IsCalendarWorkspaceVisible &&
                !ViewModel.IsCalendarLoadingState &&
                ViewModel.CalendarEvents.Any(ev => string.Equals(ev.Id, eventId, StringComparison.Ordinal)));
            await OnActorAsync(() =>
            {
                ViewModel.SelectedCalendarEvent =
                    ViewModel.CalendarEvents.Single(ev => string.Equals(ev.Id, eventId, StringComparison.Ordinal));
            });
        }

        public string[] GetExportedRsvpFiles() =>
            Directory.Exists(RsvpExportDirectory)
                ? Directory.GetFiles(RsvpExportDirectory, "*.ics", SearchOption.TopDirectoryOnly)
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .ToArray()
                : [];

        public async Task AssertZeroAutomaticSendAsync()
        {
            var store = services.GetRequiredService<ILocalMailStore>();
            var pending = await store.GetPendingOperationsAsync(64, CancellationToken.None);
            var held = await store.ListHeldSendOperationsAsync(64, CancellationToken.None);
            var queued = await store.ListQueuedOperationsAsync(64, CancellationToken.None);

            Assert.Empty(pending);
            Assert.Empty(held);
            Assert.Empty(queued);
            Assert.Equal(0, syncProxy.CallCount);
            await OnActorAsync(() => Assert.False(ViewModel.IsComposerOpen));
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

        private async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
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
                await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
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

    private sealed class RecordingSyncProxy
    {
        private int callCount;
        public RecordingSyncProxy(IBackgroundSyncCoordinator proxy) => Proxy = proxy;
        public IBackgroundSyncCoordinator Proxy { get; }
        public int CallCount => Volatile.Read(ref callCount);
        public void Increment() => Interlocked.Increment(ref callCount);
    }

    private class SyncRecorderProxy : DispatchProxy
    {
        private IBackgroundSyncCoordinator? inner;
        private RecordingSyncProxy? recorder;

        public static RecordingSyncProxy Wrap(IBackgroundSyncCoordinator inner)
        {
            var proxy = Create<IBackgroundSyncCoordinator, SyncRecorderProxy>();
            var wrapper = (SyncRecorderProxy)(object)proxy;
            wrapper.inner = inner;
            wrapper.recorder = new RecordingSyncProxy(proxy);
            return wrapper.recorder;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name is nameof(IBackgroundSyncCoordinator.SyncAccountAsync)
                or nameof(IBackgroundSyncCoordinator.SyncAllAsync))
            {
                recorder?.Increment();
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
    }
}
