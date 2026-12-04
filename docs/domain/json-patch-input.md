# JSON Patch Input for `updateData`

## Purpose

Every transition body is merged into instance data
([merge semantics](instance-data-merge-concept.md#merge-semantics--the-sharp-edges-client-facing)), and a merge
cannot express three common edits: remove a key, clear a value with `null`, or change one array element without
resending the whole array. Since vnext#1233 a workflow's **`updateData`** transition can take an
[RFC 6902](https://www.rfc-editor.org/rfc/rfc6902) JSON Patch document instead of a merge body. The operations are
applied to the stored data under the per-instance row lock, so the result is decided on the data as it is at that
moment, never on a snapshot the client read earlier.

It is opt-in per flow. A flow that does not declare it behaves as before, and an array sent to any other transition
is still refused with `Instance:100058`.

## Declaring it

```json
"updateData": {
  "key": "update",
  "target": "$self",
  "triggerType": 0,
  "versionStrategy": "Minor",
  "inputFormat": { "type": "json-patch", "scope": "/documents" }
}
```

| Member | Rule (checked at publish, `WorkflowValidator.ValidateInputFormats`) |
| --- | --- |
| `inputFormat.type` | `merge` (the default, same as omitting `inputFormat`) or `json-patch`. |
| `json-patch` placement | Only on the `updateData` transition. Never together with a `mapping` or an `output` block: the patch is applied to the data as sent. |
| `inputFormat.scope` | Optional, `json-patch` only. A JSON Pointer to a member path in the stored camelCase key form (`/documents`, `/profile/address`). Never the whole document (`""`), at most 1 KiB and 32 segments. Every operation's `path` must be strictly inside it. |

A transition `schema` on the same `updateData` keeps its meaning: it validates the **result** as the caller sees it
(below), not the operations.

## Request

```http
PATCH /{domain}/workflows/{flow}/instances/{instance}/transitions/update?sync=true
Content-Type: application/json-patch+json

[
  { "op": "replace", "path": "/documents/0/title", "value": "Passport (renewed)" },
  { "op": "remove",  "path": "/documents/2" },
  { "op": "add",     "path": "/documents/-", "value": { "title": "Utility bill" } }
]
```

- The document is accepted in one shape only: the **top-level JSON array body** of the public transition endpoint,
  sent without `x-vnext-payload-mode: raw`. A patch inside the envelope (`{ "attributes": [ … ] }`), a raw-mode array,
  a runtime relay, an event or a retry body is refused with `Instance:100064`.
- `Content-Type: application/json-patch+json` is accepted but not required; `application/json` works too. Sent to a
  transition that reads a merge body, the JSON Patch media type is refused with **415** (`Instance:100062`), and a
  top-level array with any media type is refused with `Instance:100058`, as before. This is the one change for merge
  callers: a merge envelope mislabelled `application/json-patch+json` was read as JSON before this release and is now
  refused; every other media type (`application/json`, `application/merge-patch+json`, any other `+json`) is read
  exactly as before.
- `sync=true` and `sync=false` both work, and so does the flow or transition `executionType`
  ([execution type](../runtime/execution-type.md)).

## Operations

Only `add`, `remove` and `replace` are accepted. `test`, `move` and `copy` are refused with `Instance:100059` (an
unknown `op` too). Within those three, the RFC applies as written:

| Operation | Object member | Array element |
| --- | --- | --- |
| `add` | Creates the member, or replaces it if it exists. The parent must exist. | `/arr/2` inserts at index 2 and shifts the rest; `/arr/-` appends; an index past the length is a conflict. |
| `remove` | The member must exist. | `/arr/2` removes that element and shifts the rest; `-` or an index past the end is a conflict. |
| `replace` | The member must exist (a `remove` plus an `add`). | The element must exist. |

- Operations are applied **in order, all or nothing**: one that does not fit refuses the whole document and nothing is
  written.
- A target (or, for `add`, its parent) that does not exist is a **409** (`Instance:100060`), as the RFC requires. A
  path through a scalar is the same conflict.
- Index positions are positions in the stored array at the moment of the apply. If the array can change between the
  client's read and the apply, address elements by content in the flow's design (a keyed object) rather than by index:
  v1 has no `test` operation and no `If-Match` precondition.
- `"value": null` writes a JSON `null`; unlike a merge body, it does not leave the stored value in place.

### Rules this platform adds

| Rule | Refusal |
| --- | --- |
| At most `WorkflowExecution:InstanceDataWrite:JsonPatchMaxOperations` operations (default 100, clamped to 1–1000). | `Instance:100059` before any is read |
| `path` at most 1 KiB and 32 segments; RFC 6901 escaping (`~0`, `~1`). | `Instance:100059` |
| The root `""` is never a target: instance data is always an object and is never replaced whole. | `Instance:100059` |
| Every path segment is in the stored camelCase key form (`firstName`, not `FirstName`); array indexes and `-` always are. | `Instance:100059` |
| A `value` object's keys are camelCased like any stored key; two keys with the same camelCase form, or a repeated member name in an operation, are refused. | `Instance:100059` |
| With a `scope`, every path is strictly inside it. | `Instance:100059` |

Error bodies name the operation index and its `path`, never a value.

## Field security

Which operations a caller may send is decided from the operations and the master schema's rules **before any data is
read**, so the answer is the same whether or not the target exists (`JsonPatchAddressability`). Rule keys are dot
paths without array positions, as for `x-roles` inside array `items` ([field masking](field-masking.md)).

| Rule on the field | A patch may… | Refused with `Instance:100061` |
| --- | --- | --- |
| `x-roles` the caller does not satisfy (hidden) | nothing related to it | the field, anything under it, and every ancestor of it — including removing an element of, or appending to, an array whose items hold the hidden field (fail closed) |
| `x-masking` the caller is not exempt from | overwrite or remove the masked field itself | a strict ancestor of it (it would replace a value the caller only saw masked) |
| `x-encryption` (`encrypt` or `hash`) | write it; the write funnel seals or hashes the value | — |
| `x-storage`, `x-computed` | nothing | the field and every path related to it |

- A write that touches a masked or `x-encryption` value is **never deduplicated**: it always makes a new version, so
  whether a version appeared never confirms a guessed value.
- A value with a reserved prefix (`ENCRYPTED:…`, `HASHED:…`) must be an echo of a value stored under the same rule key;
  otherwise `Instance:100041`.
- A workflow whose master schema cannot be read answers **503** (`Instance:100065`): without the rules the patch is
  refused, never applied unchecked.

## Validation and apply

| Phase | Where | What |
| --- | --- | --- |
| Request | controller + `InstanceCommandAppService.RefuseJsonPatchRequest` | array or media type vs. the transition's `inputFormat` (after the instance lookup, so an unknown instance is still 404) |
| Intake (sync, and the async accept) | `TransitionValidationService` → `JsonPatchInputGate` | kill switch → body shape → parse, limits and conventions → `scope` → transition policy → field security → dry run on the stored data (`IInstanceDataWriteService.PreviewPatchAsync`): conflicts, reserved values, the transition schema and the master schema |
| Apply (order 20) | `CreateTransitionRecordStep` → `InstanceDataWriteService.AppendPatchAsync` | the authoritative run, under the `FOR UPDATE` row lock: apply to the head, strip computed fields, open stored tokens, the transition schema, the master schema, seal and hash, version, write |

- The **transition schema** validates the result as the caller sees it: the fields hidden from the caller are pruned
  first, and with a `scope` only the subtree at the scope is validated. Its errors are `Instance:100059` with the
  member paths rebased onto the document.
- The **master schema** validates the whole result. Its errors are filtered through the caller's plan: a member about
  a field the caller may not see is dropped (`Instance:100059`).
- After the apply, the rest of the hop reads the **result**: `onExecute` tasks, the auto-transition rules and the sync
  response see the new data. The transition record (`InstanceTransitions.Body`) keeps the operations as sent.
- A parent with an open SubFlow takes the patch as data only, like any `updateData` (`HandleUpdateDataDataOnlyStep`).

### When the apply refuses

| Mode | Outcome |
| --- | --- |
| `sync=true` | The refusal goes back to the caller (400 / 409 / 503). Nothing changes: no data row, no transition record, no `ModifiedAt` stamp, and the instance is never faulted. |
| `sync=false` | The accept already ran the dry run, so a refusal at the apply means the data changed in between (another writer, a removed element). The patch is **skipped**: data unchanged, the transition record is closed as failed, Warning `10294 JsonPatchApplySkipped` is logged with the error code, the rest of the hop (`onExecute`, auto transitions) does not run, and the instance stays as it was — never faulted. |
| Either, infrastructure failure | `Instance:100066` (503), the cause logged as Warning `10295 JsonPatchApplyFailed` and never sent. Not faulted. |

A **retry** of a failed `updateData` hop that takes JSON Patch carries no body: the hop's patch was applied when it
ran, so a body would apply it twice. A body is refused with `Instance:100064` before the instance is unfaulted; an
empty `attributes` object counts as no body (the client SDK's retry always sends the envelope).

## Configuration

| Key | Default | Meaning |
| --- | --- | --- |
| `WorkflowExecution:InstanceDataWrite:JsonPatchInput` | `true` | Kill switch. `false` refuses every JSON Patch request with `Instance:100063` (400); it is never read as a merge body instead. |
| `WorkflowExecution:InstanceDataWrite:JsonPatchMaxOperations` | `100` | Most operations per document, clamped to 1–1000. |

## Error codes

| Code | HTTP | When |
| --- | --- | --- |
| `Instance:100059` `JsonPatchInvalid` | 400 | Malformed document or operation, unsupported `op`, limits, root target, non-camelCase segment, colliding keys, out of scope; the transition or master schema refusing the result. |
| `Instance:100060` `JsonPatchConflict` | 409 | An operation does not fit the data (missing target or parent, index out of range, a path through a scalar). |
| `Instance:100061` `JsonPatchProtectedField` | 400 | An operation the caller may not send (field security). |
| `Instance:100062` `JsonPatchMediaNotSupported` | 415 | `application/json-patch+json` sent to a transition that reads a merge body. |
| `Instance:100063` `JsonPatchInputDisabled` | 400 | The kill switch is off. |
| `Instance:100064` `JsonPatchBodyRequired` | 400 | The transition takes JSON Patch but the request does not carry it as the top-level array body; also a retry with a body. |
| `Instance:100065` `JsonPatchSchemaUnavailable` | 503 | The master schema cannot be read, so the field-security rules are unknown. |
| `Instance:100066` `JsonPatchApplyFailed` | 503 | The apply failed for a reason that is not the patch's. Nothing was written. |

## Limits of v1

- No `test`, `move`, `copy`, and no `If-Match`: there is no optimistic precondition on the data.
- `updateData` only. Other transitions, the start transition, events and runtime relays never take a patch.
- Appending to an array whose items hold a field hidden from the caller is refused even though the new element would
  not touch it (fail closed).
- An asynchronous patch refused at the apply stops the rest of its hop; the client learns of it from the transition
  history (the failed record) or the logs, not from the accept response.

## Key implementation files

| Concern | File |
| --- | --- |
| Definition + publish rules | `src/BBT.Workflow.Domain/Definitions/Transitions/TransitionInputFormat.cs`, `Transition.InputFormat`, `Workflow.TakesJsonPatch`, `WorkflowValidator.ValidateInputFormats` |
| RFC 6902 engine | `src/BBT.Workflow.Domain/Shared/Patching/` (`JsonPointer`, `JsonPatchDocument`, `JsonPatchApplier`, `JsonPatchConventions`, `JsonPatchAddressability`, `JsonPatchLimits`) |
| Request | `InstanceController.IsJsonPatchBody` / `IsJsonPatchMedia`, `InstanceCommandAppService.RefuseJsonPatchRequest` |
| Intake gate | `src/BBT.Workflow.Application/Execution/Transitions/Validation/JsonPatchInputGate.cs`, `TransitionValidationService.ValidateJsonPatchAsync` |
| Apply | `CreateTransitionRecordStep.ApplyJsonPatchAsync`, `InstanceDataWriteService.AppendPatchAsync` / `PreviewPatchAsync` |
| Retry | `InstanceRetryAppService.RefuseNonObjectRetryBody` |
| Conformance | `test/BBT.Workflow.Domain.Tests/Shared/Patching/Conformance/` (the vendored json-patch-tests suite) |
