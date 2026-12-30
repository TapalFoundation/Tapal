// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Immutable;
using System.Globalization;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Productivity;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

/// <summary>
/// Read-only adapter exposing Tapal's local Tasks and Journal stores through Framework Wave 12C's
/// portable <see cref="IReadOnlyProductivityStore"/> contract without weakening store incarnation or page bounds.
/// </summary>
public sealed class TapalReadOnlyProductivityStoreAdapter : IReadOnlyProductivityStore
{
    private const int MaximumPageLimit = 200;
    private const int MaximumJournalPreviewCharacters = 4096;
    private const string DefaultTaskStoreNamespace = "tapal.local-tasks";

    private readonly ILocalTaskStore _taskStore;
    private readonly ILocalJournalStore? _journalStore;

    public TapalReadOnlyProductivityStoreAdapter(
        ILocalTaskStore taskStore,
        ILocalJournalStore? journalStore = null)
    {
        ArgumentNullException.ThrowIfNull(taskStore);
        _taskStore = taskStore;
        _journalStore = journalStore;
    }

    public async Task<ProductivityWindowResult<PortableTaskItemSnapshot>> ReadTasksAsync(
        string queryEpoch,
        int offset,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryEpoch);
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "Task offset cannot be negative.");
        if (limit is < 1 or > MaximumPageLimit)
            throw new ArgumentOutOfRangeException(nameof(limit), limit, $"Task limit must be within 1..{MaximumPageLimit}.");

        if (cancellationToken.IsCancellationRequested)
        {
            return new ProductivityWindowResult<PortableTaskItemSnapshot>(
                ProductivityWorkflowDisposition.Unavailable,
                QueryReadCoverageKind.Cancelled,
                queryEpoch,
                []);
        }

        try
        {
            var page = await _taskStore.SearchAsync(
                new LocalTaskQuery(IncludeClosed: true),
                new PageRequest(offset, limit),
                cancellationToken).ConfigureAwait(false);

            var snapshots = page.Items.Select(MapTask).ToArray();
            var coverage = snapshots.Length > 0 || !page.HasMore
                ? QueryReadCoverageKind.Complete
                : QueryReadCoverageKind.Partial;
            return new ProductivityWindowResult<PortableTaskItemSnapshot>(
                ProductivityWorkflowDisposition.Available,
                coverage,
                queryEpoch,
                snapshots,
                HasMore: page.HasMore);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ProductivityWindowResult<PortableTaskItemSnapshot>(
                ProductivityWorkflowDisposition.Unavailable,
                QueryReadCoverageKind.Cancelled,
                queryEpoch,
                []);
        }
    }

    public async Task<ProductivityWindowResult<PortableJournalEntrySnapshot>> ReadJournalEntriesAsync(
        string queryEpoch,
        DateOnly? fromDate,
        DateOnly? toDate,
        int offset,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryEpoch);
        if (fromDate is { } from && toDate is { } to && from > to)
            throw new ArgumentException("The journal date range is reversed.", nameof(toDate));
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "Journal offset cannot be negative.");
        if (limit is < 1 or > LocalJournalInput.MaximumPageSize)
            throw new ArgumentOutOfRangeException(nameof(limit), limit, $"Journal limit must be within 1..{LocalJournalInput.MaximumPageSize}.");

        if (_journalStore is null)
        {
            return new ProductivityWindowResult<PortableJournalEntrySnapshot>(
                ProductivityWorkflowDisposition.Unsupported,
                QueryReadCoverageKind.Unknown,
                queryEpoch,
                []);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new ProductivityWindowResult<PortableJournalEntrySnapshot>(
                ProductivityWorkflowDisposition.Unavailable,
                QueryReadCoverageKind.Cancelled,
                queryEpoch,
                []);
        }

        try
        {
            var observation = await _journalStore.ReadJournalRangeAsync(
                new JournalQuery(FromInclusive: fromDate, ThroughInclusive: toDate),
                new PageRequest(offset, limit),
                cancellationToken).ConfigureAwait(false);

            var snapshots = observation.Page.Items.Select(MapJournal).ToArray();
            return new ProductivityWindowResult<PortableJournalEntrySnapshot>(
                ProductivityWorkflowDisposition.Available,
                QueryReadCoverageKind.Complete,
                observation.DatabaseEpoch,
                snapshots,
                HasMore: observation.Page.HasMore);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ProductivityWindowResult<PortableJournalEntrySnapshot>(
                ProductivityWorkflowDisposition.Unavailable,
                QueryReadCoverageKind.Cancelled,
                queryEpoch,
                []);
        }
    }

    private static PortableTaskItemSnapshot MapTask(LocalTaskItem task)
    {
        var revision = Math.Max(0, task.TaskIncarnation ?? 0);
        var identity = new ProductivityRecordIdentity(
            StoreNamespace: DefaultTaskStoreNamespace,
            RecordId: task.Id,
            Incarnation: task.TaskStoreIncarnationId ?? revision.ToString(CultureInfo.InvariantCulture),
            Revision: revision);

        var title = string.IsNullOrWhiteSpace(task.Title)
            ? "(Untitled task)"
            : task.Title.Length <= 512 ? task.Title : task.Title[..512];

        var snapshot = new PortableTaskItemSnapshot(
            Identity: identity,
            Title: title,
            Status: task.Status switch
            {
                LocalTaskStatus.Open => ProductivityTaskStatus.Open,
                LocalTaskStatus.Completed => ProductivityTaskStatus.Completed,
                _ => ProductivityTaskStatus.Open
            },
            Priority: task.Priority switch
            {
                LocalTaskPriority.None => ProductivityTaskPriority.None,
                LocalTaskPriority.Low => ProductivityTaskPriority.Low,
                LocalTaskPriority.Normal => ProductivityTaskPriority.Normal,
                LocalTaskPriority.High => ProductivityTaskPriority.High,
                _ => ProductivityTaskPriority.None
            },
            DueAtUtc: task.DueAtUtc?.ToUniversalTime(),
            UpdatedAtUtc: task.UpdatedAtUtc.ToUniversalTime(),
            ProjectListId: task.ListId,
            IsArchived: task.Status == LocalTaskStatus.Completed);

        snapshot.Validate();
        return snapshot;
    }

    private static PortableJournalEntrySnapshot MapJournal(JournalEntrySnapshot snapshot)
    {
        var identity = new ProductivityRecordIdentity(
            StoreNamespace: snapshot.Version.DatabaseEpoch,
            RecordId: snapshot.Entry.Id,
            Incarnation: snapshot.Version.Incarnation,
            Revision: Math.Max(0, snapshot.Version.Revision));

        var title = snapshot.Entry.Title.Length <= 512
            ? snapshot.Entry.Title
            : snapshot.Entry.Title[..512];
        var preview = snapshot.Entry.Body.Length <= MaximumJournalPreviewCharacters
            ? snapshot.Entry.Body
            : snapshot.Entry.Body[..MaximumJournalPreviewCharacters];
        var tags = snapshot.Links
            .Select(static link => link.Source.GetType().Name)
            .Distinct(StringComparer.Ordinal)
            .ToImmutableArray();

        var mapped = new PortableJournalEntrySnapshot(
            Identity: identity,
            EntryDate: snapshot.Entry.LocalDate,
            Title: title,
            BodyPreview: preview,
            UpdatedAtUtc: snapshot.Entry.UpdatedAtUtc.ToUniversalTime(),
            Tags: tags);

        mapped.Validate();
        return mapped;
    }
}
