---
product: vnext-docs
milestone: v0.0.109
status: pending
---

# Transient input (`transientInput`) — Handoff for vnext-docs

## Context

- vNext PR: the vnext#1237 PR of milestone v0.0.109
- Milestone: v0.0.109
- Issue: [burgan-tech/vnext#1237](https://github.com/burgan-tech/vnext/issues/1237) (from vnext-client-sdk-core#124)

## What changed in the runtime

Transitions can declare `transientInput`: request fields (password, OTP, PIN, card security code) that a mapping or a
task uses once and the runtime never stores — not in instance data, transition history, the task journal, incidents,
jobs, the outbox or Redis — and never writes into the error text of logs and spans of the hop that used them.

Source of truth: `docs/runtime/transient-input.md` in the vnext repository.

## What this product must do

- A page for flow authors: declaring the field (rules), reading it in a script mapping and an onExecute input mapping,
  never returning it from a mapping, retry behaviour (send it again), declarative-mapping limitation.
- A section for client developers: send the field like any other attribute; it must be a string, sent once, spelled
  as declared; the transition always runs synchronously, so a `sync=false` call answers `200` with the full instance
  (not `202`) and a client that polls only after a `202` must handle it; error codes `Transition:100026/100027/100028`.
- The guarantee and its exclusions in plain words: headers, what the flow does with the value, downstream systems,
  gateway/sidecar, HTTP body logging, and runtimes older than the release (upgrade every host first).
- A comparison with `x-encryption: encrypt` (stored encrypted vs never stored).

## Contract and examples

```jsonc
// transition definition
"executionType": "S",
"schema": { "key": "login-input", "domain": "core", "flow": "sys-schemas", "version": "1.0.0" },
"transientInput": ["password"]
```

```http
PATCH /core/workflows/login-flow/instances/{id}/transitions/login
{ "attributes": { "userName": "ali", "password": "..." } }
```

## Acceptance

- The page states what is and is not covered, with the error codes, and links the comparison with field encryption.

## Out of scope

- Runtime internals (withholding scopes, carriers).
