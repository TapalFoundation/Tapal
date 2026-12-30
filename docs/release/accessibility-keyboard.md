# Tapal Accessibility And Keyboard Pass

Phase 10 adds the first explicit accessibility and keyboard workflow pass for
the Avalonia client.

## Keyboard Baseline

- `Ctrl+N`: compose a new message.
- `Ctrl+F`: search the current mailbox view.
- `F5`: refresh the mailbox.
- `Delete`: request delete/trash for the selected message.
- `Ctrl+Enter`: queue send from the composer.
- `Ctrl+K`: open Commands.
- `Ctrl+/`: open the shortcut overlay.
- `Ctrl+Up` / `Ctrl+Down`: move to the previous or next visible message.
- `Ctrl+R`, `Shift+Ctrl+R`, `Shift+Ctrl+F`: reply, reply all, and forward.
- `Ctrl+Shift+A`, `Shift+Ctrl+J`, `Shift+Ctrl+M`: archive, junk, and move.
- `Ctrl+Shift+S`, `Ctrl+Shift+Y`, `Ctrl+Shift+L`: snooze, label/category, and
  flag.

These shortcuts are wired at the main window level so they work without adding a
second command path. They still call the same view-model commands as buttons.
Commands also exposes the same core actions and audits the selected command
after it runs.

Implementation note: Avalonia parses the slash binding as `Ctrl+OemQuestion` in
XAML; user-facing shortcut text remains `Ctrl+/`.

## Accessibility Baseline

- Keep navigation, message lists, composer fields, settings, and release
  readiness in normal Avalonia controls.
- Avoid custom-drawn controls for core workflows until they have explicit
  keyboard and screen-reader behavior.
- Keep destructive operations visible and policy-gated rather than hidden behind
  icon-only controls.
- Preserve text wrapping in dense panels so long subjects, account paths, and
  release evidence do not overlap.

Before beta, run platform screen-reader smoke tests on current release desktop
targets macOS and Windows. Linux development support remains, but a future
Linux release needs its own screen-reader certification.
Before 1.0, add repeatable UI automation for focus order, platform screen-reader
announcements, and full keyboard-only compose/search/delete/recovery flows.
