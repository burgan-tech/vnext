---
product: vnext-schema
milestone: v0.0.107
status: pending
---

# State `wakeOnSubProcessEnd` — Handoff for vnext-schema

## Context

- vNext PR: the vnext#1259 PR (branch `1259-enhancement-re-evaluate-parent-auto-transitions-on-subprocess-end`)
- Milestone: v0.0.107
- Issue: <https://github.com/burgan-tech/vnext/issues/1259>

## What changed in the runtime

A workflow state may declare `wakeOnSubProcessEnd`: the SubProcess child flow keys it waits on. When such a child
ends while the parent rests in that state, the runtime re-evaluates the state's automatic transitions (a fan-in gate).
Absent means off. Source of truth: `docs/architecture/subflow-execution.md` § SubProcess fan-in wake,
`State.WakeOnSubProcessEnd` and `WorkflowValidator.ValidateSubProcessWakeStates`.

## What this product must do

- Add `wakeOnSubProcessEnd` to the state schema: an optional array of non-empty strings (flow keys), unique items.
- Optional cross-field rule (the runtime enforces it at publish): a state that declares it has at least one automatic
  transition (`triggerType: 1`).

## Contract and examples

```json
{ "key": "waiting", "stateType": 2, "wakeOnSubProcessEnd": ["doc-upload"],
  "transitions": [{ "key": "all-done", "target": "collected", "triggerType": 1, "rule": { "location": "./src/AllDone.csx" } }] }
```

Runtime publish errors: a blank key, a repeated key, a state without an automatic transition.

## Acceptance

- `npm run validate` accepts the example above and rejects a non-string or empty-string item.

## Out of scope

- A waiting primitive on the state (`join`), durable FanOut.
