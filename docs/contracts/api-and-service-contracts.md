# API and Service Contracts

## Purpose

This page summarizes stable contracts used by clients, Orchestration, Execution, workers,
and remote runtimes. It is the starting point before changing route shapes, request/response
DTOs, error envelopes, or service invocation payloads.

## Boundaries

Controllers bind HTTP routes and translate results. Application services own use-case
contracts. Execution receives task envelopes only. Workers consume distributed event
contracts. Remote services call public runtime APIs rather than internal repositories.

## Contract Map

| Contract | Direction | Stability notes |
| --- | --- | --- |
| Instance start/transition APIs | Client -> Orchestration | Route, response status, sync/async semantics are client contracts. |
| Function APIs | Client -> Orchestration | `state`, `data`, `view`, `schema`, authorization, [`instance-correlation`](../runtime/instance-correlation-tree.md). |
| Task envelope | Orchestration -> Execution | Strongly typed binding and task type discriminator. |
| Remote app services | Runtime -> Runtime | Uses public instance/function routes with forwarded headers. |
| Domain events | Orchestration -> Outbox -> Inbox | Event payloads are distributed contracts. |
| JSON validation errors | Runtime -> Client | Error code/detail shape should remain stable. |

## HTTP Function Contracts

| Endpoint family | Behavior |
| --- | --- |
| `GET /{domain}/workflows/{workflow}/instances/{instance}/functions/state` | Conditional state response, available transitions, role filtering, ETag, child correlations, workflow function discovery links, incident summary. |
| `GET /{domain}/workflows/{workflow}/instances/{instance}/incidents` | Paged error-boundary incident history (newest first); since 0.0.95 no in-process `queryRoles` gate — the gateway decides via `authorize?queryRoles=true`; never carries stack traces. |
| `GET /{domain}/workflows/{workflow}/instances/{instance}/functions/tasks` | Full task execution history in execution order (unpaged); since 0.0.95 the `queryRoles` decision belongs to the gateway (`authorize?queryRoles=true`). Execution metadata + fault reason only — journaled payloads are not exposed on any API. |
| `GET /{domain}/workflows/{workflow}/instances/{instance}/functions/actions?taskId={id}` | Action history (execution sub-steps) of one task journal row in execution order (unpaged); `400` (`Instance:100039`) without a valid `taskId`, `404` (`Instance:100038`) when the task is not the instance's own. Same `queryRoles` gate. |
| `GET /{domain}/workflows/{workflow}/instances/{instance}/functions/data` | Latest data, optional extensions, ETag. |
| `GET /{domain}/workflows/{workflow}/instances/{instance}/functions/view` | Backend-driven view selection. |
| `GET /{domain}/workflows/{workflow}/instances/{instance}/functions/schema` | Transition-aware schema. |
| `GET\|HEAD /{domain}/workflows/{workflow}/instances/{instance}/functions/file?file={guid}` | Raw bytes of an `x-storage` file of this instance (latest data only, no SubFlow descent). State `queryRoles` -> `403` (decided before the file is located), `x-roles` on the path, an unknown or invalid stored handle -> `404` (`Instance:100049`), missing `file` -> `400` (`Instance:100048`), store down -> `503` (`Instance:100047`), master schema unavailable -> `503` (`Instance:100050`), foreign `{domain}` -> `NotFoundDomain`. `ETag`/`If-None-Match` `304`, `Range` `206`/`416`, `Accept-Ranges`, `Content-Disposition` (`attachment` for HTML/SVG/XML/script types), `Content-Security-Policy: sandbox; default-src 'none'`, unparseable stored type -> `application/octet-stream`, `Content-Encoding: identity`. See [File Storage](../runtime/file-storage.md). |
| `POST /{domain}/workflows/{workflow}/files?path={field}&name={name}[&version=]` | Streamed upload for an `x-storage` field whose `transport` is `stream` or `any`: the raw body (`Content-Type` = the file's media type, `Content-Length` required) is stored through the field's Dapr binding and answered `201` with a ticket `{ file, component, path, name, mimeType, size, eTag, expiresAt }` (`size`/`eTag` from the bytes received). A start or transition claims it once by sending `{ "file": "<ticket.file>" }` at the same path (same flow and component) before `expiresAt`. Unknown path, an `inline`-only field, no `Content-Length` or a body that does not match it -> `400` (`Instance:100048`); body above `FileStorage:Upload:MaxBytes` -> `413` (plain `ProblemDetails`, no `Instance:` code, nothing stored); store down -> `503` (`Instance:100047`). No runtime authorization, like `start`. See [File Storage](../runtime/file-storage.md#streamed-uploads-transport). |
| `PATCH /{domain}/workflows/{workflow}/instances/{instance}/transitions/{transition}` | Runs a transition sync or async. |
| `GET /{domain}/functions` | Lists domain function definitions, including `verbs[]` and input/output schema and view references. |
| `GET\|POST\|PATCH\|DELETE /{domain}/functions/{function}` | Invokes a custom domain function. `GET /{function}` invokes — it is not a metadata route. |
| `GET\|POST\|PATCH\|DELETE /{domain}/workflows/{workflow}/instances/{instance}/functions/{function}` | Invokes a custom instance function. |
| `GET /{domain}/functions/{function}/info` | Describes a custom domain function: verbs, scope, executable href, and view/schema hyperlinks. |
| `GET /{domain}/functions/{function}/view?target=input\|output` | Returns the view the function's `inputView`/`outputView` resolves to. |
| `GET /{domain}/functions/{function}/schema?target=input\|output` | Returns the schema the function's `inputSchema`/`outputSchema` resolves to. |
| `GET /{domain}/workflows/{workflow}/instances/{instance}/functions/{function}/info` | Same description, resolved against the instance. |
| `GET /{domain}/workflows/{workflow}/instances/{instance}/functions/{function}/view?target=input\|output` | Instance-bound view resolution. |
| `GET /{domain}/workflows/{workflow}/instances/{instance}/functions/{function}/schema?target=input\|output` | Instance-bound schema resolution. |
| `GET /{domain}/workflows/{workflow}/instances/{instance}/functions/catalog` | Lists the workflow's declared functions, role-filtered, each linked to its `info` endpoint. |

### File storage errors (`x-storage`)

On `start` and transition bodies for a flow whose master schema declares `x-storage`, and on the streamed upload
route ([File Storage](../runtime/file-storage.md)):

| Code | HTTP | When |
| --- | --- | --- |
| `Instance:100048` `FileReferenceInvalid` | `400` | `content` and `file` together, invalid base64, a content-less reference that is neither at the same path in the instance's latest data nor an unclaimed streamed upload made for this flow, path and component (always on `start` unless it is such an upload), inline `content` for a `transport: stream` field, or a `file` node that is not a valid handle (GUID file id, allowed component). On `POST …/files`: unknown path, an `inline`-only field, no `Content-Length`, or a body that does not match it |
| `Instance:100047` `FileStoreUnavailable` | `503` | The binding failed; answered synchronously before any `202`, a failing `start` creates no instance. Also when stored bytes do not match their handle (`size`/sha256) on `functions/file`, `internal/file` and `GetFileAsync`; nothing is served |
| — (`413`) | `413` | `POST …/files` with a body above `FileStorage:Upload:MaxBytes`; plain `ProblemDetails` without an `Instance:` code, decided from `Content-Length` before any byte is read |
| `Instance:100049` `FileNotFound` | `404` | `functions/file` / `internal/file` only |
| `Instance:100050` `FileSchemaUnavailable` | `503` | The flow's master schema cannot be loaded and the body carries a `content`/`file` member; answered before any persist or `202`, retry. Also on `functions/file` / `internal/file` |
| `Instance:100051` `FlowVersionNotActivated` | `404` | The requested flow version is published but above the flow's activation ceiling (registry `defaultVersion`); pass the exact version or move the default |
| `Instance:100052` `FlowDefaultVersionInvalid` | `409` | The flow's registered `defaultVersion` does not resolve to a published version |
| `Instance:100053` `VersionRegistryUnavailable` | `503` | The version registry could not be read (transient); resolution fails instead of falling back to latest |

### Request body shape (`Instance:100058`)

Instance data is a JSON object that every body is merged into key by key
([instance data merge](../domain/instance-data-merge-concept.md#merge-semantics--the-sharp-edges-client-facing)):

| Code | HTTP | When |
| --- | --- | --- |
| `Instance:100058` `InstanceDataNotAnObject` | `400` | The body (`attributes`, or a raw-mode body) is an array, a string, a number or a boolean, on a transition, start or retry **without a mapping** — refused before admission, nothing is touched (`target: attributes`). Also a top-level non-object body sent without `x-vnext-payload-mode: raw`, which cannot be bound to the envelope (`target: body`; it answered 500 before). A transition with a mapping takes any JSON body |
| `Instance:100058` (task / mapping output) | — | A task output (or its output mapping) that is not an object fails that task (`target`: the task key): its error boundary decides, an unhandled one faults the instance. A failed task response keeps its own failure (its error body is not written). A transition mapping that returns one fails the step and faults the instance; a start mapping fails the start with `400` (with `history: none` the start mapping runs in the start hop, so the instance faults instead). A JSON `null` output writes nothing |
| `Instance:100058` (retry) | `400` | A retry body that is not an object for an unmapped failed transition, refused before the instance is unfaulted (it stays Faulted). On a parent whose failure sits in a SubFlow child the parent refuses any non-object body, since it cannot see the child's mapping; retry the child itself |

### JSON Patch input (`Instance:100059`–`Instance:100066`)

An `updateData` transition declared `inputFormat: { type: json-patch }` takes an RFC 6902 document as the top-level
array body of `PATCH …/transitions/{key}`; `Content-Type: application/json-patch+json` is accepted, not required.
Full contract, operations and field-security rules: [JSON Patch Input](../domain/json-patch-input.md).

| Code | HTTP | When |
| --- | --- | --- |
| `Instance:100059` `JsonPatchInvalid` | `400` | Malformed document, unsupported `op` (`test` / `move` / `copy`), limits, root target, non-camelCase segment, out of `scope`; the transition or master schema refusing the result |
| `Instance:100060` `JsonPatchConflict` | `409` | An operation does not fit the stored data (missing target, index out of range) |
| `Instance:100061` `JsonPatchProtectedField` | `400` | An operation the caller may not send (`x-roles`, masked ancestor, `x-storage`, `x-computed`) |
| `Instance:100062` `JsonPatchMediaNotSupported` | `415` | `application/json-patch+json` sent to a transition that reads a merge body |
| `Instance:100063` `JsonPatchInputDisabled` | `400` | `WorkflowExecution:InstanceDataWrite:JsonPatchInput` is `false` |
| `Instance:100064` `JsonPatchBodyRequired` | `400` | The document is not the top-level array body (envelope, raw mode, relay, event), or a retry carries a body (an empty `attributes` object counts as none) |
| `Instance:100065` `JsonPatchSchemaUnavailable` | `503` | The master schema cannot be read |
| `Instance:100066` `JsonPatchApplyFailed` | `503` | The apply failed for a reason that is not the patch's; nothing written |

### Custom function verbs and payload validation

A custom function may declare `verbs[]` and an `inputSchema`. Both are opt-in — a function that
declares neither accepts every routed verb and any body, which is the pre-existing behavior.

| Condition | Response |
| --- | --- |
| Verb not in declared `verbs[]` | `405 Method Not Allowed` with an `Allow` header listing the declared verbs. |
| Body present and fails `inputSchema` | `400` with field-level validation errors (same shape as transition schema validation). |
| `outputSchema` | Never enforced; declarative contract for clients only. |

All four contract slots may be authored as a single reference **or** as rule-based entries evaluated
in declaration order. When no entry matches, no contract applies to a view: `/info` reports
`hasView`/`hasSchema` false and the content routes return `404` (`Function:800004`). A rule-based
`inputSchema` with no match rejects a request that carries a body with `400` (`Function:800006`).
An unrecognized `target` is `400` (`Function:800005`). See
[Function Contract Resolution](../runtime/function-contract-resolution.md).

### State response: function catalog pointer

The state response points at the workflow's function catalog rather than carrying the list:

```jsonc
"functions": {
  "hasFunctions": true,
  "href": "/api/core/workflows/onboarding/instances/{id}/functions/catalog"
}
```

`hasFunctions` is `workflow.Functions.Count > 0`. The href is always emitted; the flag lets a client
skip the call when the flow ships no functions.

The list is **not** inlined because resolving it costs one component read per declared function plus a
role evaluation each — work that does not belong on a response served on every long-poll, and that is
wasted for clients which never look at functions.

`functions` is **not part of the ETag material**: `hasFunctions` belongs to the flow version, which the
fingerprint already covers. See
[Instance Function Cache and Fingerprint ETag](../runtime/state-function-cache-and-etag.md).

### Function catalog (`catalog`)

```
GET /{domain}/workflows/{workflow}/instances/{instance}/functions/catalog
```

Returns `{ "functions": [ { name, version, scope, labels, href } ] }` in declaration order. `labels` is
the function component's `attributes.labels` in its `[{ language, label }]` form, omitted when the
component declares none. Each href matches
the function's `scope`: `D` links to the domain `info` route, `F` and `I` to the instance one — the
domain route rejects the latter two with `403`, so linking them there would be a dead link.

**Role-filtered** through the same `IFunctionAccessPolicy` as execution and `/info`, so a function the
caller could not invoke is not advertised and every link is actionable. A reference whose component
cannot be resolved is omitted rather than failing the catalog.

### Function discovery (`/info`)

`/info` and the four content routes are `GET`-only and carry no ETag/304. All six run the same scope
gates as execution, so a caller denied on execution gets `403` rather than a description. Note that
`function.roles` is **not** among those gates on either surface — custom-function execution enforces
scope only, and `function.roles` is evaluated by `authorize` alone.

### `authorize` targets

Full reference — what each selector evaluates, the subflow leaf-only rule, parent-retained transitions,
role resolution and the audit line: [The `authorize` Function](../domain/authorize-function.md). The
summary below is the API-surface view.

Since 0.0.94 this function is not merely a description of the runtime's gates — **it is the
enforcement point**, consulted by the Internal Gateway. The read surfaces and
`POST .../longpoll/ack` no longer evaluate `queryRoles` or the interaction gate themselves.

`GET .../instances/{instance}/functions/authorize` takes **exactly one** of four query-string
selectors (zero or two is a request error, not a silent default):

| Selector | Question | Descends into an active SubFlow? |
|---|---|---|
| `?transitionKey=` | may this transition be triggered (state **and** roles) | only when the parent does not retain it — `cancel`, `exit`, `updateData` and an in-state shared transition are answered against the parent, matching execution |
| `?functionKey=` | may this **custom** function be invoked | yes |
| `?queryRoles=true` | may this instance be read (the whole built-in read family) | yes — decided at the deepest active leaf only; the levels above are not ANDed |
| `?ack=true` | may `POST .../longpoll/ack` be called | follows the endpoint's own rule: descends while this instance is not the one awaiting; **allowed** when nothing in the chain is awaiting, because the endpoint answers `Ok()` idempotently there |

There is no per-built-in-function selector: `state`, `data`, `view`, `schema`, `master`, `tasks`,
`actions` and the incident routes share one `queryRoles` verdict. A caller who may not read `state`
may not read `data` either.

`data` is the one asymmetry worth stating explicitly: its **content** does not descend (it serves the
polled instance's attributes) while its **authorization**, its ETag and its `extensions` do
([state-function-cache-and-etag](../runtime/state-function-cache-and-etag.md)). Authorization follows where the
instance actually is; content follows what the client holds.

Starting an instance has its own, workflow-scoped route, because there is no instance to address yet:
`GET .../workflows/{workflow}/functions/authorize?type=instance[&version=x]` evaluates the workflow's
`startTransition.roles` with no instance (instance-bound grants never match). The gateway gates
`POST .../instances/start` on it — [details](../domain/authorize-function.md#starting-an-instance--typeinstance).

A refusal is `403` with a body of `{"allowed": false}`. A consumer that reads only the `200` turns
every refusal into "no answer".
Built-in system functions (`state`, `view`, `data`, `schema`, `authorize`, `permissions`,
`instance-correlation`, `human-task`, `master`, `catalog`, `file`) have no `sys-functions` component and return `404`
from `/info`.

The HTTP `QUERY` method is **not supported** — declaring it is a component validation error and no
route accepts it. Surrounding tooling (Swagger/OpenAPI, gateways, client SDKs) does not handle an
unrecognised method yet; model body-carrying reads as `POST`. See
[Function Handler Architecture](../domain/function-handler-architecture.md) § Custom Function Contract.

### Component labels on the state, view, schema and master responses

Each of these responses carries the display labels of the thing it describes, in the definition's
own `[{ language, label }]` form — every language, not one resolved for the caller; the client
picks. The field is omitted when the definition declares none.

| Response | Field | Source |
| --- | --- | --- |
| `functions/state` | `stateLabels`, each `transitions[].labels` and `transitions[].target.labels` | The displayed state's, each transition's and each target state's `labels` — see [current state and transition targets](#state-response-current-state-and-transition-targets). |
| `functions/view` | `labels` | The view component's `labels`, for a local view and for one resolved from another domain alike. The older `label` string is unchanged. |
| `functions/schema`, `functions/master` | `labels` | The schema component's `attributes.labels`. |

Labels are a property of the component version. A schema component already in the component cache
from an earlier build carries no `labels` until its next publish or until the cache entry expires.

### View response: display modes

The view response keeps `display` as the SDI (single-document) string and adds a `modes` object
carrying `{ sdi, mdi }`. Clients predating MDI support keep reading `display` unchanged. See
[View Display Modes](../domain/view-display-modes.md).

### State response: correlation lists

The state response exposes child correlations through two lists, and clients must pick the one
matching their intent:

| Field | Contents |
| --- | --- |
| `activeCorrelations` | Open correlations only. Stable, long-standing semantics — safe for "is a sub item still running". |
| `correlations` | Full set, active **and** completed, ordered by `createdAt` ascending. Each entry carries `isCompleted`, `completedAt`, `terminalOutcome` (`completed` / `faulted` / `canceled`), `currentState`, `stateChangedAt`. Use this to reconstruct which sub items ran and how each ended. |

Both merge the active subflow's own corresponding list when the parent is inside a subflow, so a
nested chain stays consistent. `correlations` is read through a dedicated query, so under
concurrent completion its active subset can be a moment fresher than `activeCorrelations`.
Changes to the correlation set participate in the state ETag — see
[state-function cache and fingerprint ETag](../runtime/state-function-cache-and-etag.md).

### State response: current state and transition targets

The state response describes the displayed state and every transition's target state with the
same vocabulary, so a client renders both with one code path — "Approve → Approved" instead of the
keys `approve` and `approved`, and knows a transition enters a sub-flow without reading the
workflow definition:

```jsonc
{
  "state": "review", "stateType": "intermediate", "stateSubType": "human",
  "stateLabels": [ { "label": "İnceleme", "language": "tr-TR" } ],
  "transitions": [
    { "name": "ask-ai", "kind": "stateTransition",
      "labels": [ { "label": "Yapay Zekâya Danış", "language": "tr-TR" } ],
      "target": {
        "key": "ai-review", "stateType": "subFlow", "stateSubType": "none",
        "labels": [ { "label": "Yapay Zekâ İncelemesi", "language": "tr-TR" } ],
        "subFlow": "ai-assist"
      },
      "href": "...", "view": { ... }, "schema": { ... } }
  ]
}
```

- Labels — the transition's `labels`, `stateLabels`, `target.labels` — are the definition's own
  `[{ language, label }]` list: every language, not one resolved for the caller; the client picks.
  Omitted when the definition declares none.
- `stateType` / `stateSubType` and `target.stateType` / `target.stateSubType` are camelCase enum
  names (`intermediate`, `subFlow`, …; `none`, `human`, `success`, …).
- `stateSubType` and `stateLabels` describe the same state as `stateType`: the active subflow's
  state while one runs, otherwise the instance's own.
- `target.key` is the target state key, with `$self` resolved to the state the transition is listed
  in (for a scheduled entry, the job's source state). `target.subFlow` — only when the target is a
  `subFlow` state — is the key of the flow that state starts.
- A target state that no longer resolves leaves `target` with its raw `key` only; a transition that
  no longer resolves carries no `target` and no `labels`.
- During an active-subflow window the subflow's own entries are passed through as the subflow
  described them; a parent-added shared transition is described against the parent's definition.

### State response: scheduled transitions inside `transitions`

The transitions the runtime has already armed to fire automatically ride in the **same
`transitions` list** as the caller-triggerable entries, discriminated by `kind`, so a client can
render countdowns and upcoming-action information without polling anything else:

```jsonc
"transitions": [
  { "name": "pay", "kind": "stateTransition", "href": "...", "view": { ... }, "schema": { ... } },
  { "name": "payment-timeout", "kind": "scheduled", "executeAtUtc": "2026-08-03T14:30:00Z",
    "href": "...", "view": { "hasView": false, ... }, "schema": { "hasSchema": false, ... },
    "annotations": { "ui/countdown": "visible" } }
]
```

- `kind: "scheduled"` ⇒ the entry carries `executeAtUtc`. It also carries the uniform
  `href`/`view`/`schema` link objects with `hasView`/`loadData`/`hasSchema` hardcoded `false` — a
  temporary concession for domain clients that expect all three on every item. The href is **not**
  callable: scheduled transitions stay System-actor-gated at execution. Every other kind never
  carries an `executeAtUtc`.
- `annotations` — on scheduled entries as on every other kind — is the transition definition's,
  omitted when none is declared. For a scheduled entry it is resolved through the job's source state
  (scheduled transitions are only armed from a state's own `scheduledTransitions`); if that state or
  transition no longer resolves, the entry is still listed, without annotations.
- Built from the **persisted job state**: active `InstanceJob` rows of type `ScheduledTransition`
  whose `ExecuteAt` was captured at scheduling time — the exact instant the scheduler was armed
  with, never a re-evaluation of the transition's timer script. Scheduled entries are appended
  after the caller-triggerable entries, ordered by `executeAtUtc` ascending.
- `name` is the transition key; `executeAtUtc` is always UTC with the `Z` designator.
- Scheduled entries are **not role-filtered**, unlike the caller-triggerable ones: a scheduled
  transition fires regardless of the caller, so the entry is a fact about the instance, not a
  caller capability.
- Scheduled entries always describe the **polled instance itself** — during an active-subflow
  window they are not merged with the subflow's own schedule (poll the subflow instance for it).
- Rows persisted before the `ExecuteAt` column existed are omitted rather than emitted without a
  time; they age out as their jobs fire or are cancelled.
- A scheduled entry may briefly remain visible with a past `executeAtUtc` while the fired
  transition's pipeline is still settling — the entries reflect the persisted job rows, and the
  row is marked processed when the handler completes.
- **Known freshness gap (accepted, issue #864)**: changes to the scheduled-job set deliberately do
  **not** participate in the state ETag. When the job set changes without a state/status delta —
  a same-state re-arm via `updateData`/`$self`, an inline A→B→A chain, or a fired job rejected
  under a lock conflict — a client validating with `If-None-Match` keeps receiving `304` and holds
  a stale `executeAtUtc` until the next fingerprint-visible change. Clients that need the fresh
  time after triggering such an update should re-fetch without the ETag. See
  [state-function cache and fingerprint ETag](../runtime/state-function-cache-and-etag.md).

### State response: the workflow `timeout` block

A flow may declare a workflow-level `timeout`. When one is armed for the polled instance, the state
response carries it as its own top-level block so a client can render a countdown — "auto-cancels at
HH:MM" — without polling anything else:

```jsonc
"timeout": {
  "key": "abandoned", "executeAtUtc": "2026-09-21T14:30:00Z",
  "target": { "key": "cancelled", "stateType": "finish", "stateSubType": "cancelled",
              "labels": [ { "label": "İptal Edildi", "language": "tr-TR" } ] },
  "annotations": { "ui/countdown": "visible" }
}
```

- **Not a `transitions[]` entry, deliberately.** A workflow timeout is instance-scoped rather than
  state-scoped, armed once at start and never re-armed, and is keyed by the virtual `$timeout` — so
  it has no callable transition key and cannot carry the uniform `href`/`view`/`schema` link objects
  every `transitions[]` item does.
- `key` and `target` come from the **effective** timeout: the parent-supplied
  `subFlow.overrides.timeout` when the instance was started with one, otherwise the workflow's own.
  The same resolver feeds the arm and the fire path, so the deadline a client is shown is the one
  the runtime will act on.
- `target` is described exactly as a `transitions[]` entry's `target` — key, type, sub type, labels,
  and `subFlow` for a subFlow state (see
  [current state and transition targets](#state-response-current-state-and-transition-targets)) —
  resolved in the polled instance's own definition, since an override names the child's state. A
  target that does not resolve keeps its raw `key` only.
- `annotations` is the effective timeout's `timeout.annotations`, omitted when none is declared. An
  override **replaces** the child's timeout as a whole, annotations included — they are never merged
  with the child's own.
- `executeAtUtc` is read from the **persisted job state** — the active `InstanceJob` row of type
  `Timeout`, carrying the exact instant the scheduler was armed with (mapping script included),
  never a re-evaluation. Always UTC with the `Z` designator, and it never changes after the arm.
- **Omitted entirely** (not emitted as `null`) when no timeout resolves, when no timeout job is
  armed, when the row predates the `ExecuteAt` column, or **as soon as the polled instance's own
  status is terminal**. That last guard is load-bearing: the job row is closed by an asynchronous
  cleanup chain (outbox → Dapr → Inbox → `cancel-cleanup`), so a finished instance can still carry
  an active timeout row — indefinitely if that delivery is degraded.
- Always describes the **polled instance itself**; never merged from, nor descended into, an active
  subflow. Poll the subflow instance for its own deadline.
- May briefly show a **past** `executeAtUtc` while a fired timeout's pipeline is still settling. The
  instance is Busy in that window and the past instant is the honest answer; filtering on wall clock
  would make the body a function of time while its ETag is a function of state.
- **No freshness gap**, unlike the scheduled entries above: the instant is immutable after the arm
  and the block's presence tracks the instance status, which is already fingerprint material. No
  `InstanceStateFingerprint` member was needed.
- Caveat worth passing to clients: `timeout.timer.reset` is **read nowhere** in the runtime, so the
  deadline always means "not finished within `duration`, counted from instance start" and never
  "idle for `duration`", whatever the definition declares. See `vnext-meta/known-issues.json`
  → `workflow-timeout-reset-not-implemented`.

### Instance metadata: `status` vs `effectiveStatus`

`GET …/instances/{instance}`, every item of the list view and `GetInstanceTask` (type 19) carry both
in `metadata`:

| Field | Meaning |
|---|---|
| `status` | This instance's own row status. A parent is `Busy` for its child SubFlow's entire lifetime by design, so on its own it only says "something is in flight". |
| `effectiveStatus` | What a client observes: the deepest active SubFlow's status while one is running, otherwise the same value as `status`. The status counterpart of `effectiveState`. |

**`effectiveStatus` is the field to branch on**, and it is the same value the state function reports
as its own `status` — the two surfaces never disagree, including in the SubFlow completion window
(where both answer `Busy` while the parent resumes). Sync `start`/`transition` responses carry it
too; an async `202` does not (it answers from the admission decision, and the client polls the state
function next).

Additive — `status` is unchanged. Instance queries may also filter and sort on
`effectiveStatus`, but a filter matches the **stored** column rather than the served value; see
[instance filtering](../runtime/instance-filtering-and-queries.md).

### Instance metadata: `type`

The same three surfaces carry `metadata.type` — how the instance was **started**:

| Value | Meaning |
|---|---|
| `R` | Root — started directly through `POST …/instances/start`, an event, or a start-trigger task. |
| `S` | SubFlow child — started by a parent's SubFlow state. |
| `P` | SubProcess child — started by a parent's SubProcess task or SubProcess state. |

Stamped once at creation and never updated, so the origin stays answerable long after the instance
has finished — which is what makes it usable for reporting, unlike the `parent.*` metadata it is
derived from (a JSON blob in a `text` column). It is derived from the presence of a parent id, so a
workflow whose definition declares `type: "S"` but is started directly is correctly reported as `R`.

Additive and independent: the `parent.*` ExtraProperties contracts are unchanged and remain the
source of truth for the parent/child relationship itself. `type` says a child *was created by* a
parent, not that the correlation is still open. Null only on a cross-domain response from a runtime
that predates the field. Filterable and sortable as **`instanceType`**, not `type` — see
[instance filtering](../runtime/instance-filtering-and-queries.md) for why. Not carried in the state
function body, so `ResponseShapeVersion` is unaffected.

### State response: incident block

The state body always carries an `incident` block so a client can explain a Faulted or waiting
instance deterministically. It carries **links, not content**:

```jsonc
"incident": {
  "hasActiveIncident": true,
  "active":  { "href": "/api/v1/core/workflows/onboarding/instances/{id}/incidents/active" },
  "history": { "href": "/api/v1/core/workflows/onboarding/instances/{id}/incidents" }
}
```

- `hasActiveIncident` is the instance's denormalized flag. `active` is present **only** while it is
  true, so a client follows the link exactly when there is something to fetch. `history` is always
  present. The same block, byte for byte, is `metadata.incident` on `GET …/instances/{instance}` and
  on every item of the list view.
- **Why links.** Embedding a summary made the state function read the incident table on the runtime's
  hottest path, duplicated what the history endpoint already returns, and left a real staleness hole:
  resolving incident A and raising incident B inside one parked state moved no fingerprint member, so
  a client validating with `If-None-Match` kept its `304` and went on showing A. With only the flag
  and two static links, that hole cannot exist.
- `hasActiveIncident` **is** in the ETag material (`InstanceStateFingerprint.HasActiveIncident`), so
  raising or resolving an incident without a state change still moves the ETag. Shape version `v9`.
- When the instance delegates to an active subflow, `active.href` addresses the **subflow that owns
  the incident**; `history.href` always addresses the polled instance, because that link answers
  "what has gone wrong with the thing I asked about".
- Visible to every caller who passes the state function's `queryRoles` gate. **Never** a stack trace
  on any of these surfaces — operators read those from the logs / APM.

### `GET …/instances/{instance}/incidents/active`

Returns the newest unresolved incident: the target of `incident.active.href`. Same `queryRoles` gate
as the state function, and no stack trace.

- **`404` (`Instance:100037`) is a normal answer, not a failure.** The link is advertised while the
  flag is set, but a successful retry resolves the incident and a client may follow the link just
  after that. Treat a 404 here as "re-read the state", never as an error to surface.
- A caller who fails the role gate gets `403`, not `404`, so "no incident" and "not allowed to know"
  stay distinguishable.

### `GET …/instances/{instance}/incidents`

Pages the full history (`items`, `page`, `pageSize`, `hasNext`, `hasActiveIncident`), newest first;
`pageSize` is clamped to 100. Incidents are unbounded — their own table, cascade-deleted with the
instance — and nothing is capped inline any more, because no surface embeds them.

- **One failure produces one incident.** An abort, or an unhandled task failure with no matching
  rule, leaves a single row, and it is the boundary's own verdict: `boundaryAction` present when a
  rule resolved one, omitted when none did. Earlier builds emitted a second, pipeline-layer row
  (`errorCode: "ErrorBoundaryAbort"`, `errorLayer: "Pipeline"`, no task attribution) that became the
  active one and hid the verdict. A client counting on two rows per failure has to adapt.
- **`retryCount` is always `0` today.** The field is filled from the resolved boundary's retry
  policy, which the execution engine does not attach to the action result. Read the attempt count
  from instance data written by the task's own mapping instead.

### Retry: `POST …/instances/{instance}/retry`

- Accepts only a **Faulted** instance; anything else is `400` with `Instance:100027`.
- An instance of a `history: "none"` flow is never retryable: `409` with `Instance:100045`, before any
  other check. Its `GET …/transitions`, `functions/tasks` and `functions/actions` answer `200` with
  empty lists ([History Mode](../runtime/history-mode.md)).
- The optional body's `attributes` are merged into instance data *before* the re-executed
  transition's OnExecute runs, so the same task can take a different path on the retry.
- Unfaulting closes **every** open incident on the instance, not just the newest, and clears
  `hasActiveIncident`. The history rows stay, marked resolved, so `incident.active` disappears from
  the block while `history` keeps answering.
- A retry whose work faults again answers `200` with `"status": "F"` in the body, and that status is
  durable: the instance stays Faulted and **can be retried again**. Earlier builds answered `F` and
  then settled the instance back to `Active`, which left it unfinished and permanently unretryable —
  a client that worked around this by treating `F`-with-`Active` as terminal should drop that
  workaround.
- Retry re-runs the instance's latest **unfinished transition record**. A hop that fails before its
  record is saved — its `mapping` throws, the merged data fails the master schema, the instance key is
  taken — now saves that record unfinished first (best effort), so retry re-runs it (vnext#1252). Earlier builds
  saved nothing and retry answered `400` with `Instance:100028`. This covers the hops a caller asks
  for: manual transitions, `updateData` and the reserved `cancel`. An automatic, scheduled or event hop
  is still not re-run by retry (vnext#1338).
- The re-run hop gets the **retry's** body, never the failed request's: a mapping runs on what the
  retry sends. The failed request's body stays on its record (`GET …/transitions`) for a client that
  wants to send it again.

### Reserved `cancel` on a Faulted instance

- The reserved `cancel` is the one transition a **Faulted** instance admits (vnext#1252); every other
  key still answers `400` with `Instance:100018`, as do Completed and Passive instances for every key,
  `cancel` included.
- It closes the instance (Completed, in the cancel's target state), resolving its open incidents; its
  `availableIn`, schema, `mapping` and tasks apply as on an Active instance, and it also cancels the SubFlow
  children the parent's fault left Faulted. It always runs synchronously: `200` with the outcome, even for
  `sync=false`.
- A cancel that fails ends Faulted again, with its own incident and record: retry re-runs the cancel. One
  that loses the race to a retry or another cancel answers `409` (`Instance:100002`); send it again.
- The state body of a Faulted instance lists no `availableTransitions`, so the cancel is not offered
  there.
- A failed hop's sync answer reports the instance as it now rests: `"status": "F"`. Earlier builds
  answered `"status": "A"` for a failed `updateData` or `cancel`, while the instance was Faulted.
- Mechanism: [Well-Known Transitions](../domain/well-known-transitions.md#cancel-on-a-faulted-instance).

### Client-facing hrefs and the `UrlTemplates` section

Every `href` a client receives — `availableTransitions[].href`, `data`, `view`, `schema`, `master`,
the function catalog entries, the long-poll `ack` — is a **relative path** built by
`IUrlTemplateBuilder`. The path below the prefix is fixed by the controller routes and lives in code
(`UrlTemplateDefaults`); the only per-deployment variable is the prefix, because an href must point at
the API gateway route rather than at the pod.

So a host configures **one key**:

```json
"UrlTemplates": { "BasePath": "/api/v1/gateway" }
```

Omit the section entirely and the application serves its own prefix, `/api/v1` — the same one its
controllers are routed under (`[Route("api/v{version:apiVersion}")]`). The orchestration host relies
on exactly that and declares nothing. An empty `BasePath` emits prefix-less paths, for a host mounted
at the root; a leading slash is added and a trailing one trimmed, so `api/v1/` and `/api/v1` are
equivalent.

The nineteen per-endpoint keys (`Start`, `Transition`, `Data`, …) remain available as optional
overrides for a gateway that routes one endpoint differently from its siblings. **An override is a
complete path and is used verbatim — `BasePath` is not prepended to it.** Overriding a template with
exactly what `BasePath` already yields is a test failure, so the section cannot drift back into
restating every route.

Note that `InstanceUrlTemplates` is a separate mechanism for internal service-to-service calls and
takes its version prefix from `vNextApi:ApiVersion`; it is unaffected by this section.

## Internal-Only Endpoints

Several routes on `InstanceController` exist purely for runtime-to-runtime calls and carry
`[ApiExplorerSettings(IgnoreApi = true)]` — hidden from the public Swagger group. Existing examples:
`sub/state`, `sub/fault`, `child-cancel`, `child-fault`, `longpoll/ack`. Two more back cross-domain
related-instance reads (see
[Script Related Instance Access](../runtime/script-related-instance-access.md)):

| Method | Route | Response |
| --- | --- | --- |
| GET | `.../instances/{instance}/internal/related-data` | `200` snapshot, `204` if the instance does not exist. |
| POST | `.../workflows/{workflow}/internal/related-data/batch` | `200` array (possibly `[]`), `400` above 100 ids. |
| GET | `.../instances/{instance}/internal/file?file=` | `200` raw bytes of an x-storage file (`ETag`, `X-File-Handle`), for `ScriptBase.GetFileAsync` in another domain; `404` (`Instance:100049`) if the latest data does not reference the file (or the stored handle is invalid), `503` (`Instance:100047`) if the store is unavailable, `503` (`Instance:100050`) if the master schema cannot be loaded. **No authorization (no caller identity, `queryRoles` or `x-roles`): internal network only.** See [File Storage](../runtime/file-storage.md). |

Two more carry SubFlow forwards between runtimes. Since vnext#101 a parent proxies a forwardable
transition to the active SubFlow (see [SubFlow Transition Proxy](../architecture/subflow-transition-proxy.md))
and no longer reserves the chain; `busy-release` and the `ChainReserved` claim on `subflow-forward` are
**LEGACY**, kept for older-version runtimes (deprecation `subflow-chain-reserve-claim`):

| Method | Route | Response |
| --- | --- | --- |
| POST | `.../instances/{instance}/internal/subflow-forward?transitionKey=` | Same contract as the public transition endpoint: `200` (sync) / `202` (async), or the mapped error. The sync body is identity-only (`id`, `key`, `status`): the relay reads `status` and nothing else, so response enrichment (attributes, ETag) is suppressed on this surface. (Extensions are not evaluated on any sync write response since 0.0.93.) |
| PUT | `.../instances/{instance}/internal/busy-release` | LEGACY. `200`, also when the instance is absent (no-op). Only older parents' compensation calls it. |

Two more serve local-development tooling (the vNext Forge Instance Monitor) rather than other runtimes.
Unlike `internal/related-data`, they are not unfiltered: every row's data goes through the same
per-caller exposure pass as the `data` function (schema field filtering and secret handling), and
there is no in-process `queryRoles` gate — the gateway decides via `authorize?queryRoles=true`:

| Method | Route | Response |
| --- | --- | --- |
| GET | `.../instances/{instance}/data/history` | `200` page of data-history rows, one per data write, newest first (`page`, `pageSize` <= 100, `includeData`). |
| GET | `.../instances/{instance}/data/history/{rowId}` | `200` one row with the same exposure; `404` (`Instance:100013`) when the row is unknown or belongs to another instance. |

The endpoint contract can represent both response modes. The transition proxy forwards in the parent's
resolved mode (async stays async); only the legacy `ForwardToSubflowJobHandler` path always sets
`sync=true` and awaits the child activation. The distinction is
important when diagnosing traces or changing ownership semantics; see
[Subflow Execution](../architecture/subflow-execution.md).

`internal/subflow-forward` exists **because** it is internal. An older-version relay must carry a claim proving the
originating accept already reserved this chain's Busy flag, and the public transition endpoint cannot
carry one safely: it copies every inbound header into `TransitionInput.Headers` unfiltered and
serializes only the data element on the cross-domain hop, so a header-borne claim would be forgeable
by any client and would defeat the Busy-as-mutex 409. On this route the claim rides the request body
(`SubflowForwardInput.ChainReserved`), where only the runtime can put it.

**`[ApiExplorerSettings(IgnoreApi = true)]` hides a route from Swagger. It does nothing to routing.**
Confirmed by reading the orchestration host directly:

- There is no `[Authorize]` on `InstanceController` or on these actions.
- `Program.cs` for the orchestration host registers **no** authentication or authorization middleware
  (`UseAuthentication` / `UseAuthorization` are absent).
- No NetworkPolicy or ingress manifest for this host exists anywhere in this repository.
- `etc/docker/docker-compose.dev.yml` publishes the orchestration container's Kestrel port straight to
  the host (`4201:5000`), bypassing the Dapr sidecar entirely. In local development these routes **are**
  reachable directly from the host machine — expected for dev, not for any deployed environment.

Their safety rests **entirely** on network isolation: sidecar-to-sidecar Dapr traffic only, with the
orchestration host's public port unreachable from outside the cluster/mesh. This is the same posture as
the pre-existing internal endpoints above, but the **blast radius is larger**: `sub/state`,
`child-cancel`, and `child-fault` perform one narrow, parameterized action each, whereas
`internal/related-data` and its batch form return **complete, unfiltered instance data for any instance
id supplied** (no `x-roles` filtering, no query-role check), and `internal/file` returns the **raw bytes of
any x-storage file the instance references** with no caller identity, `queryRoles` or `x-roles` check. Whoever owns ingress and NetworkPolicy for
this host must confirm these paths are not exposed before any environment goes live — this cannot be
verified from application code alone, since nothing in the application layer restricts it.

## Sync and Async Semantics

`sync=true` blocks until the pipeline completes and should be used for deterministic,
short-lived backend integrations. `sync=false` accepts the request and returns the instance
identity/status quickly; clients poll the state function until the instance becomes Active,
Completed, or Faulted.

A flow or transition definition may **override** this per-request choice with an `executionType`
(`S`/`A`): when set, the definition is the source of truth and the `sync` query parameter is
ignored (a transition's value wins over the flow's), and the response shape (200 vs 202) follows the
effective mode. Absent, the `sync` query parameter decides, as above. Full contract:
[Execution Type](../runtime/execution-type.md) (vnext#1003).

## Error Contracts

Validation errors should carry stable codes and field details. Pipeline and domain errors
should be returned through the Aether result/controller mapping. Remote app services should
preserve remote domain errors when possible and use transient errors for network failures.

## Failure Modes

- Route-compatible but semantically incompatible DTO changes break SDKs.
- Removing ETag behavior causes polling clients to over-fetch.
- Changing task envelope discriminator breaks Execution routing.
- Publishing domain events without matching handlers causes eventual side effects to stall.

## Observability

Every boundary should carry domain, flow, instance id, transition key or task key where
available. Current-user and correlation headers should be forwarded across remote calls.

## Change Safety

- Treat routes, DTO property names, task type discriminators, event names, and validation
  detail shapes as externally visible contracts.
- Add compatibility tests for consumers when changing a contract.
- Prefer additive changes over renames.
- For breaking changes, document migration path and deprecation timing in `docs/specs/`.

## References

- `orchestration/BBT.Workflow.Orchestration.HttpApi.Host/Controllers/Instances/InstanceController.cs`
- `orchestration/BBT.Workflow.Orchestration.HttpApi.Host/Controllers/Functions/FunctionController.cs`
- `src/BBT.Workflow.Domain/Definitions/InstanceUrlTemplates.cs`
- `src/BBT.Workflow.Domain/Definitions/UrlTemplateOptions.cs`
- `src/BBT.Workflow.Domain/Definitions/UrlTemplateDefaults.cs`
- `src/BBT.Workflow.Execution.Abstractions/TaskEnvelope.cs`
- `src/BBT.Workflow.Events.Contracts/`
- `src/BBT.Workflow.Domain/Validation/SchemaValidationProblemDetails.cs`
