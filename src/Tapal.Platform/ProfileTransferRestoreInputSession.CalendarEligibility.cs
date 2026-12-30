// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    // Per-item scalar controls are included in original Session preflight before
    // allocation. No Calendar row, decoded JSON or mutation capability is retained.
    // 1/2 are provisional supported/unsupported; 3/4 require genuine terminal ACK.
    private byte[]? calendarEligibility;
    private long[]? calendarRows, calendarReceiverBytes;
    private long calendarValidationMemory;
    private void AllocateCalendarEligibility(int count)
    {
        calendarEligibility = new byte[count]; calendarRows = new long[count];
        calendarReceiverBytes = new long[count];
    }
    private void BeginCalendarEligibility(int item, ProfileTransferSqlTableArchiveHeader header)
    {
        if (!retainValidation || header.TableName != "calendar_events") return;
        if (calendarEligibility![item] != 0) throw Invalid();
        calendarEligibility[item] = 1;
    }
    private void CaptureCalendarEligibility(int item, ProfileTransferSqlArchiveRow row, CancellationToken token)
    {
        if (!retainValidation || row.TableName != "calendar_events") return;
        if (calendarEligibility![item] is not (1 or 2) || row.SourceRowOrdinal != calendarRows![item]) throw Invalid();
        var charge = CalendarRestoreProjection.RequiredReceiverBytes(row);
        AdmitMemory(charge); // No factory or async boundary precedes admission.
        calendarValidationMemory = checked(calendarValidationMemory + charge);
        calendarReceiverBytes![item] = checked(calendarReceiverBytes[item] + charge);
        calendarRows[item]++;
        if (!CalendarRestoreProjection.TryCapture(row, token, AdmitSourceZoneMemory, out _)) calendarEligibility[item] = 2;

        void AdmitSourceZoneMemory(long bytes)
        {
            // One identical local-root/UTC analysis here, one at current-row
            // revalidation and one in the ordinary creator. Reserve all three
            // BEFORE this first destination, and retain two receiver shares.
            var total = checked(bytes * 3);
            var receiver = checked(bytes * 2);
            AdmitMemory(total);
            calendarValidationMemory = checked(calendarValidationMemory + total);
            calendarReceiverBytes![item] = checked(calendarReceiverBytes[item] + receiver);
        }
    }
    private void CompleteCalendarEligibility(int item, ProfileTransferSqlTableArchiveHeader header, long emittedRows)
    {
        if (!retainValidation || header.TableName != "calendar_events") return;
        if (calendarEligibility![item] is not (1 or 2) || calendarRows![item] != emittedRows) throw Invalid();
        calendarEligibility[item] += 2;
    }
    private bool CalendarRootsEligible(int item, long rows) =>
        calendarEligibility![item] == 3 && calendarRows![item] == rows;
    private void RetireCalendarEligibility()
    {
        if (calendarEligibility is not null) Array.Clear(calendarEligibility);
        if (calendarRows is not null) Array.Clear(calendarRows);
        if (calendarReceiverBytes is not null) Array.Clear(calendarReceiverBytes);
        calendarEligibility = null; calendarRows = calendarReceiverBytes = null;
        transientMemory = checked(transientMemory - calendarValidationMemory); calendarValidationMemory = 0;
    }
}
