# MCP local draft publication

Draft preparation and historical reconciliation have source implementations; first publication through MCP is currently held until the original selected account can be securely bound. Final executable validation remains pending. This changes the draft-mode behavior of `mail_compose`, `mail_reply`, `mail_forward`, and `mail_calendar_respond`. Clients must use the published schemas; legacy one-call draft saves are no longer the contract.

## Prepare and retain a draft intent

1. Call the appropriate producer with `send` omitted or false. When preparation reaches an intent, the current response is an error with status `draft_prepared_held`, `draftSaved: false` and a `saveIntent`. No draft, queue entry or publication journal has been written by preparation. Earlier source, identity, recipient or size holds can return without an intent.
2. Retain the complete `saveIntent` unchanged for review. It contains the original account, operation, proposed message, destination, timestamps and exact serialized payload. It may include private mail text and Bcc; keep it within the authorized client workflow.
3. Do not assume `mail_draft_publish` can save this new draft. Its caller-held identity claim cannot replace the original selected-account admission. When explicitly reconciling existing publication history, pass only the original complete object as arguments in a standalone call. Do not reconstruct its JSON string, change timestamps, select another folder or generate replacement IDs.

A lost preparation response does not acknowledge a save. Once publication has been invoked, retain the original intent through any error or lost response and observe its original operation before further action. `mail_batch` refuses draft publication; nested preparation retains the same held first-publication behavior. No automatic retry or replacement save is authorized by a held result.

## Interpret the outcome

| Status | Meaning |
| --- | --- |
| `draft_prepared_held` | A bounded intent was prepared, but first publication remains held. Nothing was saved; retain the exact intent for review. |
| `draft_creation_identity_held` | The required original/current account identity could not be established. No new publication is admitted by this result. |
| `draft_saved` / `draft_already_saved` | The original local draft and initial queue insertion were acknowledged. This is historical; it does not certify current row existence or provider delivery. |
| `draft_pending_review` | A complete original plan exists, but no terminal result was observed. Do not resume files or create a replacement identity automatically. |
| `draft_held` | The original publication reached a retained hold. Preserve its identity and review the reason. |
| `draft_not_admitted` / `draft_request_conflict` | The supplied request was refused or conflicts with retained evidence. Do not silently substitute a new request. |
| `draft_outcome_unknown` | Invocation may have taken effect. An exception or cancellation is not evidence of rollback. |
| `draft_result_attention` | Returned details were inconsistent or could not be presented reliably. Retain the original intent; inspect any reported acknowledgement. |

`cleanupAttention` and `auditAttention` are secondary concerns; they do not erase an acknowledged result. No result from this protocol asserts remote delivery.

Call `mail_draft_observe` with the original `accountId` and `operationId` to read historical state without publishing or returning content/storage keys. An absent receipt is only absence at that observation; it does not authorize automatic retry or prove a fresh first-publication admission. If explicitly reconciling an original save, reuse its retained complete intent. The current MCP publish route can compare existing history but cannot begin a new Planned journal or first draft/queue insertion without the original selected-account admission. Use the observation tool for a read-only status check; publication remains separately authorized and is not advertised as read-only.

## Bounds and permissions

MCP admits at most 896 KiB encoded draft arguments/output and 512 Ki decoded argument text characters in aggregate, with 1024 combined recipients and 4096-character identities/recipient fields. Individual schema maxima cannot all be used together. Generated replies, forwarded text and calendar replies must also fit. Actual escaped output is admitted before a save intent is offered; oversized preparation fails without truncation. Attachment upload is not part of this MCP envelope. Source mail with attachments remains held by the existing forward policy. The runtime codec applies additional identity, provider, payload and Unicode checks beyond the JSON schema.

Preparation/publication requires draft permission; reply/forward source reads also require mail-read permission. Calendar responses retain calendar permission checks and require the relevant mail-read/draft permissions; explicit send additionally follows the existing SendActions policy. Observation requires mail-read permission. Argument names and aliases are strict: only one member of each advertised alias group is allowed, and duplicate draft argument keys are rejected at the JSON-RPC/batch conversion boundary.

The limits apply to the draft protocol's admitted payloads. Existing transport/initial JSON parsing, account/folder discovery, native/provider libraries and caller-owned input are not a total-process memory or latency guarantee. No new server-side original-intent content store, automatic retry worker or physical blob deletion is introduced.
