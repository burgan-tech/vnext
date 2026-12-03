---
product: vnext-docs
milestone: v0.0.109
status: pending
---

# Single-commit hop: jobs and SubProcess correlations join the hop, early SubProcess terminals are redelivered — Handoff for vnext-docs

## Context

- vNext PR: https://github.com/burgan-tech/vnext/pull/1397 (stacked on https://github.com/burgan-tech/vnext/pull/1396)
- Milestone: v0.0.109
- Follows [single-commit-hop-failure-retry](single-commit-hop-failure-retry.md). Its list "what a failed hop can still
  have written" loses two bullets with this change (the scheduled-transition job row and the SubProcess correlation);
  the list below replaces it.

## What changed in the runtime

- **Jobs are written with the hop.** The job a transition hop arms — a scheduled transition of the state it enters,
  or a long-poll acknowledge fallback — and the long-poll acknowledge marker are written by the hop's single commit,
  together with the state they belong to. The scheduler is called only after that commit. A hop that fails leaves
  no job and no timer.
- **A SubProcess correlation is written with the hop.** A SubProcess task started inside a transition hop creates its
  correlation in the hop; the hop's commit writes it. Outside a hop (a function or extension task list) it is saved
  at once, as before. A hop that fails leaves no correlation; the child it started keeps running.
- **Early SubProcess terminals are redelivered.** A SubProcess child can finish before its parent's hop commits.
  Before the start the parent now records the pending relation (short-lived, system cache). A completed, faulted,
  canceled or state-changed delivery that finds no correlation while the record lives is answered `503
  Instance:100057` and redelivered by the inbox; without a record it is dropped as before.
- New configuration key `Workflow:SubProcess:PendingCorrelationTtlSeconds` (env
  `Workflow__SubProcess__PendingCorrelationTtlSeconds`), seconds, default **210**, positive.

No public API shape, event contract or component schema changes; one new error code (`Instance:100057`, 503,
runtime-internal endpoints only).

Source of truth: `vnext-meta/unreleased/single-commit-hop-cross-request-guards.json` (migration
`single-commit-hop-cross-request-guards`, feature `subProcessPendingCorrelationGuard`),
`docs/architecture/workflow-execution-pipeline.md` § Hop flush, `docs/architecture/subflow-execution.md` § SubProcess
pending correlation.

## What this product must do

- **Timers / scheduled transitions and long-poll pages:** a scheduled transition (state function entry
  `kind: scheduled`) becomes visible together with the state it belongs to, never before it; a hop that fails arms
  nothing. The long-poll acknowledge token appears with the state that paused.
- **SubProcess page:**
  - the correlation is written with the hop that started the child;
  - `context.Related` in the same hop — before/after:

    | | Before | After |
    |---|---|---|
    | OnEntry order 1 starts child C (SubProcess), order 2 calls `context.Related.SubAsync("c-flow")` | returns C | returns `null` |
    | the same call in a later hop | returns C | returns C |

  - early terminals: while the pending record lives (default 210 s) a terminal or state-change delivery that
    outran the parent's commit is redelivered. With the default inbox backoff (1 min, doubling, 5 attempts) the
    attempts at about 0, 60 and 180 s are covered, so the correlation closes once the parent has committed, at most
    about three minutes after the child finished. Still dropped: a delivery whose parent has not committed by the
    attempt at about 180 s. A dropped delivery leaves the SubProcess correlation open for good (still listed among
    the parent's active correlations, `CorrelationCompleted = false` in `context.Related`); the parent is not
    blocked by it.
- **Configuration reference:** the new key, its default (210), that it needs the shared system cache (Redis) across
  replicas, and that it is sized against the inbox backoff (the attempt at about 420 s would need about 450 s; above
  about 900 s a stray delivery dead-letters instead of being dropped).
- **What a failed hop can still have done** (replaces the list in the failure/retry handoff):
  - the source state's timers are cancelled at the start of the exit (a hop failing after that rests in its source
    state without them);
  - anything a called service did, including a SubProcess child it started.
- **Known gaps, kept by decision (2026-12-03):** a process that dies between a hop's commit and the commit of its
  outbox rows loses the hop's events, and the job it armed is never scheduled (a timer that never fires, a long-poll
  pause without its fallback). Both close with the planned Aether transactional section (state, outbox and scheduler
  rows in one transaction); no recovery sweep is added in the meantime.
- **Cross-domain SubProcess:** the record is written and read on the parent's runtime, so it applies to a child in
  another domain too — not verified end to end yet (deferred to the series' system review); say "single-domain
  verified".
- **Release notes v0.0.109:** name the three changes and the new key.

## Contract and examples

```text
SubProcess child C finishes inside the parent's start call (before the parent's hop commits)
  before   C's completion: correlation not found -> dropped; parent's correlation to C open forever
  after    C's completion: correlation not found, pending record present -> 503 Instance:100057
           inbox redelivers (~+60 s); correlation found -> closed (Completed)
```

## Acceptance

- The timers, long-poll and SubProcess pages state the visibility change and the `context.Related` before/after.
- The configuration reference lists `Workflow:SubProcess:PendingCorrelationTtlSeconds` with default 210 and its
  coverage.
- The failed-hop list no longer says a job row or a SubProcess correlation can be left by a failed hop.
- The known gaps are listed as such, with "closes with the Aether transactional section".

## Out of scope

- The Aether transactional section itself and the outbox change it enables (a later release).
- Cross-domain verification (end-of-series system review).
