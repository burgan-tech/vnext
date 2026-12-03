---
product: vnext-example
milestone: v0.0.109
status: pending
---

# Single-commit hop: a failed hop is discarded, retry re-runs the hop — Handoff for vnext-example

## Context

- vNext PR: https://github.com/burgan-tech/vnext/pull/1396 (stacked on https://github.com/burgan-tech/vnext/pull/1395)
- Milestone: v0.0.109
- vnext-example PR: https://github.com/burgan-tech/vnext-example/pull/91 (branch
  `test/single-commit-hop-phase3-expectations`, stacked on https://github.com/burgan-tech/vnext-example/pull/90);
  it needs this runtime and merges **after** this PR.

## What changed in the runtime

A hop that fails (`abort` or an unhandled failure) is discarded: the instance faults at the source state of the
hop with the pre-hop data and one incident; the failed hop's record (unfinished) and task rows are written with
the fault. Boundary-handled failures (`ignore`, `log`, a successful task retry, a reroute) complete the hop.
`retry` re-runs every task of the hop.

Source of truth: `vnext-meta/unreleased/single-commit-hop-failure-retry.json`,
`docs/architecture/workflow-execution-pipeline.md` § What a fault leaves.

## What this product must do

- **HistoryNoneLab:** `TaskFault_WritesTheBufferedData_AndRetryIs409` split in two — a start-hop fault keeps no
  start-body data, and a fault in a later hop (new flow `hn-fault-late`) keeps the data of the completed hops;
  retry stays `409`.
- **RowSecurityLab:** `rs-reader` `1.0.2` gives its GetInstance task a task-level `ignore` boundary for the 404, so
  the hop completes and `readerGet` reaches the instance (TriggerTask T1/T2/T4/T5/T6).
- **ErrorBoundaryLab** flows `1.2.1`, three tests restated: the OnEntry precedence abort rests in the source state
  `ready`; the retry-exhaustion test reads the attempt count from the MockLab log instead of instance data; the
  secured-incidents fault moves to the hop after the protected state so the instance still rests in
  `zone-secured`.
- **New `HopDiscardTests`** pin the discard itself.
- All changes are on the branch above.

## Contract and examples

```text
OnEntry abort on hop ready -> zone-precedence
  state / status      ready / F            (was zone-precedence / F)
  incident.state      zone-precedence
  data                pre-hop               (succeeded task outputs no longer kept)
```

## Acceptance

- The full suite is green against the locally built runtime of this PR (measured on `7b8a68ad`: 856 passed /
  0 failed / 133 skipped; DbCostLab 11/11; GateRaceLab 20/20).

## Out of scope

- Any test not listed above; job-row and SubProcess-correlation writes that still happen mid-hop.
