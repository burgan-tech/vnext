---
product: vnext-schema
milestone: v0.0.109
status: pending
---

# Transient input (`transientInput`) — Handoff for vnext-schema

## Context

- vNext PR: the vnext#1237 PR of milestone v0.0.109
- Milestone: v0.0.109
- Issue: [burgan-tech/vnext#1237](https://github.com/burgan-tech/vnext/issues/1237)

## What changed in the runtime

A transition definition may declare `transientInput`: a list of object paths into the request `attributes` naming
string fields that are used once and never stored (a password, an OTP, a PIN). The runtime takes them out of the
request after the transition schema validated it; only the transition's script mapping and the input mappings of its
`onExecutionTasks` read them.

Source of truth: `docs/runtime/transient-input.md` and the vnext-meta fragment `transient-input.json`
(`engine.transientInput`).

## Contract and examples

```jsonc
{
  "key": "login",
  "target": "authenticated",
  "triggerType": 0,
  "versionStrategy": "Patch",
  "executionType": "S",
  "schema": { "key": "login-input", "domain": "core", "flow": "sys-schemas", "version": "1.0.0" },
  "transientInput": ["password", "device.pin"]
}
```

Runtime publish rules (enforced by the runtime validator, listed here so the schema can mirror what it can):

- allowed on state transitions, shared transitions and `startTransition`; refused on `cancel`, `updateData`, `exit`;
- the transition must be manual (`triggerType` 0), except `startTransition`;
- `executionType: "S"` on the transition itself, and a `schema` or `schemas`;
- each item: a non-empty string of dot-separated member names; no whitespace, no `[`, `]` or `*`, no empty segment;
  unique ignoring case; no item inside another (`a` with `a.b`).

## What this product must do

- Add an optional `transientInput` property to the transition definition for state transitions, shared transitions
  and `startTransition`: an array of strings, `minItems` 1, `uniqueItems`, each matching `^[^.\s\[\]*]+(\.[^.\s\[\]*]+)*$`.
- Do not add it to `cancel`, `updateData` or `exit`.
- Where the schema can express it, require `executionType: "S"` and one of `schema` / `schemas` when `transientInput` is
  present (an `if/then` on the transition object).
- Release before domain packages use the field — until then `npm run validate` rejects it.

## Acceptance

- A workflow with `transientInput` on a manual state transition with `executionType: "S"` and a `schema` validates.
- `transientInput` on `updateData`, an empty list, a path with `[0]` and a duplicate item fail validation.

## Out of scope

- Case-insensitive duplicates, nested paths and the manual-trigger rule where the schema cannot express them — the
  runtime validator refuses them at publish.
