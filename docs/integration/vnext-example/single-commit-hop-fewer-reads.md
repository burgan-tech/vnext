---
product: vnext-example
milestone: v0.0.109
status: pending
---

# Single-commit hop: fewer reads per request — Handoff for vnext-example

## Context

- vNext branch: `claude/single-commit-hop-phase5b-85cff3` (Phase 5B of the single-commit hop series, stacked on
  Phase 5A). No PR yet.
- vnext-example: DbCostLab ceilings only. No flow, scenario or assertion of behaviour changes.

## What changed in the runtime

Eight changes, none of them visible in a body or a status. Each removes database round trips:

1. An instance load reads its open child correlations only when it has one (`EXISTS` beside the row). GET
   `.../instances/{instance}` included.
2. A SubFlow completion loads its parent in one query instead of a split of three.
3. An instance's initial data version is written without the row-lock round trip.
4. An async start's accept takes the instance its request created and skips the duplicate-job probe.
5. A SubFlow child that runs its authored version does not rewrite its correlation's version.
6. At a rest point that writes data, the Busy release travels in the data write's lock batch.
7. A transition request reads the instance once, at its intake, and the execution attaches that read.
8. A same-process SubProcess child that ends inside its own start has its correlation written closed by the parent's
   hop commit (the terminal is stored on the running hop's record of the child): no 40142 redelivery, no separate
   correlation `UPDATE` for it.

Source of truth: `vnext-meta/unreleased/single-commit-hop-fewer-reads.json`,
`docs/architecture/inline-chain-context-reuse.md`, `docs/architecture/workflow-execution-pipeline.md` § Hop flush.

## What this product must do

- **DbCostLab ceilings**: lower each row to the "after" column below once a run on this runtime confirms it. These
  numbers are worked out from the code and the Phase 5A traces, not measured. Treat a row that measures lower as
  fine and a row that measures higher as a finding to report, not a ceiling to raise.

| Row | 5A | after (from code) |
|---|--:|--:|
| start-sync | 7 | 6 |
| start-async | 16 | 11 |
| manual-hop | 8 | 5 |
| auto-chain | 9 | 7 |
| five-tasks | 8 | 5 |
| subflow | 33 | 26 |
| subprocess-sync | 25 | 13 |
| subprocess-later | 14 | 10 |
| subprocess-later-callback | 13 | 9 |
| history-none | 10 | 9 |
| history-full | 10 | 9 |

Reads: GET 200 of an instance with no open child correlation is 1 command (was 2). GET 304, the state and data
function 304 and `?version=` are unchanged.

- **SubProcessHopLab S1: expectation changes.** The child's early terminal no longer finds an uncommitted
  correlation: it is stored on the parent's running hop and the correlation is written already closed (and settled)
  by the parent's commit. Assert: no log 40142 for that child, log 40144 (`SubProcess correlation … closed in the
  running hop`) once, the correlation row closed with the child's outcome right after the parent's request returns
  (no waiting for the Inbox backup), and `SubFlow.Completion` tagged `vnext.subflow.result = stored_in_running_hop`.
  The Inbox backup of the same terminal later finds the correlation settled (`correlation_already_settled_prelock`).
  A child that ends after its start returned, or a cross-domain child, behaves as before (40142 path).

## Contract and examples

Nothing to assert beyond the counts. Trace shape a test or dashboard may notice:

```text
Transition.Intake            1 Db.SELECT (instance ⋈ latest data + active SubFlow); +1 with another open child
SubFlow.Completion (P child ending inside its start)  no Db.* child; vnext.subflow.result = stored_in_running_hop
Transition.LoadContext       no Instance.Load child; tag vnext.context.source = intake | created
Instance.Create              Db.InsertInstanceData only (no Db.LockAndReadHead)
```

## Acceptance

- The DbCostLab suite is green with the ceilings above (or lower measured values) against this runtime.
- Every other vnext-example suite is green, unchanged.
