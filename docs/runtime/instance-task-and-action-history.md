# Instance Task History and Action History

Two built-in system functions over the task journal (issue #939). They complete the per-instance
history family — transitions (`…/transitions`), incidents (`…/incidents`) — with what ran inside
those transitions.

> **Grouped view.** This function is a flat, execution-ordered list. For the per-firing / per-visit
> **attempts** model — one attempt per transition firing or state visit, tasks phase-grouped by hook —
> see [Transition and State Metrics](transition-and-state-metrics.md), which builds on the same journal.

## Functions

| Function | Returns |
| --- | --- |
| `GET /{domain}/workflows/{workflow}/instances/{instance}/functions/tasks` | The instance's full task journal (`InstanceTasks`), in execution order (StartedAt ascending). |
| `GET /{domain}/workflows/{workflow}/instances/{instance}/functions/actions?taskId={id}` | One journal row's recorded execution sub-steps (`InstanceActions`), in execution order. |

Both are `IInstanceFunctionHandler` registrations dispatched by the `{function}` route segment
(`TaskHistoryFunctionHandler` / `ActionHistoryFunctionHandler`, keys in `FunctionTypeConst`), like
`state`, `data` and `instance-correlation` — so a custom function named `tasks` or `actions` is
shadowed, the same rule every system function key has always had. `{instance}` accepts the instance
id or business key. Responses are **unpaged** — the full set returns at once; a task list is bounded
by the instance's own transition count, and actions by one task's sub-steps.

`actions` takes the owning journal row id as the `taskId` **query parameter** (the `id` field
of a tasks item). Missing or non-GUID → `400` (`Instance:100039`).

## Authorization

Both functions behave like the state function: since the read gates were removed (2026-09-23) there
is **no `queryRoles` gate on the read itself** — `queryRoles` is answered by
`GET …/functions/authorize?queryRoles=true`, which the gateway consults before forwarding
([role-grant-authorization](../domain/role-grant-authorization.md)). The handlers do not call
`IsQueryAllowedAsync` and never answer `403`.

## Task-history response

Each item projects one `InstanceTask` journal row joined with its owning transition's context:

```jsonc
{
  "items": [
    {
      "id": "6f9c…",                 // journal row id — the taskId the actions function takes
      "taskKey": "send-otp",         // task definition key
      "transitionKey": "approve",    // owning transition + its state context
      "fromState": "draft",
      "toState": "approved",         // null while that transition is in progress
      "triggerType": "manual",       // the TRANSITION's trigger — NOT the task's hook (see below)
      "hook": "onExecute",           // the task's phase: onExecute | onEntry | onExit | …; null on legacy rows
      "order": 0,                    // task's order within its hook group (equal ⇒ parallel); null on legacy rows
      "status": "completed",         // platform status: completed | faulted (waiting | busy only on rows written before the single-write journal, see below)
      "businessStatus": "success",   // business outcome: unknown | success | failed
      "startedAt": "…", "finishedAt": "…", "durationMs": 184.2,
      "error": null                  // fault reason, only on a faulted row; never a stack trace
    }
  ]
}
```

#### `hook` vs `triggerType`

`triggerType` is how the owning *transition* was triggered (manual,
automatic, …); `hook` is the *task's* phase within that transition — a state's `onEntry` tasks vs
the transition's `onExecute` tasks, which without this field were indistinguishable (a reader could
not tell them apart, and the same task key under two hooks produced identical rows;
vnext-client-sdk-core#60). `hook` and `order` are promoted out of the `ExecutionKey` hash into real
columns on `InstanceTasks`; rows journaled before that migration carry `null` for both — the API
reports unknown rather than back-deriving from the one-way hash.

**Metadata only — deliberately.** The journal's `Request`, `Response` and `InvocationResult`
payloads are NOT exposed here: mapping scripts write the headers they build (including auth
material resolved from secret stores) into those columns, so full payloads are operator material.
Since the Monitor API host was removed (#982, `monitor-api-host` deprecation), no API serves those
payloads at all — operators read them from the journal table (or APM) directly. The one
payload-derived field is `error`: a faulted row stores its reason as `{"error": "…"}` in `Response`
(`InstanceTask.Faulted`), and that string is surfaced.

**The payloads never leave the database either.** `GetHistoryByInstanceIdAsync` projects the
metadata columns in the SQL SELECT itself (constructor projection into `InstanceTaskHistoryRow`),
so the jsonb payload columns are not read for this function at all; the Faulted rows' `Response` is
fetched through a `CASE` and is then only the small `{"error": …}` object. Do not switch this read
back to materializing the entity.

## Action-history response

`InstanceAction` rows are execution sub-steps of one journal row (`TaskId` → `InstanceTask.Id`).
The function verifies the addressed task belongs to the instance in the route
(`IInstanceTaskRepository.GetRefForInstanceAsync`) and answers `404` (`Instance:100038`) otherwise —
a task can never be read through another instance's role gate. The response echoes the owning
`taskId`/`taskKey` and lists `{ id, status, startedAt, finishedAt, durationMs, detail }` items in
execution order.

**Known gap: no writer.** Nothing in the runtime records `InstanceAction` rows today — the table
has had no production writer since the initial commit, so the function returns an empty list for
every task. The read contract is in place for when a writer lands (tracked as a follow-up to
issue #939); recording sub-steps from the task engine is its own design decision (volume, hot-path
cost) and is out of scope here.

## Quick reference

- `GET …/instances/{instance}/functions/tasks` returns the full `InstanceTasks` journal in
  execution order (unpaged); `GET …/functions/actions?taskId={id}` returns one row's
  `InstanceActions` (400 `Instance:100039` without a valid `taskId`, 404 `Instance:100038` when the
  task isn't the instance's own). Both are `IInstanceFunctionHandler` registrations (keys in
  `FunctionTypeConst.TaskHistory/ActionHistory`) with, like the state
  function, no `queryRoles` read gate. No state-body involvement — no `ResponseShapeVersion` or fingerprint change.
- **Metadata only, deliberately.** The journal's `Request`/`Response`/`InvocationResult` payloads
  carry mapping-built headers (auth material included) and are served by NO API since the Monitor
  host's removal (#982); the one payload-derived public field is the faulted row's `{"error": …}`
  reason. The repository read projects columns in SQL (`InstanceTaskHistoryRow`) so the jsonb
  payloads never leave the database — do not switch it back to materializing the entity, and do not
  add payload fields here.
- A flow with `attributes.history: "none"` writes no journal: both functions answer `200` with an
  empty list (the actions function does not answer `404` for an unknown task id there). See
  [History Mode](history-mode.md).
- **`InstanceActions` has no writer** (never has, since the initial commit) — the action function
  returns an empty list until one lands. `InstanceTask.FaultedTaskId` is equally never set.
  Full guide: `docs/runtime/instance-task-and-action-history.md`.

## Implementation map

- Handlers: `TaskHistoryFunctionHandler` / `ActionHistoryFunctionHandler`
  (`orchestration/…/Controllers/Functions/Handlers/`), registered as `IInstanceFunctionHandler`.
- Repository reads: `EfCoreInstanceTaskRepository.GetHistoryByInstanceIdAsync` /
  `GetRefForInstanceAsync` (join to `InstanceTransitions` for transition context, served by
  `IX_InstanceTransitions_Instance_StartedAt`), `EfCoreInstanceActionRepository.GetByTaskIdAsync`.
- Application: `InstanceQueryAppService.GetInstanceTasksAsync` / `GetInstanceTaskActionsAsync`,
  following the incidents pattern (resolve instance → resolve flow → read → DTO).
- No state-function involvement: the state body carries no task links, so `ResponseShapeVersion`
  is untouched and nothing new participates in the fingerprint ETag.
- No gateway/remote plumbing and no subflow descent: like the incident history, the functions
  always answer for the addressed instance only.

## One row per task, written by the hop's flush

The journal row carries its final `status`, `businessStatus`, payloads (`Request`, the full task
`Response` including its data output) and timings. A completed or faulted task **stages** it on the
hop's journal (`StandardTaskPersistenceStrategy` → `Instance.TaskJournal`, shared by every snapshot, so a
parallel branch never touches the DbContext); the hop's flush (`IHopCommitter`) writes every staged row
in the same transaction as the hop's data version, the instance and the transition record
([Hop flush](../architecture/workflow-execution-pipeline.md#hop-flush)). EF inserts the record before the
rows that reference it.

- A task is not listed by `functions/tasks` while its hop runs: the rows become visible when the hop
  commits. A hop interrupted by a crash leaves no row and its tasks run again.
- A hop that fails is discarded, and the fault writes the journal rows of the tasks it ran — the failing
  task's row (`Faulted`, with its error `Response`) and the rows of the tasks that ran before it — together
  with the Faulted instance and its unfinished record: evidence of which calls were made. None of their
  data is written.
- A retried hop reuses its transition record and runs every task again (nothing is skipped or probed);
  its write — its flush, or its own fault — deletes the rows the earlier attempt left on the record and
  inserts its own (`DeleteByTransitionIdAsync`, same transaction). A record's journal is the rows of its
  latest attempt. The engine's in-hop retry of a task restages the same occurrence: one row, the last
  attempt's.
- Extension/Function tasks and `history: none` keep no journal.

Since one data version is written per hop, the journal's `Response` is where a single task's own output
stays traceable.
