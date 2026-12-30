// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private void QueueNativeMailRulesEditorAction(MailRulesEditorOriginalOperation kind,
        Func<MailRulesEditorOriginalAction, Task> core, string label, bool admittedApply = false)
    {
        if (!CanStartMailRulesEditorAction)
        {
            QueueNativeMailRulesAction(() => Task.CompletedTask, label, intakeRefused: true);
            return;
        }
        _ = TrackMailRulesEditorOriginalAction(kind, original =>
        {
            if (original.ActualNativeRunnerTask is { } runner) return runner;
            original.ObserveBeforeBodyRefusal();
            return original.ActualNativeAttemptTask ?? throw new InvalidOperationException(
                "The original native Rules attempt did not retain its result promise.");
        }, original => QueueNativeMailRulesAction(
            () => RunMailRulesEditorOriginalCoreAsync(original, () => core(original)),
            label, admittedApply,
            admittedApply ? (operation, outcome) =>
            {
                var captured = CaptureOriginalRulesPublicApply(operation, outcome, original);
                return () => RunMailRulesEditorOriginalCoreAsync(original, captured);
            } : null,
            original));
    }
}
