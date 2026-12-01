---
product: vnext-docs
milestone: v0.0.107
status: pending
---

# SubProcess fan-in (`wakeOnSubProcessEnd`) — Handoff for vnext-docs

## Context

- vNext PR: the vnext#1259 PR (branch `1259-enhancement-re-evaluate-parent-auto-transitions-on-subprocess-end`)
- Milestone: v0.0.107
- Issue: <https://github.com/burgan-tech/vnext/issues/1259> (source: burgan-tech/vnext-client-sdk-core#54)

## What changed in the runtime

- A SubProcess (`P`) child's end used to close its correlation and nothing else: a parent waiting for "all children
  done" never re-evaluated, and a child that reported through a parent transition got `409 Instance:100031` because
  the waiting state parks the parent Busy.
- Now a waiting state names the child flows it waits on in `wakeOnSubProcessEnd`; each such end re-evaluates the
  state's automatic transitions once. The re-evaluation never runs beside a hop that owns the parent. Off by default.
- `context.Related.SubCorrelationsAsync(key)` counts children without reading them (no 10-child cap).

Source of truth: `docs/architecture/subflow-execution.md` § SubProcess fan-in wake; vnext-meta feature
`engine.subProcessParentWake`, migration `subprocess-end-owed-wake-and-parked-marker`, known issues
`subprocess-wake-rollout-floor`, `subprocess-wake-owner-crash-window`.

## What this product must do

- SubFlow / SubProcess page: replace "a SubProcess never resumes its parent" with the fan-in recipe (state field + rule
  over `SubCorrelationsAsync`, completed/faulted/cancelled all count, count against an `expected` from the parent's data).
- Say plainly that reporting back through a parent transition is not the pattern (the parked gate refuses it with 409)
  and that `updateData` remains the way to push data to the parent.
- Script reference: `SubCorrelationsAsync`, and the `MaxResolutionsPerContext` cap of `SubsAsync`.
- Release notes for v0.0.107 (not breaking).

## Contract and examples

```json
{ "key": "waiting", "stateType": 2, "wakeOnSubProcessEnd": ["doc-upload"],
  "transitions": [{ "key": "all-done", "target": "collected", "triggerType": 1, "rule": { "location": "./src/AllDone.csx" } }] }
```

```csharp
var expected = GetPropertyValue<int>(context.Instance?.Data, "expected", 0);
var children = await context.Related.SubCorrelationsAsync("doc-upload");
return expected > 0 && children.Count >= expected && children.All(c => c.CorrelationCompleted);
```

## Acceptance

- A reader can build a fan-in from the page alone; the rollout caveat (enable after every pod is upgraded) is stated.

## Out of scope

- Selecting children by content; a durable FanOut join.
