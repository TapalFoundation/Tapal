// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // The already-owned visible/native gate calls this exact original core;
    // it never reacquires that gate or supplies a recovered effect authority.
    private async Task RunMailRulesEditorOriginalCoreAsync(MailRulesEditorOriginalAction original, Func<Task> core)
    {
        if (!OwnsMailRulesEditorOriginalEntry(original))
        { original.ObserveBeforeBodyRefusal(); return; }
        original.ObserveBodyEntry();
        original.OriginalCoreInvocationEntered = true;
        Task actual;
        try { actual = core(); }
        catch (Exception error) { original.OriginalCoreInvocationFailure ??= error; throw; }
        original.RetainOriginalCoreTask(actual);
        await actual;
        original.ObserveBodyReturn();
    }
}
