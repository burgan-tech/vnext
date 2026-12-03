---
product: vnext-forge
milestone: v0.0.109
status: pending
---

# Transient input (`transientInput`) — Handoff for vnext-forge

## Context

- vNext PR: the vnext#1237 PR of milestone v0.0.109
- Milestone: v0.0.109
- Issue: [burgan-tech/vnext#1237](https://github.com/burgan-tech/vnext/issues/1237)

## What changed in the runtime

A transition may declare `transientInput`, the request fields it uses once and never stores. The runtime refuses the
definition at publish unless the transition is manual (or the start transition), has `executionType: "S"` and a
schema; it is refused on `cancel` / `updateData` / `exit`. At run time the values are readable only through
`context.TransientInput` in the transition's script mapping and in the input mappings of its `onExecutionTasks`.

Source of truth: `docs/runtime/transient-input.md`; vnext-meta `engine.transientInput` and the known issues
`transient-input-ignored-by-older-runtime`, `transient-input-declarative-mappings`.

## What this product must do

- Transition editor: a "Transient input" list (field paths) on manual state transitions, shared transitions and the
  start transition; hidden for `cancel`, `updateData`, `exit` and non-manual triggers.
- When the list is non-empty: set or require `executionType: "S"` on the transition and require a schema; show the
  runtime's rule as inline validation before publish.
- Offer the field paths from the transition schema's string properties (no array items).
- Script editor IntelliSense: `context.TransientInput` (`GetString(path)`, `TryGetString(path, out value)`,
  `Has(path)`, `Paths`, `Count`) in the transition mapping and in onExecute task input mappings; a hint that it is
  empty everywhere else and that returning the value from a mapping stores it.
- Declarative mapping editor: no `transientInput` variable (known issue `transient-input-declarative-mappings`); warn
  when a declaring transition uses a declarative mapping that would need the value.
- Local run / test panel: a declaring transition always runs sync (a `sync=false` call answers `200`, not `202`); error
  text from its hop shows
  `[withheld: transient input hop]` — explain it where errors are shown.

## Contract and examples

```jsonc
"transientInput": ["password", "device.pin"]
```

```csharp
var otp = context.TransientInput.GetString("otp");
```

Error codes: `Transition:100026` (value not a string), `Transition:100027` (spelling, repeat or array), both 400 before
the schema runs; `Transition:100028` (reached the async path), 400.

## Acceptance

- A flow with a declaring transition round-trips through the designer with the list intact.
- The designer refuses to save a declaring `updateData` and flags a missing `executionType: "S"` or schema.

## Out of scope

- Header secrets (`Workflow:HeaderExposure:Deny` is a runtime setting).
