# Execution Type (S / A)

`executionType` lets a definition — a flow or an individual transition — declare how a transition
executes, independently of what the caller asks for. vnext#1003.

- **`S`** (synchronous) — the request blocks until the pipeline reaches a rest point and returns the
  full instance (HTTP `200`).
- **`A`** (asynchronous) — the request is accepted and the pipeline runs in the background via the
  scheduler (HTTP `202 Accepted`, `{ id, status }`); the client polls the state function.

It is an optional string enum (`S` / `A`; the vnext-schema enum enforces upper case at authoring, while the runtime parses case-insensitively and trims, so `"s"` is accepted on publish) on both the **flow** definition
(`attributes.executionType`) and **transition** definitions (state, shared, and start transitions).

## Non-breaking by construction

A flow or transition **without** `executionType` behaves exactly as before: the caller's `sync` query
parameter chooses the mode. The runtime default is **async** — `sync` defaults to `false`, so a request
with neither a definition nor `?sync=true` is accepted as a `202` background job, unchanged from
pre-#1003 behaviour. Existing definitions need no migration.

## Precedence — the definition is the source of truth

When a definition is present it **overrides the caller's `sync` query parameter** — the query parameter
becomes irrelevant for that request. Between the two definition levels, the **inner** wins:

```
effective mode =
    transition.executionType   (the inner definition)   — if set
     else flow.executionType    (the outer definition)   — if set
    else the caller's sync query parameter               — pre-#1003 behaviour
```

So a domain can set the flow to `A` and still force one specific transition to `S` (or vice
versa) — the transition's setting wins. This is one pure function, `ExecutionModeResolver.Resolve`,
applied at the two caller-driven intake points: the transition context builder
(`InstanceCommandAppService.BuildTransitionContext`, which also serves event-triggered transitions) and
the start context (`ExecuteStartTransitionAsync`, reading `workflow.StartTransition.executionType`). It
sets `WorkflowExecutionContext.Mode` — the **effective** mode the `ExecutionStrategyFactory` keys on to
pick the sync inline pipeline or the async enqueue — while `CallerMode` keeps what the caller asked for.

One case outranks every level: the reserved `cancel` on a **Faulted** instance always runs sync
(vnext#1252). Queued, it would be a job on a still-Faulted instance, and the fault's own cleanup cancels
every active job of a Faulted instance. `BuildTransitionContext` forces it from the intake snapshot and
re-tags `vnext.execution.effective` (so a forced cancel also shows requested ≠ effective; it is the one
such span without `vnext.execution.overridden`, unless a definition had already set it); the context factory refuses an async cancel that meets a Faulted row
anyway (`Instance:100018`, it faulted after the snapshot). See
[Well-Known Transitions](../domain/well-known-transitions.md#cancel-on-a-faulted-instance).

A transition (or start transition) that declares `transientInput` also outranks every level (vnext#1237): a queued
request is stored with its body, so it always runs sync — whatever the caller's `sync`, the flow's `executionType`, a
parent's relay to its active SubFlow (the runtime-internal rule below does not apply to it), a retry, or a definition
published before publish started requiring `executionType: "S"` on such a transition. The declaration is looked up the
way the pipeline resolves the transition (current state first). `CallerMode` still records the caller's ask, and the
asynchronous accept refuses such a transition as a backstop (`Transition:100028`). See
[Transient Input § Never asynchronous](transient-input.md#never-asynchronous).

### Worked example

Flow `A`, transition `S`, caller sends `?sync=false` (async):

- Effective mode = sync (the transition `S`, inner, wins). The request **runs synchronously** and returns
  `200` with the full instance.
- The caller *requested* async but got sync — an override. See **Observability** below.

## Scope — all transition requests except automatic

`executionType` governs **client-initiated start**, **manual transitions**, and **event-triggered
transitions** — the requests where a sync/async choice exists and the query parameter used to rule.

It is **not** applied to:

- **Automatic transitions** — they always run inline as part of the auto-chain and never go through the
  sync/async strategy factory. (Excluded by design; there is no meaningful sync/async choice for a hop
  that is part of an already-running chain.)
- **Runtime-internal and timer-fired paths** — scheduled transitions, workflow timeouts, retry, subflow
  resume/cancel/fault, and the long-poll acknowledge. These force their own modes for correctness (a
  subflow resume must stay synchronous so the parent awaits the child, a scheduled fire is inherently a
  background job, …) and are not caller requests, so `executionType` does not alter them.

## Response shape follows the effective mode

The HTTP response reflects what actually ran, not what the caller asked for:

| Effective mode | Response |
|---|---|
| sync (`S`) | `200 OK` with the full instance |
| async (`A`) | `202 Accepted` with `{ id, status }` |

The effective mode travels back to the controller on the internal `InstanceOutputBase.ExecutedAsync`
flag (set from `context.Mode` in `WorkflowExecutionService.BuildTransitionOutput`); the controller shapes
`200` vs `202` from it instead of from the `sync` query parameter.

## Observability — requested vs effective on the trace

When a definition overrides the caller, the divergence is recorded on the existing request/activation
trace span (no new persistence), so an operator can find every override by querying the trace:

| Tag | Meaning |
|---|---|
| `vnext.execution.requested` | the mode the caller asked for (`SYNC`/`ASYNC`, from the query parameter) |
| `vnext.execution.effective` | the mode that actually ran after applying the definition (`SYNC`/`ASYNC`) |
| `vnext.execution.overridden` | `true` only when a definition overrode the caller |

> The trace tags render the execution **mode** name (`SYNC`/`ASYNC`) for operator readability; that is
> the runtime `ExecMode`, distinct from the authored `executionType` code (`S`/`A`).

This reuses the `Mode` (effective) vs `CallerMode` (requested) split that already existed on the
execution context — before #1003 the two were always equal; now they diverge exactly when a definition
overrides the caller, and the tags make that visible.

## Validation

Only `S` and `A` are accepted. An unknown value is rejected at deserialization (the
`ExecutionType` value object throws), and the `vnext-schema` `workflow-definition.schema.json` enum
enforces it at authoring time (a reusable `executionType` `$def` referenced from `attributes` and the
transition variants).

**Well-known transitions.** The schema exposes `executionType` on the flow, state transitions,
`sharedTransition` and `startTransition` — deliberately **not** on the well-known `cancel` / `updateData`
/ `exit` transitions. The runtime would honour it there if set (they are plain `Transition` objects), but
authoring it is a `vnext-schema` follow-up, not part of this change. Until then, those transitions fall
back to the flow-level `executionType` (or the caller's query parameter).

## A client disconnect does not cancel a sync request (vnext#1258)

A `sync=true` request (or an `executionType: S` definition) holds the HTTP connection open until a rest
point. If the client disconnects meanwhile, the work already started is **not** cancelled: the controller
runs the entry on a run token bounded by host shutdown and `WorkflowExecution:TransitionJobTimeoutSeconds`,
not by the request token, so the instance is not stranded Busy. The response is simply never read;
the client polls the state function. The same budget caps the run a request executes inline: a run
that is still going after `TransitionJobTimeoutSeconds` (default 300 s) is cancelled, so a sync
transition must reach a rest point well inside it; put longer work behind an async hop. Details and the remaining shutdown/budget gap:
[status-locking § Client disconnect](status-locking.md#client-disconnect-vnext1258). The parent-address
proxy still runs in the parent's resolved `executionType`, unchanged.

## Runtime-internal calls keep their forced mode

- **A flow/transition `executionType` (`S`/`A`) overrides the `sync` query parameter** (vnext#1003):
  when set it is the source of truth (transition inner beats flow outer beats the query param); status,
  enrichment and 200-vs-202 all follow the EFFECTIVE mode (`context.Mode`), and `CallerMode` keeps the
  requested one. It is resolved ONLY for genuine external requests — `BuildTransitionContext` and the
  start path skip it when `input.SuppressResponseEnrichment` is set, so runtime-internal subflow
  start and descended retry keep their forced `sync=true` (the proxy forward: next bullets). Full guide: `docs/runtime/execution-type.md`.
- Automatic continuations always execute inline and are awaited. An async request uses one initial
  `flow.transition` job; no Scheduler job is created for each automatic hop.
- A parent with an active SubFlow resolves the mode once (transition `executionType` > flow
  `executionType` > caller `sync`) and its [transition proxy](../architecture/subflow-transition-proxy.md)
  calls the child in **that** mode, so an async request stays async down the chain; the response is `202`
  or `200` per the parent's mode. Only the legacy job path (`ForwardToSubflowJobHandler`) forces `sync=true`.
- Runtime-generated child start and descended retry calls always set
  `sync=true`, independent of original caller mode and SubFlow (`S`) / SubProcess (`P`) type. The
  call awaits the child's current activation to a rest point, not future human/event completion.

## A sync response never evaluates extensions

- **A sync response never evaluates extensions** (0.0.93). `EnrichOutputCoreAsync` projects
  reload-or-reuse → schema field filter → (only when `workflow.Output` has mapping code and the
  instance is not a subflow) script context + output mapping (a workflow `output` may also be a declarative block: [Workflow `output`](declarative-task-mappings.md#event-input-workflow-output-and-function-output)). `extensions` stays on the DTO as an
  always-empty map so the shape does not change, and the `?extensions=` query parameter is gone
  from start/transition. `IInstanceExtensionService` is no longer a dependency of
  `InstanceCommandAppService` — that is the kill switch, enforced by the compiler. Extensions run
  only on read surfaces (`InstanceQueryAppService`: instance GET, instance list, data function,
  extensions endpoint). Do not reintroduce the pass "just for parity": it cost an extension task
  round (HTTP calls included) plus a full-instance-data `ScriptContext` build per sync transition
  for a field no client read.

## A sync response carries the state, free of charge

- **Sync start/transition responses carry `currentState` and `effectiveState`** next to `status` /
  `effectiveStatus` (vnext#1182). Names and values are the instance GET's `metadata.currentState` /
  `metadata.effectiveState`: the persisted columns, **no SubFlow descent**. They are deliberately not
  called `state` — the state function's `state` is the active SubFlow leaf's, which these are not.
- **Also on the identity-only answer.** A runtime-internal sync call (`SuppressResponseEnrichment`: the
  cross-domain `sub/instances/start`, the subflow forward relay) still skips the enrichment, but copies
  both fields from the instance the pipeline already holds (`transitionOutput.PipelineInstance`) — the
  same snapshot its `status` comes from, so the pair is consistent. That is what puts the child's
  state into a sync SubProcess task output: `response.data.value.currentState` on a same-domain start
  (the local executor nests the start output under `value`), `response.data.currentState` on a
  cross-domain one (the remote body is passed through flat).
- **No query on any path.** The enrichment path reads them off the instance it already reloaded or
  reused; the identity-only path off the pipeline's instance. Do not add a reload or a descent to fill
  them — a pipeline that answered from a `ClientResponse` has no instance and leaves both `null`.
- An async `202` carries neither. Adding the fields changed the sync response's representation ETag
  once; the state function body and `ResponseShapeVersion` are untouched.

## Implementation map

- Value object: `ExecutionType` (`src/BBT.Workflow.Domain/Definitions/ExecutionType.cs`).
- Fields: `Workflow.ExecutionType`, `Transition.ExecutionType` (both optional `[JsonConstructor]` params).
- Resolver: `ExecutionModeResolver.Resolve` / `.IsOverriddenByDefinition`
  (`src/BBT.Workflow.Domain/Execution/Transitions/ExecutionModeResolver.cs`).
- Applied: `InstanceCommandAppService.BuildTransitionContext` (manual + event) and
  `ExecuteStartTransitionAsync` (start); steers `WorkflowExecutionContext.Mode`.
- Response: `InstanceOutputBase.ExecutedAsync`, set in `WorkflowExecutionService.BuildTransitionOutput`,
  read by `InstanceController` (start + transition).
- Telemetry: `TelemetryConstants.TagNames.Execution{Requested,Effective,Overridden}`.
- Schema: `vnext-schema` `workflow-definition.schema.json`.
