// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long composerRecoveryConflictIntent;
    private bool TrySetComposerRecoveryConflictOwned(bool value, Func<bool> owns)
    {
        ArgumentNullException.ThrowIfNull(owns);
        var intent = Interlocked.Increment(ref composerRecoveryConflictIntent);
        bool Current() => intent == Interlocked.Read(ref composerRecoveryConflictIntent) && owns();
        if (!Current()) return false;
        // Current canonical conflict is the original plain bool. The native
        // successor must route its ordinary property through this SAME owner
        // and add callback-capable withdrawal followed by a Current recheck.
        composerRecoveryConflict = value;
        return Current() && composerRecoveryConflict == value;
    }
}
