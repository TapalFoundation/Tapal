# CP-003 Account-Transfer & Removal Confirmation UX Policy

## Scope

Defines the v1 UX and safety contract for `CP-003` (`L2716`, `L3110`) covering:
1. Adding, pausing, keeping, removing, and reconnecting accounts without silent side effects.
2. Exporting/importing settings-only backups across devices without credential leakage.
3. Preserving contextual Accounts recovery captions and held post-import states until sign-in, provider verification, and local recovery complete.

## Core Rules

1. **Zero-Secret Export Boundary:** Mail settings export MUST disclose that account addresses, login usernames, and standard sound modes are exported while passwords, app passwords, OAuth tokens, downloaded mail, and imported sound files remain excluded. Export is unavailable when zero configured accounts exist.
2. **Held State After Settings Import:** Imported accounts MUST enter an explicit `HeldAwaitingReconnect` state with newly assigned local account identities; import NEVER marks connections active or overwrites existing configured identities.
3. **Explicit Confirmation for Destructive Account Removal:** Deleting local mail data requires explicit typed or two-step confirmation naming the target account address (`AccountTransferActionKind.RemoveAccountDeleteLocalData`), distinct from keeping a read-only local archive (`RemoveAccountKeepLocalArchive`).
4. **Contextual Close / Keep Recovery Presentation (`L3110`):** While a keep/recovery operation or close-blocking save is active, contextual captions stay visible in the Accounts host outside action-specific gates without auto-navigating away or dropping dirty input.

## Implementation & Tests

- Domain Policy: `Tapal.Core.Domain.AccountTransferConfirmationPolicy` (`src/Tapal.Domain/Domain/AccountTransferConfirmationPolicy.cs`)
- Unit Tests: `tests/unit/Tapal.UnitTests/AccountTransferConfirmationPolicyTests.cs`
