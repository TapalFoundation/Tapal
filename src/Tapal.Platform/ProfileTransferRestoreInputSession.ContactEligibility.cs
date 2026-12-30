// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contacts;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    // Scalar controls only; source models are never retained as target authority.
    // 1/2 provisional; 3/4 require the authentic whole-table terminal.
    private byte[]? contactEligibility;
    private long[]? contactRows, contactReceiverBytes;
    private long contactValidationMemory;
    private void AllocateContactEligibility(int count)
    {
        contactEligibility = new byte[count]; contactRows = new long[count];
        contactReceiverBytes = new long[count];
    }
    private void BeginContactEligibility(int item, ProfileTransferSqlTableArchiveHeader header)
    {
        if (!retainValidation || header.TableName != "contacts") return;
        if (contactEligibility![item] != 0) throw Invalid();
        contactEligibility[item] = 1;
    }
    private void CaptureContactEligibility(int item, ProfileTransferSqlArchiveRow row, CancellationToken token)
    {
        if (!retainValidation || row.TableName != "contacts") return;
        if (contactEligibility![item] is not (1 or 2) || row.SourceRowOrdinal != contactRows![item]) throw Invalid();
        var charge = ContactRestoreProjection.RequiredReceiverBytes(row);
        AdmitMemory(charge);
        contactValidationMemory = checked(contactValidationMemory + charge);
        contactReceiverBytes![item] = checked(contactReceiverBytes[item] + charge);
        contactRows[item]++;
        if (!ContactRestoreProjection.TryCapture(row, token, out _)) contactEligibility[item] = 2;
    }
    private void CompleteContactEligibility(int item, ProfileTransferSqlTableArchiveHeader header, long emittedRows)
    {
        if (!retainValidation || header.TableName != "contacts") return;
        if (contactEligibility![item] is not (1 or 2) || contactRows![item] != emittedRows) throw Invalid();
        contactEligibility[item] += 2;
    }
    private bool LocalContactsEligible(int item, long rows) => contactEligibility![item] == 3 && contactRows![item] == rows;
    private void RetireContactEligibility()
    {
        if (contactEligibility is not null) Array.Clear(contactEligibility);
        if (contactRows is not null) Array.Clear(contactRows);
        if (contactReceiverBytes is not null) Array.Clear(contactReceiverBytes);
        contactEligibility = null; contactRows = contactReceiverBytes = null;
        transientMemory = checked(transientMemory - contactValidationMemory); contactValidationMemory = 0;
    }
}
