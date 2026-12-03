---
product: vnext-helm-charts
milestone: v0.0.109
status: pending
---

# Single-commit hop: task data and journal in the hop flush — Handoff for vnext-helm-charts

## Context

- vNext PR: the single-commit hop phase 2 PR of milestone v0.0.109 (no PR URL yet)
- Milestone: v0.0.109
- Supersedes item 4 of [write-path-perf-dials](write-path-perf-dials.md) (milestone v0.0.102)

## What changed in the runtime

The task journal (`InstanceTasks`) is now written by the transition hop's flush, in the same
synchronous transaction as the hop's state and data. There is no separate journal commit any more, so
the switch `WorkflowExecution:Bookkeeping:AsynchronousCommit` (env
`WorkflowExecution__Bookkeeping__AsynchronousCommit`) is **no longer read**.

Source of truth: `vnext-meta/unreleased/single-commit-hop-task-data.json` (deprecation
`config-workflow-execution-bookkeeping-asynchronous-commit`),
`docs/architecture/workflow-execution-pipeline.md` § Hop flush.

## What this product must do

- Do **not** add `WorkflowExecution__Bookkeeping__AsynchronousCommit` to the chart.
- Where it was already added (values, templates, `RESOURCE_TUNING.md`), drop it; an environment that
  still sets it is harmless — the runtime ignores the key.
- No new configuration key.

## Contract and examples

None — this change removes a key and adds none.

## Acceptance

- `helm template` output contains no `WorkflowExecution__Bookkeeping__AsynchronousCommit`.
- `RESOURCE_TUNING.md` no longer recommends `AsynchronousCommit`.

## Out of scope

- The other write-path dials of [write-path-perf-dials](write-path-perf-dials.md) (HTTP pool keys,
  `commit_delay` guidance) — unchanged.
