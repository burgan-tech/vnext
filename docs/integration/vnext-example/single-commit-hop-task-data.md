---
product: vnext-example
milestone: v0.0.109
status: pending
---

# Single-commit hop: one data version per hop — Handoff for vnext-example

## Context

- vNext PR: https://github.com/burgan-tech/vnext/pull/1395
- Milestone: v0.0.109
- vnext-example PR: https://github.com/burgan-tech/vnext-example/pull/90 (branch
  `test/single-commit-hop-phase2-expectations`, stacked on vnext-example#89); it needs this runtime and
  merges **after** this PR.

## What changed in the runtime

A transition hop writes ONE data version (one bump of the head by the strongest strategy) and one task
row per task, in the same flush as its state. Before: three patch-strategy task outputs on a hop at
`1.0.1` stored `1.0.2`, `1.0.3`, `1.0.4`; after: one row, `1.0.2`. Fewer database commands per hop.

Source of truth: `vnext-meta/unreleased/single-commit-hop-task-data.json`,
`docs/domain/instance-data-merge-concept.md`, `docs/architecture/workflow-execution-pipeline.md` § Hop flush.

## What this product must do

- **FanOut single-writer tests** (`FanOut/FanOutDocumentsTests`
  `TheWholeBatch_ProducesExactlyOneInstanceDataVersion` and `…_EvenWhenItemsFail`): restate for one
  data version per hop — the batch hop adds exactly one data row and no later version; item responses
  appear only inside the batch output slot; `functions/tasks` lists the N item rows plus the batch row.
  The stamp scripts' patch-delta arithmetic is dropped.
- **DbCostLab ceilings** lowered to this PR's measured numbers.
- Both changes are on the branch above.

## Contract and examples

Assertion shape (FanOut):

```text
data/history after the batch hop  = previous rows + 1
latest data                       = items only under the batch output key
functions/tasks                   = N item rows + 1 batch row
```

## Acceptance

- The full suite is green against the locally built runtime of this PR.

## Out of scope

- Failure/retry behaviour of a failed hop (later phase); any test not listed above.
