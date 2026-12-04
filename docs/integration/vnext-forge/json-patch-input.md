---
product: vnext-forge
milestone: v0.0.109
status: pending
---

# JSON Patch input for updateData — Handoff for vnext-forge

## Context

- vNext PR: the vnext#1233 PR of milestone v0.0.109
- Milestone: v0.0.109
- Issue: https://github.com/burgan-tech/vnext/issues/1233

## What changed in the runtime

A workflow's `updateData` transition can declare `inputFormat: { "type": "json-patch", "scope"?: "<JSON Pointer>" }`.
That transition then takes an RFC 6902 JSON Patch document (`add`, `remove`, `replace`) as its request body instead of
a merge body; the transition `schema` validates the patched result, not the operations. Every other transition keeps
the merge.

Source of truth: `docs/domain/json-patch-input.md`, `vnext-meta/unreleased/json-patch-input.json`
(feature `engine.jsonPatchUpdateData`).

## What this product must do

- In the `updateData` editor only, an "Input format" choice: `Merge` (default, writes no `inputFormat`) or
  `JSON Patch`, and an optional `scope` field (a JSON Pointer such as `/documents`) shown for JSON Patch.
- Validate what publish refuses, before publish: `json-patch` beside a `mapping` or an `output` block, a `scope` that
  is `""`, not starting with `/`, has a segment starting with an upper-case letter, or has a `-` segment.
- Show no `inputFormat` control on state, shared, start, cancel or exit transitions.
- Error-code help: `Instance:100059`–`Instance:100066` (table in `docs/domain/json-patch-input.md`).

## Contract and examples

```json
"updateData": {
  "key": "update",
  "target": "$self",
  "triggerType": 0,
  "inputFormat": { "type": "json-patch", "scope": "/documents" }
}
```

## Acceptance

- A flow authored in Forge with JSON Patch and a scope round-trips to the JSON above and publishes.
- Switching back to Merge removes `inputFormat`.

## Out of scope

- A patch builder for test requests (a later convenience).
