// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System;
using System.Threading.Tasks;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // These two App adapters retire the same original Rules issuer objects.
    // They create no producer, reacquire no owner and preserve the original
    // first failure separately from each real cleanup and observation failure.
    private static Exception? RetireOriginalRulesOperationForRecovery(
        IDisposable? actual, bool isAccount, MailRulesEditorOriginalAction? unfinished, Exception? first)
    {
        if (actual is null) return first;
        try { unfinished?.ObserveOriginalPreparationOperationDisposeEntry(actual, isAccount); }
        catch (Exception error) { unfinished?.ObserveRetirementObservationFailure(error); first ??= error; }
        try { actual.Dispose(); }
        catch (Exception error)
        {
            unfinished?.ObserveOriginalPreparationOperationDisposeFailure(error, isAccount);
            return first ?? error;
        }
        try { unfinished?.ObserveOriginalPreparationOperationDisposeReturn(isAccount); }
        catch (Exception error) { unfinished?.ObserveRetirementObservationFailure(error); first ??= error; }
        return first;
    }

    private static async ValueTask<Exception?> RetireOriginalRulesAdmissionForRecoveryAsync(
        IAsyncDisposable? actual, bool isAccount, MailRulesEditorOriginalAction? unfinished, Exception? first)
    {
        if (actual is null) return first;
        try { unfinished?.ObserveOriginalPreparationAdmissionDisposeEntry(actual, isAccount); }
        catch (Exception error) { unfinished?.ObserveRetirementObservationFailure(error); first ??= error; }
        try
        {
            var originalDispose = actual.DisposeAsync();
            try { unfinished?.RetainOriginalPreparationAdmissionDispose(originalDispose, isAccount); }
            catch (Exception error) { unfinished?.ObserveRetirementObservationFailure(error); first ??= error; }
            await originalDispose;
        }
        catch (Exception error)
        {
            unfinished?.ObserveOriginalPreparationAdmissionDisposeFailure(error, isAccount);
            return first ?? error;
        }
        try { unfinished?.ObserveOriginalPreparationAdmissionDisposeReturn(isAccount); }
        catch (Exception error) { unfinished?.ObserveRetirementObservationFailure(error); first ??= error; }
        return first;
    }
}
