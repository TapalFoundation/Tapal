// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Modules.Calendar;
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

public sealed class TaskLinkedJournalEndTests
{
    [Fact]
    public async Task Task_linked_journal_shows_zero_one_many_notes_and_clear_restores_all_entries()
    {
        await TaskJournalFixture.RunAsync(async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
            var journalStore = Assert.IsAssignableFrom<ILocalJournalStore>(
                fixture.Services.GetRequiredService<ILocalMailStore>());
            var today = DateOnly.FromDateTime(DateTime.Today);

            var taskZero = await taskStore.SaveAsync(
                new LocalTaskDraft(null, "Task zero notes", "No linked entries", LocalTaskStatus.Open,
                    CreationOperationId: Guid.NewGuid().ToString("N")),
                CancellationToken.None);
            var taskOne = await taskStore.SaveAsync(
                new LocalTaskDraft(null, "Task one note", "Single linked entry", LocalTaskStatus.Open,
                    CreationOperationId: Guid.NewGuid().ToString("N")),
                CancellationToken.None);
            var taskMany = await taskStore.SaveAsync(
                new LocalTaskDraft(null, "Task many notes", "Multiple linked entries", LocalTaskStatus.Open,
                    CreationOperationId: Guid.NewGuid().ToString("N")),
                CancellationToken.None);

            var noteOne = (await journalStore.CreateJournalEntryAsync(
                Guid.NewGuid().ToString("N"),
                new JournalEntryDraft(today, "Note for task one", "Single task link body"),
                CancellationToken.None)).Entry!;
            var noteManyA = (await journalStore.CreateJournalEntryAsync(
                Guid.NewGuid().ToString("N"),
                new JournalEntryDraft(today, "Note many A", "First multi-linked note"),
                CancellationToken.None)).Entry!;
            var noteManyB = (await journalStore.CreateJournalEntryAsync(
                Guid.NewGuid().ToString("N"),
                new JournalEntryDraft(today, "Note many B", "Second multi-linked note"),
                CancellationToken.None)).Entry!;
            _ = (await journalStore.CreateJournalEntryAsync(
                Guid.NewGuid().ToString("N"),
                new JournalEntryDraft(today, "Unrelated note", "Not linked to any task"),
                CancellationToken.None)).Entry!;

            Assert.Equal(JournalMutationDisposition.Acknowledged,
                (await journalStore.LinkJournalTaskReferenceAsync(
                    noteOne.Version,
                    new JournalTaskReference(LocalTaskReferenceIdentity.TryCapture(taskOne)!),
                    CancellationToken.None)).Disposition);
            Assert.Equal(JournalMutationDisposition.Acknowledged,
                (await journalStore.LinkJournalTaskReferenceAsync(
                    noteManyA.Version,
                    new JournalTaskReference(LocalTaskReferenceIdentity.TryCapture(taskMany)!),
                    CancellationToken.None)).Disposition);
            Assert.Equal(JournalMutationDisposition.Acknowledged,
                (await journalStore.LinkJournalTaskReferenceAsync(
                    noteManyB.Version,
                    new JournalTaskReference(LocalTaskReferenceIdentity.TryCapture(taskMany)!),
                    CancellationToken.None)).Disposition);

            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenTasksCompanionCommand.Execute(null);
                await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
                Assert.True(viewModel.IsTasksWorkspaceVisible);

                viewModel.SelectedLocalTask = viewModel.LocalTasks.Single(item => item.Id == taskZero.Id);
                Assert.True(viewModel.CanFindTaskJournalNotes);
                await viewModel.FindTaskJournalNotesCommand.ExecuteAsync(null);

                Assert.True(viewModel.IsJournalWorkspaceVisible);
                Assert.True(viewModel.HasJournalLinkedSourceQuery);
                Assert.Contains("Task zero notes", viewModel.JournalLinkedSourceQueryCaption, StringComparison.Ordinal);
                Assert.Empty(viewModel.Journal.Entries);

                Assert.True(viewModel.CanClearJournalLinkedSourceQuery);
                await viewModel.ClearJournalLinkedSourceQueryCommand.ExecuteAsync(null);

                Assert.False(viewModel.HasJournalLinkedSourceQuery);
                Assert.Equal(4, viewModel.Journal.Entries.Count);

                viewModel.OpenTasksCompanionCommand.Execute(null);
                await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
                viewModel.SelectedLocalTask = viewModel.LocalTasks.Single(item => item.Id == taskOne.Id);
                await viewModel.FindTaskJournalNotesCommand.ExecuteAsync(null);

                Assert.True(viewModel.IsJournalWorkspaceVisible);
                var single = Assert.Single(viewModel.Journal.Entries);
                Assert.Equal("Note for task one", single.Title);

                viewModel.OpenTasksCompanionCommand.Execute(null);
                await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
                viewModel.SelectedLocalTask = viewModel.LocalTasks.Single(item => item.Id == taskMany.Id);
                await viewModel.FindTaskJournalNotesCommand.ExecuteAsync(null);

                Assert.True(viewModel.IsJournalWorkspaceVisible);
                Assert.Equal(2, viewModel.Journal.Entries.Count);
                Assert.Contains(viewModel.Journal.Entries, row => row.Title == "Note many A");
                Assert.Contains(viewModel.Journal.Entries, row => row.Title == "Note many B");

                await viewModel.ClearJournalLinkedSourceQueryCommand.ExecuteAsync(null);
                Assert.False(viewModel.HasJournalLinkedSourceQuery);
                Assert.Equal(4, viewModel.Journal.Entries.Count);
            });
        });
    }

    [Fact]
    public async Task Task_linked_journal_refuses_deleted_or_recreated_incarnation_and_keeps_foreign_notes_separate()
    {
        await TaskJournalFixture.RunAsync(async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
            var journalStore = Assert.IsAssignableFrom<ILocalJournalStore>(
                fixture.Services.GetRequiredService<ILocalMailStore>());
            var today = DateOnly.FromDateTime(DateTime.Today);

            var original = await taskStore.SaveAsync(
                new LocalTaskDraft(null, "Original task incarnation", "First incarnation", LocalTaskStatus.Open,
                    CreationOperationId: Guid.NewGuid().ToString("N")),
                CancellationToken.None);
            var foreign = await taskStore.SaveAsync(
                new LocalTaskDraft(null, "Foreign sibling task", "Different incarnation", LocalTaskStatus.Open,
                    CreationOperationId: Guid.NewGuid().ToString("N")),
                CancellationToken.None);

            var origNote = (await journalStore.CreateJournalEntryAsync(
                Guid.NewGuid().ToString("N"),
                new JournalEntryDraft(today, "Note for original task", "Original note body"),
                CancellationToken.None)).Entry!;
            var foreignNote = (await journalStore.CreateJournalEntryAsync(
                Guid.NewGuid().ToString("N"),
                new JournalEntryDraft(today, "Note for foreign task", "Foreign note body"),
                CancellationToken.None)).Entry!;

            _ = await journalStore.LinkJournalTaskReferenceAsync(
                origNote.Version,
                new JournalTaskReference(LocalTaskReferenceIdentity.TryCapture(original)!),
                CancellationToken.None);
            _ = await journalStore.LinkJournalTaskReferenceAsync(
                foreignNote.Version,
                new JournalTaskReference(LocalTaskReferenceIdentity.TryCapture(foreign)!),
                CancellationToken.None);

            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenTasksCompanionCommand.Execute(null);
                await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
                var staleRow = viewModel.LocalTasks.Single(item => item.Id == original.Id);
                viewModel.SelectedLocalTask = staleRow;

                await taskStore.DeleteAsync(original.Id, CancellationToken.None);
                var recreated = await taskStore.SaveAsync(
                    new LocalTaskDraft(null, "Original task incarnation", "Recreated incarnation", LocalTaskStatus.Open,
                        CreationOperationId: Guid.NewGuid().ToString("N")),
                    CancellationToken.None);
                Assert.NotEqual(original.TaskIncarnation, recreated.TaskIncarnation);

                await viewModel.FindTaskJournalNotesCommand.ExecuteAsync(null);

                Assert.True(viewModel.IsTasksWorkspaceVisible);
                Assert.False(viewModel.IsJournalWorkspaceVisible);
                Assert.False(viewModel.HasJournalLinkedSourceQuery);

                await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
                viewModel.SelectedLocalTask = viewModel.LocalTasks.Single(item => item.Id == recreated.Id);
                await viewModel.FindTaskJournalNotesCommand.ExecuteAsync(null);

                Assert.True(viewModel.IsJournalWorkspaceVisible);
                Assert.Empty(viewModel.Journal.Entries);

                viewModel.OpenTasksCompanionCommand.Execute(null);
                await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
                viewModel.SelectedLocalTask = viewModel.LocalTasks.Single(item => item.Id == foreign.Id);
                await viewModel.FindTaskJournalNotesCommand.ExecuteAsync(null);

                var singleForeign = Assert.Single(viewModel.Journal.Entries);
                Assert.Equal("Note for foreign task", singleForeign.Title);
            });
        });
    }

    [Fact]
    public async Task Task_linked_journal_preserves_unsaved_journal_and_task_drafts()
    {
        await TaskJournalFixture.RunAsync(async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();

            var savedTask = await taskStore.SaveAsync(
                new LocalTaskDraft(null, "Saved draft check task", "Notes", LocalTaskStatus.Open,
                    CreationOperationId: Guid.NewGuid().ToString("N")),
                CancellationToken.None);

            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenTasksCompanionCommand.Execute(null);
                await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
                viewModel.SelectedLocalTask = viewModel.LocalTasks.Single(item => item.Id == savedTask.Id);

                viewModel.LocalTaskTitle = "Unsaved dirty task draft";
                await viewModel.FindTaskJournalNotesCommand.ExecuteAsync(null);

                Assert.True(viewModel.IsTasksWorkspaceVisible);
                Assert.False(viewModel.IsJournalWorkspaceVisible);
                Assert.Equal("Unsaved dirty task draft", viewModel.LocalTaskTitle);

                viewModel.LocalTaskTitle = "Saved draft check task";
                viewModel.OpenJournalWorkspaceCommand.Execute(null);
                var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
                while ((viewModel.Journal.IsBusy || !viewModel.CanNewJournal) && DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(20);
                }
                if (!viewModel.CanNewJournal && viewModel.CanRefreshJournal)
                {
                    await viewModel.RefreshJournalCommand.ExecuteAsync(null);
                }
                Assert.True(viewModel.CanNewJournal);
                viewModel.NewJournalCommand.Execute(null);
                viewModel.JournalDraftTitle = "Unsaved journal draft";
                viewModel.JournalDraftBody = "Do not discard dirty journal note";

                Assert.False(viewModel.CanFindTaskJournalNotes);
                Assert.Equal("Unsaved journal draft", viewModel.JournalDraftTitle);
                Assert.Equal("Do not discard dirty journal note", viewModel.JournalDraftBody);
            });
        });
    }

    [Fact]
    public async Task Task_linked_journal_pages_large_matches_rechecks_incarnation_on_open_and_leaves_sources_unchanged()
    {
        JournalEntrySnapshot? overrideFreshNote = null;
        string? overrideTargetEntryId = null;

        await TaskJournalProxyFixture.RunAsync(
            seedMailAccount: false,
            onGetJournalEntry: async (inner, entryId, token) =>
            {
                var actual = await inner.GetJournalEntryAsync(entryId, token);
                if (overrideFreshNote is not null && string.Equals(entryId, overrideTargetEntryId, StringComparison.Ordinal))
                {
                    return overrideFreshNote;
                }
                return actual;
            },
            body: async fixture =>
            {
                var vm = fixture.ViewModel;
                var taskStore = fixture.TaskStore;
                var journalStore = fixture.JournalStore;
                var today = DateOnly.FromDateTime(DateTime.Today);

                var task = await taskStore.SaveAsync(
                    new LocalTaskDraft(null, "Paged task", "Task notes stay unchanged", LocalTaskStatus.Open,
                        ReminderAtUtc: DateTimeOffset.UtcNow.AddHours(3),
                        CreationOperationId: Guid.NewGuid().ToString("N")),
                    CancellationToken.None);
                var taskRef = LocalTaskReferenceIdentity.TryCapture(task)!;

                var createdNotes = new List<JournalEntrySnapshot>();
                for (var i = 1; i <= 42; i++)
                {
                    var note = (await journalStore.CreateJournalEntryAsync(
                        Guid.NewGuid().ToString("N"),
                        new JournalEntryDraft(today, $"Paged task note {i:D2}", $"Body {i}"),
                        CancellationToken.None)).Entry!;
                    Assert.Equal(JournalMutationDisposition.Acknowledged,
                        (await journalStore.LinkJournalTaskReferenceAsync(
                            note.Version,
                            new JournalTaskReference(taskRef),
                            CancellationToken.None)).Disposition);
                    createdNotes.Add((await journalStore.GetJournalEntryAsync(note.Entry.Id, CancellationToken.None))!);
                }

                await fixture.OnActorAsync(async () =>
                {
                    vm.OpenTasksCompanionCommand.Execute(null);
                    await vm.SearchLocalTasksCommand.ExecuteAsync(null);
                    vm.SelectedLocalTask = vm.LocalTasks.Single(item => item.Id == task.Id);
                    await vm.FindTaskJournalNotesCommand.ExecuteAsync(null);

                    Assert.True(vm.IsJournalWorkspaceVisible);
                    Assert.Equal(42, vm.Journal.Total);
                    Assert.Equal(40, vm.Journal.Entries.Count);
                    Assert.True(vm.Journal.HasMore);
                    Assert.True(vm.CanNextJournalPage);
                    Assert.False(vm.CanPreviousJournalPage);

                    await vm.NextJournalPageCommand.ExecuteAsync(null);
                    Assert.Equal(40, vm.Journal.Offset);
                    Assert.Equal(2, vm.Journal.Entries.Count);
                    Assert.False(vm.Journal.HasMore);
                    Assert.True(vm.CanPreviousJournalPage);

                    await vm.PreviousJournalPageCommand.ExecuteAsync(null);
                    Assert.Equal(0, vm.Journal.Offset);
                    Assert.Equal(40, vm.Journal.Entries.Count);

                    // Opening an intact entry rechecks incarnation & link and loads draft without changing task/links.
                    var targetRow = vm.Journal.Entries[0];
                    await vm.OpenJournalEntryCommand.ExecuteAsync(targetRow);
                    Assert.True(vm.Journal.EditorOpen);
                    Assert.Equal(targetRow.Title, vm.JournalDraftTitle);
                    Assert.Single(vm.Journal.Sources);

                    await vm.CloseJournalEditorCommand.ExecuteAsync(null);
                    Assert.False(vm.Journal.EditorOpen);

                    // Unlinking the task from the note before Open refuses without opening editor.
                    var rowToUnlink = vm.Journal.Entries[1];
                    var freshBeforeUnlink = (await journalStore.GetJournalEntryAsync(rowToUnlink.Original.Entry.Id, CancellationToken.None))!;
                    var linkId = Assert.Single(freshBeforeUnlink.Links).Id;
                    Assert.Equal(JournalMutationDisposition.Acknowledged,
                        (await journalStore.UnlinkJournalSourceAsync(freshBeforeUnlink.Version, linkId, CancellationToken.None)).Disposition);

                    await vm.OpenJournalEntryCommand.ExecuteAsync(rowToUnlink);
                    Assert.False(vm.Journal.EditorOpen);
                    Assert.Equal(vm.ShellLocalization["journal.linked-notes-changed"].Text, vm.Journal.Status);

                    // Mismatched note incarnation during Open recheck refuses with source-unavailable.
                    var rowToMismatch = vm.Journal.Entries[2];
                    overrideTargetEntryId = rowToMismatch.Original.Entry.Id;
                    var wrongIncarnation = new string('f', 32);
                    overrideFreshNote = rowToMismatch.Original with
                    {
                        Version = rowToMismatch.Original.Version with { Incarnation = wrongIncarnation },
                        Entry = rowToMismatch.Original.Entry with { Incarnation = wrongIncarnation }
                    };
                    await vm.OpenJournalEntryCommand.ExecuteAsync(rowToMismatch);
                    overrideFreshNote = null;
                    overrideTargetEntryId = null;

                    Assert.False(vm.Journal.EditorOpen);
                    Assert.Equal(vm.ShellLocalization["journal.source-unavailable"].Text, vm.Journal.Status);
                });

                var taskAfter = await taskStore.GetAsync(task.Id, CancellationToken.None);
                Assert.Equal(task, taskAfter);
                var noteAfter = await journalStore.GetJournalEntryAsync(createdNotes[0].Entry.Id, CancellationToken.None);
                Assert.Equal(createdNotes[0].Version, noteAfter!.Version);
                Assert.Equal(createdNotes[0].Links.Count, noteAfter.Links.Count);
            });
    }

    [Fact]
    public async Task Calendar_event_linked_journal_finds_zero_one_many_paged_notes_rechecks_on_open_and_keeps_day_journal_date_only()
    {
        await TaskJournalProxyFixture.RunAsync(seedMailAccount: false, body: async fixture =>
        {
            var vm = fixture.ViewModel;
            var store = fixture.InnerStore;
            var journalStore = fixture.JournalStore;
            var today = DateOnly.FromDateTime(DateTime.Today);
            var anchor = DateTimeOffset.UtcNow;

            await store.UpsertCalendarEventsAsync(
                [
                    new CalendarEvent("evt-cal-zero", null, "Event zero notes", anchor.AddHours(1), anchor.AddHours(2), null, null, []),
                    new CalendarEvent("evt-cal-one", null, "Event one note", anchor.AddHours(3), anchor.AddHours(4), null, null, []),
                    new CalendarEvent("evt-cal-many", null, "Event many notes", anchor.AddHours(5), anchor.AddHours(6), null, null, [])
                ],
                CancellationToken.None);

            var calRead = await store.ReadCalendarOccurrenceSourcesAsync(
                new CalendarOccurrenceSourceScope(CalendarOccurrenceAccountScope.AllAccounts, [], true),
                CalendarSourceReadLimits.Default,
                CancellationToken.None);
            var epoch = calRead.Snapshot!.DatabaseEpoch!;
            var oneVer = calRead.Snapshot.RowVersions!.Single(v => v.EventId == "evt-cal-one");
            var manyVer = calRead.Snapshot.RowVersions!.Single(v => v.EventId == "evt-cal-many");

            var noteOne = (await journalStore.CreateJournalEntryAsync(
                Guid.NewGuid().ToString("N"),
                new JournalEntryDraft(today, "Calendar note single", "Single event body"),
                CancellationToken.None)).Entry!;
            Assert.Equal(JournalMutationDisposition.Acknowledged,
                (await journalStore.LinkJournalSourceAsync(
                    noteOne.Version,
                    new JournalCalendarReference(epoch, oneVer.EventId, oneVer.Incarnation),
                    CancellationToken.None)).Disposition);

            for (var i = 1; i <= 42; i++)
            {
                var n = (await journalStore.CreateJournalEntryAsync(
                    Guid.NewGuid().ToString("N"),
                    new JournalEntryDraft(today, $"Calendar paged note {i:D2}", $"Body {i}"),
                    CancellationToken.None)).Entry!;
                Assert.Equal(JournalMutationDisposition.Acknowledged,
                    (await journalStore.LinkJournalSourceAsync(
                        n.Version,
                        new JournalCalendarReference(epoch, manyVer.EventId, manyVer.Incarnation),
                        CancellationToken.None)).Disposition);
            }

            await fixture.OnActorAsync(async () =>
            {
                // Zero linked notes.
                await fixture.OpenCalendarAgendaReadyAsync();
                vm.SelectedCalendarEvent = vm.CalendarEvents.Single(e => e.Id == "evt-cal-zero");
                await vm.ChooseJournalCalendarPreviewCommand.ExecuteAsync(vm.CalendarWorkspaceSnapshot);
                await WaitUntilAsync(() => !vm.Journal.IsBusy && vm.CanFindJournalCalendarNotes);
                Assert.True(vm.IsJournalWorkspaceVisible);
                Assert.True(vm.HasJournalCalendarPreview);
                Assert.True(vm.IsJournalCalendarPreviewCurrent);
                Assert.True(vm.CanFindJournalCalendarNotes);
                await vm.FindJournalCalendarNotesCommand.ExecuteAsync(null);
                Assert.True(vm.HasJournalLinkedSourceQuery);
                Assert.Equal(0, vm.Journal.Total);
                Assert.Empty(vm.Journal.Entries);

                // One linked note.
                await fixture.OpenCalendarAgendaReadyAsync();
                vm.SelectedCalendarEvent = vm.CalendarEvents.Single(e => e.Id == "evt-cal-one");
                await vm.ChooseJournalCalendarPreviewCommand.ExecuteAsync(vm.CalendarWorkspaceSnapshot);
                await WaitUntilAsync(() => !vm.Journal.IsBusy);
                await vm.FindJournalCalendarNotesCommand.ExecuteAsync(null);
                Assert.Equal(1, vm.Journal.Total);
                Assert.Equal("Calendar note single", Assert.Single(vm.Journal.Entries).Title);

                // Many (>40) linked notes + paging + Open recheck.
                await fixture.OpenCalendarAgendaReadyAsync();
                vm.SelectedCalendarEvent = vm.CalendarEvents.Single(e => e.Id == "evt-cal-many");
                await vm.ChooseJournalCalendarPreviewCommand.ExecuteAsync(vm.CalendarWorkspaceSnapshot);
                await WaitUntilAsync(() => !vm.Journal.IsBusy);
                await vm.FindJournalCalendarNotesCommand.ExecuteAsync(null);
                Assert.Equal(42, vm.Journal.Total);
                Assert.Equal(40, vm.Journal.Entries.Count);
                Assert.True(vm.Journal.HasMore);
                await vm.NextJournalPageCommand.ExecuteAsync(null);
                Assert.Equal(2, vm.Journal.Entries.Count);
                await vm.PreviousJournalPageCommand.ExecuteAsync(null);
                Assert.Equal(40, vm.Journal.Entries.Count);

                // Open intact row -> opens editor.
                var intactRow = vm.Journal.Entries[0];
                await vm.OpenJournalEntryCommand.ExecuteAsync(intactRow);
                Assert.True(vm.Journal.EditorOpen);
                Assert.Equal(intactRow.Title, vm.JournalDraftTitle);
                await vm.CloseJournalEditorCommand.ExecuteAsync(null);

                // Unlink another row directly in store -> Open refuses without loading editor.
                var staleRow = vm.Journal.Entries[1];
                var fresh = (await journalStore.GetJournalEntryAsync(staleRow.Original.Entry.Id, CancellationToken.None))!;
                await journalStore.UnlinkJournalSourceAsync(fresh.Version, Assert.Single(fresh.Links).Id, CancellationToken.None);
                await vm.OpenJournalEntryCommand.ExecuteAsync(staleRow);
                Assert.False(vm.Journal.EditorOpen);
                Assert.Equal(vm.ShellLocalization["journal.linked-notes-changed"].Text, vm.Journal.Status);

                // Existing Calendar day -> Journal stays civil-date-only (no LinkedCalendar filter).
                await fixture.OpenCalendarDayReadyAsync();
                await vm.OpenCalendarDayJournalCommand.ExecuteAsync(vm.CalendarWorkspaceSnapshot);
                Assert.True(vm.IsJournalWorkspaceVisible);
                Assert.False(vm.HasJournalLinkedSourceQuery);
                Assert.Null(vm.Journal.AppliedQuery?.LinkedCalendar);
                Assert.Equal(today, vm.Journal.AppliedQuery?.FromInclusive);
                Assert.Equal(today, vm.Journal.AppliedQuery?.ThroughInclusive);
            });

            var eventsAfter = await store.ListCalendarEventsAsync(
                new CalendarEventQuery(null, null, null),
                new PageRequest(0, 20),
                CancellationToken.None);
            Assert.Equal(3, eventsAfter.Total);
        });
    }

    [Fact]
    public async Task Mail_linked_journal_finds_zero_one_many_paged_notes_and_rechecks_on_open()
    {
        await TaskJournalProxyFixture.RunAsync(seedMailAccount: true, body: async fixture =>
        {
            var vm = fixture.ViewModel;
            var store = fixture.InnerStore;
            var journalStore = fixture.JournalStore;
            var today = DateOnly.FromDateTime(DateTime.Today);

            var epoch = (await journalStore.ReadJournalRangeAsync(new JournalQuery(), new PageRequest(0, 1), CancellationToken.None)).DatabaseEpoch;
            var account = Assert.Single(await store.ListAccountsAsync(CancellationToken.None));
            var msg1 = (await store.ReadMessageAsync("fixture-001", CancellationToken.None))!;
            var msg2 = (await store.ReadMessageAsync("fixture-002", CancellationToken.None))!;

            var mail1Ref = new JournalMailReference(epoch, new MailSourceLifetimeClaim(account.Id, account.AccountIncarnationId!, msg1.Summary.Id, msg1.Summary.LocalIncarnationToken!));
            var mail2Ref = new JournalMailReference(epoch, new MailSourceLifetimeClaim(account.Id, account.AccountIncarnationId!, msg2.Summary.Id, msg2.Summary.LocalIncarnationToken!));

            var noteTwo = (await journalStore.CreateJournalEntryAsync(
                Guid.NewGuid().ToString("N"),
                new JournalEntryDraft(today, "Mail note single", "Single mail note body"),
                CancellationToken.None)).Entry!;
            Assert.Equal(JournalMutationDisposition.Acknowledged,
                (await journalStore.LinkJournalSourceAsync(noteTwo.Version, mail2Ref, CancellationToken.None)).Disposition);

            for (var i = 1; i <= 42; i++)
            {
                var n = (await journalStore.CreateJournalEntryAsync(
                    Guid.NewGuid().ToString("N"),
                    new JournalEntryDraft(today, $"Mail paged note {i:D2}", $"Mail body {i}"),
                    CancellationToken.None)).Entry!;
                Assert.Equal(JournalMutationDisposition.Acknowledged,
                    (await journalStore.LinkJournalSourceAsync(n.Version, mail1Ref, CancellationToken.None)).Disposition);
            }

            await fixture.OnActorAsync(async () =>
            {
                await WaitUntilAsync(() => vm.HasRealAccounts && vm.MailLoading.IsReady && vm.Messages.Count == 3);

                // Select fixture-003 (zero linked notes).
                vm.SelectedMessage = vm.Messages.Single(m => m.Id == "fixture-003");
                vm.OpenJournalWorkspaceCommand.Execute(null);
                await WaitUntilAsync(() => !vm.Journal.IsBusy && vm.CanFindJournalMailNotes);
                await vm.FindJournalMailNotesCommand.ExecuteAsync(null);
                Assert.True(vm.HasJournalLinkedSourceQuery);
                Assert.Equal(0, vm.Journal.Total);
                Assert.Empty(vm.Journal.Entries);

                // Select fixture-002 (one linked note).
                vm.OpenMailWorkspaceCommand.Execute(null);
                vm.SelectedMessage = vm.Messages.Single(m => m.Id == "fixture-002");
                vm.OpenJournalWorkspaceCommand.Execute(null);
                await WaitUntilAsync(() => !vm.Journal.IsBusy && vm.CanFindJournalMailNotes);
                await vm.FindJournalMailNotesCommand.ExecuteAsync(null);
                Assert.Equal(1, vm.Journal.Total);
                Assert.Equal("Mail note single", Assert.Single(vm.Journal.Entries).Title);

                // Select fixture-001 (42 linked notes -> paging + Open recheck).
                vm.OpenMailWorkspaceCommand.Execute(null);
                vm.SelectedMessage = vm.Messages.Single(m => m.Id == "fixture-001");
                vm.OpenJournalWorkspaceCommand.Execute(null);
                await WaitUntilAsync(() => !vm.Journal.IsBusy && vm.CanFindJournalMailNotes);
                await vm.FindJournalMailNotesCommand.ExecuteAsync(null);
                Assert.Equal(42, vm.Journal.Total);
                Assert.Equal(40, vm.Journal.Entries.Count);
                Assert.True(vm.Journal.HasMore);
                await vm.NextJournalPageCommand.ExecuteAsync(null);
                Assert.Equal(2, vm.Journal.Entries.Count);
                await vm.PreviousJournalPageCommand.ExecuteAsync(null);
                Assert.Equal(40, vm.Journal.Entries.Count);

                var intactRow = vm.Journal.Entries[0];
                await vm.OpenJournalEntryCommand.ExecuteAsync(intactRow);
                Assert.True(vm.Journal.EditorOpen);
                Assert.Equal(intactRow.Title, vm.JournalDraftTitle);
                await vm.CloseJournalEditorCommand.ExecuteAsync(null);

                // Unlink another note before Open -> refuses without opening editor.
                var unlinkedRow = vm.Journal.Entries[1];
                var fresh = (await journalStore.GetJournalEntryAsync(unlinkedRow.Original.Entry.Id, CancellationToken.None))!;
                await journalStore.UnlinkJournalSourceAsync(fresh.Version, Assert.Single(fresh.Links).Id, CancellationToken.None);
                await vm.OpenJournalEntryCommand.ExecuteAsync(unlinkedRow);
                Assert.False(vm.Journal.EditorOpen);
                Assert.Equal(vm.ShellLocalization["journal.linked-notes-changed"].Text, vm.Journal.Status);
            });

            var msgAfter = await store.ReadMessageAsync("fixture-001", CancellationToken.None);
            Assert.NotNull(msgAfter);
            Assert.Equal(msg1.Summary.LocalIncarnationToken, msgAfter!.Summary.LocalIncarnationToken);
        });
    }

    [Fact]
    public async Task Linked_journal_refuses_foreign_incarnation_legacy_task_and_retains_historical_links_across_task_calendar_mail()
    {
        var stripNextTaskIncarnation = false;

        await TaskJournalProxyFixture.RunAsync(
            seedMailAccount: true,
            onTaskSearch: async (inner, query, page, token) =>
            {
                var result = await inner.SearchAsync(query, page, token);
                if (stripNextTaskIncarnation)
                {
                    stripNextTaskIncarnation = false;
                    var legacyItems = result.Items.Select(item => item with
                    {
                        TaskStoreIncarnationId = null,
                        TaskIncarnation = null
                    }).ToArray();
                    return new PageResult<LocalTaskItem>(legacyItems, result.Offset, result.Limit, result.Total, result.HasMore);
                }
                return result;
            },
            body: async fixture =>
            {
                var vm = fixture.ViewModel;
                var store = fixture.InnerStore;
                var taskStore = fixture.InnerTaskStore;
                var journalStore = fixture.JournalStore;
                var today = DateOnly.FromDateTime(DateTime.Today);
                var foreignEpoch = new string('a', 32);

                // 1. Task: legacy task (null incarnation) refuses CanFindTaskJournalNotes; foreign store incarnation never matches;
                //    historical saved task link remains intact on note even when task is missing.
                var realTask = await taskStore.SaveAsync(
                    new LocalTaskDraft(null, "Real current task", "Current", LocalTaskStatus.Open,
                        CreationOperationId: Guid.NewGuid().ToString("N")),
                    CancellationToken.None);
                var foreignStoreTaskRef = new LocalTaskReference(new string('b', 32), realTask.Id, realTask.TaskIncarnation!.Value);
                var foreignTaskNote = (await journalStore.CreateJournalEntryAsync(
                    Guid.NewGuid().ToString("N"),
                    new JournalEntryDraft(today, "Foreign store task note", "Must not match current task"),
                    CancellationToken.None)).Entry!;
                await journalStore.LinkJournalTaskReferenceAsync(
                    foreignTaskNote.Version,
                    new JournalTaskReference(foreignStoreTaskRef),
                    CancellationToken.None);

                await fixture.OnActorAsync(async () =>
                {
                    vm.OpenTasksCompanionCommand.Execute(null);
                    stripNextTaskIncarnation = true;
                    await vm.SearchLocalTasksCommand.ExecuteAsync(null);
                    vm.SelectedLocalTask = Assert.Single(vm.LocalTasks);
                    Assert.False(vm.CanFindTaskJournalNotes);

                    await vm.SearchLocalTasksCommand.ExecuteAsync(null);
                    vm.SelectedLocalTask = Assert.Single(vm.LocalTasks);
                    Assert.True(vm.CanFindTaskJournalNotes);
                    await vm.FindTaskJournalNotesCommand.ExecuteAsync(null);
                    Assert.Empty(vm.Journal.Entries); // Foreign store task note is never bound to realTask!
                });

                // 2. Calendar: recurring occurrences share series reference; detached exception keeps its own identity;
                //    deleted/reincarnated/foreign-profile refuse Find; retained filter works historically after event deletion.
                var seriesBase = DateTimeOffset.UtcNow.AddHours(2);
                var seriesMaster = new CalendarEvent(
                    "evt-series-master",
                    "uid-series-master",
                    "Daily recurring sync",
                    seriesBase,
                    seriesBase.AddHours(1),
                    null,
                    null,
                    [],
                    RecurrenceRule: "FREQ=DAILY;COUNT=3");
                var detachedException = new CalendarEvent(
                    "evt-detached-exc",
                    "uid-series-master",
                    "Detached edited occurrence",
                    seriesBase.AddDays(1).AddHours(2),
                    seriesBase.AddDays(1).AddHours(3),
                    null,
                    null,
                    [],
                    RecurrenceParentId: "evt-series-master",
                    RecurrenceOriginalStartsAt: seriesBase.AddDays(1),
                    RecurrenceExceptionKind: "Edited");
                var toDeleteEvent = new CalendarEvent(
                    "evt-cal-delete",
                    null,
                    "Soon deleted event",
                    seriesBase.AddDays(4),
                    seriesBase.AddDays(4).AddHours(1),
                    null,
                    null,
                    []);

                await store.UpsertCalendarEventsAsync([seriesMaster, detachedException, toDeleteEvent], CancellationToken.None);

                var calRead = await store.ReadCalendarOccurrenceSourcesAsync(
                    new CalendarOccurrenceSourceScope(CalendarOccurrenceAccountScope.AllAccounts, [], true),
                    CalendarSourceReadLimits.Default,
                    CancellationToken.None);
                var epoch = calRead.Snapshot!.DatabaseEpoch!;
                var masterVer = calRead.Snapshot.RowVersions!.Single(v => v.EventId == "evt-series-master");
                var detachedVer = calRead.Snapshot.RowVersions!.Single(v => v.EventId == "evt-detached-exc");

                var seriesNote = (await journalStore.CreateJournalEntryAsync(
                    Guid.NewGuid().ToString("N"),
                    new JournalEntryDraft(today, "Series shared note", "Shared across series occurrences"),
                    CancellationToken.None)).Entry!;
                await journalStore.LinkJournalSourceAsync(
                    seriesNote.Version,
                    new JournalCalendarReference(epoch, masterVer.EventId, masterVer.Incarnation),
                    CancellationToken.None);

                var detachedNote = (await journalStore.CreateJournalEntryAsync(
                    Guid.NewGuid().ToString("N"),
                    new JournalEntryDraft(today, "Detached exception note", "Belongs only to detached exception"),
                    CancellationToken.None)).Entry!;
                await journalStore.LinkJournalSourceAsync(
                    detachedNote.Version,
                    new JournalCalendarReference(epoch, detachedVer.EventId, detachedVer.Incarnation),
                    CancellationToken.None);

                var foreignCalNote = (await journalStore.CreateJournalEntryAsync(
                    Guid.NewGuid().ToString("N"),
                    new JournalEntryDraft(today, "Foreign epoch calendar note", "Foreign profile"),
                    CancellationToken.None)).Entry!;
                await journalStore.LinkJournalSourceAsync(
                    foreignCalNote.Version,
                    new JournalCalendarReference(foreignEpoch, masterVer.EventId, masterVer.Incarnation),
                    CancellationToken.None);

                await fixture.OnActorAsync(async () =>
                {
                    await fixture.OpenCalendarAgendaReadyAsync();
                    var seriesOccurrences = vm.CalendarEvents
                        .Where(e => e.Id == "evt-series-master")
                        .OrderBy(e => e.OccurrenceStartsAt)
                        .ToArray();
                    Assert.Equal(2, seriesOccurrences.Length); // Day 0 and Day 2 (Day 1 is overridden by detached exception)

                    // First occurrence -> finds seriesNote (not detachedNote or foreignCalNote).
                    vm.SelectedCalendarEvent = seriesOccurrences[0];
                    await vm.ChooseJournalCalendarPreviewCommand.ExecuteAsync(vm.CalendarWorkspaceSnapshot);
                    await WaitUntilAsync(() => !vm.Journal.IsBusy);
                    await vm.FindJournalCalendarNotesCommand.ExecuteAsync(null);
                    Assert.Equal("Series shared note", Assert.Single(vm.Journal.Entries).Title);

                    // Later occurrence of same series -> shares series reference -> finds seriesNote too.
                    await fixture.OpenCalendarAgendaReadyAsync();
                    vm.SelectedCalendarEvent = vm.CalendarEvents
                        .Where(e => e.Id == "evt-series-master")
                        .OrderBy(e => e.OccurrenceStartsAt)
                        .Last();
                    await vm.ChooseJournalCalendarPreviewCommand.ExecuteAsync(vm.CalendarWorkspaceSnapshot);
                    await WaitUntilAsync(() => !vm.Journal.IsBusy);
                    await vm.FindJournalCalendarNotesCommand.ExecuteAsync(null);
                    Assert.Equal("Series shared note", Assert.Single(vm.Journal.Entries).Title);

                    // Detached exception -> keeps its own event identity -> finds only detachedNote.
                    await fixture.OpenCalendarAgendaReadyAsync();
                    vm.SelectedCalendarEvent = vm.CalendarEvents.Single(e => e.Id == "evt-detached-exc");
                    await vm.ChooseJournalCalendarPreviewCommand.ExecuteAsync(vm.CalendarWorkspaceSnapshot);
                    await WaitUntilAsync(() => !vm.Journal.IsBusy);
                    await vm.FindJournalCalendarNotesCommand.ExecuteAsync(null);
                    Assert.Equal("Detached exception note", Assert.Single(vm.Journal.Entries).Title);
                    await vm.ClearJournalLinkedSourceQueryCommand.ExecuteAsync(null);

                    // Deleting captured event before Find refuses with calendar-notes-unavailable without rebinding.
                    await fixture.OpenCalendarAgendaReadyAsync();
                    vm.SelectedCalendarEvent = vm.CalendarEvents.Single(e => e.Id == "evt-cal-delete");
                    await vm.ChooseJournalCalendarPreviewCommand.ExecuteAsync(vm.CalendarWorkspaceSnapshot);
                    await WaitUntilAsync(() => !vm.Journal.IsBusy);
                    await store.DeleteCalendarEventAsync("evt-cal-delete", CancellationToken.None);
                    await vm.FindJournalCalendarNotesCommand.ExecuteAsync(null);
                    Assert.Equal(vm.ShellLocalization["journal.calendar-notes-unavailable"].Text, vm.Journal.Status);
                    Assert.False(vm.HasJournalLinkedSourceQuery);

                    // After initiation, deleting the event keeps the retained filter working over historical links.
                    await fixture.OpenCalendarAgendaReadyAsync();
                    vm.SelectedCalendarEvent = vm.CalendarEvents.First(e => e.Id == "evt-series-master");
                    await vm.ChooseJournalCalendarPreviewCommand.ExecuteAsync(vm.CalendarWorkspaceSnapshot);
                    await WaitUntilAsync(() => !vm.Journal.IsBusy);
                    await vm.FindJournalCalendarNotesCommand.ExecuteAsync(null);
                    Assert.Equal("Series shared note", Assert.Single(vm.Journal.Entries).Title);

                    await store.DeleteCalendarEventAsync("evt-series-master", CancellationToken.None);
                    await vm.RefreshJournalCommand.ExecuteAsync(null);
                    Assert.Equal("Series shared note", Assert.Single(vm.Journal.Entries).Title);

                    // Reincarnate evt-series-master (delete already committed above, now re-upsert with same Id -> new Incarnation):
                    // saved seriesNote link remains pinned to old incarnation and does NOT rebind to the reincarnated row.
                    await store.UpsertCalendarEventsAsync([seriesMaster with { Summary = "Reincarnated series master" }], CancellationToken.None);
                    var calReadReincarnated = await store.ReadCalendarOccurrenceSourcesAsync(
                        new CalendarOccurrenceSourceScope(CalendarOccurrenceAccountScope.AllAccounts, [], true),
                        CalendarSourceReadLimits.Default,
                        CancellationToken.None);
                    var reincarnatedCalVer = calReadReincarnated.Snapshot!.RowVersions!.Single(v => v.EventId == "evt-series-master");
                    Assert.NotEqual(masterVer.Incarnation, reincarnatedCalVer.Incarnation);

                    await vm.ClearJournalLinkedSourceQueryCommand.ExecuteAsync(null);
                    await fixture.OpenCalendarAgendaReadyAsync();
                    vm.SelectedCalendarEvent = vm.CalendarEvents.First(e => e.Id == "evt-series-master");
                    await vm.ChooseJournalCalendarPreviewCommand.ExecuteAsync(vm.CalendarWorkspaceSnapshot);
                    await WaitUntilAsync(() => !vm.Journal.IsBusy);
                    await vm.FindJournalCalendarNotesCommand.ExecuteAsync(null);
                    Assert.Empty(vm.Journal.Entries);

                    await vm.ClearJournalLinkedSourceQueryCommand.ExecuteAsync(null);
                    var preservedCalRow = vm.Journal.Entries.Single(e => e.Original.Entry.Id == seriesNote.Entry.Id);
                    await vm.OpenJournalEntryCommand.ExecuteAsync(preservedCalRow);
                    var calSourceRow = Assert.Single(vm.Journal.Sources);
                    await vm.OpenJournalSourceCommand.ExecuteAsync(calSourceRow);
                    Assert.Equal(vm.ShellLocalization["journal.source-unavailable"].Text, vm.Journal.Status);
                    await vm.CloseJournalEditorCommand.ExecuteAsync(null);
                });

                // 3. Mail: foreign-profile / reincarnated / deleted mail cannot rebind saved links;
                //    historical saved link remains intact and filter stays historical after deletion.
                var account = Assert.Single(await store.ListAccountsAsync(CancellationToken.None));
                var msg1 = (await store.ReadMessageAsync("fixture-001", CancellationToken.None))!;
                var msg2 = (await store.ReadMessageAsync("fixture-002", CancellationToken.None))!;
                var originalMail1Ref = new JournalMailReference(epoch, new MailSourceLifetimeClaim(account.Id, account.AccountIncarnationId!, msg1.Summary.Id, msg1.Summary.LocalIncarnationToken!));
                var foreignMailRef = new JournalMailReference(foreignEpoch, new MailSourceLifetimeClaim(account.Id, account.AccountIncarnationId!, msg2.Summary.Id, msg2.Summary.LocalIncarnationToken!));

                var mail1Note = (await journalStore.CreateJournalEntryAsync(
                    Guid.NewGuid().ToString("N"),
                    new JournalEntryDraft(today, "Mail original incarnation note", "Must stay bound to old token"),
                    CancellationToken.None)).Entry!;
                await journalStore.LinkJournalSourceAsync(mail1Note.Version, originalMail1Ref, CancellationToken.None);

                var mail2Note = (await journalStore.CreateJournalEntryAsync(
                    Guid.NewGuid().ToString("N"),
                    new JournalEntryDraft(today, "Mail two historical note", "Survives deletion once filtered"),
                    CancellationToken.None)).Entry!;
                var mail2Ref = new JournalMailReference(epoch, new MailSourceLifetimeClaim(account.Id, account.AccountIncarnationId!, msg2.Summary.Id, msg2.Summary.LocalIncarnationToken!));
                await journalStore.LinkJournalSourceAsync(mail2Note.Version, mail2Ref, CancellationToken.None);

                var foreignMailNote = (await journalStore.CreateJournalEntryAsync(
                    Guid.NewGuid().ToString("N"),
                    new JournalEntryDraft(today, "Foreign mail note", "Foreign epoch"),
                    CancellationToken.None)).Entry!;
                await journalStore.LinkJournalSourceAsync(foreignMailNote.Version, foreignMailRef, CancellationToken.None);

                await fixture.OnActorAsync(async () =>
                {
                    vm.ClearJournalCalendarPreviewCommand.Execute(null);
                    await vm.ClearJournalLinkedSourceQueryCommand.ExecuteAsync(null);
                    vm.OpenMailWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => vm.HasRealAccounts && vm.MailLoading.IsReady);

                    // Reincarnate fixture-001 (delete & re-upsert -> new LocalIncarnationToken).
                    await store.DeleteMessagesAsync(["fixture-001"], CancellationToken.None);
                    await store.UpsertMessageAsync(msg1 with { Summary = msg1.Summary with { LocalIncarnationToken = null } }, "raw/fixture-001.eml", CancellationToken.None);
                    await store.SaveRawMimeAsync(
                        "fixture-001",
                        new MemoryStream(Encoding.UTF8.GetBytes("From: maya@example.com\r\nTo: work@example.com\r\nSubject: Design mail source\r\n\r\nBody for Design mail source")),
                        CancellationToken.None);
                    await vm.ClearAdvancedSearchCommand.ExecuteAsync(null);
                    await WaitUntilAsync(() => vm.MailLoading.IsReady && vm.Messages.Any(m => m.Id == "fixture-001"));

                    var reincarnatedMsg1 = vm.Messages.Single(m => m.Id == "fixture-001");
                    Assert.NotEqual(msg1.Summary.LocalIncarnationToken, reincarnatedMsg1.Summary.LocalIncarnationToken);

                    vm.SelectedMessage = reincarnatedMsg1;
                    await WaitUntilAsync(() => vm.VisibleSelectedMessage?.Id == "fixture-001" && vm.SelectedMessageDetail.HasUsableProjection);
                    vm.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !vm.Journal.IsBusy && vm.CanFindJournalMailNotes);
                    await vm.FindJournalMailNotesCommand.ExecuteAsync(null);
                    Assert.Empty(vm.Journal.Entries); // Old mail1Note is NOT rebound to reincarnated message!

                    // Historical saved link on mail1Note stays intact and reports source-unavailable when opened.
                    await vm.ClearJournalLinkedSourceQueryCommand.ExecuteAsync(null);
                    var preservedRow = vm.Journal.Entries.Single(e => e.Original.Entry.Id == mail1Note.Entry.Id);
                    await vm.OpenJournalEntryCommand.ExecuteAsync(preservedRow);
                    var mailSourceRow = Assert.Single(vm.Journal.Sources);
                    await vm.OpenJournalSourceCommand.ExecuteAsync(mailSourceRow);
                    Assert.Equal(vm.ShellLocalization["journal.source-unavailable"].Text, vm.Journal.Status);
                    await vm.CloseJournalEditorCommand.ExecuteAsync(null);

                    // Deleting message AFTER selecting in Mail refuses Find with mail-notes-unavailable.
                    vm.OpenMailWorkspaceCommand.Execute(null);
                    vm.SelectedMessage = vm.Messages.Single(m => m.Id == "fixture-003");
                    await WaitUntilAsync(() => vm.VisibleSelectedMessage?.Id == "fixture-003" && vm.SelectedMessageDetail.HasUsableProjection);
                    vm.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !vm.Journal.IsBusy && vm.CanFindJournalMailNotes);
                    await store.DeleteMessagesAsync(["fixture-003"], CancellationToken.None);
                    await vm.FindJournalMailNotesCommand.ExecuteAsync(null);
                    Assert.Equal(vm.ShellLocalization["journal.mail-notes-unavailable"].Text, vm.Journal.Status);

                    // Initiate filter on fixture-002 (excluding foreignMailNote), then delete fixture-002:
                    // Refresh retains historical saved link match.
                    vm.OpenMailWorkspaceCommand.Execute(null);
                    vm.SelectedMessage = vm.Messages.Single(m => m.Id == "fixture-002");
                    await WaitUntilAsync(() => vm.VisibleSelectedMessage?.Id == "fixture-002" && vm.SelectedMessageDetail.HasUsableProjection);
                    vm.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !vm.Journal.IsBusy && vm.CanFindJournalMailNotes);
                    await vm.FindJournalMailNotesCommand.ExecuteAsync(null);
                    Assert.Equal("Mail two historical note", Assert.Single(vm.Journal.Entries).Title);

                    await store.DeleteMessagesAsync(["fixture-002"], CancellationToken.None);
                    await vm.RefreshJournalCommand.ExecuteAsync(null);
                    Assert.Equal("Mail two historical note", Assert.Single(vm.Journal.Entries).Title);
                });
            });
    }

    [Fact]
    public async Task Task_linked_journal_recovers_inherited_debt_and_revokes_stale_lookups_on_races_faults_and_close()
    {
        // Part 1: Inherited Journal notification debt recovery & selection/route race revocation.
        {
            TaskCompletionSource<bool>? observeEntered = null;
            TaskCompletionSource<bool>? releaseObserve = null;
            var blockObserve = false;

            await TaskJournalProxyFixture.RunAsync(
                seedMailAccount: false,
                onObserveTaskReference: async (inner, reference, token) =>
                {
                    if (blockObserve)
                    {
                        blockObserve = false;
                        observeEntered?.TrySetResult(true);
                        await releaseObserve!.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                    }
                    return await inner.ObserveReferenceAsync(reference, token);
                },
                body: async fixture =>
                {
                    var vm = fixture.ViewModel;
                    var taskStore = fixture.InnerTaskStore;
                    var journalStore = fixture.JournalStore;
                    var today = DateOnly.FromDateTime(DateTime.Today);

                    var taskA = await taskStore.SaveAsync(
                        new LocalTaskDraft(null, "Task A race", "First", LocalTaskStatus.Open,
                            CreationOperationId: Guid.NewGuid().ToString("N")),
                        CancellationToken.None);
                    var taskB = await taskStore.SaveAsync(
                        new LocalTaskDraft(null, "Task B winner", "Second", LocalTaskStatus.Open,
                            CreationOperationId: Guid.NewGuid().ToString("N")),
                        CancellationToken.None);
                    var noteA = (await journalStore.CreateJournalEntryAsync(
                        Guid.NewGuid().ToString("N"),
                        new JournalEntryDraft(today, "Note for Task A", "Body A"),
                        CancellationToken.None)).Entry!;
                    await journalStore.LinkJournalTaskReferenceAsync(
                        noteA.Version,
                        new JournalTaskReference(LocalTaskReferenceIdentity.TryCapture(taskA)!),
                        CancellationToken.None);

                    await fixture.OnActorAsync(async () =>
                    {
                        // Induce journalNotificationDebt via PropertyChanged fault while on Journal, then navigate to Tasks.
                        vm.OpenJournalWorkspaceCommand.Execute(null);
                        await WaitUntilAsync(() => !vm.Journal.IsBusy);

                        var faulted = false;
                        PropertyChangedEventHandler faultHandler = (_, args) =>
                        {
                            if (args.PropertyName == nameof(MainWindowViewModel.Journal) && !faulted)
                            {
                                faulted = true;
                                throw new InvalidOperationException("Simulated Journal notification debt.");
                            }
                        };
                        vm.PropertyChanged += faultHandler;
                        try
                        {
                            Assert.Throws<InvalidOperationException>(() =>
                            {
                                vm.JournalSearch = "induce-debt";
                            });
                        }
                        finally
                        {
                            vm.PropertyChanged -= faultHandler;
                        }
                        Assert.True(faulted);
                        Assert.False(vm.CanChangeJournal);

                        // Navigate to Tasks (inherits journalNotificationDebt cleanly without faulting Files surface).
                        vm.OpenTasksCompanionCommand.Execute(null);
                        await vm.SearchLocalTasksCommand.ExecuteAsync(null);
                        Assert.True(vm.IsTasksWorkspaceVisible);
                        vm.SelectedLocalTask = vm.LocalTasks.Single(t => t.Id == taskA.Id);
                        Assert.True(vm.CanFindTaskJournalNotes);

                        // FindTaskJournalNotes reaches RunJournalReadAsync, whose completion recovers journalNotificationDebt.
                        await vm.FindTaskJournalNotesCommand.ExecuteAsync(null);
                        Assert.True(vm.IsJournalWorkspaceVisible);
                        Assert.True(vm.CanChangeJournal);
                        Assert.Equal("Note for Task A", Assert.Single(vm.Journal.Entries).Title);

                        // Race 1: Newer Task selection during ObserveReferenceAsync revokes old Find.
                        vm.OpenTasksCompanionCommand.Execute(null);
                        await vm.SearchLocalTasksCommand.ExecuteAsync(null);
                        vm.SelectedLocalTask = vm.LocalTasks.Single(t => t.Id == taskA.Id);

                        observeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        releaseObserve = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        blockObserve = true;
                        var staleTaskFind = vm.FindTaskJournalNotesCommand.ExecuteAsync(null);
                        await observeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                        vm.SelectedLocalTask = vm.LocalTasks.Single(t => t.Id == taskB.Id);
                        releaseObserve.TrySetResult(true);
                        await staleTaskFind.WaitAsync(TimeSpan.FromSeconds(5));

                        Assert.True(vm.IsTasksWorkspaceVisible);
                        Assert.False(vm.IsJournalWorkspaceVisible);

                        // Race 2: Equal navigation setter / ABA route during ObserveReferenceAsync revokes old Find.
                        observeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        releaseObserve = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        blockObserve = true;
                        var abaTaskFind = vm.FindTaskJournalNotesCommand.ExecuteAsync(null);
                        await observeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                        vm.OpenMailWorkspaceCommand.Execute(null);
                        vm.OpenTasksCompanionCommand.Execute(null);
                        releaseObserve.TrySetResult(true);
                        await abaTaskFind.WaitAsync(TimeSpan.FromSeconds(5));

                        Assert.True(vm.IsTasksWorkspaceVisible);
                        Assert.False(vm.IsJournalWorkspaceVisible);
                    });
                });
        }

        // Part 2: Lookup fault retains original failure through disposal.
        {
            var fixture = await TaskJournalProxyFixture.CreateAsync(
                seedMailAccount: false,
                onObserveTaskReference: (_, _, _) =>
                    Task.FromException<LocalTaskItem?>(new InvalidOperationException("Simulated task lookup failure.")));
            try
            {
                var task = await fixture.InnerTaskStore.SaveAsync(
                    new LocalTaskDraft(null, "Faulting lookup task", "Notes", LocalTaskStatus.Open,
                        CreationOperationId: Guid.NewGuid().ToString("N")),
                    CancellationToken.None);

                await fixture.OnActorAsync(async () =>
                {
                    fixture.ViewModel.OpenTasksCompanionCommand.Execute(null);
                    await fixture.ViewModel.SearchLocalTasksCommand.ExecuteAsync(null);
                    fixture.ViewModel.SelectedLocalTask = fixture.ViewModel.LocalTasks.Single(t => t.Id == task.Id);

                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        fixture.ViewModel.FindTaskJournalNotesCommand.ExecuteAsync(null));
                });

                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.DisposeAsync().AsTask());
            }
            catch
            {
                await fixture.CleanupFilesOnlyAsync();
                throw;
            }
        }

        // Part 3: Closing during lookup settles cleanly.
        {
            var observeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseObserve = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var fixture = await TaskJournalProxyFixture.CreateAsync(
                seedMailAccount: false,
                onObserveTaskReference: async (inner, reference, token) =>
                {
                    observeEntered.TrySetResult(true);
                    await releaseObserve.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                    return await inner.ObserveReferenceAsync(reference, token);
                });

            var task = await fixture.InnerTaskStore.SaveAsync(
                new LocalTaskDraft(null, "Close during task lookup", "Notes", LocalTaskStatus.Open,
                    CreationOperationId: Guid.NewGuid().ToString("N")),
                CancellationToken.None);

            Task? inFlightFind = null;
            await fixture.OnActorAsync(async () =>
            {
                fixture.ViewModel.OpenTasksCompanionCommand.Execute(null);
                await fixture.ViewModel.SearchLocalTasksCommand.ExecuteAsync(null);
                fixture.ViewModel.SelectedLocalTask = fixture.ViewModel.LocalTasks.Single(t => t.Id == task.Id);
                inFlightFind = fixture.ViewModel.FindTaskJournalNotesCommand.ExecuteAsync(null);
            });

            await observeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await fixture.OnActorAsync(() => { fixture.ViewModel.PreventStartupWorkRestart(); return Task.CompletedTask; });
            var disposeTask = fixture.DisposeAsync().AsTask();
            await Task.Delay(30);
            Assert.False(disposeTask.IsCompleted);

            releaseObserve.TrySetResult(true);
            await inFlightFind!.WaitAsync(TimeSpan.FromSeconds(5));
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Calendar_and_mail_linked_journal_revocation_input_revisions_faults_and_close()
    {
        // Part 1: Calendar & Mail revocation races, dirty/open editor refusal, and non-editor input revisions during OpenJournalEntry.
        {
            var blockObserveSource = false;
            TaskCompletionSource<bool>? observeSourceEntered = null;
            TaskCompletionSource<bool>? releaseObserveSource = null;

            var blockGetEntry = false;
            TaskCompletionSource<bool>? getEntryEntered = null;
            TaskCompletionSource<bool>? releaseGetEntry = null;

            var forceMailSourceUnavailable = false;

            await TaskJournalProxyFixture.RunAsync(
                seedMailAccount: true,
                onObserveJournalSource: async (inner, source, token) =>
                {
                    if (blockObserveSource)
                    {
                        blockObserveSource = false;
                        observeSourceEntered?.TrySetResult(true);
                        await releaseObserveSource!.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                    }
                    if (forceMailSourceUnavailable && source is JournalMailReference)
                    {
                        forceMailSourceUnavailable = false;
                        return new JournalSourceObservation(JournalSourceDisposition.Unavailable, source);
                    }
                    return await inner.ObserveJournalSourceAsync(source, token);
                },
                onGetJournalEntry: async (inner, id, token) =>
                {
                    if (blockGetEntry)
                    {
                        blockGetEntry = false;
                        getEntryEntered?.TrySetResult(true);
                        await releaseGetEntry!.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                    }
                    return await inner.GetJournalEntryAsync(id, token);
                },
                body: async fixture =>
                {
                    var vm = fixture.ViewModel;
                    var store = fixture.InnerStore;
                    var journalStore = fixture.JournalStore;
                    var today = DateOnly.FromDateTime(DateTime.Today);
                    var anchor = DateTimeOffset.UtcNow;

                    await store.UpsertCalendarEventsAsync(
                        [
                            new CalendarEvent("evt-rev-1", null, "Calendar revocation target", anchor.AddHours(1), anchor.AddHours(2), null, null, [])
                        ],
                        CancellationToken.None);

                    var calRead = await store.ReadCalendarOccurrenceSourcesAsync(
                        new CalendarOccurrenceSourceScope(CalendarOccurrenceAccountScope.AllAccounts, [], true),
                        CalendarSourceReadLimits.Default,
                        CancellationToken.None);
                    var epoch = calRead.Snapshot!.DatabaseEpoch!;
                    var calVer = calRead.Snapshot.RowVersions!.Single(v => v.EventId == "evt-rev-1");

                    var account = Assert.Single(await store.ListAccountsAsync(CancellationToken.None));
                    var msg1 = (await store.ReadMessageAsync("fixture-001", CancellationToken.None))!;
                    var mail1Ref = new JournalMailReference(epoch, new MailSourceLifetimeClaim(account.Id, account.AccountIncarnationId!, msg1.Summary.Id, msg1.Summary.LocalIncarnationToken!));

                    var sharedNote = (await journalStore.CreateJournalEntryAsync(
                        Guid.NewGuid().ToString("N"),
                        new JournalEntryDraft(today, "Shared Calendar and Mail note", "Test body"),
                        CancellationToken.None)).Entry!;
                    await journalStore.LinkJournalSourceAsync(
                        sharedNote.Version,
                        new JournalCalendarReference(epoch, calVer.EventId, calVer.Incarnation),
                        CancellationToken.None);
                    var afterCalLink = (await journalStore.GetJournalEntryAsync(sharedNote.Entry.Id, CancellationToken.None))!;
                    await journalStore.LinkJournalSourceAsync(afterCalLink.Version, mail1Ref, CancellationToken.None);

                    await fixture.OnActorAsync(async () =>
                    {
                        await WaitUntilAsync(() => vm.HasRealAccounts && vm.MailLoading.IsReady);

                        // A. Calendar preview Find revoked by equal/ABA route or query change during ObserveJournalSourceAsync.
                        await fixture.OpenCalendarAgendaReadyAsync();
                        vm.SelectedCalendarEvent = vm.CalendarEvents.Single(e => e.Id == "evt-rev-1");
                        await vm.ChooseJournalCalendarPreviewCommand.ExecuteAsync(vm.CalendarWorkspaceSnapshot);
                        await WaitUntilAsync(() => !vm.Journal.IsBusy && vm.CanFindJournalCalendarNotes);
                        Assert.True(vm.CanFindJournalCalendarNotes);

                        observeSourceEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        releaseObserveSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        blockObserveSource = true;
                        var staleCalFind = vm.FindJournalCalendarNotesCommand.ExecuteAsync(null);
                        await observeSourceEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                        vm.SelectedNavigationItem = vm.SelectedNavigationItem; // Equal route setter!
                        releaseObserveSource.TrySetResult(true);
                        await staleCalFind.WaitAsync(TimeSpan.FromSeconds(5));
                        Assert.False(vm.HasJournalLinkedSourceQuery);

                        // B. Open/dirty editor refuses FindJournalCalendarNotes and FindJournalMailNotes while preserving drafts.
                        vm.SelectedMessage = vm.Messages.Single(m => m.Id == "fixture-001");
                        vm.NewJournalCommand.Execute(null);
                        vm.JournalDraftTitle = "Dirty open journal draft";
                        Assert.False(vm.CanFindJournalCalendarNotes);
                        Assert.False(vm.CanFindJournalMailNotes);
                        Assert.Equal("Dirty open journal draft", vm.JournalDraftTitle);
                        await vm.DiscardJournalCommand.ExecuteAsync(null);

                        // C. Non-editor input revisions during OpenJournalEntry under Calendar filter.
                        await fixture.OpenCalendarAgendaReadyAsync();
                        vm.SelectedCalendarEvent = vm.CalendarEvents.Single(e => e.Id == "evt-rev-1");
                        await vm.ChooseJournalCalendarPreviewCommand.ExecuteAsync(vm.CalendarWorkspaceSnapshot);
                        await WaitUntilAsync(() => !vm.Journal.IsBusy);
                        await vm.FindJournalCalendarNotesCommand.ExecuteAsync(null);
                        var row = Assert.Single(vm.Journal.Entries);

                        // C1: Changed accepted non-editor input (JournalSearch) revokes old OpenJournalEntry.
                        getEntryEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        releaseGetEntry = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        blockGetEntry = true;
                        var openAcceptedRace = vm.OpenJournalEntryCommand.ExecuteAsync(row);
                        await getEntryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        vm.JournalSearch = "changed-during-open";
                        releaseGetEntry.TrySetResult(true);
                        await openAcceptedRace.WaitAsync(TimeSpan.FromSeconds(5));
                        Assert.False(vm.Journal.EditorOpen);

                        // C2: Oversized refused non-editor input advances revision, sets invalid-input, keeps old JournalSearch and refuses OpenJournalEntry.
                        vm.JournalSearch = "";
                        await vm.FindJournalCalendarNotesCommand.ExecuteAsync(null);
                        row = Assert.Single(vm.Journal.Entries);
                        getEntryEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        releaseGetEntry = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        blockGetEntry = true;
                        var openOversizedRace = vm.OpenJournalEntryCommand.ExecuteAsync(row);
                        await getEntryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        vm.JournalSearch = new string('x', LocalJournalInput.MaximumSearchCharacters + 1);
                        Assert.Equal(string.Empty, vm.JournalSearch);
                        Assert.Equal(vm.ShellLocalization["journal.invalid-input"].Text, vm.Journal.Status);
                        releaseGetEntry.TrySetResult(true);
                        await openOversizedRace.WaitAsync(TimeSpan.FromSeconds(5));
                        Assert.False(vm.Journal.EditorOpen);
                        Assert.Equal(vm.ShellLocalization["journal.invalid-input"].Text, vm.Journal.Status);

                        // C3: Invalid raw date text within 10 chars stays intact and refuses FindJournalCalendarNotes.
                        vm.JournalFrom = "not-a-date";
                        Assert.Equal("not-a-date", vm.JournalFrom);
                        await vm.FindJournalCalendarNotesCommand.ExecuteAsync(null);
                        Assert.Equal(vm.ShellLocalization["journal.invalid-input"].Text, vm.Journal.Status);
                        Assert.Equal("not-a-date", vm.JournalFrom);
                        vm.ClearJournalFromCommand.Execute(null);

                        // C4: Equal native echo is a no-op so OpenJournalEntry succeeds.
                        await vm.FindJournalCalendarNotesCommand.ExecuteAsync(null);
                        row = Assert.Single(vm.Journal.Entries);
                        getEntryEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        releaseGetEntry = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        blockGetEntry = true;
                        var openEqualEcho = vm.OpenJournalEntryCommand.ExecuteAsync(row);
                        await getEntryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        vm.JournalSearch = vm.JournalSearch; // Equal echo!
                        vm.JournalFrom = vm.JournalFrom;     // Equal echo!
                        releaseGetEntry.TrySetResult(true);
                        await openEqualEcho.WaitAsync(TimeSpan.FromSeconds(5));
                        Assert.True(vm.Journal.EditorOpen);
                        await vm.CloseJournalEditorCommand.ExecuteAsync(null);

                        // D. Mail Find revoked by Mail selection change or account intent change during ObserveJournalSourceAsync.
                        vm.ClearJournalCalendarPreviewCommand.Execute(null);
                        await vm.ClearJournalLinkedSourceQueryCommand.ExecuteAsync(null);

                        vm.SelectedMessage = vm.Messages.Single(m => m.Id == "fixture-001");
                        await WaitUntilAsync(() => !vm.Journal.IsBusy && vm.CanFindJournalMailNotes);
                        observeSourceEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        releaseObserveSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        blockObserveSource = true;
                        var staleMailFind = vm.FindJournalMailNotesCommand.ExecuteAsync(null);
                        await observeSourceEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                        vm.SelectedMessage = vm.Messages.Single(m => m.Id == "fixture-002");
                        releaseObserveSource.TrySetResult(true);
                        await staleMailFind.WaitAsync(TimeSpan.FromSeconds(5));
                        Assert.False(vm.HasJournalLinkedSourceQuery);

                        // Equal account setter during Mail Find revokes old Find.
                        vm.SelectedMessage = vm.Messages.Single(m => m.Id == "fixture-001");
                        await WaitUntilAsync(() => !vm.Journal.IsBusy && vm.CanFindJournalMailNotes);
                        observeSourceEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        releaseObserveSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        blockObserveSource = true;
                        var accountRaceMailFind = vm.FindJournalMailNotesCommand.ExecuteAsync(null);
                        await observeSourceEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                        vm.SelectedAccount = vm.SelectedAccount;
                        releaseObserveSource.TrySetResult(true);
                        await accountRaceMailFind.WaitAsync(TimeSpan.FromSeconds(5));
                        Assert.False(vm.HasJournalLinkedSourceQuery);

                        // Unavailable Mail source refusal preserves existing selection and state.
                        forceMailSourceUnavailable = true;
                        await vm.FindJournalMailNotesCommand.ExecuteAsync(null);
                        Assert.Equal(vm.ShellLocalization["journal.mail-notes-unavailable"].Text, vm.Journal.Status);
                        Assert.False(vm.HasJournalLinkedSourceQuery);
                        Assert.Equal("fixture-001", vm.SelectedMessage!.Id);
                    });
                });
        }

        // Part 2: Lookup fault during FindJournalMailNotes retains debt and close fault.
        {
            var throwOnObserve = false;
            var fixture = await TaskJournalProxyFixture.CreateAsync(
                seedMailAccount: true,
                onObserveJournalSource: (inner, source, token) =>
                {
                    if (throwOnObserve)
                    {
                        throwOnObserve = false;
                        return Task.FromException<JournalSourceObservation>(new InvalidOperationException("Simulated source lookup fault."));
                    }
                    return inner.ObserveJournalSourceAsync(source, token);
                });
            try
            {
                await fixture.OnActorAsync(async () =>
                {
                    await WaitUntilAsync(() => fixture.ViewModel.HasRealAccounts && fixture.ViewModel.MailLoading.IsReady);
                    fixture.ViewModel.SelectedMessage = fixture.ViewModel.Messages.Single(m => m.Id == "fixture-001");
                    fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                    await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanFindJournalMailNotes);

                    throwOnObserve = true;
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        fixture.ViewModel.FindJournalMailNotesCommand.ExecuteAsync(null));
                });

                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.DisposeAsync().AsTask());
            }
            catch
            {
                await fixture.CleanupFilesOnlyAsync();
                throw;
            }
        }

        // Part 3: Closing during FindJournalMailNotes lookup awaits retirement cleanly.
        {
            var observeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseObserve = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var intercept = false;

            await using var fixture = await TaskJournalProxyFixture.CreateAsync(
                seedMailAccount: true,
                onObserveJournalSource: async (inner, source, token) =>
                {
                    if (intercept)
                    {
                        intercept = false;
                        observeEntered.TrySetResult(true);
                        await releaseObserve.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                    }
                    return await inner.ObserveJournalSourceAsync(source, token);
                });

            Task? inFlightMailFind = null;
            await fixture.OnActorAsync(async () =>
            {
                await WaitUntilAsync(() => fixture.ViewModel.HasRealAccounts && fixture.ViewModel.MailLoading.IsReady);
                fixture.ViewModel.SelectedMessage = fixture.ViewModel.Messages.Single(m => m.Id == "fixture-001");
                fixture.ViewModel.OpenJournalWorkspaceCommand.Execute(null);
                await WaitUntilAsync(() => !fixture.ViewModel.Journal.IsBusy && fixture.ViewModel.CanFindJournalMailNotes);
                intercept = true;
                inFlightMailFind = fixture.ViewModel.FindJournalMailNotesCommand.ExecuteAsync(null);
            });

            await observeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await fixture.OnActorAsync(() => { fixture.ViewModel.PreventStartupWorkRestart(); return Task.CompletedTask; });
            var disposeTask = fixture.DisposeAsync().AsTask();
            await Task.Delay(30);
            Assert.False(disposeTask.IsCompleted);

            releaseObserve.TrySetResult(true);
            await inFlightMailFind!.WaitAsync(TimeSpan.FromSeconds(5));
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(15);
        }

        Assert.True(condition(), "Timed out waiting for expected Journal state.");
    }

    private sealed class DummyCalendarTemplate : IDataTemplate
    {
        public Control? Build(object? param) => null;
        public bool Match(object? data) => true;
    }

    public interface IJournalCompositeStore :
        ILocalMailStore,
        IMailQueryService,
        IMailQueryWindowService,
        IMailCommandService,
        IPersonalInformationService,
        IAccountSpecialFolderPolicyStore,
        INotificationBadgeStore,
        IAttachmentMemoryService,
        IAttachmentMemoryWindowService,
        IClaimedProviderCompletionStore,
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
        IProviderAccountWriterStore
    {
    }

    public interface IJournalCompositeTaskStore :
        ILocalTaskListStore,
        ILocalTaskStore,
        ILocalTaskConditionalMutationStore,
        ILocalTaskReminderNotificationCommitStore,
        ILocalTaskReferenceStore
    {
    }

    public class JournalStoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<ILocalJournalStore, JournalSourceReference, CancellationToken, Task<JournalSourceObservation>>? onObserveSource;
        private Func<ILocalJournalStore, string, CancellationToken, Task<JournalEntrySnapshot?>>? onGetEntry;

        public static IJournalCompositeStore Wrap(
            ILocalMailStore inner,
            Func<ILocalJournalStore, JournalSourceReference, CancellationToken, Task<JournalSourceObservation>>? onObserveSource,
            Func<ILocalJournalStore, string, CancellationToken, Task<JournalEntrySnapshot?>>? onGetEntry)
        {
            var wrapped = Create<IJournalCompositeStore, JournalStoreProxy>();
            var proxy = (JournalStoreProxy)(object)wrapped;
            proxy.inner = inner;
            proxy.onObserveSource = onObserveSource;
            proxy.onGetEntry = onGetEntry;
            return wrapped;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(ILocalJournalStore.ObserveJournalSourceAsync) &&
                onObserveSource is not null &&
                args is [JournalSourceReference source, CancellationToken sourceToken])
            {
                return onObserveSource((ILocalJournalStore)inner, source, sourceToken);
            }

            if (targetMethod.Name == nameof(ILocalJournalStore.GetJournalEntryAsync) &&
                onGetEntry is not null &&
                args is [string entryId, CancellationToken entryToken])
            {
                return onGetEntry((ILocalJournalStore)inner, entryId, entryToken);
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

    public class JournalTaskStoreProxy : DispatchProxy
    {
        private ILocalTaskStore inner = null!;
        private Func<ILocalTaskReferenceStore, LocalTaskReference, CancellationToken, Task<LocalTaskItem?>>? onObserveRef;
        private Func<ILocalTaskStore, LocalTaskQuery, PageRequest, CancellationToken, Task<PageResult<LocalTaskItem>>>? onSearch;

        public static IJournalCompositeTaskStore Wrap(
            ILocalTaskStore inner,
            Func<ILocalTaskReferenceStore, LocalTaskReference, CancellationToken, Task<LocalTaskItem?>>? onObserveRef,
            Func<ILocalTaskStore, LocalTaskQuery, PageRequest, CancellationToken, Task<PageResult<LocalTaskItem>>>? onSearch)
        {
            var wrapped = Create<IJournalCompositeTaskStore, JournalTaskStoreProxy>();
            var proxy = (JournalTaskStoreProxy)(object)wrapped;
            proxy.inner = inner;
            proxy.onObserveRef = onObserveRef;
            proxy.onSearch = onSearch;
            return wrapped;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(ILocalTaskReferenceStore.ObserveReferenceAsync) &&
                onObserveRef is not null &&
                args is [LocalTaskReference reference, CancellationToken refToken])
            {
                return onObserveRef((ILocalTaskReferenceStore)inner, reference, refToken);
            }

            if (targetMethod.Name == nameof(ILocalTaskStore.SearchAsync) &&
                onSearch is not null &&
                args is [LocalTaskQuery query, PageRequest page, CancellationToken searchToken])
            {
                return onSearch(inner, query, page, searchToken);
            }

            if (targetMethod.Name == nameof(ILocalTaskListStore.SearchTaskListsAsync) &&
                onSearch is not null &&
                args is [LocalTaskQuery listQuery, PageRequest listPage, CancellationToken listToken])
            {
                return SearchTaskListsWithOverrideAsync((ILocalTaskListStore)inner, onSearch, listQuery, listPage, listToken);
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

        private static async Task<LocalTaskWorkspacePage> SearchTaskListsWithOverrideAsync(
            ILocalTaskListStore listStore,
            Func<ILocalTaskStore, LocalTaskQuery, PageRequest, CancellationToken, Task<PageResult<LocalTaskItem>>> searchOverride,
            LocalTaskQuery query,
            PageRequest page,
            CancellationToken token)
        {
            var real = await listStore.SearchTaskListsAsync(query, page, token);
            var overridden = await searchOverride((ILocalTaskStore)listStore, query, page, token);
            return real with { Tasks = overridden };
        }
    }

    private sealed class TaskJournalProxyFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;
        private int disposed;

        private TaskJournalProxyFixture(
            string rootDirectory,
            ServiceProvider services,
            MainWindowViewModel viewModel,
            ILocalMailStore innerStore,
            ILocalTaskStore innerTaskStore)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            ViewModel = viewModel;
            InnerStore = innerStore;
            InnerTaskStore = innerTaskStore;
        }

        public MainWindowViewModel ViewModel { get; }
        public ILocalMailStore InnerStore { get; }
        public ILocalTaskStore InnerTaskStore { get; }
        public ILocalTaskStore TaskStore => InnerTaskStore;
        public ILocalJournalStore JournalStore => (ILocalJournalStore)InnerStore;

        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);

        public async Task OpenCalendarAgendaReadyAsync()
        {
            var template = new DummyCalendarTemplate();
            ViewModel.OpenCalendarCompanionCommand.Execute(null);
            ViewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));
            await ViewModel.UseCalendarAgendaCommand.ExecuteAsync(null);
            Assert.Equal(CalendarPresentationState.Ready, ViewModel.CalendarWorkspaceSnapshot?.State);
        }

        public async Task OpenCalendarDayReadyAsync()
        {
            var template = new DummyCalendarTemplate();
            ViewModel.OpenCalendarCompanionCommand.Execute(null);
            ViewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));
            await ViewModel.UseCalendarDayCommand.ExecuteAsync(null);
            Assert.Equal(CalendarPresentationState.Ready, ViewModel.CalendarWorkspaceSnapshot?.State);
        }

        public static async Task RunAsync(
            bool seedMailAccount,
            Func<TaskJournalProxyFixture, Task> body,
            Func<ILocalJournalStore, JournalSourceReference, CancellationToken, Task<JournalSourceObservation>>? onObserveJournalSource = null,
            Func<ILocalJournalStore, string, CancellationToken, Task<JournalEntrySnapshot?>>? onGetJournalEntry = null,
            Func<ILocalTaskReferenceStore, LocalTaskReference, CancellationToken, Task<LocalTaskItem?>>? onObserveTaskReference = null,
            Func<ILocalTaskStore, LocalTaskQuery, PageRequest, CancellationToken, Task<PageResult<LocalTaskItem>>>? onTaskSearch = null)
        {
            await using var fixture = await CreateAsync(
                seedMailAccount,
                onObserveJournalSource,
                onGetJournalEntry,
                onObserveTaskReference,
                onTaskSearch);
            await body(fixture);
        }

        public static async Task<TaskJournalProxyFixture> CreateAsync(
            bool seedMailAccount,
            Func<ILocalJournalStore, JournalSourceReference, CancellationToken, Task<JournalSourceObservation>>? onObserveJournalSource = null,
            Func<ILocalJournalStore, string, CancellationToken, Task<JournalEntrySnapshot?>>? onGetJournalEntry = null,
            Func<ILocalTaskReferenceStore, LocalTaskReference, CancellationToken, Task<LocalTaskItem?>>? onObserveTaskReference = null,
            Func<ILocalTaskStore, LocalTaskQuery, PageRequest, CancellationToken, Task<PageResult<LocalTaskItem>>>? onTaskSearch = null)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-task-journal-proxy-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            ServiceProvider services = null!;
            ILocalMailStore innerStore = null!;
            ILocalTaskStore innerTaskStore = null!;
            MainWindowViewModel viewModel = null!;
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(async () =>
                {
                    services = AppCompositionRoot.Build(
                        rootDirectory,
                        prefersReducedMotion: false,
                        prefersDarkTheme: false,
                        platformServices: platform,
                        liveUiPresentationActor: true);

                    innerStore = services.GetRequiredService<ILocalMailStore>();
                    await innerStore.InitializeAsync(CancellationToken.None);
                    if (seedMailAccount)
                    {
                        await SeedMailAccountAsync(services.GetRequiredService<AccountConfigurationStore>(), innerStore);
                    }

                    innerTaskStore = services.GetRequiredService<ILocalTaskStore>();
                    var wrappedStore = JournalStoreProxy.Wrap(innerStore, onObserveJournalSource, onGetJournalEntry);
                    var wrappedTaskStore = JournalTaskStoreProxy.Wrap(innerTaskStore, onObserveTaskReference, onTaskSearch);

                    var actorBinding = services.GetRequiredService<StatusPresentationActorBinding>();
                    viewModel = CreateViewModel(services, wrappedStore, wrappedTaskStore, actorBinding);
                    await viewModel.InitializeAsync();
                    if (viewModel.IsFirstRunOnboardingActive)
                    {
                        await viewModel.SkipOnboardingCommand.ExecuteAsync(null);
                    }
                });

                return new TaskJournalProxyFixture(rootDirectory, services, viewModel, innerStore, innerTaskStore);
            }
            catch
            {
                if (viewModel is not null)
                {
                    try { await TestLiveUiDispatcher.InvokeAsync(() => viewModel.DisposeAsync().AsTask()); }
                    catch { }
                }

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
                catch
                {
                }

                throw;
            }
        }

        private static async Task SeedMailAccountAsync(AccountConfigurationStore configuration, ILocalMailStore store)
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
                    new MailFolder("fixture-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 3, 3),
                    new MailFolder("fixture-archive", issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                ],
                CancellationToken.None);

            foreach (var (id, subject, providerId) in new[]
            {
                ("fixture-001", "Design mail source", "101"),
                ("fixture-002", "Planning mail source", "102"),
                ("fixture-003", "Unlinked mail source", "103")
            })
            {
                var body = $"Body for {subject}";
                var message = new MailMessage(
                    Summary: new MailMessageSummary(
                        Id: id,
                        AccountId: issued.AccountId,
                        FolderId: "fixture-inbox",
                        From: "maya@example.com",
                        To: ["work@example.com"],
                        Cc: [],
                        Subject: subject,
                        BodyPreview: body,
                        Date: DateTimeOffset.UtcNow.AddMinutes(-15),
                        IsRead: false,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: $"thread-{id}",
                        ProviderMessageId: providerId),
                    PlainTextBody: body,
                    HtmlBody: $"<p>{body}</p>",
                    Parts: [new MimePart("text/plain", null, body.Length, $"parts/{id}.txt")],
                    Attachments: [],
                    IsBodyTruncated: false);
                await store.UpsertMessageAsync(message, $"raw/{id}.eml", CancellationToken.None);
                await store.SaveRawMimeAsync(
                    id,
                    new MemoryStream(Encoding.UTF8.GetBytes($"From: maya@example.com\r\nTo: work@example.com\r\nSubject: {subject}\r\n\r\n{body}")),
                    CancellationToken.None);
            }
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            IJournalCompositeStore store,
            IJournalCompositeTaskStore taskStore,
            StatusPresentationActorBinding actorBinding) =>
            new(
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
                services.GetRequiredService<IBackgroundSyncCoordinator>(),
                services.GetRequiredService<StartupDataCleaner>(),
                services.GetRequiredService<OnboardingStateStore>(),
                services.GetRequiredService<IAgentAuditStore>(),
                services.GetRequiredService<LocalModelRuntimeService>(),
                localTaskStore: taskStore,
                attachmentMemoryService: store,
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: actorBinding);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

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
                catch
                {
                }
            }
        }

        public async Task CleanupFilesOnlyAsync()
        {
            await services.DisposeAsync();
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

    private sealed class TaskJournalFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;

        private TaskJournalFixture(string rootDirectory, ServiceProvider services, MainWindowViewModel viewModel)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            ViewModel = viewModel;
        }

        public ServiceProvider Services => services;
        public MainWindowViewModel ViewModel { get; }

        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);

        public static async Task RunAsync(Func<TaskJournalFixture, Task> body)
        {
            await using var fixture = await CreateAsync();
            await body(fixture);
        }

        private static async Task<TaskJournalFixture> CreateAsync()
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-task-journal-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            ServiceProvider services = null!;
            MainWindowViewModel viewModel = null!;
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                services = AppCompositionRoot.Build(
                    rootDirectory,
                    prefersReducedMotion: false,
                    prefersDarkTheme: false,
                    platformServices: platform,
                    liveUiPresentationActor: true);
                viewModel = services.GetRequiredService<MainWindowViewModel>();
                await viewModel.InitializeAsync();
                if (viewModel.IsFirstRunOnboardingActive)
                {
                    await viewModel.SkipOnboardingCommand.ExecuteAsync(null);
                }
            });

            return new TaskJournalFixture(rootDirectory, services, viewModel);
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
                catch
                {
                }
            }
        }
    }
}
