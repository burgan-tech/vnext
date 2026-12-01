---
product: vnext-forge
milestone: v0.0.107
status: pending
---

# State `wakeOnSubProcessEnd` (SubProcess fan-in) — Handoff for vnext-forge

## Context

- vNext PR: the vnext#1259 PR (branch `1259-enhancement-re-evaluate-parent-auto-transitions-on-subprocess-end`)
- Milestone: v0.0.107
- Issue: <https://github.com/burgan-tech/vnext/issues/1259>

## What changed in the runtime

A state can name the SubProcess child flows it waits on (`wakeOnSubProcessEnd`). When one of them ends — completed,
faulted or cancelled — while the parent rests in that state, the state's automatic transitions are re-evaluated once.
A new script read, `context.Related.SubCorrelationsAsync(key)`, lists the correlation rows without reading the
children. Source of truth: `docs/architecture/subflow-execution.md` § SubProcess fan-in wake.

## What this product must do

- State designer: a "Waits on SubProcess ends" list on a state, offering the flow keys of the SubProcess tasks the
  flow uses; hint that the state needs an automatic transition whose rule decides when the wait is over.
- Script editor: complete `context.Related.SubCorrelationsAsync(key)` (rows: `InstanceId`, `SubFlowKey`, `SubFlowType`,
  `CorrelationCompleted`, `TerminalOutcome`, `CompletedAt`) and show the fan-in rule template:
  `var c = await context.Related.SubCorrelationsAsync("doc-upload"); return c.Count >= expected && c.All(x => x.CorrelationCompleted);`
- Show the three publish errors (blank key, repeated key, no automatic transition) next to the field.

## Contract and examples

See the vnext-schema handoff `docs/integration/vnext-schema/subprocess-parent-wake.md`.

## Acceptance

- A fan-in gate can be authored without hand-editing JSON, and its rule completes in the script editor.

## Out of scope

- Selecting children by content, a durable FanOut join.
