---
product: vnext-example
milestone: v0.0.109
status: pending
---

# Single-commit hop: jobs and SubProcess correlations join the hop, early SubProcess terminals are redelivered — Handoff for vnext-example

## Context

- vNext PR: https://github.com/burgan-tech/vnext/pull/1397 (stacked on https://github.com/burgan-tech/vnext/pull/1396)
- Milestone: v0.0.109
- vnext-example PR: https://github.com/burgan-tech/vnext-example/pull/92 (branch
  `test/single-commit-hop-phase4-expectations`, stacked on https://github.com/burgan-tech/vnext-example/pull/91); it
  needs this runtime and merges **after** this PR.

## What changed in the runtime

The jobs a hop arms (timers, long-poll fallback), the long-poll marker and a SubProcess correlation are written by the
hop's single commit; a failed hop leaves none of them. A SubProcess child's terminal delivery that arrives before its
parent's commit is redelivered (`503 Instance:100057`) while the pending record lives
(`Workflow:SubProcess:PendingCorrelationTtlSeconds`, default 210 s), then dropped.

Source of truth: `vnext-meta/unreleased/single-commit-hop-cross-request-guards.json`,
`docs/architecture/subflow-execution.md` § SubProcess pending correlation.

## What this product must do

- **New `SubProcessHopLab`** (README + `TEST-SCENARIOS.md` row):
  - S1 — a SubProcess child that finishes before its parent's hop commits: the parent's correlation ends Completed
    after the redelivery (about a minute with the default inbox retry delay).
  - S4 — a hop that starts a SubProcess child and then aborts: the faulted parent has no correlation row; the child's
    terminal delivery is redelivered while the record lives, then dropped; the parent stays Faulted (about a minute).
- **DbCostLab:** ceilings lowered for the two SubProcess rows (measured Db.* commands: `subprocess-sync` 27 → 25,
  `subprocess-later` 16 → 14); every other row unchanged.
- A failed hop leaving no job row cannot be provoked from a flow definition (nothing after step 90 fails by authoring);
  it is pinned by vNext unit tests, not here.
- All changes are on the branch above.

## Contract and examples

```text
S1  PATCH go?sync=true -> parent Active at sp-b, child Completed inside the start
    correlation(parent -> child): open -> Completed after one redelivery (~60 s)
S4  PATCH go?sync=true -> parent F at its source state, 0 correlation rows
```

## Acceptance

- The full suite is green against the locally built runtime of this PR (measured on `a8833255`, fresh database:
  858 passed / 0 failed / 133 skipped; DbCostLab 11/11 — `subprocess-sync` 25, `subprocess-later` 14, `subflow`
  33/33/33; S1 1 m 05 s, S4 1 m 16 s).

## Out of scope

- The cross-domain SubProcess scenario (deferred to the end-of-series system review; the PR says single-domain only).
- Timer/long-poll regression beyond the existing suites (`TimeoutLab`, `ScheduleAfterAuto`, `BusySubtypeArmedTimer`,
  `FuturePay`, long-poll tests), which stay green unchanged.
