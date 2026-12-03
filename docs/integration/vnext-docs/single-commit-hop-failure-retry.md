---
product: vnext-docs
milestone: v0.0.109
status: pending
---

# Single-commit hop: a failed hop is discarded, retry re-runs the hop — Handoff for vnext-docs

## Context

- vNext PR: not opened yet (Phase 3 of the single-commit hop, stacked on https://github.com/burgan-tech/vnext/pull/1395)
- Milestone: v0.0.109
- Follows [single-commit-hop-task-data](single-commit-hop-task-data.md) (one data version per hop).

## What changed in the runtime

A transition hop that fails — an `abort` or an unhandled failure — is **discarded**: it writes nothing of its
own work (no data version, no state change, no tags/key/stage change, no SubFlow correlation) and the events and
post-commit work it queued are dropped. The instance is faulted at its last committed state and data, in one
transaction that also writes exactly **one** incident, the failed hop's transition record unfinished (the record
`retry` re-runs) and the task rows of the tasks the hop ran, the failing one included. `POST …/retry` re-runs
**every** task of the faulted hop.

No public API shape, event contract or component schema changes.

Source of truth: `vnext-meta/unreleased/single-commit-hop-failure-retry.json` (migration
`single-commit-hop-failure-retry`), `docs/architecture/workflow-execution-pipeline.md` § Failure: discard, then
fault and § What a fault leaves, `docs/runtime/instance-incident-persistence.md`, `docs/runtime/history-mode.md`,
`docs/contracts/api-and-service-contracts.md` § Retry.

## What this product must do

- **Incidents / faulted instances page** — the five consequences, each with its before/after:
  1. A faulted instance rests at the **source** state of the failed hop with the **pre-hop data**. Before: an
     OnEntry failure left it Faulted in the target state and the data of the hop's succeeded tasks stayed. The
     incident's `state` still names the state where the failure happened; each task's output is on its task row
     (`functions/tasks`).
  2. Only an **abort** (including the abort a boundary falls back to when retries run out) and an **unhandled**
     failure discard the hop. A failure a boundary handles — `ignore`, `log`, a task `retry` that succeeds, a
     reroute `transition` — completes the hop as before.
  3. A `history: none` flow that faults in its **start hop** keeps no start-body data. Before: the failed hop's
     flush wrote it. A fault in a later inline hop keeps the data of the stage's completed hops.
  4. **Authorization follows the current state.** An instance that faulted entering a `queryRoles`-protected
     state is read under the source state's rules (`authorize?queryRoles=true` answers by the source state).
     Before: it was read under the protected state's grants.
  5. A flow that needs a failed task's result on the instance must **handle the failure** — an error-boundary
     rule (`ignore`, `log`, a reroute) or the task's accepted status codes — so the hop completes and writes it.
     Before: a failing task's output (for example a 404 answer its output mapping recorded) reached the instance
     with the fault.
- **Retry section** (`docs/api-reference/rest-api.md` § retry, `docs/concepts/incidents.md` § Retry semantiği):
  retry re-runs **every** task of the faulted hop from the last committed state; before, it skipped the tasks
  that had succeeded. Idempotency of the called services is the service owner's (for example a request id derived
  from the instance id and transition). Until a retry, `functions/tasks` lists the faulted attempt's rows (the
  failing task included); after a successful retry it lists only the last attempt's rows for that transition.
- **Stranded Busy** (a transition job that timed out or was cancelled): the recovery rests the instance Faulted at
  its last committed state with one incident and no open record of the stranded hop, so `retry` answers
  `400 Instance:100028`; the reserved `cancel` is the way out. Unchanged from earlier releases (the old recovery
  closed the hop's record as failed).
- **What a failed hop can still have written** (a known limit, list it plainly):
  - when the hop armed a scheduled transition of its target state, that job row is saved together with everything
    the hop had changed by then (state, key, tags, stage, transition record, SubFlow correlation) — a hop that fails
    after that point (Finish, Finalize) is partly written; its task data and task rows are not;
  - the source state's timers are cancelled at the start of the exit, so a hop that fails after that point rests in
    its source state without those timers;
  - a SubProcess task saves its correlation the same way as the job row, and the child it started keeps running;
  - anything a called service did — side effects outside the runtime are never undone.
- **Release notes v0.0.109:** name the change, the five consequences and the retry change.

## Contract and examples

An OnEntry task of `review` aborts on the hop `submit` (`draft` → `review`):

| | Before | After |
|---|---|---|
| `currentState` / `status` | `review` / `F` | `draft` / `F` |
| data | the hop's succeeded task outputs | the data before the hop |
| incidents | one (`state: review`) | one (`state: review`) |
| `functions/tasks` for `submit` | rows of the tasks that ran | rows of the tasks that ran |
| `POST …/retry` | skips the tasks that had succeeded | runs every task of `submit` again |

A flow that wants a GetInstance 404 on its data handles it on the task:

```json
"errorBoundary": { "onError": [ { "action": "ignore", "errorCodes": ["404"], "priority": 1 } ] }
```

## Acceptance

- The incidents and retry pages state the five consequences, each with its before/after.
- The retry page says every task runs again and who owns idempotency.
- No page says that a retry skips the tasks that already succeeded, or that a faulted instance rests in the
  target state.
- The list of what a failed hop can still have written is on the page.

## Out of scope

- Moving job rows and the SubProcess correlation into the hop's single write (a later release).
- A retryable stranded-Busy recovery (evaluated separately).
