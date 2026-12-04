---
product: vnext-example
milestone: next
status: pending
---

# Single-commit hop: fewer reads per request — Handoff for vnext-example

## Context

- vNext branch: `claude/single-commit-hop-phase5b-85cff3` (Phase 5B of the single-commit hop series, stacked on
  Phase 5A). No PR yet.
- vnext-example: DbCostLab ceilings only. No flow, scenario or assertion of behaviour changes.

## What changed in the runtime

Seven changes, none of them visible in a body or a status. Each removes database round trips:

1. An instance load reads its open child correlations only when it has one (`EXISTS` beside the row). GET
   `.../instances/{instance}` included.
2. A SubFlow completion loads its parent in one query instead of a split of three.
3. An instance's initial data version is written without the row-lock round trip.
4. An async start's accept takes the instance its request created and skips the duplicate-job probe.
5. A SubFlow child that runs its authored version does not rewrite its correlation's version.
6. At a rest point that writes data, the Busy release travels in the data write's lock batch.
7. A transition request reads the instance once, at its intake, and the execution attaches that read.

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
| subflow | 33 | 25 |
| subprocess-sync | 25 | 17 |
| subprocess-later | 14 | 10 |
| subprocess-later-callback | 13 | 9 |
| history-none | 10 | 9 |
| history-full | 10 | 9 |

Reads: GET 200 of an instance with no open child correlation is 1 command (was 2). GET 304, the state and data
function 304 and `?version=` are unchanged.

- **SubProcessHopLab S1: no change.** Its expectation (the early terminal is redelivered with log 40142, then the
  correlation is closed by the Inbox backup) still holds: the in-hop closure planned for this phase was not
  implemented (the correlation joins the hop only after the child's start returns, so the early relay never finds it
  there).

## Contract and examples

Nothing to assert beyond the counts. Trace shape a test or dashboard may notice:

```text
Transition.Intake            1 Db.SELECT (instance ⋈ latest data + active SubFlow); +1 with another open child
Transition.LoadContext       no Instance.Load child; tag vnext.context.source = intake | created
Instance.Create              Db.InsertInstanceData only (no Db.LockAndReadHead)
```

## Acceptance

- The DbCostLab suite is green with the ceilings above (or lower measured values) against this runtime.
- Every other vnext-example suite is green, unchanged.
