---
product: vnext-docs
milestone: v0.0.109
status: pending
---

# Single-commit hop: one data version per hop — Handoff for vnext-docs

## Context

- vNext PR: the single-commit hop phase 2 PR of milestone v0.0.109 (no PR URL yet)
- Milestone: v0.0.109
- Updates [write-path-perf](write-path-perf.md) (milestone v0.0.102): the task journal is now written
  by the hop's flush.

## What changed in the runtime

Inside a transition hop the request body, every task output and an agent's summary merge into the
hop's in-memory data; scripts, rules and later tasks of the same hop read the merged content as before.
The hop's flush writes, in one transaction with the instance and the transition record:

- **ONE data version** for the hop, whose version is **one bump** of the head by the strongest strategy
  any of the hop's appends carried (major > minor > patch). A hop that changed no data writes no row.
- **One task row per task** (`functions/tasks`), carrying that task's own output.

No public API shape, event contract or component schema changes.

Source of truth: `vnext-meta/unreleased/single-commit-hop-task-data.json` (migration
`single-commit-hop-task-data`), `docs/domain/instance-data-merge-concept.md`,
`docs/runtime/instance-task-and-action-history.md`, `docs/runtime/history-mode.md`,
`docs/architecture/workflow-execution-pipeline.md` § Hop flush.

## What this product must do

- **Instance data / versioning page:** a hop adds one data version and the version advances one step
  per hop, not one per task. Use the example below.
- **Visibility:** task data and task rows become visible to other requests (pollers, `GetInstance`,
  `functions/tasks`, related-instance reads) when the hop commits, not as each task finishes.
- **Task history page:** each task's own output is on its task row (`functions/tasks`,
  `InstanceTasks.Response`); the data history no longer has a version per task. A consumer that needs
  an intermediate result reads the task row, not an intermediate data version.
- **Reading the own instance mid-hop:** a `GetInstance` / `GetInstanceData` task that reads its **own**
  instance during the hop sees the data as it was **before** the hop — the read path serves committed
  data only (decided as is by the platform lead on 2026-12-03). A flow that needs the hop's data reads
  `context.Instance.Data` in its script.
- **Unchanged, say so:** `updateData`, SubFlow output mapping, publish and instance creation still
  write each append at once; `history: none` still writes once per stage.
- Drop `WorkflowExecution:Bookkeeping:AsynchronousCommit` from the configuration reference if it was
  added (no longer read).

## Contract and examples

A hop at data version `1.0.1` runs three tasks, each writing a patch-strategy output:

| | Rows written by the hop | Latest data version |
|---|---|---|
| Before | `1.0.2`, `1.0.3`, `1.0.4` | `1.0.4` |
| After | `1.0.2` | `1.0.2` |

A hop mixing a minor-strategy body mapping and patch task outputs bumps minor once: `1.0.1` → `1.1.0`.

Inside a script of the same hop, the hop's merged data is `context.Instance.Data`; a
`GetInstanceData` task on the same instance returns the pre-hop version.

## Acceptance

- The portal no longer implies one data version per task or a predictable version from the task count.
- The before/after example and the own-instance read note appear on the instance-data page.

## Out of scope

- Failure/retry semantics of a failed hop (later phase); flow-authoring changes beyond the read note.
